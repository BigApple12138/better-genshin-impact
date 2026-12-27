using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Service.Notification;
using BetterGenshinImpact.Service.Notification.Model.Enum;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 触发人工接管（Human-in-the-Loop）的原因分类。
/// </summary>
public enum SmartTakeoverReason
{
    /// <summary>
    /// Agent 主动判断需要人工操作（如复杂 3D 地形、解谜或关键剧情分支）。
    /// </summary>
    AgentRequested,

    /// <summary>
    /// 连续卡滞或往返死循环达到上限，请求人工介入脱困。
    /// </summary>
    MaxStallsReached,

    /// <summary>
    /// 即将执行高风险/敏感操作，需要用户确认或接管。
    /// </summary>
    SensitiveAction,

    /// <summary>
    /// 用户主动按下暂停/接管按钮。
    /// </summary>
    UserRequested
}

/// <summary>
/// 用户在人工接管面板上做出的恢复决策。
/// </summary>
public enum SmartTakeoverResolution
{
    /// <summary>
    /// 人工已完成处理，要求 Agent 重新截图对齐状态后继续执行。
    /// </summary>
    Resume,

    /// <summary>
    /// 跳过当前卡住的步骤并让 Agent 重新规划。
    /// </summary>
    SkipStep,

    /// <summary>
    /// 终止本次 Agent 运行。
    /// </summary>
    Abort
}

/// <summary>
/// 人工接管检查点快照，用于在 UI 侧安全展示当前暂停原因与上下文。
/// </summary>
/// <param name="Reason">触发原因。</param>
/// <param name="Message">面向用户的中文说明（例如“请手动跳过此处悬崖后点击继续”）。</param>
/// <param name="Step">暂停时已执行步数。</param>
/// <param name="Subgoal">暂停前的当前子目标或任务名。</param>
/// <param name="PausedAtUtc">暂停时的 UTC 时间。</param>
public sealed record SmartTakeoverCheckpoint(
    SmartTakeoverReason Reason,
    string Message,
    int Step,
    string Subgoal,
    DateTimeOffset PausedAtUtc);

/// <summary>
/// Agent 实时运行事件，用于向 Agent 控制台推送思考、工具调用与状态变化。
/// </summary>
/// <param name="Timestamp">本地时间戳。</param>
/// <param name="Step">当前步数。</param>
/// <param name="Level">级别（INFO / TOOL / WARN / HITL / DONE）。</param>
/// <param name="Summary">单行中文摘要。</param>
public sealed record SmartAgentTraceEvent(
    DateTimeOffset Timestamp,
    int Step,
    string Level,
    string Summary);

/// <summary>
/// AgentGI 运行时事件与人工接管（Human-in-the-Loop）协调中心。
/// 负责在后台 Agent 线程与 WPF UI 控制台之间传递实时决策流、暂停检查点与用户恢复指令。
/// </summary>
public sealed class SmartHumanTakeoverHub
{
    /// <summary>
    /// 保留的最大内存事件条数，避免长会话内存增长。
    /// </summary>
    private const int MaxTraceEvents = 300;

    /// <summary>
    /// 进程级共享实例（未通过 DI 注入时的回退入口）。
    /// </summary>
    public static SmartHumanTakeoverHub Shared { get; } = new();

    private readonly object _sync = new();
    private readonly List<SmartAgentTraceEvent> _recentEvents = new();
    private TaskCompletionSource<SmartTakeoverResolution>? _pendingTakeover;
    private SmartTakeoverCheckpoint? _currentCheckpoint;
    private string _activeGoal = string.Empty;
    private bool _isRunning;

    /// <summary>
    /// 人工接管状态变化时触发（进入接管或已恢复）。
    /// </summary>
    public event EventHandler<SmartTakeoverCheckpoint?>? CheckpointChanged;

    /// <summary>
    /// 收到新的 Agent 实时决策/工具轨迹事件时触发。
    /// </summary>
    public event EventHandler<SmartAgentTraceEvent>? TraceReceived;

    /// <summary>
    /// 运行状态（启动/停止）变化时触发。
    /// </summary>
    public event EventHandler<bool>? RunningStateChanged;

    /// <summary>
    /// 当前是否处于等待人工接管状态。
    /// </summary>
    public SmartTakeoverCheckpoint? CurrentCheckpoint
    {
        get
        {
            lock (_sync)
            {
                return _currentCheckpoint;
            }
        }
    }

    /// <summary>
    /// 当前是否有 Agent 会话正在运行。
    /// </summary>
    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _isRunning;
            }
        }
    }

    /// <summary>
    /// 当前运行目标描述。
    /// </summary>
    public string ActiveGoal
    {
        get
        {
            lock (_sync)
            {
                return _activeGoal;
            }
        }
    }

    /// <summary>
    /// 读取最近的实时轨迹事件快照。
    /// </summary>
    public IReadOnlyList<SmartAgentTraceEvent> GetRecentEvents()
    {
        lock (_sync)
        {
            return _recentEvents.ToArray();
        }
    }

    /// <summary>
    /// 标记一次 Agent 会话开始。
    /// </summary>
    /// <param name="goal">目标描述。</param>
    public void BeginRun(string goal)
    {
        lock (_sync)
        {
            _isRunning = true;
            _activeGoal = goal ?? string.Empty;
            _currentCheckpoint = null;
            _pendingTakeover?.TrySetCanceled();
            _pendingTakeover = null;
        }

        RunningStateChanged?.Invoke(this, true);
        CheckpointChanged?.Invoke(this, null);
        PublishTrace(0, "INFO", $"启动 Agent 任务：{_activeGoal}");
    }

    /// <summary>
    /// 标记当前 Agent 会话结束。
    /// </summary>
    /// <param name="summary">结束摘要。</param>
    public void EndRun(string summary)
    {
        lock (_sync)
        {
            _isRunning = false;
            _currentCheckpoint = null;
            _pendingTakeover?.TrySetCanceled();
            _pendingTakeover = null;
        }

        PublishTrace(0, "DONE", summary);
        CheckpointChanged?.Invoke(this, null);
        RunningStateChanged?.Invoke(this, false);
    }

    /// <summary>
    /// 发布一条实时轨迹事件供控制台展示。
    /// </summary>
    public void PublishTrace(int step, string level, string summary)
    {
        var evt = new SmartAgentTraceEvent(DateTimeOffset.Now, step, level, summary);
        lock (_sync)
        {
            _recentEvents.Add(evt);
            if (_recentEvents.Count > MaxTraceEvents)
            {
                _recentEvents.RemoveAt(0);
            }
        }

        TraceReceived?.Invoke(this, evt);
    }

    /// <summary>
    /// 清空控制台历史事件缓冲。
    /// </summary>
    public void ClearTraces()
    {
        lock (_sync)
        {
            _recentEvents.Clear();
        }
    }

    /// <summary>
    /// 挂起当前 Agent 线程并等待用户在控制台点击“继续 / 跳过 / 终止”。
    /// 触发时同步推送多渠道通知（若已开启截图则自动附带游戏截图），支持可选超时以防全托管挂机无限等待。
    /// </summary>
    /// <param name="reason">触发接管的原因分类。</param>
    /// <param name="message">面向用户的中文说明。</param>
    /// <param name="step">暂停时已执行步数。</param>
    /// <param name="subgoal">暂停前的当前子目标或任务名。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="timeout">可选等待超时时长；为空或非正数表示一直等待。</param>
    /// <param name="timeoutResolution">超时后自动执行的恢复决策。</param>
    public async Task<SmartTakeoverResolution> RequestTakeoverAsync(
        SmartTakeoverReason reason,
        string message,
        int step,
        string subgoal,
        CancellationToken ct,
        TimeSpan? timeout = null,
        SmartTakeoverResolution timeoutResolution = SmartTakeoverResolution.SkipStep)
    {
        var checkpoint = new SmartTakeoverCheckpoint(
            reason,
            string.IsNullOrWhiteSpace(message) ? "请手动接管游戏操作，完成后点击继续。" : message.Trim(),
            step,
            subgoal ?? string.Empty,
            DateTimeOffset.UtcNow);

        TaskCompletionSource<SmartTakeoverResolution> tcs;
        lock (_sync)
        {
            _pendingTakeover?.TrySetCanceled();
            tcs = new TaskCompletionSource<SmartTakeoverResolution>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingTakeover = tcs;
            _currentCheckpoint = checkpoint;
        }

        PublishTrace(step, "HITL", $"等待人工接管（{reason}）：{checkpoint.Message}");
        TaskControl.Logger.LogWarning("进入人工接管等待（{Reason}，超时={Timeout}）：{Message}",
            reason,
            timeout is { } limitSpan && limitSpan > TimeSpan.Zero ? $"{limitSpan.TotalMinutes:0.#} 分钟" : "无限",
            checkpoint.Message);
        CheckpointChanged?.Invoke(this, checkpoint);
        TrySendTakeoverNotification(fail: true, $"[{reason}] {checkpoint.Message}");

        using var timeoutCts = timeout is { } limit && limit > TimeSpan.Zero
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (timeoutCts != null)
        {
            timeoutCts.CancelAfter(timeout!.Value);
        }

        var waitToken = timeoutCts?.Token ?? ct;
        using var reg = waitToken.Register(() =>
        {
            var isExternalCancel = ct.IsCancellationRequested;
            bool handled;
            lock (_sync)
            {
                if (!ReferenceEquals(_pendingTakeover, tcs))
                {
                    return;
                }

                _pendingTakeover = null;
                _currentCheckpoint = null;
                handled = isExternalCancel
                    ? tcs.TrySetCanceled(ct)
                    : tcs.TrySetResult(timeoutResolution);
            }

            if (handled)
            {
                if (!isExternalCancel)
                {
                    var minutesText = $"{timeout!.Value.TotalMinutes:0.#}";
                    var timeoutMsg = $"人工接管等待已超过 {minutesText} 分钟，自动执行：{timeoutResolution}";
                    TaskControl.Logger.LogWarning("{TimeoutMessage}", timeoutMsg);
                    PublishTrace(step, "HITL", timeoutMsg);
                    // 异步发送多渠道通知，避免阻塞 CancelAfter 的取消回调线程
                    _ = Task.Run(() => TrySendTakeoverNotification(fail: false, timeoutMsg));
                }

                CheckpointChanged?.Invoke(this, null);
            }
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            bool cleared;
            lock (_sync)
            {
                if (ReferenceEquals(_pendingTakeover, tcs))
                {
                    _pendingTakeover = null;
                    _currentCheckpoint = null;
                    cleared = true;
                }
                else
                {
                    cleared = false;
                }
            }

            if (cleared)
            {
                CheckpointChanged?.Invoke(this, null);
            }
        }
    }

    /// <summary>
    /// 安全发送人工接管多渠道通知（单元测试或未初始化宿主环境下吞掉异常，不影响接管状态机）。
    /// </summary>
    private static void TrySendTakeoverNotification(bool fail, string message)
    {
        try
        {
            var data = Notify.Event(NotificationEvent.SmartTaskTakeover);
            if (fail)
            {
                data.Fail(message);
            }
            else
            {
                data.Send(message);
            }
        }
        catch (Exception)
        {
            // 无通知宿主或未配置推送通道时静默忽略
        }
    }

    /// <summary>
    /// 由 UI 控制台调用，解除当前人工接管暂停并返回用户决策。
    /// </summary>
    /// <param name="resolution">用户选择的恢复方式。</param>
    /// <returns>存在待处理检查点且成功解除时返回 true。</returns>
    public bool ResolveTakeover(SmartTakeoverResolution resolution)
    {
        TaskCompletionSource<SmartTakeoverResolution>? tcs;
        SmartTakeoverCheckpoint? checkpoint;
        lock (_sync)
        {
            tcs = _pendingTakeover;
            checkpoint = _currentCheckpoint;
            _pendingTakeover = null;
            _currentCheckpoint = null;
        }

        if (tcs == null)
        {
            return false;
        }

        var completed = tcs.TrySetResult(resolution);
        if (completed)
        {
            PublishTrace(checkpoint?.Step ?? 0, "HITL", $"人工接管已响应：{resolution}");
            CheckpointChanged?.Invoke(this, null);
        }

        return completed;
    }
}
