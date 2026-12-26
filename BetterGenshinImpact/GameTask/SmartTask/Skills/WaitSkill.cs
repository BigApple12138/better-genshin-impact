using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// wait：原地等待若干秒后返回；启用 <c>wait_cutscene=true</c> 时轮询主界面/对话界面并在过场 CG 或黑屏转场结束后立即提前返回。
/// </summary>
public sealed class WaitSkill : ISmartSkill
{
    /// <summary>
    /// 普通等待允许的最短秒数。
    /// </summary>
    private const int MinSeconds = 1;

    /// <summary>
    /// 普通等待允许的最长秒数。
    /// </summary>
    private const int MaxSeconds = 10;

    /// <summary>
    /// 普通等待默认秒数。
    /// </summary>
    private const int DefaultSeconds = 2;

    /// <summary>
    /// 过场等待允许的最长秒数。
    /// </summary>
    private const int MaxCutsceneSeconds = 90;

    /// <summary>
    /// 过场等待默认秒数。
    /// </summary>
    private const int DefaultCutsceneSeconds = 45;

    /// <summary>
    /// 过场等待轮询间隔（毫秒）。
    /// </summary>
    private const int CutscenePollMs = 500;

    /// <inheritdoc />
    public string Name => "wait";

    /// <inheritdoc />
    public string Description =>
        "原地等待并重新观察；参数 seconds（普通等待 1~10 默认 2；wait_cutscene=true 时 1~90 默认 45），wait_cutscene（可选布尔，默认 false，用于剧情过场动画/黑屏转场，恢复主界面或进入对话立即返回）。结果码：ok / cutscene_ended / still_in_cutscene。";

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

        var waitCutscene = SmartArgumentReader.Bool(args, "wait_cutscene", false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!waitCutscene)
            {
                // seconds 由代码截断到 1~10，避免模型传入大数值
                var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
                await runtime.Delay(seconds * 1000, ct).ConfigureAwait(false);
                return new SmartToolResult(true, "ok", $"已等待 {seconds} 秒");
            }

            // 过场 CG / 黑屏转场等待：每 500ms 截帧检查，恢复主界面或进入对话立即返回，期间绝不按 ESC
            var maxSeconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxCutsceneSeconds, DefaultCutsceneSeconds);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < maxSeconds)
            {
                ct.ThrowIfCancellationRequested();
                using (var ra = runtime.CaptureToRectArea())
                {
                    if (Bv.IsInTalkUi(ra))
                    {
                        return new SmartToolResult(true, "cutscene_ended",
                            $"过场已进入对话界面（等待 {sw.Elapsed.TotalSeconds:0.#} 秒），请继续 auto_dialogue");
                    }

                    if (GameObserver.IsPlayableMainUi(ra))
                    {
                        return new SmartToolResult(true, "cutscene_ended",
                            $"过场已回到主界面（等待 {sw.Elapsed.TotalSeconds:0.#} 秒），可继续推进任务");
                    }
                }

                await runtime.Delay(CutscenePollMs, ct).ConfigureAwait(false);
            }

            return new SmartToolResult(true, "still_in_cutscene",
                $"已耐心等待过场 {maxSeconds} 秒，当前仍未回到主界面或对话界面（可能仍在长 CG 中），可继续 wait(wait_cutscene=true)");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能任务：wait 执行失败");
            return new SmartToolResult(false, "exception", $"等待异常：{e.Message}");
        }
    }
}
