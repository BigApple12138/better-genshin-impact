using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// attack：在指定秒数内循环鼠标左键普通攻击（如拆塔、破坏障碍等）。
/// </summary>
public sealed class AttackSkill : ISmartSkill
{
    /// <summary>
    /// 允许的最短攻击秒数。
    /// </summary>
    private const int MinSeconds = 1;

    /// <summary>
    /// 允许的最长攻击秒数。
    /// </summary>
    private const int MaxSeconds = 5;

    /// <summary>
    /// 未提供 seconds 参数时的默认秒数。
    /// </summary>
    private const int DefaultSeconds = 3;

    /// <summary>
    /// 两次左键点击之间的间隔（毫秒）。
    /// </summary>
    private const int ClickIntervalMs = 200;

    /// <inheritdoc />
    public string Name => "attack";

    /// <inheritdoc />
    public string Description => "鼠标左键普通攻击若干秒；参数 seconds 为持续时间（1~5，默认 3）。结果码：ok。";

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

        // seconds 由代码截断到 1~5
        var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 在限时内循环左键点击，每次点击后间隔固定延时，避免 30fps 下输入丢失
            var stopwatch = Stopwatch.StartNew();
            var totalMs = seconds * 1000;
            while (stopwatch.ElapsedMilliseconds < totalMs)
            {
                ct.ThrowIfCancellationRequested();
                InputHub.Foreground.Mouse.LeftButtonClick();
                await runtime.Delay(ClickIntervalMs, ct);
            }

            return new SmartToolResult(true, "ok", $"已普通攻击约 {seconds} 秒");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：attack 执行失败");
            return new SmartToolResult(false, "exception", $"普通攻击异常：{e.Message}");
        }
        finally
        {
            // 任何情况下都抬起左键，避免卡键
            InputHub.Foreground.Mouse.LeftButtonUp();
        }
    }
}
