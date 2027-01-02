using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.View.Pages.SoloTaskSettings;
using BetterGenshinImpact.ViewModel.SoloTaskSettings;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoWonderland;

/// <summary>
/// 智能奇域挑战独立任务（同时接入独立任务页、Pulonia 新一条龙与传统一条龙）：
/// 自动打开千星奇域活动页、OCR 解析任务进度、优先「创建房间」单人开局推进不同活动奇域（一鱼三吃）、
/// 局内轻心跳保活与结算退出、仅遇未知自定义界面时稀疏调用多模态 LLM 视觉破局、
/// 全程基于本地记忆库自动去重与拉黑避坑，并在结束后自动领奖并安全退回提瓦特。
/// </summary>
[SoloTaskInfo(TaskId, "智能奇域挑战",
    Description = "自动进入千星奇域活动页，OCR 识别任务进度并优先创建单人房间挑战不同活动奇域（一鱼三吃），支持挂机保活、稀疏 LLM 视觉破弹窗、本地避坑记忆与自动领奖",
    Group = "小游戏", Order = 518, OneDragonOrder = 9, WaitForMainUi = false)]
[SoloTaskSettingsView(typeof(AutoWonderlandSettingsView), typeof(AutoWonderlandSettingsViewModel))]
public sealed class AutoWonderlandTask : ISoloTask<AutoWonderlandParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "auto_wonderland";

    private const int MaxConsecutiveFailures = 3;
    private const int MaxLlmCallsPerRun = 12;

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;

    /// <summary>
    /// 创建智能奇域挑战任务。
    /// </summary>
    /// <param name="runtime">本次运行环境。</param>
    /// <param name="config">全局配置根。</param>
    public AutoWonderlandTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <inheritdoc />
    public async Task<SoloTaskResult<NoData>> RunAsync(AutoWonderlandParam param, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var cfg = _config.AutoWonderlandConfig ?? new AutoWonderlandConfig();
        var preferRoomMode = param?.PreferRoomMode ?? cfg.PreferRoomMode;
        var targetRounds = Math.Clamp(param?.TargetRoundsPerRun ?? cfg.TargetRoundsPerRun, 1, 12);
        var minStaySeconds = Math.Clamp(param?.MinStaySeconds ?? cfg.MinStaySeconds, 15, 300);
        var maxStageSeconds = Math.Clamp(param?.MaxStageSeconds ?? cfg.MaxStageSeconds, Math.Max(45, minStaySeconds), 600);
        var maxTotalMinutes = Math.Clamp(param?.MaxTotalMinutes ?? cfg.MaxTotalMinutes, 5, 60);
        var useLlmFallback = param?.UseLlmVisionFallback ?? cfg.UseLlmVisionFallback;
        var autoClaimRewards = param?.AutoClaimRewards ?? cfg.AutoClaimRewards;
        var preferredKeywords = ParseKeywords(param?.PreferredStageKeywords ?? cfg.PreferredStageKeywords);

        var stopwatch = Stopwatch.StartNew();
        var deadline = TimeSpan.FromMinutes(maxTotalMinutes);
        var llmCalls = 0;
        var completedRounds = 0;
        var consecutiveFailures = 0;
        var enteredWonderland = false;
        var goalSatisfied = false;
        var activityTitle = "默认奇域活动";
        var summary = string.Empty;
        WonderlandProgressSnapshot? firstProgress = null;
        WonderlandProgressSnapshot? lastKnownProgress = null;
        var effectiveMinStay = minStaySeconds;

        var logger = TaskControl.Logger;
        logger.LogInformation(
            "智能奇域挑战启动：目标 {Rounds} 局，优先房间={PreferRoom}，停留 {MinS}~{MaxS}s，LLM 兜底={UseLlm}，最长 {MaxMin}m",
            targetRounds, preferRoomMode, minStaySeconds, maxStageSeconds, useLlmFallback, maxTotalMinutes);

        try
        {
            _runtime.Window.FocusIfRequired();

            // 1. 打开千星奇域并定位活动页
            var activityOpened = await EnsureActivityPageAsync(
                useLlmFallback, () => llmCalls < MaxLlmCallsPerRun, () => llmCalls++, logger, ct)
                .ConfigureAwait(false);
            enteredWonderland = activityOpened || IsWonderlandPanelOpen();
            if (!activityOpened)
            {
                return SoloTaskResult.Failed("activity_page_not_found",
                    "未能打开并定位到千星奇域活动页，请确认已解锁千星奇域并按 F6 可正常打开面板。");
            }

            // 2. 主循环：读取进度 → 选图 → 建房/单人进局 → 局内保活/结算退出 → 核验涨进度
            for (var attempt = 1; attempt <= targetRounds * 2 && completedRounds < targetRounds; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (stopwatch.Elapsed >= deadline)
                {
                    logger.LogWarning("智能奇域挑战：达到总时长上限 {Min} 分钟，提前收尾", maxTotalMinutes);
                    break;
                }

                if (consecutiveFailures >= MaxConsecutiveFailures)
                {
                    logger.LogWarning("智能奇域挑战：连续失败 {Count} 次，触发止损熔断", consecutiveFailures);
                    break;
                }

                var beforeItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                if (!WonderlandEventParser.IsActivityPage(beforeItems))
                {
                    var recovered = await EnsureActivityPageAsync(
                        useLlmFallback, () => llmCalls < MaxLlmCallsPerRun, () => llmCalls++, logger, ct)
                        .ConfigureAwait(false);
                    if (!recovered)
                    {
                        consecutiveFailures++;
                        continue;
                    }

                    beforeItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                }

                var beforeProgress = WonderlandEventParser.ParseActivityPage(beforeItems);
                firstProgress ??= beforeProgress;
                lastKnownProgress = beforeProgress;
                if (!string.IsNullOrWhiteSpace(beforeProgress.ActivityTitle))
                {
                    activityTitle = beforeProgress.ActivityTitle;
                }

                logger.LogInformation(
                    "智能奇域挑战：当前活动「{Title}」积分={Score}/{MaxScore}，每日={Daily}/{DailyT}，房间={Room}/{RoomT}，不同奇域={Dist}/{DistT}",
                    activityTitle,
                    beforeProgress.CurrentScore?.ToString() ?? "?",
                    beforeProgress.MaxScore?.ToString() ?? "?",
                    beforeProgress.DailyCurrent?.ToString() ?? "?",
                    beforeProgress.DailyTarget?.ToString() ?? "?",
                    beforeProgress.RoomCurrent?.ToString() ?? "?",
                    beforeProgress.RoomTarget?.ToString() ?? "?",
                    beforeProgress.DistinctCurrent?.ToString() ?? "?",
                    beforeProgress.DistinctTarget?.ToString() ?? "?");

                if (WonderlandEventParser.IsGoalSatisfied(beforeProgress))
                {
                    goalSatisfied = true;
                    logger.LogInformation("智能奇域挑战：检测到当前活动目标已全部达标，提前结束挑战并进入领奖");
                    break;
                }

                var needDistinct = WonderlandEventParser.NeedsDistinctStages(beforeProgress);
                var wantRoom = preferRoomMode || WonderlandEventParser.NeedsRoomPlay(beforeProgress);
                var memory = WonderlandMemoryStore.GetActivity(activityTitle);

                // 从活动页底部挑选候选；不足时进入「前往奇域专题」挑选
                var chosenCard = WonderlandEventParser.PickNextCandidateStage(
                    beforeProgress.VisibleCards, memory, preferredKeywords, needDistinct);
                var openedTopicPage = false;

                if (chosenCard == null && (needDistinct || beforeProgress.VisibleCards.Count == 0))
                {
                    var topicBtn = WonderlandEventParser.FindButton(beforeItems, WonderlandButtonKind.GoToTopic);
                    if (topicBtn != null)
                    {
                        logger.LogInformation("智能奇域挑战：底栏无可用新奇域，点击「前往奇域专题」继续挑选");
                        WonderlandVisionHelper.ClickNormalized(_runtime, topicBtn.CenterX, topicBtn.CenterY);
                        await _runtime.Delay(1200, ct).ConfigureAwait(false);
                        openedTopicPage = true;

                        for (var page = 0; page < 2 && chosenCard == null; page++)
                        {
                            var topicItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                            var topicCards = WonderlandEventParser.ParseStageListPage(topicItems);
                            chosenCard = WonderlandEventParser.PickNextCandidateStage(
                                topicCards, memory, preferredKeywords, needDistinct);
                            if (chosenCard == null && page == 0)
                            {
                                InputHub.Foreground.Mouse.VerticalScroll(-6);
                                await _runtime.Delay(900, ct).ConfigureAwait(false);
                            }
                        }
                    }
                }

                // 若仍无候选且已达去重上限，允许回退复用未拉黑卡片
                if (chosenCard == null && needDistinct)
                {
                    var fallbackItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                    var fallbackCards = openedTopicPage
                        ? WonderlandEventParser.ParseStageListPage(fallbackItems)
                        : beforeProgress.VisibleCards;
                    chosenCard = WonderlandEventParser.PickNextCandidateStage(
                        fallbackCards, memory, preferredKeywords, needDistinct: false);
                }

                if (chosenCard == null)
                {
                    logger.LogWarning("智能奇域挑战：当前界面未识别到可挑战的奇域卡片");
                    consecutiveFailures++;
                    if (openedTopicPage)
                    {
                        WonderlandVisionHelper.PressAllowedKey("ESC");
                        await _runtime.Delay(800, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                logger.LogInformation("智能奇域挑战：选择奇域「{Stage}」（偏好分 {Score}，优先房间={WantRoom}）",
                    chosenCard.Name, chosenCard.PreferenceScore, wantRoom);
                WonderlandVisionHelper.ClickNormalized(_runtime, chosenCard.CenterX, chosenCard.CenterY);
                await _runtime.Delay(1100, ct).ConfigureAwait(false);

                // 3. 进局引导（最多 40s）
                var (enteredStage, usedRoom, blockedStage) = await EnterSelectedStageAsync(
                    chosenCard.Name, wantRoom, useLlmFallback, () => llmCalls < MaxLlmCallsPerRun, () => llmCalls++, logger, ct)
                    .ConfigureAwait(false);
                if (!enteredStage)
                {
                    WonderlandMemoryStore.RecordStageFailure(activityTitle, chosenCard.Name, immediateBlock: blockedStage);
                    consecutiveFailures++;
                    await ReturnToActivityPanelSafeAsync(useLlmFallback, () => llmCalls < MaxLlmCallsPerRun, () => llmCalls++, logger, ct)
                        .ConfigureAwait(false);
                    continue;
                }

                // 4. 局内保活与结算退出
                // 若上一局停留往返后进度未涨，自动加倍停留，并确保单局上限至少保留 60s 完整退出余量
                var maxStayCap = Math.Max(minStaySeconds, maxStageSeconds - 30);
                var stayThisRound = Math.Clamp(effectiveMinStay, minStaySeconds, maxStayCap);
                var roundMaxStageSeconds = Math.Max(maxStageSeconds, stayThisRound + 60);
                await StayAndExitStageAsync(
                    chosenCard.Name, stayThisRound, roundMaxStageSeconds,
                    useLlmFallback, () => llmCalls < MaxLlmCallsPerRun, () => llmCalls++, logger, ct)
                    .ConfigureAwait(false);

                // 5. 返回活动页并核验进度是否真实增长
                var backToActivity = await ReturnToActivityPanelSafeAsync(
                    useLlmFallback, () => llmCalls < MaxLlmCallsPerRun, () => llmCalls++, logger, ct)
                    .ConfigureAwait(false);
                if (!backToActivity)
                {
                    logger.LogWarning("智能奇域挑战：退出「{Stage}」后未能回到活动页复核进度", chosenCard.Name);
                    consecutiveFailures++;
                    continue;
                }

                var afterItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                var afterProgress = WonderlandEventParser.ParseActivityPage(afterItems);
                lastKnownProgress = afterProgress;
                logger.LogInformation("智能奇域挑战：进度核验「{Stage}」（停留≥{Stay}s）：{Diff}",
                    chosenCard.Name, stayThisRound, WonderlandEventParser.FormatProgressDiff(beforeProgress, afterProgress));
                if (WonderlandEventParser.HasProgressAdvanced(beforeProgress, afterProgress))
                {
                    WonderlandMemoryStore.RecordStageSuccess(activityTitle, chosenCard.Name, usedRoom);
                    completedRounds++;
                    consecutiveFailures = 0;
                    if (WonderlandEventParser.IsGoalSatisfied(afterProgress))
                    {
                        goalSatisfied = true;
                    }
                    logger.LogInformation("智能奇域挑战：「{Stage}」已核验涨进度（累计有效 {Done}/{Target}，房间={UsedRoom}）",
                        chosenCard.Name, completedRounds, targetRounds, usedRoom);
                }
                else
                {
                    WonderlandMemoryStore.RecordStageFailure(activityTitle, chosenCard.Name, immediateBlock: false);
                    consecutiveFailures++;
                    logger.LogWarning("智能奇域挑战：「{Stage}」退出后未检测到进度增长，已记入本地避坑统计", chosenCard.Name);
                    if (effectiveMinStay < maxStayCap)
                    {
                        effectiveMinStay = Math.Min(effectiveMinStay * 2, maxStayCap);
                        logger.LogWarning("智能奇域挑战：停留 {Stay}s 未涨进度，下一局停留提升到 {Next}s 验证是否时长不足", stayThisRound, effectiveMinStay);
                    }
                    else
                    {
                        logger.LogWarning("智能奇域挑战：停留 {Stay}s 未涨进度（已达提档上限 {Cap}s）", stayThisRound, maxStayCap);
                    }
                }
            }

            // 6. 自动领取奖励（活动页任务行「领取」+「查看奖励」里程碑）并核验积分变化
            var claimReport = "未执行领奖";
            if (autoClaimRewards && !ct.IsCancellationRequested)
            {
                claimReport = await TryClaimActivityRewardsAsync(logger, ct).ConfigureAwait(false);
            }

            // 7. 任务总核验：初始进度 → 最终进度
            var verdict = string.Empty;
            if (firstProgress != null)
            {
                var finalItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                if (WonderlandEventParser.IsActivityPage(finalItems))
                {
                    var parsedFinal = WonderlandEventParser.ParseActivityPage(finalItems);
                    // 领奖后部分已完成任务行文案变为「已领取」，若子任务计数丢失则回退保留领奖前快照，同时保留最新积分
                    var finalProgress = lastKnownProgress == null
                        ? parsedFinal
                        : parsedFinal with
                        {
                            DailyCurrent = parsedFinal.DailyCurrent ?? lastKnownProgress.DailyCurrent,
                            DailyTarget = parsedFinal.DailyTarget ?? lastKnownProgress.DailyTarget,
                            RoomCurrent = parsedFinal.RoomCurrent ?? lastKnownProgress.RoomCurrent,
                            RoomTarget = parsedFinal.RoomTarget ?? lastKnownProgress.RoomTarget,
                            DistinctCurrent = parsedFinal.DistinctCurrent ?? lastKnownProgress.DistinctCurrent,
                            DistinctTarget = parsedFinal.DistinctTarget ?? lastKnownProgress.DistinctTarget
                        };
                    goalSatisfied |= WonderlandEventParser.IsGoalSatisfied(finalProgress);
                    verdict = $"总核验：{WonderlandEventParser.FormatProgressDiff(firstProgress, finalProgress)}；目标{(WonderlandEventParser.IsGoalSatisfied(finalProgress) ? "已全部达标" : "未全部达标")}";
                }
                else
                {
                    verdict = "总核验：结束时未停在活动页，无法读取最终进度";
                }

                logger.LogInformation("智能奇域挑战：{Verdict}；领奖：{Claim}", verdict, claimReport);
            }

            summary = $"智能奇域挑战结束：活动「{activityTitle}」，有效推进 {completedRounds}/{targetRounds} 局，调用 LLM {llmCalls} 次，用时 {stopwatch.Elapsed.TotalMinutes:0.0} 分钟。{verdict}；领奖：{claimReport}";
            logger.LogInformation("{Summary}", summary);
            return goalSatisfied || completedRounds > 0
                ? SoloTaskResult.Success(summary)
                : SoloTaskResult.Partial("incomplete", summary);
        }
        finally
        {
            if (enteredWonderland && !ct.IsCancellationRequested)
            {
                await SafeExitWonderlandToTeyvatAsync(logger, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> EnsureActivityPageAsync(
        bool useLlmFallback,
        Func<bool> canCallLlm,
        Action onLlmCall,
        ILogger logger,
        CancellationToken ct)
    {
        // 先检查是否已经在活动页；若停留在房间或详情二级页，先彻底退回顶层
        var current = WonderlandVisionHelper.CaptureOcrItems(_runtime);
        if (WonderlandEventParser.IsRoomScreen(current))
        {
            await TryLeaveRoomScreenAsync(current, logger, ct).ConfigureAwait(false);
            current = WonderlandVisionHelper.CaptureOcrItems(_runtime);
        }

        for (var back = 0; back < 2 && WonderlandEventParser.IsStageDetailPage(current); back++)
        {
            logger.LogDebug("智能奇域：检测到处于奇域详情页，先按 ESC 退回顶栏页签");
            WonderlandVisionHelper.PressAllowedKey("ESC");
            await _runtime.Delay(700, ct).ConfigureAwait(false);
            current = WonderlandVisionHelper.CaptureOcrItems(_runtime);
        }

        if (WonderlandEventParser.IsActivityPage(current))
        {
            return true;
        }

        // 若未打开奇域面板，按 F6 打开（最多 8 次）
        var panelOpen = IsWonderlandPanelOpen();
        if (!panelOpen)
        {
            panelOpen = await NewRetry.WaitForElementAppear(
                _runtime,
                ElementRecognition.Get("WonderlandClose", _runtime.SystemInfo),
                () => InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_F6),
                ct,
                8,
                1000).ConfigureAwait(false);
        }

        if (!panelOpen)
        {
            // 若面板已在但模板未命中，再用 OCR 兜底判一次
            current = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            if (WonderlandEventParser.IsActivityPage(current))
            {
                return true;
            }

            return false;
        }

        // 在奇域面板内循环按 E 切换顶栏页签直到命中活动页（最多 6 次）
        string? prevSummary = null;
        for (var i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            var summary = string.Join(" | ", items.Take(10).Select(x => x.Text));
            logger.LogDebug("智能奇域：顶栏翻页第 {Index} 页 OCR 摘要：{Summary}", i + 1, summary);
            if (WonderlandEventParser.IsActivityPage(items))
            {
                return true;
            }

            if (WonderlandEventParser.IsRoomScreen(items))
            {
                await TryLeaveRoomScreenAsync(items, logger, ct).ConfigureAwait(false);
                prevSummary = null;
                continue;
            }

            if (WonderlandEventParser.IsStageDetailPage(items))
            {
                logger.LogDebug("智能奇域：翻页过程中检测到详情二级页，按 ESC 退出而非按 E");
                WonderlandVisionHelper.PressAllowedKey("ESC");
                await _runtime.Delay(800, ct).ConfigureAwait(false);
                prevSummary = null;
                continue;
            }

            // 若按 E 后页面摘要完全不变，尝试按一次 ESC 脱离未知子浮层
            if (prevSummary != null && string.Equals(prevSummary, summary, StringComparison.Ordinal))
            {
                logger.LogDebug("智能奇域：按 E 翻页未变化，尝试按 ESC 脱离当前子浮层");
                WonderlandVisionHelper.PressAllowedKey("ESC");
                await _runtime.Delay(800, ct).ConfigureAwait(false);
                prevSummary = null;
                continue;
            }

            prevSummary = summary;
            InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_E);
            await _runtime.Delay(1000, ct).ConfigureAwait(false);
        }

        // 稀疏 LLM 兜底：点击顶栏活动页签（如雪花/活动图标）
        if (useLlmFallback && canCallLlm())
        {
            var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            onLlmCall();
            var action = await WonderlandVisionHelper.TryAskLlmVisionAsync(
                _runtime, _config, "点击千星奇域顶部导航栏中的活动页签（如暖冬欢趣乐园游/雪花图标）进入活动任务页", items, logger, ct)
                .ConfigureAwait(false);
            if (action != null && await ExecuteLlmActionAsync(action, ct).ConfigureAwait(false))
            {
                await _runtime.Delay(1500, ct).ConfigureAwait(false);
                return WonderlandEventParser.IsActivityPage(WonderlandVisionHelper.CaptureOcrItems(_runtime));
            }
        }

        return false;
    }

    private async Task<(bool Entered, bool UsedRoom, bool Blocked)> EnterSelectedStageAsync(
        string stageName,
        bool wantRoom,
        bool useLlmFallback,
        Func<bool> canCallLlm,
        Action onLlmCall,
        ILogger logger,
        CancellationToken ct)
    {
        var tryRoom = wantRoom;
        var usedRoom = false;
        var triggeredStart = false;
        var awayFromLobbyFrames = 0;
        var noButtonStreak = 0;
        var lobbyF6Retried = false;
        var joinReadyAttempts = 0;
        var startClickStreak = 0;
        var roomStuckLlmTried = false;
        var lastItems = new List<WonderlandOcrItem>();
        (double X, double Y)? lastLlmClick = null;
        var enterSw = Stopwatch.StartNew();
        var enterDeadline = TimeSpan.FromSeconds(90);
        TimeSpan? lobbyTransitUntil = null;

        async Task<(bool Entered, bool UsedRoom, bool Blocked)> AbortWithRoomCleanupAsync(bool blocked)
        {
            if (WonderlandEventParser.IsRoomScreen(lastItems))
            {
                await TryLeaveRoomScreenAsync(lastItems, logger, ct).ConfigureAwait(false);
            }

            return (false, false, blocked);
        }

        while (enterSw.Elapsed < enterDeadline)
        {
            ct.ThrowIfCancellationRequested();
            var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            lastItems = items;

            if (WonderlandEventParser.IsMultiplayerRequiredNotice(items))
            {
                if (tryRoom)
                {
                    logger.LogInformation("智能奇域挑战：「{Stage}」房间模式需要多人，自动降级尝试单人游玩", stageName);
                    tryRoom = false;
                    triggeredStart = false;
                    awayFromLobbyFrames = 0;
                    startClickStreak = 0;
                    joinReadyAttempts = 0;
                    var confirmBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.ConfirmOrContinue);
                    if (confirmBtn != null)
                    {
                        WonderlandVisionHelper.ClickNormalized(_runtime, confirmBtn.CenterX, confirmBtn.CenterY);
                        await _runtime.Delay(700, ct).ConfigureAwait(false);
                    }
                    continue;
                }

                logger.LogWarning("智能奇域挑战：「{Stage}」必须多人游玩，已直接拉黑跳过", stageName);
                if (WonderlandEventParser.IsRoomScreen(items))
                {
                    await TryLeaveRoomScreenAsync(items, logger, ct).ConfigureAwait(false);
                }
                else
                {
                    WonderlandVisionHelper.PressAllowedKey("ESC");
                    await _runtime.Delay(700, ct).ConfigureAwait(false);
                }

                return (false, false, true);
            }

            var isRoomScreen = WonderlandEventParser.IsRoomScreen(items);
            if (isRoomScreen)
            {
                lobbyTransitUntil = null;
                usedRoom = true;

                // 房间界面先加入准备区空槽位，避免在等候区盲点「开始游戏」被弹窗拦截
                if (WonderlandEventParser.NeedsJoinReadySlot(items))
                {
                    if (joinReadyAttempts < 4)
                    {
                        var (rx, ry) = WonderlandEventParser.GetReadySlotClickPoint(items);
                        joinReadyAttempts++;
                        logger.LogInformation(
                            "智能奇域挑战：检测到房间准备区为空，点击准备区第 1 槽位 ({X:0.00}, {Y:0.00})（第 {Attempt}/4 次）",
                            rx, ry, joinReadyAttempts);
                        WonderlandVisionHelper.ClickNormalized(_runtime, rx, ry);
                        startClickStreak = 0;
                        noButtonStreak = 0;
                        triggeredStart = false;
                        awayFromLobbyFrames = 0;
                        await _runtime.Delay(900, ct).ConfigureAwait(false);
                        continue;
                    }

                    logger.LogWarning("智能奇域挑战：「{Stage}」连续 4 次点击准备区槽位仍未就绪，交由 LLM 诊断或退出", stageName);
                }
            }

            // 优先识别详情页「前往大厅」、房间与开局按钮，避免二级页被误判为已进局
            var lobbyBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.GoToLobby);
            if (lobbyBtn != null)
            {
                logger.LogInformation("智能奇域挑战：点击「{Text}」进入奇域大厅/准备页", lobbyBtn.Text);
                WonderlandVisionHelper.ClickNormalized(_runtime, lobbyBtn.CenterX, lobbyBtn.CenterY);
                await _runtime.Delay(900, ct).ConfigureAwait(false);
                TryClickConfirmTemplate();
                triggeredStart = false;
                awayFromLobbyFrames = 0;
                noButtonStreak = 0;
                lastLlmClick = null;
                lobbyTransitUntil = enterSw.Elapsed + TimeSpan.FromSeconds(22);
                lobbyF6Retried = false;
                startClickStreak = 0;
                joinReadyAttempts = 0;
                await _runtime.Delay(3000, ct).ConfigureAwait(false);
                continue;
            }

            var roomBtn = tryRoom ? WonderlandEventParser.FindButton(items, WonderlandButtonKind.CreateRoom) : null;
            if (roomBtn != null)
            {
                logger.LogInformation("智能奇域挑战：点击「{Text}」进入房间", roomBtn.Text);
                WonderlandVisionHelper.ClickNormalized(_runtime, roomBtn.CenterX, roomBtn.CenterY);
                usedRoom = true;
                lobbyTransitUntil = null;
                triggeredStart = false;
                awayFromLobbyFrames = 0;
                noButtonStreak = 0;
                startClickStreak = 0;
                joinReadyAttempts = 0;
                lastLlmClick = null;
                await _runtime.Delay(1200, ct).ConfigureAwait(false);
                continue;
            }

            var returnRoomBtn = tryRoom ? WonderlandEventParser.FindButton(items, WonderlandButtonKind.ReturnToRoom) : null;
            if (returnRoomBtn != null)
            {
                logger.LogInformation("智能奇域挑战：点击「{Text}」回到既有房间", returnRoomBtn.Text);
                WonderlandVisionHelper.ClickNormalized(_runtime, returnRoomBtn.CenterX, returnRoomBtn.CenterY);
                usedRoom = true;
                lobbyTransitUntil = null;
                triggeredStart = false;
                awayFromLobbyFrames = 0;
                noButtonStreak = 0;
                startClickStreak = 0;
                joinReadyAttempts = 0;
                lastLlmClick = null;
                await _runtime.Delay(1200, ct).ConfigureAwait(false);
                continue;
            }

            var startBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.StartMatch);
            if (startBtn != null)
            {
                lobbyTransitUntil = null;
                if (startClickStreak < 3)
                {
                    logger.LogInformation("智能奇域挑战：点击「{Text}」开始游玩", startBtn.Text);
                    WonderlandVisionHelper.ClickNormalized(_runtime, startBtn.CenterX, startBtn.CenterY);
                    startClickStreak++;
                    triggeredStart = true;
                    awayFromLobbyFrames = 0;
                    noButtonStreak = 0;
                    lastLlmClick = null;
                    await _runtime.Delay(1500, ct).ConfigureAwait(false);
                    continue;
                }

                // 连续点击开局按钮 ≥ 3 次无进展时熔断，先尝试一次 LLM 诊断，仍无进展则退房换图
                if (!roomStuckLlmTried && useLlmFallback && canCallLlm())
                {
                    roomStuckLlmTried = true;
                    onLlmCall();
                    var stuckGoal = $"已多次点击「{startBtn.Text}」但仍留在房间/准备页（{stageName}），请检查是否需要点击准备区空位、关闭阻挡弹窗或选择阵营；若确实无法开始请返回 abort。";
                    var llmAction = await WonderlandVisionHelper.TryAskLlmVisionAsync(
                        _runtime, _config, stuckGoal, items, logger, ct).ConfigureAwait(false);
                    if (llmAction != null)
                    {
                        if (string.Equals(llmAction.Action, "abort", StringComparison.OrdinalIgnoreCase))
                        {
                            return await AbortWithRoomCleanupAsync(blocked: false).ConfigureAwait(false);
                        }

                        await ExecuteLlmActionAsync(llmAction, ct).ConfigureAwait(false);
                        startClickStreak = 1;
                        noButtonStreak = 0;
                        await _runtime.Delay(900, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                logger.LogWarning("智能奇域挑战：连续点击开局按钮无进展，放弃「{Stage}」并退出房间", stageName);
                return await AbortWithRoomCleanupAsync(blocked: false).ConfigureAwait(false);
            }

            var soloBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.SoloPlay);
            if (soloBtn != null)
            {
                logger.LogInformation("智能奇域挑战：点击「{Text}」", soloBtn.Text);
                WonderlandVisionHelper.ClickNormalized(_runtime, soloBtn.CenterX, soloBtn.CenterY);
                usedRoom = false;
                lobbyTransitUntil = null;
                triggeredStart = true;
                awayFromLobbyFrames = 0;
                noButtonStreak = 0;
                startClickStreak = 0;
                lastLlmClick = null;
                await _runtime.Delay(1400, ct).ConfigureAwait(false);
                continue;
            }

            // 仅在已经触发过开局且无详情/大厅/房间按钮、连续 3 帧脱离奇域面板时才确认进入局内
            if (triggeredStart
                && !IsWonderlandPanelOpen()
                && !WonderlandEventParser.IsActivityPage(items)
                && !isRoomScreen
                && !WonderlandEventParser.IsStageDetailPage(items))
            {
                awayFromLobbyFrames++;
                if (awayFromLobbyFrames >= 3)
                {
                    logger.LogInformation("智能奇域挑战：已确认进入「{Stage}」（房间模式={UsedRoom}）", stageName, usedRoom);
                    return (true, usedRoom, false);
                }

                await _runtime.Delay(1000, ct).ConfigureAwait(false);
                continue;
            }

            awayFromLobbyFrames = 0;

            // 「前往大厅」传送加载期间静默等待，避免落地瞬间误调用 LLM 或误判 abort
            if (lobbyTransitUntil is { } until && enterSw.Elapsed < until)
            {
                if ((until - enterSw.Elapsed).TotalSeconds < 8 && !lobbyF6Retried && IsMainUiVisible())
                {
                    logger.LogDebug("智能奇域：前往大厅等待窗口将结束，尝试按 F6 拉起面板");
                    InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_F6);
                    lobbyF6Retried = true;
                }

                await _runtime.Delay(1200, ct).ConfigureAwait(false);
                continue;
            }

            noButtonStreak++;
            if (noButtonStreak >= 2 && useLlmFallback && canCallLlm())
            {
                onLlmCall();
                var goal = tryRoom
                    ? $"进入奇域「{stageName}」：若看到「前往大厅」请先点前往大厅；若已在大厅/房间请优先点创建房间、返回房间、加入准备区空槽位或开始游戏；若无上述按钮则点单人游玩。若仍停留在活动主页且无开局/房间按钮请返回 abort，严禁点击右上角搜索奇域。"
                    : $"进入奇域「{stageName}」：若看到「前往大厅」请先点前往大厅；否则点击单人游玩、加入准备区或开始游戏。若仍停留在活动主页且无开局按钮请返回 abort，严禁点击右上角搜索奇域。";
                var llmAction = await WonderlandVisionHelper.TryAskLlmVisionAsync(
                    _runtime, _config, goal, items, logger, ct).ConfigureAwait(false);
                if (llmAction != null)
                {
                    if (string.Equals(llmAction.Action, "abort", StringComparison.OrdinalIgnoreCase))
                    {
                        // 瞬时过渡画面可能导致 LLM 误报 abort，不直接一击永久拉黑，交由失败计数处理
                        return await AbortWithRoomCleanupAsync(blocked: false).ConfigureAwait(false);
                    }

                    // 防止 LLM 在无效按钮或搜索框上原地重复点击消耗预算
                    if (string.Equals(llmAction.Action, "click", StringComparison.OrdinalIgnoreCase))
                    {
                        if (lastLlmClick is { } prev)
                        {
                            var dx = llmAction.X - prev.X;
                            var dy = llmAction.Y - prev.Y;
                            if (Math.Sqrt(dx * dx + dy * dy) < 0.05)
                            {
                                logger.LogWarning("智能奇域挑战：LLM 在 ({X:0.00},{Y:0.00}) 重复点击无进展，提前中止「{Stage}」",
                                    llmAction.X, llmAction.Y, stageName);
                                return await AbortWithRoomCleanupAsync(blocked: false).ConfigureAwait(false);
                            }
                        }

                        lastLlmClick = (llmAction.X, llmAction.Y);
                    }

                    var executed = await ExecuteLlmActionAsync(llmAction, ct).ConfigureAwait(false);
                    if (executed && (string.Equals(llmAction.Action, "click", StringComparison.OrdinalIgnoreCase)
                                     || (string.Equals(llmAction.Action, "press_key", StringComparison.OrdinalIgnoreCase)
                                         && !string.Equals(llmAction.Key, "ESC", StringComparison.OrdinalIgnoreCase))))
                    {
                        var afterLlmItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                        lastItems = afterLlmItems;
                        if (!IsWonderlandPanelOpen()
                            && !WonderlandEventParser.IsRoomScreen(afterLlmItems)
                            && !WonderlandEventParser.IsStageDetailPage(afterLlmItems))
                        {
                            triggeredStart = true;
                        }
                    }

                    noButtonStreak = 0;
                }
            }

            await _runtime.Delay(1000, ct).ConfigureAwait(false);
        }

        return await AbortWithRoomCleanupAsync(blocked: false).ConfigureAwait(false);
    }

    private async Task StayAndExitStageAsync(
        string stageName,
        int minStaySeconds,
        int maxStageSeconds,
        bool useLlmFallback,
        Func<bool> canCallLlm,
        Action onLlmCall,
        ILogger logger,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var nextHeartbeat = TimeSpan.FromSeconds(12);
        var exitAttempted = false;
        var llmExitTried = false;
        var escPresses = 0;
        TimeSpan? lastEscAt = null;
        var menuDumped = false;

        logger.LogInformation("智能奇域挑战：局内保活等待「{Stage}」（最低 {MinS}s，上限 {MaxS}s）",
            stageName, minStaySeconds, maxStageSeconds);

        while (sw.Elapsed.TotalSeconds < maxStageSeconds)
        {
            ct.ThrowIfCancellationRequested();

            var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            // 仅在经过 8s 进局缓冲后，确认真正回到活动页才提前结束（避免被局内右上角关闭图标误判秒退）
            if (sw.Elapsed.TotalSeconds >= 8 && WonderlandEventParser.IsActivityPage(items))
            {
                return;
            }

            // 已按过 ESC 后优先走「返回提瓦特」（与官方 EnterAndExitWonderlandJob 相同的已验证路径：模板 + OCR 双保险）
            if (exitAttempted && await TryBackToTeyvatAsync(items, logger, ct).ConfigureAwait(false))
            {
                return;
            }

            // 检测自然结算画面或退出/确认弹窗（命中结算特征词时无需干等最低停留秒数）
            var isSettlement = WonderlandEventParser.IsSettlementScreen(items);
            var exitBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.ExitStage);
            if (exitBtn != null && (isSettlement || sw.Elapsed.TotalSeconds >= minStaySeconds || exitAttempted))
            {
                logger.LogInformation("智能奇域挑战：检测到退出/结算按钮「{Text}」（提前结算={IsSettlement}）", exitBtn.Text, isSettlement);
                WonderlandVisionHelper.ClickNormalized(_runtime, exitBtn.CenterX, exitBtn.CenterY);
                await _runtime.Delay(1000, ct).ConfigureAwait(false);
                TryClickConfirmTemplate();
                await _runtime.Delay(1200, ct).ConfigureAwait(false);
                exitAttempted = true;
                continue;
            }

            if (exitAttempted || isSettlement)
            {
                var confirmBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.ConfirmOrContinue);
                if (confirmBtn != null)
                {
                    WonderlandVisionHelper.ClickNormalized(_runtime, confirmBtn.CenterX, confirmBtn.CenterY);
                    if (isSettlement)
                    {
                        exitAttempted = true;
                    }
                    await _runtime.Delay(900, ct).ConfigureAwait(false);
                    continue;
                }
            }

            // 达到最低停留时长后主动按 ESC 呼出退出菜单
            if (sw.Elapsed.TotalSeconds >= minStaySeconds && !exitAttempted)
            {
                logger.LogInformation("智能奇域挑战：「{Stage}」已满最低停留 {MinS}s，主动按 ESC 准备退出", stageName, minStaySeconds);
                WonderlandVisionHelper.PressAllowedKey("ESC");
                exitAttempted = true;
                escPresses = 1;
                lastEscAt = sw.Elapsed;
                await _runtime.Delay(1000, ct).ConfigureAwait(false);
                continue;
            }

            // ESC 后 4s 仍未发现退出入口：记录一次完整 OCR 摘要，便于定位真实菜单文案
            if (exitAttempted && !menuDumped && lastEscAt is { } dumpAt && sw.Elapsed - dumpAt > TimeSpan.FromSeconds(4))
            {
                menuDumped = true;
                logger.LogInformation("智能奇域挑战：ESC 后未见退出入口，当前画面 OCR：{Summary}", SummarizeItems(items));
            }

            // ESC 可能被游戏吞键：8s 内仍无任何退出入口则补按，最多 3 次（避免反复开关菜单）
            if (exitAttempted && escPresses < 3 && lastEscAt is { } escAt && sw.Elapsed - escAt > TimeSpan.FromSeconds(8))
            {
                WonderlandVisionHelper.PressAllowedKey("ESC");
                escPresses++;
                lastEscAt = sw.Elapsed;
                logger.LogInformation("智能奇域挑战：补按 ESC（第 {N}/3 次）", escPresses);
                await _runtime.Delay(1000, ct).ConfigureAwait(false);
                continue;
            }

            // 局内轻心跳防挂机踢出
            if (!exitAttempted && sw.Elapsed >= nextHeartbeat)
            {
                InputHub.Foreground.Mouse.MoveMouseBy(35, 0);
                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                try
                {
                    await _runtime.Delay(120, ct).ConfigureAwait(false);
                }
                finally
                {
                    InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
                }

                nextHeartbeat = sw.Elapsed.Add(TimeSpan.FromSeconds(12));
            }

            // 若主动按 ESC 后仍未找到退出按钮，最多调用 1 次 LLM 破局
            if (exitAttempted && !llmExitTried && useLlmFallback && canCallLlm() && sw.Elapsed.TotalSeconds >= minStaySeconds + 8)
            {
                llmExitTried = true;
                onLlmCall();
                var llmAction = await WonderlandVisionHelper.TryAskLlmVisionAsync(
                    _runtime, _config, "当前在奇域关卡内或结算界面，请点击离开/返回大厅/退出/继续按钮返回奇域活动页。", items, logger, ct)
                    .ConfigureAwait(false);
                if (llmAction != null)
                {
                    await ExecuteLlmActionAsync(llmAction, ct).ConfigureAwait(false);
                }
            }

            await _runtime.Delay(2500, ct).ConfigureAwait(false);
        }

        // 超时强制安全退出
        logger.LogWarning("智能奇域挑战：「{Stage}」达到单局上限 {MaxS}s，尝试强制退出", stageName, maxStageSeconds);
        for (var i = 0; i < 4; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (IsWonderlandPanelOpen())
            {
                return;
            }

            // 先看菜单是否已经弹出，避免再按 ESC 把它关掉
            var preItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            if (await TryBackToTeyvatAsync(preItems, logger, ct).ConfigureAwait(false))
            {
                return;
            }

            WonderlandVisionHelper.PressAllowedKey("ESC");
            await _runtime.Delay(900, ct).ConfigureAwait(false);
            var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            if (await TryBackToTeyvatAsync(items, logger, ct).ConfigureAwait(false))
            {
                return;
            }

            logger.LogInformation("智能奇域挑战：强制退出第 {N} 轮仍未见返回入口，OCR：{Summary}", i + 1, SummarizeItems(items));
            var exitBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.ExitStage);
            if (exitBtn != null)
            {
                WonderlandVisionHelper.ClickNormalized(_runtime, exitBtn.CenterX, exitBtn.CenterY);
                await _runtime.Delay(800, ct).ConfigureAwait(false);
                TryClickConfirmTemplate();
                await _runtime.Delay(1200, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ReturnToActivityPanelSafeAsync(
        bool useLlmFallback,
        Func<bool> canCallLlm,
        Action onLlmCall,
        ILogger logger,
        CancellationToken ct)
    {
        var backToTeyvatTried = false;
        for (var i = 0; i < 6; i++)
        {
            ct.ThrowIfCancellationRequested();
            var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            if (WonderlandEventParser.IsActivityPage(items))
            {
                return true;
            }

            // 局内/大厅 ESC 菜单里有「返回提瓦特」时直接走官方已验证路径回到大世界，每轮最多尝试一次避免重复 90s 干等
            if (!backToTeyvatTried && HasBackToTeyvatEntry(items))
            {
                backToTeyvatTried = true;
                if (await TryBackToTeyvatAsync(items, logger, ct).ConfigureAwait(false))
                {
                    continue;
                }
            }

            if (WonderlandEventParser.IsRoomScreen(items))
            {
                await TryLeaveRoomScreenAsync(items, logger, ct).ConfigureAwait(false);
                continue;
            }

            if (IsWonderlandPanelOpen())
            {
                return await EnsureActivityPageAsync(useLlmFallback, canCallLlm, onLlmCall, logger, ct).ConfigureAwait(false);
            }

            var exitBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.ExitStage);
            if (exitBtn != null)
            {
                WonderlandVisionHelper.ClickNormalized(_runtime, exitBtn.CenterX, exitBtn.CenterY);
                await _runtime.Delay(800, ct).ConfigureAwait(false);
                TryClickConfirmTemplate();
            }
            else if (IsMainUiVisible())
            {
                return await EnsureActivityPageAsync(useLlmFallback, canCallLlm, onLlmCall, logger, ct).ConfigureAwait(false);
            }
            else
            {
                WonderlandVisionHelper.PressAllowedKey("ESC");
            }

            await _runtime.Delay(1000, ct).ConfigureAwait(false);
        }

        return false;
    }

    /// <summary>
    /// 领取活动奖励并核验：先点活动页任务行右侧的「领取」，再打开「查看奖励」领取里程碑，最后对比积分变化。
    /// </summary>
    /// <returns>领奖核验文字报告（已写入日志并拼入任务结果）。</returns>
    private async Task<string> TryClaimActivityRewardsAsync(ILogger logger, CancellationToken ct)
    {
        var claimClicks = 0;
        try
        {
            var onPage = await ReturnToActivityPanelSafeAsync(false, () => false, () => { }, logger, ct).ConfigureAwait(false);
            if (!onPage)
            {
                logger.LogWarning("智能奇域挑战：领奖前未能回到活动页，跳过领奖");
                return "未回到活动页，未领奖";
            }

            var startItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            var scoreBefore = WonderlandEventParser.ParseActivityPage(startItems).CurrentScore;

            // 1. 活动页任务行右侧的「领取」按钮（每点一个关闭奖励弹窗后重新识别）
            for (var i = 0; i < 8; i++)
            {
                ct.ThrowIfCancellationRequested();
                var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                if (!WonderlandEventParser.IsActivityPage(items))
                {
                    if (IsWonderlandPanelOpen())
                    {
                        WonderlandVisionHelper.PressAllowedKey("ESC");
                        await _runtime.Delay(900, ct).ConfigureAwait(false);
                        continue;
                    }

                    break;
                }

                var claim = WonderlandEventParser.FindClaimButton(items, taskAreaOnly: true);
                if (claim == null)
                {
                    break;
                }

                logger.LogInformation("智能奇域挑战：点击任务「{Text}」({X:0.00},{Y:0.00}) 领取奖励", claim.Text, claim.CenterX, claim.CenterY);
                WonderlandVisionHelper.ClickNormalized(_runtime, claim.CenterX, claim.CenterY);
                claimClicks++;
                await _runtime.Delay(1500, ct).ConfigureAwait(false);

                // 关闭获得奖励弹窗（先找确认/继续，其次按 ESC）
                var afterClaim = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                if (!WonderlandEventParser.IsActivityPage(afterClaim))
                {
                    var confirm = WonderlandEventParser.FindButton(afterClaim, WonderlandButtonKind.ConfirmOrContinue);
                    if (confirm != null)
                    {
                        WonderlandVisionHelper.ClickNormalized(_runtime, confirm.CenterX, confirm.CenterY);
                    }
                    else
                    {
                        WonderlandVisionHelper.PressAllowedKey("ESC");
                    }

                    await _runtime.Delay(1000, ct).ConfigureAwait(false);
                }
            }

            // 2. 「查看奖励」面板里的阶段里程碑奖励
            var pageItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            var viewRewardsBtn = WonderlandEventParser.FindButton(pageItems, WonderlandButtonKind.ViewRewards);
            if (viewRewardsBtn != null)
            {
                logger.LogInformation("智能奇域挑战：打开「查看奖励」领取里程碑奖励");
                WonderlandVisionHelper.ClickNormalized(_runtime, viewRewardsBtn.CenterX, viewRewardsBtn.CenterY);
                await _runtime.Delay(1200, ct).ConfigureAwait(false);

                for (var j = 0; j < 5; j++)
                {
                    ct.ThrowIfCancellationRequested();
                    var rewardItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                    if (j == 0)
                    {
                        logger.LogInformation("智能奇域挑战：奖励面板 OCR：{Summary}", SummarizeItems(rewardItems));
                    }

                    var claimBtn = WonderlandEventParser.FindClaimButton(rewardItems, taskAreaOnly: false);
                    if (claimBtn == null)
                    {
                        break;
                    }

                    logger.LogInformation("智能奇域挑战：奖励面板点击「{Text}」", claimBtn.Text);
                    WonderlandVisionHelper.ClickNormalized(_runtime, claimBtn.CenterX, claimBtn.CenterY);
                    claimClicks++;
                    await _runtime.Delay(1300, ct).ConfigureAwait(false);

                    // 关闭里程碑领取后的获得物品全屏遮罩
                    var postClaimItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                    var postConfirm = WonderlandEventParser.FindButton(postClaimItems, WonderlandButtonKind.ConfirmOrContinue);
                    if (postConfirm != null)
                    {
                        WonderlandVisionHelper.ClickNormalized(_runtime, postConfirm.CenterX, postConfirm.CenterY);
                    }
                    else
                    {
                        WonderlandVisionHelper.ClickNormalized(_runtime, 0.50, 0.90);
                    }

                    await _runtime.Delay(700, ct).ConfigureAwait(false);
                }

                for (var esc = 0; esc < 2; esc++)
                {
                    if (WonderlandEventParser.IsActivityPage(WonderlandVisionHelper.CaptureOcrItems(_runtime)))
                    {
                        break;
                    }

                    WonderlandVisionHelper.PressAllowedKey("ESC");
                    await _runtime.Delay(800, ct).ConfigureAwait(false);
                }
            }

            // 3. 确保回到活动页后核验积分变化
            if (!await ReturnToActivityPanelSafeAsync(false, () => false, () => { }, logger, ct).ConfigureAwait(false))
            {
                return $"点击领取 {claimClicks} 次，但未能回到活动页核验积分";
            }

            var scoreAfter = WonderlandEventParser.ParseActivityPage(WonderlandVisionHelper.CaptureOcrItems(_runtime)).CurrentScore;
            string report;
            if (claimClicks == 0)
            {
                report = "未发现可领取按钮（本轮可能没有已达成任务，或领取文案与预期不符）";
                logger.LogWarning("智能奇域挑战：领奖核验：{Report}", report);
            }
            else if (scoreBefore.HasValue && scoreAfter.HasValue && scoreAfter > scoreBefore)
            {
                report = $"点击领取 {claimClicks} 次，积分 {scoreBefore}→{scoreAfter}（已生效）";
                logger.LogInformation("智能奇域挑战：领奖核验：{Report}", report);
            }
            else
            {
                report = $"点击领取 {claimClicks} 次，积分 {scoreBefore?.ToString() ?? "?"}→{scoreAfter?.ToString() ?? "?"}（未观察到积分增长，领取可能未生效或积分不随领取增长）";
                logger.LogWarning("智能奇域挑战：领奖核验：{Report}", report);
            }

            return report;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not NormalEndException)
        {
            logger.LogWarning(ex, "智能奇域挑战：自动领取奖励失败（已忽略）");
            return $"领取过程异常（已点击 {claimClicks} 次）：{ex.Message}";
        }
    }

    private async Task SafeExitWonderlandToTeyvatAsync(ILogger logger, CancellationToken ct)
    {
        try
        {
            // 1. 若奇域面板仍打开，先点右上角关闭或按 ESC
            for (var i = 0; i < 3; i++)
            {
                if (!IsWonderlandPanelOpen())
                {
                    break;
                }

                using (var ra = _runtime.CaptureToRectArea())
                {
                    if (!Bv.FindAndClick(ra, ElementRecognition.Get("WonderlandClose", ra)))
                    {
                        WonderlandVisionHelper.PressAllowedKey("ESC");
                    }
                }

                await _runtime.Delay(800, ct).ConfigureAwait(false);
            }

            // 2. 若仍停留在关卡/房间内（无 BtnBackTeyvat 且非奇域面板），先执行离关回大厅
            for (var i = 0; i < 3; i++)
            {
                using (var ra = _runtime.CaptureToRectArea())
                {
                    if (!ra.Find(ElementRecognition.Get("BtnBackTeyvat", ra)).IsEmpty())
                    {
                        break;
                    }
                }

                var items = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                if (WonderlandEventParser.IsRoomScreen(items))
                {
                    await TryLeaveRoomScreenAsync(items, logger, ct).ConfigureAwait(false);
                    continue;
                }

                var exitStageBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.ExitStage);
                if (exitStageBtn != null)
                {
                    logger.LogInformation("智能奇域挑战：收尾检测到关卡/房间退出按钮「{Text}」，先退回大厅", exitStageBtn.Text);
                    WonderlandVisionHelper.ClickNormalized(_runtime, exitStageBtn.CenterX, exitStageBtn.CenterY);
                    await _runtime.Delay(900, ct).ConfigureAwait(false);
                    TryClickConfirmTemplate();
                    await _runtime.Delay(1500, ct).ConfigureAwait(false);
                    continue;
                }

                if (IsMainUiVisible())
                {
                    WonderlandVisionHelper.PressAllowedKey("ESC");
                    await _runtime.Delay(900, ct).ConfigureAwait(false);
                    var escItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                    var escExitBtn = WonderlandEventParser.FindButton(escItems, WonderlandButtonKind.ExitStage);
                    if (escExitBtn != null)
                    {
                        logger.LogInformation("智能奇域挑战：收尾 ESC 菜单命中「{Text}」，先退回大厅", escExitBtn.Text);
                        WonderlandVisionHelper.ClickNormalized(_runtime, escExitBtn.CenterX, escExitBtn.CenterY);
                        await _runtime.Delay(900, ct).ConfigureAwait(false);
                        TryClickConfirmTemplate();
                        await _runtime.Delay(1500, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                break;
            }

            // 3. 检测是否仍在千星奇域大厅（按 ESC 若出现 BtnBackTeyvat 则点击返回提瓦特）
            var backFound = false;
            using (var ra = _runtime.CaptureToRectArea())
            {
                backFound = !ra.Find(ElementRecognition.Get("BtnBackTeyvat", ra)).IsEmpty();
            }

            if (!backFound && IsMainUiVisible())
            {
                WonderlandVisionHelper.PressAllowedKey("ESC");
                await _runtime.Delay(900, ct).ConfigureAwait(false);
                using var ra = _runtime.CaptureToRectArea();
                backFound = !ra.Find(ElementRecognition.Get("BtnBackTeyvat", ra)).IsEmpty();
                if (!backFound)
                {
                    // 已在提瓦特，关闭 ESC 菜单回到大世界
                    WonderlandVisionHelper.PressAllowedKey("ESC");
                    await _runtime.Delay(500, ct).ConfigureAwait(false);
                    return;
                }
            }

            if (backFound)
            {
                logger.LogInformation("智能奇域挑战：正在从千星奇域大厅返回提瓦特");
                await TryBackToTeyvatAsync(WonderlandVisionHelper.CaptureOcrItems(_runtime), logger, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
        {
            logger.LogWarning(ex, "智能奇域挑战：安全退回提瓦特时出现异常");
        }
    }

    private async Task<bool> ExecuteLlmActionAsync(WonderlandLlmAction action, CancellationToken ct)
    {
        switch (action.Action)
        {
            case "click":
                WonderlandVisionHelper.ClickNormalized(_runtime, action.X, action.Y);
                await _runtime.Delay(600, ct).ConfigureAwait(false);
                return true;
            case "press_key":
                if (WonderlandVisionHelper.PressAllowedKey(action.Key))
                {
                    await _runtime.Delay(600, ct).ConfigureAwait(false);
                    return true;
                }
                return false;
            case "wait":
                await _runtime.Delay(1200, ct).ConfigureAwait(false);
                return true;
            default:
                return false;
        }
    }

    private async Task<bool> TryLeaveRoomScreenAsync(
        IReadOnlyList<WonderlandOcrItem>? initialItems,
        ILogger logger,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var items = attempt == 0 && initialItems is { Count: > 0 }
                ? initialItems.ToList()
                : WonderlandVisionHelper.CaptureOcrItems(_runtime);
            if (!WonderlandEventParser.IsRoomScreen(items))
            {
                return true;
            }

            var (ex, ey) = WonderlandEventParser.GetExitRoomClickPoint(items);
            logger.LogInformation("智能奇域挑战：点击右上角退出房间 ({X:0.00}, {Y:0.00})", ex, ey);
            WonderlandVisionHelper.ClickNormalized(_runtime, ex, ey);
            await _runtime.Delay(700, ct).ConfigureAwait(false);
            TryClickConfirmTemplate();

            var confirmItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
            var confirmBtn = WonderlandEventParser.FindButton(confirmItems, WonderlandButtonKind.ConfirmOrContinue);
            if (confirmBtn != null)
            {
                WonderlandVisionHelper.ClickNormalized(_runtime, confirmBtn.CenterX, confirmBtn.CenterY);
            }

            await _runtime.Delay(1000, ct).ConfigureAwait(false);
        }

        return !WonderlandEventParser.IsRoomScreen(WonderlandVisionHelper.CaptureOcrItems(_runtime));
    }

    /// <summary>
    /// 若 ESC 菜单中出现「返回提瓦特」（模板优先，OCR 兜底），点击并确认，等待回到提瓦特主界面。
    /// 未发现该入口时不做任何操作并返回 false。
    /// </summary>
    private async Task<bool> TryBackToTeyvatAsync(IReadOnlyList<WonderlandOcrItem> items, ILogger logger, CancellationToken ct)
    {
        var clicked = false;
        using (var ra = _runtime.CaptureToRectArea())
        {
            var backRegion = ra.Find(ElementRecognition.Get("BtnBackTeyvat", ra));
            if (!backRegion.IsEmpty())
            {
                backRegion.Click();
                clicked = true;
            }
        }

        if (!clicked)
        {
            var ocrBtn = WonderlandEventParser.FindButton(items, WonderlandButtonKind.BackToTeyvat);
            if (ocrBtn == null)
            {
                return false;
            }

            WonderlandVisionHelper.ClickNormalized(_runtime, ocrBtn.CenterX, ocrBtn.CenterY);
        }

        logger.LogInformation("智能奇域挑战：点击「返回提瓦特」离开奇域，等待回到主界面");
        await _runtime.Delay(800, ct).ConfigureAwait(false);

        // 逐秒轮询：处理确认弹窗（黑/白两种确认模板 + OCR 文字兜底）、菜单仍开着时重点返回，并在关键时刻输出 OCR 便于定位
        var leftWonderland = false;
        for (var i = 0; i < 90; i++)
        {
            ct.ThrowIfCancellationRequested();
            var menuStillOpen = false;
            var confirmedByTemplate = false;
            using (var ra = _runtime.CaptureToRectArea())
            {
                var paimonVisible = !ra.Find(ElementRecognition.Get("PaimonMenu", ra)).IsEmpty();
                menuStillOpen = !ra.Find(ElementRecognition.Get("BtnBackTeyvat", ra)).IsEmpty();
                if (paimonVisible && !menuStillOpen)
                {
                    leftWonderland = true;
                }
                else
                {
                    var blackConfirm = ra.Find(ElementRecognition.Get("BtnBlackConfirm", ra));
                    if (!blackConfirm.IsEmpty())
                    {
                        blackConfirm.Click();
                        confirmedByTemplate = true;
                    }
                    else
                    {
                        var whiteConfirm = ra.Find(ElementRecognition.Get("BtnWhiteConfirm", ra));
                        if (!whiteConfirm.IsEmpty())
                        {
                            whiteConfirm.Click();
                            confirmedByTemplate = true;
                        }
                    }
                }
            }

            if (leftWonderland)
            {
                break;
            }

            if (confirmedByTemplate)
            {
                logger.LogInformation("智能奇域挑战：已点击离开确认弹窗（模板），继续等待加载");
                await _runtime.Delay(1500, ct).ConfigureAwait(false);
                continue;
            }

            if (i is 2 or 6 or 15 or 40)
            {
                var diagItems = WonderlandVisionHelper.CaptureOcrItems(_runtime);
                logger.LogInformation("智能奇域挑战：等待回到主界面第 {N}s，菜单仍开着={Open}，OCR：{Summary}",
                    i + 1, menuStillOpen, SummarizeItems(diagItems));

                // OCR 兜底仅点击明确的确认/继续按钮（已排除取消与退出游戏等危险文案）
                var confirmBtn = WonderlandEventParser.FindButton(diagItems, WonderlandButtonKind.ConfirmOrContinue);
                if (confirmBtn != null)
                {
                    logger.LogInformation("智能奇域挑战：OCR 点击离开确认「{Text}」", confirmBtn.Text);
                    WonderlandVisionHelper.ClickNormalized(_runtime, confirmBtn.CenterX, confirmBtn.CenterY);
                }
            }

            // 菜单仍开着说明点击未生效，每 5s 重点一次「返回提瓦特」
            if (menuStillOpen && i % 5 == 4)
            {
                using var raRe = _runtime.CaptureToRectArea();
                var backRe = raRe.Find(ElementRecognition.Get("BtnBackTeyvat", raRe));
                if (!backRe.IsEmpty())
                {
                    backRe.Click();
                }

                logger.LogInformation("智能奇域挑战：菜单仍开着，重新点击「返回提瓦特」");
            }

            await _runtime.Delay(1000, ct).ConfigureAwait(false);
        }

        if (!leftWonderland)
        {
            logger.LogWarning("智能奇域挑战：点击返回提瓦特后 90s 内未检测到主界面");
        }

        await _runtime.Delay(800, ct).ConfigureAwait(false);
        return leftWonderland;
    }

    private static string SummarizeItems(IReadOnlyList<WonderlandOcrItem> items)
        => string.Join(" | ", items.Take(30).Select(i => $"{i.Text}@({i.CenterX:0.00},{i.CenterY:0.00})"));

    private bool HasBackToTeyvatEntry(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (WonderlandEventParser.FindButton(items, WonderlandButtonKind.BackToTeyvat) != null)
        {
            return true;
        }

        using var ra = _runtime.CaptureToRectArea();
        return !ra.Find(ElementRecognition.Get("BtnBackTeyvat", ra)).IsEmpty();
    }

    private bool IsWonderlandPanelOpen()
    {
        using var ra = _runtime.CaptureToRectArea();
        return !ra.Find(ElementRecognition.Get("WonderlandClose", ra)).IsEmpty();
    }

    private bool IsMainUiVisible()
    {
        using var ra = _runtime.CaptureToRectArea();
        return Bv.IsInMainUi(ra);
    }

    private bool TryClickConfirmTemplate()
    {
        using var ra = _runtime.CaptureToRectArea();
        var blackConfirm = ra.Find(ElementRecognition.Get("BtnBlackConfirm", ra));
        if (!blackConfirm.IsEmpty())
        {
            blackConfirm.Click();
            return true;
        }

        var whiteConfirm = ra.Find(ElementRecognition.Get("BtnWhiteConfirm", ra));
        if (!whiteConfirm.IsEmpty())
        {
            whiteConfirm.Click();
            return true;
        }

        return false;
    }

    private static string[] ParseKeywords(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw
            .Split([',', '，', ';', '；', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
