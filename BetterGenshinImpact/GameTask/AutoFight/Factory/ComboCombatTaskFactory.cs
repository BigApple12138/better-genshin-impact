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
/// 消费 AutoComboRuntime 中已构建的建树会话（尚未建树时由工厂报错终止）
/// </summary>
public class ComboCombatTaskFactory : ICombatTaskFactory
{
    /// <summary>
    /// 创建消费当前建树会话的连招行为树运行任务；重启后内存会话为空时，由 <see cref="AutoComboRunTask"/> 自动从 <c>User\AutoComboCache</c> 加载缓存或按需建树
    /// </summary>
    /// <param name="runtime">战斗任务所在的运行环境</param>
    /// <param name="config">配置根</param>
    /// <returns>连招行为树运行任务</returns>
    public ISoloTask<AutoFightParam, NoData> CreateTask(GameRuntime runtime, AllConfig config)
    {
        return new AutoComboRunTask(runtime, config, AutoComboRuntime.Session);
    }

    /// <summary>本工厂支持的策略类型。</summary>
    public CombatStrategyKind Kinds => CombatStrategyKind.Combo;
}
