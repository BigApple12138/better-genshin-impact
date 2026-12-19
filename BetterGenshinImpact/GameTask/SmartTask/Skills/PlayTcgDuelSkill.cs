using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// play_tcg_duel：调用内置「自动七圣召唤」打完当前整场牌局（含起手换牌确认、选出战角色与自动出牌直到对局结束）。
/// 适用于酒馆挑战、角色邀约等已进入牌局加载或牌桌后的全自动对战。
/// </summary>
public sealed class PlayTcgDuelSkill : ISmartSkill
{
    /// <summary>
    /// 策略文件默认相对目录。
    /// </summary>
    public const string DefaultStrategyRelativeDir = @"User\AutoGeniusInvokation";

    /// <summary>
    /// 允许设置的单局最短超时（秒）。
    /// </summary>
    private const int MinTimeoutSeconds = 60;

    /// <summary>
    /// 允许设置的单局最长超时（秒）。
    /// </summary>
    private const int MaxTimeoutSeconds = 900;

    /// <summary>
    /// 默认单局超时（秒）。
    /// </summary>
    private const int DefaultTimeoutSeconds = 420;

    /// <inheritdoc />
    public string Name => "play_tcg_duel";

    /// <inheritdoc />
    public string Description => "在已进入七圣召唤对局加载/起手换牌/牌桌画面后调用，使用当前配置的卡组策略自动打完整场牌局直至结束；参数 timeout_seconds（可选 60~900，默认 420）。结果码：duel_finished / strategy_missing / duel_timeout / duel_failed。";

    /// <summary>
    /// 解析并读取七圣召唤策略文本内容。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="strategyOverride">可选的策略名覆盖；为空时读取 <c>AutoGeniusInvokationConfig.StrategyName</c>。</param>
    /// <param name="strategyName">解析得到的最终策略名。</param>
    /// <param name="content">策略文件正文。</param>
    /// <param name="error">失败时的中文错误说明；成功时为空字符串。</param>
    /// <param name="strategyDirectoryOverride">可选的策略目录绝对路径（测试使用）。</param>
    /// <returns>成功读取到非空策略文本返回 true，否则返回 false。</returns>
    public static bool TryResolveStrategyContent(
        AllConfig config,
        string? strategyOverride,
        out string strategyName,
        out string content,
        out string error,
        string? strategyDirectoryOverride = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        strategyName = string.IsNullOrWhiteSpace(strategyOverride)
            ? (config.AutoGeniusInvokationConfig.StrategyName ?? string.Empty).Trim()
            : strategyOverride.Trim();
        content = string.Empty;
        error = string.Empty;

        if (string.IsNullOrEmpty(strategyName))
        {
            error = "未选择七圣召唤卡组策略，请先在「自动七圣召唤」中选择卡组策略";
            return false;
        }

        var strategyDir = string.IsNullOrWhiteSpace(strategyDirectoryOverride)
            ? Global.Absolute(DefaultStrategyRelativeDir)
            : strategyDirectoryOverride!;
        var fileName = strategyName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            ? strategyName
            : strategyName + ".txt";

        // 防止路径穿越或绝对路径注入，策略文件必须严格位于策略目录下
        if (fileName.Contains("..", StringComparison.Ordinal)
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            error = $"非法的七圣召唤策略名称：{strategyName}";
            return false;
        }

        var fullDir = Path.GetFullPath(strategyDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(strategyDir, fileName));
        if (!path.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase))
        {
            error = $"非法的七圣召唤策略路径：{strategyName}";
            return false;
        }

        if (!File.Exists(path))
        {
            error = $"七圣召唤策略文件不存在：{fileName}";
            return false;
        }

        try
        {
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text))
            {
                error = $"七圣召唤策略文件内容为空：{fileName}";
                return false;
            }

            content = text;
            return true;
        }
        catch (Exception e)
        {
            error = $"读取七圣召唤策略文件失败（{fileName}）：{e.Message}";
            return false;
        }
    }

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

        ct.ThrowIfCancellationRequested();

        // 固定使用用户在配置中选择的卡组策略，不接受 LLM 参数覆盖文件路径
        if (!TryResolveStrategyContent(config, null, out var strategyName, out var strategyContent, out var error))
        {
            TaskControl.Logger.LogWarning("智能酒馆挑战：{Error}", error);
            return new SmartToolResult(false, "strategy_missing", error);
        }

        var configuredTimeout = config.AutoGeniusInvokationConfig.TavernDuelTimeoutSeconds > 0
            ? config.AutoGeniusInvokationConfig.TavernDuelTimeoutSeconds
            : DefaultTimeoutSeconds;
        var timeoutSeconds = SmartArgumentReader.Int(
            args,
            "timeout_seconds",
            MinTimeoutSeconds,
            MaxTimeoutSeconds,
            Math.Clamp(configuredTimeout, MinTimeoutSeconds, MaxTimeoutSeconds));

        TaskControl.Logger.LogInformation(
            "智能酒馆挑战：启动自动七圣召唤（策略：{Strategy}，超时：{Timeout}秒）",
            strategyName,
            timeoutSeconds);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            var task = new AutoGeniusInvokationTask(runtime, config);
            var result = await task.RunAsync(new GeniusInvokationTaskParam(strategyContent), timeoutCts.Token)
                .ConfigureAwait(false);

            if (result.Kind == SoloTaskResultKind.Succeeded)
            {
                var detail = string.IsNullOrWhiteSpace(result.Message) ? "对局已结束" : result.Message;
                return new SmartToolResult(true, "duel_finished", $"自动打牌完成（策略：{strategyName}）：{detail}");
            }

            var reason = string.IsNullOrWhiteSpace(result.ReasonCode) ? result.Kind.ToString() : result.ReasonCode;
            var message = string.IsNullOrWhiteSpace(result.Message) ? "自动打牌未成功完成" : result.Message;
            return new SmartToolResult(false, "duel_failed", $"自动打牌未成功结束（{reason}）：{message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            TaskControl.Logger.LogWarning(
                "智能酒馆挑战：单局自动打牌超过 {Timeout} 秒已自动中止（策略：{Strategy}）",
                timeoutSeconds,
                strategyName);
            return new SmartToolResult(false, "duel_timeout", $"单局自动打牌超过 {timeoutSeconds} 秒已中止，请检查当前画面并退出或跳过该关卡");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NormalEndException)
        {
            throw;
        }
        catch (Exception e)
        {
            TaskControl.Logger.LogWarning(e, "智能酒馆挑战：自动打牌执行异常");
            return new SmartToolResult(false, "duel_failed", $"自动打牌执行异常：{e.Message}");
        }
        finally
        {
            // 超时或异常中止时 Duel 内部 ClearAll 可能被跳过，此处兜底清理遮罩层残留绘制框
            runtime.MaskWindowDrawingBoard.ClearAll();
        }
    }
}
