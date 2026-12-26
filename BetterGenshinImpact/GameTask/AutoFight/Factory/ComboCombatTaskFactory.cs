using BetterGenshinImpact.GameTask.AutoFight.Strategy;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Helpers;
using System;
using Wpf.Ui.Violeta.Controls;

namespace BetterGenshinImpact.GameTask.AutoFight.Factory;

/// <summary>
/// 自动连招（LLM 行为树）工厂 — 创建 AutoComboRunTask
/// 不对应任何策略文件：策略名为 AutoFightParam.ComboStrategyName 时路由到此，
/// 统一传 null 会话交由 AutoComboRunTask 按当前队伍自动复用内存会话、重放本地缓存或按需 LLM 建树
/// </summary>
public class ComboCombatTaskFactory : ICombatTaskFactory
{
    /// <summary>
    /// 创建连招行为树运行任务：统一传 null 会话，由 <see cref="AutoComboRunTask"/> 按当前真实队伍
    /// 依次尝试「同队内存会话 → 本地 <c>User\AutoComboCache</c> 0-LLM 重放 → 按需 LLM 建树」，避免误用旧队伍会话。
    /// </summary>
    /// <param name="runtime">战斗任务所在的运行环境</param>
    /// <param name="config">配置根</param>
    /// <returns>连招行为树运行任务</returns>
    public ISoloTask<AutoFightParam, NoData> CreateTask(GameRuntime runtime, AllConfig config)
    {
        return new AutoComboRunTask(runtime, config, null);
    }

    /// <summary>本工厂支持的策略类型。</summary>
    public CombatStrategyKind Kinds => CombatStrategyKind.Combo;
}
