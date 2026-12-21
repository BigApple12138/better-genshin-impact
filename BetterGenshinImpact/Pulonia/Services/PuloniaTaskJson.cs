using System.IO;
using System;
using System.Collections.Generic;
using System.Linq;
using BetterGenshinImpact.Pulonia.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace BetterGenshinImpact.Pulonia.Services;

/// <summary>
/// 统一的 JSON 读写与复制入口，保持参数类型并拒绝隐式格式迁移。
/// </summary>
public static class PuloniaTaskJson
{
    /// <summary>
    /// 从 JSON 读取并校验当前计划格式；不在缺少身份时生成新 ID。
    /// </summary>
    public static PuloniaTaskPlan ReadPlan(string json)
    {
        var plan = Read<PuloniaTaskPlan>(json);
        PuloniaTaskValidator.ValidatePlan(plan);
        return plan;
    }

    /// <summary>
    /// 校验后输出计划 JSON。
    /// </summary>
    public static string WritePlan(PuloniaTaskPlan plan)
    {
        PuloniaTaskValidator.ValidatePlan(plan);
        return Write(plan);
    }

    /// <summary>
    /// 从 JSON 读取并校验设置方案。
    /// </summary>
    public static PuloniaSettingsProfile ReadProfile(string json)
    {
        var profile = Read<PuloniaSettingsProfile>(json);
        PuloniaTaskValidator.ValidateProfile(profile);
        return profile;
    }

    /// <summary>
    /// 校验后输出设置方案 JSON。
    /// </summary>
    public static string WriteProfile(PuloniaSettingsProfile profile)
    {
        PuloniaTaskValidator.ValidateProfile(profile);
        return Write(profile);
    }

    /// <summary>
    /// 深复制设置方案，供编辑草稿使用。
    /// </summary>
    public static PuloniaSettingsProfile CloneProfile(PuloniaSettingsProfile profile) => ReadProfile(WriteProfile(profile));

    /// <summary>
    /// 深复制计划，保留全部稳定 ID；运行准备使用此入口。
    /// 只在序列化前校验一次：通过校验的计划经 JSON 往返内容不变，副本无需再校验。
    /// </summary>
    public static PuloniaTaskPlan ClonePlan(PuloniaTaskPlan plan) => Read<PuloniaTaskPlan>(WritePlan(plan));

    /// <summary>
    /// 复制整份计划并重建身份及内部节点引用；副本触发器默认禁用，避免重复自动执行。
    /// </summary>
    public static PuloniaTaskPlan CopyPlan(PuloniaTaskPlan plan)
    {
        var copy = ClonePlan(plan);
        copy.Id = PuloniaId.NewPlanId();
        copy.Revision = 0;

        // 节点身份改变后，触发目标必须同步指向副本节点。
        var taskIds = new Dictionary<string, string>(StringComparer.Ordinal);
        AssignNewIds(copy.RootTask, taskIds);
        foreach (var trigger in copy.Triggers)
        {
            trigger.Id = PuloniaId.NewTriggerId();
            trigger.Enabled = false;
            if (trigger.TargetTaskId is { } targetId)
                trigger.TargetTaskId = taskIds[targetId];
        }
        PuloniaTaskValidator.ValidatePlan(copy);
        return copy;
    }

    /// <summary>
    /// 从历史记录恢复提交时固定的不可变运行快照。
    /// </summary>
    public static PuloniaTaskSnapshot ReadSnapshot(string json) => Read<PuloniaTaskSnapshot>(json);

    /// <summary>
    /// 读取并校验当前运行状态文件；只接受当前格式版本，开发期不升级旧版本文件。
    /// </summary>
    public static PuloniaTaskState ReadState(string json)
    {
        // 先按当前严格契约读取；旧版本状态忽略已删除字段后迁移到当前结构，避免升级后旧状态卡死启动
        var token = ReadJObject(json);
        var version = token.Value<int?>("schema_version");
        PuloniaTaskState state;
        if (version == PuloniaTaskState.CurrentSchemaVersion)
        {
            state = ToObject<PuloniaTaskState>(token, CreateSettings());
        }
        else if (version is > 0 and < PuloniaTaskState.CurrentSchemaVersion)
        {
            // 旧版本状态：只剔除已知的已删除字段，其余字段仍按当前严格契约解析
            StripLegacyStateFields(token);
            state = ToObject<PuloniaTaskState>(token, CreateSettings());
            state.SchemaVersion = PuloniaTaskState.CurrentSchemaVersion;
        }
        else
        {
            throw new PuloniaTaskValidationException("state.json",
                $"不支持运行状态格式版本 {version}，当前支持版本 {PuloniaTaskState.CurrentSchemaVersion}。");
        }
        if (state.Sequence < 0 || state.PendingRequests is null || state.PendingArchives is null
            || state.TriggerStates is null)
            throw new PuloniaTaskValidationException("state.json", "运行状态内容不完整或序列无效。");
        if (state.PendingRequests.Count > 10000 || state.PendingArchives.Count > 10000
            || state.TriggerStates.Count > 10000)
            throw new PuloniaTaskValidationException("state.json", "运行状态集合超过支持上限。");
        var triggerKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var trigger in state.TriggerStates)
        {
            if (trigger is null || !triggerKeys.Add(trigger.PlanId + "/" + trigger.TriggerId))
                throw new PuloniaTaskValidationException("state.json/trigger_states", "触发器状态为空或重复。");
            PuloniaTaskValidator.ValidateId(trigger.PlanId, "trigger_state/plan_id");
            PuloniaTaskValidator.ValidateId(trigger.TriggerId, "trigger_state/trigger_id");
            if (trigger.TriggerActivatedAtUtc == default)
                throw new PuloniaTaskValidationException("state.json/trigger_states", "触发器配置版本无效。");
        }
        var runIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in state.PendingRequests)
        {
            ValidateRunRecord(record, "state.json/pending_requests");
            if (record.Status != PuloniaTaskRunStatus.Queued)
                throw new PuloniaTaskValidationException("state.json", "待执行请求必须处于排队状态。");
            AddRunIdentity(record, runIds, "state.json");
        }
        if (state.ActiveRun is { } active)
        {
            ValidateRunRecord(active, "state.json/active_run");
            if (active.Status is not (PuloniaTaskRunStatus.Running or PuloniaTaskRunStatus.Cancelling))
                throw new PuloniaTaskValidationException("state.json", "活动运行状态无效。");
            AddRunIdentity(active, runIds, "state.json");
        }
        foreach (var record in state.PendingArchives)
        {
            ValidateRunRecord(record, "state.json/pending_archives");
            if (record.Status is PuloniaTaskRunStatus.Queued or PuloniaTaskRunStatus.Running
                or PuloniaTaskRunStatus.Cancelling)
                throw new PuloniaTaskValidationException("state.json", "待归档运行尚未结束。");
            AddRunIdentity(record, runIds, "state.json");
        }
        return state;
    }

    /// <summary>
    /// 判断 JSON 是否是可识别但低于当前版本的旧状态文件（用于自动升级失败后的安全备份重置）。
    /// </summary>
    internal static bool IsLegacyStateJson(string json)
    {
        try
        {
            var token = ReadJObject(json);
            return token.Value<int?>("schema_version") is > 0 and var version
                   && version < PuloniaTaskState.CurrentSchemaVersion;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 输出当前运行状态文件。
    /// </summary>
    public static string WriteState(PuloniaTaskState state) => Write(state);

    /// <summary>
    /// 读取不可变历史记录。
    /// </summary>
    public static PuloniaTaskRunRecord ReadRunRecord(string json)
    {
        var token = ReadJObject(json);
        // 旧版本历史记录可能含已删除字段（account_source 等）：只剔除已知旧字段，未知字段仍按严格契约拒绝
        PuloniaTaskRunRecord record;
        if (StripLegacyRunRecordFields(token))
        {
            record = ToObject<PuloniaTaskRunRecord>(token, CreateSettings());
        }
        else
        {
            try
            {
                record = ToObject<PuloniaTaskRunRecord>(token, CreateSettings());
            }
            catch (JsonSerializationException) when (HasLegacyRunRecordMarker(token))
            {
                StripLegacyRunRecordFields(token);
                record = ToObject<PuloniaTaskRunRecord>(token, CreateSettings());
            }
        }
        ValidateRunRecord(record, "history");
        return record;
    }

    /// <summary>
    /// 旧版运行记录已删除字段名（记录顶层）。
    /// </summary>
    private static readonly string[] LegacyRecordKeys =
    [
        "account_source", "uid_check", "observed_uid", "completed_task_addresses",
        "resume_from_task_address", "resumed_from_run_id"
    ];

    /// <summary>
    /// 旧版运行请求已删除字段名（request 对象内）。
    /// </summary>
    private static readonly string[] LegacyRequestKeys =
    [
        "parameter_overrides", "timeout_seconds", "execution_target", "account_id",
        "allow_displace_online_instance", "uid_check", "switch_confirmed"
    ];

    /// <summary>
    /// 判断 JSON 顶层是否含旧版运行记录字段或旧请求字段。
    /// </summary>
    private static bool HasLegacyRunRecordMarker(JObject token) =>
        LegacyRecordKeys.Any(token.ContainsKey)
        || (token["request"] is JObject request && LegacyRequestKeys.Any(request.ContainsKey))
        || (token["node_results"] is JArray nodeResults
            && nodeResults.OfType<JObject>().Any(item => item.ContainsKey("evidence")));

    /// <summary>
    /// 剔除旧版运行记录已删除字段；返回是否确实移除了字段。
    /// </summary>
    private static bool StripLegacyRunRecordFields(JObject token)
    {
        var changed = false;
        foreach (var key in LegacyRecordKeys)
            changed |= token.Remove(key);
        if (token["request"] is JObject request)
        {
            foreach (var key in LegacyRequestKeys)
                changed |= request.Remove(key);
        }
        // 旧版节点结果含已删除的 evidence 字段
        if (token["node_results"] is JArray nodeResults)
        {
            foreach (var item in nodeResults.OfType<JObject>())
                changed |= item.Remove("evidence");
        }
        return changed;
    }

    /// <summary>
    /// 递归剔除旧版状态中各个运行记录的已删除字段。
    /// </summary>
    private static void StripLegacyStateFields(JObject token)
    {
        foreach (var key in new[] { "pending_requests", "pending_archives" })
        {
            if (token[key] is not JArray array)
                continue;
            foreach (var item in array.OfType<JObject>())
                StripLegacyRunRecordFields(item);
        }
        if (token["active_run"] is JObject active)
            StripLegacyRunRecordFields(active);
    }

    /// <summary>
    /// 输出不可变历史记录。
    /// </summary>
    public static string WriteRunRecord(PuloniaTaskRunRecord record) => Write(record);

    /// <summary>
    /// 校验状态和历史共用的运行记录必要字段。
    /// </summary>
    private static void ValidateRunRecord(PuloniaTaskRunRecord record, string path)
    {
        if (record.Request is null
            || string.IsNullOrWhiteSpace(record.PlanName) || string.IsNullOrWhiteSpace(record.SnapshotJson)
            || string.IsNullOrWhiteSpace(record.Message) || record.NodeResults is null
            || record.RouteCompletions is null)
            throw new PuloniaTaskValidationException(path, "运行记录必要字段缺失。");
        PuloniaTaskValidator.ValidateId(record.RunId, path + "/run_id");
        PuloniaInstanceKey.Validate(record.Instance);
        PuloniaTaskValidator.ValidateId(record.Request.PlanId, path + "/plan_id");
        if (record.AccountId is not null)
            PuloniaTaskValidator.ValidateId(record.AccountId, path + "/account_id");
        var attempts = new HashSet<(string, int)>();
        foreach (var completion in record.RouteCompletions)
        {
            // 本次完成的路线必须属于本次运行，同一节点同一次尝试只有一条。
            PuloniaTaskStore.ValidateRouteCompletion(completion, path + "/route_completions");
            if (completion.RunId != record.RunId || !attempts.Add((completion.TaskAddress, completion.Attempt)))
                throw new PuloniaTaskValidationException(path, "本次完成的路线不属于本次运行，或同一节点同一次尝试重复。");
        }
    }

    /// <summary>
    /// 校验当前状态内运行身份不重复。
    /// </summary>
    private static void AddRunIdentity(PuloniaTaskRunRecord record, ISet<string> runIds, string path)
    {
        if (!runIds.Add(record.RunId))
            throw new PuloniaTaskValidationException(path, "运行 ID 在当前状态中重复。");
    }

    /// <summary>
    /// 复制子树供粘贴使用；每个节点生成新 ID，参数仍按同一格式读取。
    /// </summary>
    public static PuloniaTask CopySubtree(PuloniaTask task)
    {
        // 使用临时根进行同一套结构校验；同一对象挂在多处或形成循环时因节点 ID 重复被拒绝，不会进入序列化。
        var wrapper = new PuloniaTaskPlan();
        wrapper.RootTask.Children.Add(task);
        var clone = ClonePlan(wrapper).RootTask.Children[0];
        AssignNewIds(clone);
        return clone;
    }

    /// <summary>
    /// 读取单一对象，拒绝重复键、额外根值、未知属性与过深 JSON。
    /// </summary>
    /// <param name="json">JSON 文本。</param>
    internal static T Read<T>(string json) => ToObject<T>(ReadJObject(json), CreateSettings());

    /// <summary>
    /// 读取单一 JSON 根对象并拒绝重复键、根对象后的额外内容与过深嵌套。
    /// </summary>
    private static JObject ReadJObject(string json)
    {
        using var input = new StringReader(json);
        using var reader = new JsonTextReader(input) { DateParseHandling = DateParseHandling.None, MaxDepth = 256 };
        var token = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
        if (reader.Read())
            throw new JsonSerializationException("JSON 根对象后不能包含其他内容。");
        return token;
    }

    /// <summary>
    /// 使用指定解析配置把已加载的 JSON 对象转换为目标类型；空对象视为错误。
    /// </summary>
    private static T ToObject<T>(JObject token, JsonSerializerSettings settings) =>
        token.ToObject<T>(JsonSerializer.Create(settings))
        ?? throw new JsonSerializationException("JSON 对象不能为空。");

    /// <summary>
    /// 固定格式输出；不使用项目的 System.Text.Json 配置。
    /// </summary>
    internal static string Write(object value) => JsonConvert.SerializeObject(value, CreateSettings());

    /// <summary>
    /// 全部读写共享的契约解析器。DefaultContractResolver 线程安全并按类型缓存契约；
    /// 每次新建会让缓存失效，高频的状态复制和快照读写都要重新反射。
    /// </summary>
    private static readonly DefaultContractResolver SharedContractResolver = new()
    {
        NamingStrategy = new SnakeCaseNamingStrategy()
    };

    /// <summary>
    /// 每次创建独立序列化配置，不共享可变 JsonSerializer 实例；契约解析器共享以复用契约缓存。
    /// </summary>
    private static JsonSerializerSettings CreateSettings() => new()
    {
        Formatting = Formatting.Indented,
        DateParseHandling = DateParseHandling.None,
        TypeNameHandling = TypeNameHandling.None,
        MissingMemberHandling = MissingMemberHandling.Error,
        ContractResolver = SharedContractResolver,
        MaxDepth = 256
    };


    /// <summary>
    /// 递归更新副本身份，不改变原树。
    /// </summary>
    private static void AssignNewIds(PuloniaTask task, IDictionary<string, string>? taskIds = null)
    {
        var originalId = task.Id;
        task.Id = PuloniaId.NewTaskId();
        taskIds?.Add(originalId, task.Id);
        foreach (var child in task.Children)
            AssignNewIds(child, taskIds);
    }

}
