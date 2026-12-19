using System;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能每日委托的确定性回退策略：LLM 不可用、超时、返回非法决策或预算耗尽时，按固定优先级选择下一步工具。
/// </summary>
public static class SmartFallbackPolicy
{
    /// <summary>
    /// 根据当前观察快照选择回退决策；无法推进时返回 null。
    /// 优先级：对话界面 → F 交互提示 → 追踪距离 &gt; 150 米传送 → 追踪标记可见则向目标行走（8 秒）→ 主界面读取委托页 → 无决策。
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

        // 2. 主界面检测到 F 交互提示：立即交互
        if (obs.InteractionPromptVisible)
        {
            return new SmartDecision("interact", new JObject(), "回退：检测到 F 交互提示");
        }

        // 3. 追踪目标距离过远且上次不是传送失败：传送到目标附近
        //    传送失败后回退为直接向追踪标记行走，避免反复开关地图浪费时间
        var teleportJustFailed = obs.LastTool == "teleport_near_objective" && obs.LastToolCode == "teleport_failed";
        if (obs.Tracker?.DistanceMeters > 150 && !teleportJustFailed)
        {
            return new SmartDecision("teleport_near_objective", new JObject(), "回退：追踪目标超过 150 米，传送至附近");
        }

        // 4. 追踪标记可见：朝标记行走一小段时间，由技能层闭环判断到达/丢失
        if (obs.Tracker?.MarkerXNormalized != null)
        {
            return new SmartDecision("walk_toward_objective", new JObject { ["seconds"] = 8 }, "回退：向追踪标记前进");
        }

        // 5. 主界面且无其他信号：若已有未完成候选委托且上一步未刚尝试追踪，优先追踪委托避免死循环读页；
        //    按 2 步周期除 2 后取模，避免在 2/4 条委托时因奇偶锁死反复选中同一条
        if (obs.UiState == SmartUiState.MainUi)
        {
            if (obs.Commissions is { Recognized: true, Entries.Count: > 0 }
                && obs.LastTool != "track_commission")
            {
                var slot = (Math.Abs(obs.StepsUsed) / 2) % obs.Commissions.Entries.Count;
                var entry = obs.Commissions.Entries[slot];
                return new SmartDecision(
                    "track_commission",
                    new JObject { ["index"] = entry.Index },
                    $"回退：主界面无追踪标记，尝试追踪候选委托 [{entry.Name}]");
            }

            return new SmartDecision("read_commissions", new JObject(), "回退：主界面读取委托进度");
        }

        // 6. 大地图或冒险之证委托页：安全退出返回主界面，避免滞留在弹窗或大地图中无法推进
        if (obs.UiState is SmartUiState.BigMap or SmartUiState.HandbookCommission)
        {
            return new SmartDecision("return_main_ui", new JObject(), "回退：退出大地图/委托页返回主界面");
        }

        // 7. 对话结束/转场瞬间可能识别为 Unknown 或 OtherUi：短暂等待后重新观察，避免直接判定失败
        if (obs.UiState is SmartUiState.Unknown or SmartUiState.OtherUi)
        {
            return new SmartDecision("wait", new JObject { ["seconds"] = 2 }, "回退：界面状态暂未识别，等待后重新观察");
        }

        return null;
    }
}
