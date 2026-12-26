using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务调 LLM 前的 0-LLM 前台窗口守卫：
/// 当游戏窗口失去焦点时先尝试激活一次；仍失焦则进入静默等待（不截图、不调用大模型），
/// 超时后按配置发起一次有界的人工接管等待或直接返回安全暂停决策，避免空烧大量模型额度。
/// </summary>
public static class SmartForegroundGuard
{
    /// <summary>
    /// 尝试激活游戏窗口后等待焦点切换生效的延时（毫秒）。
    /// </summary>
    private const int ActivateSettleMs = 300;

    /// <summary>
    /// 人工接管配置为 0（不限）时，前台失焦接管使用的保底超时（分钟），防止任务永久挂起不释放资源。
    /// </summary>
    private const int FallbackTakeoverTimeoutMinutes = 5;

    /// <summary>
    /// 默认最长静默等待时长（秒）。
    /// </summary>
    public static readonly TimeSpan DefaultMaxWait = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 默认前台检测轮询间隔（秒）。
    /// </summary>
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 确保游戏窗口处于可操作前台状态；若失焦则静默等待恢复（0 LLM 消耗）。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="logger">日志。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="maxWait">最长等待时间，默认 60 秒。</param>
    /// <param name="pollInterval">轮询间隔，默认 1 秒。</param>
    /// <returns>窗口已恢复可操作状态返回 true；等待超时、运行环境停止或窗口已关闭返回 false。</returns>
    public static async Task<bool> WaitUntilOperableAsync(
        GameRuntime runtime,
        ILogger logger,
        CancellationToken ct,
        TimeSpan? maxWait = null,
        TimeSpan? pollInterval = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(logger);

        if (runtime.IsStopping || !runtime.Window.IsAlive)
        {
            return false;
        }

        if (!runtime.Window.RequiresForeground || runtime.IsOperable())
        {
            return true;
        }

        // 先尝试激活一次游戏窗口，若成功直接恢复
        try { runtime.Window.Activate(); }
        catch (Exception ex) { logger.LogDebug(ex, "智能任务：尝试激活游戏窗口失败"); }
        await Task.Delay(ActivateSettleMs, ct).ConfigureAwait(false);
        if (runtime.IsStopping || !runtime.Window.IsAlive)
        {
            return false;
        }

        if (runtime.IsOperable())
        {
            return true;
        }

        var timeout = maxWait ?? DefaultMaxWait;
        var interval = pollInterval ?? DefaultPollInterval;
        if (interval <= TimeSpan.Zero)
        {
            interval = DefaultPollInterval;
        }

        logger.LogWarning(
            "智能任务：游戏窗口不在前台，已暂停 LLM 决策并等待窗口恢复前台（0 LLM 消耗，最长等待 {Seconds:0} 秒）",
            timeout.TotalSeconds);

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            ct.ThrowIfCancellationRequested();
            if (runtime.IsStopping || !runtime.Window.IsAlive)
            {
                return false;
            }

            var remain = timeout - sw.Elapsed;
            if (remain <= TimeSpan.Zero)
            {
                break;
            }

            var delay = remain < interval ? remain : interval;
            await Task.Delay(delay, ct).ConfigureAwait(false);
            if (runtime.IsStopping || !runtime.Window.IsAlive)
            {
                return false;
            }

            if (runtime.IsOperable())
            {
                logger.LogInformation("智能任务：游戏窗口已恢复前台，继续推进（等待 {Elapsed:0.0} 秒）",
                    sw.Elapsed.TotalSeconds);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 统一编排前台恢复与安全暂停：先静默等待恢复，窗口已关闭则直接安全暂停；
    /// 仍失焦且开启人工接管时发起一次有界接管等待，接管后仍未恢复则返回合成的 <c>finish_task(partial)</c> 决策。
    /// </summary>
    /// <returns>返回 null 表示窗口已就绪可继续调用 LLM；非 null 表示应直接结束本轮并汇报原因。</returns>
    public static async Task<SmartDecision?> EnsureOperableOrPauseDecisionAsync(
        GameRuntime runtime,
        SmartAgentProfile profile,
        SmartHumanTakeoverHub takeoverHub,
        int stepNumber,
        string goal,
        ILogger logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(takeoverHub);
        ArgumentNullException.ThrowIfNull(logger);

        if (await WaitUntilOperableAsync(runtime, logger, ct).ConfigureAwait(false))
        {
            return null;
        }

        if (runtime.IsStopping || !runtime.Window.IsAlive)
        {
            return BuildPauseDecision("游戏窗口已关闭或运行环境已停止，已自动安全暂停（未消耗额外大模型额度）。");
        }

        var abortForFocus = true;
        if (profile.EnableHumanTakeover)
        {
            var timeoutMinutes = profile.HumanTakeoverTimeoutMinutes > 0
                ? profile.HumanTakeoverTimeoutMinutes
                : FallbackTakeoverTimeoutMinutes;
            var resolution = await takeoverHub.RequestTakeoverAsync(
                SmartTakeoverReason.AgentRequested,
                "游戏窗口持续不在前台，已暂停以节省大模型额度（0 LLM 消耗）。请切回原神窗口后点“继续”，或点击“终止”。",
                stepNumber,
                goal,
                ct,
                timeout: TimeSpan.FromMinutes(timeoutMinutes),
                timeoutResolution: profile.HumanTakeoverTimeoutAction).ConfigureAwait(false);
            if (resolution != SmartTakeoverResolution.Abort && !runtime.IsStopping && runtime.Window.IsAlive)
            {
                try { runtime.Window.Activate(); }
                catch (Exception ex) { logger.LogDebug(ex, "智能任务：接管后尝试激活游戏窗口失败"); }
                await Task.Delay(ActivateSettleMs, ct).ConfigureAwait(false);
                abortForFocus = runtime.IsStopping || !runtime.Window.IsAlive || !runtime.IsOperable();
            }
        }

        if (!abortForFocus)
        {
            return null;
        }

        var reason = runtime.IsStopping || !runtime.Window.IsAlive
            ? "游戏窗口已关闭或运行环境已停止，已自动安全暂停（未消耗额外大模型额度）。"
            : "游戏窗口持续不在前台，已自动安全暂停（未消耗额外大模型额度）。请切回原神窗口后重新启动。";
        return BuildPauseDecision(reason);
    }

    private static SmartDecision BuildPauseDecision(string pauseMessage)
    {
        return new SmartDecision(
            SmartAgentRuntime.ToolFinishTask,
            new JObject { ["status"] = "partial", ["summary"] = pauseMessage },
            pauseMessage);
    }
}
