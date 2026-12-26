using System;
using System.Linq;
using BetterGenshinImpact.GameTask.AutoCombo;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Strategy;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Controls.CombatStrategy;

/// <summary>自动连招说明与建树状态，允许在未建树时保存选择。</summary>
public partial class ComboCategoryViewModel : StrategyCategoryViewModel
{
    /// <summary>统一选择回调。</summary>
    private readonly Action<CombatStrategyRef> _select;
    /// <summary>是否已经有建树会话。</summary>
    [ObservableProperty] private bool _isTreeBuilt;
    /// <summary>当前会话的角色列表或未建树说明。</summary>
    [ObservableProperty] private string _statusText = "";

    /// <summary>创建自动连招类别。</summary>
    public ComboCategoryViewModel(Action<CombatStrategyRef> select) : base(CombatStrategyKind.Combo, AutoFightParam.ComboStrategyName) => _select = select;

    /// <summary>每次打开时读取最新建树会话，若内存为空则检查本地持久化缓存。</summary>
    public void Refresh()
    {
        var session = AutoComboRuntime.Session;
        if (session != null)
        {
            IsTreeBuilt = true;
            StatusText = "已建树：" + string.Join(" · ", session.Avatars.Select(a => a.Name));
            return;
        }

        var cachedTeams = AutoComboCacheStore.ListCachedTeamDisplayNames();
        if (cachedTeams.Count > 0)
        {
            IsTreeBuilt = true;
            StatusText = "已缓存队伍：" + string.Join(" / ", cachedTeams) + "（匹配当前队伍时自动加载，否则自动建树）";
            return;
        }

        IsTreeBuilt = false;
        StatusText = "⚠ 尚未建树，运行时将自动调用 LLM 建树并缓存到本地。";
    }

    /// <summary>使用自动连招，实际运行时由工厂检查建树状态。</summary>
    [RelayCommand]
    private void Select() => _select(CombatStrategyResolver.Parse(AutoFightParam.ComboStrategyName));
}
