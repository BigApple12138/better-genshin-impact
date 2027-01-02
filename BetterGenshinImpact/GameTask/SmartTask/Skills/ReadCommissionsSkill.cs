using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// read_commissions：打开冒险之证委托页读取每日委托进度与候选委托，并返回主界面。
/// </summary>
public sealed class ReadCommissionsSkill : ISmartSkill
{
    /// <summary>
    /// 结果 Data 中返回的 OCR 摘录最大长度。
    /// </summary>
    private const int MaxOcrExcerptLength = 600;

    /// <inheritdoc />
    public string Name => "read_commissions";

    /// <inheritdoc />
    public string Description => "回到主界面并打开冒险之证委托页，OCR 读取每日委托进度与候选委托名；无参数。结果码：ok / page_not_reached / ocr_empty。";

    /// <inheritdoc />
    public async Task<SmartToolResult> ExecuteAsync(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        JObject args,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);

        try
        {
            ct.ThrowIfCancellationRequested();

            // 1. 读取委托页（内部负责打开委托页、OCR 解析并在结束时返回主界面）
            var reader = new CommissionPageReader(runtime, config, ct);
            var capture = await reader.ReadAsync(ct);
            if (capture == null)
            {
                return new SmartToolResult(false, "page_not_reached", "未能打开冒险之证委托页");
            }

            // 2. OCR 结果为空或未解析出进度/委托名时视为读取失败
            var list = capture.List;
            if (!list.Recognized || string.IsNullOrWhiteSpace(capture.OcrText))
            {
                return new SmartToolResult(false, "ocr_empty", "委托页 OCR 未识别到进度或委托名");
            }

            // 3. 记录到会话，并在 Data 中返回进度、候选委托名与 OCR 摘录
            var prevDone = session.LastCommissions is { Recognized: true } prev ? prev.DoneCount : (int?)null;
            session.LastCommissions = list;
            if (prevDone != null && list.DoneCount > prevDone.Value)
            {
                // 优先消费 GameObserver 在完成闪字或自动切追踪前保存的上一条委托标题，避免误屏蔽新切出的未完成委托
                var pendingCompleted = session.PendingCompletedCommissionTitle?.Trim();
                if (!string.IsNullOrWhiteSpace(pendingCompleted))
                {
                    var normPending = SmartSkillSession.NormalizeCommissionName(pendingCompleted);
                    if (!string.IsNullOrEmpty(normPending))
                    {
                        session.UntrackableCommissionNames.Add(normPending);
                    }
                    TaskControl.Logger.LogInformation("智能委托：已完成委托「{Title}」，已自动移出后续候选列表", pendingCompleted);
                    session.PendingCompletedCommissionTitle = null;

                    var normActive = SmartSkillSession.NormalizeCommissionName(session.ActiveCommissionTitle);
                    if (string.IsNullOrEmpty(normActive) || string.Equals(normActive, normPending, StringComparison.Ordinal))
                    {
                        session.ResetForCompletedOrSwitchedCommission();
                    }
                }
                else
                {
                    var completedTitle = !string.IsNullOrWhiteSpace(session.ActiveCommissionTitle)
                        ? session.ActiveCommissionTitle
                        : session.ActiveCommissionKnowledge?.Title;
                    foreach (var titleCandidate in new[] { session.ActiveCommissionTitle, session.ActiveCommissionKnowledge?.Title })
                    {
                        var normCompleted = SmartSkillSession.NormalizeCommissionName(titleCandidate);
                        if (!string.IsNullOrEmpty(normCompleted))
                        {
                            session.UntrackableCommissionNames.Add(normCompleted);
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(completedTitle))
                    {
                        TaskControl.Logger.LogInformation("智能委托：已完成委托「{Title}」，已自动移出后续候选列表", completedTitle.Trim());
                    }

                    session.ResetForCompletedOrSwitchedCommission();
                }
            }
            else if (prevDone != null && list.DoneCount == prevDone.Value)
            {
                session.PendingCompletedCommissionTitle = null;
            }
            var data = JsonConvert.SerializeObject(new
            {
                done = list.DoneCount,
                total = list.Total,
                entries = list.Entries.Select(entry => entry.Name).ToList(),
                ocr = Excerpt(capture.OcrText, MaxOcrExcerptLength)
            });
            TaskControl.Logger.LogInformation("智能委托：读取委托页 {Done}/{Total}，候选 {Count} 条",
                list.DoneCount, list.Total, list.Entries.Count);
            TaskControl.Logger.LogInformation("智能委托：委托页 OCR 摘录：{Text}",
                Excerpt(capture.OcrText.Replace('\n', '|'), MaxOcrExcerptLength));
            return new SmartToolResult(true, "ok",
                $"已读取每日委托进度 {list.DoneCount}/{list.Total}，候选委托 {list.Entries.Count} 条", data);
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：read_commissions 执行失败");
            return new SmartToolResult(false, "exception", $"读取委托页异常：{e.Message}");
        }
    }

    /// <summary>
    /// 截取 OCR 文本摘录，超出最大长度时追加省略号。
    /// </summary>
    /// <param name="text">原始 OCR 文本。</param>
    /// <param name="maxLength">最大保留字符数。</param>
    /// <returns>截断后的摘录。</returns>
    private static string Excerpt(string text, int maxLength)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "…";
    }
}
