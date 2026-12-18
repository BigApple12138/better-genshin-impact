using System;
using System.Collections.Generic;
using System.Text;

namespace BetterGenshinImpact.GameTask.AutoSkip.Assist;

/// <summary>
/// 记录同一组对话选项的持续时间与点击次数，判断自动剧情是否卡在选项上。
/// 每个选项签名在同一段对话内最多触发一次 LLM 辅助，两次辅助之间保留冷却。
/// 所有时间由调用方传入，便于单元测试。
/// </summary>
internal sealed class StoryStuckDetector
{
    /// <summary>两次 LLM 辅助请求之间的最小间隔，避免长对话中频繁调用。</summary>
    internal static readonly TimeSpan AssistCooldown = TimeSpan.FromSeconds(30);

    /// <summary>同一段对话内已经请求过 LLM 的选项签名。</summary>
    private readonly HashSet<string> _assistedSignatures = new(StringComparer.Ordinal);

    /// <summary>当前正在观察的选项签名；没有选项文本时为 null。</summary>
    private string? _signature;

    /// <summary>当前签名首次出现的时间。</summary>
    private DateTime _signatureSince;

    /// <summary>当前签名出现后已执行的选项点击次数。</summary>
    private int _clickCount;

    /// <summary>上一次请求 LLM 的时间，用于冷却；DateTime.MinValue 表示尚未请求过。</summary>
    private DateTime _lastAssistTime = DateTime.MinValue;

    /// <summary>当前观察中的选项签名。</summary>
    public string? CurrentSignature => _signature;

    /// <summary>
    /// 把 OCR 到的选项文本按顺序拼成签名；顺序变化或文本变化都视为不同选项组。
    /// </summary>
    /// <param name="optionTexts">按识别顺序排列的选项文本</param>
    /// <returns>选项签名；没有文本时为空字符串</returns>
    public static string BuildSignature(IEnumerable<string> optionTexts)
    {
        var sb = new StringBuilder();
        foreach (var text in optionTexts)
        {
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(text.Trim());
        }

        return sb.ToString();
    }

    /// <summary>
    /// 观察当前帧识别出的选项签名；与上一帧不同时重新计时并清零点击次数。
    /// 传空签名表示没有识别到选项文本，会重置当前选项进度。
    /// </summary>
    /// <param name="signature">选项签名</param>
    /// <param name="now">当前时间</param>
    public void ObserveOptions(string signature, DateTime now)
    {
        if (string.IsNullOrEmpty(signature))
        {
            ResetOptions();
            return;
        }

        if (string.Equals(_signature, signature, StringComparison.Ordinal))
        {
            return;
        }

        _signature = signature;
        _signatureSince = now;
        _clickCount = 0;
    }

    /// <summary>记录一次已经执行的选项点击，仅对当前观察中的选项签名生效。</summary>
    public void RecordClick()
    {
        if (_signature != null)
        {
            _clickCount++;
        }
    }

    /// <summary>选项消失或暂时离开选项界面时清掉当前选项进度，但保留本段对话的已辅助记录。</summary>
    public void ResetOptions()
    {
        _signature = null;
        _signatureSince = default;
        _clickCount = 0;
    }

    /// <summary>
    /// 同一组选项持续超过阈值且至少点击过两次仍未推进，判定为卡住并允许请求 LLM。
    /// 同一签名在本段对话内不会重复触发，且受冷却时间约束。
    /// </summary>
    /// <param name="stuckSeconds">同一组选项持续多少秒后判定卡住</param>
    /// <param name="now">当前时间</param>
    /// <returns>可以请求 LLM 时返回 true</returns>
    public bool ShouldAssistStuck(int stuckSeconds, DateTime now)
    {
        if (_signature == null || _assistedSignatures.Contains(_signature))
        {
            return false;
        }

        if (_clickCount < 2)
        {
            return false;
        }

        if ((now - _signatureSince).TotalSeconds < Math.Max(1, stuckSeconds))
        {
            return false;
        }

        return IsCooldownElapsed(now);
    }

    /// <summary>
    /// 规则关键词全部未命中、即将按默认策略点击前，判断是否可以让 LLM 先做一次语义选择。
    /// 每个选项签名在本段对话内只尝试一次，且受冷却时间约束。
    /// </summary>
    /// <param name="signature">选项签名</param>
    /// <param name="now">当前时间</param>
    /// <returns>可以请求 LLM 时返回 true</returns>
    public bool ShouldAssistUnmatched(string signature, DateTime now)
    {
        if (string.IsNullOrEmpty(signature) || _assistedSignatures.Contains(signature))
        {
            return false;
        }

        return IsCooldownElapsed(now);
    }

    /// <summary>标记该选项签名已经请求过 LLM，并记录冷却起点。</summary>
    /// <param name="signature">选项签名</param>
    /// <param name="now">当前时间</param>
    public void MarkAssisted(string signature, DateTime now)
    {
        _assistedSignatures.Add(signature);
        _lastAssistTime = now;
    }

    /// <summary>对话结束时清掉全部状态，包括已辅助签名与选项进度。</summary>
    public void ResetDialogue()
    {
        ResetOptions();
        _assistedSignatures.Clear();
    }

    /// <summary>判断冷却时间是否已经过去。</summary>
    /// <param name="now">当前时间</param>
    /// <returns>可以发起新的 LLM 请求时返回 true</returns>
    private bool IsCooldownElapsed(DateTime now)
    {
        return _lastAssistTime == DateTime.MinValue || now - _lastAssistTime >= AssistCooldown;
    }
}
