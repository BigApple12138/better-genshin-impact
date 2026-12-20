using System;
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
/// interact：截屏检测主界面的 F 交互提示并按下交互键。
/// </summary>
public sealed class InteractSkill : ISmartSkill
{
    /// <summary>
    /// 按下交互键后等待游戏响应的延时（毫秒）。
    /// </summary>
    private const int AfterPressDelayMs = 300;

    /// <inheritdoc />
    public string Name => "interact";

    /// <inheritdoc />
    public string Description => "截屏检测主界面 F 交互提示并按下交互键；可选参数 target_name（如 \"小王子\"，传入时先校验当前 F 提示文字是否匹配该目标，避免误与旁边 NPC 对话）。结果码：ok / no_prompt / wrong_target。";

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

        var targetName = (SmartArgumentReader.String(args, "target_name") ?? string.Empty).Trim();

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 截取当前帧并检测 F 交互提示
            using var ra = runtime.CaptureToRectArea();
            if (!Bv.FindF(ra))
            {
                return new SmartToolResult(false, "no_prompt", "未检测到 F 交互提示");
            }

            // 2. 若指定了 target_name，先核对当前 F 提示文字是否匹配，避免误按到旁边的无关 NPC（例如把“恕筠”当成“小王子”）
            if (!string.IsNullOrEmpty(targetName))
            {
                var lines = WalkToTrackedNpcSkill.ReadInteractPromptLines(ra);
                if (!WalkToTrackedNpcSkill.MatchesTargetPrompt(lines, targetName, out var matched))
                {
                    var seen = lines.Count > 0 ? string.Join(" / ", lines) : "未识别到文字";
                    return new SmartToolResult(false, "wrong_target", $"当前 F 交互对象不是「{targetName}」（检测到：{seen}），未按下 F，请微调站位。");
                }

                if (!Bv.FindFAndPress(ra))
                {
                    return new SmartToolResult(false, "no_prompt", "未检测到 F 交互提示");
                }

                await runtime.Delay(AfterPressDelayMs, ct);
                TaskControl.Logger.LogInformation("智能委托：已按下 F 交互键（命中目标：{Target}）", matched);
                return new SmartToolResult(true, "ok", $"已按下 F 与「{matched}」交互");
            }

            if (!Bv.FindFAndPress(ra))
            {
                return new SmartToolResult(false, "no_prompt", "未检测到 F 交互提示");
            }

            // 3. 按键后等待游戏响应与画面刷新
            await runtime.Delay(AfterPressDelayMs, ct);
            TaskControl.Logger.LogInformation("智能委托：已按下 F 交互键");
            return new SmartToolResult(true, "ok", "已按下 F 交互键");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：interact 执行失败");
            return new SmartToolResult(false, "exception", $"交互异常：{e.Message}");
        }
    }
}
