using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Strategy;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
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
    /// 单次监控战斗分片时长（秒）：常规 45 秒避免大世界战斗中途无谓暂停重建队伍；拆塔/追气球 22 秒兼顾连招完整与跟进贴近。
    /// </summary>
    private const int DefaultSliceSeconds = 45;
    private const int CloseApproachSliceSeconds = 22;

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
        "大世界感知闭环自动战斗：自动开启持续索敌与旋转找怪，过远时先贴近目标（眼前已有近身敌人血条时自动豁免距离门控立刻清怪），战中无进度时自动跟进；参数 seconds 为总超时秒数（10~120，默认 50，建议 45~60 避免人为打断连招）、ignore_distance_gate（可选布尔，默认 false）。结果码：ok / progressed / too_far / reposition_needed / strategy_missing / timeout / failed。";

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
        var ignoreDistanceGate = SmartArgumentReader.Bool(args, "ignore_distance_gate", false);
        var elevatedTarget = SmartArgumentReader.Bool(args, "elevated_target", false)
                             || IsElevatedLlmTaskType(session.LlmAssessedTaskType);
        var tracker = new TrackerReader();
        // 贴近耗时计入本次 auto_fight 总预算，避免 3 次贴近把总时长拉长十几秒
        var totalWatch = Stopwatch.StartNew();

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 战前距离门控：若眼前已出现近身敌人血条（如路边 Lv.100 怪贴脸袭扰），或显式传 ignore_distance_gate，
            //    则直接豁免任务距离门控立刻清怪，防止被拒战挨打减员
            var preTracker = ReadTrackerSafe(runtime, tracker, session);
            var closeEnemyVisible = HasCloseEnemyInFrame(runtime, session);
            var skipDistanceGate = ShouldSkipDistanceGate(ignoreDistanceGate, closeEnemyVisible);
            var needsCloseApproach = !skipDistanceGate && NeedsMarkerDrivenApproach(preTracker, session.ActiveCommissionKnowledge);
            var markerVisible = preTracker?.MarkerXNormalized != null;
            var approachThreshold = needsCloseApproach ? CloseApproachDistanceMeters : DefaultApproachDistanceMeters;
            var sliceSeconds = needsCloseApproach ? CloseApproachSliceSeconds : DefaultSliceSeconds;

            if (skipDistanceGate)
            {
                TaskControl.Logger.LogInformation("智能任务：检测到眼前已有近身敌人血条（或显式豁免），跳过任务距离门控立即开战");
            }
            else
            {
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
                        new JObject { ["seconds"] = 4, ["sprint"] = true, ["stop_on_f"] = false, ["mark_teleport_blocked"] = false },
                        ct).ConfigureAwait(false);

                    if (approachResult.Code == "terrain_blocked")
                    {
                        return new SmartToolResult(false, "too_far",
                            $"目标距离过远且靠近途中地形受阻：{approachResult.Message}");
                    }

                    await Task.Delay(300, ct).ConfigureAwait(false);
                    if (HasCloseEnemyInFrame(runtime, session))
                    {
                        skipDistanceGate = true;
                        TaskControl.Logger.LogInformation("智能任务：贴近途中发现近身敌人血条，提前结束贴近并立即开战");
                        break;
                    }

                    preTracker = ReadTrackerSafe(runtime, tracker, session);
                    needsCloseApproach = needsCloseApproach || NeedsMarkerDrivenApproach(preTracker, session.ActiveCommissionKnowledge);
                    markerVisible = preTracker?.MarkerXNormalized != null;
                    approachThreshold = needsCloseApproach ? CloseApproachDistanceMeters : DefaultApproachDistanceMeters;
                    sliceSeconds = needsCloseApproach ? CloseApproachSliceSeconds : DefaultSliceSeconds;
                }

                // 若贴近后仍明显超过阈值且眼前无近身敌人，说明中间距离还很长，先交回导航而不是原地空挥技能
                var maxEngageDistance = needsCloseApproach ? approachThreshold + 4.0 : 24.0;
                if (!skipDistanceGate && preTracker?.DistanceMeters is { } distAfter && distAfter > maxEngageDistance)
                {
                    return new SmartToolResult(false, "too_far",
                        $"靠近后距目标仍有 {distAfter:0.#}m（阈值 {approachThreshold:0.#}m），暂不原地交技能，请先继续移动或贴近目标");
                }
            }

            // 1.5 配队敏感委托（狂风之核/高台哨塔/气球/元素法师等）战前自动选队一次，失败仅记日志不阻塞战斗
            if (ShouldAutoSelectPartyForFight(
                    config.SmartTaskConfig.EnableAutoPartySwitch,
                    config.LlmPartySelectConfig.Enabled,
                    session.ActiveCommissionTitle,
                    preTracker?.Text,
                    session.PartySwitchedForCommissionKey,
                    out var partyCommissionKey,
                    out var partyTaskHint))
            {
                session.PartySwitchedForCommissionKey = partyCommissionKey;
                try
                {
                    var selectedParty = await LlmPartySelector.ChooseAsync(
                        config, partyTaskHint, string.Empty, TaskControl.Logger, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(selectedParty)
                        && !string.Equals(session.ActivePartyName, selectedParty, StringComparison.Ordinal))
                    {
                        // 战前营地临场切队严禁离开现场传神像
                        var switched = await new SwitchPartyTask(runtime).Start(selectedParty, ct, recoverDeadAvatars: false).ConfigureAwait(false);
                        if (switched)
                        {
                            session.ActivePartyName = selectedParty;
                            AutoComboRuntime.Session = null;
                            TaskControl.Logger.LogInformation("智能委托：战前已按目标自动切换至队伍「{Party}」", selectedParty);
                        }
                    }
                }
                catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(ex, "智能委托：战前自动选队失败，继续使用当前队伍开战");
                }
            }

            // 2. 自动连招会话准备（复用内存 / 加载 User\AutoComboCache / 自动建树，失败降级自动选择）
            var useStrategyName = config.AutoFightConfig.StrategyName;
            var strategyRef = CombatStrategyResolver.Parse(useStrategyName);
            ComboTreeSession? preparedComboSession = null;
            if (strategyRef.Kind == CombatStrategyKind.Combo)
            {
                var comboReady = false;
                try
                {
                    await AutoComboBuildTask.EnsureComboSessionAsync(runtime, config, TaskControl.Logger, ct);
                    preparedComboSession = AutoComboRuntime.Session;
                    comboReady = preparedComboSession != null;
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

            // 建树准备（含首次 LLM 建树耗时）不计入本场战斗超时预算，避免建完树一刀未砍直接 timeout
            totalWatch.Restart();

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
                var beforeProgress0 = TrackerReader.ParseProgress(beforeSliceTracker?.Text);
                // 每片开始前按最新追踪文本重算目标类型与阈值，避免首次漏识别哨塔/气球后误拦开战
                needsCloseApproach = NeedsMarkerDrivenApproach(beforeSliceTracker, session.ActiveCommissionKnowledge);
                approachThreshold = needsCloseApproach ? CloseApproachDistanceMeters : DefaultApproachDistanceMeters;
                sliceSeconds = needsCloseApproach ? CloseApproachSliceSeconds : DefaultSliceSeconds;
                var enemyVisibleThisSlice = skipDistanceGate || HasCloseEnemyInFrame(runtime, session);
                // 常规 0/N 目标进圈无距离且视野内无敌人血条时，做两次换向环扫逼近以唤醒休眠遗迹守卫/埋地怪，
                // 仍未见敌再暂缓开战，避免误杀休眠怪或对空气连放多段 E（标记驱动的哨塔/气球直接豁免）
                var usedBlindAreaProbe = false;
                if (!enemyVisibleThisSlice
                    && !needsCloseApproach
                    && beforeSliceTracker?.DistanceMeters == null
                    && !TrackerReader.IsChallengeActive(beforeSliceTracker?.Text))
                {
                    if (elevatedTarget)
                    {
                        // LLM 已定性为海崖/烽火台/高台目标：彻底跳过盲目转向冲刺，避免冲下悬崖落海
                        if (session.BlindProbeFightCount < 2)
                        {
                            session.BlindProbeFightCount++;
                            usedBlindAreaProbe = true;
                            TaskControl.Logger.LogInformation(
                                "智能委托：已判定高台/海崖目标（elevated_target=true），跳过盲目冲刺并原地执行 14s 脱手技能清剿（第 {Round}/2 轮）",
                                session.BlindProbeFightCount);
                        }
                        else
                        {
                            return new SmartToolResult(false, "incomplete",
                                $"高台/海崖目标原地脱手技能试探已执行 {session.BlindProbeFightCount} 轮仍无水平血条进展（追踪：{beforeSliceTracker?.Text ?? "无"}），请更换角度或跳过");
                        }
                    }
                    else
                    {
                        await SearchAndAdvanceToEnemyInAreaAsync(runtime, 1, ct).ConfigureAwait(false);
                        await Task.Delay(250, ct).ConfigureAwait(false);
                        enemyVisibleThisSlice = HasCloseEnemyInFrame(runtime, session);
                        if (!enemyVisibleThisSlice)
                        {
                            await SearchAndAdvanceToEnemyInAreaAsync(runtime, 2, ct).ConfigureAwait(false);
                            await Task.Delay(250, ct).ConfigureAwait(false);
                            enemyVisibleThisSlice = HasCloseEnemyInFrame(runtime, session);
                        }

                        if (!enemyVisibleThisSlice && (beforeProgress0 == null || beforeProgress0.Value.Current == 0))
                        {
                            var probeKey = SmartSkillSession.NormalizeCommissionName(session.ActiveCommissionTitle);
                            if (string.IsNullOrEmpty(probeKey))
                            {
                                probeKey = SmartSkillSession.NormalizeCommissionName(
                                    SmartAgentLoop.NormalizeTrackerObjective(beforeSliceTracker?.Text));
                            }

                            if (ShouldAllowBlindAreaProbeFight(beforeSliceTracker, probeKey, session.BlindProbeFightAttemptedKey))
                            {
                                session.BlindProbeFightAttemptedKey = probeKey;
                                session.BlindProbeFightCount++;
                                usedBlindAreaProbe = true;
                                TaskControl.Logger.LogInformation("智能委托：圈内未见水平血条，放行 1 轮 12s 脱手技能试探（应对高台/烽火台残余怪）");
                            }
                            else
                            {
                                return new SmartToolResult(false, "incomplete",
                                    $"进入委托圈内两次环扫逼近仍未发现可攻击敌人（追踪：{beforeSliceTracker?.Text ?? "无"}），暂不对空气空放技能，请走近目标或切换高处候选传送点");
                            }
                        }
                    }
                }

                var currentSlice = usedBlindAreaProbe
                    ? Math.Min(elevatedTarget ? 14 : 12, remainingSeconds)
                    : Math.Min(sliceSeconds, remainingSeconds);
                var disableFinishDetect = usedBlindAreaProbe
                                          || ShouldDisableFinishDetect(
                                              TrackerReader.IsChallengeActive(beforeSliceTracker?.Text),
                                              session.ActiveCommissionKnowledge,
                                              beforeSliceTracker?.Text);
                var isTimedChallenge = CommissionIntentClassifier.IsActiveTimedChallenge(beforeSliceTracker?.Text)
                                       || session.ActiveCommissionKnowledge?.Category == CommissionCategory.TimedChallenge;
                var allowPostFightPickup = !usedBlindAreaProbe
                                           && !isTimedChallenge
                                           && (enemyVisibleThisSlice
                                               || skipDistanceGate
                                               || (beforeProgress0 is { Current: > 0 }));
                var param = BuildOverworldFightParam(
                    useStrategyName,
                    config.AutoFightConfig,
                    currentSlice,
                    disableFinishDetect,
                    allowPostFightPickup);
                // 持续索敌优先瞄准任务追踪标记方向的目标，避免自动战斗追着路边无关怪物打
                param.TargetHintProvider = () => ReadTrackerHint(session);
                param.StrictTargetHint = needsCloseApproach;

                // 外层 sliceCts 额外预留战后拾取宽限期，纯战斗时长由 param.Timeout 在战斗任务内部控制，
                // 避免刚确认清场进入 FightPickupHelper 就被分片超时一刀砍断
                var pickupGraceSeconds = param.PickDropsAfterFightEnabled
                    ? Math.Clamp(param.PickDropsAfterFightSeconds, 0, 25) + 5
                    : 5;
                using var sliceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                sliceCts.CancelAfter(TimeSpan.FromSeconds(currentSlice + pickupGraceSeconds));
                // 每片重新记录开战时间，配合 BlockCheckBeforeBattleSeconds 防止敌人尚未进战斗时被编队界面误判为战斗结束
                AutoFightTask.FightStartTime = DateTime.Now;
                bool sliceTimedOut = false;
                SoloTaskResult<NoData>? result = null;
                try
                {
                    if (strategyRef.Kind == CombatStrategyKind.Combo && preparedComboSession != null)
                    {
                        // 复用已准备好的连招会话，避免每片战斗重复 3 次队伍识别
                        result = await new AutoComboRunTask(runtime, config, preparedComboSession)
                            .RunAsync(param, sliceCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        result = await new AutoFightEntryTask(runtime, config)
                            .RunAsync(param, sliceCts.Token).ConfigureAwait(false);
                    }
                }
                catch (SoloTaskAbortException e)
                {
                    ct.ThrowIfCancellationRequested();
                    if (e.Result.Kind == SoloTaskResultKind.Failed)
                    {
                        return new SmartToolResult(false, "failed", e.Result.Message);
                    }
                    lastMessage = string.IsNullOrWhiteSpace(e.Result.Message) ? "自动战斗结束" : e.Result.Message;
                }
                catch (RetryException e)
                {
                    ct.ThrowIfCancellationRequested();
                    // 战斗引擎检测到阵亡/复苏弹窗并抛出 RetryException 时，由统一生存助手异步神像恢复并交回状态机重新接近
                    TaskControl.Logger.LogWarning("智能委托：战斗中断触发恢复重试（{Reason}）", e.Message);
                    var recoverResult = await SmartSurvivalHelper.TryRecoverIfDefeatedAsync(
                        runtime, config, session, ct, forceRecover: true).ConfigureAwait(false);
                    return recoverResult ?? new SmartToolResult(false, "retry_needed", e.Message);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && sliceCts.IsCancellationRequested)
                {
                    sliceTimedOut = true;
                }
                catch (NormalEndException) when (!ct.IsCancellationRequested && sliceCts.IsCancellationRequested)
                {
                    sliceTimedOut = true;
                }

                // 若战斗分片超时正好掐断了阵亡触发的大地图传送七天神像流程，使用外层未取消令牌把全队复活跑完，绝不留下大地图和死人
                if (sliceTimedOut)
                {
                    var interruptedDuringStatueTp = false;
                    using (var checkRa = runtime.CaptureToRectArea())
                    {
                        interruptedDuringStatueTp = Bv.IsInBigMapUi(checkRa);
                    }

                    if (interruptedDuringStatueTp)
                    {
                        TaskControl.Logger.LogWarning("智能委托：检测到战斗分片超时掐断了前往七天神像复活流程，使用外层令牌继续完成神像恢复");
                        var forcedRecover = await SmartSurvivalHelper.TryRecoverIfDefeatedAsync(
                            runtime, config, session, ct, forceRecover: true).ConfigureAwait(false);
                        if (forcedRecover != null)
                        {
                            return forcedRecover;
                        }
                    }
                }

                // 每片战斗结束后主动检查是否出现复苏弹窗，避免阵亡状态继续开下一片空转
                var postSliceRecover = await SmartSurvivalHelper.TryRecoverIfDefeatedAsync(runtime, config, session, ct)
                    .ConfigureAwait(false);
                if (postSliceRecover != null)
                {
                    return postSliceRecover;
                }

                if (!sliceTimedOut && result != null)
                {
                    if (result.ReasonCode == SoloTaskReasons.StrategyNotFound)
                    {
                        // 主线/世界任务/通用代理常见 5 人队或强制试用角色导致常规战斗策略无法匹配，自动降级为通用普攻+EQ轮替
                        if (session.MarkerMode != QuestMarkerMode.CommissionPurple)
                        {
                            TaskControl.Logger.LogInformation("智能任务：常规战斗策略未匹配（可能为试用角色/5人队），启用剧情通用战斗兜底");
                            var fallbackDuration = Math.Clamp(remainingSeconds, 8, 15);
                            return await RunStoryFallbackCombatAsync(runtime, fallbackDuration, ct).ConfigureAwait(false);
                        }

                        return new SmartToolResult(false, "strategy_missing", result.Message);
                    }

                    if (result.Kind == SoloTaskResultKind.Unverified
                        && result.Message?.Contains("超时", StringComparison.Ordinal) == true)
                    {
                        sliceTimedOut = true;
                    }
                    else if (result.Kind is SoloTaskResultKind.Failed or SoloTaskResultKind.Skipped)
                    {
                        if (session.MarkerMode != QuestMarkerMode.CommissionPurple
                            && result.Message?.Contains("队伍", StringComparison.Ordinal) == true)
                        {
                            TaskControl.Logger.LogInformation("智能任务：常规队伍识别失败（{Msg}），启用剧情通用战斗兜底", result.Message);
                            var fallbackDuration = Math.Clamp(remainingSeconds, 8, 15);
                            return await RunStoryFallbackCombatAsync(runtime, fallbackDuration, ct).ConfigureAwait(false);
                        }

                        return new SmartToolResult(false, "failed",
                            string.IsNullOrWhiteSpace(result.Message) ? "自动战斗失败" : result.Message);
                    }

                    lastMessage = string.IsNullOrWhiteSpace(result.Message) ? "自动战斗结束" : result.Message;
                }

                // 3.1 复核追踪器：若仍显示战斗/拆塔目标且距离较远，自动跟进贴近下一波/下一座哨塔/远处弓箭手
                // 分片刚结束，强制重截一帧读追踪器，避免沿用开战前的陈旧 OCR 误判
                var afterSliceTracker = ReadTrackerSafe(runtime, tracker, session, forceFresh: true);
                // 单次截图/OCR 失败也会返回 null：确认重读一次，避免把"读失败"误判成"目标消失=战斗成功"
                if (afterSliceTracker == null
                    && beforeSliceTracker != null
                    && !TrackerReader.IsChallengeActive(beforeSliceTracker.Text)
                    && CommissionIntentClassifier.Classify(beforeSliceTracker.Text) == CommissionIntent.Combat)
                {
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    afterSliceTracker = ReadTrackerSafe(runtime, tracker, session, forceFresh: true);
                }
                var afterProgress = TrackerReader.ParseProgress(afterSliceTracker?.Text);
                if (afterProgress is { } completedProgress && completedProgress.Current >= completedProgress.Total)
                {
                    return new SmartToolResult(true, "ok",
                        $"追踪进度已完成（{completedProgress.Current}/{completedProgress.Total}），自动校验委托进度");
                }

                // 普通战斗委托追踪栏消失通常表示魔物已清理；但若战前进度未满(如0/1)而追踪突然消失，
                // 多是转场/读失败/未真正接敌（狂风之核等飞行Boss未锁怪），不能报成功，交由后续重试/贴近
                var beforeProg0 = TrackerReader.ParseProgress(beforeSliceTracker?.Text);
                var beforeIncomplete = beforeProg0 is { } bp0 && bp0.Current < bp0.Total;
                if (afterSliceTracker == null
                    && beforeSliceTracker != null
                    && !beforeIncomplete
                    && !TrackerReader.IsChallengeActive(beforeSliceTracker.Text)
                    && CommissionIntentClassifier.Classify(beforeSliceTracker.Text) == CommissionIntent.Combat)
                {
                    return new SmartToolResult(true, "ok", "追踪目标已消失，自动校验委托进度");
                }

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
                        new JObject { ["seconds"] = 4, ["sprint"] = true, ["stop_on_f"] = false, ["mark_teleport_blocked"] = false },
                        ct).ConfigureAwait(false);

                    if (walkRes.Code == "terrain_blocked")
                    {
                        return new SmartToolResult(false, "reposition_needed",
                            $"战斗中尝试贴近残余目标时地形受阻（{walkRes.Message}）");
                    }

                    continue;
                }

                // 高台/海崖单次脱手试探本身已限制在 12~14s，无进展时立即交回 LLM 重新观察，不在同一次调用里连烧 2 轮额度
                if (usedBlindAreaProbe && elevatedTarget && noProgressThisSlice)
                {
                    return new SmartToolResult(false, "incomplete",
                        $"已原地执行高台/海崖脱手技能试探（第 {session.BlindProbeFightCount}/2 轮），追踪暂无变化，请结合画面确认是否需要更换位置或跳过");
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
                        // 圈内无紫标距离时：只要本片击杀数停滞，或战斗内部提前脱战退出（说明脚边已无怪），立刻环扫血条并冲刺逼近残余敌人
                        // 高台/海崖目标跳过盲冲跟进，防止二次冲下悬崖落海
                        if (!elevatedTarget && afterSliceTracker?.DistanceMeters == null && (stalledSlices > 0 || !sliceTimedOut))
                        {
                            await SearchAndAdvanceToEnemyInAreaAsync(runtime, Math.Max(1, stalledSlices), ct).ConfigureAwait(false);
                        }

                        TaskControl.Logger.LogInformation(
                            "智能委托：追踪进度 {Cur}/{Total} 未完成，继续索敌清剿（本片无增长累计 {Stalled} 次）",
                            progress.Current, progress.Total, stalledSlices);
                        continue;
                    }

                    // 时限耗尽但本片有击杀推进：返回 progressed（成功），让状态机计入进展，避免误杀有进展战斗
                    if (beforeProgress is { } bp && progress.Current > bp.Current)
                    {
                        return new SmartToolResult(true, "progressed",
                            $"战斗有进展：追踪 {progress.Current}/{progress.Total}，继续清剿残余");
                    }

                    // 即将返回 incomplete 前短等并强制重读一次追踪器，防止尾伤刚完成任务、左侧横幅延迟刷新导致误报 incomplete
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    var recheckTracker = ReadTrackerSafe(runtime, tracker, session, forceFresh: true);
                    var recheckProgress = TrackerReader.ParseProgress(recheckTracker?.Text);
                    var recheckSwitched = recheckTracker != null
                                          && CommissionIntentClassifier.Classify(recheckTracker.Text) == CommissionIntent.Combat
                                          && recheckProgress is { Current: 0 }
                                          && IsCombatTrackerSwitchedCommission(afterSliceTracker?.Text, recheckTracker.Text);
                    if (recheckTracker == null
                        || recheckProgress is { } done && done.Current >= done.Total)
                    {
                        TaskControl.Logger.LogInformation("智能委托：复核追踪发现任务已完成或目标已消失（{After}），按成功返回触发校验",
                            recheckTracker?.Text ?? "目标已消失");
                        return new SmartToolResult(true, "ok", "追踪复核显示战斗目标已完成或追踪已消失，自动校验委托进度");
                    }

                    if (recheckSwitched)
                    {
                        TaskControl.Logger.LogInformation("智能委托：复核追踪发现追踪目标已切换（{Before} -> {After}），不按战斗完成返回",
                            afterSliceTracker?.Text, recheckTracker.Text);
                        return new SmartToolResult(false, "incomplete",
                            $"追踪复核显示左侧追踪目标已切换为“{recheckTracker.Text}”（不再是当前战斗目标），请按最新追踪目标行动，勿原地重复 auto_fight");
                    }

                    if (recheckTracker.DistanceMeters is > 200)
                    {
                        return new SmartToolResult(false, "incomplete",
                            $"追踪复核显示残余目标距离约 {recheckTracker.DistanceMeters:0}m（{recheckTracker.Text}），已脱离近战圈，请先传送靠近或前往目标点后再调用 auto_fight");
                    }

                    var areaHint = afterSliceTracker?.DistanceMeters == null && progress.Current == 0
                        ? "注意：当前虽无距离（可能处于水平圈内）但 0/N 未接敌，目标很可能在头顶高台/山崖另一侧或已被遮挡；请换高处候选传送点 teleport_near_objective(candidate_index=0~7) 或绕坡上行，严禁原地重复 auto_fight。"
                        : "残余敌人需继续索敌或贴近后再次调用 auto_fight，请勿把本委托当作已完成";
                    return new SmartToolResult(false, "incomplete",
                        $"战斗未完成：追踪显示 {progress.Current}/{progress.Total}（{afterSliceTracker?.Text}），{areaHint}");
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

                var beforeWasIncompleteCombat = beforeSliceTracker != null
                                                && beforeIncomplete
                                                && CommissionIntentClassifier.Classify(beforeSliceTracker.Text) == CommissionIntent.Combat;
                var afterIntent = afterSliceTracker == null
                    ? CommissionIntent.Unknown
                    : CommissionIntentClassifier.Classify(afterSliceTracker.Text);
                var afterProgressIncomplete = TrackerReader.ParseProgress(afterSliceTracker?.Text) is { } afterProg
                                              && afterProg.Current < afterProg.Total;
                if (sliceTimedOut
                    && beforeWasIncompleteCombat
                    && afterSliceTracker != null
                    && !stillCombatTarget
                    && !noProgressThisSlice
                    && afterIntent is not CommissionIntent.Unknown and not CommissionIntent.Combat
                    && !afterProgressIncomplete)
                {
                    TaskControl.Logger.LogInformation(
                        "智能委托：战斗分片超时但追踪已切换（{Before} → {After}），判定战斗部分完成，提示校验进度",
                        beforeSliceTracker!.Text, afterSliceTracker.Text);
                    return new SmartToolResult(true, "progressed",
                        $"战斗分片超时，但追踪已从「{beforeSliceTracker.Text}」切换到「{afterSliceTracker.Text}」——委托可能已完成并自动切换追踪，请 read_commissions 校验进度后继续");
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
    /// 对配队敏感的高风险战斗/机关目标关键词（同一委托仅自动选队一次，避免常规小怪反复开关编队界面）。
    /// </summary>
    private static readonly string[] PartySensitiveKeywords =
    [
        "狂风之核", "哨塔", "气球", "深渊法师", "遗迹守卫", "遗迹猎者", "无相", "骗骗花", "丘丘王"
    ];

    /// <summary>
    /// 判断战前是否应触发一次 LLM 自动选队与切队。
    /// </summary>
    /// <param name="enableAutoPartySwitch">全局智能任务自动切队开关。</param>
    /// <param name="llmPartySelectEnabled">LLM 选队功能开关。</param>
    /// <param name="commissionTitle">当前委托标题。</param>
    /// <param name="trackerText">当前左侧追踪文本。</param>
    /// <param name="alreadySwitchedKey">本条委托已执行过选队的去重键。</param>
    /// <param name="commissionKey">输出本条委托去重键。</param>
    /// <param name="taskHint">输出交给 LLM 选队的任务特征描述。</param>
    internal static bool ShouldAutoSelectPartyForFight(
        bool enableAutoPartySwitch,
        bool llmPartySelectEnabled,
        string? commissionTitle,
        string? trackerText,
        string? alreadySwitchedKey,
        out string commissionKey,
        out string taskHint)
    {
        commissionKey = SmartSkillSession.NormalizeCommissionName(
            !string.IsNullOrWhiteSpace(commissionTitle) ? commissionTitle : trackerText);
        taskHint = string.Empty;

        if (!enableAutoPartySwitch || !llmPartySelectEnabled || string.IsNullOrEmpty(commissionKey))
        {
            return false;
        }

        if (string.Equals(commissionKey, alreadySwitchedKey, StringComparison.Ordinal))
        {
            return false;
        }

        var combined = $"{commissionTitle} {trackerText}";
        var hit = PartySensitiveKeywords.FirstOrDefault(k => combined.Contains(k, StringComparison.Ordinal));
        if (hit == null)
        {
            return false;
        }

        taskHint = $"每日委托战斗：{commissionTitle?.Trim()}（追踪：{trackerText?.Trim()}；涉及「{hit}」，请优先选择擅长应对该目标的队伍）";
        return true;
    }

    /// <summary>
    /// 判断战前是否应豁免任务距离门控直接开战（显式指定或眼前已出现近身敌人血条）。
    /// </summary>
    internal static bool ShouldSkipDistanceGate(bool ignoreDistanceGate, bool closeEnemyVisible)
        => ignoreDistanceGate || closeEnemyVisible;

    /// <summary>
    /// 检测当前画面是否已有近身敌人血条（优先读取后台 10Hz 感知总线零耗时快照，否则单帧检测）。
    /// </summary>
    private static bool HasCloseEnemyInFrame(GameRuntime runtime, SmartSkillSession session)
    {
        var live = session.PerceptionBus?.Latest;
        if (live != null
            && live.UiState == SmartUiState.MainUi
            && live.IsVisionFresh(TimeSpan.FromMilliseconds(450))
            && live.EnemyVisible)
        {
            return true;
        }

        try
        {
            using var ra = runtime.CaptureToRectArea();
            if (!GameObserver.IsPlayableMainUi(ra))
            {
                return false;
            }

            var scale = runtime.SystemInfo.AssetScale;
            var bars = AvatarRecognition.FindBloodBars(runtime, ra, updateLegendaryTracker: false);
            return bars.Any(b => b.x > (int)(200 * scale)
                                 && b.width >= 15 && b.width <= 260
                                 && b.height >= 3 && b.height <= 40);
        }
        catch (Exception e) when (e is not OperationCanceledException and not NormalEndException)
        {
            return false;
        }
    }

    /// <summary>
    /// 剧情试玩/5人队通用战斗兜底：不依赖 4 人头像与连招脚本，按短周期面向可见血条执行 E/Q + 普攻连段与轻闪避。
    /// </summary>
    private static async Task<SmartToolResult> RunStoryFallbackCombatAsync(
        GameRuntime runtime,
        int durationSeconds,
        CancellationToken ct)
    {
        var dpi = runtime.SystemInfo.DpiScale;
        var assetScale = runtime.SystemInfo.AssetScale;
        var sw = Stopwatch.StartNew();
        var cycle = 0;

        try
        {
            while (sw.Elapsed.TotalSeconds < durationSeconds)
            {
                ct.ThrowIfCancellationRequested();

                // 轻度面向画面内最近的敌人血条，防止背对怪物空挥
                using (var capture = runtime.CaptureToRectArea())
                {
                    if (Bv.IsInTalkUi(capture))
                    {
                        return new SmartToolResult(true, "progressed", "通用战斗期间已进入剧情对话，停止输出");
                    }

                    if (!GameObserver.IsPlayableMainUi(capture))
                    {
                        break;
                    }

                    var bars = AvatarRecognition.FindBloodBars(runtime, capture, updateLegendaryTracker: false)
                        .Where(b => b.x > (int)(200 * assetScale) && b.width >= 15 && b.width <= 260)
                        .ToList();
                    if (bars.Count > 0)
                    {
                        var centerX = capture.Width * 0.5;
                        var best = bars.OrderBy(b => Math.Abs((b.x + b.width * 0.5) - centerX)).First();
                        var offsetX = (best.x + best.width * 0.5) - centerX;
                        if (Math.Abs(offsetX) > 45)
                        {
                            InputHub.Foreground.Mouse.MoveMouseBy((int)(offsetX * 0.45 * dpi), 0);
                            await runtime.Delay(100, ct).ConfigureAwait(false);
                        }
                    }
                }

                // 依次尝试战技 E、爆发 Q（偶发轮次），其余时间打普攻连段
                InputHub.Foreground.SimulateAction(GIActions.ElementalSkill);
                await runtime.Delay(250, ct).ConfigureAwait(false);
                if (cycle % 2 == 0)
                {
                    InputHub.Foreground.SimulateAction(GIActions.ElementalBurst);
                    await runtime.Delay(250, ct).ConfigureAwait(false);
                }

                for (var hit = 0; hit < 4 && sw.Elapsed.TotalSeconds < durationSeconds; hit++)
                {
                    ct.ThrowIfCancellationRequested();
                    InputHub.Foreground.SimulateAction(GIActions.NormalAttack);
                    await runtime.Delay(320, ct).ConfigureAwait(false);
                }

                if (cycle % 3 == 2)
                {
                    InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard);
                    await runtime.Delay(180, ct).ConfigureAwait(false);
                }

                cycle++;
            }

            return new SmartToolResult(true, "progressed",
                $"已执行剧情通用试玩战斗兜底（{sw.Elapsed.TotalSeconds:0.#} 秒），请结合左侧追踪栏或截图确认敌情");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能任务：剧情通用战斗兜底异常");
            return new SmartToolResult(false, "exception", $"剧情通用战斗兜底异常：{e.Message}");
        }
    }

    /// <summary>
    /// 构造大世界智能委托专用的自动战斗参数：强制开启持续索敌与旋转找怪，避免背对敌人原地空放技能。
    /// </summary>
    internal static AutoFightParam BuildOverworldFightParam(
        string strategyName,
        AutoFightConfig baseConfig,
        int sliceSeconds,
        bool disableFinishDetect = false,
        bool allowPostFightPickup = true)
    {
        var param = new AutoFightParam(strategyName, baseConfig);
        var configuredTimeout = param.Timeout > 0 ? param.Timeout : sliceSeconds;
        param.Timeout = Math.Min(configuredTimeout, sliceSeconds);
        param.FightFinishDetectEnabled = !disableFinishDetect;
        param.PickDropsAfterFightEnabled = allowPostFightPickup && baseConfig.PickDropsAfterFightEnabled;
        param.EnableCombatTargeting = true;
        param.FinishDetectConfig.RotateFindEnemyEnabled = true;
        // 开战初期敌人可能尚未进入战斗，编队界面可以正常打开，不能据此直接判定战斗结束
        param.FinishDetectConfig.BlockCheckBeforeBattleSeconds = Math.Max(
            param.FinishDetectConfig.BlockCheckBeforeBattleSeconds,
            Math.Min(8.0, Math.Max(0.0, sliceSeconds - 3.0)));
        return param;
    }

    /// <summary>
    /// 委托区域圈内（无紫标距离）战斗进度停滞时的定向索敌逼近：先中键复位镜头俯仰，环扫 360° 识别红色敌人血条；
    /// 找到血条则对准并冲刺靠近，未找到则转向营地另一方向冲刺探索，避免在角落原地空放技能。
    /// </summary>
    private static async Task SearchAndAdvanceToEnemyInAreaAsync(
        GameRuntime runtime,
        int attempt,
        CancellationToken ct)
    {
        var dpi = runtime.SystemInfo.DpiScale;
        var assetScale = runtime.SystemInfo.AssetScale;

        // 1. 中键复位镜头俯仰，防止视角朝天或朝地漏检血条
        InputHub.Foreground.Mouse.MiddleButtonClick();
        await runtime.Delay(220, ct).ConfigureAwait(false);

        // 2. 分 6 步水平环扫 360°，一旦发现有效敌人血条立即居中并冲刺贴近
        var foundEnemy = false;
        const int scanSteps = 6;
        for (var step = 0; step < scanSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            using (var capture = runtime.CaptureToRectArea())
            {
                if (!GameObserver.IsPlayableMainUi(capture))
                {
                    return;
                }

                var bars = AvatarRecognition.FindBloodBars(runtime, capture)
                    .Where(b => b.x > (int)(200 * assetScale))
                    .ToList();
                if (bars.Count > 0)
                {
                    var centerX = capture.Width * 0.5;
                    var best = bars.OrderBy(b => Math.Abs((b.x + b.width * 0.5) - centerX)).First();
                    var offsetX = (best.x + best.width * 0.5) - centerX;
                    if (Math.Abs(offsetX) > 35)
                    {
                        InputHub.Foreground.Mouse.MoveMouseBy((int)(offsetX * 0.45 * dpi), 0);
                        await runtime.Delay(120, ct).ConfigureAwait(false);
                    }

                    foundEnemy = true;
                    TaskControl.Logger.LogInformation("智能委托：圈内环扫发现残余敌人血条（第 {Step} 步），冲刺逼近", step + 1);
                    break;
                }
            }

            if (step < scanSteps - 1)
            {
                InputHub.Foreground.Mouse.MoveMouseBy((int)(420 * dpi), 0);
                await runtime.Delay(180, ct).ConfigureAwait(false);
            }
        }

        // 3. 若环扫一周未见血条（如弓箭手躲在掩体/坡后），转向不同方向探索营地另一侧
        if (!foundEnemy)
        {
            var turnSign = attempt % 2 == 0 ? 1 : -1;
            InputHub.Foreground.Mouse.MoveMouseBy((int)(turnSign * 520 * dpi), 0);
            await runtime.Delay(150, ct).ConfigureAwait(false);
            TaskControl.Logger.LogInformation("智能委托：圈内环扫未见血条，转向冲刺探索营地残余敌人（第 {Attempt} 次）", attempt);
        }

        // 4. 冲刺前进贴近目标（150ms 切片实时监测水面/悬崖/离地，确保 finally 必然抬键）
        var sprintMs = foundEnemy ? 1600 : 2200;
        const int sliceMs = 150;

        bool CheckHazardOrEnemy(out bool sawEnemy)
        {
            sawEnemy = false;
            using var cap = runtime.CaptureToRectArea();
            var isMainUi = GameObserver.IsPlayableMainUi(cap);
            var motion = isMainUi ? Bv.GetMotionStatus(cap) : MotionStatus.Normal;
            var (waterAhead, voidAhead) = isMainUi
                ? LocomotionSafetyGate.ProbeForward(cap.SrcMat)
                : (false, false);
            if (ShouldAbortAreaAdvanceSprint(isMainUi, motion, waterAhead, voidAhead))
            {
                TaskControl.Logger.LogInformation(
                    "智能委托：圈内索敌冲刺前方检测到水面/悬崖或状态变化（主界面={MainUi}，运动={Motion}，水={Water}，悬崖={Void}），立即停步防坠落",
                    isMainUi, motion, waterAhead, voidAhead);
                return true;
            }

            if (!foundEnemy)
            {
                var bars = AvatarRecognition.FindBloodBars(runtime, cap)
                    .Where(b => b.x > (int)(200 * assetScale))
                    .ToList();
                sawEnemy = bars.Count > 0;
            }

            return false;
        }

        if (CheckHazardOrEnemy(out _))
        {
            return;
        }

        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
        InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard, KeyType.KeyDown);
        try
        {
            var elapsed = 0;
            while (elapsed < sprintMs)
            {
                ct.ThrowIfCancellationRequested();
                var wait = Math.Min(sliceMs, sprintMs - elapsed);
                await runtime.Delay(wait, ct).ConfigureAwait(false);
                elapsed += wait;

                if (CheckHazardOrEnemy(out var sawEnemy) || sawEnemy)
                {
                    break;
                }
            }
        }
        finally
        {
            InputHub.Foreground.SimulateAction(GIActions.SprintKeyboard, KeyType.KeyUp);
            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
        }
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
    /// 判断 LLM 判定的精细任务类型是否属于海崖/烽火台/高台目标（应跳过圈内盲冲直接原地放脱手技能）。
    /// </summary>
    internal static bool IsElevatedLlmTaskType(string? taskType)
    {
        if (string.IsNullOrWhiteSpace(taskType))
        {
            return false;
        }

        var norm = taskType.Trim();
        return string.Equals(norm, "combat_high_ground", StringComparison.OrdinalIgnoreCase)
               || string.Equals(norm, "high_ground", StringComparison.OrdinalIgnoreCase)
               || string.Equals(norm, "elevated", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断圈内索敌冲刺期间是否应立即停步（离开主界面、飞行/攀爬离地、或前方检测到水面/悬崖）。
    /// </summary>
    internal static bool ShouldAbortAreaAdvanceSprint(
        bool isMainUi,
        MotionStatus motion,
        bool waterAhead,
        bool voidAhead)
    {
        return !isMainUi || motion != MotionStatus.Normal || waterAhead || voidAhead;
    }

    private static readonly string[] BlindProbeKeywords =
    [
        "烽火台", "高台", "哨塔", "高处", "魔物", "敌人", "丘丘人", "盗宝团", "愚人众", "残余"
    ];

    /// <summary>
    /// 判断圈内水平视野未见到敌人血条时，是否允许放行 1 轮短时脱手技能试探（应对烽火台/木台高处弓箭手等水平视线盲区），
    /// 同一委托至多放行一次，避免对空气反复空放技能。
    /// </summary>
    internal static bool ShouldAllowBlindAreaProbeFight(
        TrackerObservation? tracker,
        string? currentCommissionKey,
        string? attemptedKey)
    {
        if (tracker == null
            || tracker.DistanceMeters != null
            || string.IsNullOrWhiteSpace(tracker.Text)
            || string.IsNullOrWhiteSpace(currentCommissionKey)
            || string.Equals(currentCommissionKey, attemptedKey, StringComparison.Ordinal))
        {
            return false;
        }

        if (CommissionIntentClassifier.Classify(tracker.Text) != CommissionIntent.Combat)
        {
            return false;
        }

        foreach (var keyword in BlindProbeKeywords)
        {
            if (tracker.Text.Contains(keyword, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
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

        if (knowledge?.Category is CommissionCategory.Escort or CommissionCategory.DestroyStructure)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(trackerText)
               && (trackerText.Contains("气球", StringComparison.Ordinal)
                   || trackerText.Contains("危险运输", StringComparison.Ordinal)
                   || trackerText.Contains("哨塔", StringComparison.Ordinal)
                   || trackerText.Contains("障碍物", StringComparison.Ordinal));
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
                if (GameObserver.IsPlayableMainUi(ra))
                {
                    return true;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException and not NormalEndException)
            {
                // 截图失败视为暂不在主界面，下一轮重试
            }

            await Task.Delay(400, ct).ConfigureAwait(false);
        }

        return false;
    }

    internal static bool IsCombatTrackerSwitchedCommission(string? beforeText, string? recheckText)
    {
        if (string.IsNullOrWhiteSpace(beforeText) || string.IsNullOrWhiteSpace(recheckText))
        {
            return false;
        }

        var beforeCore = StripBuiltinTitlesForCompare(beforeText);
        var recheckCore = StripBuiltinTitlesForCompare(recheckText);
        if (IsDegenerateObjectiveCore(beforeCore) || IsDegenerateObjectiveCore(recheckCore))
        {
            return false;
        }

        if (!SmartAgentLoop.HasMeaningfulTrackerChange(beforeCore, recheckCore))
        {
            return false;
        }

        var beforeBody = ExtractObjectiveBodyCore(beforeText);
        var recheckBody = ExtractObjectiveBodyCore(recheckText);
        if (beforeBody != null && recheckBody != null && !IsDegenerateObjectiveCore(beforeBody) && !IsDegenerateObjectiveCore(recheckBody))
        {
            return SmartAgentLoop.HasMeaningfulTrackerChange(beforeBody, recheckBody);
        }

        return true;
    }

    private static bool IsDegenerateObjectiveCore(string core)
    {
        return core.Length < 4 || Regex.IsMatch(core, @"^\d+/\d+$");
    }

    private static readonly string[] ObjectiveBodyPrefixes =
    [
        "消灭", "击败", "摧毁", "收集", "与", "前往", "调查", "保护", "护送", "驱赶", "清理", "清扫", "激活", "开启", "找到"
    ];

    private static string? ExtractObjectiveBodyCore(string text)
    {
        var normalized = SmartAgentLoop.NormalizeTrackerObjective(text);
        var pos = -1;
        foreach (var prefix in ObjectiveBodyPrefixes)
        {
            var idx = normalized.IndexOf(prefix, StringComparison.Ordinal);
            if (idx >= 0 && (pos < 0 || idx < pos))
            {
                pos = idx;
            }
        }

        return pos < 0 ? null : string.Concat(normalized.Substring(pos).Where(c => !char.IsWhiteSpace(c)));
    }

    private static string StripBuiltinTitlesForCompare(string text)
    {
        var normalized = string.Concat(SmartAgentLoop.NormalizeTrackerObjective(text).Where(c => !char.IsWhiteSpace(c)));
        foreach (var entry in CommissionKnowledgeBase.BuiltinEntries)
        {
            if (!string.IsNullOrWhiteSpace(entry.Title))
            {
                normalized = normalized.Replace(entry.Title, string.Empty, StringComparison.Ordinal);
            }

            if (entry.Aliases != null)
            {
                foreach (var alias in entry.Aliases)
                {
                    if (!string.IsNullOrWhiteSpace(alias) && alias.Length >= 3)
                    {
                        normalized = normalized.Replace(alias, string.Empty, StringComparison.Ordinal);
                    }
                }
            }
        }

        return normalized;
    }

    private static TrackerObservation? ReadTrackerSafe(GameRuntime runtime, TrackerReader tracker, SmartSkillSession? session = null, bool forceFresh = false)
    {
        try
        {
            // forceFresh：分片刚结束时总线上一次 OCR 可能仍是开战前的旧值（≤2.5s），必须重新截图读追踪器，避免用陈旧目标误判成功/贴近
            var live = forceFresh ? null : session?.PerceptionBus?.Latest;
            if (live != null
                && live.UiState == SmartUiState.MainUi
                && live.IsOcrFresh(TimeSpan.FromMilliseconds(2500))
                && live.Tracker != null)
            {
                return live.Tracker;
            }

            using var ra = runtime.CaptureToRectArea();
            if (!GameObserver.IsPlayableMainUi(ra))
            {
                return null;
            }

            return tracker.Read(ra, session?.MarkerMode ?? QuestMarkerMode.CommissionPurple);
        }
        catch (Exception e) when (e is not OperationCanceledException and not NormalEndException)
        {
            return null;
        }
    }
}
