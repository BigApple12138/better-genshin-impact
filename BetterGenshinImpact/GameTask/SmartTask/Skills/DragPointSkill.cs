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
/// drag_point：按 0~1000 归一化坐标从起点平滑按住左键拖拽到终点，用于拖动滚动条、大地图或长列表。
/// </summary>
public sealed class DragPointSkill : ISmartSkill
{
    /// <summary>
    /// 归一化坐标上限（0~1000 网格）。
    /// </summary>
    private const int GridMax = 1000;

    /// <summary>
    /// 拖拽插值步数。
    /// </summary>
    private const int DragSteps = 10;

    /// <summary>
    /// 每步移动间隔（毫秒）。
    /// </summary>
    private const int StepDelayMs = 25;

    /// <summary>
    /// 拖拽结束后等待界面稳定的延时（毫秒）。
    /// </summary>
    private const int AfterDragDelayMs = 300;

    /// <inheritdoc />
    public string Name => "drag_point";

    /// <inheritdoc />
    public string Description => "按 0~1000 归一化坐标从 (from_x, from_y) 平滑拖拽到 (to_x, to_y)，用于拖动地图、滚动条或列表；参数 from_x/from_y/to_x/to_y（必填 0~1000）。结果码：ok / invalid_args。";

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

            var fromX = SmartArgumentReader.Int(args, "from_x", 0, GridMax, -1);
            var fromY = SmartArgumentReader.Int(args, "from_y", 0, GridMax, -1);
            var toX = SmartArgumentReader.Int(args, "to_x", 0, GridMax, -1);
            var toY = SmartArgumentReader.Int(args, "to_y", 0, GridMax, -1);
            if (fromX < 0 || fromY < 0 || toX < 0 || toY < 0)
            {
                return new SmartToolResult(false, "invalid_args", "drag_point 缺少有效的归一化坐标 from_x/from_y/to_x/to_y（范围 0~1000）");
            }

            using var ra = runtime.CaptureToRectArea();

            // 安全门控：3D 主界面按住左键拖拽会触发蓄力/重击或转视角，drag_point 仅用于菜单、地图与列表拖动
            if (GameObserver.IsPlayableMainUi(ra))
            {
                return new SmartToolResult(false, "not_allowed_3d",
                    "当前处于 3D 主界面，禁止使用 drag_point 拖拽（会触发蓄力攻击/转视角）；仅允许在菜单、大地图或列表中拖拽。");
            }

            var (startPxX, startPxY) = ClickPointSkill.MapNormalizedToPixel(fromX, fromY, ra.Width, ra.Height);
            var (endPxX, endPxY) = ClickPointSkill.MapNormalizedToPixel(toX, toY, ra.Width, ra.Height);

            ra.Derive(startPxX, startPxY).Move();
            await runtime.Delay(60, ct).ConfigureAwait(false);

            InputHub.Foreground.Mouse.LeftButtonDown();
            try
            {
                await runtime.Delay(60, ct).ConfigureAwait(false);
                for (var i = 1; i <= DragSteps; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var ratio = i / (double)DragSteps;
                    var curX = (int)Math.Round(startPxX + (endPxX - startPxX) * ratio);
                    var curY = (int)Math.Round(startPxY + (endPxY - startPxY) * ratio);
                    ra.Derive(curX, curY).Move();
                    await runtime.Delay(StepDelayMs, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                // 无论正常完成还是取消异常都必须释放左键，避免鼠标卡在按下状态
                InputHub.Foreground.Mouse.LeftButtonUp();
            }

            await runtime.Delay(AfterDragDelayMs, ct).ConfigureAwait(false);

            TaskControl.Logger.LogInformation("智能 Agent：drag_point ({FromX}, {FromY}) → ({ToX}, {ToY})",
                fromX, fromY, toX, toY);
            return new SmartToolResult(true, "ok", $"已从 ({fromX}, {fromY}) 拖拽到 ({toX}, {toY})");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能 Agent：drag_point 执行失败");
            return new SmartToolResult(false, "exception", $"拖拽异常：{e.Message}");
        }
    }
}
