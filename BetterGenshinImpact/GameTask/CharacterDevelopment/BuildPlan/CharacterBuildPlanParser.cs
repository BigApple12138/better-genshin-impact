using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace BetterGenshinImpact.GameTask.CharacterDevelopment.BuildPlan;

/// <summary>
/// 角色培养方案 LLM 回复解析器：从 JSON 中提取方案，并按本地目录白名单过滤无效任务。
/// 解析不访问网络，可单独做单元测试。
/// </summary>
public static class CharacterBuildPlanParser
{
    /// <summary>一个方案最多保留的执行步骤数。</summary>
    internal const int MaxSteps = 12;

    /// <summary>一个方案最多保留的手动事项数。</summary>
    internal const int MaxManualNotes = 8;

    /// <summary>
    /// 解析模型回复为培养方案。无效的单个任务会被忽略并记入警告，但没有任何合法任务时返回 null。
    /// </summary>
    /// <param name="reply">模型原始回复，可包含 Markdown 代码块或前后文字。</param>
    /// <param name="catalog">合法目标目录。</param>
    /// <param name="error">解析失败时的错误说明；成功时为 null。</param>
    /// <returns>解析得到的培养方案；失败时为 null。</returns>
    public static CharacterBuildPlan? Parse(string? reply, CharacterBuildPlanCatalog catalog, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(reply))
        {
            error = "模型没有返回内容。";
            return null;
        }

        var jsonStart = reply.IndexOf('{');
        var jsonEnd = reply.LastIndexOf('}');
        if (jsonStart < 0 || jsonEnd <= jsonStart)
        {
            error = "模型回复中未找到 JSON 方案。";
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(reply[jsonStart..(jsonEnd + 1)], new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
        }
        catch (JsonException e)
        {
            error = $"方案 JSON 格式无效：{e.Message}";
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "方案 JSON 根节点必须是对象。";
                return null;
            }

            var warnings = new List<string>();
            var character = Truncate(ReadString(root, "character"), 60);
            var summary = Truncate(ReadString(root, "summary"), 600);
            var goals = Truncate(ReadString(root, "goals"), 600);
            var planName = Truncate(ReadString(root, "plan_name"), 60);
            if (string.IsNullOrWhiteSpace(planName))
            {
                planName = string.IsNullOrWhiteSpace(character) ? "角色培养方案" : $"{character}培养方案";
            }

            var steps = ParseSteps(root, catalog, warnings);
            if (steps.Count == 0)
            {
                error = warnings.Count > 0
                    ? $"方案中没有可执行的刷取任务：{string.Join("；", warnings)}"
                    : "方案中没有可执行的刷取任务。";
                return null;
            }

            return new CharacterBuildPlan
            {
                PlanName = planName,
                Character = character,
                Summary = summary,
                Goals = goals,
                Steps = steps,
                ManualNotes = ParseManualNotes(root),
                Warnings = warnings,
            };
        }
    }

    /// <summary>解析并校验 tasks 数组，按顺序去重并限制数量。</summary>
    /// <param name="root">方案 JSON 根对象。</param>
    /// <param name="catalog">合法目标目录。</param>
    /// <param name="warnings">收集被忽略任务的说明。</param>
    /// <returns>合法的执行步骤。</returns>
    private static List<CharacterBuildStep> ParseSteps(JsonElement root, CharacterBuildPlanCatalog catalog,
        List<string> warnings)
    {
        var steps = new List<CharacterBuildStep>();
        if (!TryGetProperty(root, "tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
        {
            warnings.Add("缺少 tasks 数组");
            return steps;
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in tasks.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                warnings.Add("忽略非对象任务项");
                continue;
            }

            var type = ReadString(item, "type").Trim().ToLowerInvariant();
            var reason = Truncate(ReadString(item, "reason"), 200);
            CharacterBuildStep? step = type switch
            {
                "domain" => CreateDomainStep(item, catalog, warnings, reason),
                "boss" => CreateBossStep(item, catalog, warnings, reason),
                "leyline" or "ley_line" => CreateLeyLineStep(item, catalog, warnings, reason),
                _ => AddUnknownTypeWarning(type, warnings),
            };
            if (step is null)
            {
                continue;
            }

            if (!seenKeys.Add(step.Key))
            {
                continue;
            }

            if (steps.Count >= MaxSteps)
            {
                warnings.Add($"任务超过 {MaxSteps} 项，已忽略后续项");
                break;
            }

            steps.Add(step);
        }

        return steps;
    }

    /// <summary>校验并创建秘境任务。</summary>
    private static CharacterBuildStep? CreateDomainStep(JsonElement item, CharacterBuildPlanCatalog catalog,
        List<string> warnings, string reason)
    {
        var domain = ReadString(item, "domain_name").Trim();
        if (string.IsNullOrEmpty(domain) || !catalog.Domains.Contains(domain, StringComparer.Ordinal))
        {
            warnings.Add($"忽略目录外的秘境：{(string.IsNullOrEmpty(domain) ? "(空)" : domain)}");
            return null;
        }

        return new CharacterBuildStep(CharacterBuildStepKind.Domain, domain, null, reason);
    }

    /// <summary>校验并创建首领任务。</summary>
    private static CharacterBuildStep? CreateBossStep(JsonElement item, CharacterBuildPlanCatalog catalog,
        List<string> warnings, string reason)
    {
        var boss = ReadString(item, "boss_name").Trim();
        if (string.IsNullOrEmpty(boss) || !catalog.Bosses.Contains(boss, StringComparer.Ordinal))
        {
            warnings.Add($"忽略目录外的首领：{(string.IsNullOrEmpty(boss) ? "(空)" : boss)}");
            return null;
        }

        return new CharacterBuildStep(CharacterBuildStepKind.Boss, boss, null, reason);
    }

    /// <summary>校验并创建地脉花任务。</summary>
    private static CharacterBuildStep? CreateLeyLineStep(JsonElement item, CharacterBuildPlanCatalog catalog,
        List<string> warnings, string reason)
    {
        var country = ReadString(item, "country").Trim();
        var type = ReadString(item, "leyline_type").Trim();
        if (string.IsNullOrEmpty(type))
        {
            type = ReadString(item, "ley_line_outcrop_type").Trim();
        }

        if (string.IsNullOrEmpty(country) || !catalog.Countries.Contains(country, StringComparer.Ordinal))
        {
            warnings.Add($"忽略目录外的地脉花国家：{(string.IsNullOrEmpty(country) ? "(空)" : country)}");
            return null;
        }

        if (string.IsNullOrEmpty(type) || !catalog.LeyLineTypes.Contains(type, StringComparer.Ordinal))
        {
            warnings.Add($"忽略目录外的地脉花类型：{(string.IsNullOrEmpty(type) ? "(空)" : type)}");
            return null;
        }

        return new CharacterBuildStep(CharacterBuildStepKind.LeyLine, country, type, reason);
    }

    /// <summary>记录未知任务类型警告。</summary>
    private static CharacterBuildStep? AddUnknownTypeWarning(string type, List<string> warnings)
    {
        warnings.Add($"忽略未知任务类型：{(string.IsNullOrEmpty(type) ? "(空)" : type)}");
        return null;
    }

    /// <summary>解析手动处理事项数组，忽略空项并限制数量与长度。</summary>
    private static List<string> ParseManualNotes(JsonElement root)
    {
        var notes = new List<string>();
        if (!TryGetProperty(root, "manual_notes", out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return notes;
        }

        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var text = Truncate(item.GetString()?.Trim(), 300);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            notes.Add(text);
            if (notes.Count >= MaxManualNotes)
            {
                break;
            }
        }

        return notes;
    }

    /// <summary>读取字符串属性；缺失或类型不符时返回空字符串。</summary>
    private static string ReadString(JsonElement element, string name)
    {
        if (!TryGetProperty(element, name, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return string.Empty;
        }

        return value.GetString() ?? string.Empty;
    }

    /// <summary>按属性名查找，兼容蛇形、驼峰等大小写与下划线差异。</summary>
    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        var normalized = name.Replace("_", string.Empty);
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(property.Name.Replace("_", string.Empty), normalized,
                    StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>截断过长文本，null 返回空字符串。</summary>
    private static string Truncate(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "…";
    }
}
