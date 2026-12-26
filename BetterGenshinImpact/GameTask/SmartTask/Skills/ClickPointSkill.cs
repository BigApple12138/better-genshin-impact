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
/// click_point：按 0~1000 归一化坐标点击当前游戏画面中的指定位置（借鉴 Freefall 的视觉点击能力），
/// 作为高层技能无法覆盖的大地图按钮、重合传送点选项、弹窗关闭与特殊界面交互的通用逃生舱。
/// </summary>
public sealed class ClickPointSkill : ISmartSkill
{
    /// <summary>
    /// 归一化坐标上限（0~1000 网格）。
    /// </summary>
    private const int GridMax = 1000;

    /// <summary>
    /// 双击两次点击之间的间隔（毫秒）。
    /// </summary>
    private const int DoubleClickIntervalMs = 120;

    /// <summary>
    /// 点击后等待游戏界面响应的延时（毫秒）。
    /// </summary>
    private const int AfterClickDelayMs = 350;

    /// <inheritdoc />
    public string Name => "click_point";

    /// <inheritdoc />
    public string Description => "按 0~1000 归一化坐标点击画面上的按钮或元素（左上 0,0，右下 1000,1000）；参数 x（必填 0~1000）、y（必填 0~1000）、double_click（可选布尔）。结果码：ok / invalid_args。";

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

            // 1. 解析并校验归一化坐标（必须显式给出 x 和 y）
            var x = SmartArgumentReader.Int(args, "x", 0, GridMax, -1);
            var y = SmartArgumentReader.Int(args, "y", 0, GridMax, -1);
            if (x < 0 || y < 0)
            {
                return new SmartToolResult(false, "invalid_args", "缺少有效的归一化坐标 x/y（范围 0~1000）");
            }

            var doubleClick = SmartArgumentReader.Bool(args, "double_click", false);

            // 2. 将 0~1000 网格坐标映射到当前游戏截图的像素坐标并点击
            using var ra = runtime.CaptureToRectArea();

            // 2.1 安全门控：3D 主界面左键只会普通攻击/交互，绝不用于“点地面走路”，避免误攻击、误交互或误点世界机关
            if (GameObserver.IsPlayableMainUi(ra))
            {
                return new SmartToolResult(false, "not_allowed_3d",
                    "当前处于 3D 主界面，禁止使用 click_point 点击移动/攻击；请改用 move_character 或 walk_toward_objective 走路，click_point 仅限 2D 菜单、弹窗与对话选项。");
            }

            var (px, py) = MapNormalizedToPixel(x, y, ra.Width, ra.Height);
            var target = ra.Derive(px, py);
            target.Click();
            if (doubleClick)
            {
                await runtime.Delay(DoubleClickIntervalMs, ct).ConfigureAwait(false);
                target.Click();
            }

            // 3. 等待游戏响应，避免后续识图读到点击前的旧帧
            await runtime.Delay(AfterClickDelayMs, ct).ConfigureAwait(false);

            var actionLabel = doubleClick ? "双击" : "点击";
            TaskControl.Logger.LogInformation("智能委托：click_point {Action}归一化坐标 ({X}, {Y}) → 像素 ({Px}, {Py})",
                actionLabel, x, y, px, py);
            return new SmartToolResult(true, "ok", $"已{actionLabel}坐标 ({x}, {y})");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：click_point 执行失败");
            return new SmartToolResult(false, "exception", $"点击坐标异常：{e.Message}");
        }
    }

    /// <summary>
    /// 将 0~1000 归一化坐标映射到画面像素坐标，并钳制在有效像素边界内。
    /// </summary>
    /// <param name="normX">归一化横坐标（0~1000）。</param>
    /// <param name="normY">归一化纵坐标（0~1000）。</param>
    /// <param name="frameWidth">画面像素宽度。</param>
    /// <param name="frameHeight">画面像素高度。</param>
    /// <returns>画面内的像素坐标 (X, Y)。</returns>
    public static (int X, int Y) MapNormalizedToPixel(int normX, int normY, int frameWidth, int frameHeight)
    {
        var clampedX = Math.Clamp(normX, 0, GridMax);
        var clampedY = Math.Clamp(normY, 0, GridMax);
        var maxPxX = Math.Max(0, frameWidth - 1);
        var maxPxY = Math.Max(0, frameHeight - 1);

        var px = (int)Math.Round(clampedX / (double)GridMax * maxPxX);
        var py = (int)Math.Round(clampedY / (double)GridMax * maxPxY);
        return (Math.Clamp(px, 0, maxPxX), Math.Clamp(py, 0, maxPxY));
    }
}
