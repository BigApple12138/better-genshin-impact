using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.I18n;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GuideRoute.Pointer;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// walk_toward_objective：实时闭环识别紫色追踪标记并调整视角向前行走，定时读取追踪距离与对话界面判断是否到达；
/// 支持按需冲刺（sprint）与近距离见 F 提示提前停止（stop_on_f），避免远距离路过薄荷/晶蝶/掉落物时误停；
/// 丢标记时先旋转视角扫视一圈，距离停滞时尝试跳跃脱困。
/// </summary>
public sealed class WalkTowardObjectiveSkill : ISmartSkill
{
    /// <summary>
    /// 允许的最短行走秒数。
    /// </summary>
    private const int MinSeconds = 1;

    /// <summary>
    /// 允许的最长行走秒数。
    /// </summary>
    private const int MaxSeconds = 15;

    /// <summary>
    /// 未提供 seconds 参数时的默认行走秒数。
    /// </summary>
    private const int DefaultSeconds = 8;

    /// <summary>
    /// 每轮截屏与转向后等待画面刷新的延时（毫秒）。
    /// </summary>
    private const int LoopDelayMs = 120;

    /// <summary>
    /// 未找到紫色追踪标记的累计次数上限（约 600ms），降低冲刺/跳跃/受击瞬间的误判。
    /// </summary>
    private const int LostMarkerThreshold = 5;

    /// <summary>
    /// 丢标记时水平扫视一圈的分段步数与单步鼠标水平移动量。
    /// </summary>
    private const int ScanSweepSteps = 8;
    private const int ScanSweepMoveX = 360;

    /// <summary>
    /// 两次读取追踪距离之间的间隔（毫秒）。
    /// </summary>
    private const int DistanceCheckIntervalMs = 500;

    /// <summary>
    /// 判定到达目标的追踪距离阈值（米）。
    /// </summary>
    private const double ArriveDistanceMeters = 5.0;

    /// <summary>
    /// 精确踩点模式（如地面压力石盘起点）的到达距离阈值（米）。
    /// </summary>
    private const double ExactArriveDistanceMeters = 0.5;

    /// <summary>
    /// 精确踩点模式进入短脉冲慢步逼近的距离阈值（米），防止奔跑反复跨过石盘。
    /// </summary>
    private const double PrecisionStepMaxDistanceMeters = 4.0;

    /// <summary>
    /// 精确踩点 arrival 后停稳等待踏板触发的延时（毫秒）。
    /// </summary>
    private const int ExactTriggerWaitMs = 1200;

    /// <summary>
    /// 精确踩点模式的最小限时（秒），避免模型传入 2s 刚转完视角就超时。
    /// </summary>
    private const int ExactReachMinSeconds = 5;

    /// <summary>
    /// 启用 stop_on_f 时，允许因 F 提示提前停下的最大追踪距离（米）；超过该距离视为路边薄荷/晶蝶并忽略。
    /// </summary>
    private const double StopOnFMaxDistanceMeters = 15.0;

    /// <summary>
    /// 行走中判定距离停滞触发跳跃/侧移脱困的间隔（毫秒）。
    /// </summary>
    private const double JumpUnstuckIntervalMs = 2200;

    /// <summary>
    /// 连续地形阻挡（距离与真实地图坐标均无有效推进）提前中止并返回 terrain_blocked 的阈值（毫秒）。
    /// </summary>
    private const double TerrainBlockedThresholdMs = 5500;

    /// <summary>
    /// 行走中检测误入攀爬/滑翔状态的采样间隔（毫秒）。
    /// </summary>
    private const double MotionCheckIntervalMs = 400;

    /// <summary>
    /// 连续误入攀爬并脱困的最大次数，超过则判定地形不可直走并返回 terrain_blocked。
    /// </summary>
    private const int MaxClimbEscapeAttempts = 3;

    /// <summary>
    /// 单次行走累计攀爬时长上限（毫秒），超过判定高墙不可爬，避免爬-坠无限循环。
    /// </summary>
    private const double MaxClimbMs = 20000;

    /// <summary>
    /// 小地图实时提瓦特坐标采样间隔（毫秒）。
    /// </summary>
    private const double PositionCheckIntervalMs = 1000;

    /// <summary>
    /// 判定真实坐标有有效位移的最小阈值（提瓦特坐标系单位）。
    /// </summary>
    private const double MinWorldDisplacement = 3.5;

    /// <summary>
    /// 按 V 重新开启任务追踪后等待标记出现的延时（毫秒）。
    /// </summary>
    private const int NavigationWaitMs = 1500;

    /// <summary>
    /// 判定“趋于对齐”的转动量绝对值上限：小于该值才按住 W 前进。
    /// </summary>
    private const int AlignedMoveThreshold = 50;

    /// <summary>
    /// 偏差较小时的最小转动量（与旧自动追踪一致，避免微调无响应）。
    /// </summary>
    private const int MinMoveStep = 10;

    /// <inheritdoc />
    public string Name => "walk_toward_objective";

    /// <inheritdoc />
    public string Description => "朝当前追踪标记调整视角并向前行走，结合小地图实时坐标监测地形阻挡；进入对话或距离 ≤5m 提前结束，遇山崖/河流卡死提前返回 terrain_blocked 并标记当前传送点不可达；参数 seconds（1~15，默认 8）、sprint（可选布尔，默认 false）、stop_on_f（可选布尔，默认 false）、exact_reach（可选布尔，精确踩点到 0.5m 并停稳等待踏板触发，未开始的限时挑战会自动启用）。结果码：arrived / in_area（已进入委托区域圈内，直接 auto_fight）/ progressed / terrain_blocked / lost_marker / timeout。";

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

        // seconds 由代码截断到 1~15，避免模型传入过大数值
        var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        var sprint = SmartArgumentReader.Bool(args, "sprint", false);
        var stopOnF = SmartArgumentReader.Bool(args, "stop_on_f", false);
        var targetNameArg = (SmartArgumentReader.String(args, "target_name") ?? string.Empty).Trim();
        var exactReach = SmartArgumentReader.Bool(args, "exact_reach", false);
        var tracker = new TrackerReader();

        try
        {
            ct.ThrowIfCancellationRequested();

            // 0. 已身处委托区域圈内：追踪栏不再显示距离、屏幕紫标也会消失（只剩小地图圆圈），
            //    此时不能按 V（可能关掉追踪）也不能当作“丢标记”，应直接交给战斗/交互技能在圈内索敌
            //    OCR 偶发漏读距离也会表现为“无距离”，所以隔一小段时间用新截图再确认一次，两次都无距离才认定
            var initialTracker = ReadTrackerOnce(runtime, tracker, session, useLive: true);
            if (IsInsideObjectiveArea(initialTracker))
            {
                await runtime.Delay(400, ct).ConfigureAwait(false);
                initialTracker = ReadTrackerOnce(runtime, tracker, session, useLive: false);
                if (IsInsideObjectiveArea(initialTracker))
                {
                    return new SmartToolResult(true, "in_area", InAreaMessage);
                }
            }

            // 1. 仅当追踪栏没有任务文字且看不到标记时才按 V 开启追踪；
            //    已有追踪文字说明追踪已开启，只是标记在背后或被遮挡，此时按 V 反而会关闭追踪
            if (!exactReach && IsTimedChallengeStart(initialTracker?.Text))
            {
                exactReach = true;
            }
            if (exactReach && seconds < ExactReachMinSeconds)
            {
                seconds = ExactReachMinSeconds;
            }
            if (string.IsNullOrWhiteSpace(initialTracker?.Text) && !HasBlueTrackPoint(runtime))
            {
                InputHub.Foreground.SimulateAction(GIActions.QuestNavigation);
                await runtime.Delay(NavigationWaitMs, ct);
            }

            var stopwatch = Stopwatch.StartNew();
            var totalMs = seconds * 1000;
            var wDown = false;
            var shiftDown = false;
            var lostCount = 0;
            var scannedForMarker = false;
            double? initialDistance = null;
            double? lastDistance = null;
            double? lastProgressDistance = null;
            MapCoordinate? anchorWorldPos = null;
            MapCoordinate? lastWorldPos = null;
            var wStallMs = 0d;
            var lastLoopMs = 0d;
            var lastUnstuckStallMs = 0d;
            var markerLostMs = 0d;
            var unstuckAttempts = 0;
            var nextDistanceCheckMs = 0d;
            var nextPositionCheckMs = 0d;
            TrackerObservation? latestTracker = initialTracker;
            double lastFVerifyMs = -1000;
            bool lastFVerifiedMatch = false;
            double nearNoFMs = 0d;
            double lastLoopElapsedMs = 0d;
            var inAreaLostCount = 0;
            var nextMotionCheckMs = 0d;
            var climbEscapeAttempts = 0;
            var hazardReorientCount = 0;
            var gateAllowSprint = false;
            var fbWaterStreak = 0;
            var fbVoidStreak = 0;
            var climbMs = 0d;
            var lastGateMs = 0d;
            var gateChecks = 0;
            var startedInWater = false;
            var dryFrames = 0;
            var compassBlindMs = 0d;
            const double maxCompassBlindMs = 3000d;
            // 无大地图坐标时（室内/地下/未加载底图）复用上游 MiniMapPairMatcher 监测小地图 SIFT 位移防卡死
            using var miniMapMotion = new MiniMapMotionDetector();
            var miniMapStallAnchor = false;
            var nextMiniMapMotionCheckMs = 0d;
            const double miniMapMotionCheckIntervalMs = 600d;
            // F 交互限速：贴近后每帧都按 F 会反复开关对话/交互，限制最小间隔避免抖动
            var lastFPressMs = -1000d;
            // 战斗内短贴近受阻不应拉黑传送点（围栏小障碍），由调用方传 mark_teleport_blocked=false
            var markTeleportOnBlocked = SmartArgumentReader.Bool(args, "mark_teleport_blocked", true);
            string BlockedHint() => markTeleportOnBlocked
                ? MarkCurrentTeleportBlockedAndBuildHint(session, initialDistance, lastDistance)
                : "请结合截图小地图道路/桥梁/水面绕行，或改用其它传送点。";

            try
            {
                // 2. 限时闭环（眼手并发）：优先零阻塞读取后台 LivePerceptionBus 的实时 OCR/坐标/界面快照，
                //    不再在按键循环里同步跑 OCR 拖卡；若后台 OCR 暂未新鲜则按间隔懒抓兜底帧，绝不静默失明
                while (stopwatch.Elapsed.TotalMilliseconds < totalMs)
                {
                    ct.ThrowIfCancellationRequested();
                    var live = session.PerceptionBus?.Latest;
                    var isLiveVisionFresh = live != null && live.IsVisionFresh(TimeSpan.FromMilliseconds(350));
                    // 仅在总线确认为可操作主界面时才信任其 MarkerCenterX/安全门/运动状态，
                    // 防止非主界面下总线发布的 MarkerCenterX=null 饿死本帧兜底检测
                    var hasFreshLiveVision = isLiveVisionFresh && live!.UiState == SmartUiState.MainUi;
                    var hasFreshLiveOcr = live != null
                                          && live.UiState == SmartUiState.MainUi
                                          && live.IsOcrFresh(TimeSpan.FromMilliseconds(2500))
                                          && live.Tracker != null;

                    // 2.1 已进入对话界面：无条件立即停止前进
                    if (isLiveVisionFresh && live!.UiState == SmartUiState.Talk)
                    {
                        return new SmartToolResult(true, "arrived", "行走过程中已进入对话界面，停止前进");
                    }

                    var elapsedMs = stopwatch.Elapsed.TotalMilliseconds;
                    var loopStepMs = Math.Max(0d, elapsedMs - lastLoopElapsedMs);
                    lastLoopElapsedMs = elapsedMs;
                    var isDialogueGoal = CommissionIntentClassifier.Classify(latestTracker?.Text) == CommissionIntent.Dialogue;
                    var needFallbackOcrFrame = !hasFreshLiveOcr && (elapsedMs >= nextDistanceCheckMs || elapsedMs >= nextPositionCheckMs);
                    using var ra = (!hasFreshLiveVision || needFallbackOcrFrame) ? runtime.CaptureToRectArea() : null;
                    // 当前运动态/高处判定：供丢标豁免、转向钳制、enemy_visible 暂缓共用
                    var climbingNow = (hasFreshLiveVision ? live!.Motion
                        : (ra != null ? Bv.GetMotionStatus(ra) : MotionStatus.Normal)) == MotionStatus.Climb;
                    var highPlaceNow = IsHighPlace(latestTracker?.Text, config.OtherConfig.GameCultureInfoName);
                    if (ra != null && Bv.IsInTalkUi(ra))
                    {
                        return new SmartToolResult(true, "arrived", "行走过程中已进入对话界面，停止前进");
                    }

                    // 2.12 移动安全门（移植 Freefall 安全门+离线快决策）：优先读眼睛总线 10Hz 快照做反射，
                    //      总线不新鲜时才低频截屏兜底，避免重复截屏；眼睛看到的水/悬崖/攀爬/滑翔立刻作用于手
                    if (hasFreshLiveVision || elapsedMs >= nextMotionCheckMs)
                    {
                        var gateDelta = elapsedMs - lastGateMs;
                        lastGateMs = elapsedMs;
                        MotionStatus gateMotion;
                        bool gateWater, gateVoid;
                        if (hasFreshLiveVision)
                        {
                            gateMotion = live!.Motion;
                            gateWater = live.WaterAhead;
                            gateVoid = live.VoidAhead;
                            fbWaterStreak = 0;
                            fbVoidStreak = 0;
                        }
                        else
                        {
                            nextMotionCheckMs = elapsedMs + MotionCheckIntervalMs;
                            using var motionCapture = ra == null ? runtime.CaptureToRectArea() : null;
                            var motionRa = ra ?? motionCapture;
                            if (motionRa == null)
                            {
                                gateMotion = MotionStatus.Normal;
                                gateWater = false;
                                gateVoid = false;
                            }
                            else
                            {
                                gateMotion = Bv.GetMotionStatus(motionRa);
                                // 兜底探测同样两帧确认，与总线消抖语义一致，避免单帧误报
                                var (wRaw, vRaw) = LocomotionSafetyGate.ProbeForward(motionRa.SrcMat);
                                fbWaterStreak = wRaw ? fbWaterStreak + 1 : 0;
                                fbVoidStreak = vRaw ? fbVoidStreak + 1 : 0;
                                gateWater = fbWaterStreak >= 2;
                                gateVoid = fbVoidStreak >= 2;
                            }
                        }

                        {
                            var motion = gateMotion;
                            var waterAhead = gateWater;
                            var voidAhead = gateVoid;
                            // 开走前两帧若左右两侧底部采样带均为水面且非飞行/攀爬，说明角色真在水中，放行水面拦截以允许游回岸边；
                            // 单侧见水（如站岸边面朝湖水）不置位，保留水面拦截；连续多帧无水说明已上岸，重新恢复拦截
                            gateChecks++;
                            if (gateChecks <= 2 && waterAhead && motion == MotionStatus.Normal)
                            {
                                using var waterCheckRa = ra == null ? runtime.CaptureToRectArea() : null;
                                var checkMat = (ra ?? waterCheckRa)?.SrcMat;
                                if (checkMat != null && LocomotionSafetyGate.IsSurroundedByWater(checkMat))
                                {
                                    startedInWater = true;
                                    dryFrames = 0;
                                }
                            }
                            else if (!waterAhead)
                            {
                                if (startedInWater && ++dryFrames >= 3)
                                {
                                    startedInWater = false;
                                }
                            }
                            else
                            {
                                dryFrames = 0;
                            }

                            var allowWater = startedInWater || IsWaterTraversalAllowed(latestTracker?.Text, session.ActiveCommissionTitle);
                            var highPlace = IsHighPlace(latestTracker?.Text, config.OtherConfig.GameCultureInfoName);
                            var verdict = LocomotionSafetyGate.Decide(
                                inFocus: true,
                                motion: motion,
                                waterAhead: waterAhead,
                                voidAhead: voidAhead,
                                // 停滞交给下方侧移/terrain_blocked 逻辑裁决，安全门只管环境危险，避免双重裁决互相抵消
                                stalled: false,
                                distance: lastDistance,
                                highPlace: highPlace,
                                hazardCount: hazardReorientCount,
                                currentlySprinting: shiftDown,
                                nearTarget: lastDistance is <= 8,
                                allowWater: allowWater);

                            // 高处目标攀爬登顶视为有效推进，重置停滞计时，避免爬墙时被误判 terrain_blocked；
                            // 但累计攀爬时长超限（不可爬高墙反复爬-坠）则判定地形不可直走，避免无限循环烧预算
                            if (gateMotion == MotionStatus.Climb && highPlace)
                            {
                                wStallMs = 0;
                                lastUnstuckStallMs = 0;
                                climbMs += gateDelta; // 按真实间隔累计，避免总线新鲜时高频tick虚增3倍
                                if (climbMs > MaxClimbMs)
                                {
                                    var climbHint = BlockedHint();
                                    return new SmartToolResult(false, "terrain_blocked",
                                        $"累计攀爬超过 {MaxClimbMs / 1000}s 仍未登顶，前方高墙不可爬，停止硬爬。{climbHint}");
                                }
                            }

                            switch (verdict)
                            {
                                case LocomotionSafetyGate.Verdict.Pause:
                                    ReleaseMovementKeys(ref wDown, ref shiftDown);
                                    nextMotionCheckMs = elapsedMs + MotionCheckIntervalMs;
                                    await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
                                    continue;

                                case LocomotionSafetyGate.Verdict.Plunge:
                                    // 已在空中/滑翔：不能按 X 取消滑翔（会直坠摔死），改用下落攻击安全落地
                                    ReleaseMovementKeys(ref wDown, ref shiftDown);
                                    InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                                    await runtime.Delay(300, ct).ConfigureAwait(false);
                                    continue;

                                case LocomotionSafetyGate.Verdict.ExitClimb:
                                    climbEscapeAttempts++;
                                    ReleaseMovementKeys(ref wDown, ref shiftDown);
                                    InputHub.Foreground.SimulateAction(GIActions.Drop);
                                    await runtime.Delay(120, ct).ConfigureAwait(false);
                                    InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_S);
                                    try
                                    {
                                        await runtime.Delay(500, ct).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_S);
                                    }

                                    var climbTurn = climbEscapeAttempts % 2 == 1 ? -350 : 350;
                                    InputHub.Foreground.Mouse.MoveMouseBy((int)(climbTurn * runtime.SystemInfo.DpiScale), 0);
                                    TaskControl.Logger.LogInformation("智能委托：行走误入攀爬，已退出并改向（第 {Count} 次）", climbEscapeAttempts);
                                    if (climbEscapeAttempts >= MaxClimbEscapeAttempts)
                                    {
                                        var climbHint = BlockedHint();
                                        return new SmartToolResult(false, "terrain_blocked",
                                            $"多次误入攀爬，前方山壁/障碍不可直走，停止直线硬冲。{climbHint}");
                                    }

                                    continue;

                                case LocomotionSafetyGate.Verdict.StopReorient:
                                    hazardReorientCount++;
                                    ReleaseMovementKeys(ref wDown, ref shiftDown);
                                    // 重置停滞计时，给改向后的重新推进一个完整窗口，避免立即再次判停滞
                                    wStallMs = 0;
                                    lastUnstuckStallMs = 0;
                                    var hazardTurn = hazardReorientCount % 2 == 1 ? -420 : 420;
                                    InputHub.Foreground.Mouse.MoveMouseBy((int)(hazardTurn * runtime.SystemInfo.DpiScale), 0);
                                    // 侧移一步真正绕开障碍，而非只转视角
                                    var sideKey = hazardReorientCount % 2 == 1 ? User32.VK.VK_A : User32.VK.VK_D;
                                    InputHub.Foreground.Keyboard.KeyDown(sideKey);
                                    try
                                    {
                                        await runtime.Delay(400, ct).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        InputHub.Foreground.Keyboard.KeyUp(sideKey);
                                        miniMapMotion.Reset();
                                    }
                                    TaskControl.Logger.LogInformation(
                                        "智能委托：安全门拦截（水={Water} 深渊={Void}），停步侧移改向（第 {Count} 次）",
                                        waterAhead, voidAhead, hazardReorientCount);
                                    if (hazardReorientCount >= LocomotionSafetyGate.MaxHazardReorient)
                                    {
                                        var hazardHint = BlockedHint();
                                        return new SmartToolResult(false, "terrain_blocked",
                                            $"前方水面/悬崖/障碍多次拦截，不可直走，停止直线硬冲。{hazardHint}");
                                    }

                                    await runtime.Delay(200, ct).ConfigureAwait(false);
                                    continue;

                                default:
                                    gateAllowSprint = verdict == LocomotionSafetyGate.Verdict.Sprint;
                                    break;
                            }
                        }
                    }

                    var deltaMs = Math.Max(0d, elapsedMs - lastLoopMs);
                    lastLoopMs = elapsedMs;
                    // 仅在实际按住 W 前进时累计停滞时长，避免转向或环视扫标期间误触发 terrain_blocked
                    if (wDown)
                    {
                        wStallMs += deltaMs;
                    }

                    // 2.15 实时提瓦特坐标：优先读后台感知总线零耗时快照，否则按间隔同步采样一次
                    MapCoordinate? worldPos = null;
                    if (hasFreshLiveOcr && !live!.FogBlocked && live.PlayerPosition != null)
                    {
                        worldPos = live.PlayerPosition;
                    }
                    else if (live?.FogBlocked == true)
                    {
                        lastWorldPos = null;
                    }
                    else if (ra != null && elapsedMs >= nextPositionCheckMs)
                    {
                        nextPositionCheckMs = elapsedMs + PositionCheckIntervalMs;
                        worldPos = GameObserver.TryLocatePlayer(ra, config);
                    }

                    if (worldPos != null)
                    {
                        miniMapStallAnchor = false;
                        lastWorldPos = worldPos;
                        session.LastPlayerPosition = worldPos;
                        if (anchorWorldPos == null)
                        {
                            anchorWorldPos = worldPos;
                        }
                        else if (Math.Sqrt((worldPos.X - anchorWorldPos.X) * (worldPos.X - anchorWorldPos.X) + (worldPos.Y - anchorWorldPos.Y) * (worldPos.Y - anchorWorldPos.Y)) >= MinWorldDisplacement)
                        {
                            anchorWorldPos = worldPos;
                            wStallMs = 0d;
                            lastUnstuckStallMs = 0d;
                            unstuckAttempts = 0;
                        }
                    }
                    else if (wDown && elapsedMs >= nextMiniMapMotionCheckMs)
                    {
                        // 大地图定位失败时（如地下洞穴/室内/加载滞后）用相邻两帧小地图 SIFT 位移判断是否真实推进；
                        // LivePerceptionBus 视觉与 OCR 均新鲜时 ra 为 null，此处按 600ms 间隔懒截一帧
                        nextMiniMapMotionCheckMs = elapsedMs + miniMapMotionCheckIntervalMs;
                        using var ownMmRa = ra == null ? runtime.CaptureToRectArea() : null;
                        var mmSample = miniMapMotion.Update(ra ?? ownMmRa!);
                        if (mmSample.Matched)
                        {
                            if (mmSample.DisplacementPixels >= MiniMapMotionDetector.ProgressDisplacementPixels)
                            {
                                miniMapStallAnchor = false;
                                wStallMs = 0d;
                                lastUnstuckStallMs = 0d;
                                unstuckAttempts = 0;
                            }
                            else if (mmSample.DisplacementPixels < MiniMapMotionDetector.StallDisplacementPixels)
                            {
                                miniMapStallAnchor = true;
                            }
                        }
                    }

                    // 2.2 追踪距离与地形阻挡检测：优先读后台异步 OCR 结果，完全不阻塞前进与转向
                    TrackerObservation? observation = null;
                    var shouldEvaluateDistance = hasFreshLiveOcr || elapsedMs >= nextDistanceCheckMs;
                    if (shouldEvaluateDistance)
                    {
                        if (hasFreshLiveOcr)
                        {
                            observation = live!.Tracker;
                        }
                        else if (ra != null)
                        {
                            nextDistanceCheckMs = elapsedMs + DistanceCheckIntervalMs;
                            observation = tracker.Read(ra, session.MarkerMode);
                        }

                        if (observation != null)
                        {
                            latestTracker = observation;
                            isDialogueGoal = CommissionIntentClassifier.Classify(latestTracker.Text) == CommissionIntent.Dialogue;
                            if (!exactReach && IsTimedChallengeStart(observation.Text))
                            {
                                exactReach = true;
                                totalMs = Math.Max(totalMs, ExactReachMinSeconds * 1000);
                            }
                            if (exactReach && CommissionIntentClassifier.IsActiveTimedChallenge(observation.Text))
                            {
                                ReleaseMovementKeys(ref wDown, ref shiftDown);
                                return new SmartToolResult(true, "arrived",
                                    "已踏上起点机关并开启限时挑战倒计时，请立刻疾跑冲向终点");
                            }
                        }

                        if (observation?.DistanceMeters is { } distance)
                        {
                            lastDistance = distance;
                            initialDistance ??= distance;
                            // 对话/交互意图需贴近到 F 范围(~2m)才算到达；精确踩点（压力石盘起点）需走到 ≤0.5m
                            var arriveThreshold = isDialogueGoal ? 0.5 : ResolveArriveThreshold(stopOnF || isDialogueGoal, exactReach);
                            if (distance <= arriveThreshold)
                            {
                                if (exactReach)
                                {
                                    ReleaseMovementKeys(ref wDown, ref shiftDown);
                                    await runtime.Delay(ExactTriggerWaitMs, ct).ConfigureAwait(false);
                                    var afterWait = ReadTrackerOnce(runtime, tracker, session, useLive: false);
                                    if (afterWait == null)
                                    {
                                        // 踏上石盘瞬间特效可能遮挡派蒙图标，短暂延时后再确认一次
                                        await runtime.Delay(300, ct).ConfigureAwait(false);
                                        afterWait = ReadTrackerOnce(runtime, tracker, session, useLive: false);
                                    }
                                    if (CommissionIntentClassifier.IsActiveTimedChallenge(afterWait?.Text))
                                    {
                                        return new SmartToolResult(true, "arrived",
                                            "已踏上起点机关并开启限时挑战倒计时，请立刻疾跑冲向终点");
                                    }

                                    return new SmartToolResult(true, "arrived",
                                        $"已精确抵达目标点（追踪距离 {distance:0.#}m）并停留等待机关触发");
                                }

                                if (!isDialogueGoal)
                                {
                                    return new SmartToolResult(true, "arrived", $"已到达目标附近（追踪距离 {distance:0.#}m）");
                                }
                            }

                            if (lastProgressDistance == null || distance < lastProgressDistance.Value - 1.5)
                            {
                                lastProgressDistance = distance;
                                wStallMs = 0d;
                                lastUnstuckStallMs = 0d;
                                unstuckAttempts = 0;
                                hazardReorientCount = 0; // 有真实推进时清零危险改向计数，避免累计误判 terrain_blocked
                            }
                            else if (wDown && wStallMs >= TerrainBlockedThresholdMs)
                            {
                                // 连续按住 W 超过 5.5 秒且距离与地图坐标均无有效推进：判定被山崖/河流/城墙阻挡
                                var isNearDialogueBlock = isDialogueGoal && distance <= 8;
                                var nextHint = isNearDialogueBlock
                                    ? "近距长椅/柱体阻挡，请勿换传送点；改用 walk_to_tracked_npc 绕近或用 move_character 侧移绕到 NPC 正面。"
                                    : BlockedHint();
                                var posNote = lastWorldPos != null
                                    ? $"当前坐标 ({lastWorldPos.X:0.#},{lastWorldPos.Y:0.#})"
                                    : $"当前追踪距离 {distance:0.#}m";
                                var blockCode = isNearDialogueBlock ? "nearby_obstacle" : "terrain_blocked";
                                return new SmartToolResult(false, blockCode,
                                    $"连续前进超过 5.5 秒未推进（{posNote}），疑似被山崖、河流或障碍物阻挡，停止直线硬冲。{nextHint}");
                            }
                            else if (wDown && wStallMs >= JumpUnstuckIntervalMs
                                     && wStallMs - lastUnstuckStallMs >= JumpUnstuckIntervalMs)
                            {
                                unstuckAttempts++;
                                lastUnstuckStallMs = wStallMs;
                                var isHighPlace = highPlaceNow;
                                if (isHighPlace && unstuckAttempts <= 1)
                                {
                                    // 高处目标第 1 次停滞(2.2s)跳跃翻越栏杆/台阶；第 2 次(4.4s)仍卡住（如卡矮石）在 5.5s 早停前转侧移绕障
                                    InputHub.Foreground.SimulateAction(GIActions.Jump);
                                    miniMapMotion.Reset();
                                }
                                else
                                {
                                    // 距离长时间未缩短：停步并左右侧移绕障，避免按住 W+Space 沿山壁向上攀爬
                                    ReleaseMovementKeys(ref wDown, ref shiftDown);
                                    var strafeKey = unstuckAttempts % 2 == 1 ? User32.VK.VK_A : User32.VK.VK_D;
                                    InputHub.Foreground.Keyboard.KeyDown(strafeKey);
                                    try
                                    {
                                        await runtime.Delay(650, ct).ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        InputHub.Foreground.Keyboard.KeyUp(strafeKey);
                                        miniMapMotion.Reset();
                                    }
                                }
                            }
                        }
                        else if (wDown && (anchorWorldPos != null || miniMapStallAnchor) && wStallMs >= TerrainBlockedThresholdMs)
                        {
                            // 即使 OCR 未读到距离，只要持续按住 W 且小地图真实坐标或帧间 SIFT 位移连续 5.5 秒无有效推进，同样触发地形阻挡早停
                            var nextHint = BlockedHint();
                            var posNote = lastWorldPos != null
                                ? $"当前坐标 ({lastWorldPos.X:0.#},{lastWorldPos.Y:0.#})"
                                : (miniMapStallAnchor ? "小地图画面位移停滞" : "地图坐标停滞");
                            return new SmartToolResult(false, "terrain_blocked",
                                $"连续前进超过 5.5 秒地图坐标无有效移动（{posNote}），疑似被山崖、河流或障碍物阻挡，停止直线硬冲。{nextHint}");
                        }
                    }

                    // 2.3 仅在显式启用 stop_on_f 且距离 ≤15m（或距离未知）时才因 F 提示提前停止
                    var hasF = hasFreshLiveVision ? live!.InteractionPromptVisible : (ra != null && Bv.FindF(ra));
                    var effectiveStopOnF = stopOnF || isDialogueGoal;
                    if (ShouldStopOnF(effectiveStopOnF, lastDistance) && hasF)
                    {
                        if (!isDialogueGoal)
                        {
                            return new SmartToolResult(true, "arrived", "目标附近已检测到 F 交互提示，停止前进");
                        }

                        const int verifyInterval = 900;
                        if (elapsedMs - lastFVerifyMs >= verifyInterval)
                        {
                            lastFVerifyMs = elapsedMs;
                            lastFVerifiedMatch = false;
                            using var fCap = runtime.CaptureToRectArea();
                            var npcName = targetNameArg;
                            if (string.IsNullOrEmpty(npcName))
                            {
                                GameObserver.TryExtractDialogueNpcName(latestTracker?.Text, out npcName);
                            }

                            if (!string.IsNullOrEmpty(npcName))
                            {
                                lastFVerifiedMatch = Bv.FindF(fCap, System.Text.RegularExpressions.Regex.Escape(npcName));
                            }
                        }

                        if (lastFVerifiedMatch)
                        {
                            return new SmartToolResult(true, "arrived", "目标附近已检测到高亮的目标 NPC F 对话提示，停止前进");
                        }
                    }

                    if (isDialogueGoal && !exactReach)
                    {
                        if (lastDistance is <= 2.5)
                        {
                            nearNoFMs += loopStepMs;
                            if (nearNoFMs >= 2500)
                            {
                                ReleaseMovementKeys(ref wDown, ref shiftDown);
                                return new SmartToolResult(false, "nearby_no_target_f",
                                    "已贴近至约 2.5m 内 2.5 秒仍未出现目标 NPC 的高亮 F 提示（可能被桌椅/柱体遮挡），已停车避免顶撞；请用 walk_to_tracked_npc 绕近或用 move_character 侧移到 NPC 正面");
                            }
                        }
                        else
                        {
                            nearNoFMs = 0d;
                        }
                    }

                    // 2.4 战斗意图下眼睛看到敌人血条且已接近：提前交回大脑切自动战斗，闭合"眼→脑"事件
                    // 攀爬中、限时跑酷/倒计时挑战中，或拆塔类远距（>10m）途中暂缓，避免被路边小怪急刹打断
                    if (hasFreshLiveVision && live!.EnemyVisible && !climbingNow
                        && ShouldInterruptForVisibleEnemy(latestTracker?.Text, session.ActiveCommissionKnowledge?.Category, lastDistance))
                    {
                        ReleaseMovementKeys(ref wDown, ref shiftDown);
                        return new SmartToolResult(true, "enemy_visible", "行进中检测到敌人血条且已接近，交回自动战斗");
                    }

                    var centerX = hasFreshLiveVision ? live!.MarkerCenterX : (ra != null ? FindBlueTrackPointCenterX(ra, session.MarkerMode) : null);
                    var frameWidth = hasFreshLiveVision ? live!.FrameWidth : (ra?.Width ?? 1920);

                    // 近距兜底：脚前 ≤10m 或精确踩点时，任务菱形标记常落入屏幕中央角色屏蔽框；
                    // 仅当下方 OCR 确实读到距离数字时才采纳，防止把角色服饰误当成标记
                    if (centerX == null && (exactReach || lastDistance is <= 10.0))
                    {
                        using var ownProbeRa = ra == null ? runtime.CaptureToRectArea() : null;
                        var probeRa = ra ?? ownProbeRa!;
                        if (QuestMarkerDetector.FindPixelCenter(probeRa, ignoreCharacterBodyMask: true, mode: session.MarkerMode) is { } fallbackCenter
                            && TrackerReader.TryReadMarkerDistance(probeRa, fallbackCenter) != null)
                        {
                            centerX = fallbackCenter.X;
                            frameWidth = probeRa.Width;
                        }
                    }

                    // 近距黄/蓝标兜底：部分多阶段委托（如「新的风暴尚未出现」第 2 阶段）进入后标点转为黄色，
                    // 仅在追踪距离 ≤ 120m 且该标旁距离与追踪距离误差 ≤ 25m 时采纳，避免被无关任务标劫持
                    if (centerX == null && session.MarkerMode == QuestMarkerMode.CommissionPurple && lastDistance is > 0 and <= 120.0)
                    {
                        using var ownAltRa = ra == null ? runtime.CaptureToRectArea() : null;
                        var altRa = ra ?? ownAltRa!;
                        if (QuestMarkerDetector.FindPixelCenter(altRa, ignoreCharacterBodyMask: false, mode: QuestMarkerMode.All) is { } altCenter
                            && IsVerifiedFallbackMarkerDistance(lastDistance, TrackerReader.TryReadMarkerDistance(altRa, altCenter)))
                        {
                            centerX = altCenter.X;
                            frameWidth = altRa.Width;
                            TaskControl.Logger.LogDebug("智能委托：近距未见紫标，已通过距离校验采纳替代任务标（x={X:0}，追踪={Dist:0}m）", altCenter.X, lastDistance);
                        }
                    }

                    if (centerX == null)
                    {
                        // 贴墙攀爬时紫标常超出屏幕上缘：保持 W 续爬，豁免丢标计数/扫视，避免打断登顶
                        if (climbingNow && highPlaceNow)
                        {
                            if (!wDown)
                            {
                                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                                wDown = true;
                            }
                            lostCount = 0;
                            markerLostMs = 0;
                            await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
                            continue;
                        }
                        // 追踪栏无距离 + 紫标消失 = 已进入委托区域圈内（连续 3 次确认，避免 OCR 偶发漏读距离）
                        // 此前读到过远距离（> InAreaMaxLastDistanceMeters）时，“无距离”更可能是 OCR 漏读，不判定为圈内
                        if (IsInsideObjectiveArea(latestTracker)
                            && (lastDistance == null || lastDistance <= InAreaMaxLastDistanceMeters)
                            && ++inAreaLostCount >= 3)
                        {
                            ReleaseMovementKeys(ref wDown, ref shiftDown);
                            return new SmartToolResult(true, "in_area", InAreaMessage);
                        }

                        // 罗盘精准导向：无紫标但已知同图玩家/目标坐标及小地图镜头朝向时，直接按相对转角转头对准或短距离续走，
                        // 避免背对目标或紫标被草木短暂遮挡时原地盲扫 360°（按真实时间上限 3s 防止目标坐标过期无限盲走）
                        var compassTurn = ComputeCompassTurnDegrees(
                            lastWorldPos ?? session.LastPlayerPosition,
                            session.ObjectiveWorldPosition,
                            hasFreshLiveVision ? live!.CameraAngle : null);
                        if (compassTurn is { } turnDeg && compassBlindMs < maxCompassBlindMs)
                        {
                            compassBlindMs += deltaMs;
                            lostCount = 0;
                            markerLostMs = 0d;
                            // 盲导转向期间不算停滞，避免离开支路后一次性累加误报 terrain_blocked
                            wStallMs = 0d;
                            lastUnstuckStallMs = 0d;
                            var mouseDx = ComputeCompassMouseMoveX(turnDeg, runtime.SystemInfo.DpiScale);
                            if (mouseDx != 0)
                            {
                                InputHub.Foreground.Mouse.MoveMouseBy(mouseDx, 0);
                            }

                            if (Math.Abs(turnDeg) > 22.0)
                            {
                                ReleaseMovementKeys(ref wDown, ref shiftDown);
                            }
                            else
                            {
                                if (shiftDown)
                                {
                                    InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                                    shiftDown = false;
                                }
                                if (!wDown)
                                {
                                    InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                                    wDown = true;
                                }
                            }

                            await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
                            lastLoopMs = stopwatch.Elapsed.TotalMilliseconds;
                            continue;
                        }

                        if (wDown)
                        {
                            markerLostMs += deltaMs;
                        }

                        // 下坡/跳跃期间紫标常短暂沉到屏幕底边：用独立连续丢标时长（≤1.8s）与距离未反增校验，避免盲跑过头
                        if (ShouldKeepRunningWhenMarkerBrieflyLost(wDown, markerLostMs, initialDistance, lastDistance, lastProgressDistance))
                        {
                            lostCount = 0;
                        }
                        else
                        {
                            lostCount++;
                            ReleaseMovementKeys(ref wDown, ref shiftDown);

                            if (lostCount >= LostMarkerThreshold)
                            {
                                if (!scannedForMarker)
                                {
                                    scannedForMarker = true;
                                    var sweep = await SweepForMarkerAsync(runtime, stopOnF && !isDialogueGoal, lastDistance, session.MarkerMode, ct).ConfigureAwait(false);
                                    if (sweep == SweepResult.Arrived)
                                    {
                                        return new SmartToolResult(true, "arrived", "环视寻找目标时已进入对话界面或检测到目标附近 F 交互提示，停止前进");
                                    }
                                    if (sweep == SweepResult.MarkerFound)
                                    {
                                        lostCount = 0;
                                        markerLostMs = 0d;
                                        continue;
                                    }

                                    if (session.MarkerMode == QuestMarkerMode.CommissionPurple && lastDistance is > 0 and <= 120.0)
                                    {
                                        using var altSweepRa = runtime.CaptureToRectArea();
                                        if (QuestMarkerDetector.FindPixelCenter(altSweepRa, ignoreCharacterBodyMask: false, mode: QuestMarkerMode.All) is { } altCenter
                                            && IsVerifiedFallbackMarkerDistance(lastDistance, TrackerReader.TryReadMarkerDistance(altSweepRa, altCenter)))
                                        {
                                            lostCount = 0;
                                            markerLostMs = 0d;
                                            TaskControl.Logger.LogDebug("智能委托：环视未见紫标，通过距离校验命中替代任务标（x={X:0}，追踪={Dist:0}m）", altCenter.X, lastDistance);
                                            continue;
                                        }
                                    }
                                }

                                var markerLabel = session.MarkerMode == QuestMarkerMode.CommissionPurple ? "紫色追踪标记" : "任务追踪标记";
                                return new SmartToolResult(false, "lost_marker", $"累计 {lostCount} 次且环视一周后仍未找到{markerLabel}，停止前进");
                            }
                        }
                    }
                    else
                    {
                        lostCount = 0;
                        markerLostMs = 0d;
                        inAreaLostCount = 0;
                        compassBlindMs = 0d;
                        // 按标记与画面中心的水平偏差调整视角，趋于对齐时按住 W（与可选 Shift 冲刺）前进
                        var (moveX, aligned) = ComputeSteering(centerX.Value, frameWidth);
                        // 攀爬中镜头横移会沿墙横爬出墙缘：钳制转向幅度；偏差过大先松 W 站定对齐
                        if (climbingNow)
                        {
                            moveX = Math.Clamp(moveX, -MinMoveStep, MinMoveStep);
                            if (Math.Abs(centerX.Value - frameWidth / 2.0) > frameWidth * 0.25)
                            {
                                ReleaseMovementKeys(ref wDown, ref shiftDown);
                            }
                        }
                        if (moveX != 0)
                        {
                            InputHub.Foreground.Mouse.MoveMouseBy(moveX, 0);
                        }

                        // 精确踩点近距（≤4m 或草丛漏读距离）受控短脉冲：先收冲刺、未对齐原地转向、对齐后点按 145/220ms 再刹停重读，
                        // 防止奔跑一脚跨过直径约 2.5m 的压力石盘
                        if (exactReach && (lastDistance == null || lastDistance <= PrecisionStepMaxDistanceMeters))
                        {
                            if (shiftDown)
                            {
                                InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                                shiftDown = false;
                            }

                            if (!aligned)
                            {
                                ReleaseMovementKeys(ref wDown, ref shiftDown);
                            }
                            else
                            {
                                ReleaseMovementKeys(ref wDown, ref shiftDown);
                                var pulseMs = lastDistance is > 2.0 ? 220 : 145;
                                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                                try
                                {
                                    await runtime.Delay(pulseMs, ct).ConfigureAwait(false);
                                }
                                finally
                                {
                                    InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
                                }
                                await runtime.Delay(260, ct).ConfigureAwait(false);
                                continue;
                            }

                            await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
                            continue;
                        }

                        if (aligned)
                        {
                            if (!wDown)
                            {
                                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                                wDown = true;
                            }

                            // 对话/交互意图贴近(≤4m)且面向标记后主动按 F 触发对话，不依赖 F 提示检测，
                            // 避免"到了却永远不出 F 提示"绕椅空转熔断；限速≥500ms 防止反复开关对话
                            if (!isDialogueGoal && stopOnF && lastDistance is <= 4 && elapsedMs - lastFPressMs >= 500)
                            {
                                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_F);
                                lastFPressMs = elapsedMs;
                            }

                            // 冲刺单点裁决：以安全门（含滞回）为准，避免与 ShouldSprint 重复裁决抖动
                            var wantSprint = sprint && gateAllowSprint;
                            if (wantSprint && !shiftDown)
                            {
                                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_LSHIFT);
                                shiftDown = true;
                            }
                            else if (!wantSprint && shiftDown)
                            {
                                InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                                shiftDown = false;
                            }
                        }
                        else
                        {
                            // 边看边走：转向时保持前进（像人一样弧线逼近），不"停下转视角再走"造成顿挫；
                            // 仅收冲刺，危险/攀爬/到达时才真正停步
                            if (!wDown)
                            {
                                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                                wDown = true;
                            }
                            if (shiftDown)
                            {
                                InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                                shiftDown = false;
                            }
                        }
                    }

                    await runtime.Delay(LoopDelayMs, ct);
                }
            }
            finally
            {
                // 仅按实际按下状态释放前进与冲刺键，避免在未按下时发送多余抬起事件干扰用户手动按键
                if (shiftDown)
                {
                    InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
                }
                if (wDown)
                {
                    InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
                }
            }

            // 4. 限时结束：最终距离小于初始距离视为有推进，否则判定超时
            if (initialDistance is { } start && lastDistance is { } end && end < start)
            {
                return new SmartToolResult(true, "progressed", $"未到达目标，但距离由 {start:0.#}m 缩短到 {end:0.#}m");
            }

            return new SmartToolResult(false, "timeout", $"在 {seconds} 秒内未到达追踪目标");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：walk_toward_objective 执行失败");
            return new SmartToolResult(false, "exception", $"行走异常：{e.Message}");
        }
    }

    /// <summary>
    /// 判断当前委托或追踪阶段是否允许涉水（如湖边喂鸭子/播撒小麦等明确要求进入水域的任务）。
    /// </summary>
    /// <param name="trackerText">左侧追踪栏 OCR 文本。</param>
    /// <param name="commissionTitle">当前委托标题。</param>
    /// <returns>允许涉水返回 true。</returns>
    internal static bool IsWaterTraversalAllowed(string? trackerText, string? commissionTitle)
    {
        var combined = $"{commissionTitle} {trackerText}";
        if (string.IsNullOrWhiteSpace(combined))
        {
            return false;
        }

        string[] keywords = ["湖边", "水面", "鸭子", "播撒小麦", "水上", "漂浮", "渡河"];
        foreach (var kw in keywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 判断行进中检测到敌人血条时是否应提前急刹交回自动战斗。
    /// 限时跑酷/倒计时中绝不急刹；拆哨塔（DestroyStructure）距目标 &gt;10m 时忽略路边杂兵直奔哨塔。
    /// </summary>
    /// <param name="trackerText">左侧追踪栏 OCR 文本。</param>
    /// <param name="category">当前委托知识库类别。</param>
    /// <param name="distanceMeters">当前追踪距离（米）。</param>
    /// <returns>应中断行走切战斗返回 true。</returns>
    internal static bool ShouldInterruptForVisibleEnemy(
        string? trackerText,
        CommissionCategory? category,
        double? distanceMeters)
    {
        if (CommissionIntentClassifier.IsActiveTimedChallenge(trackerText)
            || IsTimedChallengeStart(trackerText)
            || CommissionIntentClassifier.Classify(trackerText) != CommissionIntent.Combat)
        {
            return false;
        }

        var maxDist = category == CommissionCategory.DestroyStructure ? 10.0 : 22.0;
        return distanceMeters == null || distanceMeters <= maxDist;
    }

    /// <summary>
    /// 计算目标相对当前镜头朝向的平面转角（度，-180 不含 ~ 180 含：0 正前方、正数在右、负数在左）。
    /// 提瓦特游戏坐标 +X 向西 / +Y 向北，而 <see cref="PointerMath"/> 使用向右（东）为 +X、向下（南）为 +Y。
    /// </summary>
    /// <param name="playerPos">玩家当前游戏坐标。</param>
    /// <param name="objectivePos">目标点游戏坐标。</param>
    /// <param name="cameraAngle">小地图镜头朝向（向右为 0°、顺时针为正）。</param>
    /// <returns>相对转角（度）；任一参数缺失、跨地图或距目标小于 3m 时返回 null。</returns>
    internal static double? ComputeCompassTurnDegrees(
        MapCoordinate? playerPos,
        MapCoordinate? objectivePos,
        float? cameraAngle)
    {
        if (playerPos == null || objectivePos == null || cameraAngle == null
            || !string.Equals(playerPos.MapName, objectivePos.MapName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var dxEast = playerPos.X - objectivePos.X;
        var dySouth = playerPos.Y - objectivePos.Y;
        if (dxEast * dxEast + dySouth * dySouth < 9.0)
        {
            return null;
        }

        var bearing = PointerMath.GetBearing(new System.Windows.Vector(dxEast, dySouth));
        return PointerMath.GetTurn(bearing, cameraAngle.Value);
    }

    /// <summary>
    /// 将罗盘相对转角（度）换算为水平鼠标移动像素量（含死区、最小步长与最大单帧钳制）。
    /// </summary>
    /// <param name="turnDegrees">目标相对镜头转角（正数向右，负数向左）。</param>
    /// <param name="dpiScale">系统 DPI 缩放。</param>
    /// <returns>水平鼠标移动量（像素）；处于 ±6° 死区内返回 0。</returns>
    internal static int ComputeCompassMouseMoveX(double turnDegrees, double dpiScale)
    {
        if (!double.IsFinite(turnDegrees) || Math.Abs(turnDegrees) < 6.0)
        {
            return 0;
        }

        var scale = double.IsFinite(dpiScale) && dpiScale > 0 ? Math.Max(0.5, dpiScale) : 1.0;
        var raw = (int)Math.Round(turnDegrees * 5.0 * scale);
        var clamped = Math.Clamp(raw, -420, 420);
        return clamped switch
        {
            > 0 and < MinMoveStep => MinMoveStep,
            < 0 and > -MinMoveStep => -MinMoveStep,
            _ => clamped
        };
    }

    /// <summary>
    /// 按交互与精确踩点模式计算到达判定距离阈值（米）。
    /// </summary>
    /// <param name="stopOnF">是否启用见 F 提示即停。</param>
    /// <param name="exactReach">是否启用精确踩点模式（如地面压力石盘起点）。</param>
    /// <returns>到达距离阈值（米）。</returns>
    internal static double ResolveArriveThreshold(bool stopOnF, bool exactReach)
    {
        return exactReach ? ExactArriveDistanceMeters : (stopOnF ? 2.0 : ArriveDistanceMeters);
    }

    /// <summary>
    /// 判断追踪文本是否处于“尚未开启倒计时的限时挑战起点”阶段。
    /// </summary>
    /// <param name="trackerText">左侧追踪栏 OCR 文本。</param>
    /// <returns>属于限时挑战且尚未开始倒计时时返回 true。</returns>
    internal static bool IsTimedChallengeStart(string? trackerText)
    {
        return CommissionIntentClassifier.Classify(trackerText) == CommissionIntent.TimedChallenge
               && !CommissionIntentClassifier.IsActiveTimedChallenge(trackerText);
    }

    /// <summary>
    /// 判断当前条件下是否允许因为检测到 F 交互提示而提前停止行走。
    /// </summary>
    /// <param name="stopOnF">是否启用见 F 停止。</param>
    /// <param name="lastDistanceMeters">最近读取到的追踪距离（米）。</param>
    /// <returns>允许提前停止返回 true。</returns>
    public static bool ShouldStopOnF(bool stopOnF, double? lastDistanceMeters)
    {
        return stopOnF && (lastDistanceMeters == null || lastDistanceMeters.Value <= StopOnFMaxDistanceMeters);
    }

    /// <summary>
    /// 判断当前是否允许冲刺：仅在长距离且无危险信号时冲刺，避免冲下悬崖/冲进水里摔死淹死。
    /// 目标在"高处"、距离未知/较近、或刚发生过攀爬脱困时一律步行。
    /// </summary>
    /// <param name="sprint">调用方是否请求冲刺。</param>
    /// <param name="lastDistanceMeters">最近一次读取的追踪距离（米）。</param>
    /// <param name="trackerText">追踪栏文本（含"高处"等垂直提示）。</param>
    /// <param name="hazardAttempts">本次行走已发生的攀爬脱困次数。</param>
    /// <returns>允许冲刺为 true。</returns>
    internal static bool ShouldSprint(bool sprint, double? lastDistanceMeters, string? trackerText, int hazardAttempts)
    {
        if (!sprint || hazardAttempts > 0)
        {
            return false;
        }

        if (trackerText != null && trackerText.Contains("高处", StringComparison.Ordinal))
        {
            return false;
        }

        return lastDistanceMeters is > 35;
    }

    /// <summary>
    /// 判断追踪文本是否含"高处"垂直提示（多语言，走 GameTextService），用于允许攀爬登顶。
    /// </summary>
    internal static bool IsHighPlace(string? trackerText, string gameCultureInfoName)
    {
        if (string.IsNullOrEmpty(trackerText))
        {
            return false;
        }

        var label = GameTextService.Instance.Get(GameTextKeys.SmartTask.HighPlace, gameCultureInfoName);
        return !string.IsNullOrEmpty(label) && trackerText.Contains(label, StringComparison.Ordinal);
    }

    /// <summary>
    /// 根据追踪标记中心与画面中心的水平偏差计算鼠标转动量与是否趋于对齐。
    /// </summary>
    /// <param name="markerCenterX">追踪标记中心横坐标。</param>
    /// <param name="frameWidth">截图宽度。</param>
    /// <returns>鼠标水平移动量（像素）与是否已趋于对齐（趋于对齐时才按住前进键）。</returns>
    public static (int MoveX, bool Aligned) ComputeSteering(double markerCenterX, int frameWidth)
    {
        var dx = markerCenterX - frameWidth / 2.0;
        var moveX = (int)(dx / 8.0);

        // 与旧自动追踪一致：偏差较小时仍给最小转动量，避免微调无响应
        moveX = moveX switch
        {
            > 0 and < MinMoveStep => MinMoveStep,
            < 0 and > -MinMoveStep => -MinMoveStep,
            _ => moveX
        };

        return (moveX, Math.Abs(moveX) < AlignedMoveThreshold);
    }

    /// <summary>
    /// 统一释放前进键与冲刺键并同步本地状态标志。
    /// </summary>
    /// <param name="wDown">W 键按下标志。</param>
    /// <param name="shiftDown">左 Shift 键按下标志。</param>
    private static void ReleaseMovementKeys(ref bool wDown, ref bool shiftDown)
    {
        if (shiftDown)
        {
            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_LSHIFT);
            shiftDown = false;
        }
        if (wDown)
        {
            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
            wDown = false;
        }
    }

    /// <summary>
    /// 当前截图是否能看到紫色追踪标记。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <returns>可见返回 true。</returns>
    private static bool HasBlueTrackPoint(GameRuntime runtime)
    {
        using var ra = runtime.CaptureToRectArea();
        return FindBlueTrackPointCenterX(ra) != null;
    }

    /// <summary>
    /// 在当前截图中查找紫色追踪目标标记并返回其中心横坐标。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>标记中心横坐标；未找到时返回 null。</returns>
    private static double? FindBlueTrackPointCenterX(ImageRegion ra, QuestMarkerMode mode = QuestMarkerMode.CommissionPurple)
    {
        return QuestMarkerDetector.FindPixelCenter(ra, ignoreCharacterBodyMask: false, mode: mode)?.X;
    }

    /// <summary>
    /// 丢失追踪标记时水平旋转视角扫视一周，寻找视野外（如角色背后）的任务追踪标记、对话界面或近距离 F 提示。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="stopOnF">是否允许因 F 提示提前结束。</param>
    /// <param name="lastDistance">最近读取到的追踪距离（米）。</param>
    /// <param name="mode">标记颜色检测模式。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>环视结果：命中对话或近距离 F 提示返回 Arrived，重新找到标记返回 MarkerFound，否则返回 NotFound。</returns>
    private static async Task<SweepResult> SweepForMarkerAsync(
        GameRuntime runtime,
        bool stopOnF,
        double? lastDistance,
        QuestMarkerMode mode,
        CancellationToken ct)
    {
        for (var i = 0; i < ScanSweepSteps; i++)
        {
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.Mouse.MoveMouseBy(ScanSweepMoveX, 0);
            await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
            using var scanRa = runtime.CaptureToRectArea();
            if (Bv.IsInTalkUi(scanRa) || (ShouldStopOnF(stopOnF, lastDistance) && Bv.FindF(scanRa)))
            {
                return SweepResult.Arrived;
            }
            if (FindBlueTrackPointCenterX(scanRa, mode) != null)
            {
                return SweepResult.MarkerFound;
            }
        }

        return SweepResult.NotFound;
    }

    /// <summary>
    /// 近距内（米）发生地形阻挡时不拉黑当前正确锚点，避免阳台/栏杆等微障碍把最近锚点误标不可用。
    /// </summary>
    private const double CloseRangeNoBlacklistMeters = 60.0;

    /// <summary>
    /// 将当前委托最近使用的传送点标记为地形受阻（近距正确锚点除外），并仅推荐距离合理的替代候选传送点。
    /// </summary>
    internal static string MarkCurrentTeleportBlockedAndBuildHint(
        SmartSkillSession session,
        double? initialDistance,
        double? lastDistance)
    {
        var currentDist = lastDistance ?? initialDistance;
        var shouldBlacklist = currentDist == null || currentDist.Value > CloseRangeNoBlacklistMeters;

        if (shouldBlacklist && !string.IsNullOrWhiteSpace(session.LastTeleportId))
        {
            session.FailedTeleportIds.Add(session.LastTeleportId);
            for (var i = 0; i < session.CandidateTeleports.Count; i++)
            {
                if (session.CandidateTeleports[i].Id == session.LastTeleportId)
                {
                    session.CandidateTeleports[i] = session.CandidateTeleports[i] with { Failed = true };
                }
            }
        }

        var maxRecommendDist = currentDist.HasValue
            ? Math.Max(currentDist.Value + 80.0, 180.0)
            : double.MaxValue;
        for (var i = 0; i < session.CandidateTeleports.Count; i++)
        {
            var candidate = session.CandidateTeleports[i];
            // 跳过当前刚受阻的 LastTeleportId（即使近距未拉黑，也不要立刻原地建议传回同一点）
            if (!candidate.Failed
                && !string.Equals(candidate.Id, session.LastTeleportId, StringComparison.Ordinal)
                && candidate.Distance <= maxRecommendDist)
            {
                return $"建议改用 teleport_near_objective(candidate_index={candidate.Index}) 切换到候选传送点「{candidate.Name}」（位于目标{candidate.DirectionFromObjective}），或看小地图沿道路/桥梁绕行。";
            }
        }

        if (currentDist is <= CloseRangeNoBlacklistMeters)
        {
            return $"当前距目标仅约 {currentDist:0}m，附近已无更近的替代锚点，切勿传去远处锚点；请看截图用 move_character 绕开栏杆/墙体或沿楼梯/门口接近。";
        }

        return "请结合截图小地图的道路/桥梁/水面走向，使用 press_key 绕行或重新选择传送点。";
    }

    /// <summary>
    /// 判定“已进圈”时，最近一次读到的追踪距离不能超过该值（米），超过则认为是 OCR 漏读而非真正进圈。
    /// </summary>
    private const double InAreaMaxLastDistanceMeters = 80;

    /// <summary>
    /// 已进入委托区域圈内时返回给模型的提示。
    /// </summary>
    private const string InAreaMessage =
        "追踪栏已不显示距离且屏幕紫色标记消失，说明已进入委托区域圈内（只剩小地图圆圈）；无需再找紫标，请直接 auto_fight 在圈内索敌";

    /// <summary>
    /// 判断是否已进入战斗类委托的区域圈内：追踪文本存在（如“消灭所有魔物 0/8”）、读不到距离，
    /// 并且屏幕上的紫色追踪标记也已消失；若标记仍可见（如移动中的史莱姆气球），必须继续追着标记走。
    /// 追击类挑战（气球/运输/护送）和限时跑酷/倒计时挑战不适用进圈判定，绝不能在跑向终点途中误停。
    /// </summary>
    /// <param name="tracker">追踪观察结果。</param>
    /// <returns>战斗类目标或固定场地挑战、无距离且无追踪标记时为 true。</returns>
    internal static bool IsInsideObjectiveArea(TrackerObservation? tracker)
    {
        if (tracker == null
            || TrackerReader.IsPursuitChallenge(tracker.Text)
            || CommissionIntentClassifier.Classify(tracker.Text) == CommissionIntent.TimedChallenge
            || CommissionIntentClassifier.IsActiveTimedChallenge(tracker.Text))
        {
            return false;
        }

        return tracker.DistanceMeters == null
               && tracker.MarkerXNormalized == null
               && tracker.MarkerYNormalized == null
               && !string.IsNullOrWhiteSpace(tracker.Text)
               && (CommissionIntentClassifier.Classify(tracker.Text) == CommissionIntent.Combat
                   || TrackerReader.IsChallengeActive(tracker.Text));
    }

    /// <summary>
    /// 技能入口处同步读取一次追踪栏（优先后台感知总线快照），失败返回 null。
    /// </summary>
    private static TrackerObservation? ReadTrackerOnce(GameRuntime runtime, TrackerReader tracker, SmartSkillSession session, bool useLive)
    {
        try
        {
            var live = session.PerceptionBus?.Latest;
            if (useLive && live != null
                && live.UiState == SmartUiState.MainUi
                && live.IsOcrFresh(TimeSpan.FromMilliseconds(2500))
                && live.Tracker != null)
            {
                return live.Tracker;
            }

            using var ra = runtime.CaptureToRectArea();
            return GameObserver.IsPlayableMainUi(ra) ? tracker.Read(ra, session.MarkerMode) : null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// 校验近距丢紫标后探测到的非紫色（黄/蓝）标记距离是否与左侧追踪距离一致，防止被无关主线/支线任务标劫持。
    /// </summary>
    internal static bool IsVerifiedFallbackMarkerDistance(double? trackerDistance, double? markerDistance)
    {
        if (!trackerDistance.HasValue || !markerDistance.HasValue)
        {
            return false;
        }

        return trackerDistance.Value > 0
               && trackerDistance.Value <= 120.0
               && markerDistance.Value > 0
               && markerDistance.Value <= 140.0
               && Math.Abs(markerDistance.Value - trackerDistance.Value) <= 25.0;
    }

    /// <summary>
    /// 下坡或跳跃过程中紫色追踪标记常短暂沉到屏幕底边；仅在连续丢标时间未超限（&lt;1.8s）、
    /// 距离已产生实质缩短且未出现距离反向拉大（跑偏/跑过头）时短时续跑，避免盲跑到底。
    /// </summary>
    internal static bool ShouldKeepRunningWhenMarkerBrieflyLost(
        bool wDown,
        double markerLostMs,
        double? initialDistance,
        double? lastDistance,
        double? lastProgressDistance = null)
    {
        if (!wDown || markerLostMs >= 1800)
        {
            return false;
        }

        if (lastDistance != null && lastProgressDistance != null && lastDistance.Value > lastProgressDistance.Value + 3.0)
        {
            return false;
        }

        return initialDistance != null
               && lastDistance != null
               && (initialDistance.Value - lastDistance.Value) >= 2.0;
    }

    /// <summary>
    /// 环视寻找追踪目标的结果。
    /// </summary>
    private enum SweepResult
    {
        NotFound,
        MarkerFound,
        Arrived
    }
}
