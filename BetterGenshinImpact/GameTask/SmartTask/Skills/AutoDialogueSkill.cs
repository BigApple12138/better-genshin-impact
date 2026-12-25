using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoSkip;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// auto_dialogue：在对话界面驱动 <see cref="AutoSkipTrigger"/> 直至对话结束或超时。
/// 参考路径追踪（PathExecutor）嵌入式驱动自动剧情的方式：创建自定义配置的触发器，手动 OnEnabled/OnDisabled，
/// 每帧截屏喂给 OnCapture。
/// </summary>
public sealed class AutoDialogueSkill : ISmartSkill
{
    /// <summary>
    /// 允许的最短对话秒数。
    /// </summary>
    private const int MinSeconds = 1;

    /// <summary>
    /// 允许的最长对话秒数（上限 120 秒，覆盖主线长对话）。
    /// </summary>
    private const int MaxSeconds = 120;

    /// <summary>
    /// 未提供 seconds 参数时的默认秒数。
    /// </summary>
    private const int DefaultSeconds = 30;

    /// <summary>
    /// 每帧驱动自动剧情后的等待间隔（毫秒，与 PathExecutor 嵌入式驱动保持一致）。
    /// </summary>
    private const int FrameIntervalMs = 210;

    /// <summary>
    /// 判定对话结束前允许的连续非对话帧数，避免界面切换瞬间单帧误判为已结束。
    /// </summary>
    private const int EndConfirmFrames = 3;

    /// <inheritdoc />
    public string Name => "auto_dialogue";

    /// <inheritdoc />
    public string Description => "在对话界面驱动自动剧情（跳过对话、选择选项、关闭弹出页）直到对话结束；参数 seconds 为最长持续秒数（1~120，默认 30）。结果码：ended / timeout / not_in_dialogue。";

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

        // seconds 由代码截断到 1~60
        var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        AutoSkipTrigger? trigger = null;

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 前置检查：必须处于对话界面
            using (var initial = runtime.CaptureToRectArea())
            {
                if (!Bv.IsInTalkUi(initial))
                {
                    return new SmartToolResult(false, "not_in_dialogue", "当前不在对话界面");
                }
            }

            // 2. 复用全局自动剧情配置与 LLM 选项辅助构建嵌入式触发器；
            //    关闭与本任务无关的“每日委托奖励领取/探索派遣”分支，避免对话中误触领奖或派遣界面
            var autoSkipConfig = config.AutoSkipConfig;
            trigger = new AutoSkipTrigger(runtime, config, BuildAutoSkipConfig(autoSkipConfig));
            // 该实例由本技能自行驱动，不经过调度器，需要手动进入启用状态
            trigger.OnEnabled(null);

            // 3. 循环捕获帧并驱动自动剧情，直到连续多帧离开对话界面（结束）或超时
            var stopwatch = Stopwatch.StartNew();
            var nonTalkFrames = 0;
            while (stopwatch.Elapsed.TotalSeconds < seconds)
            {
                ct.ThrowIfCancellationRequested();
                using var content = new CaptureContent(runtime.CaptureToRectArea());
                if (!Bv.IsInTalkUi(content.CaptureRectArea))
                {
                    // 界面切换瞬间可能单帧识别不到对话，连续若干帧确认后才判定结束
                    nonTalkFrames++;
                    if (nonTalkFrames >= EndConfirmFrames)
                    {
                        return new SmartToolResult(true, "ended", $"对话已结束（用时 {stopwatch.Elapsed.TotalSeconds:0.#} 秒）");
                    }

                    await runtime.Delay(FrameIntervalMs, ct);
                    continue;
                }

                nonTalkFrames = 0;
                trigger.OnCapture(content);
                await runtime.Delay(FrameIntervalMs, ct);
            }

            return new SmartToolResult(false, "timeout", $"对话在 {seconds} 秒内未结束");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：auto_dialogue 执行失败");
            return new SmartToolResult(false, "exception", $"自动对话异常：{e.Message}");
        }
        finally
        {
            // 无论成功、超时还是异常/取消都关闭触发器，释放其占用的资源与后台等待
            trigger?.OnDisabled();
            (trigger as IDisposable)?.Dispose();
        }
    }

    /// <summary>
    /// 基于全局自动剧情配置构建嵌入式触发器配置：复制用户选项安全/优先设置并强制加载内置关键词，
    /// 保留“对话选项命中原作安全关键词不自动选择”的边界；同时关闭每日委托奖励与探索派遣分支避免误触。
    /// </summary>
    /// <param name="autoSkipConfig">全局自动剧情配置。</param>
    /// <returns>嵌入式触发器使用的配置副本。</returns>
    internal static AutoSkipConfig BuildAutoSkipConfig(AutoSkipConfig autoSkipConfig)
    {
        ArgumentNullException.ThrowIfNull(autoSkipConfig);
        return new AutoSkipConfig
        {
            Enabled = true,
            QuicklySkipConversationsEnabled = autoSkipConfig.QuicklySkipConversationsEnabled,
            ClosePopupPagedEnabled = autoSkipConfig.ClosePopupPagedEnabled,
            ClickChatOption = autoSkipConfig.ClickChatOption,
            LlmAssistEnabled = autoSkipConfig.LlmAssistEnabled,
            LlmAssistModelName = autoSkipConfig.LlmAssistModelName,
            LlmAssistStuckSeconds = autoSkipConfig.LlmAssistStuckSeconds,
            LlmAssistTimeoutSeconds = autoSkipConfig.LlmAssistTimeoutSeconds,
            LlmAssistExtraPrompt = autoSkipConfig.LlmAssistExtraPrompt,
            // 复制用户选项安全/优先设置，并显式要求加载内置暂停/优先/安全关键词文件
            SkipBuiltInClickOptions = autoSkipConfig.SkipBuiltInClickOptions,
            CustomPriorityOptionsEnabled = autoSkipConfig.CustomPriorityOptionsEnabled,
            CustomPriorityOptions = autoSkipConfig.CustomPriorityOptions,
            LoadBuiltInKeywords = true,
            AutoGetDailyRewardsEnabled = false,
            AutoReExploreEnabled = false
        };
    }
}
