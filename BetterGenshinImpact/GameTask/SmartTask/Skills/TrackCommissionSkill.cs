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

            // 3. 点击目标行并等待大地图打开；若大地图右下角出现「追踪」按钮则点击以真正切换追踪目标
            var clickedText = target.Text.Trim();
            TaskControl.Logger.LogInformation("智能委托：点击委托行 [{Text}] 的追踪按钮（index={Index}）", clickedText, index);
            target.Region.Click();
            await runtime.Delay(AfterClickDelayMs, ct);
            await runtime.Delay(TrackWaitDelayMs, ct);

            var mapTrackResult = await TryClickBigMapTrackButtonAsync(runtime, clickedText, ct);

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

            // 5. 切换委托后短暂等待左侧追踪栏刷新并先清理旧导航状态，避免读取到上一条委托的残留距离
            if (mapTrackResult != BigMapTrackResult.ButtonNotFound)
            {
                session.ResetNavigationStateForNewCommission();
                await runtime.Delay(350, ct);
            }

            string? trackedText;
            using (var mainCapture = runtime.CaptureToRectArea())
            {
                var observation = new TrackerReader().Read(mainCapture);
                trackedText = observation?.Text?.Trim();
                session.LastTrackedName = string.IsNullOrEmpty(trackedText) ? clickedText : trackedText;
            }

            // 未识别到「追踪/停止追踪」按钮时大概率该委托已完成，绝不能覆写当前正在推进的委托标题与知识库，
            // 并以归一化名称加入跳过集合供回退策略避开
            var normClicked = SmartSkillSession.NormalizeCommissionName(clickedText);
            if (mapTrackResult == BigMapTrackResult.ButtonNotFound)
            {
                if (!string.IsNullOrEmpty(normClicked))
                {
                    session.UntrackableCommissionNames.Add(normClicked);
                }
                return new SmartToolResult(false, "already_completed",
                    $"委托 [{clickedText}] 在大地图未出现追踪按钮（大概率已完成），未切换当前追踪目标；当前追踪：{(string.IsNullOrEmpty(trackedText) ? "未识别到追踪文本" : trackedText)}");
            }

            if (!string.IsNullOrEmpty(normClicked))
            {
                session.UntrackableCommissionNames.Remove(normClicked);
            }

            if (!string.Equals(session.ActiveCommissionTitle, clickedText, StringComparison.Ordinal))
            {
                session.ResetNavigationStateForNewCommission();
            }
            session.PendingCompletedCommissionTitle = null;
            session.ActiveCommissionTitle = clickedText;

            var knowledgeBase = new CommissionKnowledgeBase();
            var knowledge = await knowledgeBase
                .ResolveAsync(clickedText, trackedText, runtime, config, session, TaskControl.Logger, ct)
                .ConfigureAwait(false);
            session.ActiveCommissionKnowledge = knowledge;

            var mapTrackNote = mapTrackResult switch
            {
                BigMapTrackResult.Clicked => "（已点击大地图「追踪」按钮）",
                BigMapTrackResult.AlreadyTracked => "（大地图显示已在追踪）",
                BigMapTrackResult.ButtonNotFound => "（警告：大地图右下角未识别到「追踪」按钮，追踪目标可能未切换）",
                _ => string.Empty
            };

            var knowledgeNote = knowledge != null
                ? $"；知识库命中[{knowledge.Category}]：{knowledge.Goal}"
                : string.Empty;
            var timedChallengeNote = knowledge?.Category == CommissionCategory.TimedChallenge
                ? "；【注意】该委托属于限时跑酷类：请先调用一次 teleport_near_objective 检查是否命中本地预录路径脚本；仅当未命中本地路径且远离起点时，再切换其他未完成委托"
                : string.Empty;

            return new SmartToolResult(true, "ok",
                $"已点击委托 [{clickedText}] 的追踪按钮{mapTrackNote}；当前追踪：{(string.IsNullOrEmpty(trackedText) ? "未识别到追踪文本" : trackedText)}{knowledgeNote}{timedChallengeNote}");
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
    /// 判断大地图右下角 OCR 文本对应的追踪按钮动作：
    /// 含“取消追踪”表示已在追踪该委托（不可再次点击以免取消）；含“追踪”或英文 Track 则应点击。
    /// </summary>
    internal static TrackButtonAction ClassifyTrackButtonText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return TrackButtonAction.None;
        }

        var compact = new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (compact.Contains("取消追踪", StringComparison.Ordinal)
            || compact.Contains("停止追踪", StringComparison.Ordinal)
            || compact.Contains("Cancel", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("StopTrack", StringComparison.OrdinalIgnoreCase))
        {
            return TrackButtonAction.AlreadyTracked;
        }

        if (compact.Contains("追踪", StringComparison.Ordinal)
            || compact.Equals("Track", StringComparison.OrdinalIgnoreCase))
        {
            return TrackButtonAction.Click;
        }

        return TrackButtonAction.None;
    }

    /// <summary>
    /// 点击委托行后若进入了大地图详情面板，则识别并点击右下角「追踪」按钮，真正将主界面追踪切换到目标委托。
    /// 若首次扫描未命中且仍在非主界面，等待 400ms 后重试一次以兼容详情面板滑入动画。
    /// </summary>
    private static async Task<BigMapTrackResult> TryClickBigMapTrackButtonAsync(GameRuntime runtime, string commissionName, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (attempt > 0)
            {
                await runtime.Delay(400, ct);
            }

            using var capture = runtime.CaptureToRectArea();
            if (Bv.IsInMainUi(capture) || Bv.IsInTalkUi(capture))
            {
                return BigMapTrackResult.NotBigMap;
            }

            // 大地图右侧详情面板底部的「追踪」按钮位于归一化坐标 x:[700..1000], y:[850..1000]
            var roi = OcrScreenSkill.ComputePixelRect(700, 850, 1000, 1000, capture.Width, capture.Height);
            if (roi.Width <= 0 || roi.Height <= 0)
            {
                return BigMapTrackResult.ButtonNotFound;
            }

            var regions = capture.FindMulti(BetterGenshinImpact.Core.Recognition.RecognitionObject.Ocr(roi));
            try
            {
                foreach (var region in regions)
                {
                    var action = ClassifyTrackButtonText(region.Text);
                    if (action == TrackButtonAction.AlreadyTracked)
                    {
                        TaskControl.Logger.LogInformation("智能委托：委托 [{Text}] 已处于追踪状态（检测到「{Btn}」），无需重复点击", commissionName, region.Text.Trim());
                        return BigMapTrackResult.AlreadyTracked;
                    }

                    if (action == TrackButtonAction.Click)
                    {
                        TaskControl.Logger.LogInformation("智能委托：点击大地图右下角「{Btn}」按钮以追踪 [{Text}]", region.Text.Trim(), commissionName);
                        region.Click();
                        await runtime.Delay(600, ct);
                        return BigMapTrackResult.Clicked;
                    }
                }
            }
            finally
            {
                foreach (var region in regions)
                {
                    region.Dispose();
                }
            }
        }

        TaskControl.Logger.LogWarning("智能委托：点击委托行 [{Text}] 后在大地图右下角未识别到「追踪」或「取消追踪」按钮", commissionName);
        return BigMapTrackResult.ButtonNotFound;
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

    internal enum TrackButtonAction
    {
        None,
        Click,
        AlreadyTracked
    }

    private enum BigMapTrackResult
    {
        NotBigMap,
        Clicked,
        AlreadyTracked,
        ButtonNotFound
    }

    /// <summary>
    /// 确认当前已回到主界面；先轮询等待界面退场动画，若仍在委托页/大地图等可关闭界面再按 ESC 关闭并轮询确认，
    /// 避免在淡出动画期间误按多余 ESC 或提前 200ms 误判未返回主界面。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>主界面检查结果：主界面、对话界面（禁止按 ESC）或重试后仍未回到主界面。</returns>
    private static async Task<MainUiCheckResult> EnsureMainUiAsync(GameRuntime runtime, CancellationToken ct)
    {
        for (var attempt = 0; attempt <= MaxEscapeAttempts; attempt++)
        {
            var pollRounds = attempt == 0 ? 3 : 5;
            for (var poll = 0; poll < pollRounds; poll++)
            {
                using (var capture = runtime.CaptureToRectArea())
                {
                    if (Bv.IsInMainUi(capture))
                    {
                        return MainUiCheckResult.MainUi;
                    }

                    // 对话界面按 ESC 会退出对话，交由上层决策处理
                    if (Bv.IsInTalkUi(capture))
                    {
                        return MainUiCheckResult.TalkUi;
                    }
                }

                if (poll < pollRounds - 1)
                {
                    await runtime.Delay(250, ct);
                }
            }

            if (attempt == MaxEscapeAttempts)
            {
                return MainUiCheckResult.NotMainUi;
            }

            InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
            await runtime.Delay(300, ct);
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
