using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.AutoWonderland;

/// <summary>
/// 归一化坐标（[0, 1]）下的单条 OCR 文本结果，彻底避免硬编码分辨率或 DPI 像素坐标。
/// </summary>
public sealed record WonderlandOcrItem(
    string Text,
    double CenterX,
    double CenterY,
    double Width = 0,
    double Height = 0);

/// <summary>
/// 奇域活动页或专题页识别到的单个候选关卡卡片。
/// </summary>
public sealed record WonderlandStageCard(
    string Name,
    double CenterX,
    double CenterY,
    int PreferenceScore);

/// <summary>
/// 从千星奇域活动页 OCR 提炼出的当前总积分、三条任务进度与底部可见活动卡片快照。
/// </summary>
public sealed record WonderlandProgressSnapshot(
    string ActivityTitle,
    int? CurrentScore,
    int? MaxScore,
    int? DailyCurrent,
    int? DailyTarget,
    int? RoomCurrent,
    int? RoomTarget,
    int? DistinctCurrent,
    int? DistinctTarget,
    IReadOnlyList<WonderlandStageCard> VisibleCards);

/// <summary>
/// 千星奇域界面内可语义定位的按钮类别。
/// </summary>
public enum WonderlandButtonKind
{
    /// <summary>查看奖励按钮。</summary>
    ViewRewards,
    /// <summary>前往奇域专题按钮。</summary>
    GoToTopic,
    /// <summary>奇域收藏按钮。</summary>
    Favorites,
    /// <summary>搜索奇域按钮。</summary>
    SearchStage,
    /// <summary>前往大厅按钮（奇域详情页进入大厅/房间准备页）。</summary>
    GoToLobby,
    /// <summary>创建房间按钮。</summary>
    CreateRoom,
    /// <summary>返回房间按钮（详情页存在既有房间时出现）。</summary>
    ReturnToRoom,
    /// <summary>返回提瓦特按钮（局内/大厅 ESC 菜单中的离开入口）。</summary>
    BackToTeyvat,
    /// <summary>单人游玩按钮。</summary>
    SoloPlay,
    /// <summary>开始游戏/开始挑战/开始匹配按钮。</summary>
    StartMatch,
    /// <summary>离开/退出关卡或返回大厅按钮。</summary>
    ExitStage,
    /// <summary>确认/继续结算按钮。</summary>
    ConfirmOrContinue,
    /// <summary>领取奖励按钮。</summary>
    ClaimRewards
}

/// <summary>
/// 稀疏多模态 LLM 视觉兜底返回的安全受控动作。
/// </summary>
public sealed record WonderlandLlmAction(
    string Action,
    double X,
    double Y,
    string? Key,
    string? Reason);

/// <summary>
/// 千星奇域活动页解析、进度判定、按钮定位、选图决策与 LLM 动作校验的纯逻辑引擎（无 UI/IO 依赖）。
/// </summary>
public static class WonderlandEventParser
{
    private static readonly Regex RatioRegex = new(@"(?<!\d)(\d{1,4})\s*/\s*(\d{1,4})(?!\d)", RegexOptions.Compiled);
    private static readonly Regex FenceRegex = new(@"```(?:json)?", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex StatsLikeRegex = new(@"^[\d.,\s/%+万千秒分钟小时天:]+$", RegexOptions.Compiled);

    private static readonly HashSet<string> AllowedLlmActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "click", "press_key", "wait", "done", "abort"
    };

    private static readonly HashSet<string> AllowedLlmKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ESC", "SPACE", "ENTER", "F", "E", "Q", "W", "A", "S", "D"
    };

    private static readonly string[] IgnoredCardExactOrContains =
    [
        "前往奇域专题", "奇域收藏", "搜索奇域", "查看奖励", "进行中", "已完成", "领取奖励",
        "UID", "暖冬欢趣", "完成以下", "活动奇域", "第一人称射击", "模拟经营", "休闲益智",
        "情景观赏", "玩法剩余时间", "切换下一阶段", "最终奖励", "千星奇域", "返回提瓦特",
        "珍赏见闻", "绮衣珍赏", "见闻", "换装", "装扮",
        "前往大厅", "进入大厅", "好评", "推荐", "单人游玩", "创建房间", "开始游戏", "准备",
        "房间", "返回房间", "组队招募", "更换关卡", "允许加入房间", "复制邀请码"
    ];

    private static readonly HashSet<string> IgnoredCategoryTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "塔防", "模拟经营", "休闲益智", "经典", "情景观赏", "第一人称射击", "动作", "冒险",
        "解谜", "竞速", "策略", "派对", "多人", "单人", "对战", "合作", "射击", "益智", "休闲",
        "建造", "生存", "跑酷", "音游", "卡牌", "RPG", "Q", "E"
    };

    private static readonly string[] HighPreferenceCardKeywords =
    [
        "名片", "漂流瓶", "盲盒", "挂机", "休闲", "观赏", "经营", "钓鱼", "猜", "签到", "拍照", "闲趣"
    ];

    private static readonly string[] LowPreferenceCardKeywords =
    [
        "枪火", "射击", "百波", "无尽", "地牢", "对抗", "PVP", "大乱斗", "竞速"
    ];

    private static readonly string[] MultiplayerRequiredKeywords =
    [
        "至少需要2名", "至少需要 2 名", "人数不足", "需要更多玩家", "无法单人", "需多人", "至少2人", "至少 2 人",
        "匹配人数不足", "当前人数无法开始"
    ];

    /// <summary>
    /// 绝不允许自动点击的危险或破坏性按钮关键词（防止「退出」误点「退出游戏/退出登录」等）。
    /// </summary>
    private static readonly string[] DangerousButtonKeywords =
    [
        "退出游戏", "退出登录", "关闭游戏", "退出程序", "注销", "删除", "举报", "充值", "商城", "解散房间", "取消"
    ];

    /// <summary>
    /// 关卡自然结算界面特征关键词（命中后可立即收尾，无需干等最低停留秒数）。
    /// </summary>
    private static readonly string[] SettlementKeywords =
    [
        "挑战结束", "游戏结束", "挑战成功", "挑战失败", "游玩结束", "结算", "本次得分", "再玩一次", "再来一局", "返回大厅", "离开奇域"
    ];

    /// <summary>
    /// 从整屏 OCR 条目解析千星奇域活动页的总积分、三条任务进度和底部可见活动奇域卡片。
    /// </summary>
    public static WonderlandProgressSnapshot ParseActivityPage(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0)
        {
            return new WonderlandProgressSnapshot(string.Empty, null, null, null, null, null, null, null, null, []);
        }

        // 1. 提取活动标题（左上区域或右侧主标题区）
        var title = ExtractActivityTitle(items);

        // 2. 提取右上总积分（如 0 / 1200，要求上限 >= 100 且不带时间单位）
        int? curScore = null;
        int? maxScore = null;
        foreach (var item in items.Where(i => i.CenterX >= 0.45 && i.CenterY <= 0.44))
        {
            var ratio = TryParseCountRatio(item.Text, minTarget: 100, maxTarget: 9999);
            if (ratio != null)
            {
                curScore = ratio.Value.Current;
                maxScore = ratio.Value.Target;
                break;
            }
        }

        // 3. 解析右侧三条任务进度（每日游玩 / 房间或组队 / 不同活动奇域）
        var rightTaskItems = items.Where(i => i.CenterX >= 0.42 && i.CenterY >= 0.34 && i.CenterY <= 0.78).ToList();
        var (dailyCur, dailyTarget) = FindTaskRatio(rightTaskItems, text =>
            text.Contains("游玩", StringComparison.Ordinal)
            && !text.Contains("房间", StringComparison.Ordinal)
            && !text.Contains("组队", StringComparison.Ordinal)
            && !text.Contains("不同", StringComparison.Ordinal)
            && !text.Contains("时长", StringComparison.Ordinal)
            && !text.Contains("分钟", StringComparison.Ordinal), maxTarget: 20);

        var (roomCur, roomTarget) = FindTaskRatio(rightTaskItems, text =>
            (text.Contains("房间", StringComparison.Ordinal) || text.Contains("组队", StringComparison.Ordinal))
            && !text.Contains("时长", StringComparison.Ordinal)
            && !text.Contains("分钟", StringComparison.Ordinal), maxTarget: 20);

        var (distinctCur, distinctTarget) = FindTaskRatio(rightTaskItems, text =>
            text.Contains("不同", StringComparison.Ordinal)
            && (text.Contains("奇域", StringComparison.Ordinal) || text.Contains("活动", StringComparison.Ordinal) || text.Contains("游玩", StringComparison.Ordinal)),
            maxTarget: 30);

        // 4. 提取底部可见活动奇域卡片
        var cards = ExtractCards(items, minY: 0.68, maxY: 0.96);
        return new WonderlandProgressSnapshot(
            title, curScore, maxScore,
            dailyCur, dailyTarget,
            roomCur, roomTarget,
            distinctCur, distinctTarget,
            cards);
    }

    /// <summary>
    /// 从奇域专题页或搜索结果页提取候选奇域卡片列表。
    /// </summary>
    public static IReadOnlyList<WonderlandStageCard> ParseStageListPage(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0)
        {
            return [];
        }

        return ExtractCards(items, minY: 0.16, maxY: 0.94);
    }

    /// <summary>
    /// 判断当前画面是否处于千星奇域活动奇域挑战页（显式排除精选首页、换装页与详情/准备页）。
    /// </summary>
    public static bool IsActivityPage(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0)
        {
            return false;
        }

        // 显式排除房间界面、奇域详情页与房间准备页，避免把二级弹窗误认成活动主页
        if (IsRoomScreen(items)
            || items.Any(i => i.Text.Contains("前往大厅", StringComparison.Ordinal)
                              || i.Text.Contains("进入大厅", StringComparison.Ordinal)
                              || i.Text.Contains("创建房间", StringComparison.Ordinal)
                              || i.Text.Contains("返回房间", StringComparison.Ordinal)
                              || i.Text.Contains("组队招募", StringComparison.Ordinal)
                              || i.Text.Contains("单人游玩", StringComparison.Ordinal)
                              || i.Text.Contains("开始游戏", StringComparison.Ordinal)))
        {
            return false;
        }

        var hasTopic = items.Any(i => i.Text.Contains("前往奇域专题", StringComparison.Ordinal));
        var hasViewRewards = items.Any(i => i.Text.Contains("查看奖励", StringComparison.Ordinal));
        var hasEventKeyword = items.Any(i => i.Text.Contains("活动奇域", StringComparison.Ordinal));
        var isCosmeticPage = items.Any(i => i.Text.Contains("绮衣珍赏", StringComparison.Ordinal));

        if (isCosmeticPage && !hasTopic)
        {
            return false;
        }

        if (hasTopic)
        {
            return true;
        }

        if (hasViewRewards && hasEventKeyword)
        {
            return true;
        }

        if (hasViewRewards)
        {
            var parsed = ParseActivityPage(items);
            var hasAnyTask = parsed.DailyTarget.HasValue || parsed.RoomTarget.HasValue || parsed.DistinctTarget.HasValue;
            if (hasAnyTask && parsed.VisibleCards.Count >= 2)
            {
                var minX = parsed.VisibleCards.Min(c => c.CenterX);
                var maxX = parsed.VisibleCards.Max(c => c.CenterX);
                return maxX - minX >= 0.20;
            }
        }

        return false;
    }

    /// <summary>
    /// 判断当前画面是否处于千星奇域房间界面（准备区/等候区/更换关卡/允许加入房间等）。
    /// </summary>
    public static bool IsRoomScreen(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0)
        {
            return false;
        }

        string[] roomKeywords =
        [
            "准备区", "等候区", "允许加入房间", "复制邀请码", "更换关卡", "请先加入准备区", "加入准备区"
        ];

        return items.Any(i => roomKeywords.Any(kw => i.Text.Contains(kw, StringComparison.Ordinal)));
    }

    /// <summary>
    /// 判断当前画面是否处于奇域详情二级页（不含房间界面）。
    /// </summary>
    public static bool IsStageDetailPage(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0 || IsRoomScreen(items))
        {
            return false;
        }

        string[] detailKeywords =
        [
            "前往大厅", "进入大厅", "前往奇域大厅", "创建房间", "组队招募", "返回房间", "单人游玩"
        ];

        return items.Any(i => detailKeywords.Any(kw => i.Text.Contains(kw, StringComparison.Ordinal)));
    }

    /// <summary>
    /// 判断房间界面中是否仍需点击准备区空槽位加入准备区。
    /// </summary>
    public static bool NeedsJoinReadySlot(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0)
        {
            return false;
        }

        if (items.Any(i => i.Text.Contains("请先加入准备区", StringComparison.Ordinal)
                           || i.Text.Contains("加入准备区", StringComparison.Ordinal)))
        {
            return true;
        }

        var readyItem = items
            .Where(i => i.Text.Contains("准备区", StringComparison.Ordinal))
            .OrderBy(i => i.CenterY)
            .FirstOrDefault();
        if (readyItem == null)
        {
            return false;
        }

        var selfRatio = TryParseCountRatio(readyItem.Text, minTarget: 1, maxTarget: 16);
        if (selfRatio != null)
        {
            return selfRatio.Value.Current == 0;
        }

        var nearby = items
            .Where(i => !ReferenceEquals(i, readyItem)
                        && Math.Abs(i.CenterY - readyItem.CenterY) <= 0.03
                        && i.CenterX >= readyItem.CenterX - 0.02
                        && i.CenterX <= readyItem.CenterX + 0.18)
            .OrderBy(i => Math.Abs(i.CenterX - readyItem.CenterX) + Math.Abs(i.CenterY - readyItem.CenterY));

        foreach (var candidate in nearby)
        {
            var ratio = TryParseCountRatio(candidate.Text, minTarget: 1, maxTarget: 16);
            if (ratio != null)
            {
                return ratio.Value.Current == 0;
            }
        }

        return false;
    }

    /// <summary>
    /// 计算房间界面「准备区」第 1 个开放槽位的归一化点击坐标。
    /// </summary>
    public static (double X, double Y) GetReadySlotClickPoint(IReadOnlyList<WonderlandOcrItem> items)
    {
        var readyItem = items?
            .Where(i => i.CenterY <= 0.35 && i.CenterX >= 0.25 && i.CenterX <= 0.55
                        && i.Text.Contains("准备区", StringComparison.Ordinal))
            .OrderBy(i => i.CenterY)
            .FirstOrDefault()
            ?? items?
                .Where(i => i.Text.Contains("准备区", StringComparison.Ordinal))
                .OrderBy(i => i.CenterY)
                .FirstOrDefault();

        if (readyItem != null)
        {
            return (
                Math.Clamp(readyItem.CenterX + 0.045, 0.35, 0.46),
                Math.Clamp(readyItem.CenterY + 0.135, 0.24, 0.35));
        }

        // 基于 1920x1080 实机房间界面第 1 开放槽位中心兜底
        return (0.40, 0.29);
    }

    /// <summary>
    /// 计算房间界面右上角门型退出房间图标的归一化点击坐标。
    /// </summary>
    public static (double X, double Y) GetExitRoomClickPoint(IReadOnlyList<WonderlandOcrItem> items)
    {
        var collapseItem = items?.FirstOrDefault(i =>
            i.CenterX >= 0.78 && i.CenterY <= 0.15
            && string.Equals(i.Text.Replace(" ", string.Empty), "收起", StringComparison.Ordinal));

        if (collapseItem != null)
        {
            return (
                Math.Clamp(collapseItem.CenterX + 0.075, 0.92, 0.97),
                Math.Clamp(collapseItem.CenterY, 0.04, 0.12));
        }

        // 基于 1920x1080 实机房间界面右上角门型退出图标中心兜底
        return (0.960, 0.075);
    }

    /// <summary>
    /// 按位置查找「领取」类按钮（仅精确匹配，排除「已领取」「进行中」）。taskAreaOnly=true 时仅找活动页右侧任务行的领取按钮。
    /// </summary>
    public static WonderlandOcrItem? FindClaimButton(IReadOnlyList<WonderlandOcrItem> items, bool taskAreaOnly)
    {
        if (items == null || items.Count == 0)
        {
            return null;
        }

        string[] exact = ["领取", "可领取", "一键领取", "全部领取", "领取奖励"];
        return items
            .Where(i => !taskAreaOnly || (i.CenterX >= 0.70 && i.CenterY >= 0.30 && i.CenterY <= 0.80))
            .Where(i => exact.Contains(i.Text.Replace(" ", string.Empty), StringComparer.Ordinal))
            .OrderBy(i => i.CenterY)
            .FirstOrDefault();
    }

    /// <summary>
    /// 格式化单个进度快照（积分/每日/房间/不同奇域），用于日志核验。
    /// </summary>
    public static string FormatProgress(WonderlandProgressSnapshot p)
        => $"积分 {FormatRatio(p.CurrentScore, p.MaxScore)}，每日 {FormatRatio(p.DailyCurrent, p.DailyTarget)}，房间 {FormatRatio(p.RoomCurrent, p.RoomTarget)}，不同奇域 {FormatRatio(p.DistinctCurrent, p.DistinctTarget)}";

    /// <summary>
    /// 格式化前后两次进度对比（a→b），用于每局与总核验日志。
    /// </summary>
    public static string FormatProgressDiff(WonderlandProgressSnapshot before, WonderlandProgressSnapshot after)
        => $"积分 {FormatRatio(before.CurrentScore, before.MaxScore)}→{FormatRatio(after.CurrentScore, after.MaxScore)}，"
           + $"每日 {FormatRatio(before.DailyCurrent, before.DailyTarget)}→{FormatRatio(after.DailyCurrent, after.DailyTarget)}，"
           + $"房间 {FormatRatio(before.RoomCurrent, before.RoomTarget)}→{FormatRatio(after.RoomCurrent, after.RoomTarget)}，"
           + $"不同奇域 {FormatRatio(before.DistinctCurrent, before.DistinctTarget)}→{FormatRatio(after.DistinctCurrent, after.DistinctTarget)}";

    private static string FormatRatio(int? current, int? target)
        => $"{current?.ToString() ?? "?"}/{target?.ToString() ?? "?"}";

    /// <summary>
    /// 判断当前活动进度是否已全部达标（总积分满额，或所有已识别子任务均达标）。
    /// </summary>
    public static bool IsGoalSatisfied(WonderlandProgressSnapshot progress)
    {
        if (progress.MaxScore is > 0 && progress.CurrentScore >= progress.MaxScore)
        {
            return true;
        }

        var checkedAny = false;
        if (progress.DailyTarget is > 0 && progress.DailyCurrent.HasValue)
        {
            checkedAny = true;
            if (progress.DailyCurrent.Value < progress.DailyTarget.Value)
            {
                return false;
            }
        }

        if (progress.RoomTarget is > 0 && progress.RoomCurrent.HasValue)
        {
            checkedAny = true;
            if (progress.RoomCurrent.Value < progress.RoomTarget.Value)
            {
                return false;
            }
        }

        if (progress.DistinctTarget is > 0 && progress.DistinctCurrent.HasValue)
        {
            checkedAny = true;
            if (progress.DistinctCurrent.Value < progress.DistinctTarget.Value)
            {
                return false;
            }
        }

        return checkedAny;
    }

    /// <summary>
    /// 比较挑战前后两次活动页快照，判断任一进度指标是否严格增长。
    /// </summary>
    public static bool HasProgressAdvanced(WonderlandProgressSnapshot before, WonderlandProgressSnapshot after)
    {
        if (after.CurrentScore.HasValue && before.CurrentScore.HasValue && after.CurrentScore > before.CurrentScore)
        {
            return true;
        }

        if (after.DailyCurrent.HasValue && before.DailyCurrent.HasValue && after.DailyCurrent > before.DailyCurrent)
        {
            return true;
        }

        if (after.RoomCurrent.HasValue && before.RoomCurrent.HasValue && after.RoomCurrent > before.RoomCurrent)
        {
            return true;
        }

        return after.DistinctCurrent.HasValue && before.DistinctCurrent.HasValue && after.DistinctCurrent > before.DistinctCurrent;
    }

    /// <summary>
    /// 是否仍需游玩「不同」的活动奇域。
    /// </summary>
    public static bool NeedsDistinctStages(WonderlandProgressSnapshot progress)
        => progress.DistinctCurrent.HasValue && progress.DistinctTarget.HasValue && progress.DistinctCurrent < progress.DistinctTarget;

    /// <summary>
    /// 是否仍需「房间或组队」模式游玩。
    /// </summary>
    public static bool NeedsRoomPlay(WonderlandProgressSnapshot progress)
        => progress.RoomCurrent.HasValue && progress.RoomTarget.HasValue && progress.RoomCurrent < progress.RoomTarget;

    /// <summary>
    /// 按语义关键词优先级匹配按钮，精确匹配优先于包含匹配，避免误点任务描述文本。
    /// </summary>
    public static WonderlandOcrItem? FindButton(IReadOnlyList<WonderlandOcrItem> items, WonderlandButtonKind kind)
    {
        if (items == null || items.Count == 0)
        {
            return null;
        }

        var keywords = GetButtonKeywords(kind);
        var safeItems = items
            .Where(i =>
            {
                var compact = i.Text.Replace(" ", string.Empty);
                return !DangerousButtonKeywords.Any(d => compact.Contains(d, StringComparison.OrdinalIgnoreCase));
            })
            .ToList();
        if (safeItems.Count == 0)
        {
            return null;
        }

        // 1. 优先精确匹配（去除空格后完全相等）
        foreach (var kw in keywords)
        {
            var exact = safeItems.FirstOrDefault(i =>
                string.Equals(i.Text.Replace(" ", string.Empty), kw, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
            {
                return exact;
            }
        }

        // 2. 次选短文本包含匹配（避免误点长句任务描述）
        foreach (var kw in keywords)
        {
            var partial = safeItems.FirstOrDefault(i =>
            {
                var t = i.Text.Replace(" ", string.Empty);
                return t.Length <= kw.Length + 6 && t.Contains(kw, StringComparison.OrdinalIgnoreCase);
            });
            if (partial != null)
            {
                return partial;
            }
        }

        return null;
    }

    /// <summary>
    /// 判断当前画面是否已进入关卡自然结算界面（速通图提前结算时可立即点击退出，无需干等最低停留秒数）。
    /// </summary>
    public static bool IsSettlementScreen(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0)
        {
            return false;
        }

        return items.Any(i =>
        {
            var compact = i.Text.Replace(" ", string.Empty);
            return SettlementKeywords.Any(kw => compact.Contains(kw, StringComparison.OrdinalIgnoreCase));
        });
    }

    /// <summary>
    /// 检测当前画面是否提示该奇域必须多人才能开始。
    /// </summary>
    public static bool IsMultiplayerRequiredNotice(IReadOnlyList<WonderlandOcrItem> items)
    {
        if (items == null || items.Count == 0)
        {
            return false;
        }

        return items.Any(i => MultiplayerRequiredKeywords.Any(kw => i.Text.Contains(kw, StringComparison.Ordinal)));
    }

    /// <summary>
    /// 从候选奇域卡片中挑选下一局最优目标（过滤黑名单，按去重需求/优先关键词/已验证列表/类型偏好排序）。
    /// </summary>
    public static WonderlandStageCard? PickNextCandidateStage(
        IReadOnlyList<WonderlandStageCard> cards,
        WonderlandActivityMemory? memory,
        IReadOnlyList<string>? preferredKeywords,
        bool needDistinct)
    {
        if (cards == null || cards.Count == 0)
        {
            return null;
        }

        var blocked = memory?.BlockedStages ?? [];
        var played = memory?.PlayedStages ?? [];
        var verified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (memory != null)
        {
            verified.UnionWith(memory.VerifiedSoloRoomStages);
            verified.UnionWith(memory.VerifiedSoloStages);
        }

        var keywords = preferredKeywords?
            .Select(k => k.Trim())
            .Where(k => !string.IsNullOrEmpty(k))
            .ToArray() ?? [];

        var candidates = cards
            .Where(c => !string.IsNullOrWhiteSpace(c.Name) && !ContainsNormalized(blocked, c.Name))
            .Where(c => !needDistinct || !ContainsNormalized(played, c.Name))
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(c => keywords.Any(kw => c.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)) ? 1 : 0)
            .ThenByDescending(c => !needDistinct && ContainsNormalized(verified, c.Name) ? 1 : 0)
            .ThenByDescending(c => c.PreferenceScore)
            .ThenBy(c => c.CenterX)
            .FirstOrDefault();
    }

    /// <summary>
    /// 解析多模态 LLM 返回的 JSON 动作指令，严格限制动作类型、坐标范围与按键白名单。
    /// </summary>
    public static WonderlandLlmAction? ParseLlmAction(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply))
        {
            return null;
        }

        var cleaned = FenceRegex.Replace(reply, string.Empty).Trim();
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            var obj = JObject.Parse(cleaned[start..(end + 1)]);
            var action = obj["action"]?.Value<string>()?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(action) || !AllowedLlmActions.Contains(action))
            {
                return null;
            }

            var x = obj["x"]?.Value<double>() ?? 0.5;
            var y = obj["y"]?.Value<double>() ?? 0.5;
            if (double.IsNaN(x) || double.IsInfinity(x)) x = 0.5;
            if (double.IsNaN(y) || double.IsInfinity(y)) y = 0.5;
            x = Math.Clamp(x, 0.02, 0.98);
            y = Math.Clamp(y, 0.02, 0.98);

            string? key = null;
            if (string.Equals(action, "press_key", StringComparison.OrdinalIgnoreCase))
            {
                var rawKey = obj["key"]?.Value<string>()?.Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(rawKey) || !AllowedLlmKeys.Contains(rawKey))
                {
                    return null;
                }

                key = rawKey;
            }

            var reason = obj["reason"]?.Value<string>()?.Trim();
            return new WonderlandLlmAction(action, x, y, key, string.IsNullOrWhiteSpace(reason) ? null : reason);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 归一化奇域名称或活动标题（去空白与常见标点），便于记忆库稳定去重。
    /// </summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return string.Empty;
        }

        var chars = name.Trim()
            .Where(ch => !char.IsWhiteSpace(ch) && ch is not ('：' or ':' or '「' or '」' or '『' or '』' or '《' or '》' or '"' or '\'' or '·' or '-' or '—'))
            .ToArray();
        return new string(chars).ToLowerInvariant();
    }

    private static string ExtractActivityTitle(IReadOnlyList<WonderlandOcrItem> items)
    {
        static bool IsValidTitle(string text)
        {
            var t = text.Trim();
            return t.Length is >= 4 and <= 16
                   && !StatsLikeRegex.IsMatch(t)
                   && !t.Contains('%')
                   && !t.EndsWith("万", StringComparison.Ordinal)
                   && !t.Contains("剩余时间", StringComparison.Ordinal)
                   && !t.Contains("搜索奇域", StringComparison.Ordinal)
                   && !t.Contains("/", StringComparison.Ordinal);
        }

        var rightTitle = items
            .Where(i => i.CenterX >= 0.44 && i.CenterX <= 0.78 && i.CenterY >= 0.10 && i.CenterY <= 0.25)
            .Where(i => IsValidTitle(i.Text))
            .OrderBy(i => i.CenterY)
            .Select(i => i.Text.Trim())
            .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rightTitle))
        {
            return rightTitle;
        }

        return items
            .Where(i => i.CenterX <= 0.35 && i.CenterY <= 0.12)
            .Where(i => IsValidTitle(i.Text))
            .Select(i => i.Text.Trim())
            .FirstOrDefault() ?? "默认奇域活动";
    }

    private static (int? Current, int? Target) FindTaskRatio(
        IReadOnlyList<WonderlandOcrItem> items,
        Func<string, bool> matchesDesc,
        int maxTarget)
    {
        var descItem = items.FirstOrDefault(i => matchesDesc(i.Text));
        if (descItem == null)
        {
            return (null, null);
        }

        // 先尝试从描述自身文本提取
        var selfRatio = TryParseCountRatio(descItem.Text, minTarget: 1, maxTarget: maxTarget);
        if (selfRatio != null)
        {
            return (selfRatio.Value.Current, selfRatio.Value.Target);
        }

        // 再在同行或紧邻下一行搜索独立的 "0/3"、"0/6"
        var nearby = items
            .Where(i => !ReferenceEquals(i, descItem))
            .Where(i => i.CenterY >= descItem.CenterY - 0.025 && i.CenterY <= descItem.CenterY + 0.055)
            .OrderBy(i => Math.Abs(i.CenterY - descItem.CenterY))
            .ThenBy(i => Math.Abs(i.CenterX - descItem.CenterX));

        foreach (var candidate in nearby)
        {
            var ratio = TryParseCountRatio(candidate.Text, minTarget: 1, maxTarget: maxTarget);
            if (ratio != null)
            {
                return (ratio.Value.Current, ratio.Value.Target);
            }
        }

        return (null, null);
    }

    private static (int Current, int Target)? TryParseCountRatio(string text, int minTarget, int maxTarget)
    {
        if (string.IsNullOrWhiteSpace(text)
            || text.Contains("秒", StringComparison.Ordinal)
            || text.Contains("分钟", StringComparison.Ordinal)
            || text.Contains("小时", StringComparison.Ordinal))
        {
            return null;
        }

        var match = RatioRegex.Match(text);
        if (!match.Success)
        {
            return null;
        }

        if (!int.TryParse(match.Groups[1].Value, out var cur)
            || !int.TryParse(match.Groups[2].Value, out var target))
        {
            return null;
        }

        if (target < minTarget || target > maxTarget || cur < 0 || cur > target * 2)
        {
            return null;
        }

        return (cur, target);
    }

    private static List<WonderlandStageCard> ExtractCards(IReadOnlyList<WonderlandOcrItem> items, double minY, double maxY)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<WonderlandStageCard>();
        foreach (var item in items.Where(i => i.CenterY >= minY && i.CenterY <= maxY))
        {
            var name = item.Text.Trim();
            if (name.Length < 2 || name.Length > 24)
            {
                continue;
            }

            if (StatsLikeRegex.IsMatch(name) || IgnoredCategoryTags.Contains(name))
            {
                continue;
            }

            if (IgnoredCardExactOrContains.Any(bad => name.Contains(bad, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // 剔除典型热度/点赞角标（如 "2.9万"、"89.1%"）
            if (name.Contains('%') || name.EndsWith("万", StringComparison.Ordinal))
            {
                continue;
            }

            // 剔除详情页玩家评论长句（如 "细，名片类型和贴纸也很多，还是很OK的"）
            if (name.Length > 12 && (name.Contains('，') || name.Contains('。') || name.Contains('！') || name.Contains(',')))
            {
                continue;
            }

            var norm = NormalizeName(name);
            if (string.IsNullOrEmpty(norm) || !seen.Add(norm))
            {
                continue;
            }

            result.Add(new WonderlandStageCard(name, item.CenterX, item.CenterY, ScoreCardPreference(name)));
        }

        return result;
    }

    private static int ScoreCardPreference(string name)
    {
        if (HighPreferenceCardKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return 100;
        }

        if (LowPreferenceCardKeywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            return 20;
        }

        return 60;
    }

    private static string[] GetButtonKeywords(WonderlandButtonKind kind) => kind switch
    {
        WonderlandButtonKind.ViewRewards => ["查看奖励"],
        WonderlandButtonKind.GoToTopic => ["前往奇域专题"],
        WonderlandButtonKind.Favorites => ["奇域收藏"],
        WonderlandButtonKind.SearchStage => ["搜索奇域"],
        WonderlandButtonKind.GoToLobby => ["前往大厅", "进入大厅", "前往奇域大厅"],
        WonderlandButtonKind.CreateRoom => ["创建房间", "建房"],
        WonderlandButtonKind.ReturnToRoom => ["返回房间"],
        WonderlandButtonKind.BackToTeyvat => ["返回提瓦特"],
        WonderlandButtonKind.SoloPlay => ["单人游玩", "单人挑战", "单人开始", "开始游玩"],
        WonderlandButtonKind.StartMatch => ["开始游戏", "开始挑战", "开始匹配", "立即开始", "准备就绪", "准备"],
        WonderlandButtonKind.ExitStage => ["返回大厅", "离开奇域", "退出游玩", "退出关卡", "退出挑战", "放弃挑战", "返回奇域", "离开房间", "退出房间", "退出"],
        WonderlandButtonKind.ConfirmOrContinue => ["继续", "确定", "确认", "我知道了", "点击空白区域继续", "点击任意位置继续"],
        WonderlandButtonKind.ClaimRewards => ["一键领取", "全部领取", "领取奖励", "领取"],
        _ => []
    };

    private static bool ContainsNormalized(IEnumerable<string> list, string target)
    {
        var norm = NormalizeName(target);
        return list.Any(item => string.Equals(NormalizeName(item), norm, StringComparison.OrdinalIgnoreCase));
    }
}
