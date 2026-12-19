using System;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 主界面追踪目标标记检测器：通过紫色菱形标记（带感叹号的任务/委托追踪图标）的颜色与形状定位目标在画面中的位置。
/// 旧版 BlueTrackPoint 模板在当前游戏界面会误匹配右侧元素爆发图标等 HUD 固定元素，导致转向失效。
/// </summary>
public static class QuestMarkerDetector
{
    /// <summary>
    /// HSV 紫色范围下限（OpenCV H 0~180）：覆盖界面标记的紫罗兰色描边与高亮。
    /// </summary>
    private static readonly Scalar PurpleLower = new(110, 50, 110);

    /// <summary>
    /// HSV 紫色范围上限。
    /// </summary>
    private static readonly Scalar PurpleUpper = new(160, 255, 255);

    /// <summary>
    /// 1080P 下标记菱形最小边长（像素）。
    /// </summary>
    private const double MinSide1080 = 18;

    /// <summary>
    /// 1080P 下标记菱形最大边长（像素）；更大或被排除的紫色块视为元素爆发等 HUD 图标。
    /// </summary>
    private const double MaxSide1080 = 58;

    /// <summary>
    /// 1080P 下标记轮廓最小面积（像素²）。
    /// </summary>
    private const double MinArea1080 = 120;

    /// <summary>
    /// 标记轮廓面积与外接矩形面积最小占比，过滤细长或破碎色块。
    /// </summary>
    private const double MinFillRatio = 0.25;

    /// <summary>
    /// 外接矩形最小宽高比。
    /// </summary>
    private const double MinAspect = 0.55;

    /// <summary>
    /// 外接矩形最大宽高比。
    /// </summary>
    private const double MaxAspect = 1.8;

    /// <summary>
    /// 左上角小地图区域占比（横/纵），该区域内的紫色块是地图图标，不是主界面追踪标记。
    /// </summary>
    private const double MinimapWidthRatio = 0.24;
    private const double MinimapHeightRatio = 0.28;

    /// <summary>
    /// 顶部状态栏区域高度占比。
    /// </summary>
    private const double TopHudHeightRatio = 0.08;

    /// <summary>
    /// 底部技能栏区域起始高度占比。
    /// </summary>
    private const double BottomHudTopRatio = 0.88;

    /// <summary>
    /// 右侧队伍/技能 HUD 起始宽度占比。
    /// </summary>
    private const double RightHudLeftRatio = 0.88;

    /// <summary>
    /// 在截图区域中查找紫色追踪标记，返回其中心像素坐标；未找到返回 null。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>标记中心像素坐标；未找到返回 null。</returns>
    public static Point? FindPixelCenter(ImageRegion ra)
    {
        ArgumentNullException.ThrowIfNull(ra);
        if (ra.SrcMat is null || ra.SrcMat.Empty())
        {
            return null;
        }
        return DetectPixelCenter(ra.SrcMat);
    }

    /// <summary>
    /// 在 BGR 图像中检测紫色追踪标记，返回其中心像素坐标；未找到返回 null。
    /// </summary>
    /// <param name="bgr">BGR 格式游戏画面。</param>
    /// <returns>标记中心像素坐标；未找到返回 null。</returns>
    public static Point? DetectPixelCenter(Mat bgr)
    {
        if (bgr == null || bgr.Empty())
        {
            return null;
        }

        // 1. 紫色阈值分割 + 小核闭运算，把菱形描边与内部高亮连成一个轮廓
        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, PurpleLower, PurpleUpper, mask);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);

        // 2. 外轮廓筛选：尺寸、宽高比、面积与填充率都要符合菱形标记，并排除固定在 HUD 区域的紫色元素
        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0)
        {
            return null;
        }

        var scale = bgr.Height / 1080.0;
        var minSide = MinSide1080 * scale;
        var maxSide = MaxSide1080 * scale;
        var minArea = MinArea1080 * scale * scale;
        var width = bgr.Width;
        var height = bgr.Height;

        Point? best = null;
        var bestArea = 0d;
        foreach (var contour in contours)
        {
            var rect = Cv2.BoundingRect(contour);
            if (rect.Width < minSide || rect.Height < minSide || rect.Width > maxSide || rect.Height > maxSide)
            {
                continue;
            }
            var aspect = rect.Width / (double)rect.Height;
            if (aspect < MinAspect || aspect > MaxAspect)
            {
                continue;
            }
            var area = Cv2.ContourArea(contour);
            if (area < minArea || area / (rect.Width * (double)rect.Height) < MinFillRatio)
            {
                continue;
            }

            var cx = rect.X + rect.Width / 2.0;
            var cy = rect.Y + rect.Height / 2.0;
            // 排除小地图、顶部状态栏、底部技能栏与右侧队伍 HUD 内的固定紫色元素
            if (cx < width * MinimapWidthRatio && cy < height * MinimapHeightRatio)
            {
                continue;
            }
            if (cy < height * TopHudHeightRatio || cy > height * BottomHudTopRatio || cx > width * RightHudLeftRatio)
            {
                continue;
            }

            if (area > bestArea)
            {
                bestArea = area;
                best = new Point((int)Math.Round(cx), (int)Math.Round(cy));
            }
        }

        return best;
    }
}
