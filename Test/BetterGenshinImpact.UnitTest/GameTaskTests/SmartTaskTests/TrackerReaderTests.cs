using BetterGenshinImpact.GameTask.SmartTask;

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
}
