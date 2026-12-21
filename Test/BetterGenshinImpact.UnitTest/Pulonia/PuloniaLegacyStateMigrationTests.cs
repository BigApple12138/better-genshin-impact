using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.Pulonia.Services;

namespace BetterGenshinImpact.UnitTest.Pulonia;

/// <summary>
/// Pulonia 旧版运行状态与历史兼容测试：升级后旧 schema 7 文件可自动迁移或安全备份重置。
/// </summary>
public sealed class PuloniaLegacyStateMigrationTests : IDisposable
{
    /// <summary>本测试独占的临时目录，不接触真实 User/Pulonia。</summary>
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bgi-legacy-" + Random.Shared.Next(100000, 999999));

    /// <summary>旧 schema 7 的运行记录 JSON（含当前版本已删除的 account_source 等字段）。</summary>
    private const string LegacyRecordJson = """
    {
      "instance": "primary",
      "verified_uid": null,
      "account_id": "acc_legacy",
      "account_source": "instance_current",
      "uid_check": "skipped",
      "observed_uid": null,
      "run_id": "run_20261221-232444-xbg9",
      "request": {
        "plan_id": "pln_legacy",
        "server_utc_offset_minutes": 480,
        "timeout_seconds": null,
        "parameter_overrides": {},
        "source": "ui",
        "target_task_id": null,
        "trigger_id": null,
        "occurrence_utc": null,
        "deadline_utc": null,
        "trigger_activated_at_utc": null,
        "busy_policy": 0,
        "allow_displace_online_instance": false
      },
      "plan_name": "旧计划",
      "snapshot_json": "{\"plan_id\":\"pln_legacy\"}",
      "status": 3,
      "current_task_address": null,
      "message": "完成",
      "submitted_at": "2026-12-21T15:24:44+00:00",
      "started_at": "2026-12-21T15:24:45+00:00",
      "finished_at": "2026-12-21T15:25:00+00:00",
      "node_results": [],
      "route_completions": []
    }
    """;

    /// <summary>旧 schema 7 状态 JSON：待归档列表内是旧格式运行记录。</summary>
    private const string LegacyStateJson = """
    {
      "schema_version": 7,
      "sequence": 27,
      "pending_requests": [],
      "active_run": null,
      "pending_archives": [
        {
          "instance": "primary",
          "verified_uid": null,
          "account_id": "acc_legacy",
          "account_source": "instance_current",
          "uid_check": "skipped",
          "observed_uid": null,
          "run_id": "run_20261221-232444-xbg9",
          "request": {
            "plan_id": "pln_legacy",
            "server_utc_offset_minutes": 480,
            "timeout_seconds": null,
            "parameter_overrides": {},
            "source": "ui",
            "target_task_id": null,
            "trigger_id": null,
            "occurrence_utc": null,
            "deadline_utc": null,
            "trigger_activated_at_utc": null,
            "busy_policy": 0,
            "allow_displace_online_instance": false
          },
          "plan_name": "旧计划",
          "snapshot_json": "{\"plan_id\":\"pln_legacy\"}",
          "status": 3,
          "current_task_address": null,
          "message": "完成",
          "submitted_at": "2026-12-21T15:24:44+00:00",
          "started_at": "2026-12-21T15:24:45+00:00",
          "finished_at": "2026-12-21T15:25:00+00:00",
          "node_results": [],
          "route_completions": []
        }
      ],
      "trigger_states": []
    }
    """;

    /// <summary>旧 schema 7 状态应忽略已删除字段并升级为当前版本，保留待归档记录。</summary>
    [Fact]
    public void ReadState_LegacySchema_MigratesToCurrentVersion()
    {
        var state = PuloniaTaskJson.ReadState(LegacyStateJson);

        Assert.Equal(PuloniaTaskState.CurrentSchemaVersion, state.SchemaVersion);
        Assert.Equal(27, state.Sequence);
        var archived = Assert.Single(state.PendingArchives);
        Assert.Equal("run_20261221-232444-xbg9", archived.RunId);
        Assert.Equal("pln_legacy", archived.Request.PlanId);
    }

    /// <summary>旧历史记录含已删除字段时应可兼容读取，而未知的随机字段仍应拒绝。</summary>
    [Fact]
    public void ReadRunRecord_LegacyRecord_ReadsButUnknownFieldStillRejected()
    {
        var record = PuloniaTaskJson.ReadRunRecord(LegacyRecordJson);

        Assert.Equal("run_20261221-232444-xbg9", record.RunId);
        Assert.Equal("旧计划", record.PlanName);

        var corrupted = LegacyRecordJson.Replace("\"plan_name\": \"旧计划\"", "\"plan_name\": \"旧计划\", \"unexpected_field\": 1");
        Assert.Throws<Newtonsoft.Json.JsonSerializationException>(() => PuloniaTaskJson.ReadRunRecord(corrupted));
    }

    /// <summary>旧版状态优先通过迁移加载，启动不再因旧字段报错。</summary>
    [Fact]
    public async Task LoadStateAsync_LegacyState_MigratesWithoutBlocking()
    {
        var statePath = Path.Combine(_directory, "instances", "primary", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        await File.WriteAllTextAsync(statePath, LegacyStateJson);

        using var store = new PuloniaTaskStore(_directory);
        var loaded = await store.LoadStateAsync(PuloniaInstanceKey.Primary);

        Assert.Equal(PuloniaTaskState.CurrentSchemaVersion, loaded.State.SchemaVersion);
        Assert.Single(loaded.State.PendingArchives);
        Assert.Null(loaded.Notice);
    }

    /// <summary>旧版状态无法升级时备份旧文件并返回空状态，不再抛出阻塞运行。</summary>
    [Fact]
    public async Task LoadStateAsync_UnmigratableLegacyState_QuarantinesAndReturnsEmptyState()
    {
        var statePath = Path.Combine(_directory, "instances", "primary", "state.json");
        Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
        const string invalidLegacy = """{"schema_version":7,"sequence":1,"pending_requests":[],"active_run":null,"pending_archives":[{"broken":true}],"trigger_states":[]}""";
        await File.WriteAllTextAsync(statePath, invalidLegacy);
        await File.WriteAllTextAsync(statePath + ".bak", invalidLegacy);

        using var store = new PuloniaTaskStore(_directory);
        var loaded = await store.LoadStateAsync(PuloniaInstanceKey.Primary);

        Assert.Equal(PuloniaTaskState.CurrentSchemaVersion, loaded.State.SchemaVersion);
        Assert.Empty(loaded.State.PendingArchives);
        Assert.Contains("旧版运行状态", loaded.Notice);
        Assert.False(File.Exists(statePath));
        Assert.False(File.Exists(statePath + ".bak"));
        Assert.NotEmpty(Directory.GetFiles(Path.GetDirectoryName(statePath)!, "state.json.legacy-*"));
    }

    /// <summary>旧 schema 4 计划应移除资源版本字段，并把旧战斗参数映射到新的 combat 设置。</summary>
    [Fact]
    public void ReadPlan_LegacySchema4_MigratesResourceVersionAndCombatParams()
    {
        const string legacyPlan = """
        {
          "id": "pln_legacy",
          "schema_version": 4,
          "revision": 1,
          "name": "旧计划",
          "description": null,
          "purpose": 0,
          "root_task": {
            "id": "tsk_root",
            "name": "根分组",
            "task_type": "group",
            "path": null,
            "resource_version": null,
            "is_enabled": true,
            "parameters": {},
            "settings": {},
            "children": [
              {
                "id": "tsk_resin",
                "name": "体力计划",
                "task_type": "solo.resin_plan",
                "path": null,
                "resource_version": null,
                "is_enabled": true,
                "parameters": {
                  "domain": {
                    "enabled": true,
                    "param": {
                      "resource_version": null,
                      "combat_strategy_path": "自动连招（实验）",
                      "party_name": "国家队"
                    }
                  }
                },
                "settings": {},
                "children": [],
                "policy": {},
                "source": null
              }
            ],
            "policy": {},
            "source": null
          },
          "triggers": [],
          "account_id": null
        }
        """;

        var plan = PuloniaTaskJson.ReadPlan(legacyPlan);

        Assert.Equal(PuloniaTaskPlan.CurrentSchemaVersion, plan.SchemaVersion);
        var resin = Assert.Single(plan.RootTask.Children);
        var domain = (Newtonsoft.Json.Linq.JObject)resin.Parameters["domain"]!["param"]!;
        Assert.Null(domain["resource_version"]);
        Assert.Null(domain["combat_strategy_path"]);
        Assert.Equal("自动连招（实验）", domain["combat"]!["strategy"]!.ToString());
        Assert.Equal("国家队", domain["combat"]!["party_name"]!.ToString());
    }

    /// <summary>清理测试临时目录。</summary>
    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
