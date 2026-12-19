using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// return_main_ui：安全关闭大地图、冒险之证、弹窗等可关闭界面并返回大世界主界面。
/// 若当前处于对话界面则拒绝按 ESC 以免打断对话，交由 auto_dialogue 处理。
/// </summary>
public sealed class ReturnMainUiSkill : ISmartSkill
{
    /// <inheritdoc />
    public string Name => "return_main_ui";

    /// <inheritdoc />
    public string Description => "安全关闭大地图、弹窗、菜单等界面并返回主界面；对话界面下不会按 ESC。无参数。结果码：ok / in_talk_ui / failed。";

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

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 先检查当前界面：已在主界面直接成功；在对话界面禁止按 ESC 以免中断剧情
            using (var initial = runtime.CaptureToRectArea())
            {
                if (Bv.IsInMainUi(initial))
                {
                    return new SmartToolResult(true, "ok", "当前已处于主界面");
                }

                if (Bv.IsInTalkUi(initial))
                {
                    return new SmartToolResult(false, "in_talk_ui", "当前处于对话界面，未按 ESC；请改用 auto_dialogue 推进对话");
                }
            }

            // 2. 复用内置 ReturnMainUiTask 尝试退出当前界面
            await new ReturnMainUiTask(runtime).Start(ct).ConfigureAwait(false);

            // 3. 复核是否已回到主界面
            using var after = runtime.CaptureToRectArea();
            if (Bv.IsInMainUi(after))
            {
                return new SmartToolResult(true, "ok", "已关闭界面并返回主界面");
            }

            if (Bv.IsInTalkUi(after))
            {
                return new SmartToolResult(false, "in_talk_ui", "关闭界面后进入了对话界面，请改用 auto_dialogue");
            }

            return new SmartToolResult(false, "failed", "尝试返回主界面后仍未识别到主界面");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：return_main_ui 执行失败");
            return new SmartToolResult(false, "exception", $"返回主界面异常：{e.Message}");
        }
    }
}
