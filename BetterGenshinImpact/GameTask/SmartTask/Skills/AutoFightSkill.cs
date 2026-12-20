using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Strategy;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// auto_fight：复用统一自动战斗入口（<see cref="AutoFightEntryTask"/>）与全局自动战斗配置清除附近敌人。
/// </summary>
public sealed class AutoFightSkill : ISmartSkill
{
    /// <summary>
    /// 允许的最短战斗秒数。
    /// </summary>
    private const int MinSeconds = 10;

    /// <summary>
    /// 允许的最长战斗秒数（上限 120 秒）。
    /// </summary>
    private const int MaxSeconds = 120;

    /// <summary>
    /// 未提供 seconds 参数时的默认秒数。
    /// </summary>
    private const int DefaultSeconds = 60;

    /// <inheritdoc />
    public string Name => "auto_fight";

    /// <inheritdoc />
    public string Description => "使用全局自动战斗策略清除附近敌人；参数 seconds 为超时秒数（10~120，默认 60）。结果码：ok / strategy_missing / timeout / failed。";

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

        // seconds 由代码截断到 10~120
        var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 构建自动战斗参数：策略与其余设置取全局自动战斗配置，超时取配置值与本次 seconds 的较小者
            var param = new AutoFightParam(config.AutoFightConfig.StrategyName, config.AutoFightConfig);
            var configuredTimeout = param.Timeout > 0 ? param.Timeout : seconds;
            param.Timeout = Math.Min(configuredTimeout, seconds);

            // 1.5 若配置为「自动连招」，按当前队伍自动复用内存 / 加载 User\AutoComboCache / 自动建树（不挤占战斗秒数）；
            //     即使不重启切换了配队也能自动刷新会话，避免旧队伍 Session 触发队伍不匹配异常；
            //     加载与建树均失败时自动降级为「根据队伍自动选择」，避免完全无法战斗
            var strategyRef = CombatStrategyResolver.Parse(param.CombatStrategyPath);
            if (strategyRef.Kind == CombatStrategyKind.Combo)
            {
                var comboReady = false;
                try
                {
                    await AutoComboBuildTask.EnsureComboSessionAsync(runtime, config, TaskControl.Logger, ct);
                    comboReady = AutoComboRuntime.Session != null;
                }
                catch (Exception buildEx) when (buildEx is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(buildEx, "智能委托：自动连招加载/建树失败，降级使用「{Fallback}」战斗策略", CombatStrategyResolver.AutoSelectName);
                }

                if (!comboReady)
                {
                    param = new AutoFightParam(CombatStrategyResolver.AutoSelectName, config.AutoFightConfig);
                    var fallbackTimeout = param.Timeout > 0 ? param.Timeout : seconds;
                    param.Timeout = Math.Min(fallbackTimeout, seconds);
                }
            }

            // 2. 调用统一自动战斗入口；链接令牌保证 seconds 内一定结束（内部超时先结束时由内部正常返回）
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(seconds));
            try
            {
                var result = await new AutoFightEntryTask(runtime, config).RunAsync(param, timeoutCts.Token);

                // 3. 按结果映射结果码：策略不存在 → strategy_missing；失败/跳过 → failed；其余视为结束
                if (result.ReasonCode == SoloTaskReasons.StrategyNotFound)
                {
                    return new SmartToolResult(false, "strategy_missing", result.Message);
                }

                if (result.Kind is SoloTaskResultKind.Failed or SoloTaskResultKind.Skipped)
                {
                    return new SmartToolResult(false, "failed",
                        string.IsNullOrWhiteSpace(result.Message) ? "自动战斗失败" : result.Message);
                }

                TaskControl.Logger.LogInformation("智能委托：自动战斗结束（{Message}）", result.Message);
                return new SmartToolResult(true, "ok",
                    string.IsNullOrWhiteSpace(result.Message) ? "自动战斗结束" : result.Message);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                // 仅本次战斗超时（非用户取消）映射为 timeout
                return new SmartToolResult(false, "timeout", $"自动战斗超过 {seconds} 秒，已超时结束");
            }
            catch (NormalEndException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
            {
                // 运行环境延时在链接令牌取消时抛出 NormalEndException，同样归为战斗超时
                return new SmartToolResult(false, "timeout", $"自动战斗超过 {seconds} 秒，已超时结束");
            }
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：auto_fight 执行失败");
            return new SmartToolResult(false, "exception", $"自动战斗异常：{e.Message}");
        }
    }
}
