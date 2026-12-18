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
    /// 读取当前截图中的任务追踪信息。
    /// </summary>
    /// <param name="ra">整帧截图区域（1080P 归一化帧），不持有所有权。</param>
    /// <returns>追踪观察结果；文本与追踪标记均未找到时返回 null。</returns>
    public TrackerObservation? Read(ImageRegion ra)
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

        // 3. 定位蓝色追踪标记并归一化其中心坐标（以整帧宽高为基准）
        double? markerX = null;
        double? markerY = null;
        using (var markerRa = ra.Find(ElementRecognition.Get("BlueTrackPoint", ra)))
        {
            if (markerRa.IsExist() && ra.Width > 0 && ra.Height > 0)
            {
                markerX = (markerRa.X + markerRa.Width / 2.0) / ra.Width;
                markerY = (markerRa.Y + markerRa.Height / 2.0) / ra.Height;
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
