using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.QuickTeleport.Assets;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// teleport_near_objective：打开任务菜单与地图，使用离任务点最近的传送点传送到当前追踪目标附近。
/// 点击传送点图标后主动识别并点击右侧「传送」确认按钮（兼容重合点选择列表），失败时自动关闭大地图避免卡界面。
/// </summary>
public sealed class TeleportNearObjectiveSkill : ISmartSkill
{
    /// <summary>
    /// 按 J 打开任务菜单后等待界面稳定的延时（毫秒）。
    /// </summary>
    private const int QuestMenuOpenDelayMs = 800;

    /// <summary>
    /// 双击“切换追踪”按钮两次点击之间的间隔（毫秒）。
    /// </summary>
    private const int TrackButtonClickIntervalMs = 300;

    /// <summary>
    /// 第二次点击后等待地图以任务点居中并渲染完成的延时（毫秒）。
    /// </summary>
    private const int MapReadyDelayMs = 1500;

    /// <summary>
    /// 点击大地图上的传送点图标后等待右侧信息栏或重合列表弹出的延时（毫秒）。
    /// </summary>
    private const int WaypointPanelDelayMs = 500;

    /// <summary>
    /// 点击传送确认按钮后等待传送动画开始的延时（毫秒）。
    /// </summary>
    private const int TeleportCompleteDelayMs = 2000;

    /// <summary>
    /// 传送后等待进入主界面的最大时长（毫秒）。
    /// </summary>
    private const int MainUiWaitTimeoutMs = 10000;

    /// <summary>
    /// 等待主界面期间每次轮询的间隔（毫秒）。
    /// </summary>
    private const int MainUiPollIntervalMs = 250;

    /// <inheritdoc />
    public string Name => "teleport_near_objective";

    /// <inheritdoc />
    public string Description => "打开任务菜单与大地图，点击离任务点最近的传送点并点击右侧传送按钮传送到当前追踪目标附近；无参数。结果码：ok / no_objective / teleport_failed。";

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

        var enteredMapOrMenu = false;
        var teleported = false;
        var normalEnded = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var tracker = new TrackerReader();

            // 1. 前置检查：需要处于主界面且当前有追踪目标
            using (var initial = runtime.CaptureToRectArea())
            {
                if (!Bv.IsInMainUi(initial))
                {
                    return new SmartToolResult(false, "teleport_failed", "当前不在主界面，无法打开任务菜单");
                }

                if (tracker.Read(initial) == null)
                {
                    return new SmartToolResult(false, "no_objective", "当前没有追踪中的委托目标");
                }
            }

            // 2. 按 J 打开任务菜单，双击右下角“切换追踪”按钮让地图以任务点为中心（按分辨率缩放坐标）
            InputHub.Foreground.SimulateAction(GIActions.OpenQuestMenu);
            enteredMapOrMenu = true;
            await runtime.Delay(QuestMenuOpenDelayMs, ct);
            using (var questCapture = runtime.CaptureToRectArea())
            {
                var scale = questCapture.GetAssetScale();
                var offsetX = (int)Math.Round(250 * scale);
                var offsetY = (int)Math.Round(60 * scale);
                var trackButton = questCapture.Derive(
                    Math.Max(0, questCapture.Width - offsetX),
                    Math.Max(0, questCapture.Height - offsetY));
                trackButton.Click();
                await runtime.Delay(TrackButtonClickIntervalMs, ct);
                trackButton.Click();
            }

            await runtime.Delay(MapReadyDelayMs, ct);

            // 3. 截屏匹配全部传送点图标，选离画面中心最近的图标点击
            using (var mapCapture = runtime.CaptureToRectArea())
            {
                var icons = MatchTemplateHelper.MatchMultiPicForOnePic(
                    mapCapture.CacheGreyMat,
                    QuickTeleportAssets.Get(mapCapture).MapChooseIconGreyMatList);
                var nearest = SelectNearestIcon(icons, mapCapture.Width, mapCapture.Height);
                if (nearest == null)
                {
                    return new SmartToolResult(false, "teleport_failed", "地图上未找到可用的传送点图标");
                }

                mapCapture.Derive(nearest.Value).Click();
            }

            // 4. 等待右侧面板或重合选项列表弹出，主动点击「传送」确认按钮（不再依赖快速传送触发器）
            await runtime.Delay(WaypointPanelDelayMs, ct);
            await TryConfirmTeleportPanelAsync(runtime, ct);
            await runtime.Delay(TeleportCompleteDelayMs, ct);

            // 5. 传送后仍停留在大地图界面视为传送失败
            using (var afterTeleport = runtime.CaptureToRectArea())
            {
                if (Bv.IsInBigMapUi(afterTeleport))
                {
                    return new SmartToolResult(false, "teleport_failed", "点击传送点后仍在大地图界面，传送失败");
                }
            }

            // 6. 等待传送完成进入主界面（最多 10 秒）
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < MainUiWaitTimeoutMs)
            {
                ct.ThrowIfCancellationRequested();
                using (var current = runtime.CaptureToRectArea())
                {
                    if (Bv.IsInMainUi(current))
                    {
                        teleported = true;
                        TaskControl.Logger.LogInformation("智能委托：已传送到追踪目标附近");
                        return new SmartToolResult(true, "ok", "已传送到追踪目标附近的传送点");
                    }
                }

                await runtime.Delay(MainUiPollIntervalMs, ct);
            }

            return new SmartToolResult(false, "teleport_failed", "传送后等待进入主界面超时（10 秒）");
        }
        catch (NormalEndException)
        {
            normalEnded = true;
            throw;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：teleport_near_objective 执行失败");
            return new SmartToolResult(false, "exception", $"传送异常：{e.Message}");
        }
        finally
        {
            // 无论失败或异常，只要打开过任务菜单/大地图且未传送成功（且运行环境未停止），都尽量退出回主界面，避免卡在大地图
            if (enteredMapOrMenu && !teleported && !normalEnded && !ct.IsCancellationRequested)
            {
                try
                {
                    bool needReturn;
                    using (var capture = runtime.CaptureToRectArea())
                    {
                        needReturn = !Bv.IsInMainUi(capture) && !Bv.IsInTalkUi(capture);
                    }

                    if (needReturn)
                    {
                        await new ReturnMainUiTask(runtime).Start(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
                {
                    TaskControl.Logger.LogWarning(e, "智能委托：传送失败后关闭大地图异常");
                }
            }
        }
    }

    /// <summary>
    /// 点击大地图传送点后，尝试点击右侧「传送」按钮；若弹出重合点选择列表，先点选第一个传送点选项再点击「传送」。
    /// </summary>
    /// <param name="runtime">运行环境。</param>
    /// <param name="ct">取消令牌。</param>
    private static async Task TryConfirmTeleportPanelAsync(GameRuntime runtime, CancellationToken ct)
    {
        // a. 直接寻找右侧「传送」按钮
        using (var panelCapture = runtime.CaptureToRectArea())
        {
            if (!Bv.IsInBigMapUi(panelCapture))
            {
                // 已经触发快速传送进入加载，无需再点
                return;
            }

            if (TryClickTeleportButton(panelCapture))
            {
                return;
            }

            // b. 未直接看到「传送」按钮时，检查是否弹出了重合点选项列表
            var assets = QuickTeleportAssets.Get(panelCapture);
            var roi = assets.MapChooseIconRoi.Intersect(new Rect(0, 0, panelCapture.Width, panelCapture.Height));
            if (roi.Width > 0 && roi.Height > 0)
            {
                using var roiMat = new Mat(panelCapture.CacheGreyMat, roi);
                var options = MatchTemplateHelper.MatchMultiPicForOnePic(roiMat, assets.MapChooseIconGreyMatList, 0.75);
                if (options.Count > 0)
                {
                    var first = options[0];
                    var clickRect = new Rect(roi.X + first.X, roi.Y + first.Y, first.Width, first.Height);
                    panelCapture.Derive(clickRect).Click();
                }
            }
        }

        // c. 点击重合点选项后等待右侧面板展开，再点击「传送」按钮
        await runtime.Delay(WaypointPanelDelayMs, ct).ConfigureAwait(false);
        using var confirmCapture = runtime.CaptureToRectArea();
        if (Bv.IsInBigMapUi(confirmCapture))
        {
            TryClickTeleportButton(confirmCapture);
        }
    }

    /// <summary>
    /// 在大地图截图中识别并点击「传送」按钮。
    /// </summary>
    /// <param name="capture">大地图截图。</param>
    /// <returns>找到并点击返回 true，否则返回 false。</returns>
    private static bool TryClickTeleportButton(ImageRegion capture)
    {
        using var btn = capture.Find(RecognitionAssets.Get("QuickTeleport", "TeleportButton", capture));
        if (btn.IsEmpty())
        {
            return false;
        }

        btn.Click();
        return true;
    }

    /// <summary>
    /// 从匹配到的传送点图标中选出中心离画面中心最近的一个。
    /// </summary>
    /// <param name="icons">传送点图标矩形列表。</param>
    /// <param name="frameWidth">截图宽度。</param>
    /// <param name="frameHeight">截图高度。</param>
    /// <returns>最近的图标矩形；列表为空时返回 null。</returns>
    public static Rect? SelectNearestIcon(IReadOnlyList<Rect> icons, int frameWidth, int frameHeight)
    {
        ArgumentNullException.ThrowIfNull(icons);
        if (icons.Count == 0)
        {
            return null;
        }

        var centerX = frameWidth / 2.0;
        var centerY = frameHeight / 2.0;
        var minDistanceSquared = double.MaxValue;
        Rect? nearest = null;

        // 使用图标中心到画面中心的欧氏距离平方比较，避免开方
        foreach (var icon in icons)
        {
            var dx = icon.X + icon.Width / 2.0 - centerX;
            var dy = icon.Y + icon.Height / 2.0 - centerY;
            var distanceSquared = dx * dx + dy * dy;
            if (distanceSquared < minDistanceSquared)
            {
                minDistanceSquared = distanceSquared;
                nearest = icon;
            }
        }

        return nearest;
    }
}
