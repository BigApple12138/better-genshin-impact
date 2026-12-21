using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;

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
}
