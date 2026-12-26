using System;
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

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// scroll：将鼠标移动到指定 0~1000 归一化坐标后滚动鼠标滚轮，用于翻动列表、活动页、背包或对话选项。
/// </summary>
public sealed class ScrollSkill : ISmartSkill
{
    /// <summary>
    /// 归一化坐标上限（0~1000 网格）。
    /// </summary>
    private const int GridMax = 1000;

    /// <summary>
    /// 单次允许的最大滚动格数（绝对值）。
    /// </summary>
    private const int MaxAbsClicks = 20;

    /// <summary>
    /// 每格滚轮之间的平滑间隔（毫秒）。
    /// </summary>
    private const int StepIntervalMs = 55;

    /// <summary>
    /// 滚动结束后的界面稳定等待（毫秒）。
    /// </summary>
    private const int AfterScrollDelayMs = 300;

    /// <inheritdoc />
    public string Name => "scroll";

    /// <inheritdoc />
    public string Description => "将鼠标移到归一化坐标 (x, y)（默认 500,500）后垂直滚动滚轮；参数 delta（必填，-20~20，负数向下滚动，正数向上滚动）。结果码：ok / invalid_args。";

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

            var delta = SmartArgumentReader.Int(args, "delta", -MaxAbsClicks, MaxAbsClicks, 0);
            if (delta == 0)
            {
                return new SmartToolResult(false, "invalid_args", "scroll 缺少非零参数 delta（负数向下滚，正数向上滚）");
            }

            var x = SmartArgumentReader.Int(args, "x", 0, GridMax, 500);
            var y = SmartArgumentReader.Int(args, "y", 0, GridMax, 500);

            using (var ra = runtime.CaptureToRectArea())
            {
                // 安全门控：3D 主界面滚轮会缩放镜头，scroll 仅用于菜单、列表与大地图界面
                if (GameObserver.IsPlayableMainUi(ra))
                {
                    return new SmartToolResult(false, "not_allowed_3d",
                        "当前处于 3D 主界面，禁止使用 scroll 缩放镜头；仅允许在菜单、大地图或列表中滚动。");
                }

                var (px, py) = ClickPointSkill.MapNormalizedToPixel(x, y, ra.Width, ra.Height);
                ra.Derive(px, py).Move();
            }

            await runtime.Delay(80, ct).ConfigureAwait(false);

            var step = Math.Sign(delta);
            var count = Math.Abs(delta);
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                InputHub.Foreground.Mouse.VerticalScroll(step);
                if (i + 1 < count)
                {
                    await runtime.Delay(StepIntervalMs, ct).ConfigureAwait(false);
                }
            }

            await runtime.Delay(AfterScrollDelayMs, ct).ConfigureAwait(false);

            var dir = delta < 0 ? "向下" : "向上";
            TaskControl.Logger.LogInformation("智能 Agent：scroll 在 ({X}, {Y}) {Dir}滚动 {Count} 格", x, y, dir, count);
            return new SmartToolResult(true, "ok", $"已在 ({x}, {y}) {dir}滚动 {count} 格");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能 Agent：scroll 执行失败");
            return new SmartToolResult(false, "exception", $"滚轮滚动异常：{e.Message}");
        }
    }
}
