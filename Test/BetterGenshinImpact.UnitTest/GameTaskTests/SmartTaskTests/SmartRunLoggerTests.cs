using System.Text.RegularExpressions;
using BetterGenshinImpact.GameTask.SmartTask;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 运行日志目录创建、JSONL 追加、截图保存与运行目录轮换的纯逻辑测试，全部在临时目录内完成。
/// </summary>
public sealed class SmartRunLoggerTests
{
    /// <summary>
    /// 运行目录名：yyyyMMdd-HHmmss，重名时追加 -N 后缀。
    /// </summary>
    private static readonly Regex RunDirectoryNamePattern = new(@"^\d{8}-\d{6}(?:-\d+)?$");

    /// <summary>
    /// 创建唯一的临时根目录，测试结束后由调用方清理。
    /// </summary>
    private static string CreateTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "bgi-smart-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    [Fact]
    public void Constructor_CreatesRunDirectoryWithTimestampName()
    {
        var root = CreateTempRoot();
        try
        {
            using var logger = new SmartRunLogger(root);

            Assert.True(Directory.Exists(logger.RunDirectory));
            Assert.Equal(root, Path.GetDirectoryName(logger.RunDirectory));
            Assert.Matches(RunDirectoryNamePattern, Path.GetFileName(logger.RunDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LogStep_AppendsJsonLinesWithoutBom()
    {
        var root = CreateTempRoot();
        try
        {
            var logger = new SmartRunLogger(root);
            logger.LogStep(new SmartLogEntry(1, "界面=MainUi", null, "read_commissions({})", "成功 ok：完成", 0.5));
            logger.LogStep(new SmartLogEntry(2, "界面=Talk", "{\"tool\":\"auto_dialogue\"}", "auto_dialogue({})", "成功 ended：结束", 3.25));

            // 释放写入器后再读取日志文件（运行期间写入器持有文件句柄）
            logger.Dispose();
            var logPath = Path.Combine(logger.RunDirectory, "decisions.jsonl");
            Assert.True(File.Exists(logPath));

            // 首字节不是 UTF-8 BOM
            var bytes = File.ReadAllBytes(logPath);
            Assert.NotEqual(0xEF, bytes[0]);
            Assert.Equal((byte)'{', bytes[0]);

            var lines = File.ReadAllLines(logPath);
            Assert.Equal(2, lines.Length);

            var first = JObject.Parse(lines[0]);
            Assert.Equal(1, first["Step"]!.Value<int>());
            Assert.Equal("界面=MainUi", first["ObservationSummary"]!.Value<string>());
            Assert.Equal(JTokenType.Null, first["LlmReply"]!.Type);
            Assert.Equal("read_commissions({})", first["Decision"]!.Value<string>());
            Assert.Equal("成功 ok：完成", first["ToolResult"]!.Value<string>());
            Assert.Equal(0.5, first["ElapsedSeconds"]!.Value<double>());

            var second = JObject.Parse(lines[1]);
            Assert.Equal(2, second["Step"]!.Value<int>());
            Assert.Equal("{\"tool\":\"auto_dialogue\"}", second["LlmReply"]!.Value<string>());
            Assert.Equal(3.25, second["ElapsedSeconds"]!.Value<double>());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SaveScreenshot_WritesStepNamedJpeg()
    {
        var root = CreateTempRoot();
        try
        {
            using var logger = new SmartRunLogger(root);
            byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02];

            logger.SaveScreenshot(7, jpeg);

            var path = Path.Combine(logger.RunDirectory, "007.jpg");
            Assert.True(File.Exists(path));
            Assert.Equal(jpeg, File.ReadAllBytes(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Constructor_SameSecond_CreatesSuffixedDirectories()
    {
        var root = CreateTempRoot();
        try
        {
            // 同一秒内连续创建两个运行目录，重名时追加后缀而不是复用目录
            using var first = new SmartRunLogger(root);
            using var second = new SmartRunLogger(root);

            Assert.NotEqual(first.RunDirectory, second.RunDirectory);
            Assert.True(Directory.Exists(first.RunDirectory));
            Assert.True(Directory.Exists(second.RunDirectory));
            Assert.Matches(@"-\d+$", Path.GetFileName(second.RunDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Constructor_RetainsOnlyLatestTenRunDirectories()
    {
        var root = CreateTempRoot();
        try
        {
            // 无关目录不应被清理
            var unrelated = Path.Combine(root, "other");
            Directory.CreateDirectory(unrelated);

            SmartRunLogger? last = null;
            for (var i = 0; i < 12; i++)
            {
                using var logger = new SmartRunLogger(root);
                last = logger;
            }

            var runDirectories = Directory.GetDirectories(root)
                .Where(path => path != unrelated)
                .Select(Path.GetFileName)
                .ToList();

            Assert.Equal(10, runDirectories.Count);
            Assert.All(runDirectories, name => Assert.Matches(RunDirectoryNamePattern, name!));
            Assert.Contains(Path.GetFileName(last!.RunDirectory), runDirectories);
            Assert.True(Directory.Exists(last!.RunDirectory));
            Assert.True(Directory.Exists(unrelated));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Dispose_ThenLogStep_ThrowsObjectDisposedException()
    {
        var root = CreateTempRoot();
        try
        {
            var logger = new SmartRunLogger(root);
            logger.Dispose();

            Assert.Throws<ObjectDisposedException>(() =>
                logger.LogStep(new SmartLogEntry(1, "", null, null, "", 0)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
