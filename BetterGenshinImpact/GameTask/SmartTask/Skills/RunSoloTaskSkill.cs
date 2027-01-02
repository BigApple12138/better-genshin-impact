using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// BetterGI 原生独立任务桥接技能：把 <see cref="SoloTaskRegistry"/> 中沉淀的全部确定性自动化能力
/// （如自动秘境、自动钓鱼、自动七圣召唤、自动伐木、自动烹饪、自动地脉花等）作为原子工具暴露给 Agent，
/// 让大模型负责决策编排、确定性脚本负责高可靠执行。
/// </summary>
public sealed class RunSoloTaskSkill : ISmartSkill
{
    private readonly SoloTaskRegistry? _registry;
    private readonly IServiceProvider? _services;

    /// <summary>
    /// 创建原生独立任务桥接技能。
    /// </summary>
    /// <param name="registry">独立任务注册表；为空时按需从 <see cref="App.GetService{T}"/> 解析。</param>
    /// <param name="services">DI 容器；为空时按需从 <see cref="App.ServiceProvider"/> 解析。</param>
    public RunSoloTaskSkill(SoloTaskRegistry? registry = null, IServiceProvider? services = null)
    {
        _registry = registry;
        _services = services;
    }

    /// <inheritdoc />
    public string Name => "run_solo_task";

    /// <inheritdoc />
    public string Description =>
        "直接调用 BetterGI 内置确定性独立任务（参数：task_id 必填，params_json 可选 JSON 字符串）。用于把刷本/钓鱼/伐木/地脉花/打牌等固定流程交给确定性脚本高可靠执行，禁止递归调用 smart_* 任务。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(GameRuntime runtime, AllConfig config, SmartSkillSession session,
        JObject args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var taskId = SmartArgumentReader.String(args, "task_id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return new SmartToolResult(false, "invalid_args", "缺少必填参数 task_id。");
        }

        if (taskId.StartsWith("smart_", StringComparison.OrdinalIgnoreCase))
        {
            return new SmartToolResult(false, "blocked_recursive",
                $"禁止在 Agent 内部递归调用智能任务 {taskId}，请直接组合原子技能或调用非 smart_* 的确定性独立任务。");
        }

        var registry = _registry ?? App.GetService<SoloTaskRegistry>();
        if (registry == null)
        {
            return new SmartToolResult(false, "registry_unavailable", "独立任务注册表当前不可用。");
        }

        if (!registry.TryGet(taskId, out var descriptor))
        {
            var available = string.Join(", ", ListCallableTaskIds(registry).Take(12));
            return new SmartToolResult(false, "task_not_found",
                $"未找到独立任务 {taskId}。可用任务示例：{available}");
        }

        object param;
        var paramsJson = SmartArgumentReader.String(args, "params_json");
        try
        {
            param = string.IsNullOrWhiteSpace(paramsJson)
                ? descriptor.CreateDefaultParam()
                : descriptor.DeserializeParam(paramsJson);
        }
        catch (Exception ex)
        {
            return new SmartToolResult(false, "invalid_params_json", $"解析任务 {taskId} 参数失败：{ex.Message}");
        }

        var services = _services ?? App.ServiceProvider;
        try
        {
            // 启动大世界/战斗类独立任务前统一执行非战斗阵亡体检（内置 3 秒防重复）
            await PartyDeadAvatarDetector.CheckBeforeSoloTaskStartAsync(
                runtime, config, descriptor.TaskId, descriptor.DisplayName, ct).ConfigureAwait(false);
            // InvokeAsync 专为已持有运行会话的嵌套调用设计，不会重复抢占全局 TaskSemaphore
            var result = await descriptor.InvokeAsync(services, runtime, param, ct, config).ConfigureAwait(false);
            var ok = result.Kind is SoloTaskResultKind.Succeeded or SoloTaskResultKind.Unverified;
            var code = ok ? "ok" : $"solo_task_{result.Kind.ToString().ToLowerInvariant()}";
            var msg = string.IsNullOrWhiteSpace(result.Message)
                ? $"独立任务「{descriptor.DisplayName}」({taskId}) 执行结束，状态：{result.Kind}"
                : $"独立任务「{descriptor.DisplayName}」({taskId})：{result.Message}";
            return new SmartToolResult(ok, code, msg);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new SmartToolResult(false, "task_exception", $"执行独立任务「{descriptor.DisplayName}」异常：{ex.Message}");
        }
    }

    /// <summary>
    /// 列出允许被 Agent 桥接调用的非 smart_* 独立任务 ID。
    /// </summary>
    public static IReadOnlyList<string> ListCallableTaskIds(SoloTaskRegistry? registry)
    {
        if (registry == null)
        {
            return Array.Empty<string>();
        }

        return registry.All
            .Where(d => !d.TaskId.StartsWith("smart_", StringComparison.OrdinalIgnoreCase))
            .Select(d => d.TaskId)
            .ToArray();
    }

    /// <summary>
    /// 生成供系统提示词注入的原生任务目录摘要，让大脑知道哪些确定性能力可以直接一键调用。
    /// </summary>
    public static string FormatCatalogForPrompt(SoloTaskRegistry? registry, int maxItems = 20)
    {
        if (registry == null)
        {
            return "（当前未加载独立任务目录）";
        }

        var sb = new StringBuilder();
        var count = 0;
        foreach (var d in registry.All)
        {
            if (d.TaskId.StartsWith("smart_", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (count >= maxItems)
            {
                break;
            }

            sb.Append("- ").Append(d.TaskId).Append("（").Append(d.DisplayName).Append("）");
            if (!string.IsNullOrWhiteSpace(d.Description))
            {
                var desc = d.Description.Length > 48 ? d.Description[..48] + "…" : d.Description;
                sb.Append("：").Append(desc);
            }

            sb.AppendLine();
            count++;
        }

        return sb.Length == 0 ? "（无可用确定性独立任务）" : sb.ToString().TrimEnd();
    }
}
