using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// wait：原地等待若干秒后返回，让状态机重新观察游戏状态。
/// </summary>
public sealed class WaitSkill : ISmartSkill
{
    /// <summary>
    /// 允许的最短等待秒数。
    /// </summary>
    private const int MinSeconds = 1;

    /// <summary>
    /// 允许的最长等待秒数。
    /// </summary>
    private const int MaxSeconds = 10;

    /// <summary>
    /// 未提供 seconds 参数时的默认秒数。
    /// </summary>
    private const int DefaultSeconds = 2;

    /// <inheritdoc />
    public string Name => "wait";

    /// <inheritdoc />
    public string Description => "原地等待并重新观察；参数 seconds 为等待秒数（1~10，默认 2）。结果码：ok。";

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

        // seconds 由代码截断到 1~10，避免模型传入大数值
        var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        try
        {
            ct.ThrowIfCancellationRequested();
            await runtime.Delay(seconds * 1000, ct);
            return new SmartToolResult(true, "ok", $"已等待 {seconds} 秒");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：wait 执行失败");
            return new SmartToolResult(false, "exception", $"等待异常：{e.Message}");
        }
    }
}
