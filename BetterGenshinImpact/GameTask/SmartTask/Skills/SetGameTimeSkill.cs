using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// 调整游戏内时间技能：复用 BetterGI 原生 <see cref="SetTimeTask"/>，
/// 用于推进要求“等到次日 08:00~12:00”或特定时段的剧情/世界任务。
/// </summary>
public sealed class SetGameTimeSkill : ISmartSkill
{
    /// <inheritdoc />
    public string Name => "set_game_time";

    /// <inheritdoc />
    public string Description =>
        "调整游戏内时钟到指定小时和分钟（参数：hour 0~23，minute 0~59 默认 0，skip_animation 默认 true）。适用于要求等到特定时间段的任务。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(GameRuntime runtime, AllConfig config, SmartSkillSession session,
        JObject args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var hour = SmartArgumentReader.Int(args, "hour", 0, 23, -1);
        if (hour < 0)
        {
            return new SmartToolResult(false, "invalid_args", "缺少合法参数 hour（0~23）。");
        }

        var minute = SmartArgumentReader.Int(args, "minute", 0, 59, 0);
        var skipAnimation = SmartArgumentReader.Bool(args, "skip_animation", true);

        try
        {
            var task = new SetTimeTask(runtime);
            await task.DoOnce(hour, minute, ct, skipAnimation).ConfigureAwait(false);
            return new SmartToolResult(true, "ok", $"已将游戏时间调整至 {hour:00}:{minute:00}。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SmartToolResult(false, "set_time_failed", $"调整游戏时间失败：{ex.Message}");
        }
    }
}
