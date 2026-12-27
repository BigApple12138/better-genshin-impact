using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.SmartTask.Skills;

/// <summary>
/// walk_to_tracked_npc：室内/近距闭环追踪寻路技能（专为猫尾酒馆「七日历练」来客挑战等场景设计）。
/// 默认实时识别来客头顶的蓝色卡牌星标（竖长蓝色矩形，内含白色四角星），亦兼容金色/紫色追踪标；
/// 通过画面帧差检测是否卡在桌椅/吧台上并自动左右侧移绕障；
/// 出现 F 交互提示时用 OCR 校验交互文字，仅命中 target_name 时停步，自动忽略路过的「坐下」或其他 NPC。
/// </summary>
public sealed class WalkToTrackedNpcSkill : ISmartSkill
{
    private const int MinSeconds = 2;
    private const int MaxSeconds = 18;
    private const int DefaultSeconds = 12;
    private const int LoopDelayMs = 120;
    private const int LostMarkerThreshold = 3;
    private const int ScanSweepSteps = 8;
    private const int ScanSweepMoveX = 360;
    private const int StallCheckIntervalMs = 600;
    private const double StallMotionThreshold = 4.0;
    private const int StallTicksBeforeUnstuck = 2;
    private const int MaxUnstuckAttempts = 3;
    private const int SidestepDurationMs = 550;
    private const int InteractOcrCooldownMs = 350;

    /// <summary>
    /// 七日历练来客头顶「蓝色卡牌星标」的 HSV 范围（OpenCV H 0~180），按实测截图校准（主色调 H≈110~113，S≈95~135，V≈115~235）。
    /// </summary>
    private static readonly Scalar BlueCardLower = new(100, 65, 95);
    private static readonly Scalar BlueCardUpper = new(124, 255, 255);

    /// <summary>
    /// 高饱和高亮金色追踪标的 HSV 范围（OpenCV H 0~180），收紧亮度与饱和度以过滤猫尾酒馆暖木墙、抱枕与暗黄灯笼。
    /// </summary>
    private static readonly Scalar GoldLower = new(18, 140, 210);
    private static readonly Scalar GoldUpper = new(34, 255, 255);

    /// <summary>
    /// 候选金色追踪标内部必须达到的最高亮度峰值（0~255），过滤无高光核心的暖色背景。
    /// </summary>
    private const double MinPeakValue = 235;

    /// <summary>
    /// 1080P 下追踪标的最小/最大边长与面积约束。
    /// </summary>
    private const double MinSide1080 = 14;
    private const double MaxSide1080 = 72;
    private const double MinArea1080 = 100;

    /// <summary>
    /// 1080P 下蓝色竖版卡牌图标的尺寸约束（实测宽高比约 0.68~0.76）。
    /// </summary>
    private const double BlueCardMinWidth1080 = 20;
    private const double BlueCardMaxWidth1080 = 96;
    private const double BlueCardMinHeight1080 = 28;
    private const double BlueCardMaxHeight1080 = 128;
    private const double BlueCardMinArea1080 = 320;

    /// <inheritdoc />
    public string Name => "walk_to_tracked_npc";

    /// <inheritdoc />
    public string Description => "在室内或近距场景朝头顶追踪标记（紫色委托菱形/金色主线/蓝色卡牌）闭环寻路走向目标 NPC；自动检测桌椅长椅卡顿并左右绕障，出现 F 提示时用 OCR 校验名字（自动忽略「坐下」和其他无关交互）。参数 target_name（建议填目标 NPC 名如「鲁道夫」）、seconds（2~18，默认 12）、marker_color（purple 每日委托紫标 / blue / gold / any，未传默认 auto 自动兼容紫标与蓝卡牌）。结果码：arrived_target / arrived / stuck_obstacle / lost_marker / timeout。";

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
        var seconds = SmartArgumentReader.Int(args, "seconds", MinSeconds, MaxSeconds, DefaultSeconds);
        var markerColorRaw = SmartArgumentReader.String(args, "marker_color");
        var markerColor = string.IsNullOrWhiteSpace(markerColorRaw) ? "auto" : markerColorRaw.Trim().ToLowerInvariant();

        var sw = Stopwatch.StartNew();
        var totalMs = seconds * 1000;
        var wDown = false;
        var lostCount = 0;
        var scannedForMarker = false;
        var stallTicks = 0;
        var unstuckAttempts = 0;
        var nextStallCheckMs = (double)StallCheckIntervalMs;
        var nextInteractOcrMs = 0d;
        Mat? prevThumb = null;
        using var miniMapMotion = new MiniMapMotionDetector();

        try
        {
            while (sw.Elapsed.TotalMilliseconds < totalMs)
            {
                ct.ThrowIfCancellationRequested();
                using var ra = runtime.CaptureToRectArea();
                var nowMs = sw.Elapsed.TotalMilliseconds;

                // 1. 已进入对话界面：立刻松键停步
                if (Bv.IsInTalkUi(ra))
                {
                    ReleaseW(ref wDown);
                    return new SmartToolResult(true, "arrived_target", "寻路过程中已进入对话界面，停止前进");
                }

                // 2. 检测到 F 交互提示：节流 OCR 校验交互文字，仅命中目标才停步，忽略「坐下」和无关 NPC
                if (nowMs >= nextInteractOcrMs && Bv.FindF(ra))
                {
                    nextInteractOcrMs = nowMs + InteractOcrCooldownMs;
                    var lines = ReadInteractPromptLines(ra);
                    if (string.IsNullOrEmpty(targetName))
                    {
                        ReleaseW(ref wDown);
                        var summary = lines.Count > 0 ? string.Join(" / ", lines) : "未知交互项";
                        return new SmartToolResult(true, "arrived", $"检测到 F 交互提示（{summary}），已停止前进");
                    }

                    var highlightMatches = lines.Count <= 1 || Bv.FindF(ra, System.Text.RegularExpressions.Regex.Escape(targetName));
                    if (highlightMatches && MatchesTargetPrompt(lines, targetName, out var matched))
                    {
                        ReleaseW(ref wDown);
                        var allOptions = string.Join(" / ", lines);
                        var msg = lines.Count > 1
                            ? $"已到达「{targetName}」附近，当前存在多个 F 交互项（{allOptions}）。请先看截图确认高亮项是否为「{matched}」，若高亮在「坐下」等无关项请用 move_character 小幅侧移调整站位后再 interact。"
                            : $"已到达「{targetName}」面前并检测到对应 F 提示（{matched}），请直接调用 interact 开始对话";
                        return new SmartToolResult(true, "arrived_target", msg);
                    }
                }

                // 3. 室内卡桌椅检测：仅在按住 W 前进时按 600ms 周期检测停滞；
                //    优先使用上游 MiniMapPairMatcher 的小地图 SIFT 位移（抗 NPC 走动与光影闪烁），无足够纹理时无损回退中央帧差
                var elapsedMs = sw.Elapsed.TotalMilliseconds;
                if (wDown && elapsedMs >= nextStallCheckMs)
                {
                    nextStallCheckMs = elapsedMs + StallCheckIntervalMs;
                    var currThumb = ExtractMotionThumbnail(ra.SrcMat);
                    var mmSample = miniMapMotion.Update(ra);
                    bool? isStalled = null;
                    if (mmSample.Matched)
                    {
                        isStalled = mmSample.DisplacementPixels < MiniMapMotionDetector.StallDisplacementPixels;
                    }
                    else if (prevThumb != null && currThumb != null)
                    {
                        isStalled = ComputeFrameMotionScore(prevThumb, currThumb) < StallMotionThreshold;
                    }

                    if (isStalled == true)
                    {
                        stallTicks++;
                        if (stallTicks >= StallTicksBeforeUnstuck)
                        {
                            stallTicks = 0;
                            unstuckAttempts++;
                            ReleaseW(ref wDown);
                            prevThumb?.Dispose();
                            prevThumb = null;
                            miniMapMotion.Reset();

                            if (unstuckAttempts > MaxUnstuckAttempts)
                            {
                                currThumb?.Dispose();
                                return new SmartToolResult(
                                    false,
                                    "stuck_obstacle",
                                    $"多次绕障后画面仍停滞，可能被室内桌椅或吧台挡住。请查看最新截图，先用 move_character(direction=\"left\"或\"right\"/\"backward\", duration_ms=900) 绕开障碍再继续追踪。");
                            }

                            // 交替向左/右侧移并轻跳绕开桌椅或吧台拐角
                            var sidestepKey = unstuckAttempts % 2 == 1 ? User32.VK.VK_A : User32.VK.VK_D;
                            await PerformSidestepAsync(runtime, sidestepKey, ct).ConfigureAwait(false);
                            currThumb?.Dispose();
                            continue;
                        }
                    }
                    else if (isStalled == false)
                    {
                        stallTicks = 0;
                    }

                    prevThumb?.Dispose();
                    prevThumb = currThumb;
                }

                // 4. 检测蓝色卡牌星标（或指定金色/任意）追踪标中心
                var marker = FindTrackingMarkerCenter(ra, markerColor);
                if (marker == null)
                {
                    lostCount++;
                    stallTicks = 0;
                    ReleaseW(ref wDown);

                    if (lostCount >= LostMarkerThreshold)
                    {
                        if (!scannedForMarker)
                        {
                            scannedForMarker = true;
                            var sweep = await SweepForMarkerAsync(runtime, targetName, markerColor, ct).ConfigureAwait(false);
                            if (sweep.Arrived)
                            {
                                return new SmartToolResult(true, "arrived_target", sweep.Message);
                            }

                            if (sweep.FoundMarker)
                            {
                                lostCount = 0;
                                continue;
                            }
                        }

                        var lostMessage = string.Equals(markerColor, "blue", StringComparison.OrdinalIgnoreCase)
                            ? "环视一周后未找到蓝色卡牌星标。请检查是否已在「七日历练」点击「追踪」或按 M 确认酒馆内来客位置，也可直接看图用 move_character 走向可见来客。"
                            : "环视一周后未找到目标追踪标。请改用 walk_toward_objective、move_character 看图移动，或使用 teleport_near_objective 重新定位。";
                        return new SmartToolResult(false, "lost_marker", lostMessage);
                    }
                }
                else
                {
                    lostCount = 0;
                    var (moveX, aligned) = WalkTowardObjectiveSkill.ComputeSteering(marker.Value.X, ra.Width);
                    if (moveX != 0)
                    {
                        InputHub.Foreground.Mouse.MoveMouseBy(moveX, 0);
                    }

                    if (aligned)
                    {
                        if (!wDown)
                        {
                            InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
                            wDown = true;
                            nextStallCheckMs = sw.Elapsed.TotalMilliseconds + StallCheckIntervalMs;
                        }
                    }
                    else
                    {
                        ReleaseW(ref wDown);
                    }
                }

                await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);
            }

            return new SmartToolResult(
                false,
                "timeout",
                $"在 {seconds} 秒内尚未到达「{(string.IsNullOrEmpty(targetName) ? "目标" : targetName)}」面前，请结合最新截图决定继续 walk_to_tracked_npc 或用 move_character 绕障。");
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能七日历练：walk_to_tracked_npc 执行失败");
            return new SmartToolResult(false, "exception", $"室内寻路异常：{e.Message}");
        }
        finally
        {
            prevThumb?.Dispose();
            ReleaseW(ref wDown);
        }
    }

    /// <summary>
    /// 在 BGR 图像中检测七日历练来客头顶的「蓝色卡牌星标」（竖长蓝色矩形，内含白色四角星），
    /// 剔除左上小地图、上下 HUD、右侧队伍栏以及画面中央角色本体区域。
    /// </summary>
    /// <param name="bgr">整帧 BGR 图像。</param>
    /// <returns>蓝色卡牌图标中心像素坐标；未找到返回 null。</returns>
    public static Point? DetectBlueCardMarkerCenter(Mat bgr)
    {
        if (bgr == null || bgr.Empty() || bgr.Width <= 0 || bgr.Height <= 0)
        {
            return null;
        }

        var scale = bgr.Height / 1080.0;
        var minW = Math.Max(8, BlueCardMinWidth1080 * scale);
        var maxW = Math.Max(28, BlueCardMaxWidth1080 * scale);
        var minH = Math.Max(12, BlueCardMinHeight1080 * scale);
        var maxH = Math.Max(36, BlueCardMaxHeight1080 * scale);
        var minArea = Math.Max(80, BlueCardMinArea1080 * scale * scale);

        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

        using var mask = new Mat();
        Cv2.InRange(hsv, BlueCardLower, BlueCardUpper, mask);

        // 用矩形闭运算把卡牌外框与内侧暗蓝底色合成为完整竖版矩形
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0)
        {
            return null;
        }

        Point? bestCenter = null;
        var bestScore = double.NegativeInfinity;

        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area < minArea)
            {
                continue;
            }

            var rect = Cv2.BoundingRect(contour);
            if (rect.Width < minW || rect.Width > maxW || rect.Height < minH || rect.Height > maxH)
            {
                continue;
            }

            // 蓝色来客卡牌为明显竖长矩形（实测宽高比约 0.68~0.76）
            var aspect = rect.Width / (double)rect.Height;
            if (aspect < 0.55 || aspect > 0.92)
            {
                continue;
            }

            var fill = area / (rect.Width * (double)rect.Height);
            if (fill < 0.45)
            {
                continue;
            }

            var cx = rect.X + rect.Width / 2.0;
            var cy = rect.Y + rect.Height / 2.0;
            var nx = cx / bgr.Width;
            var ny = cy / bgr.Height;

            // 排除左上小地图、顶栏、底栏、右侧队伍栏以及画面中央角色本体区域
            if ((nx < 0.24 && ny < 0.28)
                || ny < 0.08
                || ny > 0.86
                || nx > 0.88
                || (nx is >= 0.42 and <= 0.58 && ny is >= 0.44 and <= 0.84))
            {
                continue;
            }

            // 越靠近画面水平中心、偏中上视野的来客图标得分越高
            var centerBias = 1.0 - Math.Abs(nx - 0.5);
            var upperBias = ny < 0.55 ? 1.2 : 0.85;
            var score = area * centerBias * upperBias;
            if (score > bestScore)
            {
                bestScore = score;
                bestCenter = new Point((int)Math.Round(cx), (int)Math.Round(cy));
            }
        }

        return bestCenter;
    }

    /// <summary>
    /// 在 BGR 图像中检测金色/黄白色追踪标，返回其中心像素坐标（剔除小地图、HUD 与角色本体区域）。
    /// </summary>
    /// <param name="bgr">整帧 BGR 图像。</param>
    /// <returns>追踪标中心像素坐标；未找到返回 null。</returns>
    public static Point? DetectGoldMarkerCenter(Mat bgr)
    {
        if (bgr == null || bgr.Empty() || bgr.Width <= 0 || bgr.Height <= 0)
        {
            return null;
        }

        var scale = bgr.Height / 1080.0;
        var minSide = Math.Max(6, MinSide1080 * scale);
        var maxSide = Math.Max(20, MaxSide1080 * scale);
        var minArea = Math.Max(24, MinArea1080 * scale * scale);

        using var hsv = new Mat();
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

        using var mask = new Mat();
        Cv2.InRange(hsv, GoldLower, GoldUpper, mask);

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);

        Cv2.FindContours(mask, out var contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        if (contours.Length == 0)
        {
            return null;
        }

        Point? bestCenter = null;
        var bestScore = double.NegativeInfinity;

        foreach (var contour in contours)
        {
            var area = Cv2.ContourArea(contour);
            if (area < minArea)
            {
                continue;
            }

            var rect = Cv2.BoundingRect(contour);
            if (rect.Width < minSide || rect.Height < minSide || rect.Width > maxSide || rect.Height > maxSide)
            {
                continue;
            }

            var aspect = rect.Width / (double)rect.Height;
            if (aspect < 0.55 || aspect > 1.85)
            {
                continue;
            }

            var fill = area / (rect.Width * (double)rect.Height);
            if (fill < 0.35)
            {
                continue;
            }

            // 校验候选区域内存在高光峰值（V >= 235），过滤无高光核心的暖色木墙/抱枕
            using (var hsvPatch = new Mat(hsv, rect))
            using (var vChannel = new Mat())
            {
                Cv2.ExtractChannel(hsvPatch, vChannel, 2);
                Cv2.MinMaxLoc(vChannel, out _, out var maxVal, out _, out _);
                if (maxVal < MinPeakValue)
                {
                    continue;
                }
            }

            var cx = rect.X + rect.Width / 2.0;
            var cy = rect.Y + rect.Height / 2.0;
            var nx = cx / bgr.Width;
            var ny = cy / bgr.Height;

            // 排除左上小地图、顶栏、底栏、右侧队伍栏以及画面中央角色本体区域
            if ((nx < 0.24 && ny < 0.28)
                || ny < 0.08
                || ny > 0.86
                || nx > 0.88
                || (nx is >= 0.42 and <= 0.58 && ny is >= 0.44 and <= 0.84))
            {
                continue;
            }

            // 越靠近画面水平中心、偏中上视野的紧凑金色标得分越高
            var centerBias = 1.0 - Math.Abs(nx - 0.5);
            var upperBias = ny < 0.65 ? 1.15 : 0.85;
            var score = area * centerBias * upperBias;
            if (score > bestScore)
            {
                bestScore = score;
                bestCenter = new Point((int)Math.Round(cx), (int)Math.Round(cy));
            }
        }

        return bestCenter;
    }

    /// <summary>
    /// 读取主界面 F 交互提示区域（屏幕中右部）的 OCR 文本列表。
    /// </summary>
    /// <param name="ra">整帧截图区域。</param>
    /// <returns>识别到的非空交互文字行。</returns>
    public static IReadOnlyList<string> ReadInteractPromptLines(ImageRegion ra)
    {
        if (ra == null || ra.Width <= 0 || ra.Height <= 0)
        {
            return [];
        }

        var roi = OcrScreenSkill.ComputePixelRect(520, 350, 820, 680, ra.Width, ra.Height);
        var regions = ra.FindMulti(RecognitionObject.Ocr(roi));
        if (regions == null || regions.Count == 0)
        {
            return [];
        }

        var lines = new List<string>();
        foreach (var r in regions)
        {
            var text = (r.Text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(text))
            {
                lines.Add(text);
            }
        }

        return lines;
    }

    /// <summary>
    /// 判断 F 交互提示的 OCR 文本是否命中目标 NPC/物体名称（自动过滤「坐下」等误触项，支持 2 字连续子串容错）。
    /// </summary>
    /// <param name="ocrLines">F 交互区 OCR 文字列表。</param>
    /// <param name="targetName">期望交互的目标名称。</param>
    /// <param name="matchedLine">命中时的原始 OCR 文本。</param>
    /// <returns>命中返回 true。</returns>
    public static bool MatchesTargetPrompt(IReadOnlyList<string> ocrLines, string targetName, out string matchedLine)
    {
        matchedLine = string.Empty;
        if (ocrLines == null || ocrLines.Count == 0 || string.IsNullOrWhiteSpace(targetName))
        {
            return false;
        }

        var cleanTarget = NormalizePromptText(targetName);
        if (string.IsNullOrEmpty(cleanTarget))
        {
            return false;
        }

        foreach (var rawLine in ocrLines)
        {
            var cleanLine = NormalizePromptText(rawLine);
            if (string.IsNullOrEmpty(cleanLine))
            {
                continue;
            }

            // 明确过滤椅子「坐下」干扰（除非目标本身就叫坐下）
            if (cleanLine.Contains("坐下", StringComparison.Ordinal) && !cleanTarget.Contains("坐下", StringComparison.Ordinal))
            {
                continue;
            }

            if (cleanLine.Contains(cleanTarget, StringComparison.OrdinalIgnoreCase)
                || cleanTarget.Contains(cleanLine, StringComparison.OrdinalIgnoreCase) && cleanLine.Length >= 2)
            {
                matchedLine = rawLine;
                return true;
            }

            // 对 3 字以上名字允许 2 字连续子串容错（例如 OCR 把「玛乔丽」识成「玛乔莉」）
            if (cleanTarget.Length >= 3)
            {
                for (var i = 0; i <= cleanTarget.Length - 2; i++)
                {
                    var token = cleanTarget.Substring(i, 2);
                    if (cleanLine.Contains(token, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedLine = rawLine;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 计算两张同尺寸灰度缩略图之间的平均像素绝对差，用于检测角色是否被桌椅挡住停滞不前。
    /// </summary>
    /// <param name="prevGray">上一时刻缩略图。</param>
    /// <param name="currGray">当前时刻缩略图。</param>
    /// <returns>0~255 的平均变化强度。</returns>
    public static double ComputeFrameMotionScore(Mat prevGray, Mat currGray)
    {
        if (prevGray == null || currGray == null || prevGray.Empty() || currGray.Empty()
            || prevGray.Size() != currGray.Size() || prevGray.Type() != currGray.Type())
        {
            return 255.0;
        }

        using var diff = new Mat();
        Cv2.Absdiff(prevGray, currGray, diff);
        return Cv2.Mean(diff).Val0;
    }

    internal static Point? FindTrackingMarkerCenter(ImageRegion ra, string markerColor)
    {
        if (ra?.SrcMat == null || ra.SrcMat.Empty())
        {
            return null;
        }

        return markerColor switch
        {
            "auto" => DetectBlueCardMarkerCenter(ra.SrcMat)
                      ?? QuestMarkerDetector.FindPixelCenter(ra)
                      ?? QuestMarkerDetector.FindPixelCenter(ra, ignoreCharacterBodyMask: true),
            "purple" => QuestMarkerDetector.FindPixelCenter(ra)
                        ?? QuestMarkerDetector.FindPixelCenter(ra, ignoreCharacterBodyMask: true),
            "gold" => DetectGoldMarkerCenter(ra.SrcMat),
            "any" => DetectBlueCardMarkerCenter(ra.SrcMat)
                     ?? DetectGoldMarkerCenter(ra.SrcMat)
                     ?? QuestMarkerDetector.FindPixelCenter(ra),
            _ => DetectBlueCardMarkerCenter(ra.SrcMat),
        };
    }

    private static Mat? ExtractMotionThumbnail(Mat? bgr)
    {
        if (bgr == null || bgr.Empty() || bgr.Width < 32 || bgr.Height < 32)
        {
            return null;
        }

        var roi = new Rect(
            (int)(bgr.Width * 0.2),
            (int)(bgr.Height * 0.25),
            (int)(bgr.Width * 0.6),
            (int)(bgr.Height * 0.5));
        using var cropped = new Mat(bgr, roi);
        using var gray = new Mat();
        Cv2.CvtColor(cropped, gray, ColorConversionCodes.BGR2GRAY);
        var thumb = new Mat();
        Cv2.Resize(gray, thumb, new Size(64, 36));
        return thumb;
    }

    private static async Task PerformSidestepAsync(GameRuntime runtime, User32.VK sidestepKey, CancellationToken ct)
    {
        try
        {
            InputHub.Foreground.Keyboard.KeyDown(sidestepKey);
            InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
            InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_SPACE);
            await runtime.Delay(SidestepDurationMs, ct).ConfigureAwait(false);
        }
        finally
        {
            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
            InputHub.Foreground.Keyboard.KeyUp(sidestepKey);
        }
    }

    private static async Task<(bool Arrived, bool FoundMarker, string Message)> SweepForMarkerAsync(
        GameRuntime runtime,
        string targetName,
        string markerColor,
        CancellationToken ct)
    {
        for (var i = 0; i < ScanSweepSteps; i++)
        {
            ct.ThrowIfCancellationRequested();
            InputHub.Foreground.Mouse.MoveMouseBy(ScanSweepMoveX, 0);
            await runtime.Delay(LoopDelayMs, ct).ConfigureAwait(false);

            using var scanRa = runtime.CaptureToRectArea();
            if (Bv.IsInTalkUi(scanRa))
            {
                return (true, true, "环视寻找目标时已进入对话界面，停止前进");
            }

            if (Bv.FindF(scanRa))
            {
                var lines = ReadInteractPromptLines(scanRa);
                if (string.IsNullOrEmpty(targetName))
                {
                    return (true, true, "环视时检测到 F 交互提示，停止前进");
                }

                if (MatchesTargetPrompt(lines, targetName, out var matched))
                {
                    return (true, true, $"环视时已发现目标「{targetName}」的 F 提示（{matched}），请直接调用 interact");
                }
            }

            if (FindTrackingMarkerCenter(scanRa, markerColor) != null)
            {
                return (false, true, string.Empty);
            }
        }

        return (false, false, string.Empty);
    }

    private static void ReleaseW(ref bool wDown)
    {
        if (wDown)
        {
            InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
            wDown = false;
        }
    }

    private static string NormalizePromptText(string text)
    {
        return new string(text.Where(c => !char.IsWhiteSpace(c) && c != '「' && c != '」' && c != '·' && c != ':').ToArray());
    }
}
