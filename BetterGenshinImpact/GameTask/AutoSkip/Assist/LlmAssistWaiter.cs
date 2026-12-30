using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoSkip.Assist;

/// <summary>
/// 自动剧情 LLM 辅助等待状态机的轮询结果。
/// </summary>
internal enum LlmAssistPollResult
{
    /// <summary>当前没有等待中的请求。</summary>
    NotWaiting,

    /// <summary>请求仍在后台执行。</summary>
    Waiting,

    /// <summary>请求已完成，结果已取出。</summary>
    Completed
}

/// <summary>
/// 自动剧情 LLM 辅助的等待状态机：请求在后台任务执行，截图线程每帧轮询结果，
/// 不阻塞触发器调度（与对话选项语音等待器同一思路）。同一时刻只保留一个请求。
/// </summary>
internal sealed class LlmAssistWaiter
{
    /// <summary>保护当前请求状态的锁。</summary>
    private readonly object _gate = new();

    /// <summary>当前等待中的后台请求；没有时为 null。</summary>
    private PendingRequest? _pending;

    /// <summary>是否有尚未完成的请求。</summary>
    public bool IsWaiting
    {
        get
        {
            lock (_gate)
            {
                return _pending != null;
            }
        }
    }

    /// <summary>
    /// 启动一次后台请求；若已有旧请求会先取消它。超时由传入的 timeout 控制。
    /// </summary>
    /// <param name="request">实际请求，返回选中的选项文本或 null；由本类捕获所有异常</param>
    /// <param name="timeout">超时时间</param>
    public void Start(Func<CancellationToken, Task<string?>> request, TimeSpan timeout)
    {
        lock (_gate)
        {
            _pending?.TryCancel();
            _pending = new PendingRequest(request, timeout);
        }
    }

    /// <summary>
    /// 轮询当前请求状态。只有返回 <see cref="LlmAssistPollResult.Completed"/> 时输出参数才有效，
    /// 取出结果后状态被清空。该方法不阻塞调用线程。
    /// </summary>
    /// <param name="chosenOption">LLM 选中的选项文本；失败或放弃时为 null</param>
    /// <param name="error">请求失败的异常；未失败时为 null</param>
    /// <returns>请求状态</returns>
    public LlmAssistPollResult Poll(out string? chosenOption, out Exception? error)
    {
        lock (_gate)
        {
            if (_pending == null)
            {
                chosenOption = null;
                error = null;
                return LlmAssistPollResult.NotWaiting;
            }

            if (!_pending.Task.IsCompleted)
            {
                chosenOption = null;
                error = null;
                return LlmAssistPollResult.Waiting;
            }

            // PendingRequest 保证任务从不以异常结束，这里同步取结果不会阻塞
            var outcome = _pending.Task.GetAwaiter().GetResult();
            _pending = null;
            chosenOption = outcome.ChosenOption;
            error = outcome.Error;
            return LlmAssistPollResult.Completed;
        }
    }

    /// <summary>取消当前请求并丢弃结果；没有请求时无副作用。</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            if (_pending == null)
            {
                return;
            }

            _pending.TryCancel();
            _pending = null;
        }
    }

    /// <summary>一次后台请求的不可变结果。</summary>
    private sealed record Outcome(string? ChosenOption, Exception? Error);

    /// <summary>一次后台请求的上下文，负责超时取消、资源释放与异常收敛。</summary>
    private sealed class PendingRequest
    {
        /// <summary>保护令牌源取消与释放互斥的锁。</summary>
        private readonly object _ctsLock = new();

        /// <summary>超时与取消共用的令牌源，任务结束后释放。</summary>
        private readonly CancellationTokenSource _cts;

        /// <summary>令牌源是否已释放。</summary>
        private bool _ctsDisposed;

        /// <summary>后台执行的任务，结果已把异常收敛为 Outcome。</summary>
        public Task<Outcome> Task { get; }

        /// <summary>创建并立即启动后台请求。</summary>
        /// <param name="request">实际请求</param>
        /// <param name="timeout">超时时间</param>
        public PendingRequest(Func<CancellationToken, Task<string?>> request, TimeSpan timeout)
        {
            _cts = new CancellationTokenSource(timeout);
            Task = RunAsync(request, timeout);
        }

        /// <summary>安全取消当前请求；若后台任务已完成并释放令牌源则无副作用。</summary>
        public void TryCancel()
        {
            lock (_ctsLock)
            {
                if (_ctsDisposed)
                {
                    return;
                }

                try
                {
                    _cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        /// <summary>安全释放令牌源，避免与并发取消竞争。</summary>
        private void DisposeCts()
        {
            lock (_ctsLock)
            {
                if (_ctsDisposed)
                {
                    return;
                }

                _ctsDisposed = true;
                _cts.Dispose();
            }
        }

        /// <summary>执行请求并把返回值、超时与异常统一收敛为结果，确保任务不会抛异常。</summary>
        /// <param name="request">实际请求</param>
        /// <param name="timeout">超时时间，用于生成超时异常信息</param>
        /// <returns>请求结果</returns>
        private async Task<Outcome> RunAsync(Func<CancellationToken, Task<string?>> request, TimeSpan timeout)
        {
            try
            {
                var chosen = await request(_cts.Token).ConfigureAwait(false);
                return new Outcome(chosen, null);
            }
            catch (OperationCanceledException e) when (_cts.IsCancellationRequested)
            {
                return new Outcome(null, new TimeoutException($"LLM 在 {timeout.TotalSeconds:0} 秒内没有返回", e));
            }
            catch (Exception e)
            {
                return new Outcome(null, e);
            }
            finally
            {
                DisposeCts();
            }
        }
    }
}
