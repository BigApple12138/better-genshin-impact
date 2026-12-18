using System;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能任务的截图压缩工具：把当前画面编码为适合随 LLM 请求发送或落盘的 JPEG。
/// </summary>
public static class SmartScreenshot
{
    /// <summary>
    /// JPEG 编码质量，兼顾可读性与体积。
    /// </summary>
    private const int JpegQuality = 85;

    /// <summary>
    /// 默认最大输出宽度（像素），超过时等比缩小。
    /// </summary>
    private const int DefaultMaxWidth = 1280;

    /// <summary>
    /// 把截图区域压缩编码为 JPEG 字节数组。
    /// </summary>
    /// <param name="ra">截图区域，不持有所有权。</param>
    /// <param name="maxWidth">最大输出宽度；宽度超过该值时等比缩小，小于等于 0 时不缩放。</param>
    /// <returns>JPEG 字节数组；编码失败或输入为空时返回 null。</returns>
    public static byte[]? ToJpeg(ImageRegion ra, int maxWidth = DefaultMaxWidth)
    {
        ArgumentNullException.ThrowIfNull(ra);

        Mat? resized = null;
        try
        {
            var source = ra.SrcMat;
            if (source.Empty())
            {
                return null;
            }

            // 1. 宽度超过上限时按原比例缩小，降低多模态请求体积和延迟
            var encodeSource = source;
            if (maxWidth > 0 && source.Width > maxWidth)
            {
                var height = Math.Max(1, (int)Math.Round(source.Height * (double)maxWidth / source.Width));
                resized = new Mat();
                Cv2.Resize(source, resized, new Size(maxWidth, height), 0, 0, InterpolationFlags.Area);
                encodeSource = resized;
            }

            // 2. 编码为质量 85 的 JPEG（编码失败会抛出异常，由下方统一降级为 null）
            Cv2.ImEncode(".jpg", encodeSource, out var buffer, new ImageEncodingParam(ImwriteFlags.JpegQuality, JpegQuality));
            return buffer;
        }
        catch (Exception)
        {
            // 截图压缩失败只降级为纯文本观察，不中断任务
            return null;
        }
        finally
        {
            resized?.Dispose();
        }
    }
}
