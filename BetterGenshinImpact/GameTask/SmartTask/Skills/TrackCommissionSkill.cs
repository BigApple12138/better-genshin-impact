using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// track_commission：在冒险之证委托页点击指定序号的委托行以追踪该委托，并等待回到主界面。
/// </summary>
public sealed class TrackCommissionSkill : ISmartSkill
{
    /// <summary>
    /// 点击委托行后等待游戏响应的延时（毫秒）。
    /// </summary>
    private const int AfterClickDelayMs = 300;

    /// <summary>
    /// 点击委托行后等待追踪生效与界面切换的延时（毫秒）。
    /// </summary>
    private const int TrackWaitDelayMs = 1500;

    /// <summary>
    /// 按 ESC 返回主界面的最大尝试次数。
    /// </summary>
    private const int MaxEscapeAttempts = 3;

    /// <summary>
    /// 每次按 ESC 后等待界面关闭的延时（毫秒）。
    /// </summary>
    private const int EscapeDelayMs = 800;

    /// <inheritdoc />
    public string Name => "track_commission";

    /// <inheritdoc />
    public string Description => "在冒险之证委托页点击指定序号的委托行以追踪该委托；参数 index（必填，候选序号 0~3）。结果码：ok / not_found / failed。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        JObject args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);

        IReadOnlyList<ObservedCommissionRow> rows = [];
        CommissionPageReader? reader = null;
        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 读取必填参数 index；缺失或越界直接判定未找到，避免无意义地打开委托页
            var index = SmartArgumentReader.Int(args, "index", 0, 3, -1);
            if (index < 0)
            {
                return new SmartToolResult(false, "not_found", "缺少有效的委托序号 index（0~3）");
            }

            // 2. 打开委托页并获取可点击的委托行（与候选委托序号对齐）
            reader = new CommissionPageReader(runtime, config, ct);
            rows = await reader.ReadRowsAsync(ct);
            var target = rows.FirstOrDefault(row => row.Index == index);
            if (target == null)
            {
                return new SmartToolResult(false, "not_found", $"委托页上未找到序号 {index} 的委托行");
            }

            // 3. 点击目标行并等待追踪生效
            var clickedText = target.Text.Trim();
            TaskControl.Logger.LogInformation("智能委托：点击委托行 [{Text}] 的追踪按钮（index={Index}）", clickedText, index);
            target.Region.Click();
            await runtime.Delay(AfterClickDelayMs, ct);
            await runtime.Delay(TrackWaitDelayMs, ct);

            // 4. 仍在委托页/大地图等可关闭界面时按 ESC 返回主界面；对话界面不按 ESC 以免退出对话
            var uiCheck = await EnsureMainUiAsync(runtime, ct);
            if (uiCheck == MainUiCheckResult.TalkUi)
            {
                return new SmartToolResult(false, "failed", $"点击委托行 [{clickedText}] 后进入了对话界面，未按 ESC 以免退出对话");
            }
            if (uiCheck != MainUiCheckResult.MainUi)
            {
                return new SmartToolResult(false, "failed", $"点击委托行 [{clickedText}] 后未能返回主界面");
            }

            // 5. 读取追踪信息，更新会话中最近追踪的委托名；追踪文本为空时退回点击的行文本
            string? trackedText;
            using (var mainCapture = runtime.CaptureToRectArea())
            {
                var observation = new TrackerReader().Read(mainCapture);
                trackedText = observation?.Text?.Trim();
                session.LastTrackedName = string.IsNullOrEmpty(trackedText) ? clickedText : trackedText;
            }

            return new SmartToolResult(true, "ok",
                $"已点击委托 [{clickedText}] 的追踪按钮；当前追踪：{(string.IsNullOrEmpty(trackedText) ? "未识别到追踪文本" : trackedText)}");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：track_commission 执行失败");
            return new SmartToolResult(false, "exception", $"追踪委托异常：{e.Message}");
        }
        finally
        {
            // 释放委托行持有的图像内存
            foreach (var row in rows)
            {
                row.Region.Dispose();
            }

            // 尽量关闭委托页，避免停留在冒险之证；取消/停止时不再操作
            if (reader != null && !ct.IsCancellationRequested)
            {
                try
                {
                    // 关闭前实时判断界面：对话界面按 ESC 会退出对话，已在主界面则无需关闭
                    bool isMainUi;
                    bool isTalkUi;
                    using (var capture = runtime.CaptureToRectArea())
                    {
                        isMainUi = Bv.IsInMainUi(capture);
                        isTalkUi = Bv.IsInTalkUi(capture);
                    }

                    // 按纯函数决策统一处理成功/失败/异常路径：仅可关闭界面才按 ESC 返回主界面
                    if (ShouldClosePage(isMainUi, isTalkUi))
                    {
                        await reader.CloseAsync(ct);
                    }
                    else if (isTalkUi)
                    {
                        TaskControl.Logger.LogInformation("智能委托：当前处于对话界面，跳过关闭委托页以免退出对话");
                    }
                    else
                    {
                        TaskControl.Logger.LogInformation("智能委托：已处于主界面，无需关闭委托页");
                    }
                }
                catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(e, "智能委托：关闭委托页失败");
                }
            }
        }
    }

    /// <summary>
    /// 判断结束流程时是否允许关闭委托页（按 ESC 返回主界面）。
    /// </summary>
    /// <param name="isMainUi">当前是否已在主界面。</param>
    /// <param name="isTalkUi">当前是否处于对话界面。</param>
    /// <returns>仅在既非主界面也非对话界面的可关闭界面时返回 true；对话界面返回 false 以免按 ESC 退出对话。</returns>
    public static bool ShouldClosePage(bool isMainUi, bool isTalkUi)
    {
        // 主界面无需关闭；对话界面禁止关闭，交由上层决策处理
        return !isMainUi && !isTalkUi;
    }

    /// <summary>
    /// 确认当前已回到主界面；若仍在委托页/大地图等可关闭界面则按 ESC 关闭，最多尝试固定次数。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>主界面检查结果：主界面、对话界面（禁止按 ESC）或重试后仍未回到主界面。</returns>
    private static async Task<MainUiCheckResult> EnsureMainUiAsync(GameRuntime runtime, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= MaxEscapeAttempts; attempt++)
        {
            using var capture = runtime.CaptureToRectArea();
            if (Bv.IsInMainUi(capture))
            {
                return MainUiCheckResult.MainUi;
            }

            // 对话界面按 ESC 会退出对话，交由上层决策处理；重试次数用尽同样返回失败
            if (Bv.IsInTalkUi(capture))
            {
                return MainUiCheckResult.TalkUi;
            }
            if (attempt == MaxEscapeAttempts)
            {
                return MainUiCheckResult.NotMainUi;
            }

            InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
            await runtime.Delay(EscapeDelayMs, ct);
        }

        return MainUiCheckResult.NotMainUi;
    }

    /// <summary>
    /// 主界面检查结果。
    /// </summary>
    private enum MainUiCheckResult
    {
        /// <summary>已回到主界面。</summary>
        MainUi,

        /// <summary>处于对话界面，禁止按 ESC 以免退出对话。</summary>
        TalkUi,

        /// <summary>重试后仍停留在委托页/大地图等其他界面。</summary>
        NotMainUi
    }
}
