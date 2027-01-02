using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// press_key：按白名单发送单个安全游戏按键（支持短按或限时按住），
/// 用于处理跳跃/攀爬脱困、特殊快捷键交互（T/F/V/Space）、开关地图/任务菜单或关闭弹窗。
/// </summary>
public sealed class PressKeySkill : ISmartSkill
{
    /// <summary>
    /// 允许按住按键的最大时长（毫秒）。
    /// </summary>
    private const int MaxHoldMs = 2000;

    /// <summary>
    /// 按键结束后等待游戏响应的延时（毫秒）。
    /// </summary>
    private const int AfterKeyDelayMs = 250;

    /// <summary>
    /// 允许触发的安全按键白名单（忽略大小写），屏蔽商城、祈愿、退出程序等危险热键。
    /// </summary>
    private static readonly Dictionary<string, User32.VK> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["escape"] = User32.VK.VK_ESCAPE,
        ["esc"] = User32.VK.VK_ESCAPE,
        ["f"] = User32.VK.VK_F,
        ["space"] = User32.VK.VK_SPACE,
        ["v"] = User32.VK.VK_V,
        ["m"] = User32.VK.VK_M,
        ["j"] = User32.VK.VK_J,
        ["t"] = User32.VK.VK_T,
        ["e"] = User32.VK.VK_E,
        ["q"] = User32.VK.VK_Q,
        ["w"] = User32.VK.VK_W,
        ["a"] = User32.VK.VK_A,
        ["s"] = User32.VK.VK_S,
        ["d"] = User32.VK.VK_D,
        ["shift"] = User32.VK.VK_LSHIFT,
        ["enter"] = User32.VK.VK_RETURN,
        ["return"] = User32.VK.VK_RETURN,
        ["p"] = User32.VK.VK_P,
        ["x"] = User32.VK.VK_X,
        ["1"] = User32.VK.VK_1,
        ["2"] = User32.VK.VK_2,
        ["3"] = User32.VK.VK_3,
        ["4"] = User32.VK.VK_4
    };

    /// <inheritdoc />
    public string Name => "press_key";

    /// <inheritdoc />
    public string Description => "发送白名单内的游戏按键（Escape/F/Space/V/M/J/T/E/Q/W/A/S/D/Shift/Enter/P/X/1/2/3/4，P 为中断进行中的限时挑战，X 为攀爬松手脱离，1~4 为切换对应槽位角色）；参数 key（必填）、hold_ms（可选 0~2000，默认 0 表示点按）。结果码：ok / invalid_key / blocked_in_dialogue。";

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

            // 1. 解析并校验按键白名单
            var keyName = SmartArgumentReader.String(args, "key");
            if (!TryResolveKey(keyName, out var vk))
            {
                TaskControl.Logger.LogWarning("press_key 拒绝非白名单按键：{Key}", keyName);
                return new SmartToolResult(false, "invalid_key", $"不支持或不在白名单内的按键：{keyName}");
            }

            var holdMs = SmartArgumentReader.Int(args, "hold_ms", 0, MaxHoldMs, 0);

            // 1.5 对话界面安全门控：F/Enter/Space 在对话中会确认或推进选项，容易误选；对话推进应统一交给 auto_dialogue
            if (vk is User32.VK.VK_F or User32.VK.VK_RETURN or User32.VK.VK_SPACE or User32.VK.VK_X
                or User32.VK.VK_1 or User32.VK.VK_2 or User32.VK.VK_3 or User32.VK.VK_4)
            {
                using var talkCheck = runtime.CaptureToRectArea();
                if (Bv.IsInTalkUi(talkCheck))
                {
                    return new SmartToolResult(false, "blocked_in_dialogue",
                        $"当前处于对话界面，禁止按 {keyName}（可能误确认/推进选项）；请改用 auto_dialogue 推进对话。");
                }
            }

            // 2. 执行点按或限时按住（finally 中强制松键避免卡键）
            if (holdMs > 0)
            {
                InputHub.Foreground.Keyboard.KeyDown(vk);
                try
                {
                    await runtime.Delay(holdMs, ct).ConfigureAwait(false);
                }
                finally
                {
                    InputHub.Foreground.Keyboard.KeyUp(vk);
                }
            }
            else
            {
                InputHub.Foreground.Keyboard.KeyPress(vk);
            }

            // 3. 等待游戏响应，确保下一帧截图已反映按键效果
            await runtime.Delay(AfterKeyDelayMs, ct).ConfigureAwait(false);

            var desc = holdMs > 0 ? $"按住 {keyName} {holdMs}ms" : $"按下 {keyName}";
            TaskControl.Logger.LogInformation("智能委托：press_key {Desc}", desc);
            return new SmartToolResult(true, "ok", $"已{desc}");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：press_key 执行失败");
            return new SmartToolResult(false, "exception", $"按键异常：{e.Message}");
        }
    }

    /// <summary>
    /// 解析按键名称到虚拟键码；仅白名单内的安全按键返回 true。
    /// </summary>
    /// <param name="keyName">按键名称（忽略大小写）。</param>
    /// <param name="vk">解析出的虚拟键码。</param>
    /// <returns>命中白名单返回 true，否则返回 false。</returns>
    public static bool TryResolveKey(string? keyName, out User32.VK vk)
    {
        if (string.IsNullOrWhiteSpace(keyName))
        {
            vk = default;
            return false;
        }

        return AllowedKeys.TryGetValue(keyName.Trim(), out vk);
    }
}
