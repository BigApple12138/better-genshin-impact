using System;
using System.Windows;
using BetterGenshinImpact.Helpers.Ui;
using BetterGenshinImpact.Pulonia.Models;
using BetterGenshinImpact.ViewModel.Windows.Pulonia;
using Wpf.Ui.Controls;

namespace BetterGenshinImpact.View.Windows.Pulonia;

/// <summary>
/// AI 生成培养方案弹窗：输入角色与目标，预览 LLM 生成并本地编译后的任务计划，确认后返回计划模型。
/// </summary>
public partial class CharacterBuildPlanDialog : FluentWindow
{
    /// <summary>弹窗使用的视图模型。</summary>
    public CharacterBuildPlanDialogViewModel ViewModel { get; }

    /// <summary>
    /// 使用视图模型建立弹窗并订阅关闭请求。
    /// </summary>
    /// <param name="viewModel">培养方案弹窗视图模型。</param>
    public CharacterBuildPlanDialog(CharacterBuildPlanDialogViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = ViewModel;
        InitializeComponent();
        SourceInitialized += (_, _) => WindowHelper.TryApplySystemBackdrop(this);
        ViewModel.RequestClose += OnRequestClose;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>
    /// 以模态方式显示弹窗；用户确认保存时返回已编译的 Pulonia 任务计划，取消时返回 null。
    /// </summary>
    /// <param name="viewModel">培养方案弹窗视图模型。</param>
    /// <param name="owner">所属窗口；为空时使用主窗口。</param>
    /// <returns>用户确认的任务计划；取消时为 null。</returns>
    public static PuloniaTaskPlan? Show(CharacterBuildPlanDialogViewModel viewModel, Window? owner = null)
    {
        var dialog = new CharacterBuildPlanDialog(viewModel)
        {
            Owner = owner ?? Application.Current.MainWindow
        };
        return dialog.ShowDialog() == true ? viewModel.Result : null;
    }

    /// <summary>打开后聚焦角色名输入框。</summary>
    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        CharacterNameTextBox.Focus();
    }

    /// <summary>响应视图模型的确认或取消请求。</summary>
    private void OnRequestClose(object? sender, bool result) => DialogResult = result;

    /// <summary>窗口关闭时解除事件订阅。</summary>
    private void OnClosed(object? sender, EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        Loaded -= OnLoaded;
        Closed -= OnClosed;
    }
}
