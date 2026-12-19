using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using Newtonsoft.Json;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 通用 Agent 底座的内置认知工具名与默认 Computer-Use 技能集。
/// 所有智能任务（酒馆挑战、铸境研炼、每日委托、自由指令等）均可复用这套工具与防呆机制。
/// </summary>
public static class SmartAgentToolkit
{
    /// <summary>
    /// Agent 自我更新当前任务计划/进度笔记的内置工具名（会在长会话语义压缩时保留）。
    /// </summary>
    public const string ToolUpdatePlan = "update_plan";

    /// <summary>
    /// 构建通用的 Computer-Use 基础技能集合（点击、全屏 OCR 定位、滚轮、拖拽、按键、交互、对话、等待、回主界面）。
    /// </summary>
    /// <param name="extraSkills">当前任务额外挂载的业务技能（如 play_tcg_duel、auto_fight 等）。</param>
    /// <returns>按工具名索引的技能字典。</returns>
    public static Dictionary<string, ISmartSkill> BuildSkills(params ISmartSkill[] extraSkills)
    {
        var baseSkills = new ISmartSkill[]
        {
            new ClickPointSkill(),
            new OcrScreenSkill(),
            new ScrollSkill(),
            new DragPointSkill(),
            new PressKeySkill(),
            new InteractSkill(),
            new AutoDialogueSkill(),
            new WaitSkill(),
            new ReturnMainUiSkill(),
        };

        var map = baseSkills.ToDictionary(s => s.Name, StringComparer.Ordinal);
        if (extraSkills != null)
        {
            foreach (var skill in extraSkills)
            {
                if (skill != null)
                {
                    map[skill.Name] = skill;
                }
            }
        }

        return map;
    }
}

/// <summary>
/// 连续重复动作防呆检测器：识别模型连续多次发出完全相同的工具与参数（例如原地重复空点同一坐标），
/// 及时生成纠偏提示注入长会话，引导大脑改用 ocr_screen 核对坐标、滚轮翻页或切换策略，而不是直接死循环。
/// </summary>
public sealed class SmartDuplicateActionGuard
{
    /// <summary>
    /// 触发纠偏提示的连续相同动作阈值。
    /// </summary>
    private const int DefaultRepeatThreshold = 3;

    /// <summary>
    /// 连续重复阈值。
    /// </summary>
    private readonly int _repeatThreshold;

    /// <summary>
    /// 上一次动作的规范化签名。
    /// </summary>
    private string? _lastSignature;

    /// <summary>
    /// 当前连续重复次数。
    /// </summary>
    private int _consecutiveCount;

    /// <summary>
    /// 创建重复动作检测器。
    /// </summary>
    /// <param name="repeatThreshold">连续重复达到该次数时返回纠偏提示（至少为 2）。</param>
    public SmartDuplicateActionGuard(int repeatThreshold = DefaultRepeatThreshold)
    {
        _repeatThreshold = Math.Max(2, repeatThreshold);
    }

    /// <summary>
    /// 记录一次决策并返回可选的纠偏提示文本。
    /// </summary>
    /// <param name="decision">刚执行的模型决策。</param>
    /// <returns>达到重复阈值时返回给模型看的中文纠偏提示，否则返回 null。</returns>
    public string? Observe(SmartDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);

        // 等待与打牌等长耗时动作允许连续出现，不误判为原地空点
        if (string.Equals(decision.Tool, "wait", StringComparison.Ordinal)
            || string.Equals(decision.Tool, "play_tcg_duel", StringComparison.Ordinal)
            || string.Equals(decision.Tool, SmartAgentToolkit.ToolUpdatePlan, StringComparison.Ordinal))
        {
            Reset();
            return null;
        }

        var signature = BuildSignature(decision);
        if (string.Equals(signature, _lastSignature, StringComparison.Ordinal))
        {
            _consecutiveCount++;
        }
        else
        {
            _lastSignature = signature;
            _consecutiveCount = 1;
        }

        if (_consecutiveCount >= _repeatThreshold)
        {
            return $"你已连续 {_consecutiveCount} 次执行相同或相近区域的操作 {signature}，界面可能未响应或坐标有偏差。请先调用 ocr_screen 确认目标按钮的精确归一化坐标，或改用 scroll / drag_point / press_key，不要继续重复盲点。";
        }

        return null;
    }

    /// <summary>
    /// 构造动作签名：对 click_point 按 15 网格粗分桶，避免 1~10 格的视觉微抖绕过重复检测。
    /// </summary>
    /// <param name="decision">模型决策。</param>
    /// <returns>用于重复比较的规范化签名。</returns>
    private static string BuildSignature(SmartDecision decision)
    {
        if (string.Equals(decision.Tool, "click_point", StringComparison.Ordinal))
        {
            var x = SmartArgumentReader.Int(decision.Args, "x", 0, 1000, -1);
            var y = SmartArgumentReader.Int(decision.Args, "y", 0, 1000, -1);
            if (x >= 0 && y >= 0)
            {
                return $"click_point:bucket({x / 15},{y / 15})";
            }
        }

        var argsText = decision.Args.Count > 0 ? decision.Args.ToString(Formatting.None) : "{}";
        return $"{decision.Tool}:{argsText}";
    }

    /// <summary>
    /// 重置重复计数（例如取得实质进展后调用）。
    /// </summary>
    public void Reset()
    {
        _lastSignature = null;
        _consecutiveCount = 0;
    }
}
