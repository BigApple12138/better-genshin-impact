using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.QuickTeleport;
using Microsoft.Extensions.Logging;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务野外生存与自愈助手：检测角色阵亡/复苏弹窗并异步传送至七天神像回血复活，
/// 同时按当前委托限制恢复次数，避免无人值守全托管时无限送死循环。
/// </summary>
public static class SmartSurvivalHelper
{
    /// <summary>
    /// 单条委托允许自动前往七天神像恢复的最大次数。
    /// </summary>
    public const int MaxStatueRecoversPerCommission = 2;

    /// <summary>
    /// 检测当前是否处于复苏/阵亡界面（或由调用方强制触发），若需要则自动传送至七天神像恢复。
    /// </summary>
    /// <param name="runtime">游戏运行环境。</param>
    /// <param name="config">全局配置。</param>
    /// <param name="session">当前智能任务会话（记录已恢复次数）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <param name="forceRecover">为 true 时跳过复苏弹窗截屏判定，直接执行神像恢复。</param>
    /// <returns>未触发恢复时返回 null；已恢复或达到上限时返回结构化结果。</returns>
    public static async Task<SmartToolResult?> TryRecoverIfDefeatedAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        CancellationToken ct,
        bool forceRecover = false)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);

        ct.ThrowIfCancellationRequested();

        if (!forceRecover)
        {
            using var ra = runtime.CaptureToRectArea();
            if (!Bv.IsInRevivePrompt(ra))
            {
                return null;
            }
        }

        if (session.StatueRecoverCount >= MaxStatueRecoversPerCommission)
        {
            return new SmartToolResult(false, "revive_limit_reached",
                $"本条委托已连续前往七天神像恢复 {session.StatueRecoverCount} 次，为避免反复阵亡已停止自动重试。");
        }

        TaskControl.Logger.LogWarning(
            "智能任务：检测到角色阵亡/复苏界面，正在前往七天神像回血复活（本条委托第 {Count}/{Max} 次）",
            session.StatueRecoverCount + 1,
            MaxStatueRecoversPerCommission);

        try
        {
            if (!forceRecover)
            {
                // 关闭复苏确认弹窗后再打开大地图传送
                InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                await runtime.Delay(600, ct).ConfigureAwait(false);
            }

            await Pluggable.Get<ITpTaskFactory>()
                .Create(runtime, config, ct)
                .TpToStatueOfTheSeven()
                .ConfigureAwait(false);

            await Bv.WaitForMainUi(runtime, ct, retryTimes: 8).ConfigureAwait(false);
            session.StatueRecoverCount++;
            TaskControl.Logger.LogInformation("智能任务：已抵达七天神像完成回血复活，准备重新接近目标");
            return new SmartToolResult(true, "recovered_at_statue",
                "检测到角色阵亡/复苏界面，已自动传送至七天神像回血复活，请重新传送靠近当前目标继续任务。");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能任务：传送七天神像恢复失败");
            return new SmartToolResult(false, "revive_failed", $"前往七天神像恢复失败：{e.Message}");
        }
    }
}
