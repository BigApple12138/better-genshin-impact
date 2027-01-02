using System;
using System.Linq;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托的确定性回退策略：LLM 不可用、超时、返回非法决策或预算耗尽时，
/// 结合任务意图分类（战斗/限时/对话/交互）与观察信号选择下一步工具。
/// </summary>
public static class SmartFallbackPolicy
{
    /// <summary>
    /// 挑战进行中且目标标记可见时必须贴近到该距离内才进入自动战斗（米），避免 8~22m 原地空放技能。
    /// </summary>
    private const double ChallengeEngageDistanceMeters = 8.0;

    /// <summary>
    /// 战斗类委托直接触发自动战斗的目标距离阈值（米）。
    /// </summary>
    private const double CombatEngageDistanceMeters = 22.0;

    /// <summary>
    /// 非战斗类委托允许响应 F 交互提示的最大目标距离（米），避免在远距离路过薄荷/晶蝶时误按 F。
    /// </summary>
    private const double InteractMaxDistanceMeters = 20.0;

    /// <summary>
    /// 追踪距离超过该阈值时优先传送到目标附近（米）。
    /// </summary>
    private const double TeleportDistanceThresholdMeters = 150.0;

    /// <summary>
    /// 赶路距离超过该阈值时在行走中自动开启冲刺（米）。
    /// </summary>
    private const double AutoSprintDistanceMeters = 35.0;

    /// <summary>
    /// 根据当前观察快照选择回退决策；无法推进时返回 null。
    /// 优先级：对话界面 → 战斗类靠近目标直接自动战斗 → 合理的 F 交互提示 → 远距离传送 → 向目标行走（按任务类型决定冲刺与是否见 F 停）→ 追踪委托/读委托页 → 返回主界面/等待。
    /// </summary>
    /// <param name="obs">当前观察快照。</param>
    /// <returns>回退决策；无法推进时为 null，由状态机判定失败。</returns>
    public static SmartDecision? Decide(GameObservation obs)
    {
        ArgumentNullException.ThrowIfNull(obs);

        // 1. 对话界面：推进对话直到结束（最优先，避免误按其他按键）
        if (obs.UiState == SmartUiState.Talk)
        {
            return new SmartDecision("auto_dialogue", new JObject(), "回退：对话界面中自动推进对话");
        }

        // 解析当前任务意图：优先使用观察快照已分类的意图，未分类时按追踪文本即时分类
        var intent = obs.TaskIntent != CommissionIntent.Unknown
            ? obs.TaskIntent
            : CommissionIntentClassifier.Classify(obs.Tracker?.Text);
        var activeTimedChallenge = CommissionIntentClassifier.IsActiveTimedChallenge(obs.Tracker?.Text);
        var distance = obs.Tracker?.DistanceMeters;

        // 2. 战斗类委托（消灭魔物、摧毁哨塔等）：已靠近目标或刚走近后直接交给自动战斗，
        //    避免在怪堆里被掉落物/薄荷的 F 提示带偏
        var fightJustTimedOut = obs.LastTool == "auto_fight" && obs.LastToolCode == "timeout";
        if (intent == CommissionIntent.Combat && !fightJustTimedOut)
        {
            // 追踪标记仍可见的“进行中挑战”（例如移动中的史莱姆气球没有距离数字）必须先朝标记走过去；
            // 普通战斗委托进入区域后即使标记仍可见也可直接开战，只有挑战态才强制先追标记
            var markerVisible = obs.Tracker?.MarkerXNormalized != null;
            var chaseMarkerFirst = markerVisible && TrackerReader.IsChallengeActive(obs.Tracker?.Text);
            var walkedToObjective = obs.LastTool == "walk_toward_objective"
                && obs.LastToolCode is "arrived" or "lost_marker" or "in_area" or "enemy_visible";
            var engageDistance = chaseMarkerFirst ? ChallengeEngageDistanceMeters : CombatEngageDistanceMeters;
            var justTrackedNewCommission = obs.LastTool == "track_commission";
            var closeEnoughToFight = (distance is { } currentDistance && currentDistance <= engageDistance)
                || (distance == null
                    && !justTrackedNewCommission
                    && !chaseMarkerFirst
                    && (walkedToObjective
                        || CommissionIntentClassifier.HasActiveCombatObjective(obs.Tracker?.Text)
                        || !markerVisible));
            if (closeEnoughToFight)
            {
                return new SmartDecision(
                    "auto_fight",
                    new JObject { ["seconds"] = 45 },
                    "回退：战斗类委托已接近目标，进入自动战斗");
            }
        }

        // 3. 主界面检测到 F 交互提示：
        //    - 战斗类与进行中的限时倒计时忽略地面 F 提示（薄荷、晶蝶、掉落物）；
        //    - 其他类型仅在距离 ≤20m 或距离未知时才触发交互，避免远距离路过采集物误停。
        var allowInteract = obs.InteractionPromptVisible
            && intent != CommissionIntent.Combat
            && !activeTimedChallenge
            && (distance == null || distance <= InteractMaxDistanceMeters);
        if (allowInteract)
        {
            return new SmartDecision("interact", new JObject(), "回退：目标附近检测到 F 交互提示");
        }

        // 4. 追踪目标距离过远、非进行中的限时挑战且尚未刚传送/正在赶路推进：传送到目标附近
        //    刚传送完（即便最近锚点距目标仍有 200~300m）或正在行走缩短距离时，不再重复传送回同一锚点
        var skipTeleport = obs.LastTool == "teleport_near_objective"
            || (obs.LastTool == "walk_toward_objective" && obs.LastToolCode == "progressed")
            || (obs.NearbyTeleports is { Count: > 0 } && distance <= 350.0);
        // 全部候选已受阻时不再无 index 传送（会回退到受阻 candidates[0] 成环）
        var hasUnfailedCandidate = obs.NearbyTeleports == null || obs.NearbyTeleports.Any(t => !t.Failed);
        if (distance > TeleportDistanceThresholdMeters && !skipTeleport && !activeTimedChallenge && hasUnfailedCandidate)
        {
            return new SmartDecision("teleport_near_objective", new JObject(), "回退：追踪目标超过 150 米，传送至附近");
        }

        // 4.5 行走被地形阻挡/丢标时，不再直线硬冲或原地环视，自动换下一个未受阻的候选传送点（绕开悬崖/河流/城墙）；
        //     若此前走本地路径未填充候选传送点且距目标仍 >30m，则重新触发传送（利用近似坐标兜底算最近锚点救回岸边）
        if (obs.LastTool == "walk_toward_objective"
            && obs.LastToolCode is "terrain_blocked" or "lost_marker"
            && !activeTimedChallenge)
        {
            if (obs.NearbyTeleports is { Count: > 0 })
            {
                var nextCandidate = obs.NearbyTeleports.FirstOrDefault(t => !t.Failed);
                if (nextCandidate != null)
                {
                    return new SmartDecision(
                        "teleport_near_objective",
                        new JObject { ["candidate_index"] = nextCandidate.Index },
                        $"回退：行走受阻，改传候选 [{nextCandidate.Index}]「{nextCandidate.Name}」绕开地形");
                }
            }
            else if (distance is > 30.0)
            {
                return new SmartDecision(
                    "teleport_near_objective",
                    new JObject(),
                    "回退：行走地形受阻且无候选传送点，尝试重新传送绕开障碍");
            }
        }

        // 5. 追踪标记可见、刚传送后虽背对标记但追踪栏已有距离，或限时挑战倒计时进行中：
        //    一律朝目标行走（技能内自带环视找紫标），绝不在倒计时里掉入第 6 条开 F1 / 切委托
        var shouldWalkAfterTeleport = obs.LastTool == "teleport_near_objective"
            && distance is > 0
            && !string.IsNullOrWhiteSpace(obs.Tracker?.Text);
        // 刚读完/追踪完且主界面左侧追踪栏已有明确追踪文本与距离（例如 92m），即使角色暂时背对紫标（MarkerXNormalized 为 null），
        // 也直接朝目标行走（技能内置环视找标），绝不掉入第 6 条在 track_commission ↔ read_commissions 间死循环
        var hasActiveTrackedDistance = obs.UiState == SmartUiState.MainUi
            && distance is > 0
            && !string.IsNullOrWhiteSpace(obs.Tracker?.Text)
            && obs.LastToolCode == "ok"
            && (obs.LastTool == "track_commission"
                || (obs.LastTool == "read_commissions" && intent != CommissionIntent.Unknown));
        if (obs.Tracker?.MarkerXNormalized != null || shouldWalkAfterTeleport || hasActiveTrackedDistance || activeTimedChallenge)
        {
            var walkArgs = new JObject { ["seconds"] = 8 };
            if (activeTimedChallenge
                || intent == CommissionIntent.TimedChallenge
                || distance > AutoSprintDistanceMeters
                || TrackerReader.IsChallengeActive(obs.Tracker?.Text))
            {
                walkArgs["sprint"] = true;
            }
            if (intent is CommissionIntent.Dialogue or CommissionIntent.Interact)
            {
                walkArgs["stop_on_f"] = true;
            }
            if (WalkTowardObjectiveSkill.IsTimedChallengeStart(obs.Tracker?.Text) && (distance == null || distance <= 6.0))
            {
                walkArgs["exact_reach"] = true;
            }
            return new SmartDecision("walk_toward_objective", walkArgs, "回退：向追踪标记前进");
        }

        // 6. 主界面且无其他信号：若已有未完成候选委托且上一步未刚尝试追踪，优先追踪委托避免死循环读页；
        //    自动跳过已确认无追踪按钮的条目，按 2 步周期除 2 后取模，避免奇偶锁死反复选中同一条
        if (obs.UiState == SmartUiState.MainUi)
        {
            if (obs.Commissions is { Recognized: true, Entries.Count: > 0 }
                && obs.LastTool != "track_commission")
            {
                var untrackable = obs.UntrackableCommissions;
                var untrackableSet = untrackable is { Count: > 0 }
                    ? untrackable.Select(SmartSkillSession.NormalizeCommissionName)
                        .Where(k => k.Length > 0)
                        .ToHashSet(StringComparer.Ordinal)
                    : null;
                var candidates = untrackableSet is { Count: > 0 }
                    ? obs.Commissions.Entries
                        .Where(e => !untrackableSet.Contains(SmartSkillSession.NormalizeCommissionName(e.Name)))
                        .ToList()
                    : obs.Commissions.Entries;
                if (candidates.Count > 0)
                {
                    var slot = (Math.Abs(obs.StepsUsed) / 2) % candidates.Count;
                    var entry = candidates[slot];
                    return new SmartDecision(
                        "track_commission",
                        new JObject { ["index"] = entry.Index },
                        $"回退：主界面无追踪标记，尝试追踪候选委托 [{entry.Name}]");
                }
            }

            return new SmartDecision("read_commissions", new JObject(), "回退：主界面读取委托进度");
        }

        // 7. 大地图或冒险之证委托页：安全退出返回主界面，避免滞留在弹窗或大地图中无法推进
        if (obs.UiState is SmartUiState.BigMap or SmartUiState.HandbookCommission)
        {
            return new SmartDecision("return_main_ui", new JObject(), "回退：退出大地图/委托页返回主界面");
        }

        // 8. 其他带关闭按钮的弹窗界面：首次等待 2 秒容忍瞬时转场，若等待后仍滞留则主动返回主界面脱困
        if (obs.UiState == SmartUiState.OtherUi && obs.LastTool == "wait")
        {
            return new SmartDecision("return_main_ui", new JObject(), "回退：等待后仍停留在其他界面，尝试关闭弹窗返回主界面");
        }

        // 9. 对话结束/转场瞬间可能识别为 Unknown 或 OtherUi：短暂等待后重新观察，避免直接判定失败
        if (obs.UiState is SmartUiState.Unknown or SmartUiState.OtherUi)
        {
            return new SmartDecision("wait", new JObject { ["seconds"] = 2 }, "回退：界面状态暂未识别，等待后重新观察");
        }

        return null;
    }
}
