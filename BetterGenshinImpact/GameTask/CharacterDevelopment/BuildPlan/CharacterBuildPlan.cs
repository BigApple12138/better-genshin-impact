using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoBoss;
using BetterGenshinImpact.Helpers;

namespace BetterGenshinImpact.GameTask.CharacterDevelopment.BuildPlan;

/// <summary>
/// 培养方案中一项可执行刷取任务的类型。
/// </summary>
public enum CharacterBuildStepKind
{
    /// <summary>刷取指定秘境。</summary>
    Domain,

    /// <summary>讨伐指定首领。</summary>
    Boss,

    /// <summary>刷取地脉花。</summary>
    LeyLine
}

/// <summary>
/// 培养方案中的一个刷取步骤，只包含已通过目录白名单校验的取值。
/// </summary>
/// <param name="Kind">步骤类型。</param>
/// <param name="Primary">秘境名、首领名或地脉花所在国家。</param>
/// <param name="LeyLineType">地脉花类型；仅 <see cref="CharacterBuildStepKind.LeyLine"/> 使用。</param>
/// <param name="Reason">推荐原因，仅用于预览展示。</param>
public sealed record CharacterBuildStep(CharacterBuildStepKind Kind, string Primary, string? LeyLineType, string Reason)
{
    /// <summary>供预览展示的任务目标文本。</summary>
    public string TargetDisplay => Kind switch
    {
        CharacterBuildStepKind.Domain => $"秘境 · {Primary}",
        CharacterBuildStepKind.Boss => $"首领讨伐 · {Primary}",
        CharacterBuildStepKind.LeyLine => $"地脉花 · {Primary}·{LeyLineType}",
        _ => Primary
    };

    /// <summary>去重使用的唯一键。</summary>
    public string Key => Kind switch
    {
        CharacterBuildStepKind.Domain => $"domain:{Primary}",
        CharacterBuildStepKind.Boss => $"boss:{Primary}",
        CharacterBuildStepKind.LeyLine => $"leyline:{Primary}:{LeyLineType}",
        _ => $"{Kind}:{Primary}"
    };
}

/// <summary>
/// LLM 生成并经过本地校验的角色培养方案。
/// </summary>
public sealed class CharacterBuildPlan
{
    /// <summary>保存为任务计划时使用的名称。</summary>
    public string PlanName { get; init; } = "角色培养方案";

    /// <summary>目标角色名称。</summary>
    public string Character { get; init; } = string.Empty;

    /// <summary>方案概述。</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>培养目标说明（等级、武器、天赋、圣遗物等，仅展示用）。</summary>
    public string Goals { get; init; } = string.Empty;

    /// <summary>按优先级排列的可执行刷取步骤。</summary>
    public IReadOnlyList<CharacterBuildStep> Steps { get; init; } = [];

    /// <summary>现有任务无法覆盖、需要用户手动处理的事项。</summary>
    public IReadOnlyList<string> ManualNotes { get; init; } = [];

    /// <summary>解析时被忽略的无效任务或截断提示，仅用于展示。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// 培养方案校验使用的合法目标目录；LLM 输出的秘境、首领、国家与地脉花类型必须命中这里的白名单。
/// </summary>
public sealed class CharacterBuildPlanCatalog
{
    /// <summary>允许的秘境名称列表。</summary>
    public IReadOnlyList<string> Domains { get; }

    /// <summary>允许的首领名称列表。</summary>
    public IReadOnlyList<string> Bosses { get; }

    /// <summary>允许的国家列表。</summary>
    public IReadOnlyList<string> Countries { get; }

    /// <summary>允许的地脉花类型列表。</summary>
    public IReadOnlyList<string> LeyLineTypes { get; }

    /// <summary>
    /// 建立一个显式目录，供默认加载与单元测试使用。
    /// </summary>
    /// <param name="domains">秘境名称。</param>
    /// <param name="bosses">首领名称。</param>
    /// <param name="countries">国家名称。</param>
    /// <param name="leyLineTypes">地脉花类型。</param>
    public CharacterBuildPlanCatalog(IEnumerable<string> domains, IEnumerable<string> bosses,
        IEnumerable<string> countries, IEnumerable<string> leyLineTypes)
    {
        Domains = domains.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
        Bosses = bosses.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
        Countries = countries.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
        LeyLineTypes = leyLineTypes.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// 从现有资源与任务数据加载生产白名单：秘境与国家来自秘境级联选项，首领来自自动首领讨伐支持列表，
    /// 地脉花类型固定为游戏内的两种花。
    /// </summary>
    /// <returns>白名单目录。</returns>
    public static CharacterBuildPlanCatalog LoadDefault()
    {
        var domains = new List<string>();
        var countries = new List<string>();
        foreach (var country in DomainCascadingItems.Items)
        {
            if (!string.IsNullOrWhiteSpace(country.Label))
            {
                countries.Add(country.Label);
            }

            if (country.Children is null)
            {
                continue;
            }

            foreach (var domain in country.Children)
            {
                if (domain.Tag is string name && !string.IsNullOrWhiteSpace(name))
                {
                    domains.Add(name);
                }
            }
        }

        return new CharacterBuildPlanCatalog(domains, AutoBossData.SupportedBossNames, countries,
            ["启示之花", "藏金之花"]);
    }
}
