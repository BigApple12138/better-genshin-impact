using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// interact：截屏检测主界面的 F 交互提示并按下交互键。
/// </summary>
public sealed class InteractSkill : ISmartSkill
{
    /// <summary>
    /// 按下交互键后等待游戏响应的延时（毫秒）。
    /// </summary>
    private const int AfterPressDelayMs = 300;

    /// <inheritdoc />
    public string Name => "interact";

    /// <inheritdoc />
    public string Description => "截屏检测主界面 F 交互提示并按下交互键；无参数。结果码：ok / no_prompt。";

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

            // 1. 截取当前帧并检测 F 交互提示，找到即按下交互键
            using var ra = runtime.CaptureToRectArea();
            if (!Bv.FindFAndPress(ra))
            {
                return new SmartToolResult(false, "no_prompt", "未检测到 F 交互提示");
            }

            // 2. 按键后等待游戏响应与画面刷新
            await runtime.Delay(AfterPressDelayMs, ct);
            TaskControl.Logger.LogInformation("智能委托：已按下 F 交互键");
            return new SmartToolResult(true, "ok", "已按下 F 交互键");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：interact 执行失败");
            return new SmartToolResult(false, "exception", $"交互异常：{e.Message}");
        }
    }
}
