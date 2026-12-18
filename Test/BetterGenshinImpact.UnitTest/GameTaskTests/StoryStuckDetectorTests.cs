using BetterGenshinImpact.GameTask.AutoSkip.Assist;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

/// <summary>
/// 自动剧情选项卡住检测器的纯逻辑测试：签名变化、点击计数、卡住阈值、已辅助去重与冷却。
/// </summary>
public sealed class StoryStuckDetectorTests
{
    private static readonly DateTime Start = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public void BuildSignature_TrimsAndKeepsOrder()
    {
        Assert.Equal("选项一\n选项二", StoryStuckDetector.BuildSignature([" 选项一 ", "选项二"]));
        Assert.Equal("选项二\n选项一", StoryStuckDetector.BuildSignature(["选项二", "选项一"]));
        Assert.Equal("", StoryStuckDetector.BuildSignature([]));
    }

    [Fact]
    public void ShouldAssistStuck_RequiresTwoClicksAndThreshold()
    {
        var detector = new StoryStuckDetector();
        const string signature = "选项一\n选项二";
        detector.ObserveOptions(signature, Start);

        // 没有点击或只点一次不算卡住
        Assert.False(detector.ShouldAssistStuck(5, Start.AddSeconds(10)));
        detector.RecordClick();
        Assert.False(detector.ShouldAssistStuck(5, Start.AddSeconds(10)));
        detector.RecordClick();

        // 点击两次但持续时间不足不算卡住
        Assert.False(detector.ShouldAssistStuck(5, Start.AddSeconds(4)));
        Assert.True(detector.ShouldAssistStuck(5, Start.AddSeconds(5)));
    }

    [Fact]
    public void ObserveOptions_NewSignatureResetsProgress()
    {
        var detector = new StoryStuckDetector();
        detector.ObserveOptions("A\nB", Start);
        detector.RecordClick();
        detector.RecordClick();

        detector.ObserveOptions("A\nC", Start.AddSeconds(3));
        // 新签名重新计时并清零点击次数
        Assert.Equal("A\nC", detector.CurrentSignature);
        Assert.False(detector.ShouldAssistStuck(5, Start.AddSeconds(10)));
        detector.RecordClick();
        detector.RecordClick();
        Assert.False(detector.ShouldAssistStuck(5, Start.AddSeconds(7)));
        Assert.True(detector.ShouldAssistStuck(5, Start.AddSeconds(8)));
    }

    [Fact]
    public void MarkAssisted_BlocksSameSignatureAndEnforcesCooldown()
    {
        var detector = new StoryStuckDetector();
        const string signature = "选项一\n选项二";
        detector.ObserveOptions(signature, Start);
        detector.RecordClick();
        detector.RecordClick();

        detector.MarkAssisted(signature, Start.AddSeconds(5));
        Assert.False(detector.ShouldAssistStuck(5, Start.AddSeconds(10)));
        Assert.False(detector.ShouldAssistUnmatched(signature, Start.AddSeconds(10)));

        // 冷却期内的新签名也不能立即请求
        const string other = "其他一\n其他二";
        Assert.False(detector.ShouldAssistUnmatched(other, Start.AddSeconds(20)));
        Assert.True(detector.ShouldAssistUnmatched(other, Start.AddSeconds(35)));
    }

    [Fact]
    public void ResetOptions_KeepsAssisted_DialogueResetClearsIt()
    {
        var detector = new StoryStuckDetector();
        const string signature = "选项一\n选项二";
        detector.ObserveOptions(signature, Start);
        detector.MarkAssisted(signature, Start);

        // 选项暂时消失但仍在本段对话内，不重复请求同一签名
        detector.ResetOptions();
        Assert.Null(detector.CurrentSignature);
        Assert.False(detector.ShouldAssistUnmatched(signature, Start.AddSeconds(40)));

        // 对话结束重置后可以再次请求
        detector.ResetDialogue();
        Assert.True(detector.ShouldAssistUnmatched(signature, Start.AddSeconds(40)));
    }

    [Fact]
    public void ResetOptions_DropsClickCountForCurrentSignature()
    {
        var detector = new StoryStuckDetector();
        detector.ObserveOptions("A\nB", Start);
        detector.RecordClick();
        detector.ResetOptions();

        // 重置后没有当前签名，点击不被计数，也不会判定卡住
        detector.RecordClick();
        detector.RecordClick();
        Assert.False(detector.ShouldAssistStuck(1, Start.AddSeconds(10)));
    }
}
