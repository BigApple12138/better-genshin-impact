using BetterGenshinImpact.GameTask.SmartTask;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.SmartTaskTests;

/// <summary>
/// 冒险之证委托页 OCR 文本解析的纯逻辑测试。
/// </summary>
public sealed class CommissionListParserTests
{
    /// <summary>
    /// 页面标题中的进度标签
    /// </summary>
    private const string RewardsLabel = "每日委托奖励";

    /// <summary>
    /// 已领取提示标签
    /// </summary>
    private const string ClaimedLabel = "今日奖励已领取";

    [Fact]
    public void Parse_SampleOcr_RecognizesFourCommissionsAndProgress()
    {
        // 实机委托页典型 OCR 输出：标题进度 + 4 条委托名 + 奖励信息
        string[] lines =
        [
            "每日委托奖励 0/4",
            "攀高危险",
            "临危受命",
            "鸽子、鸭子、小孩子",
            "第一及第二罪行",
            "原石 10",
            "摩拉 9075",
            "冒险阅历 60"
        ];
        var rawOcr = string.Join("\n", lines);

        var list = CommissionListParser.Parse(lines, rawOcr, RewardsLabel, ClaimedLabel);

        Assert.True(list.Recognized);
        Assert.Equal(0, list.DoneCount);
        Assert.Equal(4, list.Total);
        Assert.Equal(rawOcr, list.RawOcr);
        Assert.Equal(4, list.Entries.Count);
        Assert.Equal(
            ["攀高危险", "临危受命", "鸽子、鸭子、小孩子", "第一及第二罪行"],
            list.Entries.Select(e => e.Name).ToArray());
        // 序号从 0 递增，原始行文本保留
        Assert.Equal([0, 1, 2, 3], list.Entries.Select(e => e.Index).ToArray());
        Assert.Equal("临危受命", list.Entries[1].RawText);
    }

    [Fact]
    public void Parse_ProgressFourOfFour_RecognizedWithProgress()
    {
        var list = CommissionListParser.Parse(["每日委托奖励 4/4"], "每日委托奖励 4/4", RewardsLabel, ClaimedLabel);

        Assert.True(list.Recognized);
        Assert.Equal(4, list.DoneCount);
        Assert.Equal(4, list.Total);
        Assert.Empty(list.Entries);
    }

    [Fact]
    public void Parse_ClaimedLabel_ReturnsCompleteWithoutEntries()
    {
        var list = CommissionListParser.Parse(
            ["今日奖励已领取", "攀高危险"],
            "今日奖励已领取\n攀高危险",
            RewardsLabel,
            ClaimedLabel);

        Assert.True(list.Recognized);
        Assert.Equal(4, list.DoneCount);
        Assert.Equal(4, list.Total);
        Assert.Empty(list.Entries);
    }

    [Fact]
    public void Parse_NoLines_NotRecognized()
    {
        var list = CommissionListParser.Parse([], "", RewardsLabel, ClaimedLabel);

        Assert.False(list.Recognized);
        Assert.Empty(list.Entries);
        Assert.Equal("", list.RawOcr);
    }

    [Fact]
    public void Parse_BlankAndNoiseLines_NotRecognized()
    {
        var list = CommissionListParser.Parse(["", "   ", "---", "10:30"], "", RewardsLabel, ClaimedLabel);

        Assert.False(list.Recognized);
        Assert.Empty(list.Entries);
    }

    [Fact]
    public void Parse_FallsBackToStandaloneProgressLineAndDedupesNames()
    {
        // 标题未识别出固定标签时，退化为全量行中首个独立进度行；重复委托名只保留首次出现
        string[] lines = ["0/4", "攀高危险", "攀高危险", "临危受命"];

        var list = CommissionListParser.Parse(lines, string.Join("\n", lines), RewardsLabel, ClaimedLabel);

        Assert.True(list.Recognized);
        Assert.Equal(0, list.DoneCount);
        Assert.Equal(4, list.Total);
        Assert.Equal(["攀高危险", "临危受命"], list.Entries.Select(e => e.Name).ToArray());
        Assert.Equal([0, 1], list.Entries.Select(e => e.Index).ToArray());
    }

    [Fact]
    public void Parse_MoreThanFourCandidates_CapsAtFour()
    {
        string[] lines = ["委托一", "委托二", "委托三", "委托四", "委托五"];

        var list = CommissionListParser.Parse(lines, string.Join("\n", lines), RewardsLabel, ClaimedLabel);

        // “委托”属于排除关键词，故这里只验证 4 条上限用不含关键词的名称
        Assert.Empty(list.Entries);

        string[] names = ["攀高危险", "临危受命", "鸽子、鸭子、小孩子", "第一及第二罪行", "额外候选"];
        var capped = CommissionListParser.Parse(names, string.Join("\n", names), RewardsLabel, ClaimedLabel);

        Assert.True(capped.Recognized);
        Assert.Equal(4, capped.Entries.Count);
        Assert.Equal(["攀高危险", "临危受命", "鸽子、鸭子、小孩子", "第一及第二罪行"], capped.Entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public void Parse_EnglishLabelsWithSpacesAndCaseDifferences_Recognized()
    {
        // 英文界面奖励标签无空格、OCR 行可能带空格；按去空白且忽略大小写匹配
        var list = CommissionListParser.Parse(
            ["Daily Commission Rewards 4/4"],
            "Daily Commission Rewards 4/4",
            "DailyCommissionRewards",
            "claimed");

        Assert.True(list.Recognized);
        Assert.Equal(4, list.DoneCount);
        Assert.Equal(4, list.Total);
        Assert.Empty(list.Entries);

        // claimed 标签忽略大小写匹配（OCR 可能识别为首字母大写）
        var claimed = CommissionListParser.Parse(
            ["Claimed", "Some Commission"],
            "Claimed\nSome Commission",
            "DailyCommissionRewards",
            "claimed");

        Assert.True(claimed.Recognized);
        Assert.Equal(4, claimed.DoneCount);
        Assert.Empty(claimed.Entries);
    }

    [Fact]
    public void Parse_FrenchLabelsWithoutSpaces_Recognized()
    {
        var list = CommissionListParser.Parse(
            ["Récompensesdemissionsquotidiennes 0/4"],
            "Récompensesdemissionsquotidiennes 0/4",
            "Récompensesdemissionsquotidiennes",
            "récupérées");

        Assert.True(list.Recognized);
        Assert.Equal(0, list.DoneCount);
        Assert.Equal(4, list.Total);
        Assert.Empty(list.Entries);
    }

    [Fact]
    public void Parse_RewardsLabelLine_SkippedCaseInsensitivelyWhenExtractingEntries()
    {
        string[] lines = ["Reward Info", "Some Commission"];

        var list = CommissionListParser.Parse(lines, string.Join("\n", lines), "reward", "claimed");

        Assert.True(list.Recognized);
        Assert.Equal(["SomeCommission"], list.Entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public void Parse_WeeklyProgressBeforeDaily_UsesDailyFourProgress()
    {
        // 实机委托页顶部存在“本周砺行进度 0/5”，若 OCR 把标题和数字分行，不能把周进度当成每日委托进度
        string[] lines =
        [
            "本周砺行进度",
            "0/5",
            "每日委托奖励",
            "0/4",
            "持盾的危机",
            "临危受命"
        ];

        var list = CommissionListParser.Parse(lines, string.Join("\n", lines), RewardsLabel, ClaimedLabel);

        Assert.True(list.Recognized);
        Assert.Equal(0, list.DoneCount);
        Assert.Equal(4, list.Total);
        Assert.Equal(["持盾的危机", "临危受命"], list.Entries.Select(e => e.Name).ToArray());
    }
}
