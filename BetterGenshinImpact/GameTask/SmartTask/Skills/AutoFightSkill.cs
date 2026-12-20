using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Strategy;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// auto_fight：感知闭环智能战斗技能。
/// 1. 大世界智能委托自动开启持续索敌（<c>EnableCombatTargeting = true</c>）与旋转找怪（<c>RotateFindEnemyEnabled = true</c>），杜绝原地背对怪物空放技能；
/// 2. 战前距离门控：距离目标过远（常规 >14m，拆塔/护送气球 >10m）时先主动冲刺贴近，不再在 25m 外原地交大招；
/// 3. 分片监控战斗：按短时间片运行 <see cref="AutoFightEntryTask"/>，每片结束复核追踪器计数与距离；
///    若战斗未完成且目标仍在远处（如残余弓箭手、第二座哨塔、移动中的气球），自动跟进贴近后再继续下一片输出。
/// </summary>
public sealed class AutoFightSkill : ISmartSkill
{
    private const int MinSeconds = 10;
    private const int MaxSeconds = 120;
    private const int DefaultSeconds = 50;

    /// <summary>
    /// 常规战斗战前自动贴近距离阈值（米）。
    /// </summary>
    private const double DefaultApproachDistanceMeters = 14.0;

    /// <summary>
    /// 拆哨塔/追击气球等非主动拉仇恨目标的战前贴近距离阈值（米）。
    /// </summary>
    private const double CloseApproachDistanceMeters = 10.0;

    /// <summary>
    /// 单次监控战斗分片时长（秒）：常规 20 秒，拆塔/追气球 14 秒以便高频跟进移动目标。
    /// </summary>
    private const int DefaultSliceSeconds = 20;
    private const int CloseApproachSliceSeconds = 14;

    /// <summary>
    /// 最多自动追敌/跟进次数，避免在不可达目标处死循环。
    /// </summary>
    private const int MaxAutoRepositions = 2;

    /// <inheritdoc />
    public string Name => "auto_fight";

    /// <inheritdoc />
    public string Description =>
        "大世界感知闭环自动战斗：自动开启持续索敌与旋转找怪，过远时先贴近目标，战中无进度或残余远处目标时自动跟进；参数 seconds 为总超时秒数（10~120，默认 50）。结果码：ok / too_far / reposition_needed / strategy_missing / timeout / failed。";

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

        var totalSeconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        var needsCloseApproach = session.ActiveCommissionKnowledge?.NeedsCloseApproach == true
                                 || session.ActiveCommissionKnowledge?.Category is CommissionCategory.DestroyStructure
                                     or CommissionCategory.Escort;
        var approachThreshold = needsCloseApproach ? CloseApproachDistanceMeters : DefaultApproachDistanceMeters;
        var sliceSeconds = needsCloseApproach ? CloseApproachSliceSeconds : DefaultSliceSeconds;
        var tracker = new TrackerReader();

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 战前距离门控：距离目标过远时先自动冲刺贴近，避免 20~25m 外原地把全队技能全交完
            var preTracker = ReadTrackerSafe(runtime, tracker, session);
            if (ShouldPreApproach(preTracker?.DistanceMeters, approachThreshold))
            {
                TaskControl.Logger.LogInformation("智能委托：当前距目标 {Dist:0.#}m（阈值 {Threshold:0.#}m），先自动贴近再开战",
                    preTracker!.DistanceMeters!.Value, approachThreshold);
                var approachResult = await new WalkTowardObjectiveSkill().ExecuteAsync(
                    runtime,
                    config,
                    session,
                    new JObject { ["seconds"] = 4, ["sprint"] = true, ["stop_on_f"] = false },
                    ct).ConfigureAwait(false);

                if (approachResult.Code == "terrain_blocked")
                {
                    return new SmartToolResult(false, "too_far",
                        $"目标距离过远且靠近途中地形受阻：{approachResult.Message}");
                }

                // 若靠近后仍离目标 >24m，说明中间距离还很长，先交回导航而不是原地空挥技能
                var afterApproach = ReadTrackerSafe(runtime, tracker, session);
                if (afterApproach?.DistanceMeters is { } distAfter && distAfter > 24.0)
                {
                    return new SmartToolResult(false, "too_far",
                        $"靠近后距目标仍有 {distAfter:0.#}m，暂不原地交技能，请先继续移动或切换更近的传送点");
                }
            }

            // 2. 自动连招会话准备（复用内存 / 加载 User\AutoComboCache / 自动建树，失败降级自动选择）
            var useStrategyName = config.AutoFightConfig.StrategyName;
            var strategyRef = CombatStrategyResolver.Parse(useStrategyName);
            if (strategyRef.Kind == CombatStrategyKind.Combo)
            {
                var comboReady = false;
                try
                {
                    await AutoComboBuildTask.EnsureComboSessionAsync(runtime, config, TaskControl.Logger, ct);
                    comboReady = AutoComboRuntime.Session != null;
                }
                catch (Exception buildEx) when (buildEx is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(buildEx, "智能委托：自动连招加载/建树失败，降级使用「{Fallback}」战斗策略",
                        CombatStrategyResolver.AutoSelectName);
                }

                if (!comboReady)
                {
                    useStrategyName = CombatStrategyResolver.AutoSelectName;
                }
            }

            // 3. 分片监控战斗循环：每片结束后复核追踪器计数与距离，必要时自动贴近残余敌人/哨塔/气球
            var totalWatch = Stopwatch.StartNew();
            var repositionsUsed = 0;
            var lastMessage = "自动战斗结束";

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var remainingSeconds = (int)Math.Ceiling(totalSeconds - totalWatch.Elapsed.TotalSeconds);
                if (remainingSeconds < 4)
                {
                    return new SmartToolResult(false, "timeout", $"自动战斗累计超过 {totalSeconds} 秒，已超时结束");
                }

                var currentSlice = Math.Min(sliceSeconds, remainingSeconds);
                var beforeSliceTracker = ReadTrackerSafe(runtime, tracker, session);
                var param = BuildOverworldFightParam(useStrategyName, config.AutoFightConfig, currentSlice);

                using var sliceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sliceCts.CancelAfter(TimeSpan.FromSeconds(currentSlice));
                bool sliceTimedOut = false;
                SoloTaskResult<NoData>? result = null;
                try
                {
                    result = await new AutoFightEntryTask(runtime, config).RunAsync(param, sliceCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && sliceCts.IsCancellationRequested)
                {
                    sliceTimedOut = true;
                }
                catch (NormalEndException) when (!ct.IsCancellationRequested && sliceCts.IsCancellationRequested)
                {
                    sliceTimedOut = true;
                }

                if (!sliceTimedOut && result != null)
                {
                    if (result.ReasonCode == SoloTaskReasons.StrategyNotFound)
                    {
                        return new SmartToolResult(false, "strategy_missing", result.Message);
                    }

                    if (result.Kind is SoloTaskResultKind.Failed or SoloTaskResultKind.Skipped)
                    {
                        return new SmartToolResult(false, "failed",
                            string.IsNullOrWhiteSpace(result.Message) ? "自动战斗失败" : result.Message);
                    }

                    lastMessage = string.IsNullOrWhiteSpace(result.Message) ? "自动战斗结束" : result.Message;
                }

                // 3.1 复核追踪器：若仍显示战斗/拆塔目标且距离较远，自动跟进贴近下一波/下一座哨塔/远处弓箭手
                var afterSliceTracker = ReadTrackerSafe(runtime, tracker, session);
                var stillCombatTarget = afterSliceTracker != null
                                        && (CommissionIntentClassifier.Classify(afterSliceTracker.Text) == CommissionIntent.Combat
                                            || needsCloseApproach);
                var noProgressThisSlice = beforeSliceTracker != null
                                          && afterSliceTracker != null
                                          && string.Equals(beforeSliceTracker.Text, afterSliceTracker.Text, StringComparison.Ordinal);

                var needFollowUp = ShouldRepositionAfterSlice(
                    stillCombatTarget,
                    sliceTimedOut,
                    noProgressThisSlice,
                    afterSliceTracker?.DistanceMeters,
                    approachThreshold);

                if (needFollowUp && repositionsUsed < MaxAutoRepositions
                    && (totalSeconds - totalWatch.Elapsed.TotalSeconds) >= 10)
                {
                    repositionsUsed++;
                    TaskControl.Logger.LogInformation(
                        "智能委托：战斗分片后目标仍在 {Dist:0.#}m（追踪={Text}），自动跟进贴近（第 {Count} 次）",
                        afterSliceTracker?.DistanceMeters ?? -1,
                        afterSliceTracker?.Text ?? "未知",
                        repositionsUsed);

                    var walkRes = await new WalkTowardObjectiveSkill().ExecuteAsync(
                        runtime,
                        config,
                        session,
                        new JObject { ["seconds"] = 4, ["sprint"] = true, ["stop_on_f"] = false },
                        ct).ConfigureAwait(false);

                    if (walkRes.Code == "terrain_blocked")
                    {
                        return new SmartToolResult(false, "reposition_needed",
                            $"战斗中尝试贴近残余目标时地形受阻（{walkRes.Message}）");
                    }

                    continue;
                }

                if (!sliceTimedOut)
                {
                    TaskControl.Logger.LogInformation("智能委托：自动战斗结束（{Message}）", lastMessage);
                    return new SmartToolResult(true, "ok", lastMessage);
                }

                // 分片超时但追踪进度有变化且总时长还有余量：继续下一片把怪清完
                if (!noProgressThisSlice && (totalSeconds - totalWatch.Elapsed.TotalSeconds) >= 8)
                {
                    continue;
                }

                if (noProgressThisSlice && afterSliceTracker?.DistanceMeters is { } stuckDist && stuckDist > approachThreshold)
                {
                    return new SmartToolResult(false, "reposition_needed",
                        $"原地战斗未推进且目标仍在 {stuckDist:0.#}m 外（{afterSliceTracker.Text}），请先靠近或调整位置再开战");
                }

                return new SmartToolResult(false, "timeout", $"自动战斗超过 {totalSeconds} 秒，已超时结束");
            }
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：auto_fight 执行失败");
            return new SmartToolResult(false, "exception", $"自动战斗异常：{e.Message}");
        }
    }

    /// <summary>
    /// 构造大世界智能委托专用的自动战斗参数：强制开启持续索敌与旋转找怪，避免背对敌人原地空放技能。
    /// </summary>
    internal static AutoFightParam BuildOverworldFightParam(string strategyName, AutoFightConfig baseConfig, int sliceSeconds)
    {
        var param = new AutoFightParam(strategyName, baseConfig);
        var configuredTimeout = param.Timeout > 0 ? param.Timeout : sliceSeconds;
        param.Timeout = Math.Min(configuredTimeout, sliceSeconds);
        param.FightFinishDetectEnabled = true;
        param.PickDropsAfterFightEnabled = false;
        param.EnableCombatTargeting = true;
        param.FinishDetectConfig.RotateFindEnemyEnabled = true;
        return param;
    }

    /// <summary>
    /// 判断战前是否需要先自动冲刺贴近目标。
    /// </summary>
    internal static bool ShouldPreApproach(double? distanceMeters, double thresholdMeters)
    {
        return distanceMeters is { } d && d > thresholdMeters;
    }

    /// <summary>
    /// 判断一个战斗分片结束后是否需要自动朝追踪目标跟进贴近（解决残余远程怪、第二座哨塔、移动气球问题）。
    /// </summary>
    internal static bool ShouldRepositionAfterSlice(
        bool stillCombatTarget,
        bool sliceTimedOut,
        bool noProgressThisSlice,
        double? distanceMeters,
        double approachThreshold)
    {
        if (!stillCombatTarget || distanceMeters is not { } d)
        {
            return false;
        }

        // 1. 内部判“打完了”但追踪器仍显示战斗目标在较远处（如拆完第 1 座哨塔，第 2 座在 18m 外）
        if (!sliceTimedOut && d > Math.Max(8.0, approachThreshold - 2.0))
        {
            return true;
        }

        // 2. 分片超时且本片进度无变化、目标还在有效输出距离之外
        if (sliceTimedOut && noProgressThisSlice && d > approachThreshold)
        {
            return true;
        }

        return false;
    }

    private static TrackerObservation? ReadTrackerSafe(GameRuntime runtime, TrackerReader tracker, SmartSkillSession? session = null)
    {
        try
        {
            var live = session?.PerceptionBus?.Latest;
            if (live != null && live.UiState == SmartUiState.MainUi && live.IsOcrFresh(TimeSpan.FromMilliseconds(900)))
            {
                return live.Tracker;
            }

            using var ra = runtime.CaptureToRectArea();
            if (!Bv.IsInMainUi(ra))
            {
                return null;
            }

            return tracker.Read(ra);
        }
        catch
        {
            return null;
        }
    }
}
