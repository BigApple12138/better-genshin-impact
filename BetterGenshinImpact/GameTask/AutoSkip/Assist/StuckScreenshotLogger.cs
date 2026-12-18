using System;
using System.IO;
using System.Linq;
using BetterGenshinImpact.Core.Config;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoSkip.Assist;

/// <summary>
/// 自动剧情 LLM 辅助触发时把当前游戏画面保存为 JPEG，便于事后排查卡住的场景。
/// 只在触发辅助的瞬间调用，写入失败不影响剧情执行；目录内只保留最近若干张。
/// </summary>
internal static class StuckScreenshotLogger
{
    /// <summary>目录内最多保留的截图数量，超出后删除最旧文件。</summary>
    private const int MaxRetainedFiles = 30;

    /// <summary>JPEG 编码质量，兼顾可读性与体积。</summary>
    private const int JpegQuality = 85;

    /// <summary>
    /// 把当前画面按触发类型保存到 <c>log/AutoSkipStuck</c>。
    /// </summary>
    /// <param name="source">当前游戏画面（1080P 归一化帧），不持有所有权</param>
    /// <param name="kind">触发类型，用作文件名前缀，例如 stuck/unmatched</param>
    /// <param name="now">用于文件名的时间戳</param>
    /// <returns>保存成功时返回完整文件路径；编码或写入失败时返回 null</returns>
    public static string? Save(Mat source, string kind, DateTime now)
    {
        try
        {
            var directory = Global.Absolute(Path.Combine("log", "AutoSkipStuck"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{kind}-{now:yyyyMMdd-HHmmss-fff}.jpg");
            var saved = Cv2.ImWrite(path, source, new ImageEncodingParam(ImwriteFlags.JpegQuality, JpegQuality));
            if (!saved)
            {
                return null;
            }

            TrimOldFiles(directory);
            return path;
        }
        catch (Exception)
        {
            // 诊断截图失败不能影响自动剧情的正常推进
            return null;
        }
    }

    /// <summary>删除超过保留数量的最旧截图；清理失败不影响本次保存结果。</summary>
    /// <param name="directory">截图目录</param>
    private static void TrimOldFiles(string directory)
    {
        try
        {
            var files = new DirectoryInfo(directory)
                .EnumerateFiles("*.jpg", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(MaxRetainedFiles)
                .ToList();
            foreach (var file in files)
            {
                file.Delete();
            }
        }
        catch (Exception)
        {
            // 清理失败只为多留几张旧图，忽略即可
        }
    }
}
