using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.CharacterDevelopment.BuildPlan;
using BetterGenshinImpact.Pulonia.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.ViewModel.Windows.Pulonia;

/// <summary>
/// “AI 生成培养方案”弹窗视图模型：收集角色与培养目标，调用 LLM 生成方案，
/// 在本地编译校验后展示预览，用户确认后返回待保存的 Pulonia 任务计划。
/// </summary>
public partial class CharacterBuildPlanDialogViewModel : ObservableObject
{
    /// <summary>配置根，提供自动连招卡片里的 LLM 服务商、地址、密钥与默认模型名。</summary>
    private readonly AllConfig _config;

    /// <summary>任务能力定义，用于把方案步骤校验并编译为 Pulonia 任务节点。</summary>
    private readonly IReadOnlyList<PuloniaTaskDefinition> _definitions;

    /// <summary>日志。</summary>
    private readonly ILogger<CharacterBuildPlanDialogViewModel> _logger =
        App.GetLogger<CharacterBuildPlanDialogViewModel>();

    /// <summary>首次生成时加载的合法目标目录，随后复用。</summary>
    private CharacterBuildPlanCatalog? _catalog;

    /// <summary>最近一次生成并成功编译的任务计划，确认保存时返回。</summary>
    private PuloniaTaskPlan? _compiledPlan;

    /// <summary>目标角色名称。</summary>
    [ObservableProperty]
    private string _characterName = string.Empty;

    /// <summary>玩家填写的培养目标描述。</summary>
    [ObservableProperty]
    private string _goalText = string.Empty;

    /// <summary>可选的参考资料文本，例如游戏内圣遗物推荐/统计页复制内容。</summary>
    [ObservableProperty]
    private string _referenceText = string.Empty;

    /// <summary>可选的模型名覆盖；留空复用自动连招卡片的模型。</summary>
    [ObservableProperty]
    private string _modelName = string.Empty;

    /// <summary>当前操作状态或错误说明。</summary>
    [ObservableProperty]
    private string _statusMessage = "填写角色与目标后点击“生成方案”；生成不会自动开始执行任务。";

    /// <summary>生成方案预览文本，确认前只读展示。</summary>
    [ObservableProperty]
    private string _previewText = string.Empty;

    /// <summary>是否正在请求 LLM 或编译方案。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand), nameof(ConfirmCommand))]
    private bool _isBusy;

    /// <summary>是否已有可保存的方案预览。</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _hasPreviewPlan;

    /// <summary>确认后返回的任务计划；取消时为 null。</summary>
    public PuloniaTaskPlan? Result { get; private set; }

    /// <summary>当前自动连招/统一模型配置中默认模型的提示文本。</summary>
    public string ModelHint
    {
        get
        {
            var model = _config.LlmConfig.Find(_config.AutoComboBuildConfig.SelectedModel, allowsFishRelief: false)?.Model.Name
                        ?? _config.SmartTaskConfig.ModelName;
            return string.IsNullOrWhiteSpace(model)
                ? "留空则使用统一模型管理中的模型（当前未填写，请在此填写）"
                : $"留空则使用统一模型管理中的模型（当前：{model}）";
        }
    }

    /// <summary>请求宿主窗口按确认（true）或取消（false）关闭。</summary>
    public event EventHandler<bool>? RequestClose;

    /// <summary>
    /// 建立弹窗视图模型。
    /// </summary>
    /// <param name="config">配置根。</param>
    /// <param name="definitions">任务能力定义。</param>
    public CharacterBuildPlanDialogViewModel(AllConfig config, IReadOnlyList<PuloniaTaskDefinition> definitions)
    {
        _config = config;
        _definitions = definitions;
    }

    /// <summary>尚未忙时允许发起生成请求。</summary>
    private bool CanGenerate() => !IsBusy;

    /// <summary>已有编译通过的方案且不忙时允许保存。</summary>
    private bool CanConfirm() => !IsBusy && HasPreviewPlan;

    /// <summary>
    /// 校验输入并调用 LLM 生成培养方案；随后在本地解析、校验并编译为任务计划预览。
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanGenerate))]
    private async Task GenerateAsync()
    {
        var character = CharacterName.Trim();
        var goal = GoalText.Trim();
        if (character.Length == 0)
        {
            StatusMessage = "请填写角色名。";
            return;
        }

        if (goal.Length == 0)
        {
            StatusMessage = "请填写培养目标，例如目标等级、天赋等级、武器或圣遗物方向。";
            return;
        }

        IsBusy = true;
        HasPreviewPlan = false;
        _compiledPlan = null;
        PreviewText = string.Empty;
        StatusMessage = "正在请求大模型生成培养方案…";
        try
        {
            _catalog ??= CharacterBuildPlanCatalog.LoadDefault();
            var request = $"角色：{character}\n培养目标：{goal}";
            var result = await LlmCharacterBuildPlanner.GenerateAsync(_config, ModelName, request, ReferenceText,
                _catalog, _logger);
            if (result.Plan is null)
            {
                StatusMessage = result.Error ?? "生成培养方案失败。";
                return;
            }

            var compiled = CharacterBuildPlanCompiler.Compile(result.Plan, _definitions);
            _compiledPlan = compiled;
            PreviewText = CharacterBuildPlanCompiler.BuildPreview(result.Plan, compiled);
            HasPreviewPlan = true;
            StatusMessage = result.Plan.Warnings.Count > 0
                ? $"方案已生成（已忽略 {result.Plan.Warnings.Count} 项无效内容，见预览），确认后保存。"
                : "方案已生成，确认后保存为任务计划。";
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "角色培养方案生成或编译失败");
            StatusMessage = $"生成或编译方案失败：{e.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>确认方案，把已编译的任务计划交给调用方保存。</summary>
    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Confirm()
    {
        if (_compiledPlan is null)
        {
            return;
        }

        Result = _compiledPlan;
        RequestClose?.Invoke(this, true);
    }

    /// <summary>取消并关闭弹窗，不保存任何内容。</summary>
    [RelayCommand]
    private void Cancel()
    {
        Result = null;
        RequestClose?.Invoke(this, false);
    }
}
