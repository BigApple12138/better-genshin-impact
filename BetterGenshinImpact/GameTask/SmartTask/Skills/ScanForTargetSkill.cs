using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// scan_for_target：原地 360° 分段环视扫描目标 NPC/设施的头顶文字或 F 交互提示。
/// 一旦通过本地 OCR 发现目标文字，自动根据其水平偏移微调视角对准画面正前方并返回 found，
/// 彻底避免大模型盲目转圈猜方向。
/// </summary>
public sealed class ScanForTargetSkill : ISmartSkill
{
    private const int MinSteps = 4;
    private const int MaxSteps = 12;
    private const int DefaultSteps = 6;

    private const int MinStepTurnX = 150;
    private const int MaxStepTurnX = 600;
    private const int DefaultStepTurnX = 360;

    private const int TurnStepDelayMs = 30;
    private const int FrameSettleDelayMs = 180;
    private const int CenterToleranceNorm = 35;

    /// <summary>
    /// OCR 命中的单个目标候选区域。
    /// </summary>
    /// <param name="NormX">文字中心归一化 X（0~1000）。</param>
    /// <param name="NormY">文字中心归一化 Y（0~1000）。</param>
    /// <param name="Text">原始识别文本。</param>
    public sealed record ScanOcrCandidate(int NormX, int NormY, string Text);

    /// <inheritdoc />
    public string Name => "scan_for_target";

    /// <inheritdoc />
    public string Description => "原地 360° 环视并用本地 OCR 搜寻指定目标名称（如 NPC 头顶名「小王子」「凯瑟琳」或 F 交互提示），找到后自动把视角对准目标正前方。参数：target_name（必填目标名）、steps（可选 4~12，默认 6）、step_turn_x（可选 150~600，默认 360）、align_center（可选布尔，默认 true）。结果码：arrived_target / found / not_found / invalid_args。";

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

        var targetName = (SmartArgumentReader.String(args, "target_name") ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(targetName))
        {
            return new SmartToolResult(false, "invalid_args", "缺少必填参数 target_name（请提供要搜寻的目标 NPC 或设施名称）。");
        }

        var steps = SmartArgumentReader.Int(args, "steps", MinSteps, MaxSteps, DefaultSteps);
        var stepTurnX = SmartArgumentReader.Int(args, "step_turn_x", MinStepTurnX, MaxStepTurnX, DefaultStepTurnX);
        var alignCenter = SmartArgumentReader.Bool(args, "align_center", true);

        try
        {
            for (var i = 0; i <= steps; i++)
            {
                ct.ThrowIfCancellationRequested();

                using var ra = runtime.CaptureToRectArea();
                if (ra.Width <= 0 || ra.Height <= 0)
                {
                    return new SmartToolResult(false, "invalid_frame", "当前游戏画面尺寸无效，无法扫描目标。");
                }

                // 0. 已在对话界面时不再空转鼠标，立即返回
                if (Bv.IsInTalkUi(ra))
                {
                    return new SmartToolResult(true, "in_dialogue", "当前已处于对话界面，无需继续环视扫描。");
                }

                // 1. 优先检查是否已经站在目标面前（出现对应 F 交互提示）
                if (Bv.FindF(ra))
                {
                    var promptLines = WalkToTrackedNpcSkill.ReadInteractPromptLines(ra);
                    if (WalkToTrackedNpcSkill.MatchesTargetPrompt(promptLines, targetName, out var matchedPrompt))
                    {
                        TaskControl.Logger.LogInformation(
                            "智能 Agent：scan_for_target 第 {Frame} 帧已命中「{Target}」F 提示：{Prompt}",
                            i + 1,
                            targetName,
                            matchedPrompt);
                        return new SmartToolResult(
                            true,
                            "arrived_target",
                            $"第 {i + 1} 帧即检测到「{targetName}」F 交互提示（{matchedPrompt}），已可直接调用 interact({{\"target_name\":\"{targetName}\"}})。");
                    }
                }

                // 2. 扫描主视野区域（避开左上小地图、右上按钮栏、左下聊天日志与右下技能栏）
                var roi = OcrScreenSkill.ComputePixelRect(80, 60, 920, 760, ra.Width, ra.Height);
                var regions = ra.FindMulti(RecognitionObject.Ocr(roi));
                try
                {
                    if (regions == null || regions.Count == 0)
                    {
                        goto AfterOcr;
                    }

                    var candidates = new List<ScanOcrCandidate>(regions.Count);
                    foreach (var region in regions)
                    {
                        var text = (region.Text ?? string.Empty).Trim();
                        if (string.IsNullOrEmpty(text))
                        {
                            continue;
                        }

                        var centerPxX = region.X + region.Width / 2;
                        var centerPxY = region.Y + region.Height / 2;
                        var normX = Math.Clamp((int)Math.Round(centerPxX * 1000.0 / ra.Width), 0, 1000);
                        var normY = Math.Clamp((int)Math.Round(centerPxY * 1000.0 / ra.Height), 0, 1000);
                        candidates.Add(new ScanOcrCandidate(normX, normY, text));
                    }

                    if (TryFindMatchingCandidate(candidates, targetName, out var hit) && hit != null)
                    {
                        var alignTurnX = 0;
                        if (alignCenter)
                        {
                            alignTurnX = ComputeCenterAlignTurnX(hit.NormX);
                            if (alignTurnX != 0)
                            {
                                await TurnCameraSmoothlyAsync(runtime, alignTurnX, ct).ConfigureAwait(false);
                                await runtime.Delay(FrameSettleDelayMs, ct).ConfigureAwait(false);
                            }
                        }

                        TaskControl.Logger.LogInformation(
                            "智能 Agent：scan_for_target 第 {Frame} 帧锁定「{Text}」(normX={NormX}, normY={NormY})，自动回正 turn_x={AlignTurn}",
                            i + 1,
                            hit.Text,
                            hit.NormX,
                            hit.NormY,
                            alignTurnX);
                        return new SmartToolResult(
                            true,
                            "found",
                            $"第 {i + 1} 帧锁定目标「{hit.Text}」（原位置 normX={hit.NormX}, normY={hit.NormY}），已自动微调视角 {alignTurnX} 像素对准正前方，请直接向前走动（move_character direction=\"forward\", turn_x=0, stop_on_target_f=\"{targetName}\"）靠近。");
                    }
                }
                finally
                {
                    // OCR 结果区域由本次捕获派生，扫描每帧后统一释放避免连续环视时泄漏
                    if (regions != null)
                    {
                        foreach (var region in regions)
                        {
                            region.Dispose();
                        }
                    }
                }

            AfterOcr:

                // 3. 未命中则原地继续旋转下一扇区
                if (i < steps)
                {
                    await TurnCameraSmoothlyAsync(runtime, stepTurnX, ct).ConfigureAwait(false);
                    await runtime.Delay(FrameSettleDelayMs, ct).ConfigureAwait(false);
                }
            }

            TaskControl.Logger.LogInformation(
                "智能 Agent：scan_for_target 完成 {Frames} 帧原地环视，未发现「{Target}」",
                steps + 1,
                targetName);
            return new SmartToolResult(
                false,
                "not_found",
                $"已完成原地 360° 扫描（共 {steps + 1} 帧），视野内未识别到「{targetName}」文字。目标可能被墙体/柱子遮挡或距离较远，请先换个站位再扫描。");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能 Agent：scan_for_target 执行失败");
            return new SmartToolResult(false, "exception", $"原地扫描目标异常：{e.Message}");
        }
    }

    /// <summary>
    /// 从当前帧 OCR 候选中挑选匹配目标名称的最佳条目（去括弧/空白后子串匹配，优先最短且最靠近画面中心）。
    /// </summary>
    /// <param name="candidates">当前帧 OCR 识别条目。</param>
    /// <param name="targetName">要搜寻的目标名称。</param>
    /// <param name="match">命中的最佳条目。</param>
    /// <returns>是否命中。</returns>
    public static bool TryFindMatchingCandidate(
        IReadOnlyList<ScanOcrCandidate> candidates,
        string targetName,
        out ScanOcrCandidate? match)
    {
        match = null;
        var normTarget = NormalizeForMatch(targetName);
        if (string.IsNullOrEmpty(normTarget) || candidates == null || candidates.Count == 0)
        {
            return false;
        }

        ScanOcrCandidate? best = null;
        var bestScore = int.MaxValue;
        foreach (var item in candidates)
        {
            var normText = NormalizeForMatch(item.Text);
            if (string.IsNullOrEmpty(normText))
            {
                continue;
            }

            var forwardMatch = normText.Contains(normTarget, StringComparison.OrdinalIgnoreCase);
            var reverseMatch = (normText.Length >= 2 || normText.Length == normTarget.Length)
                && normTarget.Contains(normText, StringComparison.OrdinalIgnoreCase);
            if (!forwardMatch && !reverseMatch)
            {
                continue;
            }

            // 越接近精确长度、越靠近水平中线分值越低（越优）
            var lengthDelta = Math.Abs(normText.Length - normTarget.Length) * 100;
            var centerDelta = Math.Abs(item.NormX - 500);
            var score = lengthDelta + centerDelta;
            if (score < bestScore)
            {
                bestScore = score;
                best = item;
            }
        }

        match = best;
        return best != null;
    }

    /// <summary>
    /// 根据目标文字的归一化水平坐标计算对准画面正中所需的水平转视角像素量。
    /// </summary>
    /// <param name="normX">归一化水平坐标（0~1000，500 为正中）。</param>
    /// <returns>建议水平鼠标移动像素量（正向右、负向左；在容差内返回 0）。</returns>
    public static int ComputeCenterAlignTurnX(int normX)
    {
        var offset = Math.Clamp(normX, 0, 1000) - 500;
        if (Math.Abs(offset) <= CenterToleranceNorm)
        {
            return 0;
        }

        return Math.Clamp((int)Math.Round(offset * 0.7), -360, 360);
    }

    /// <summary>
    /// 去掉常见括弧与空白，提高游戏头顶名（如「小王子」/<猫之牌圣>）的匹配稳定性。
    /// </summary>
    /// <param name="text">原始文本。</param>
    /// <returns>规范化文本。</returns>
    public static string NormalizeForMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch)
                || ch is '「' or '」' or '『' or '』' or '【' or '】' or '《' or '》' or '<' or '>' or '"' or '\'' or '·' or '・')
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static async Task TurnCameraSmoothlyAsync(GameRuntime runtime, int turnX, CancellationToken ct)
    {
        foreach (var step in MoveCharacterSkill.SplitTurnSteps(turnX))
        {
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.Mouse.MoveMouseBy(step, 0);
            await runtime.Delay(TurnStepDelayMs, ct).ConfigureAwait(false);
        }
    }
}
