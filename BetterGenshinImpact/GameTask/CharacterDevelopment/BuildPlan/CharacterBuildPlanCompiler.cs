using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.CharacterDevelopment.BuildPlan;

/// <summary>
/// 把经过校验的角色培养方案编译为现有 Pulonia 任务计划：
/// 节点全部复用自动秘境、自动首领讨伐与自动地脉花能力，并按其参数 Schema 校验后写入计划。
/// </summary>
public static class CharacterBuildPlanCompiler
{
    /// <summary>自动秘境的任务类型。</summary>
    internal const string DomainTaskType = "solo.auto_domain";

    /// <summary>自动首领讨伐的任务类型。</summary>
    internal const string BossTaskType = "solo.auto_boss";

    /// <summary>自动地脉花的任务类型。</summary>
    internal const string LeyLineTaskType = "solo.auto_ley_line_outcrop";

    /// <summary>
    /// 编译培养方案为可保存的任务计划；生成的计划使用普通任务用途且不自动添加触发器。
    /// </summary>
    /// <param name="plan">已解析的培养方案。</param>
    /// <param name="definitions">当前任务能力定义，用于校验节点参数。</param>
    /// <returns>通过计划校验的 Pulonia 任务计划。</returns>
    /// <exception cref="InvalidOperationException">方案没有步骤或缺少对应能力定义。</exception>
    public static PuloniaTaskPlan Compile(CharacterBuildPlan plan, IReadOnlyList<PuloniaTaskDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(definitions);
        if (plan.Steps.Count == 0)
        {
            throw new InvalidOperationException("培养方案中没有可执行的刷取任务。");
        }

        var children = plan.Steps.Select(step => BuildNode(step, definitions)).ToList();
        var name = string.IsNullOrWhiteSpace(plan.PlanName) ? "角色培养方案" : plan.PlanName.Trim();
        var result = new PuloniaTaskPlan
        {
            Name = name,
            Description = BuildDescription(plan),
            Purpose = PuloniaTaskPlanPurpose.General,
            RootTask = new PuloniaTask { Name = name, TaskType = "group", Children = children },
            Triggers = [],
        };
        PuloniaTaskValidator.ValidatePlan(result);
        return result;
    }

    /// <summary>
    /// 构造界面预览文本：展示角色、方案概述与目标、将创建的任务列表、手动事项与忽略提示。
    /// </summary>
    /// <param name="plan">培养方案。</param>
    /// <param name="compiledPlan">编译后的任务计划。</param>
    /// <returns>多行预览文本。</returns>
    public static string BuildPreview(CharacterBuildPlan plan, PuloniaTaskPlan compiledPlan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(compiledPlan);
        var sb = new StringBuilder();
        sb.Append("任务计划名称：").Append(compiledPlan.Name).Append('\n');
        if (!string.IsNullOrWhiteSpace(plan.Character))
        {
            sb.Append("角色：").Append(plan.Character).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(plan.Summary))
        {
            sb.Append("方案概述：").Append(plan.Summary).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(plan.Goals))
        {
            sb.Append("培养目标：").Append(plan.Goals).Append('\n');
        }

        sb.Append("\n将按顺序创建以下任务：\n");
        var index = 1;
        foreach (var step in plan.Steps)
        {
            sb.Append(index++).Append(". ").Append(step.TargetDisplay);
            if (!string.IsNullOrWhiteSpace(step.Reason))
            {
                sb.Append("（").Append(step.Reason).Append("）");
            }

            sb.Append('\n');
        }

        if (plan.ManualNotes.Count > 0)
        {
            sb.Append("\n需手动处理：\n");
            foreach (var note in plan.ManualNotes)
            {
                sb.Append("- ").Append(note).Append('\n');
            }
        }

        if (plan.Warnings.Count > 0)
        {
            sb.Append("\n已忽略的无效内容：\n");
            foreach (var warning in plan.Warnings)
            {
                sb.Append("- ").Append(warning).Append('\n');
            }
        }

        sb.Append("\n提示：创建后可在任务计划中调整树脂使用、队伍与战斗策略；保存不会自动开始运行。");
        return sb.ToString();
    }

    /// <summary>按步骤类型生成节点，并用对应能力定义校验参数。</summary>
    private static PuloniaTask BuildNode(CharacterBuildStep step, IReadOnlyList<PuloniaTaskDefinition> definitions)
    {
        var (taskType, overrides, displayName) = step.Kind switch
        {
            CharacterBuildStepKind.Domain => (DomainTaskType,
                new JObject { ["domain_name"] = step.Primary }, $"刷取秘境 · {step.Primary}"),
            CharacterBuildStepKind.Boss => (BossTaskType,
                new JObject { ["boss_name"] = step.Primary }, $"讨伐首领 · {step.Primary}"),
            CharacterBuildStepKind.LeyLine => (LeyLineTaskType,
                new JObject { ["country"] = step.Primary, ["ley_line_outcrop_type"] = step.LeyLineType ?? string.Empty },
                $"刷取地脉花 · {step.Primary}·{step.LeyLineType}"),
            _ => throw new InvalidOperationException($"不支持的任务步骤类型：{step.Kind}")
        };

        var definition = definitions.FirstOrDefault(item => item.TaskType == taskType)
            ?? throw new InvalidOperationException($"未找到任务能力定义：{taskType}");
        ValidateOverrides(definition, overrides);
        return new PuloniaTask
        {
            Name = displayName,
            TaskType = taskType,
            Parameters = overrides,
        };
    }

    /// <summary>按与手动添加任务一致的方式合并默认参数并校验 Schema。</summary>
    private static void ValidateOverrides(PuloniaTaskDefinition definition, JObject overrides)
    {
        var effective = (JObject)definition.DefaultParameters.DeepClone();
        foreach (var property in overrides.Properties())
        {
            effective[property.Name] = property.Value.DeepClone();
        }

        PuloniaTaskValidator.ValidateParameters(effective, definition.ParameterSchema, "task/parameters");
    }

    /// <summary>拼接保存到计划说明中的方案内容，保留手动事项与忽略警告供日后查看。</summary>
    private static string BuildDescription(CharacterBuildPlan plan)
    {
        var sb = new StringBuilder("由 LLM 生成的角色培养方案");
        if (!string.IsNullOrWhiteSpace(plan.Character))
        {
            sb.Append("\n角色：").Append(plan.Character);
        }

        if (!string.IsNullOrWhiteSpace(plan.Summary))
        {
            sb.Append("\n概述：").Append(plan.Summary);
        }

        if (!string.IsNullOrWhiteSpace(plan.Goals))
        {
            sb.Append("\n目标：").Append(plan.Goals);
        }

        if (plan.ManualNotes.Count > 0)
        {
            sb.Append("\n需手动处理：");
            foreach (var note in plan.ManualNotes)
            {
                sb.Append("\n- ").Append(note);
            }
        }

        if (plan.Warnings.Count > 0)
        {
            sb.Append("\n已忽略：");
            foreach (var warning in plan.Warnings)
            {
                sb.Append("\n- ").Append(warning);
            }
        }

        return sb.ToString();
    }
}
