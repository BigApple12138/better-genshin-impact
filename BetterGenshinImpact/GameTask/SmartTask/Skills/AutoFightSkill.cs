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
    private const double CloseApproachDistanceMeters = 8.0;

    /// <summary>
    /// 单次监控战斗分片时长（秒）：常规 20 秒，拆塔/追气球 14 秒以便高频跟进移动目标。
    /// </summary>
    private const int DefaultSliceSeconds = 20;
    private const int CloseApproachSliceSeconds = 14;

    /// <summary>
    /// 最多自动追敌/跟进次数，避免在不可达目标处死循环。
    /// </summary>
    private const int MaxAutoRepositions = 2;

    /// <summary>
    /// 追踪进度（如 7/8）连续多少个战斗分片没有增长就放弃继续，避免在打不到的残敌处耗尽时间。
    /// </summary>
    private const int MaxStalledSlices = 2;

    /// <summary>
    /// 进度未满时，剩余总时长不足该值（秒）就不再开新分片。
    /// </summary>
    private const int MinSliceRemainingSeconds = 8;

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
        var tracker = new TrackerReader();
        // 贴近耗时计入本次 auto_fight 总预算，避免 3 次贴近把总时长拉长十几秒
        var totalWatch = Stopwatch.StartNew();

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 战前距离门控：距离目标过远时先自动冲刺贴近，避免 20~25m 外原地把全队技能全交完；
            //    气球/护送/拆塔挑战需要贴身（≤8m）才能命中移动目标，最多自动贴近 3 次（每次 4 秒）
            var preTracker = ReadTrackerSafe(runtime, tracker, session);
            var needsCloseApproach = NeedsMarkerDrivenApproach(preTracker, session.ActiveCommissionKnowledge);
            var markerVisible = preTracker?.MarkerXNormalized != null;
            var approachThreshold = needsCloseApproach ? CloseApproachDistanceMeters : DefaultApproachDistanceMeters;
            var sliceSeconds = needsCloseApproach ? CloseApproachSliceSeconds : DefaultSliceSeconds;
            var approachAttempts = 0;
            while (approachAttempts < 3
                   && totalWatch.Elapsed.TotalSeconds < totalSeconds - 4
                   && (ShouldPreApproach(preTracker?.DistanceMeters, approachThreshold)
                       || (needsCloseApproach && preTracker?.DistanceMeters == null)))
            {
                approachAttempts++;
                TaskControl.Logger.LogInformation(
                    "智能委托：开战前贴近目标（距离 {Dist}，标记可见={Marker}，第 {Count} 次，阈值 {Threshold:0.#}m）",
                    preTracker?.DistanceMeters is { } dist ? $"{dist:0.#}m" : "未知",
                    markerVisible,
                    approachAttempts,
                    approachThreshold);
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

                await Task.Delay(300, ct).ConfigureAwait(false);
                preTracker = ReadTrackerSafe(runtime, tracker, session);
                needsCloseApproach = needsCloseApproach || NeedsMarkerDrivenApproach(preTracker, session.ActiveCommissionKnowledge);
                markerVisible = preTracker?.MarkerXNormalized != null;
                approachThreshold = needsCloseApproach ? CloseApproachDistanceMeters : DefaultApproachDistanceMeters;
                sliceSeconds = needsCloseApproach ? CloseApproachSliceSeconds : DefaultSliceSeconds;
            }

            // 若贴近后仍明显超过阈值，说明中间距离还很长，先交回导航而不是原地空挥技能
            var maxEngageDistance = needsCloseApproach ? approachThreshold + 4.0 : 24.0;
            if (preTracker?.DistanceMeters is { } distAfter && distAfter > maxEngageDistance)
            {
                return new SmartToolResult(false, "too_far",
                    $"靠近后距目标仍有 {distAfter:0.#}m（阈值 {approachThreshold:0.#}m），暂不原地交技能，请先继续移动或贴近目标");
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
            var repositionsUsed = 0;
            var stalledSlices = 0;
            var lastMessage = "自动战斗结束";

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var remainingSeconds = (int)Math.Ceiling(totalSeconds - totalWatch.Elapsed.TotalSeconds);
                if (remainingSeconds < 4)
                {
                    return new SmartToolResult(false, "timeout", $"自动战斗累计超过 {totalSeconds} 秒，已超时结束");
                }

                // 战斗入口要求在大世界主界面（否则队伍识别失败，抛“未匹配到任何战斗脚本”）
                if (!await WaitMainUiAsync(runtime, ct).ConfigureAwait(false))
                {
                    return new SmartToolResult(false, "not_main_ui",
                        "当前不在大世界主界面（可能残留菜单/委托页），已暂缓开战；请先 return_main_ui 回到大世界再继续战斗");
                }

                var beforeSliceTracker = ReadTrackerSafe(runtime, tracker, session);
                // 每片开始前按最新追踪文本重算目标类型与阈值，避免首次漏识别气球后整场沿用普通阈值
                needsCloseApproach = NeedsMarkerDrivenApproach(beforeSliceTracker, session.ActiveCommissionKnowledge);
                approachThreshold = needsCloseApproach ? CloseApproachDistanceMeters : DefaultApproachDistanceMeters;
                sliceSeconds = needsCloseApproach ? CloseApproachSliceSeconds : DefaultSliceSeconds;
                var currentSlice = Math.Min(sliceSeconds, remainingSeconds);
                var disableFinishDetect = ShouldDisableFinishDetect(
                    TrackerReader.IsChallengeActive(beforeSliceTracker?.Text),
                    session.ActiveCommissionKnowledge,
                    beforeSliceTracker?.Text);
                var param = BuildOverworldFightParam(useStrategyName, config.AutoFightConfig, currentSlice, disableFinishDetect);
                // 持续索敌优先瞄准任务追踪标记方向的目标，避免自动战斗追着路边无关怪物打
                param.TargetHintProvider = () => ReadTrackerHint(session);
                param.StrictTargetHint = needsCloseApproach;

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
                                            || TrackerReader.IsChallengeActive(afterSliceTracker.Text)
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

                // 挑战进行中（如摧毁史莱姆气球）通常没有距离数字，但屏幕上仍有紫色目标标记：
                // 只要标记可见就持续追着标记贴近，不能原地反复空挥技能
                var challengeMarkerVisible = TrackerReader.IsChallengeActive(afterSliceTracker?.Text)
                                             && afterSliceTracker?.MarkerXNormalized != null
                                             && (afterSliceTracker.DistanceMeters is not { } challengeDistance
                                                 || challengeDistance > approachThreshold);

                if ((needFollowUp || challengeMarkerVisible) && repositionsUsed < MaxAutoRepositions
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

                // 3.2 实时跟进左侧追踪栏进度：战斗内部判“结束/超时”不代表任务完成，
                //     追踪仍显示 已完成<总数（如 7/8）就继续下一片索敌清剿，不能当作完成返回
                if (stillCombatTarget && TrackerReader.ParseProgress(afterSliceTracker?.Text) is { } progress
                    && progress.Current < progress.Total)
                {
                    var beforeProgress = TrackerReader.ParseProgress(beforeSliceTracker?.Text);
                    if (beforeProgress is { } before)
                    {
                        // 进度增长才清零；无增长累计；战前读不到进度时保持不变，避免被误清零后只能靠总时长兜底
                        stalledSlices = progress.Current <= before.Current ? stalledSlices + 1 : 0;
                    }

                    var leftSeconds = totalSeconds - totalWatch.Elapsed.TotalSeconds;
                    if (stalledSlices < MaxStalledSlices && leftSeconds >= MinSliceRemainingSeconds)
                    {
                        TaskControl.Logger.LogInformation(
                            "智能委托：追踪进度 {Cur}/{Total} 未完成，继续索敌清剿（本片无增长累计 {Stalled} 次）",
                            progress.Current, progress.Total, stalledSlices);
                        continue;
                    }

                    return new SmartToolResult(false, "incomplete",
                        $"战斗未完成：追踪显示 {progress.Current}/{progress.Total}（{afterSliceTracker?.Text}），" +
                        "残余敌人需继续索敌或贴近后再次调用 auto_fight，请勿把本委托当作已完成");
                }

                // 3.3 进行中的挑战（如“摧毁史莱姆气球 / P 中断挑战”）通常没有 x/y 进度与距离：
                //     只要左侧追踪栏仍显示“中断挑战”，绝不能把战斗内部提前退出当成委托已完成
                if (TrackerReader.IsChallengeActive(afterSliceTracker?.Text) && !sliceTimedOut)
                {
                    return new SmartToolResult(false, "incomplete",
                        $"挑战仍在进行中（追踪={afterSliceTracker?.Text}），自动战斗分片已提前退出，请继续追击或重新靠近目标后再次调用 auto_fight，切勿把本委托当作已完成");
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
    internal static AutoFightParam BuildOverworldFightParam(
        string strategyName,
        AutoFightConfig baseConfig,
        int sliceSeconds,
        bool disableFinishDetect = false)
    {
        var param = new AutoFightParam(strategyName, baseConfig);
        var configuredTimeout = param.Timeout > 0 ? param.Timeout : sliceSeconds;
        param.Timeout = Math.Min(configuredTimeout, sliceSeconds);
        param.FightFinishDetectEnabled = !disableFinishDetect;
        param.PickDropsAfterFightEnabled = false;
        param.EnableCombatTargeting = true;
        param.FinishDetectConfig.RotateFindEnemyEnabled = true;
        return param;
    }

    /// <summary>
    /// 从实时感知会话读取任务追踪标记位置（归一化坐标），供自动战斗索敌优先瞄准任务目标；标记缺失或过期时返回 null。
    /// </summary>
    internal static (double X, double Y)? ReadTrackerHint(SmartSkillSession? session)
    {
        var live = session?.PerceptionBus?.Latest;
        if (live == null
            || live.UiState != SmartUiState.MainUi
            || !live.IsOcrFresh(TimeSpan.FromMilliseconds(2500)))
        {
            return null;
        }

        return ResolveTrackerHint(live.Tracker);
    }

    /// <summary>
    /// 将追踪标记的归一化坐标转换为索敌提示点；任一坐标缺失时返回 null。
    /// </summary>
    internal static (double X, double Y)? ResolveTrackerHint(TrackerObservation? tracker)
    {
        if (tracker?.MarkerXNormalized is not { } x || tracker.MarkerYNormalized is not { } y)
        {
            return null;
        }

        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y))
        {
            return null;
        }

        return (Math.Clamp(x, 0.0, 1.0), Math.Clamp(y, 0.0, 1.0));
    }

    /// <summary>
    /// 判断当前目标是否属于必须贴身追击的标记驱动目标（气球、护送、哨塔或进行中的挑战）；
    /// 此类目标左侧追踪栏常常不显示距离，只能依赖紫色标记下方 3D 距离或直接朝标记行进。
    /// </summary>
    internal static bool NeedsMarkerDrivenApproach(TrackerObservation? tracker, CommissionKnowledgeEntry? knowledge)
    {
        if (knowledge?.NeedsCloseApproach == true
            || knowledge?.Category is CommissionCategory.DestroyStructure or CommissionCategory.Escort)
        {
            return true;
        }

        if (TrackerReader.IsPursuitChallenge(tracker?.Text))
        {
            return true;
        }

        // 其他挑战仅在追踪标记仍可见时才作为标记驱动目标；固定场地挑战标记消失后应按普通战斗处理
        return tracker != null
               && TrackerReader.IsChallengeActive(tracker.Text)
               && tracker.MarkerXNormalized != null;
    }

    /// <summary>
    /// 判断当前是否应禁用编队界面脱战检测。
    /// 对“摧毁史莱姆气球 / P 中断挑战”等护送/挑战目标，原神编队界面常误判为脱战导致 1 秒内秒退。
    /// </summary>
    internal static bool ShouldDisableFinishDetect(
        bool isActiveChallenge,
        CommissionKnowledgeEntry? knowledge,
        string? trackerText)
    {
        if (isActiveChallenge)
        {
            return true;
        }

        if (knowledge?.Category == CommissionCategory.Escort)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(trackerText)
               && (trackerText.Contains("气球", StringComparison.Ordinal)
                   || trackerText.Contains("危险运输", StringComparison.Ordinal));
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

    /// <summary>
    /// 等待回到大世界主界面（最多约 1.5 秒），用于开战前确认没有残留菜单或委托页。
    /// </summary>
    private static async Task<bool> WaitMainUiAsync(GameRuntime runtime, CancellationToken ct)
    {
        for (var i = 0; i < 4; i++)
        {
            try
            {
                using var ra = runtime.CaptureToRectArea();
                if (Bv.IsInMainUi(ra))
                {
                    return true;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // 截图失败视为暂不在主界面，下一轮重试
            }

            await Task.Delay(400, ct).ConfigureAwait(false);
        }

        return false;
    }

    private static TrackerObservation? ReadTrackerSafe(GameRuntime runtime, TrackerReader tracker, SmartSkillSession? session = null)
    {
        try
        {
            var live = session?.PerceptionBus?.Latest;
            if (live != null
                && live.UiState == SmartUiState.MainUi
                && live.IsOcrFresh(TimeSpan.FromMilliseconds(2500))
                && live.Tracker != null)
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
