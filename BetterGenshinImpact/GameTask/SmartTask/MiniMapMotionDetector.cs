using System;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GuideRoute.Pointer;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 单次小地图帧间位移采样结果。
/// </summary>
/// <param name="Matched">是否成功通过 SIFT 匹配到相邻两帧的共同地形。</param>
/// <param name="DisplacementPixels">匹配得到的 1080P 小地图像素位移距离。</param>
public readonly record struct MiniMapMotionSample(bool Matched, double DisplacementPixels);

/// <summary>
/// 无地图底图的小地图位移检测器：复用上游 <see cref="MiniMapPairMatcher"/> 对相邻两帧小地图做 SIFT 特征匹配，
/// 在室内、地下洞穴或无大地图坐标定位的场景下也能准确判断角色是否真正移动或原地卡墙/卡桌椅。
/// </summary>
public sealed class MiniMapMotionDetector : IDisposable
{
    /// <summary>
    /// 1080P 下包含小地图的左上角裁剪范围（与 <see cref="CameraAngleReader"/> 一致）。
    /// </summary>
    private static readonly Size CornerSize = new(320, 260);

    /// <summary>
    /// 相邻两帧位移低于该像素值视为基本原地停滞。
    /// </summary>
    public const double StallDisplacementPixels = 2.0;

    /// <summary>
    /// 相邻两帧位移达到该像素值视为角色正在真实前进。
    /// </summary>
    public const double ProgressDisplacementPixels = 4.0;

    private readonly object _sync = new();
    private readonly MiniMapPairMatcher _matcher = new();
    private Mat? _prevMiniMap;
    private bool _disposed;

    /// <summary>
    /// 从完整游戏画面裁剪 1080P 比例的小地图灰度图并计算相对上一帧的位移。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>匹配状态与像素位移距离。</returns>
    public MiniMapMotionSample Update(ImageRegion ra)
    {
        if (_disposed || ra?.SrcMat == null || ra.SrcMat.Empty())
        {
            return new MiniMapMotionSample(false, 0);
        }

        using var gray212 = ExtractMiniMapGray212(ra.SrcMat);
        if (gray212 == null)
        {
            return new MiniMapMotionSample(false, 0);
        }

        return UpdateFromGray212(gray212);
    }

    /// <summary>
    /// 使用已归一到 <see cref="MiniMapPairMatcher.Size"/>（212×212）的灰度小地图计算相对上一帧的位移。
    /// </summary>
    /// <param name="gray212">212×212 单通道灰度小地图。</param>
    /// <returns>匹配状态与像素位移距离。</returns>
    internal MiniMapMotionSample UpdateFromGray212(Mat gray212)
    {
        if (gray212 == null || gray212.Empty()
            || gray212.Width != MiniMapPairMatcher.Size
            || gray212.Height != MiniMapPairMatcher.Size)
        {
            return new MiniMapMotionSample(false, 0);
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return new MiniMapMotionSample(false, 0);
            }

            var currentCopy = gray212.Clone();
            if (_prevMiniMap == null)
            {
                _prevMiniMap = currentCopy;
                return new MiniMapMotionSample(false, 0);
            }

            try
            {
                var offset = _matcher.Match(currentCopy, _prevMiniMap);
                return offset is { } vec
                    ? new MiniMapMotionSample(true, vec.Length)
                    : new MiniMapMotionSample(false, 0);
            }
            finally
            {
                _prevMiniMap.Dispose();
                _prevMiniMap = currentCopy;
            }
        }
    }

    /// <summary>
    /// 清空上一帧基准（在转向、侧移绕障或传送后调用，避免跨动作误判位移）。
    /// </summary>
    public void Reset()
    {
        lock (_sync)
        {
            _prevMiniMap?.Dispose();
            _prevMiniMap = null;
        }
    }

    /// <summary>
    /// 按 1080P 比例从游戏画面左上角裁出小地图并转为 212×212 灰度图。
    /// </summary>
    private static Mat? ExtractMiniMapGray212(Mat frame)
    {
        var scale = Math.Min(frame.Width / 1920d, frame.Height / 1080d);
        var cropRect = new Rect(
            0,
            0,
            (int)Math.Round(CornerSize.Width * scale),
            (int)Math.Round(CornerSize.Height * scale));
        if (cropRect.Width < 1 || cropRect.Height < 1
            || cropRect.Right > frame.Width || cropRect.Bottom > frame.Height)
        {
            return null;
        }

        using var rawCorner = new Mat(frame, cropRect);
        using var corner1080 = cropRect.Size == CornerSize
            ? rawCorner.Clone()
            : rawCorner.Resize(CornerSize, interpolation: scale > 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);

        var mmRect = MapAssets.MimiMapRect1080P;
        if (mmRect.Right > corner1080.Width || mmRect.Bottom > corner1080.Height)
        {
            return null;
        }

        using var mmColor = new Mat(corner1080, mmRect);
        using var mmGray = mmColor.Channels() == 1
            ? mmColor.Clone()
            : mmColor.CvtColor(ColorConversionCodes.BGR2GRAY);

        if (mmGray.Width == MiniMapPairMatcher.Size && mmGray.Height == MiniMapPairMatcher.Size)
        {
            return mmGray.Clone();
        }

        return mmGray.Resize(new Size(MiniMapPairMatcher.Size, MiniMapPairMatcher.Size), interpolation: InterpolationFlags.Area);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _prevMiniMap?.Dispose();
            _prevMiniMap = null;
            _matcher.Dispose();
        }
    }
}
