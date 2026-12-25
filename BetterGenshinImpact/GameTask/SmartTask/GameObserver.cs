using System;
using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务观察器：单次截屏后产出界面状态、追踪信息、F 交互提示、小地图真实坐标与预算/会话快照，供状态机与 LLM 决策使用。
/// </summary>
public sealed class GameObserver
{
    private static int _navigationWarmedUp;

    /// <summary>
    /// 串行化静态单例 <see cref="Navigation"/> 的定位与预热，防止主线程与后台感知总线并发读写其内部缓存。
    /// </summary>
    private static readonly object LocateLock = new();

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

        // 2. 仅主界面读取追踪文本、F 交互提示与实时提瓦特坐标；优先直接复用后台实时感知总线的新鲜快照，避免重复同步 OCR 卡顿
        if (observation.UiState == SmartUiState.MainUi)
        {
            var live = session.PerceptionBus?.Latest;
            var useLiveOcr = live != null
                             && live.UiState == SmartUiState.MainUi
                             && live.IsOcrFresh(TimeSpan.FromMilliseconds(2500))
                             && live.Tracker != null;

            observation.Tracker = useLiveOcr ? live!.Tracker : _tracker.Read(ra);
            observation.InteractionPromptVisible = Bv.FindF(ra);
            observation.TaskIntent = CommissionIntentClassifier.Classify(observation.Tracker?.Text);

            var playerCoord = useLiveOcr && live!.PlayerPosition != null
                ? live.PlayerPosition
                : TryLocatePlayer(ra, _config);
            if (playerCoord != null)
            {
                session.LastPlayerPosition = playerCoord;
                observation.PlayerPosition = playerCoord;
            }
            else if (session.LastPlayerPosition != null)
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
        if (string.IsNullOrWhiteSpace(trackerText))
        {
            return;
        }

        if (trackerText.Contains("任务完成", StringComparison.Ordinal)
            && !(TrackerReader.ParseProgress(trackerText) is { } progress && progress.Current < progress.Total))
        {
            session.ResetForCompletedOrSwitchedCommission();
            return;
        }

        if (session.ActiveCommissionKnowledge != null)
        {
            var matched = CommissionKnowledgeBase.FindBestMatch(CommissionKnowledgeBase.BuiltinEntries, trackerText);
            if (matched != null
                && !string.Equals(matched.Title, session.ActiveCommissionKnowledge.Title, StringComparison.Ordinal))
            {
                session.ResetForCompletedOrSwitchedCommission();
                session.ActiveCommissionTitle = matched.Title;
                session.ActiveCommissionKnowledge = matched;
            }
            return;
        }

        session.ActiveCommissionKnowledge = knowledgeBase
            .ResolveLocalOrFallback(session.ActiveCommissionTitle, trackerText);
    }

    /// <summary>
    /// 尝试通过 BetterGI 小地图引擎实时匹配玩家提瓦特坐标；地图资源未就绪时静默返回 null。
    /// </summary>
    internal static MapCoordinate? TryLocatePlayer(ImageRegion ra, AllConfig config)
    {
        try
        {
            var method = config.PathingConditionConfig?.MapMatchingMethod;
            if (string.IsNullOrWhiteSpace(method))
            {
                method = "TemplateMatch";
            }

            lock (LocateLock)
            {
                if (Interlocked.CompareExchange(ref _navigationWarmedUp, 1, 0) == 0)
                {
                    Navigation.WarmUp(method);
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
    /// 根据截图判定界面状态：对话 &gt; 大地图 &gt; 主界面 &gt; 其他可关闭界面 &gt; 未知。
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

        if (Bv.IsInMainUi(ra))
        {
            return SmartUiState.MainUi;
        }

        // 非主界面/对话/大地图时，带关闭按钮的界面视为其他可操作界面（菜单、背包、冒险之证等），
        // 否则视为未知（加载、过场等）
        return Bv.IsInAnyClosableUi(ra) ? SmartUiState.OtherUi : SmartUiState.Unknown;
    }
}
