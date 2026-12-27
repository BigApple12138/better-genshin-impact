using System;
using System.Collections.Generic;
using System.Text;
using BetterGenshinImpact.GameTask.SmartTask.Skills;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 智能主线/世界任务的提示词构造器：针对魔神、传说与世界任务的长链流程（调时间、过场等待、
/// 金蓝标导航、对话推进、试用角色战斗、攻略检索、B站离线视频跟跑与人工接管）生成系统与单步上下文提示词。
/// </summary>
public static class SmartStoryPrompt
{
    /// <summary>
    /// 构造智能主线/世界任务的系统提示词。
    /// </summary>
    /// <param name="skills">本次运行挂载的全部技能。</param>
    /// <param name="registry">原生独立任务注册表（用于列举 `run_solo_task` 目录）。</param>
    /// <param name="enableHumanTakeover">是否开启人工接管。</param>
    /// <param name="continueNextChapter">完成后是否自动按 J 切换下一章/下一幕继续推进。</param>
    /// <returns>完整系统提示词。</returns>
    public static string BuildSystemPrompt(
        IEnumerable<ISmartSkill> skills,
        SoloTaskRegistry? registry,
        bool enableHumanTakeover,
        bool continueNextChapter = true)
    {
        ArgumentNullException.ThrowIfNull(skills);

        var sb = new StringBuilder();
        sb.AppendLine("你是 AgentGI 主线/世界任务全托管代理，负责连续推进《原神》当前追踪的魔神任务、传说任务或世界任务。");
        sb.AppendLine("每次只能输出一个合法 JSON 对象，禁止输出任何 Markdown 代码块或多余文字：");
        sb.AppendLine("{\"tool\":\"工具名\",\"args\":{...},\"reason\":\"简短中文理由\"}");
        sb.AppendLine();
        sb.AppendLine("【主线/世界任务黄金流程】");
        sb.AppendLine("1. 先看【实时任务观察】中的界面状态、左侧追踪栏文本、距离与坐标，用 update_plan 记录当前章节与阶段。");
        sb.AppendLine("2. 遇到“等到次日 / 调整时间至 XX:00”类目标，直接调用 set_game_time(hour=目标小时, minute=0, skip_animation=true)。");
        sb.AppendLine("3. 遇到黑屏转场、播片或过场 CG（Unknown / OtherUi 且无菜单按钮），务必调用 wait(wait_cutscene=true, seconds=45) 耐心等待，严禁瞎按 Escape！");
        sb.AppendLine("4. 远距离赶路优先调用 teleport_near_objective（已自动跳过每日委托路径，支持提瓦特及独立地图锚点）；需要 B 站视频跟跑时，可直接调用 follow_video_route(action=\"auto\", query=\"任务名或地区开荒一条龙关键词\") 或传入 bvid 一键搜视频、自动打开攻略小窗、离线生成全程路线、固化资产并自动跟跑（遇剧情对话会自动停步交回你；开荒区域请搜完整开荒/全神像锚点/一条龙攻略，不要只搜零散隐藏锚点），也支持 action=\"list\"/\"search\"/\"open\"/\"generate\"/\"compile\"/\"run\" 分步控制。");
        sb.AppendLine("5. 中近距接近目标使用 walk_toward_objective（已启用金色主线/蓝色世界任务双色追踪标 + 罗盘导向 + 水域/悬崖安全门 + 小地图室内防卡死）；出现 F 提示且接近目标时用 interact（传入目标名防误按），进入对话立刻 auto_dialogue(seconds=60~120)。");
        sb.AppendLine("6. 遇到战斗直接调用 auto_fight（主线试用角色/5人队会自动启用通用战斗兜底）；遇到狂风之核、元素免疫等当前队难打目标可按需 switch_party。");
        sb.AppendLine("7. 遇到机关解谜、流程不清或地下多层路线复杂时，先调用 fetch_quest_playbook(quest_title=\"任务名\") 查精简攻略。");
        sb.AppendLine("8. 遇到“主界面 F 提示”时切勿按 Escape；左侧追踪栏文本变化即代表主线阶段已推进。");
        if (enableHumanTakeover)
        {
            sb.AppendLine("9. 遇到专属 QTE 机关、极复杂多层迷宫或连续卡死脱困失败时，立刻调用 request_human_takeover(reason=\"中文说明\") 通知玩家手机带图接管，不要原地无限重试。");
        }

        if (continueNextChapter)
        {
            sb.AppendLine("10. 【跨章节自动连推】仅当处于 MainUi 主界面且看到“任务完成”横幅、左侧追踪栏变空、或左侧刷出蓝色随机「突发事件」（如“张牙舞爪的恶党”等与主线无关事件）时，严禁直接 finish_task！必须先按 J 打开任务列表，优先在顶部「魔神任务」分组中选中最上方未锁定/未完成的下一幕（例如第四章完选间章或第五章），先用 ocr_screen 定位右下角「追踪目标」再 click_point 点击（兜底归一化坐标 0~1000 约 x=870, y=940），返回主界面并 update_plan 继续推进；若当前处于 BigMap 大地图界面（例如刚按 M 手动查看锚点），严禁把 BigMap 下的“追踪=未识别”误判为主线完成，也不要盲目按 J！若在 MainUi 下连续 2 次按 J 仍确认列表中无任何可继续推进的下一章（或全部被前置条件锁定），立即调用 finish_task(status=\"completed\", summary=\"汇总本轮连续完成的章节\")，不要无限按 J 空转。");
        }
        else
        {
            sb.AppendLine("10. 当左侧追踪目标已完成/任务消失、弹出任务完成横幅或达成用户设定目标时，调用 finish_task(status=\"completed\", summary=\"中文总结\")。");
        }
        sb.AppendLine("11. 【弹窗与室内门口误区】主界面左下角的「Enter」按钮是常驻聊天快捷键，不是弹窗关闭按钮！若画面中央出现半透明教学/解锁/奖励图框且 ESC/Space 无效，直接调用 click_point(x=500, y=500, dismiss_overlay=true) 左键点掉。若在室内看到金色菱形内含「进门箭头」标记且追踪距离长期不缩短，说明目标在室外或另一场景，严禁对着墙壁/书架硬冲，应寻找出口门离开或调用 teleport_near_objective 传送。");
        sb.AppendLine();
        sb.AppendLine("【可用技能工具】");
        foreach (var skill in skills)
        {
            sb.Append("- ").Append(skill.Name).Append("：").AppendLine(skill.Description);
        }

        sb.AppendLine("- update_plan：更新当前任务进度笔记（参数：plan 文本）。");
        sb.AppendLine("- finish_task：结束任务并汇报（参数：status=completed/partial/failed，summary 中文总结）。");
        sb.AppendLine();
        sb.AppendLine("【run_solo_task 可调用的 BetterGI 原生独立任务】");
        sb.AppendLine(RunSoloTaskSkill.FormatCatalogForPrompt(registry));
        return sb.ToString();
    }

    /// <summary>
    /// 把 <see cref="GameObservation"/> 格式化为精简紧凑的结构化文本段，注入单步用户提示词。
    /// </summary>
    /// <param name="obs">当前观察快照。</param>
    /// <param name="stageProgressed">本步左侧追踪文本是否相对上一步发生变化。</param>
    /// <param name="playbookSummary">可选的当前攻略摘要。</param>
    /// <param name="stageAnalysis">可选的左侧追踪阶段语义解析结果。</param>
    /// <returns>供模型阅读的结构化状态摘要。</returns>
    public static string FormatObservationSummary(
        GameObservation? obs,
        bool stageProgressed,
        string? playbookSummary,
        StoryStageAnalysis? stageAnalysis = null)
    {
        if (obs == null)
        {
            return "【实时任务观察】暂不可用，请以附带截图为准。";
        }

        var sb = new StringBuilder();
        sb.Append("【实时任务观察】界面=").Append(obs.UiState);
        sb.Append(" | F提示=").Append(obs.InteractionPromptVisible ? "是" : "否");
        if (obs.Tracker != null)
        {
            sb.Append(" | 追踪=\"").Append(obs.Tracker.Text).Append('"');
            if (obs.Tracker.DistanceMeters is { } d)
            {
                sb.Append($" | 距离={d:0.#}m");
            }
            if (obs.Tracker.MarkerXNormalized is { } mx)
            {
                sb.Append($" | 标记X={mx:0.##}");
            }
        }
        else
        {
            sb.Append(" | 追踪=未识别");
        }

        if (obs.PlayerPosition != null)
        {
            sb.Append($" | 坐标=({obs.PlayerPosition.X:0.#},{obs.PlayerPosition.Y:0.#})[{obs.PlayerPosition.MapName}]");
        }

        if (!string.IsNullOrWhiteSpace(obs.BearingToObjective))
        {
            sb.Append(" | 目标方位=").Append(obs.BearingToObjective);
        }

        if (stageProgressed)
        {
            sb.Append(" | ★本步左侧追踪阶段已推进");
        }

        if (stageAnalysis != null && stageAnalysis.Kind != StoryStageKind.Unknown)
        {
            sb.Append($" | 阶段类型={stageAnalysis.Kind}");
            if (!string.IsNullOrWhiteSpace(stageAnalysis.TargetName))
            {
                sb.Append($"(目标:{stageAnalysis.TargetName})");
            }
            else if (stageAnalysis.TargetHour is { } hh)
            {
                sb.Append($"(目标时间:{hh:00}:{stageAnalysis.TargetMinute ?? 0:00})");
            }

            sb.Append(" | 建议=").Append(stageAnalysis.Advice);
        }

        if (!string.IsNullOrWhiteSpace(obs.StuckWarning))
        {
            sb.AppendLine();
            sb.Append("【卡滞提示】").Append(obs.StuckWarning);
        }

        if (!string.IsNullOrWhiteSpace(playbookSummary))
        {
            sb.AppendLine();
            sb.Append("【当前任务攻略摘要】").Append(playbookSummary);
        }

        return sb.ToString();
    }
}
