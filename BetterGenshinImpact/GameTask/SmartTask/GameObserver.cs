using System;
using System.Threading;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务观察器：单次截屏后产出界面状态、追踪信息、F 交互提示与预算/会话快照，供状态机与 LLM 决策使用。
/// </summary>
public sealed class GameObserver
{
    /// <summary>
    /// 本次运行使用的运行环境。
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 任务追踪读取器。
    /// </summary>
    private readonly TrackerReader _tracker;

    /// <summary>
    /// 创建观察器。
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境。</param>
    /// <param name="config">配置根；当前识别所需的配置由 Bv 静态入口读取，这里保留以对齐任务层构造签名并做非空校验。</param>
    /// <param name="tracker">任务追踪读取器。</param>
    public GameObserver(GameRuntime runtime, AllConfig config, TrackerReader tracker)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(tracker);
        _runtime = runtime;
        _tracker = tracker;
    }

    /// <summary>
    /// 观察当前游戏状态，生成一份决策上下文快照。
    /// </summary>
    /// <param name="session">本次运行的会话状态，提供最近委托列表、上一步工具名与最近动作。</param>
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

        // 1. 单次截屏用于界面判定与主界面下的追踪/交互识别
        using var ra = _runtime.CaptureToRectArea();
        var observation = new GameObservation
        {
            UiState = DetectUiState(ra)
        };

        // 2. 仅主界面读取追踪文本与 F 交互提示；对话/地图等界面不产生这些信号
        if (observation.UiState == SmartUiState.MainUi)
        {
            observation.Tracker = _tracker.Read(ra);
            observation.InteractionPromptVisible = Bv.FindF(ra);
            observation.TaskIntent = CommissionIntentClassifier.Classify(observation.Tracker?.Text);
        }

        // 3. 填充会话状态与上一步工具结果
        observation.Commissions = session.LastCommissions;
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
    /// 根据截图判定界面状态：对话 &gt; 大地图 &gt; 主界面 &gt; 其他可关闭界面 &gt; 未知。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>界面状态。</returns>
    private static SmartUiState DetectUiState(ImageRegion ra)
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
