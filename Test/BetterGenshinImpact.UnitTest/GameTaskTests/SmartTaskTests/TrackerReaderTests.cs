using BetterGenshinImpact.GameTask.SmartTask;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 任务追踪文本距离解析的纯逻辑测试。
/// </summary>
public sealed class TrackerReaderTests
{
    [Fact]
    public void ParseDistance_TextWithDistance_ReturnsMeters()
    {
        Assert.Equal(120d, TrackerReader.ParseDistance("任务 距离 120m"));
    }

    [Fact]
    public void ParseDistance_DecimalDistance_ReturnsDecimal()
    {
        Assert.Equal(15.5d, TrackerReader.ParseDistance("15.5m"));
    }

    [Fact]
    public void ParseDistance_NoDistance_ReturnsNull()
    {
        Assert.Null(TrackerReader.ParseDistance("无"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseDistance_EmptyText_ReturnsNull(string? text)
    {
        Assert.Null(TrackerReader.ParseDistance(text));
    }

    [Fact]
    public void ParseDistance_MultipleDistances_ReturnsFirst()
    {
        // 合并多行 OCR 文本时可能存在多个“数字+m”，按出现顺序取首个（任务距离通常在最上方）
        Assert.Equal(120d, TrackerReader.ParseDistance("距离 120m 高度 30m"));
    }

    [Fact]
    public void ParseDistance_WhitespaceBeforeUnit_ReturnsValue()
    {
        Assert.Equal(88d, TrackerReader.ParseDistance("88 m"));
    }

    [Fact]
    public void ParseDistance_TextWithoutUnitSuffix_ReturnsNull()
    {
        Assert.Null(TrackerReader.ParseDistance("120 米"));
    }

    [Fact]
    public void ComputeTrackerArea_UsesLegacyVerticalOffsetFromMenuOrigin()
    {
        // 旧版自动追踪取 paimonMenuRa.Y - 15 + 210（+195px）作为 OCR 顶边，不再从菜单下沿起算
        var rect = TrackerReader.ComputeTrackerArea(40, 20, 1.0);

        Assert.Equal(new Rect(40, 215, 300, 100), rect);
    }

    [Fact]
    public void ComputeTrackerArea_ScalesOffsetAndSize()
    {
        // 纵向偏移按素材缩放：10 + round(195 * 1.5) = 10 + 292 = 302（Math.Round 采用银行家舍入）
        var rect = TrackerReader.ComputeTrackerArea(30, 10, 1.5);

        Assert.Equal(new Rect(30, 302, 450, 150), rect);
    }
}
