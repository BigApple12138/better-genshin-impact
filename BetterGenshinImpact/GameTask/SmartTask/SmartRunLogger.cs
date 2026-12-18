using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托单步日志条目：写入运行目录下 decisions.jsonl 的一行 JSON。
/// </summary>
/// <param name="Step">已执行的步骤序号（从 1 开始）。</param>
/// <param name="ObservationSummary">观察摘要（界面、委托进度、追踪、F 提示等）。</param>
/// <param name="LlmReply">模型原始回复（截断）；未调用 LLM 或回退时为 null。</param>
/// <param name="Decision">决策摘要（工具名、参数与理由）；附带回退/校验标记。</param>
/// <param name="ToolResult">工具结果摘要（成败、结果码与说明）。</param>
/// <param name="ElapsedSeconds">截至该步的已运行秒数。</param>
public sealed record SmartLogEntry(
    int Step,
    string ObservationSummary,
    string? LlmReply,
    string? Decision,
    string ToolResult,
    double ElapsedSeconds);

/// <summary>
/// 智能每日委托运行日志：每次运行在 log/SmartTask 下创建独立目录，
/// 逐步追加 JSONL 日志并保存截图，只保留最近 10 个运行目录。
/// 日志与截图属于诊断信息，写入失败不中断任务。
/// </summary>
public sealed class SmartRunLogger : IDisposable
{
    /// <summary>
    /// 最多保留的运行目录数量。
    /// </summary>
    private const int MaxRetainedRuns = 10;

    /// <summary>
    /// 决策日志文件名。
    /// </summary>
    private const string DecisionsFileName = "decisions.jsonl";

    /// <summary>
    /// 本任务创建的运行目录名格式：yyyyMMdd-HHmmss，重名时追加 -N 后缀。
    /// </summary>
    private static readonly Regex RunDirectoryPattern = new(@"^\d{8}-\d{6}(?:-(\d+))?$", RegexOptions.Compiled);

    /// <summary>
    /// 日志写入与释放的同步锁。
    /// </summary>
    private readonly object _sync = new();

    /// <summary>
    /// 日志根目录（绝对路径）。
    /// </summary>
    private readonly string _rootDirectory;

    /// <summary>
    /// decisions.jsonl 的完整路径。
    /// </summary>
    private readonly string _decisionsPath;

    /// <summary>
    /// decisions.jsonl 写入器，首次写日志时惰性创建。
    /// </summary>
    private StreamWriter? _writer;

    /// <summary>
    /// 是否已释放。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 创建一次运行的日志目录并清理超出保留数量的旧运行目录。
    /// </summary>
    /// <param name="rootOverride">可选的日志根目录覆盖（测试使用）；为 null 或空白时使用 <c>log/SmartTask</c>。</param>
    public SmartRunLogger(string? rootOverride = null)
    {
        _rootDirectory = string.IsNullOrWhiteSpace(rootOverride)
            ? Global.Absolute(Path.Combine("log", "SmartTask"))
            : rootOverride!;
        Directory.CreateDirectory(_rootDirectory);

        // 1. 以当前秒级时间戳创建运行目录；同时间戳已有目录时取最大后缀 +1（保证序号单调递增）
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        RunDirectory = CreateRunDirectory(stamp);
        _decisionsPath = Path.Combine(RunDirectory, DecisionsFileName);

        // 2. 清理超出保留数量的旧运行目录
        TrimOldRuns();
    }

    /// <summary>
    /// 本次运行的日志目录（绝对路径）。
    /// </summary>
    public string RunDirectory { get; }

    /// <summary>
    /// 追加一条步骤日志到 decisions.jsonl（UTF-8 无 BOM，一行一条 JSON）。
    /// </summary>
    /// <param name="entry">步骤日志条目。</param>
    public void LogStep(SmartLogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                _writer ??= new StreamWriter(
                    new FileStream(_decisionsPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                    new UTF8Encoding(false))
                {
                    AutoFlush = true
                };
                _writer.WriteLine(JsonConvert.SerializeObject(entry));
            }
            catch (Exception)
            {
                // 日志属于诊断信息，磁盘或权限异常不应中断任务推进
            }
        }
    }

    /// <summary>
    /// 保存指定步骤的截图到运行目录下的 <c>{step:D3}.jpg</c>。
    /// </summary>
    /// <param name="step">步骤序号（从 1 开始）。</param>
    /// <param name="jpeg">JPEG 字节。</param>
    public void SaveScreenshot(int step, byte[] jpeg)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                File.WriteAllBytes(Path.Combine(RunDirectory, $"{step:D3}.jpg"), jpeg);
            }
            catch (Exception)
            {
                // 截图仅用于事后排查，写入失败忽略
            }
        }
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
            try
            {
                _writer?.Dispose();
            }
            catch (Exception)
            {
                // 释放阶段的写入异常忽略
            }
            _writer = null;
        }
    }

    /// <summary>
    /// 在根目录下创建本次运行目录并返回完整路径。
    /// 同时间戳无已有目录时使用基础名；否则取已有同时间戳目录的最大后缀 +1，避免旧基础目录被清理后重名复用导致排序错乱。
    /// </summary>
    /// <param name="stamp">秒级时间戳（yyyyMMdd-HHmmss）。</param>
    /// <returns>创建的运行目录绝对路径。</returns>
    private string CreateRunDirectory(string stamp)
    {
        var maxSuffix = -1;
        foreach (var path in Directory.EnumerateDirectories(_rootDirectory, stamp + "*", SearchOption.TopDirectoryOnly))
        {
            var key = ParseRunKey(Path.GetFileName(path));
            if (key != null && string.Equals(key.Value.Stamp, stamp, StringComparison.Ordinal))
            {
                maxSuffix = Math.Max(maxSuffix, key.Value.Suffix);
            }
        }

        var name = maxSuffix < 0 ? stamp : $"{stamp}-{maxSuffix + 1}";
        var runDirectory = Path.Combine(_rootDirectory, name);
        Directory.CreateDirectory(runDirectory);
        return runDirectory;
    }

    /// <summary>
    /// 删除超出保留数量的最旧运行目录；只处理本任务命名格式的目录，且永不删除当前运行目录。
    /// </summary>
    private void TrimOldRuns()
    {
        try
        {
            // 按（时间戳, 后缀序号）倒序排列，前 10 个保留
            var runs = Directory.EnumerateDirectories(_rootDirectory, "*", SearchOption.TopDirectoryOnly)
                .Select(path => (Path: path, Key: ParseRunKey(Path.GetFileName(path))))
                .Where(item => item.Key != null)
                .OrderByDescending(item => item.Key!.Value.Stamp, StringComparer.Ordinal)
                .ThenByDescending(item => item.Key!.Value.Suffix)
                .ToList();
            foreach (var run in runs.Skip(MaxRetainedRuns))
            {
                if (string.Equals(run.Path, RunDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try
                {
                    Directory.Delete(run.Path, recursive: true);
                }
                catch (Exception)
                {
                    // 单个旧目录删除失败（占用/权限）不影响其余清理
                }
            }
        }
        catch (Exception)
        {
            // 清理失败只为多留几个旧目录，忽略即可
        }
    }

    /// <summary>
    /// 解析运行目录名；不符合本任务命名格式时返回 null（不参与清理）。
    /// 无后缀的基础目录序号为 0，带 -N 后缀的为 N，序号越大越新。
    /// </summary>
    /// <param name="directoryName">目录名（不含路径）。</param>
    /// <returns>时间戳与后缀序号；不匹配时为 null。</returns>
    private static (string Stamp, int Suffix)? ParseRunKey(string directoryName)
    {
        var match = RunDirectoryPattern.Match(directoryName);
        if (!match.Success)
        {
            return null;
        }

        // 基础目录为时间戳本身；带后缀时时间戳为第一个 '-' 之前的部分（yyyyMMdd-HHmmss 共 15 字符）
        var stamp = directoryName.Length >= 15 ? directoryName[..15] : directoryName;
        var suffix = 0;
        if (match.Groups[1].Success && int.TryParse(match.Groups[1].Value, out var parsed))
        {
            suffix = parsed;
        }
        return (stamp, suffix);
    }
}
