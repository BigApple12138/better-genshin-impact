using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// return_main_ui：安全关闭大地图、冒险之证、聊天面板、弹窗等可关闭界面并返回可操作主界面。
/// 兼容特殊剧情/秘境模式（绝不点击退出门、绝不按 Enter），遇到中断确认弹窗时优先点击取消，对话界面下拒绝按 ESC。
/// </summary>
public sealed class ReturnMainUiSkill : ISmartSkill
{
    /// <summary>
    /// 最大逐次按 ESC 尝试次数，防止在特殊剧情或秘境下反复触发退本确认框。
    /// </summary>
    private const int MaxEscapeAttempts = 4;

    /// <summary>
    /// 单次按 ESC 后等待界面切换的延时（毫秒）。
    /// </summary>
    private const int EscapeWaitMs = 700;

    /// <summary>
    /// 点击取消确认弹窗后等待恢复主界面的延时（毫秒）。
    /// </summary>
    private const int CancelDialogWaitMs = 500;

    /// <inheritdoc />
    public string Name => "return_main_ui";

    /// <inheritdoc />
    public string Description => "安全关闭大地图、弹窗、菜单等界面并返回主界面；对话界面下不会按 ESC，特殊剧情/秘境模式下不会点击退出门。无参数。结果码：ok / already_main_ui / in_talk_ui / cancel_button_missing / failed / exception。";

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

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 先检查当前界面：已在可操作主界面（含特殊剧情/秘境）直接成功；对话界面禁止按 ESC；
            //    若已弹出中断确认框则优先安全点击取消
            using (var initial = runtime.CaptureToRectArea())
            {
                if (GameObserver.IsPlayableMainUi(initial))
                {
                    return new SmartToolResult(true, "already_main_ui",
                        "当前已处于主界面（若画面仍有半透明教学/提示图框遮挡，请改用 click_point(x=500, y=500, dismiss_overlay=true) 左键点掉）");
                }

                if (Bv.IsInTalkUi(initial))
                {
                    return new SmartToolResult(false, "in_talk_ui", "当前处于对话界面，未按 ESC；请改用 auto_dialogue 推进对话");
                }

                if (GameObserver.IsModalConfirmDialog(initial))
                {
                    var (cancelFound, returned) = await TryCancelConfirmDialogAsync(runtime, initial, ct).ConfigureAwait(false);
                    if (returned)
                    {
                        return new SmartToolResult(true, "ok", "已点击取消关闭确认弹窗并返回主界面");
                    }

                    return cancelFound
                        ? new SmartToolResult(false, "failed", "已点击取消确认弹窗，但仍未返回主界面")
                        : new SmartToolResult(false, "cancel_button_missing", "检测到确认弹窗，但未找到可点击的取消按钮");
                }
            }

            // 2. 逐次轻按 ESC 安全关闭子菜单/聊天面板，绝不调用会点击 BtnExitDoor 或按 Enter 的 ReturnMainUiTask
            for (var i = 0; i < MaxEscapeAttempts; i++)
            {
                ct.ThrowIfCancellationRequested();
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                await runtime.Delay(EscapeWaitMs, ct).ConfigureAwait(false);

                using var ra = runtime.CaptureToRectArea();
                if (Bv.IsInTalkUi(ra))
                {
                    return new SmartToolResult(false, "in_talk_ui", "关闭界面后进入了对话界面，请改用 auto_dialogue");
                }

                if (GameObserver.IsModalConfirmDialog(ra))
                {
                    var (cancelFound, returned) = await TryCancelConfirmDialogAsync(runtime, ra, ct).ConfigureAwait(false);
                    if (returned)
                    {
                        return new SmartToolResult(true, "ok", "已取消意外弹出的确认弹窗并返回主界面");
                    }

                    return cancelFound
                        ? new SmartToolResult(false, "failed", "按 ESC 后弹出确认弹窗，点击取消后仍未返回主界面")
                        : new SmartToolResult(false, "cancel_button_missing", "按 ESC 后弹出确认弹窗（疑似特殊剧情中断提示），但未找到取消按钮，已停止继续按 ESC");
                }

                if (GameObserver.IsPlayableMainUi(ra))
                {
                    return new SmartToolResult(true, "ok", "已关闭界面并返回主界面");
                }
            }

            return new SmartToolResult(false, "failed", "尝试返回主界面后仍未识别到主界面");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：return_main_ui 执行失败");
            return new SmartToolResult(false, "exception", $"返回主界面异常：{e.Message}");
        }
    }

    /// <summary>
    /// 尝试点击取消按钮（优先黑色，其次白色）关闭中断特殊剧情等确认弹窗，并复核是否回到可操作主界面。
    /// </summary>
    /// <returns>(是否找到并点击取消按钮, 点击后是否回到可操作主界面)。</returns>
    internal static async Task<(bool CancelFound, bool ReturnedMainUi)> TryCancelConfirmDialogAsync(
        GameRuntime runtime,
        ImageRegion dialogRa,
        CancellationToken ct)
    {
        using var blackCancel = dialogRa.Find(ElementRecognition.Get("BtnBlackCancel", dialogRa));
        if (blackCancel.IsExist())
        {
            blackCancel.Click();
            await runtime.Delay(CancelDialogWaitMs, ct).ConfigureAwait(false);
            using var after = runtime.CaptureToRectArea();
            return (true, GameObserver.IsPlayableMainUi(after));
        }

        using var whiteCancel = dialogRa.Find(ElementRecognition.Get("BtnWhiteCancel", dialogRa));
        if (whiteCancel.IsExist())
        {
            whiteCancel.Click();
            await runtime.Delay(CancelDialogWaitMs, ct).ConfigureAwait(false);
            using var after = runtime.CaptureToRectArea();
            return (true, GameObserver.IsPlayableMainUi(after));
        }

        return (false, false);
    }
}
