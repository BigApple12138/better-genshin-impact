using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// ocr_screen：对当前游戏画面（全屏或指定归一化区域）执行 OCR 文字识别，
/// 返回每个文字块的文本及其 0~1000 归一化中心坐标，辅助视觉大脑精准点击按钮或读取界面状态。
/// </summary>
public sealed class OcrScreenSkill : ISmartSkill
{
    /// <summary>
    /// 归一化坐标上限（0~1000 网格）。
    /// </summary>
    private const int GridMax = 1000;

    /// <summary>
    /// 单次返回的最大文字条目数，防止全屏密集文本撑爆提示词。
    /// </summary>
    private const int MaxReturnedItems = 60;

    /// <inheritdoc />
    public string Name => "ocr_screen";

    /// <inheritdoc />
    public string Description => "识别当前画面（全屏或指定归一化矩形区域 x1,y1,x2,y2）内的文字并返回每条文字的 0~1000 归一化中心坐标，用于精准定位按钮；参数均为可选。结果码：ok / empty。";

    /// <inheritdoc />
    public Task<SmartToolResult> ExecuteAsync(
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

            using var ra = runtime.CaptureToRectArea();
            if (ra.Width <= 0 || ra.Height <= 0)
            {
                return Task.FromResult(new SmartToolResult(false, "empty", "当前画面尺寸无效，无法 OCR"));
            }

            var x1 = SmartArgumentReader.Int(args, "x1", 0, GridMax, 0);
            var y1 = SmartArgumentReader.Int(args, "y1", 0, GridMax, 0);
            var x2 = SmartArgumentReader.Int(args, "x2", 0, GridMax, GridMax);
            var y2 = SmartArgumentReader.Int(args, "y2", 0, GridMax, GridMax);

            var roi = ComputePixelRect(x1, y1, x2, y2, ra.Width, ra.Height);
            var regions = ra.FindMulti(RecognitionObject.Ocr(roi));
            if (regions == null || regions.Count == 0)
            {
                return Task.FromResult(new SmartToolResult(true, "empty", "当前区域未识别到文字"));
            }

            var items = new List<(int NormX, int NormY, string Text)>();
            foreach (var region in regions)
            {
                var text = (region.Text ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                var centerPxX = region.X + region.Width / 2;
                var centerPxY = region.Y + region.Height / 2;
                var (nx, ny) = MapPixelToNormalized(centerPxX, centerPxY, ra.Width, ra.Height);
                items.Add((nx, ny, text));
            }

            if (items.Count == 0)
            {
                return Task.FromResult(new SmartToolResult(true, "empty", "当前区域未识别到有效文字"));
            }

            var formatted = FormatOcrItems(items, MaxReturnedItems);
            TaskControl.Logger.LogInformation("智能 Agent：ocr_screen 识别到 {Count} 条文字", items.Count);
            return Task.FromResult(new SmartToolResult(true, "ok", formatted));
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能 Agent：ocr_screen 执行失败");
            return Task.FromResult(new SmartToolResult(false, "exception", $"OCR 识别异常：{e.Message}"));
        }
    }

    /// <summary>
    /// 将 0~1000 归一化区域换算为合法的像素矩形。
    /// </summary>
    /// <param name="x1">左上角归一化 X。</param>
    /// <param name="y1">左上角归一化 Y。</param>
    /// <param name="x2">右下角归一化 X。</param>
    /// <param name="y2">右下角归一化 Y。</param>
    /// <param name="frameWidth">画面像素宽度。</param>
    /// <param name="frameHeight">画面像素高度。</param>
    /// <returns>像素矩形。</returns>
    public static Rect ComputePixelRect(int x1, int y1, int x2, int y2, int frameWidth, int frameHeight)
    {
        var leftNorm = Math.Clamp(Math.Min(x1, x2), 0, GridMax);
        var topNorm = Math.Clamp(Math.Min(y1, y2), 0, GridMax);
        var rightNorm = Math.Clamp(Math.Max(x1, x2), 0, GridMax);
        var bottomNorm = Math.Clamp(Math.Max(y1, y2), 0, GridMax);

        if (rightNorm - leftNorm < 10 || bottomNorm - topNorm < 10)
        {
            return new Rect(0, 0, frameWidth, frameHeight);
        }

        var px1 = (int)Math.Round(leftNorm / (double)GridMax * frameWidth);
        var py1 = (int)Math.Round(topNorm / (double)GridMax * frameHeight);
        var px2 = (int)Math.Round(rightNorm / (double)GridMax * frameWidth);
        var py2 = (int)Math.Round(bottomNorm / (double)GridMax * frameHeight);

        px1 = Math.Clamp(px1, 0, Math.Max(0, frameWidth - 1));
        py1 = Math.Clamp(py1, 0, Math.Max(0, frameHeight - 1));
        var width = Math.Clamp(px2 - px1, 1, frameWidth - px1);
        var height = Math.Clamp(py2 - py1, 1, frameHeight - py1);
        return new Rect(px1, py1, width, height);
    }

    /// <summary>
    /// 将像素坐标换算为 0~1000 归一化坐标。
    /// </summary>
    /// <param name="px">像素 X。</param>
    /// <param name="py">像素 Y。</param>
    /// <param name="frameWidth">画面像素宽度。</param>
    /// <param name="frameHeight">画面像素高度。</param>
    /// <returns>归一化坐标 (X, Y)。</returns>
    public static (int X, int Y) MapPixelToNormalized(int px, int py, int frameWidth, int frameHeight)
    {
        var maxX = Math.Max(1, frameWidth - 1);
        var maxY = Math.Max(1, frameHeight - 1);
        var nx = (int)Math.Round(Math.Clamp(px, 0, maxX) / (double)maxX * GridMax);
        var ny = (int)Math.Round(Math.Clamp(py, 0, maxY) / (double)maxY * GridMax);
        return (Math.Clamp(nx, 0, GridMax), Math.Clamp(ny, 0, GridMax));
    }

    /// <summary>
    /// 按从上到下、从左到右格式化 OCR 结果条目，超过上限时截断。
    /// </summary>
    /// <param name="items">识别结果列表。</param>
    /// <param name="maxItems">最大返回条目数。</param>
    /// <returns>紧凑文本列表。</returns>
    public static string FormatOcrItems(IReadOnlyList<(int NormX, int NormY, string Text)> items, int maxItems)
    {
        var ordered = items
            .OrderBy(i => i.NormY / 20)
            .ThenBy(i => i.NormX)
            .Take(Math.Max(1, maxItems))
            .ToList();

        var sb = new StringBuilder();
        foreach (var item in ordered)
        {
            if (sb.Length > 0)
            {
                sb.Append(" | ");
            }

            sb.Append('[').Append(item.NormX).Append(',').Append(item.NormY).Append("] ").Append(item.Text);
        }

        if (items.Count > ordered.Count)
        {
            sb.Append($" | ...(共 {items.Count} 条，已截断)");
        }

        return sb.ToString();
    }
}
