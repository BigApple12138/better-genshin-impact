using System.IO;
using System.Runtime.CompilerServices;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoComboTests;

/// <summary>
/// 自动连招建树配置合并测试：验证自动连招卡片留空时回退到智能任务统一 LLM 配置。
/// </summary>
public sealed class AutoComboEffectiveConfigTests
{
    /// <summary>
    /// 自动连招卡片模型/端点/密钥为空时应使用智能任务配置，卡片显式填写时优先使用卡片配置。
    /// </summary>
    [Fact]
    public void ResolveEffectiveBuildConfig_FallsBackToSmartTaskConfigAndPrefersComboOverrides()
    {
        var config = new AllConfig();
        config.AutoComboBuildConfig.Provider = "openai";
        config.AutoComboBuildConfig.ModelName = "";
        config.AutoComboBuildConfig.PlanningLlmEndpoint = "";
        config.AutoComboBuildConfig.ApiKey = "";

        config.SmartTaskConfig.Provider = "openai";
        config.SmartTaskConfig.ModelName = "smart-model";
        config.SmartTaskConfig.Endpoint = "https://example.test/v1";
        config.SmartTaskConfig.ApiKey = "smart-key";

        var fallback = AutoComboBuildTask.ResolveEffectiveBuildConfig(config);

        Assert.Equal("smart-model", fallback.ModelName);
        Assert.Equal("https://example.test/v1", fallback.PlanningLlmEndpoint);
        Assert.Equal("smart-key", fallback.ApiKey);

        config.AutoComboBuildConfig.ModelName = "combo-model";
        config.AutoComboBuildConfig.PlanningLlmEndpoint = "https://combo.example.test/v1";
        config.AutoComboBuildConfig.ApiKey = "combo-key";

        var overridden = AutoComboBuildTask.ResolveEffectiveBuildConfig(config);

        Assert.Equal("combo-model", overridden.ModelName);
        Assert.Equal("https://combo.example.test/v1", overridden.PlanningLlmEndpoint);
        Assert.Equal("combo-key", overridden.ApiKey);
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
    /// 验证缓存 schema 升至 v3 后，旧版 v1 / v2 缓存会被自动判定无效并触发按新版智能建树重建。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AutoComboCacheStore_RejectsLegacySchemas(int legacyVersion)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"bgi_combo_cache_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var names = new[] { "白术", "夜兰", "纳西妲", "八重神子" };
            var filePath = AutoComboCacheStore.GetCacheFilePath(names, tempDir);
            var legacy = new AutoComboCacheStore.AutoComboCacheDocument
            {
                Version = legacyVersion,
                TeamKey = AutoComboCacheStore.BuildTeamKey(names),
                Avatars = [.. names],
                MainCalls = [new AutoComboCacheStore.RecordedToolCall { Name = "BuildTree" }]
            };
            await File.WriteAllTextAsync(filePath, JsonConvert.SerializeObject(legacy));

            var loaded = await AutoComboCacheStore.TryLoadAsync(
                names.Select((n, i) => (Avatar)RuntimeHelpers.GetUninitializedObject(typeof(Avatar))).ToArray(),
                NullLogger.Instance,
                CancellationToken.None,
                tempDir);
            Assert.Null(loaded);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
