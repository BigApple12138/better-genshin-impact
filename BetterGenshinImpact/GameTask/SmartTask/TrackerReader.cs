using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 小地图下方任务追踪区域的确定性读取器：OCR 追踪文本与距离，并定位蓝色追踪标记。
/// </summary>
public sealed class TrackerReader
{
    /// <summary>
    /// 距离匹配正则：数字（可带小数）+ 可选空白 + 单位 m（忽略大小写）。
    /// </summary>
    private static readonly Regex DistancePattern = new(@"(\d+(?:\.\d+)?)\s*m", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 追踪进度匹配正则：形如 “3/8” 的“已完成/总数”。
    /// </summary>
    private static readonly Regex ProgressPattern = new(@"(\d{1,3})\s*/\s*(\d{1,3})", RegexOptions.Compiled);

    /// <summary>
    /// 标记下方 3D 距离 OCR 的最小重读间隔（毫秒）：同一位置附近最多约 2 次/秒，避免后台 OCR 环负载翻倍。
    /// </summary>
    private const double MarkerDistanceReadIntervalMs = 450;

    /// <summary>
    /// 标记中心移动超过该比例（相对画面宽度）时立即重读距离，避免快速移动目标使用过期距离。
    /// </summary>
    private const double MarkerDistanceMoveToleranceRatio = 0.06;

    /// <summary>
    /// 最近一次标记距离 OCR 的时间（UTC）。
    /// </summary>
    private DateTime _lastMarkerDistanceReadUtc = DateTime.MinValue;

    /// <summary>
    /// 最近一次执行标记距离 OCR 时标记所在的像素坐标。
    /// </summary>
    private Point _lastMarkerDistancePoint;

    /// <summary>
    /// 最近一次执行标记距离 OCR 时对应的左侧追踪栏文本（任务阶段切换时立即失效缓存）。
    /// </summary>
    private string _lastMarkerDistanceTrackerText = string.Empty;

    /// <summary>
    /// 最近一次标记距离 OCR 的解析结果（可能是 null）。
    /// </summary>
    private double? _lastMarkerDistance;

    /// <summary>
    /// 追踪区域宽度（1080P 坐标）。
    /// </summary>
    private const double TrackerAreaWidth = 300;

    /// <summary>
    /// 追踪区域高度（1080P 坐标）。
    /// </summary>
    private const double TrackerAreaHeight = 100;

    /// <summary>
    /// 追踪区域顶边相对派蒙菜单左上角的纵向偏移（1080P 坐标）。
    /// 来源：旧版自动追踪 <c>AutoTrackTask.OcrMissionTextRaList</c> 的 <c>paimonMenuRa.Y - 15 + 210</c>（约 +195px）。
    /// </summary>
    private const double TrackerAreaOffsetY = 195;

    /// <summary>
    /// 未识别到派蒙菜单时兜底区域的左边距占整帧宽度比例。
    /// </summary>
    private const double FallbackLeftRatio = 0.02;

    /// <summary>
    /// 未识别到派蒙菜单时兜底区域的上边距占整帧高度比例。
    /// </summary>
    private const double FallbackTopRatio = 0.25;

    /// <summary>
    /// 未识别到派蒙菜单时兜底区域的宽度占整帧宽度比例。
    /// </summary>
    private const double FallbackWidthRatio = 0.3;

    /// <summary>
    /// 未识别到派蒙菜单时兜底区域的高度占整帧高度比例。
    /// </summary>
    private const double FallbackHeightRatio = 0.3;

    /// <summary>
    /// 从追踪文本中解析距离（米）。文本中存在多个“数字+m”时按出现顺序取首个匹配。
    /// </summary>
    /// <param name="text">OCR 合并后的追踪文本。</param>
    /// <returns>距离（米）；未识别或无法解析时返回 null。</returns>
    public static double? ParseDistance(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        // 只取首个匹配：日志/追踪文本里任务距离通常排在最上方，避免把后续其他数字误当距离
        var match = DistancePattern.Match(text);
        if (!match.Success)
        {
            return null;
        }

        return double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var meters)
            ? meters
            : null;
    }

    /// <summary>
    /// 从追踪文本中解析目标进度（如“消灭所有魔物 3/8”）。只取首个“数字/数字”，总数为 0 视为无效。
    /// </summary>
    /// <param name="text">OCR 合并后的追踪文本。</param>
    /// <returns>（已完成, 总数）；未识别到进度时返回 null。</returns>
    public static (int Current, int Total)? ParseProgress(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var match = ProgressPattern.Match(text);
        if (!match.Success
            || !int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var current)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total)
            || total <= 0)
        {
            return null;
        }

        return (current, total);
    }

    /// <summary>
    /// 判断追踪器当前是否是“战斗类目标且进度未满”（如 7/8），用于战斗是否真正打完的实时判定。
    /// </summary>
    /// <param name="tracker">追踪观察结果。</param>
    /// <returns>战斗类目标且 已完成 &lt; 总数 时为 true。</returns>
    public static bool IsCombatProgressIncomplete(TrackerObservation? tracker)
    {
        if (tracker == null
            || CommissionIntentClassifier.Classify(tracker.Text) != CommissionIntent.Combat
            || ParseProgress(tracker.Text) is not { } progress)
        {
            return false;
        }

        return progress.Current < progress.Total;
    }

    /// <summary>
    /// 判断追踪栏当前是否处于“进行中的挑战”状态（如“摧毁史莱姆气球 / P 中断挑战”），
    /// 此类状态通常没有 <c>x/y</c> 进度与距离，但出现“中断挑战”即表示挑战尚未结束。
    /// </summary>
    /// <param name="text">追踪栏 OCR 文本。</param>
    /// <returns>包含“中断挑战”时返回 true。</returns>
    public static bool IsChallengeActive(string? text)
    {
        return !string.IsNullOrWhiteSpace(text) && text.Contains("中断挑战", StringComparison.Ordinal);
    }

    /// <summary>
    /// 判断追踪文本是否属于需要持续跟随移动目标的追击类挑战（气球、运输、护送）。
    /// 此类挑战的追踪标记会一直跟随移动目标，标记缺失时应继续寻找/追击，而不是判定为已进入区域圈内。
    /// </summary>
    /// <param name="text">追踪栏 OCR 文本。</param>
    /// <returns>包含气球/运输/护送关键词时为 true。</returns>
    public static bool IsPursuitChallenge(string? text)
    {
        return !string.IsNullOrWhiteSpace(text)
               && (text.Contains("气球", StringComparison.Ordinal)
                   || text.Contains("运输", StringComparison.Ordinal)
                   || text.Contains("护送", StringComparison.Ordinal));
    }

    /// <summary>
    /// 读取当前截图中的任务追踪信息。
    /// </summary>
    /// <param name="ra">整帧截图区域（1080P 归一化帧），不持有所有权。</param>
    /// <param name="markerMode">任务追踪标记颜色模式（默认紫色委托标记，保持向后兼容）。</param>
    /// <returns>追踪观察结果；文本与追踪标记均未找到时返回 null。</returns>
    public TrackerObservation? Read(ImageRegion ra, QuestMarkerMode markerMode = QuestMarkerMode.CommissionPurple)
    {
        ArgumentNullException.ThrowIfNull(ra);

        // 1. 截取追踪区域：优先取派蒙菜单正下方，菜单未识别时退化为左上固定比例区域
        var text = string.Empty;
        if (BuildTrackerArea(ra) is { } trackerRect)
        {
            var textRegions = ra.FindMulti(RecognitionObject.Ocr(trackerRect));
            try
            {
                // 2. 合并多行 OCR 文本，距离由纯逻辑方法解析
                text = string.Join(" ", textRegions
                    .Select(region => region.Text.Trim())
                    .Where(regionText => regionText.Length > 0));
            }
            finally
            {
                // OCR 结果区域为无图像内存的派生 Region，统一释放避免后续实现变化时泄漏
                foreach (var region in textRegions)
                {
                    region.Dispose();
                }
            }
        }

        var distance = ParseDistance(text);

        // 3. 定位追踪目标标记（按模式识别紫色委托 / 金蓝主线世界任务标记）并归一化其中心坐标
        double? markerX = null;
        double? markerY = null;
        if (ra.Width > 0 && ra.Height > 0
            && QuestMarkerDetector.FindPixelCenter(ra, ignoreCharacterBodyMask: false, mode: markerMode) is { } markerCenter)
        {
            markerX = markerCenter.X / (double)ra.Width;
            markerY = markerCenter.Y / (double)ra.Height;

            // 3.1 左侧追踪栏不显示距离时（如“摧毁史莱姆气球 0/1”），读取紫色标记下方的 3D 世界距离（如“26m”），
            //     否则自动战斗会把远处目标误判为已贴近而原地空放技能；按间隔/标记位移节流避免拖慢后台 OCR 环
            if (distance == null)
            {
                var now = DateTime.UtcNow;
                var moveTolerance = ra.Width * MarkerDistanceMoveToleranceRatio;
                var needRead = (now - _lastMarkerDistanceReadUtc).TotalMilliseconds >= MarkerDistanceReadIntervalMs
                               || Math.Abs(markerCenter.X - _lastMarkerDistancePoint.X) > moveTolerance
                               || Math.Abs(markerCenter.Y - _lastMarkerDistancePoint.Y) > moveTolerance
                               || !string.Equals(text, _lastMarkerDistanceTrackerText, StringComparison.Ordinal);
                if (needRead)
                {
                    _lastMarkerDistance = TryReadMarkerDistance(ra, markerCenter);
                    _lastMarkerDistanceReadUtc = now;
                    _lastMarkerDistancePoint = markerCenter;
                    _lastMarkerDistanceTrackerText = text;
                }

                distance = _lastMarkerDistance;
            }
        }

        // 4. 文本与标记都未找到视为当前没有追踪信息
        if (text.Length == 0 && markerX == null)
        {
            return null;
        }

        return new TrackerObservation(text, distance, markerX, markerY);
    }

    /// <summary>
    /// 读取紫色追踪标记下方显示的 3D 世界距离（形如“26m”）；未识别到时返回 null。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <param name="markerCenter">紫色标记中心像素坐标。</param>
    /// <returns>距目标的米数；未识别到返回 null。</returns>
    internal static double? TryReadMarkerDistance(ImageRegion ra, Point markerCenter)
    {
        var scale = ra.Height > 0 ? ra.Height / 1080.0 : 1.0;
        var width = (int)Math.Round(180 * scale);
        var height = (int)Math.Round(120 * scale);
        var x = markerCenter.X - width / 2;
        // 距离文字位于菱形标记下方，ROI 从标记下沿起算，避免把标记本体像素混入 OCR
        var y = markerCenter.Y + (int)Math.Round(8 * scale);
        var rect = new Rect(x, y, width, height).Intersect(new Rect(0, 0, ra.Width, ra.Height));
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return null;
        }

        var textRegions = ra.FindMulti(RecognitionObject.Ocr(rect));
        try
        {
            var distanceText = string.Join(" ", textRegions
                .Select(region => region.Text.Trim())
                .Where(regionText => regionText.Length > 0));
            return ParseDistance(distanceText);
        }
        finally
        {
            foreach (var region in textRegions)
            {
                region.Dispose();
            }
        }
    }

    /// <summary>
    /// 根据派蒙菜单命中位置与素材缩放比例计算追踪文本的 OCR 区域（未裁剪到截图范围）。
    /// 派蒙菜单模板只是小地图图标（约 38x40），因此纵向偏移沿用旧版自动追踪的 <c>+195px</c>（1080P），
    /// 不能从菜单下沿直接起算，否则 ROI 会落在小地图内部。
    /// </summary>
    /// <param name="menuX">派蒙菜单区域左上角横坐标（画面坐标）。</param>
    /// <param name="menuY">派蒙菜单区域左上角纵坐标（画面坐标）。</param>
    /// <param name="scale">1080P 素材缩放比例。</param>
    /// <returns>追踪文本 ROI。</returns>
    public static Rect ComputeTrackerArea(int menuX, int menuY, double scale)
    {
        return new Rect(
            menuX,
            menuY + (int)Math.Round(TrackerAreaOffsetY * scale),
            (int)Math.Round(TrackerAreaWidth * scale),
            (int)Math.Round(TrackerAreaHeight * scale));
    }

    /// <summary>
    /// 计算追踪文本的 OCR 区域：派蒙菜单下方区域优先，菜单缺失时使用整帧比例兜底。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>裁剪到截图范围内的搜索区域；区域无效时返回 null。</returns>
    private static Rect? BuildTrackerArea(ImageRegion ra)
    {
        using var menuRa = ra.Find(ElementRecognition.Get("PaimonMenu", ra));
        var scale = ra.GetAssetScale();
        Rect rect;
        if (menuRa.IsExist())
        {
            // 旧版自动追踪在派蒙菜单（小地图）下方约 195px 处 OCR 任务文字（AutoTrackTask.OcrMissionTextRaList）
            rect = ComputeTrackerArea(menuRa.X, menuRa.Y, scale);
        }
        else
        {
            rect = new Rect(
                (int)Math.Round(ra.Width * FallbackLeftRatio),
                (int)Math.Round(ra.Height * FallbackTopRatio),
                (int)Math.Round(ra.Width * FallbackWidthRatio),
                (int)Math.Round(ra.Height * FallbackHeightRatio));
        }

        // ROI 必须落在截图范围内，否则裁剪 Mat 视图会越界
        rect = rect.Intersect(new Rect(0, 0, ra.Width, ra.Height));
        return rect.Width > 0 && rect.Height > 0 ? rect : null;
    }
}
