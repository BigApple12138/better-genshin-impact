using System.Windows.Controls;
using BetterGenshinImpact.ViewModel.Pages;

namespace BetterGenshinImpact.View.Pages;

/// <summary>
/// AgentGI 智能控制台页面：聚合自然语言任务入口、人工接管（HITL）、统一 LLM 配置与实时轨迹流。
/// </summary>
public partial class AgentConsolePage : UserControl
{
    /// <summary>
    /// 控制台页面视图模型。
    /// </summary>
    public AgentConsolePageViewModel ViewModel { get; }

    /// <summary>
    /// 通过依赖注入初始化页面。
    /// </summary>
    public AgentConsolePage(AgentConsolePageViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = this;
        InitializeComponent();
    }
}
