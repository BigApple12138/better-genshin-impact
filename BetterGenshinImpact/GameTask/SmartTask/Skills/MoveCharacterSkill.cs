using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// move_character：通用 3D 角色移动与视角转向技能，用于室内绕开桌椅/吧台/柱子或短距离微调站位。
/// 支持方向移动（W/A/S/D 及斜向）、分段平滑水平转视角、可选跳跃/冲刺，以及命中目标 NPC 的 F 提示时提前停步。
/// </summary>
public sealed class MoveCharacterSkill : ISmartSkill
{
    /// <summary>
    /// 允许的最短移动毫秒数。
    /// </summary>
    private const int MinDurationMs = 100;

    /// <summary>
    /// 允许的最长移动毫秒数。
    /// </summary>
    private const int MaxDurationMs = 3000;

    /// <summary>
    /// 默认移动毫秒数。
    /// </summary>
    private const int DefaultDurationMs = 800;

    /// <summary>
    /// 允许的最大水平转视角像素量绝对值。
    /// </summary>
    private const int MaxTurnPixels = 1200;

    /// <summary>
    /// 单次鼠标水平分步移动上限（像素），避免单帧大跨度甩视角导致相机丢帧。
    /// </summary>
    private const int TurnChunkPixels = 120;

    /// <summary>
    /// 分段转视角每步之间的延时（毫秒）。
    /// </summary>
    private const int TurnStepDelayMs = 30;

    /// <summary>
    /// 移动期间轮询对话/目标 F 提示的间隔（毫秒）。
    /// </summary>
    private const int PollIntervalMs = 120;

    /// <inheritdoc />
    public string Name => "move_character";

    /// <inheritdoc />
    public string Description => "在 3D 画面中短距移动角色或转动水平视角，适合绕开室内桌椅、吧台或转向寻找 NPC；参数 direction（forward/backward/left/right/forward_left/forward_right/none，默认 forward）、duration_ms（100~3000，默认 800）、turn_x（可选水平转视角像素，-1200~1200，正右负左）、jump（可选布尔）、sprint（可选布尔）、stop_on_target_f（可选目标 NPC 名称，检测到对应 F 提示立即停步）。结果码：ok / arrived_target。";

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

        var direction = (SmartArgumentReader.String(args, "direction") ?? "forward").Trim().ToLowerInvariant();
        var durationMs = SmartArgumentReader.Int(args, "duration_ms", MinDurationMs, MaxDurationMs, DefaultDurationMs);
        var turnX = SmartArgumentReader.Int(args, "turn_x", -MaxTurnPixels, MaxTurnPixels, 0);
        var jump = SmartArgumentReader.Bool(args, "jump", false);
        var sprint = SmartArgumentReader.Bool(args, "sprint", false);
        var stopOnTarget = (SmartArgumentReader.String(args, "stop_on_target_f") ?? string.Empty).Trim();

        var keys = ParseDirectionKeys(direction);
        var heldKeys = new List<User32.VK>();
        var shiftHeld = false;

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 先分段平滑转动水平视角（如有要求）
            if (turnX != 0)
            {
                foreach (var step in SplitTurnSteps(turnX))
                {
                    ct.ThrowIfCancellationRequested();
                    InputHub.Foreground.Mouse.MoveMouseBy(step, 0);
                    await runtime.Delay(TurnStepDelayMs, ct).ConfigureAwait(false);
                }
            }

            // 仅转视角不移动时直接返回
            if (keys.Length == 0)
            {
                TaskControl.Logger.LogInformation("智能 Agent：move_character 已转视角 turn_x={TurnX}", turnX);
                return new SmartToolResult(true, "ok", $"已水平转动视角 {turnX} 像素");
            }

            // 2. 按下方向键（及可选冲刺/跳跃）
            foreach (var key in keys)
            {
                InputHub.Foreground.Keyboard.KeyDown(key);
                heldKeys.Add(key);
            }

            if (sprint)
            {
                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_LSHIFT);
                shiftHeld = true;
            }

            if (jump)
            {
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_SPACE);
            }

            // 3. 按时间移动；若指定了 stop_on_target_f 则边走边检对话与目标 F 提示
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < durationMs)
            {
                ct.ThrowIfCancellationRequested();

                if (!string.IsNullOrEmpty(stopOnTarget))
                {
                    using var ra = runtime.CaptureToRectArea();
                    if (Bv.IsInTalkUi(ra))
                    {
                        return new SmartToolResult(true, "arrived_target", "移动过程中已进入对话界面，停止移动");
                    }

                    if (Bv.FindF(ra))
                    {
                        var lines = WalkToTrackedNpcSkill.ReadInteractPromptLines(ra);
                        var highlightMatches = lines.Count <= 1 || Bv.FindF(ra, System.Text.RegularExpressions.Regex.Escape(stopOnTarget));
                        if (highlightMatches && WalkToTrackedNpcSkill.MatchesTargetPrompt(lines, stopOnTarget, out var matched))
                        {
                            return new SmartToolResult(true, "arrived_target", $"移动途中已到达「{stopOnTarget}」面前（检测到 F 提示：{matched}）");
                        }
                    }
                }

                var remaining = (int)Math.Max(1, durationMs - sw.ElapsedMilliseconds);
                await runtime.Delay(Math.Min(PollIntervalMs, remaining), ct).ConfigureAwait(false);
            }

            TaskControl.Logger.LogInformation(
                "智能 Agent：move_character 完成（dir={Direction}, duration={Duration}ms, turn_x={TurnX}）",
                direction,
                durationMs,
                turnX);
            return new SmartToolResult(true, "ok", $"已向 {direction} 移动 {durationMs}ms（转视角 {turnX}）");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能 Agent：move_character 执行失败");
            return new SmartToolResult(false, "exception", $"移动异常：{e.Message}");
        }
        finally
        {
            if (shiftHeld)
            {
                InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
            }

            for (var i = heldKeys.Count - 1; i >= 0; i--)
            {
                InputHub.Foreground.Keyboard.KeyUp(heldKeys[i]);
            }
        }
    }

    /// <summary>
    /// 将方向字符串解析为需要按住的虚拟按键数组。
    /// </summary>
    /// <param name="direction">方向名。</param>
    /// <returns>按键数组（none 或非法值返回空数组）。</returns>
    public static User32.VK[] ParseDirectionKeys(string? direction)
    {
        return (direction ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "forward" or "w" => [User32.VK.VK_W],
            "backward" or "back" or "s" => [User32.VK.VK_S],
            "left" or "a" => [User32.VK.VK_A],
            "right" or "d" => [User32.VK.VK_D],
            "forward_left" or "wa" => [User32.VK.VK_W, User32.VK.VK_A],
            "forward_right" or "wd" => [User32.VK.VK_W, User32.VK.VK_D],
            "backward_left" or "sa" => [User32.VK.VK_S, User32.VK.VK_A],
            "backward_right" or "sd" => [User32.VK.VK_S, User32.VK.VK_D],
            _ => [],
        };
    }

    /// <summary>
    /// 将较大的水平鼠标转动量拆分为若干平滑小步，确保总和严格等于输入值。
    /// </summary>
    /// <param name="turnX">总水平像素转动量。</param>
    /// <returns>每一步的像素增量列表。</returns>
    public static IReadOnlyList<int> SplitTurnSteps(int turnX)
    {
        if (turnX == 0)
        {
            return [];
        }

        var steps = new List<int>();
        var remaining = turnX;
        var sign = Math.Sign(turnX);
        while (remaining != 0)
        {
            var chunk = Math.Min(Math.Abs(remaining), TurnChunkPixels) * sign;
            steps.Add(chunk);
            remaining -= chunk;
        }

        return steps;
    }
}
