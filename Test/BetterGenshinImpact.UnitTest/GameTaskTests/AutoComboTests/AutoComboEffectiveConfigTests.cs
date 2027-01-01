using System.IO;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Llm;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using CsTrees.Display;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoComboTests;

/// <summary>
/// 自动连招建树配置合并测试：验证自动连招卡片留空时回退到智能任务统一 LLM 配置。
/// </summary>
public sealed class AutoComboEffectiveConfigTests
{
    /// <summary>
    /// 未配置统一 LlmConfig 时应回退兼容 SmartTaskConfig；同时配置时优先使用新 LlmConfig。
    /// </summary>
    [Fact]
    public void TryResolveConnection_FallsBackToSmartTaskConfigAndPrefersLlmConfig()
    {
        var config = new AllConfig();
        config.SmartTaskConfig.Provider = "openai";
        config.SmartTaskConfig.ModelName = "smart-model";
        config.SmartTaskConfig.Endpoint = "https://example.test/v1";
        config.SmartTaskConfig.ApiKey = "smart-key";

        var fallback = AutoComboBuildTask.TryResolveConnection(config, allowsFishRelief: true);
        Assert.NotNull(fallback);
        Assert.Equal(LlmApi.OpenAi, fallback!.Api);
        Assert.Equal("smart-model", fallback.Model);
        Assert.Equal("https://example.test/v1", fallback.Endpoint);
        Assert.Equal("smart-key", fallback.ApiKey);

        config.LlmConfig.Providers.Add(new LlmProvider
        {
            Id = "p1",
            Name = "统一供应商",
            Api = LlmApi.Anthropic,
            Endpoint = "https://combo.example.test",
            Models = [new LlmModel { Name = "combo-model" }]
        });
        config.AutoComboBuildConfig.SelectedModel = new LlmModelReference("p1", "combo-model");

        var preferred = AutoComboBuildTask.TryResolveConnection(config, allowsFishRelief: true);
        Assert.NotNull(preferred);
        Assert.Equal(LlmApi.Anthropic, preferred!.Api);
        Assert.Equal("combo-model", preferred.Model);
        Assert.Equal("https://combo.example.test", preferred.Endpoint);

        // Agent 控制台优先读取 SmartTaskConfig
        var smartPreferred = AutoComboBuildTask.TryResolveConnection(config, preferSmartConfig: true);
        Assert.NotNull(smartPreferred);
        Assert.Equal("smart-model", smartPreferred!.Model);
    }

    /// <summary>
    /// 只填写旧 SmartTaskConfig.ModelName 而未填写 Endpoint 时，不得截断回退到统一 LlmConfig，
    /// 应复用统一 LlmConfig 的供应商地址并应用 ModelName 覆盖。
    /// </summary>
    [Fact]
    public void TryResolveConnection_WhenSmartConfigOnlySetsModelName_FallsBackToLlmConfigEndpointAndOverridesModel()
    {
        var config = new AllConfig();
        config.LlmConfig.Providers.Add(new LlmProvider
        {
            Id = "local_p",
            Name = "本机兼容服务",
            Api = LlmApi.OpenAi,
            Endpoint = "http://127.0.0.1:11434/v1",
            Models = [new LlmModel { Name = "default-model" }]
        });
        config.AutoComboBuildConfig.SelectedModel = new LlmModelReference("local_p", "default-model");
        config.SmartTaskConfig.ModelName = "override-model";

        var resolved = AutoComboBuildTask.TryResolveConnection(config, allowsFishRelief: false, preferSmartConfig: true);
        Assert.NotNull(resolved);
        Assert.Equal(LlmApi.OpenAi, resolved!.Api);
        Assert.Equal("http://127.0.0.1:11434/v1", resolved.Endpoint);
        Assert.Equal("override-model", resolved.Model);
    }

    /// <summary>
    /// 验证八重神子 EEE / Q 后接 EEE 与钟离长按 E 等关键技能特性已写入角色档案与建树提示词。
    /// </summary>
    [Fact]
    public void AvatarProfilesAndPrompts_IncludeMultiChargeAndBurstResetGuidance()
    {
        var yae = AvatarProfiles.TryGet("八重神子");
        Assert.NotNull(yae);
        Assert.Contains("3次", yae!.Description);
        Assert.Contains("杀生樱", yae.Description);
        Assert.Contains("重置", yae.Description);

        var zhongli = AvatarProfiles.TryGet("钟离");
        Assert.NotNull(zhongli);
        Assert.Contains("hold=true", zhongli!.Description);

        var prompt = AutoComboBuildPrompts.BuildMain(
            ["白术", "夜兰", "纳西妲", "八重神子"],
            new AutoComboBuildConfig(),
            NullLogger.Instance);
        Assert.Contains("多段充能", prompt);
        Assert.Contains("UseSkillTimesIfReady", prompt);
        Assert.Contains("times=3", prompt);
    }

    /// <summary>
    /// 验证每队单文件无版本号缓存：含旧 Version 字段的合法缓存可直接重放加载，
    /// 覆盖 IsLowHp / UseSkillTimes / UseSkillTimesIfReady / Undo 等全部节点，且空/损坏缓存安全忽略。
    /// </summary>
    [Fact]
    public async Task AutoComboCacheStore_VersionlessReplayRoundTrip_LoadsLegacyAndIgnoresCorrupt()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_combo_cache_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var names = new[] { "白术", "夜兰", "纳西妲", "八重神子" };
            var avatars = names.Select((n, i) =>
            {
                var avatar = (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar));
                avatar.Name = n;
                avatar.Index = i + 1;
                return avatar;
            }).ToArray();

            var calls = new List<AutoComboCacheStore.RecordedToolCall>
            {
                new() { Name = "Selector", Arguments = JObject.FromObject(new { name = "战斗主循环" }) },
                new() { Name = "Sequence", Arguments = JObject.FromObject(new { name = "低血保命" }) },
                new() { Name = "IsLowHp", Arguments = JObject.FromObject(new { name = "检测低血量" }) },
                new() { Name = "UseSkillIfReady", Arguments = JObject.FromObject(new { name = "白术E瞬抬", avatarName = "白术", hold = false }) },
                new() { Name = "Undo", Arguments = new JObject() },
                new() { Name = "UseSkillIfReady", Arguments = JObject.FromObject(new { name = "白术E瞬抬治疗", avatarName = "白术", hold = false }) },
                new() { Name = "UseBurst", Arguments = JObject.FromObject(new { name = "白术Q持续治疗", avatarName = "白术" }) },
                new() { Name = "End", Arguments = new JObject() },
                new() { Name = "UseSkillTimesIfReady", Arguments = JObject.FromObject(new { name = "八重E三次", avatarName = "八重神子", times = 3, hold = false }) },
                new() { Name = "UseSkillTimes", Arguments = JObject.FromObject(new { name = "夜兰E", avatarName = "夜兰", times = 1, hold = false }) },
                new() { Name = "Attack", Arguments = JObject.FromObject(new { name = "纳西妲普攻", avatarName = "纳西妲" }) },
                new() { Name = "End", Arguments = new JObject() },
                new() { Name = "BuildTree", Arguments = new JObject() },
            };

            var filePath = AutoComboCacheStore.Save(
                names,
                "test-model",
                string.Empty,
                string.Empty,
                calls,
                [],
                DateTimeOffset.Now,
                NullLogger.Instance,
                tempDir);

            // 落盘 JSON 不应再包含 Version 字段
            var savedJson = await File.ReadAllTextAsync(filePath);
            Assert.DoesNotContain("\"Version\"", savedJson);

            var session = await AutoComboCacheStore.TryLoadAsync(avatars, NullLogger.Instance, CancellationToken.None, tempDir);
            Assert.NotNull(session);
            var (root, _) = session!.BindAndBuild();
            var ascii = Display.AsciiTree(root);

            // 写入旧版风格带 Version:1 的缓存并附带正确 ASCII，应直接兼容加载
            var legacyObj = JObject.Parse(savedJson);
            legacyObj["Version"] = 1;
            legacyObj["MainTreeAscii"] = ascii;
            await File.WriteAllTextAsync(filePath, legacyObj.ToString(Formatting.Indented));

            var loadedLegacy = await AutoComboCacheStore.TryLoadAsync(avatars, NullLogger.Instance, CancellationToken.None, tempDir);
            Assert.NotNull(loadedLegacy);

            // 写入损坏与空缓存文件，清单查询只应返回有效队伍
            await File.WriteAllTextAsync(Path.Combine(tempDir, "broken.json"), "{ invalid json");
            await File.WriteAllTextAsync(Path.Combine(tempDir, "empty.json"), "{\"Avatars\":[\"甘雨\"],\"MainCalls\":[]}");

            Assert.True(AutoComboCacheStore.HasAnyValidCache(tempDir));
            var list = AutoComboCacheStore.ListCachedTeamDisplayNames(tempDir);
            Assert.Single(list);
            Assert.Equal("白术·夜兰·纳西妲·八重神子", list[0]);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    /// <summary>
    /// 验证 ExtractExecutedCalls 会剔除 ResetTree 之前的废弃节点草稿，但保留 SetManualSkillCd 设置。
    /// </summary>
    [Fact]
    public void ExtractExecutedCalls_StripsResetDraftsButKeepsManualSkillCd()
    {
        var messages = new List<ChatMessage>
        {
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "SetManualSkillCd", new Dictionary<string, object?> { ["avatarName"] = "八重神子", ["seconds"] = 4 }),
                new FunctionCallContent("c2", "Selector", new Dictionary<string, object?> { ["name"] = "废弃草稿" }),
                new FunctionCallContent("c3", "ResetTree", new Dictionary<string, object?>()),
                new FunctionCallContent("c4", "Selector", new Dictionary<string, object?> { ["name"] = "最终树" }),
                new FunctionCallContent("c5", "BuildTree", new Dictionary<string, object?>()),
            ]),
            new(ChatRole.Tool,
            [
                new FunctionResultContent("c1", "ok"),
                new FunctionResultContent("c2", "ok"),
                new FunctionResultContent("c3", "ok"),
                new FunctionResultContent("c4", "ok"),
                new FunctionResultContent("c5", "ok"),
            ])
        };

        var calls = AutoComboCacheStore.ExtractExecutedCalls(new ChatResponse(messages));
        Assert.Equal(["SetManualSkillCd", "Selector", "BuildTree"], calls.Select(c => c.Name).ToArray());
        Assert.Equal("最终树", calls[1].Arguments["name"]?.ToString());

        // 若无任何工具结果或 ResetTree 为最后一步，均应返回空列表避免落盘半成品
        var noResults = new List<ChatMessage>
        {
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "Selector", new Dictionary<string, object?> { ["name"] = "未执行" })])
        };
        Assert.Empty(AutoComboCacheStore.ExtractExecutedCalls(new ChatResponse(noResults)));

        var trailingReset = new List<ChatMessage>
        {
            new(ChatRole.Assistant,
            [
                new FunctionCallContent("c1", "SetManualSkillCd", new Dictionary<string, object?> { ["avatarName"] = "八重神子", ["seconds"] = 4 }),
                new FunctionCallContent("c2", "ResetTree", new Dictionary<string, object?>()),
            ]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", "ok"), new FunctionResultContent("c2", "ok")])
        };
        Assert.Empty(AutoComboCacheStore.ExtractExecutedCalls(new ChatResponse(trailingReset)));
    }
}
