using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoMapUnlock;

/// <summary>
/// walk_to_coordinate：基于小地图实时坐标与镜头朝向，闭环转向并朝 <see cref="SmartSkillSession.ObjectiveWorldPosition"/>
/// 移动（用于自动开图前往指定七天神像/传送锚点），遇到 F 交互提示、对话、敌人拦截或地形卡死提前停步交回模型。
/// </summary>
public sealed class WalkToCoordinateSkill : ISmartSkill
{
    private const int LoopDelayMs = 100;
    private const double ArrivedDistanceMeters = 12.0;
    private const double StallDistanceEpsilon = 1.5;
    private const double StallTimeoutMs = 5500;
    private const double MaxClimbMs = 6000;
    private const int HazardStreakLimit = 3;
    private const int MaxNoPositionLoops = 20;

    /// <inheritdoc />
    public string Name => "walk_to_coordinate";

    /// <inheritdoc />
    public string Description => "朝当前目标点（七天神像/锚点世界坐标）按小地图罗盘转向并前进；参数 seconds（1~15，默认 10）、sprint（默认 true）、stop_on_f（默认 true）、stop_on_enemy（默认 true）。结果码：arrived / f_prompt / in_talk_ui / enemy_nearby / progressed / terrain_blocked / no_position / no_objective / timeout。";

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

        var target = session.ObjectiveWorldPosition;
        if (target == null)
        {
            return new SmartToolResult(false, "no_objective", "未设置目标世界坐标");
        }

        var seconds = SmartArgumentReader.Int(args, "seconds", 1, 15, 10);
        var sprint = SmartArgumentReader.Bool(args, "sprint", true);
        var stopOnF = SmartArgumentReader.Bool(args, "stop_on_f", true);
        var stopOnEnemy = SmartArgumentReader.Bool(args, "stop_on_enemy", true);

        var sw = Stopwatch.StartNew();
        var maxMs = seconds * 1000.0;
        var wDown = false;
        var shiftDown = false;
        var noPosCount = 0;
        var climbMs = 0.0;
        var hazardStreak = 0;
        var lastHazardSeq = -1L;
        double? initialDist = null;
        double? lastDist = null;
        double? bestDist = null;
        var stallMs = 0.0;
        var lastLoopMs = 0.0;

        try
        {
            while (sw.Elapsed.TotalMilliseconds < maxMs)
            {
                ct.ThrowIfCancellationRequested();
                var nowMs = sw.Elapsed.TotalMilliseconds;
                var deltaMs = Math.Max(0, nowMs - lastLoopMs);
                lastLoopMs = nowMs;

                var live = session.PerceptionBus?.Latest;
                var hasFreshVision = live != null && live.IsVisionFresh(TimeSpan.FromMilliseconds(400));

                if (hasFreshVision)
                {
                    if (live!.UiState == SmartUiState.Talk)
                    {
                        return new SmartToolResult(true, "in_talk_ui", "已进入对话界面，请改用 auto_dialogue");
                    }

                    if (stopOnF && live.InteractionPromptVisible)
                    {
                        return new SmartToolResult(true, "f_prompt", "检测到 F 交互提示，请立刻查看画面并调用 interact 点亮或开箱");
                    }

                    if (stopOnEnemy && live.EnemyVisible)
                    {
                        return new SmartToolResult(true, "enemy_nearby", "检测到附近有敌人拦截，请先 auto_fight 清怪或侧移绕开");
                    }

                    // 攀爬与水域/深渊安全门，避免挂在绝壁爬空体力摔死或掉入深渊/深水
                    if (live.Motion == MotionStatus.Climb)
                    {
                        climbMs += deltaMs;
                        if (climbMs >= MaxClimbMs)
                        {
                            return new SmartToolResult(false, "terrain_blocked",
                                "持续攀爬超过 6 秒（前方可能是绝壁），已停步以免体力耗尽摔落；请绕行寻找坡道或跳过该点。");
                        }
                    }
                    else
                    {
                        climbMs = 0;
                    }

                    if (live.WaterAhead || live.VoidAhead)
                    {
                        // 按真实视觉帧序累加，避免主循环重复读同一帧快照把 3 帧防抖退化为单帧瞬触
                        if (live.FrameSequence != lastHazardSeq)
                        {
                            lastHazardSeq = live.FrameSequence;
                            hazardStreak++;
                            if (hazardStreak >= HazardStreakLimit)
                            {
                                return new SmartToolResult(false, "terrain_blocked",
                                    "前方检测到水域或悬崖/虚空，已停步以免坠落或溺水；请绕路或跳过该点。");
                            }
                        }
                    }
                    else
                    {
                        hazardStreak = 0;
                        lastHazardSeq = -1L;
                    }
                }
                else
                {
                    climbMs = 0;
                    hazardStreak = 0;
                    lastHazardSeq = -1L;
                    using var ra = runtime.CaptureToRectArea();
                    if (Bv.IsInTalkUi(ra))
                    {
                        return new SmartToolResult(true, "in_talk_ui", "已进入对话界面，请改用 auto_dialogue");
                    }

                    if (stopOnF && Bv.FindF(ra))
                    {
                        return new SmartToolResult(true, "f_prompt", "检测到 F 交互提示，请立刻查看画面并调用 interact 点亮或开箱");
                    }
                }

                // 仅信任新鲜的真实玩家坐标时间戳，避免黑雾区定位失败但追踪标可读时误用旧地图坐标
                var playerPos = live != null && live.IsPlayerPositionFresh(TimeSpan.FromSeconds(3))
                    ? live.PlayerPosition
                    : null;
                var cameraAngle = hasFreshVision ? live!.CameraAngle : null;
                var turnDeg = WalkTowardObjectiveSkill.ComputeCompassTurnDegrees(playerPos, target, cameraAngle);
                if (playerPos == null || !string.Equals(playerPos.MapName, target.MapName, StringComparison.OrdinalIgnoreCase))
                {
                    ReleaseKeys(ref wDown, ref shiftDown);
                    noPosCount++;
                    if (noPosCount >= MaxNoPositionLoops)
                    {
                        return new SmartToolResult(false, "no_position",
                            "当前处于黑雾区或暂无法识别小地图坐标，请结合截图用 move_character 朝神像红光/道路/开阔处推进。");
                    }

                    await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
                    continue;
                }

                noPosCount = 0;
                var dx = target.X - playerPos.X;
                var dy = target.Y - playerPos.Y;
                var dist = Math.Sqrt(dx * dx + dy * dy);
                initialDist ??= dist;
                lastDist = dist;

                if (dist <= ArrivedDistanceMeters)
                {
                    return new SmartToolResult(true, "arrived", $"已抵达目标坐标附近（约 {dist:0.#}m），请寻找 F 提示交互点亮。");
                }

                if (bestDist == null || dist < bestDist.Value - StallDistanceEpsilon)
                {
                    bestDist = dist;
                    stallMs = 0;
                }
                else if (wDown)
                {
                    stallMs += deltaMs;
                    if (stallMs >= StallTimeoutMs)
                    {
                        return new SmartToolResult(false, "terrain_blocked",
                            $"朝目标坐标前进时距离停滞在约 {dist:0}m，可能遇山壁/水域/建筑阻挡；请用 move_character 绕路、跳跃或跳过。");
                    }
                }

                if (turnDeg is { } deg)
                {
                    var mouseDx = WalkTowardObjectiveSkill.ComputeCompassMouseMoveX(deg, runtime.SystemInfo.DpiScale);
                    if (mouseDx != 0)
                    {
                        InputHub.Foreground.Mouse.MoveMouseBy(mouseDx, 0);
                    }

                    if (Math.Abs(deg) > 25.0)
                    {
                        ReleaseKeys(ref wDown, ref shiftDown);
                        await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                if (!wDown)
                {
                    InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                    wDown = true;
                }

                if (sprint && !shiftDown && dist > 20.0)
                {
                    InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_LSHIFT);
                    shiftDown = true;
                }
                else if (shiftDown && dist <= 20.0)
                {
                    InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                    shiftDown = false;
                }

                await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
            }

            if (initialDist.HasValue && lastDist.HasValue && lastDist.Value < initialDist.Value - 3.0)
            {
                return new SmartToolResult(true, "progressed",
                    $"未完全抵达，但距离由 {initialDist:0}m 缩短至 {lastDist:0}m。");
            }

            return new SmartToolResult(false, "timeout",
                lastDist.HasValue
                    ? $"在 {seconds} 秒内未到达目标（当前距目标约 {lastDist:0}m）。"
                    : $"在 {seconds} 秒内未到达目标。");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "自动开图：walk_to_coordinate 异常");
            return new SmartToolResult(false, "exception", $"坐标移动异常：{e.Message}");
        }
        finally
        {
            ReleaseKeys(ref wDown, ref shiftDown);
        }
    }

    private static void ReleaseKeys(ref bool wDown, ref bool shiftDown)
    {
        if (shiftDown)
        {
            try { InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT); }
            catch (Exception ex) { TaskControl.Logger.LogDebug(ex, "自动开图：释放 Shift 键失败"); }
            shiftDown = false;
        }

        if (wDown)
        {
            try { InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W); }
            catch (Exception ex) { TaskControl.Logger.LogDebug(ex, "自动开图：释放 W 键失败"); }
            wDown = false;
        }
    }
}
