using System;
using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.MapMask;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务观察器：单次截屏后产出界面状态、追踪信息、F 交互提示、小地图真实坐标与预算/会话快照，供状态机与 LLM 决策使用。
/// </summary>
public sealed class GameObserver
{
    /// <summary>
    /// 最近一次成功预热的提瓦特地图匹配方式（仅在 <see cref="LocateLock"/> 内读写；失败不置位以便重试）。
    /// </summary>
    private static string? _warmedUpMethod;

    /// <summary>
    /// 串行化静态单例 <see cref="Navigation"/> 的定位与预热。
    /// </summary>
    private static readonly object LocateLock = new();

    /// <summary>
    /// 实例级多地图小地图定位器（避免多实例共享上一帧地图与点位状态）。
    /// </summary>
    private readonly MiniMapSceneLocator _sceneLocator = new();

    /// <summary>
    /// 实例级提瓦特导航匹配器（避免与 PathExecutor 使用的静态 Navigation 单例并发竞争）。
    /// </summary>
    private readonly NavigationInstance _navigation = new();

    /// <summary>
    /// 本次运行使用的运行环境。
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根（读取小地图匹配方式）。
    /// </summary>
    private readonly AllConfig _config;

    /// <summary>
    /// 任务追踪读取器。
    /// </summary>
    private readonly TrackerReader _tracker;

    /// <summary>
    /// 委托知识库（跨步骤复用同一实例，避免每步都重新读取本地 JSON）。
    /// </summary>
    private readonly CommissionKnowledgeBase _knowledgeBase = new();

    /// <summary>
    /// 创建观察器。
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境。</param>
    /// <param name="config">配置根。</param>
    /// <param name="tracker">任务追踪读取器。</param>
    public GameObserver(GameRuntime runtime, AllConfig config, TrackerReader tracker)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tracker);
        _runtime = runtime;
        _config = config;
        _tracker = tracker;
    }

    /// <summary>
    /// 观察当前游戏状态，生成一份决策上下文快照。
    /// </summary>
    /// <param name="session">本次运行的会话状态，提供最近委托列表、上一步工具名、委托知识与地图坐标。</param>
    /// <param name="lastResult">上一步工具执行结果；首步为 null。</param>
    /// <param name="steps">本轮已执行的步骤数。</param>
    /// <param name="llmCalls">本轮已调用 LLM 的次数。</param>
    /// <param name="startedAt">本轮开始时间（本地时间）。</param>
    /// <param name="ct">取消令牌，取消时抛出 <see cref="OperationCanceledException"/>。</param>
    /// <returns>当前观察快照。</returns>
    public GameObservation Observe(
        SmartSkillSession session,
        SmartToolResult? lastResult,
        int steps,
        int llmCalls,
        DateTime startedAt,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ct.ThrowIfCancellationRequested();

        // 1. 单次截屏用于界面判定与主界面下的追踪/交互/小地图坐标识别
        using var ra = _runtime.CaptureToRectArea();
        var observation = new GameObservation
        {
            UiState = DetectUiState(ra)
        };

        // 2. 仅主界面读取追踪文本、F 交互提示与实时提瓦特坐标；单次读取总线快照贯穿整步，避免前后帧不一致
        var live = session.PerceptionBus?.Latest;
        if (observation.UiState == SmartUiState.MainUi)
        {
            var useLiveOcr = live != null
                             && live.UiState == SmartUiState.MainUi
                             && live.IsOcrFresh(TimeSpan.FromMilliseconds(2500))
                             && live.Tracker != null;

            observation.Tracker = useLiveOcr ? live!.Tracker : _tracker.Read(ra, session.MarkerMode);
            observation.InteractionPromptVisible = Bv.FindF(ra);
            observation.TaskIntent = CommissionIntentClassifier.Classify(observation.Tracker?.Text);
            observation.DialogueInteractTargetName = null;
            if (observation.TaskIntent == CommissionIntent.Dialogue && observation.InteractionPromptVisible
                && TryExtractDialogueNpcName(observation.Tracker?.Text, out var npcName)
                && Bv.FindF(ra, System.Text.RegularExpressions.Regex.Escape(npcName)))
            {
                observation.DialogueInteractTargetName = npcName;
            }

            MapCoordinate? playerCoord;
            var fogBlocked = false;
            if (live?.FogBlocked == true)
            {
                fogBlocked = true;
                playerCoord = null;
            }
            else if (useLiveOcr && live!.PlayerPosition != null && live.IsPlayerPositionFresh(TimeSpan.FromSeconds(3)))
            {
                playerCoord = live.PlayerPosition;
            }
            else
            {
                playerCoord = TryLocatePlayer(ra, _config, _sceneLocator, _navigation, out fogBlocked);
            }

            if (fogBlocked)
            {
                session.ClearPlayerPositionState();
                session.PerceptionBus?.ResetPlayerPosition();
            }

            if (playerCoord != null)
            {
                var accepted = AcceptOrRejectPlayerPosition(session, playerCoord, DateTimeOffset.UtcNow);
                if (accepted != null)
                {
                    observation.PlayerPosition = accepted;
                }
                else if (session.LastPlayerPosition != null)
                {
                    observation.PlayerPosition = session.LastPlayerPosition;
                }
            }
            else if (!fogBlocked && session.LastPlayerPosition != null)
            {
                observation.PlayerPosition = session.LastPlayerPosition;
            }
        }

        // 3. 填充会话状态、委托知识库、地图目标坐标与候选传送点
        observation.Commissions = session.LastCommissions;
        SyncSessionCommissionContext(session, _knowledgeBase, observation.Tracker?.Text);
        observation.ActiveCommission = session.ActiveCommissionKnowledge;
        observation.ObjectivePosition = session.ObjectiveWorldPosition;
        if (session.UntrackableCommissionNames.Count > 0)
        {
            observation.UntrackableCommissions = [.. session.UntrackableCommissionNames];
        }
        if (session.StuckCommissionNames.Count > 0)
        {
            observation.StuckCommissions = [.. session.StuckCommissionNames];
        }
        observation.LlmAssessedTaskType = session.LlmAssessedTaskType;
        observation.ActiveCommissionEntryName = string.IsNullOrWhiteSpace(session.ActiveCommissionTitle)
            ? null
            : session.ActiveCommissionTitle;
        observation.LocalMemoryHint = SmartAgentMemoryStore.FormatForPrompt(
            !string.IsNullOrWhiteSpace(session.ActiveCommissionTitle)
                ? session.ActiveCommissionTitle
                : observation.ActiveCommission?.Title,
            observation.Tracker?.Text);
        if (session.CandidateTeleports.Count > 0)
        {
            observation.NearbyTeleports = [.. session.CandidateTeleports];
        }
        if (observation.PlayerPosition != null && observation.ObjectivePosition != null
            && string.Equals(observation.PlayerPosition.MapName, observation.ObjectivePosition.MapName, StringComparison.OrdinalIgnoreCase))
        {
            observation.BearingToObjective = FormatBearing(
                observation.PlayerPosition.X,
                observation.PlayerPosition.Y,
                observation.ObjectivePosition.X,
                observation.ObjectivePosition.Y);
            if (observation.UiState == SmartUiState.MainUi
                && live != null
                && live.UiState == SmartUiState.MainUi
                && live.IsVisionFresh(TimeSpan.FromMilliseconds(350)))
            {
                observation.RelativeDirectionToObjective = FormatRelativeDirection(
                    observation.PlayerPosition,
                    observation.ObjectivePosition,
                    live.CameraAngle);
            }
        }

        observation.LastTool = session.LastTool;
        observation.LastToolCode = lastResult?.Code;
        observation.LastToolMessage = lastResult?.Message;

        // 4. 填充本轮预算消耗与最近动作快照；按 startAt 的时区类型选择同源当前时间，避免时钟基准不一致
        observation.StepsUsed = steps;
        observation.LlmCallsUsed = llmCalls;
        var now = startedAt.Kind == DateTimeKind.Utc ? DateTime.UtcNow : DateTime.Now;
        observation.ElapsedSeconds = Math.Round(Math.Max(0d, (now - startedAt).TotalSeconds), 3);
        observation.RecentActions = [.. session.RecentActions];

        return observation;
    }

    /// <summary>
    /// 按当前追踪栏文本同步会话中的委托标题与知识库：检测到“任务完成”或明确切到另一条内置委托时，
    /// 清空旧委托缓存（标题、知识库、目标坐标与候选传送点），避免跨委托串台污染路径匹配。
    /// </summary>
    /// <param name="session">当前智能任务会话。</param>
    /// <param name="knowledgeBase">委托知识库实例。</param>
    /// <param name="trackerText">当前左侧追踪栏 OCR 文本。</param>
    internal static void SyncSessionCommissionContext(
        SmartSkillSession session,
        CommissionKnowledgeBase knowledgeBase,
        string? trackerText)
    {
        // 主线/世界任务/通用代理不套用每日委托知识库与重置逻辑，防止阶段文案变化反复清空传送坐标与复苏次数上限
        if (session.MarkerMode != QuestMarkerMode.CommissionPurple)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(trackerText))
        {
            return;
        }

        if (trackerText.Contains("任务完成", StringComparison.Ordinal)
            && !(TrackerReader.ParseProgress(trackerText) is { } progress && progress.Current < progress.Total))
        {
            var completedCandidate = !string.IsNullOrWhiteSpace(session.ActiveCommissionTitle)
                ? session.ActiveCommissionTitle
                : session.ActiveCommissionKnowledge?.Title;
            if (!string.IsNullOrWhiteSpace(completedCandidate))
            {
                session.PendingCompletedCommissionTitle = completedCandidate.Trim();
            }
            session.ResetForCompletedOrSwitchedCommission();
            return;
        }

        if (session.ActiveCommissionKnowledge != null)
        {
            var matched = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, trackerText);
            if (matched != null
                && !string.Equals(matched.Title, session.ActiveCommissionKnowledge.Title, StringComparison.Ordinal))
            {
                var previousTitle = !string.IsNullOrWhiteSpace(session.ActiveCommissionTitle)
                    ? session.ActiveCommissionTitle
                    : session.ActiveCommissionKnowledge.Title;
                if (!string.IsNullOrWhiteSpace(previousTitle))
                {
                    session.PendingCompletedCommissionTitle = previousTitle.Trim();
                }
                session.ResetForCompletedOrSwitchedCommission();
                session.ActiveCommissionTitle = matched.Title;
                session.ActiveCommissionKnowledge = matched;
            }
            return;
        }

        // 先判定内置命中再回填标题与知识，确保同一帧内 ActiveCommissionTitle 与 ActiveCommissionKnowledge 来源自洽
        var builtinHit = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, trackerText);
        if (string.IsNullOrWhiteSpace(session.ActiveCommissionTitle) && builtinHit != null)
        {
            session.ActiveCommissionTitle = builtinHit.Title;
        }

        session.ActiveCommissionKnowledge = builtinHit
            ?? knowledgeBase.ResolveLocalOrFallback(session.ActiveCommissionTitle, trackerText);
    }

    /// <summary>
    /// 尝试通过 BetterGI 小地图引擎实时匹配玩家坐标；地图资源未就绪时静默返回 null。
    /// </summary>
    internal static MapCoordinate? TryLocatePlayer(
        ImageRegion ra,
        AllConfig config,
        MiniMapSceneLocator? sceneLocator = null,
        NavigationInstance? navigation = null)
    {
        return TryLocatePlayer(ra, config, sceneLocator, navigation, out _);
    }

    internal static MapCoordinate? TryLocatePlayer(
        ImageRegion ra,
        AllConfig config,
        MiniMapSceneLocator? sceneLocator,
        NavigationInstance? navigation,
        out bool fogBlocked)
    {
        fogBlocked = false;
        try
        {
            using (var miniMat = new Mat(ra.SrcMat, MapAssets.Get(ra).MimiMapRect))
            {
                if (IsDarkFeaturelessMiniMap(miniMat))
                {
                    fogBlocked = true;
                    sceneLocator?.Reset();
                    navigation?.Reset();
                    lock (LocateLock)
                    {
                        if (navigation == null)
                        {
                            Navigation.Reset();
                        }
                    }
                    return null;
                }
            }

            var method = config.PathingConditionConfig?.MapMatchingMethod;
            if (string.IsNullOrWhiteSpace(method))
            {
                method = "TemplateMatch";
            }

            // 优先通过调用方独立持有的 MiniMapSceneLocator 自动识别 7 张独立地图并定位（避免跨实例共享）
            if (sceneLocator != null)
            {
                try
                {
                    if (sceneLocator.Locate(ra, method) is { } sceneHit)
                    {
                        var sceneMap = MapManager.GetMap(sceneHit.MapType, method);
                        if (sceneMap.ConvertImageCoordinatesToGenshinMapCoordinates(sceneHit.Match.ImagePosition) is { } sceneGamePos
                            && (Math.Abs(sceneGamePos.X) > 0.01f || Math.Abs(sceneGamePos.Y) > 0.01f))
                        {
                            return new MapCoordinate(
                                Math.Round(sceneGamePos.X, 1),
                                Math.Round(sceneGamePos.Y, 1),
                                sceneHit.MapType.ToString());
                        }
                    }
                }
                catch
                {
                    // 分类模型或子地图资源缺失时无缝回落到提瓦特默认定位路径
                }
            }

            // 传入实例级 NavigationInstance 时仅预热地图本身并独立定位，彻底避免与 PathExecutor 争夺静态 Navigation 单例
            if (navigation != null)
            {
                lock (LocateLock)
                {
                    if (!string.Equals(_warmedUpMethod, method, StringComparison.Ordinal))
                    {
                        MapManager.GetMap(MapTypes.Teyvat, method).WarmUp();
                        _warmedUpMethod = method;
                    }
                }

                var localImgPos = navigation.GetPosition(ra, nameof(MapTypes.Teyvat), method);
                if (localImgPos != default && (Math.Abs(localImgPos.X) > 0.01f || Math.Abs(localImgPos.Y) > 0.01f))
                {
                    var map = MapManager.GetMap(MapTypes.Teyvat, method);
                    if (map.ConvertImageCoordinatesToGenshinMapCoordinates(localImgPos) is { } gamePos
                        && (Math.Abs(gamePos.X) > 0.01f || Math.Abs(gamePos.Y) > 0.01f))
                    {
                        return new MapCoordinate(Math.Round(gamePos.X, 1), Math.Round(gamePos.Y, 1), nameof(MapTypes.Teyvat));
                    }
                }

                return null;
            }

            lock (LocateLock)
            {
                if (!string.Equals(_warmedUpMethod, method, StringComparison.Ordinal))
                {
                    Navigation.WarmUp(method);
                    _warmedUpMethod = method;
                }

                // Navigation.GetPosition 返回的是大地图图像像素坐标（如 34815, 20204），
                // 必须转为提瓦特游戏坐标（与 TpTask / AutoPathing / FormatBearing 一致）
                var imgPos = Navigation.GetPosition(ra, nameof(MapTypes.Teyvat), method);
                if (imgPos != default && (Math.Abs(imgPos.X) > 0.01f || Math.Abs(imgPos.Y) > 0.01f))
                {
                    var map = MapManager.GetMap(MapTypes.Teyvat, method);
                    if (map.ConvertImageCoordinatesToGenshinMapCoordinates(imgPos) is { } gamePos
                        && (Math.Abs(gamePos.X) > 0.01f || Math.Abs(gamePos.Y) > 0.01f))
                    {
                        return new MapCoordinate(Math.Round(gamePos.X, 1), Math.Round(gamePos.Y, 1), nameof(MapTypes.Teyvat));
                    }
                }
            }
        }
        catch
        {
            // 小地图匹配失败时不阻塞观察流程
        }

        return null;
    }

    internal static bool TryExtractDialogueNpcName(string? trackerText, out string npcName)
    {
        npcName = string.Empty;
        if (string.IsNullOrWhiteSpace(trackerText))
        {
            return false;
        }

        var match = System.Text.RegularExpressions.Regex.Match(trackerText, @"与\s*(?<name>[一-龥A-Za-z0-9·]{1,10}?)\s*(?:对话|交谈)");
        if (!match.Success)
        {
            return false;
        }

        npcName = match.Groups["name"].Value;
        return !string.IsNullOrWhiteSpace(npcName);
    }

    internal static bool IsDarkFeaturelessMiniMap(ImageRegion ra)
    {
        using var miniMat = new Mat(ra.SrcMat, MapAssets.Get(ra).MimiMapRect);
        return IsDarkFeaturelessMiniMap(miniMat);
    }

    /// <summary>
    /// 校验候选玩家世界坐标并拦截单帧不可能的大跨度跳变（如溺水黑屏误匹配到至冬）。
    /// 仅当距离跳变超过 1200m 且非刚传送后，要求连续两帧位置一致（≤120m）才正式采纳。
    /// </summary>
    internal static MapCoordinate? AcceptOrRejectPlayerPosition(
        SmartSkillSession session,
        MapCoordinate? candidate,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (candidate == null
            || !double.IsFinite(candidate.X)
            || !double.IsFinite(candidate.Y)
            || Math.Abs(candidate.X) >= 15000
            || Math.Abs(candidate.Y) >= 15000)
        {
            return null;
        }

        lock (session.PositionLock)
        {
            var prev = session.LastPlayerPosition;
            var prevUpdated = session.LastPlayerPositionUpdatedUtc;
            var recentTp = session.LastTeleportSucceededUtc is { } tpTime && (nowUtc - tpTime).TotalSeconds <= 15;
            if (prev != null
                && prevUpdated is { } lastTime
                && (nowUtc - lastTime).TotalSeconds <= 12
                && !recentTp
                && string.Equals(prev.MapName, candidate.MapName, StringComparison.OrdinalIgnoreCase))
            {
                var jumpDist = Math.Sqrt((candidate.X - prev.X) * (candidate.X - prev.X)
                                         + (candidate.Y - prev.Y) * (candidate.Y - prev.Y));
                if (jumpDist > 1200.0)
                {
                    var pending = session.PendingJumpPosition;
                    if (pending != null
                        && string.Equals(pending.MapName, candidate.MapName, StringComparison.OrdinalIgnoreCase)
                        && Math.Sqrt((candidate.X - pending.X) * (candidate.X - pending.X)
                                     + (candidate.Y - pending.Y) * (candidate.Y - pending.Y)) <= 120.0)
                    {
                        session.PendingJumpPosition = null;
                        session.LastPlayerPosition = candidate;
                        session.LastPlayerPositionUpdatedUtc = nowUtc;
                        return candidate;
                    }

                    session.PendingJumpPosition = candidate;
                    return null;
                }
            }

            session.PendingJumpPosition = null;
            session.LastPlayerPosition = candidate;
            session.LastPlayerPositionUpdatedUtc = nowUtc;
            return candidate;
        }
    }

    internal static bool IsDarkFeaturelessMiniMap(Mat minimapBgr)
    {
        if (minimapBgr == null || minimapBgr.Empty() || minimapBgr.Cols < 40 || minimapBgr.Rows < 40)
        {
            return false;
        }

        using var gray = minimapBgr.CvtColor(ColorConversionCodes.BGR2GRAY);
        using var darkMask = new Mat();
        Cv2.Threshold(gray, darkMask, 70, 255, ThresholdTypes.BinaryInv);

        var w = minimapBgr.Cols;
        var h = minimapBgr.Rows;
        var rIn = w * 0.24;
        var rOut = w * 0.46;
        var cx = w / 2d;
        var cy = h / 2d;
        using var ring = new Mat(new OpenCvSharp.Size(w, h), MatType.CV_8UC1, Scalar.All(0));
        using var inner = new Mat();
        Cv2.Circle(ring, new OpenCvSharp.Point((int)cx, (int)cy), (int)rOut, Scalar.All(255), -1);
        Cv2.Circle(ring, new OpenCvSharp.Point((int)cx, (int)cy), (int)rIn, Scalar.All(0), -1);
        Cv2.BitwiseAnd(darkMask, ring, inner);
        var ringArea = Cv2.CountNonZero(ring);
        if (ringArea <= 0)
        {
            return false;
        }

        if (Cv2.CountNonZero(inner) / (double)ringArea >= 0.88)
        {
            return true;
        }

        // 一并拦截溺水淡黑、纯蓝海面与纯白加载屏（低方差或极端亮度），防止全图匹配幻觉出假坐标
        Cv2.MeanStdDev(gray, out var meanScalar, out var stdScalar, ring);
        return stdScalar.Val0 < 7.5 || meanScalar.Val0 < 35.0 || meanScalar.Val0 > 240.0;
    }

    /// <summary>
    /// 按玩家位置、目标位置与小地图镜头朝向生成相对镜头方向提示（如“右前方 35°”“正后方(172°)”）。
    /// </summary>
    /// <param name="playerPos">玩家当前游戏坐标。</param>
    /// <param name="objectivePos">目标点游戏坐标。</param>
    /// <param name="cameraAngle">小地图镜头朝向（向右为 0°、顺时针为正）。</param>
    /// <returns>相对方向描述；坐标或朝向缺失/同图判定失败时返回 null。</returns>
    internal static string? FormatRelativeDirection(
        MapCoordinate? playerPos,
        MapCoordinate? objectivePos,
        float? cameraAngle)
    {
        if (WalkTowardObjectiveSkill.ComputeCompassTurnDegrees(playerPos, objectivePos, cameraAngle) is not { } turn)
        {
            return null;
        }

        return turn switch
        {
            >= -15 and <= 15 => $"正前方(偏 {Math.Abs(turn):0}°)",
            > 15 and <= 65 => $"右前方 {turn:0}°",
            < -15 and >= -65 => $"左前方 {-turn:0}°",
            > 65 and <= 115 => $"正右侧 {turn:0}°",
            < -65 and >= -115 => $"正左侧 {-turn:0}°",
            > 115 and <= 160 => $"右后方 {turn:0}°",
            < -115 and >= -160 => $"左后方 {-turn:0}°",
            _ => $"正后方({Math.Abs(turn):0}°)"
        };
    }

    /// <summary>
    /// 按原神提瓦特坐标系（+Y 向北，+X 向西）计算从起点到终点的中文方位与直线距离。
    /// </summary>
    public static string FormatBearing(double fromX, double fromY, double toX, double toY)
    {
        var dx = toX - fromX; // >0 向西，<0 向东
        var dy = toY - fromY; // >0 向北，<0 向南
        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 1.0)
        {
            return "原地(0)";
        }

        var east = -dx;
        var north = dy;
        var angleDeg = Math.Atan2(east, north) * 180.0 / Math.PI; // 正北=0, 正东=90, 正南=180, 正西=-90
        if (angleDeg < 0)
        {
            angleDeg += 360.0;
        }

        var dir = angleDeg switch
        {
            >= 337.5 or < 22.5 => "正北",
            < 67.5 => "东北",
            < 112.5 => "正东",
            < 157.5 => "东南",
            < 202.5 => "正南",
            < 247.5 => "西南",
            < 292.5 => "正西",
            _ => "西北"
        };

        return $"{dir} {dist:0}";
    }

    /// <summary>
    /// 判断当前画面是否为模态确认弹窗（如“当前处于特殊剧情模式中，是否确定中断并离开？”）。
    /// 特殊剧情模式下确认弹窗出现时左上角退出门图标仍清晰可见，必须优先排除，避免误判为可操作主界面。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>命中确认弹窗特征时返回 true。</returns>
    internal static bool IsModalConfirmDialog(ImageRegion ra)
    {
        if (Bv.IsInPromptDialog(ra))
        {
            return true;
        }

        using var blackCancel = ra.Find(ElementRecognition.Get("BtnBlackCancel", ra));
        if (!blackCancel.IsExist())
        {
            return false;
        }

        using var blackConfirm = ra.Find(ElementRecognition.Get("BtnBlackConfirm", ra));
        return blackConfirm.IsExist();
    }

    /// <summary>
    /// 判断当前画面是否处于可操作主界面：兼容大世界派蒙头像与特殊剧情/秘境左上角退出门图标，
    /// 同时优先排除模态确认弹窗，防止把中断剧情确认框误判为主界面。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <param name="modalChecked">调用方已计算过模态确认框结果时可直接传入，避免重复模板匹配。</param>
    /// <returns>处于可操作主界面时返回 true。</returns>
    internal static bool IsPlayableMainUi(ImageRegion ra, bool? modalChecked = null)
    {
        var isModal = modalChecked ?? IsModalConfirmDialog(ra);
        return !isModal && (Bv.IsInMainUi(ra) || Bv.IsInDomain(ra));
    }

    /// <summary>
    /// 根据截图判定界面状态：对话 &gt; 大地图 &gt; 模态确认框 &gt; 可操作主界面（大世界/特殊剧情/秘境） &gt; 其他可关闭界面 &gt; 未知。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>界面状态。</returns>
    internal static SmartUiState DetectUiState(ImageRegion ra)
    {
        if (Bv.IsInTalkUi(ra))
        {
            return SmartUiState.Talk;
        }

        if (Bv.IsInBigMapUi(ra))
        {
            return SmartUiState.BigMap;
        }

        var isModal = IsModalConfirmDialog(ra);
        if (isModal)
        {
            return SmartUiState.OtherUi;
        }

        if (IsPlayableMainUi(ra, modalChecked: false))
        {
            return SmartUiState.MainUi;
        }

        // 非主界面/对话/大地图时，带关闭按钮的界面视为其他可操作界面（菜单、背包、冒险之证等），
        // 否则视为未知（加载、过场等）
        return Bv.IsInAnyClosableUi(ra) ? SmartUiState.OtherUi : SmartUiState.Unknown;
    }
}
