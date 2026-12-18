using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Runtime;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// 智能每日委托的技能级工具：每个技能自行完成前置检查、操作闭环与超时/取消处理，
/// 以结构化结果码返回结果，不向决策层抛出业务异常。
/// </summary>
public interface ISmartSkill
{
    /// <summary>
    /// 工具名（LLM 决策白名单与日志使用的稳定标识）。
    /// </summary>
    string Name { get; }

    /// <summary>
    /// 工具说明（行为、参数与结果码的中文描述）。
    /// </summary>
    string Description { get; }

    /// <summary>
    /// 执行技能。
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境。</param>
    /// <param name="config">配置根。</param>
    /// <param name="session">本次运行的会话状态，技能可读取或更新最近委托/追踪信息。</param>
    /// <param name="args">LLM 传入的工具参数对象（缺省时为空对象）。</param>
    /// <param name="ct">取消令牌；取消或运行环境停止时抛出取消/停止异常。</param>
    /// <returns>工具执行结果。</returns>
    Task<SmartToolResult> ExecuteAsync(GameRuntime runtime, AllConfig config, SmartSkillSession session, JObject args, CancellationToken ct);
}
