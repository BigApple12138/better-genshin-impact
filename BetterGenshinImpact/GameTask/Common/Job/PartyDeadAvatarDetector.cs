using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Plugins;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.Common.Job;

/// <summary>
/// 切队后非战斗态阵亡角色检测与七天神像复活助手：
/// 1. 仅在非战斗、非秘境、非联机且视野无敌人血条的大世界主界面运行，彻底隔离战斗期操作；
/// 2. 采用“单帧视觉初筛（空血条 + 低饱和度灰白头像）→ 按键切人二次确认复苏弹窗”双重校验，
///    确保残血/红血角色绝不误判为阵亡，全员存活时零额外按键开销；
/// 3. 确认阵亡后关闭弹窗并传送至七天神像满血复活。
/// </summary>
public static class PartyDeadAvatarDetector
{
    /// <summary>1080p 基准下右侧队伍血条左缘相对角色编号框左缘的水平偏移（像素）。</summary>
    private const int HpBarLeftOffsetFromIndex1080P = 170;

    /// <summary>1080p 基准下右侧队伍血条上缘相对角色编号框上缘的垂直偏移（像素）。</summary>
    private const int HpBarTopOffsetFromIndex1080P = 24;

    /// <summary>1080p 基准下右侧队伍血条检测区域宽度（像素）。</summary>
    private const int HpBarWidth1080P = 72;

    /// <summary>1080p 基准下右侧队伍血条检测区域高度（像素）。</summary>
    private const int HpBarHeight1080P = 8;

    /// <summary>血条区域内高亮有效血色像素占比低于该阈值视为空血条。</summary>
    private const double EmptyHpRatioThreshold = 0.03;

    /// <summary>头像中心区域 HSV 平均饱和度（0–255）低于该阈值视为阵亡灰白头像。</summary>
    private const double DeadAvatarSaturationThreshold = 40.0;

    /// <summary>切换疑似阵亡槽位后等待游戏弹出复苏弹窗的延时（毫秒）。</summary>
    private const int RevivePromptWaitMs = 350;

    /// <summary>同实例短冷却防重复体检窗口（秒），避免 TaskRunner/Pulonia 与任务自身在开局 3 秒内重复体检。</summary>
    private const double DedupeCooldownSeconds = 3.0;

    /// <summary>按运行实例隔离的体检防重状态。</summary>
    private sealed class DedupeState
    {
        public readonly object Gate = new();
        public TimeSpan? LastCompletedCheckAt;
    }

    /// <summary>单次体检的内部结果分类，区分未就绪跳过与已完成扫描。</summary>
    private enum DeadAvatarCheckOutcome
    {
        SkippedNotReady,
        CheckedAllAlive,
        RecoveredAtStatue
    }

    private static readonly Stopwatch DedupeClock = Stopwatch.StartNew();
    private static readonly ConditionalWeakTable<GameRuntime, DedupeState> DedupeStates = new();

    /// <summary>
    /// 判断指定独立任务是否需要在启动前第一时间执行非战斗阵亡检测。
    /// 作为全入口（新一条龙、独立任务页、快速运行、命令行、AI 助手、传统一条龙）的权威判定。
    /// </summary>
    /// <param name="taskId">独立任务标识。</param>
    /// <returns>属于大世界跑图/战斗类任务返回 true。</returns>
    public static bool ShouldCheckBeforeSoloTask(string? taskId)
        => taskId is "smart_daily_commission"
            or "auto_domain"
            or "auto_boss"
            or "auto_ley_line_outcrop"
            or "auto_stygian_onslaught"
            or "auto_crystal_fly"
            or "smart_story_quest"
            or "auto_map_unlock"
            or "resin_plan";

    /// <summary>
    /// 在任意独立任务启动入口统一执行的开局安全阵亡体检（内置 3 秒防重复冷却与异常隔离，绝不阻断任务）。
    /// </summary>
    public static async Task<bool> CheckBeforeSoloTaskStartAsync(
        GameRuntime runtime,
        AllConfig config,
        string? taskId,
        string? displayName,
        CancellationToken ct)
    {
        if (!ShouldCheckBeforeSoloTask(taskId))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(runtime);
        var state = DedupeStates.GetOrCreateValue(runtime);
        lock (state.Gate)
        {
            if (state.LastCompletedCheckAt is { } lastAt
                && (DedupeClock.Elapsed - lastAt).TotalSeconds < DedupeCooldownSeconds)
            {
                return false;
            }
        }

        var label = string.IsNullOrWhiteSpace(displayName) ? $"任务「{taskId}」开局阵亡检测" : $"任务「{displayName}」开局阵亡检测";
        try
        {
            var outcome = await CheckAndRecoverDeadAvatarsCoreAsync(runtime, config, ct, label).ConfigureAwait(false);
            // 仅当确实在非战斗主界面完成了扫描或恢复时才更新冷却，避免加载期被跳过后误拦截后续体检
            if (outcome is DeadAvatarCheckOutcome.CheckedAllAlive or DeadAvatarCheckOutcome.RecoveredAtStatue)
            {
                lock (state.Gate)
                {
                    state.LastCompletedCheckAt = DedupeClock.Elapsed;
                }
            }

            return outcome == DeadAvatarCheckOutcome.RecoveredAtStatue;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (NormalEndException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{Scene}异常，继续执行后续任务", label);
            return false;
        }
    }

    /// <summary>各队伍槽位对应的数字键。</summary>
    private static readonly User32.VK[] SlotKeys =
    [
        User32.VK.VK_1,
        User32.VK.VK_2,
        User32.VK.VK_3,
        User32.VK.VK_4
    ];

    /// <summary>
    /// 在非战斗大世界主界面检查队伍是否存在阵亡角色；确认阵亡时关闭弹窗并前往七天神像复活。
    /// 残血/红血角色不触发恢复；战斗中、秘境内、联机或视野存在敌人血条时立即跳过。
    /// </summary>
    /// <param name="runtime">当前运行环境。</param>
    /// <param name="config">当前配置根。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="sceneLabel">日志场景前缀（如“切队阵亡检测”或“智能每日委托开局阵亡检测”）。</param>
    /// <returns>确实检测到阵亡并执行了七天神像恢复时返回 true，否则返回 false。</returns>
    public static async Task<bool> CheckAndRecoverDeadAvatarsAsync(
        GameRuntime runtime,
        AllConfig config,
        CancellationToken ct,
        string sceneLabel = "切队阵亡检测")
        => await CheckAndRecoverDeadAvatarsCoreAsync(runtime, config, ct, sceneLabel).ConfigureAwait(false)
           == DeadAvatarCheckOutcome.RecoveredAtStatue;

    private static async Task<DeadAvatarCheckOutcome> CheckAndRecoverDeadAvatarsCoreAsync(
        GameRuntime runtime,
        AllConfig config,
        CancellationToken ct,
        string sceneLabel)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ct.ThrowIfCancellationRequested();

        // 守卫 1：战斗状态标志活跃时绝不检查、绝不传神像
        if (AutoFightTask.FightStatusFlag)
        {
            return DeadAvatarCheckOutcome.SkippedNotReady;
        }

        List<int> suspectedSlots;
        int activeIndex;
        var assetScale = runtime.SystemInfo.AssetScale;
        using (var frame = runtime.CaptureToRectArea())
        {
            if (frame.SrcMat == null || frame.SrcMat.Empty())
            {
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }

            // 守卫 2：必须位于非秘境的大世界主界面
            if (!Bv.IsInMainUi(frame) || Bv.IsInDomain(frame))
            {
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }

            // 守卫 3：视野内存在敌人血条（已接敌/战斗中）时绝不离开现场去神像
            if (HasVisibleEnemyBloodBar(runtime, frame, assetScale))
            {
                Logger.LogDebug("{Scene}：视野内存在敌人血条，跳过神像恢复以免打断战斗", sceneLabel);
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }

            // 守卫 4：联机模式不随意切换全队或传送神像
            var multiStatus = PartyAvatarSideIndexHelper.DetectedMultiGameStatus(frame);
            if (multiStatus.IsInMultiGame)
            {
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }

            var (indexRects, iconRects) = PartyAvatarSideIndexHelper.GetAllIndexRects(
                frame, multiStatus, Logger, runtime.SystemInfo);
            if (indexRects.Count == 0 || iconRects.Count == 0)
            {
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }

            activeIndex = PartyAvatarSideIndexHelper.GetAvatarIndexIsActiveWithContext(
                frame, [.. indexRects], new AvatarActiveCheckContext());
            suspectedSlots = FindSuspectedDeadSlots(frame.SrcMat, indexRects, iconRects, activeIndex, assetScale);
        }

        if (suspectedSlots.Count == 0)
        {
            Logger.LogInformation("{Scene}：全员存活，无需前往七天神像", sceneLabel);
            return DeadAvatarCheckOutcome.CheckedAllAlive;
        }

        Logger.LogInformation("{Scene}：初筛发现疑似阵亡槽位 [{Slots}]，开始切人二次确认",
            sceneLabel, string.Join(", ", suspectedSlots));

        var switchedToSlot = -1;
        foreach (var slot in suspectedSlots)
        {
            ct.ThrowIfCancellationRequested();
            if (AutoFightTask.FightStatusFlag)
            {
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }

            if (slot < 1 || slot > SlotKeys.Length)
            {
                continue;
            }

            runtime.Input.Foreground.Keyboard.KeyPress(SlotKeys[slot - 1]);
            await runtime.Delay(RevivePromptWaitMs, ct).ConfigureAwait(false);

            bool isRevivePrompt;
            using (var confirmFrame = runtime.CaptureToRectArea())
            {
                isRevivePrompt = Bv.IsInRevivePrompt(confirmFrame);
            }

            if (!isRevivePrompt)
            {
                switchedToSlot = slot;
                continue;
            }

            Logger.LogWarning("{Scene}：确认 {Slot} 号位角色已阵亡（弹出复苏提示），关闭弹窗并前往七天神像恢复", sceneLabel, slot);
            runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
            await runtime.Delay(400, ct).ConfigureAwait(false);

            // 传送前最后一次确认未进入战斗状态
            if (AutoFightTask.FightStatusFlag)
            {
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }

            try
            {
                await Pluggable.Get<ITpTaskFactory>()
                    .Create(runtime, config, ct)
                    .TpToStatueOfTheSeven()
                    .ConfigureAwait(false);
                Logger.LogInformation("{Scene}：已前往七天神像完成全队复活与状态恢复", sceneLabel);
                return DeadAvatarCheckOutcome.RecoveredAtStatue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (NormalEndException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "{Scene}：前往七天神像复活失败，继续执行后续任务", sceneLabel);
                return DeadAvatarCheckOutcome.SkippedNotReady;
            }
        }

        // 全部疑似槽位均未弹出复苏提示（误筛）：如切到了其他存活角色则切回原场上角色
        if (switchedToSlot > 0 && activeIndex >= 1 && activeIndex <= SlotKeys.Length && switchedToSlot != activeIndex)
        {
            runtime.Input.Foreground.Keyboard.KeyPress(SlotKeys[activeIndex - 1]);
            await runtime.Delay(250, ct).ConfigureAwait(false);
        }

        return DeadAvatarCheckOutcome.CheckedAllAlive;
    }

    /// <summary>
    /// 基于单帧 BGR 截图初筛右侧队伍栏中疑似阵亡的后台槽位（1-based）：
    /// 必须同时满足“空血条（无高亮绿/红/黄血色像素）”与“低饱和度灰白头像”才返回，残血红血绝不会命中。
    /// </summary>
    /// <param name="bgr">游戏主界面 BGR 截图。</param>
    /// <param name="indexRects">右侧队伍序号框列表。</param>
    /// <param name="iconRects">右侧队伍头像框列表。</param>
    /// <param name="activeSlotIndex">当前场上角色槽位（1-based），未知传 -1。</param>
    /// <param name="assetScale">相对 1080p 的缩放比例。</param>
    /// <returns>疑似阵亡的槽位号列表（1-based）。</returns>
    internal static List<int> FindSuspectedDeadSlots(
        Mat bgr,
        IReadOnlyList<Rect> indexRects,
        IReadOnlyList<Rect> iconRects,
        int activeSlotIndex,
        double assetScale)
    {
        var suspected = new List<int>();
        if (bgr == null || bgr.Empty() || assetScale <= 0)
        {
            return suspected;
        }

        var fullBounds = new Rect(0, 0, bgr.Cols, bgr.Rows);
        var count = Math.Min(indexRects.Count, iconRects.Count);
        for (var i = 0; i < count; i++)
        {
            var slot = i + 1;
            // 场上角色不可能处于阵亡态（全队阵亡已进入复苏界面，不在主界面）
            if (slot == activeSlotIndex)
            {
                continue;
            }

            var idxRect = indexRects[i];
            var iconRect = iconRects[i];

            var hpRect = new Rect(
                idxRect.X - (int)Math.Round(HpBarLeftOffsetFromIndex1080P * assetScale),
                idxRect.Y + (int)Math.Round(HpBarTopOffsetFromIndex1080P * assetScale),
                (int)Math.Round(HpBarWidth1080P * assetScale),
                (int)Math.Round(HpBarHeight1080P * assetScale)).Intersect(fullBounds);

            var insetX = Math.Max(1, iconRect.Width / 5);
            var insetY = Math.Max(1, iconRect.Height / 5);
            var avatarCoreRect = new Rect(
                iconRect.X + insetX,
                iconRect.Y + insetY,
                Math.Max(1, iconRect.Width - insetX * 2),
                Math.Max(1, iconRect.Height - insetY * 2)).Intersect(fullBounds);

            if (hpRect.Width < 12 || hpRect.Height < 2 || avatarCoreRect.Width < 12 || avatarCoreRect.Height < 12)
            {
                continue;
            }

            var hpRatio = ComputeVisibleHpBarRatio(bgr, hpRect);
            if (hpRatio >= EmptyHpRatioThreshold)
            {
                continue;
            }

            var meanSaturation = ComputeMeanSaturation(bgr, avatarCoreRect);
            if (meanSaturation < DeadAvatarSaturationThreshold)
            {
                suspected.Add(slot);
            }
        }

        return suspected;
    }

    /// <summary>
    /// 计算血条 ROI 内高亮有效血色像素占比（绿满血、黄中血、红残血均计入有效存活血量）。
    /// </summary>
    private static double ComputeVisibleHpBarRatio(Mat bgr, Rect roi)
    {
        using var patch = new Mat(bgr, roi);
        var total = patch.Rows * patch.Cols;
        if (total <= 0)
        {
            return 1.0;
        }

        var matched = 0;
        var indexer = patch.GetGenericIndexer<Vec3b>();
        for (var y = 0; y < patch.Rows; y++)
        {
            for (var x = 0; x < patch.Cols; x++)
            {
                var px = indexer[y, x];
                int b = px.Item0, g = px.Item1, r = px.Item2;
                var isGreenHp = g >= 200 && g - r >= 30 && g - b >= 30;
                var isRedHp = r >= 210 && r - g >= 90 && r - b >= 90;
                var isYellowHp = r >= 210 && g >= 180 && b <= 110;
                if (isGreenHp || isRedHp || isYellowHp)
                {
                    matched++;
                }
            }
        }

        return matched / (double)total;
    }

    /// <summary>
    /// 计算头像中心区域在 HSV 色彩空间下的平均饱和度（0–255）。
    /// </summary>
    private static double ComputeMeanSaturation(Mat bgr, Rect roi)
    {
        using var patch = new Mat(bgr, roi);
        using var hsv = patch.CvtColor(ColorConversionCodes.BGR2HSV);
        var mean = Cv2.Mean(hsv);
        return mean.Val1;
    }

    /// <summary>
    /// 判断当前主界面视野内是否存在有效敌人血条，用于将非战斗切队与战斗接敌彻底区分。
    /// </summary>
    private static bool HasVisibleEnemyBloodBar(GameRuntime runtime, ImageRegion frame, double assetScale)
    {
        var bars = AvatarRecognition.FindBloodBars(runtime, frame, updateLegendaryTracker: false);
        return bars.Any(b => b.x > (int)(200 * assetScale) && b.width >= 15 && b.width <= 260);
    }
}
