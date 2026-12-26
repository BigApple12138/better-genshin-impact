using System;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 主界面追踪标记的颜色检测模式。
/// </summary>
public enum QuestMarkerMode
{
    /// <summary>仅检测紫色菱形（每日委托默认，保持向后兼容）。</summary>
    CommissionPurple,

    /// <summary>检测金色（魔神主线）与蓝色（世界/传说任务）菱形。</summary>
    StoryGoldAndBlue,

    /// <summary>同时检测紫色、金色与蓝色三色任务菱形（供通用代理使用）。</summary>
    All
}

/// <summary>
/// 主界面追踪目标标记检测器：通过紫色（委托）、金色（主线）或蓝色（世界/传说）菱形标记的颜色、形状与区域约束定位目标在画面中的位置。
/// 过滤小地图、HUD 图标以及屏幕中央角色本体区域，避免角色服饰/特效劫持导航转向。
/// </summary>
public static class QuestMarkerDetector
{
    /// <summary>
    /// HSV 紫色范围下限（OpenCV H 0~180）：按 027.jpg 白昼 354m 远距紫标实测（S p10=46, V p10=154）
    /// 微调至 (122, 42, 150)，保留窄色相与几何约束以抑制角色服饰/雷特效误检。
    /// </summary>
    private static readonly Scalar PurpleLower = new(122, 42, 150);

    /// <summary>
    /// HSV 紫色范围上限：限制过高饱和度，减少高饱和雷元素光环误检。
    /// </summary>
    private static readonly Scalar PurpleUpper = new(150, 200, 255);

    /// <summary>
    /// HSV 金色范围下限（魔神/主线任务菱形），S=155 保留细环抗锯齿边缘，再通过 <see cref="GoldMinMeanSaturation"/> 均值过滤黄花。
    /// </summary>
    private static readonly Scalar GoldLower = new(16, 155, 190);

    /// <summary>
    /// HSV 金色范围上限。
    /// </summary>
    private static readonly Scalar GoldUpper = new(28, 255, 255);

    /// <summary>
    /// 金色候选轮廓内部必须达到的亮度峰值（0~255），过滤无高光核心的暖色背景。
    /// </summary>
    private const double GoldMinPeakValue = 235;

    /// <summary>
    /// 金色候选轮廓掩码内的平均饱和度下限（0~255）：
    /// 实测野外空心金标 214~222、室内实心进门金标 226~232、蒙德花坛亮黄花 156~168，
    /// 可同时兼容两类任务标并彻底过滤黄花且不依赖背景亮度。
    /// </summary>
    private const double GoldMinMeanSaturation = 195;

    /// <summary>
    /// HSV 蓝色范围下限（世界/传说任务菱形）。
    /// </summary>
    private static readonly Scalar BlueLower = new(96, 115, 185);

    /// <summary>
    /// HSV 蓝色范围上限。
    /// </summary>
    private static readonly Scalar BlueUpper = new(118, 255, 255);

    /// <summary>
    /// 蓝色候选轮廓内部必须达到的亮度峰值（0~255），过滤天空与暗蓝水面误检。
    /// </summary>
    private const double BlueMinPeakValue = 220;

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
    /// 标记轮廓面积与外接矩形面积最小占比：标准菱形约 0.50，提高下限以过滤细长或空心光环残片。
    /// </summary>
    private const double MinFillRatio = 0.35;

    /// <summary>
    /// 标记轮廓面积与外接矩形面积最大占比：标准菱形约 0.50，圆形大招图标约 0.785，加设上限以过滤圆形/实心色块。
    /// </summary>
    private const double MaxFillRatio = 0.68;

    /// <summary>
    /// 外接矩形最小宽高比（逼近正方形菱形，过滤竖长辫子/横长特效）。
    /// </summary>
    private const double MinAspect = 0.68;

    /// <summary>
    /// 外接矩形最大宽高比。
    /// </summary>
    private const double MaxAspect = 1.45;

    /// <summary>
    /// 左上角小地图区域占比（横/纵）：收紧到真实 1080P 小地图边界（右沿 0.143、下沿 0.214）加安全裕度，
    /// 避免把 0.165~0.24 视野内的真实远距追踪标误杀。
    /// </summary>
    private const double MinimapWidthRatio = 0.165;
    private const double MinimapHeightRatio = 0.235;

    /// <summary>
    /// 左侧任务追踪栏静态图标排除带（收窄至 004.jpg 实测 pos=(0.031, 0.244) 附近，防止大范围遮挡真实视野标记）。
    /// </summary>
    private const double TrackerIconHudRightRatio = 0.055;
    private const double TrackerIconHudTopRatio = 0.21;
    private const double TrackerIconHudBottomRatio = 0.31;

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
    /// 右侧队伍栏及元素爆发图标区域边界占比（标定为 0.812：放行 003.jpg x=0.806 真实进门金标，同时屏蔽 x≈0.820 的大招图标）。
    /// </summary>
    private const double PartyHudLeftRatio = 0.812;
    private const double PartyHudTopRatio = 0.15;
    private const double PartyHudBottomRatio = 0.62;

    /// <summary>
    /// 屏幕中央角色本体区域边界占比（横向 0.43~0.57，纵向 0.48~0.85），
    /// 用于屏蔽角色紫/蓝服饰与夜间手部发光特效（实测夜兰蓝光位于 0.517~0.564, 0.513~0.533）；
    /// 收窄范围避免把角色正前方的真实任务标记（如气球 15~26m 标记）误过滤。
    /// </summary>
    private const double CharacterBodyLeftRatio = 0.43;
    private const double CharacterBodyRightRatio = 0.57;
    private const double CharacterBodyTopRatio = 0.48;
    private const double CharacterBodyBottomRatio = 0.85;

    /// <summary>
    /// 在截图区域中查找任务追踪标记，返回其中心像素坐标；未找到返回 null。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <param name="ignoreCharacterBodyMask">为 true 时跳过屏幕中央角色本体屏蔽框（仅限近距已校验距离数字的兜底调用）。</param>
    /// <param name="mode">标记颜色检测模式（默认紫色委托标记，保持向后兼容）。</param>
    /// <returns>标记中心像素坐标；未找到返回 null。</returns>
    public static Point? FindPixelCenter(
        ImageRegion ra,
        bool ignoreCharacterBodyMask = false,
        QuestMarkerMode mode = QuestMarkerMode.CommissionPurple)
    {
        ArgumentNullException.ThrowIfNull(ra);
        if (ra.SrcMat is null || ra.SrcMat.Empty())
        {
            return null;
        }
        return DetectPixelCenter(ra.SrcMat, ignoreCharacterBodyMask, mode);
    }

    /// <summary>
    /// 在 BGR 图像中检测任务追踪标记，返回其中心像素坐标；未找到返回 null。
    /// </summary>
    /// <param name="bgr">BGR 格式游戏画面。</param>
    /// <param name="ignoreCharacterBodyMask">为 true 时跳过屏幕中央角色本体屏蔽框（仅限近距已校验距离数字的兜底调用）。</param>
    /// <param name="mode">标记颜色检测模式（默认紫色委托标记，保持向后兼容）。</param>
    /// <returns>标记中心像素坐标；未找到返回 null。</returns>
    public static Point? DetectPixelCenter(
        Mat bgr,
        bool ignoreCharacterBodyMask = false,
        QuestMarkerMode mode = QuestMarkerMode.CommissionPurple)
    {
        if (bgr == null || bgr.Empty())
        {
            return null;
        }

        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));

        Point? best = null;
        var bestScore = 0d;

        // 按模式筛选候选颜色；金色魔神主线在同面积下给予小幅加权优先
        if (mode is QuestMarkerMode.CommissionPurple or QuestMarkerMode.All)
        {
            var candidate = DetectBestDiamondInRange(hsv, kernel, bgr.Width, bgr.Height,
                PurpleLower, PurpleUpper, minPeakValue: 0, ignoreCharacterBodyMask);
            if (candidate is { } p && p.Area > bestScore)
            {
                bestScore = p.Area;
                best = p.Center;
            }
        }

        if (mode is QuestMarkerMode.StoryGoldAndBlue or QuestMarkerMode.All)
        {
            var gold = DetectBestDiamondInRange(hsv, kernel, bgr.Width, bgr.Height,
                GoldLower, GoldUpper, GoldMinPeakValue, ignoreCharacterBodyMask, GoldMinMeanSaturation);
            if (gold is { } g && g.Area * 1.15 > bestScore)
            {
                bestScore = g.Area * 1.15;
                best = g.Center;
            }

            var blue = DetectBestDiamondInRange(hsv, kernel, bgr.Width, bgr.Height,
                BlueLower, BlueUpper, BlueMinPeakValue, ignoreCharacterBodyMask);
            if (blue is { } b && b.Area > bestScore)
            {
                bestScore = b.Area;
                best = b.Center;
            }
        }

        return best;
    }

    /// <summary>
    /// 在指定 HSV 阈值区间内检测符合菱形几何与 HUD 排除约束的最大候选标记。
    /// </summary>
    private static (Point Center, double Area)? DetectBestDiamondInRange(
        Mat hsv,
        Mat kernel,
        int width,
        int height,
        Scalar lower,
        Scalar upper,
        double minPeakValue,
        bool ignoreCharacterBodyMask,
        double minMeanSaturation = 0)
    {
        // 1. 颜色阈值分割 + 小核闭运算，把菱形描边与内部高亮连成一个轮廓
        using var mask = new Mat();
        Cv2.InRange(hsv, lower, upper, mask);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);

        // 2. 外轮廓筛选：尺寸、宽高比、面积与填充率都要符合菱形标记，并排除固定 HUD 与角色本体区域
        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0)
        {
            return null;
        }

        var scale = height / 1080.0;
        var minSide = MinSide1080 * scale;
        var maxSide = MaxSide1080 * scale;
        var minArea = MinArea1080 * scale * scale;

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
            var fillRatio = area / (rect.Width * (double)rect.Height);
            if (area < minArea || fillRatio < MinFillRatio || fillRatio > MaxFillRatio)
            {
                continue;
            }

            var cx = rect.X + rect.Width / 2.0;
            var cy = rect.Y + rect.Height / 2.0;
            // 排除小地图、左侧任务追踪栏静态图标、顶部状态栏、底部技能栏与右侧队伍 HUD 内的固定彩色元素
            if (cx < width * MinimapWidthRatio && cy < height * MinimapHeightRatio)
            {
                continue;
            }
            if (cx < width * TrackerIconHudRightRatio
                && cy >= height * TrackerIconHudTopRatio && cy <= height * TrackerIconHudBottomRatio)
            {
                continue;
            }
            if (cy < height * TopHudHeightRatio || cy > height * BottomHudTopRatio || cx > width * RightHudLeftRatio)
            {
                continue;
            }
            // 排除右侧 4 人队伍栏及左侧元素爆发图标区域，防止大招图标误当成追踪标记
            if (cx >= width * PartyHudLeftRatio
                && cy >= height * PartyHudTopRatio && cy <= height * PartyHudBottomRatio)
            {
                continue;
            }
            // 排除屏幕中央角色本体区域，防止服饰/特效误当成正前方追踪标记；
            // 近距兜底（已要求下方 OCR 读到距离数字）允许关闭该屏蔽
            if (!ignoreCharacterBodyMask
                && cx >= width * CharacterBodyLeftRatio && cx <= width * CharacterBodyRightRatio
                && cy >= height * CharacterBodyTopRatio && cy <= height * CharacterBodyBottomRatio)
            {
                continue;
            }

            // 金/蓝标记要求轮廓 ROI 内存在高光核心，抑制暖墙/水面/天空等低对比色块误检；
            // 金色标记额外校验掩码内平均饱和度，兼容野外空心标与室内实心进门标并彻底过滤蒙德花坛黄花
            if (minPeakValue > 0 || minMeanSaturation > 0)
            {
                if (rect.X < 0 || rect.Y < 0 || rect.Width <= 0 || rect.Height <= 0
                    || rect.X + rect.Width > hsv.Cols || rect.Y + rect.Height > hsv.Rows)
                {
                    continue;
                }

                using var roiHsv = new Mat(hsv, rect);
                using var roiMask = new Mat(mask, rect);

                if (minPeakValue > 0)
                {
                    using var valueChannel = roiHsv.ExtractChannel(2);
                    Cv2.MinMaxLoc(valueChannel, out _, out var maxVal, out _, out _, roiMask);
                    if (maxVal < minPeakValue)
                    {
                        continue;
                    }
                }

                if (minMeanSaturation > 0)
                {
                    var meanHsv = Cv2.Mean(roiHsv, roiMask);
                    if (meanHsv.Val1 < minMeanSaturation)
                    {
                        continue;
                    }
                }
            }

            if (area > bestArea)
            {
                bestArea = area;
                best = new Point((int)Math.Round(cx), (int)Math.Round(cy));
            }
        }

        return best is { } center ? (center, bestArea) : null;
    }
}
