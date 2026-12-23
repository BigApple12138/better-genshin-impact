using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.Core.Mask;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;
using AutoFightParam = BetterGenshinImpact.GameTask.AutoFight.AutoFightParam;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>
/// 战斗中视觉识别配置（从 AutoFightParam 或全局配置集中获取）
/// </summary>
public sealed record VisualRecognitionConfig(
    int TargetingDetectionInterval = 50,
    bool DrawRecognitionResults = true,
    double LockLostWaitTime = 0.5,
    DamageNumberRecognitionMode DamageNumberRecognitionMode = DamageNumberRecognitionMode.Color);

/// <summary>
/// 战斗识别相关的通用工具函数
/// </summary>
public static class AvatarRecognition
{
    /// <summary>
    /// 当前战斗的 AutoFightParam（由 AutoFightTask/AutoFightJsonTask 在 Start 开头设置），
    /// 用于让 <see cref="GetVisualRecognitionConfig"/> 优先读取逐队伍配置而非全局配置。
    /// AsyncLocal 会沿 async 调用链自动传递，包括 <see cref="Task.Run"/> 创建的后台任务。
    /// </summary>
    private static readonly AsyncLocal<AutoFightParam?> _currentAutoFightParam = new();

    /// <summary>
    /// 索敌叠加层目标框共享画笔（避免每帧新建 Pen 导致 GDI+ 句柄抖动）
    /// </summary>
    private static readonly System.Drawing.Pen _targetPen = new(System.Drawing.Color.LimeGreen, 2);

    /// <summary>
    /// 设置当前战斗参数，后续的视觉配置读取将优先使用此参数中的值而非全局配置。
    /// 应在 Start 开头调用，并在 Start 的 finally 中调用 <see cref="ClearCurrentAutoFightParam"/> 清理。
    /// </summary>
    public static void SetCurrentAutoFightParam(AutoFightParam? param) => _currentAutoFightParam.Value = param;

    /// <summary>
    /// 清除当前战斗参数，后续视觉配置回退到全局配置。
    /// </summary>
    public static void ClearCurrentAutoFightParam() => _currentAutoFightParam.Value = null;

    /// <summary>
    /// 清除传奇血条追踪状态。每次新战斗开始时应调用，避免上一场战斗
    /// 已累积的阈值在新战斗的普通血条上被误判为传奇血条。
    /// </summary>
    public static void ClearLegendaryBarTracker()
    {
        lock (_legendaryBarLock)
        {
            _legendaryBarTracker.Clear();
        }
    }

    /// <summary>
    /// 排他锁：保护持续索敌的"检查+MoveMouseBy"与独占操作的 BeginExclusiveOperation/Dispose 互斥，
    /// 解决 volatile bool 的 check-then-act 竞态。
    /// </summary>
    private static readonly object _seekLock = new();

    /// <summary>
    /// 持续索敌跳过引用计数：&gt;0 表示至少有一个独占视角操作正在进行，
    /// 持续索敌循环应跳过本帧。使用引用计数支持嵌套独占操作。
    /// </summary>
    private static int _skipSeekCount;

    /// <summary>
    /// 开始独占视角操作（引用计数 +1，含锁保证互斥）。
    /// 返回的 <see cref="SkipSeekScope"/> 在 Dispose 时自动递减计数。
    /// 使用方应通过 using 语句确保异常安全。
    /// </summary>
    internal static SkipSeekScope BeginExclusiveOperation()
    {
        lock (_seekLock)
        {
            _skipSeekCount++;
        }
        return new SkipSeekScope();
    }

    /// <summary>
    /// 独占操作作用域。Dispose 时自动递减排他计数（锁内递减保证互斥）。
    /// </summary>
    internal readonly struct SkipSeekScope : IDisposable
    {
        public void Dispose()
        {
            lock (_seekLock)
            {
                _skipSeekCount--;
            }
        }
    }

    /// <summary>
    /// 是否有独占视角操作（换队/复活等）正在进行：闭环贴近循环据此暂停前进，避免与独占操作抢键
    /// </summary>
    public static bool IsSeekPaused => Volatile.Read(ref _skipSeekCount) > 0;

    /// <summary>
    /// 配置根。静态工具类没有创建方可以传配置，暂时读配置根（见 task-context-removal.md 第 5 节）
    /// </summary>
    private static AllConfig Config => ConfigService.Config!;

    /// <summary>
    /// 传奇血条动态追踪字典：(xBin, yBin) → 连续出现计数。
    /// x 以 5px 粒度分箱（传奇血条左侧坐标相对稳定），y 以 2px 粒度分箱。
    /// 按 y 分层使用不同阈值判定传奇：
    ///   y &lt; 100 → 连续 2 帧判传奇
    ///   y 100-200 → 连续 4 帧判传奇
    ///   y ≥ 200 → 连续 10 帧判传奇
    /// </summary>
    private static readonly Dictionary<(int xBin, int yBin), int> _legendaryBarTracker = new();
    private static readonly object _legendaryBarLock = new();
    private const int LegendaryBarMaxCount = 10;

    /// <summary>
    /// 更新传奇血条动态追踪状态。
    /// 对全部血条的 (x, y) 进行帧间连续性追踪，连续出现达到对应阈值后标记为传奇。
    /// 允许1帧容错：某帧未出现时计数递减而非直接清零。
    /// </summary>
    private static void UpdateLegendaryBarTracker(IEnumerable<(int x, int y)> bars)
    {
        lock (_legendaryBarLock)
        {
            var currentBins = bars.Select(b => (xBin: b.x / 5 * 5, yBin: b.y / 2 * 2))
                                  .ToHashSet();

            // 存在：递增（上限为最大阈值）
            foreach (var bin in currentBins)
            {
                if (_legendaryBarTracker.TryGetValue(bin, out var cnt))
                    _legendaryBarTracker[bin] = Math.Min(cnt + 1, LegendaryBarMaxCount);
                else
                    _legendaryBarTracker[bin] = 1;
            }

            // 不存在：递减（1帧容错），归零则移除
            foreach (var bin in _legendaryBarTracker.Keys.ToArray())
            {
                if (!currentBins.Contains(bin))
                {
                    _legendaryBarTracker[bin]--;
                    if (_legendaryBarTracker[bin] <= 0)
                        _legendaryBarTracker.Remove(bin);
                }
            }
        }
    }

    /// <summary>
    /// 判断指定 (x, y) 坐标的血条是否为传奇血条。
    /// y &lt; 100 连续 2 帧判传奇；y 100-200 连续 4 帧判传奇；y ≥ 200 连续 10 帧判传奇。
    /// </summary>
    /// <param name="x">血条左侧坐标</param>
    /// <param name="y">血条顶部坐标</param>
    /// <param name="assetScale">血条所在截图的素材缩放比例</param>
    public static bool IsLegendaryBar(int x, int y, double assetScale)
    {
        lock (_legendaryBarLock)
        {
            if (!_legendaryBarTracker.TryGetValue((x / 5 * 5, y / 2 * 2), out var cnt))
                return false;

            int threshold = y < (int)(100 * assetScale) ? 2
                          : y < (int)(200 * assetScale) ? 4
                          : 10;
            return cnt >= threshold;
        }
    }

    /// <summary>
    /// 检测屏幕中的红色血条（连通域分析）
    /// </summary>
    /// <param name="runtime">未传入截图时用于截图的运行环境，同时提供素材缩放比例</param>
    /// <param name="existingCapture">已有截图，由调用方负责释放</param>
    public static List<(int x, int y, int width, int height)> FindBloodBars(GameRuntime runtime, ImageRegion? existingCapture = null, bool updateLegendaryTracker = true)
    {
        var results = new List<(int x, int y, int width, int height)>();
        // 资源缩放比例
        var assetScale = runtime.SystemInfo.AssetScale;

        var selfCapture = existingCapture == null ? runtime.CaptureToRectArea() : null;
        using (selfCapture)
        {
            var image = existingCapture ?? selfCapture!;
            var bloodLower = new Scalar(255, 90, 90); // BGR 红色

            using var cropped = image.DeriveCrop(0, 0, (int)(1500 * assetScale), (int)(900 * assetScale));
            using Mat mask = OpenCvCommonHelper.Threshold(
                cropped.SrcMat, bloodLower);

            using Mat labels = new Mat();
            using Mat stats = new Mat();
            using Mat centroids = new Mat();

            int numLabels = Cv2.ConnectedComponentsWithStats(
                mask, labels, stats, centroids,
                connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);

            for (int i = 1; i < numLabels; i++)
            {
                using Mat row = stats.Row(i);
                if (row.GetArray(out int[] arr))
                {
                    int x = arr[0], y = arr[1], width = arr[2], height = arr[3];
                    results.Add((x, y, width, height));
                }
            }

            // 自动更新传奇血条动态追踪（排除左侧 UI 区域 x<=200，避免队伍头像等红色元素被误计为传奇血条）
            // 感知总线等只读调用方传 false，避免跨线程污染 AutoFight 的传奇血条计数语义
            if (updateLegendaryTracker)
            {
                UpdateLegendaryBarTracker(results.Where(r => r.x > (int)(200 * assetScale)).Select(r => (r.x, r.y)));
            }

            return results;
        }
    }

    /// <summary>
    /// 获取视觉识别相关配置项。
    /// 调用方通过此方法获取配置，而非直接读取全局 config，确保配置访问集中管理。
    /// </summary>
    public static VisualRecognitionConfig GetVisualRecognitionConfig()
    {
        var param = _currentAutoFightParam.Value;
        if (param != null)
        {
            return new VisualRecognitionConfig(
                Math.Clamp(param.TargetingDetectionInterval, 1, 200),
                param.DrawRecognitionResults,
                param.LockLostWaitTime,
                param.DamageNumberRecognitionMode);
        }

        var config = Config.AutoFightConfig;
        return new VisualRecognitionConfig(
            Math.Clamp(config.TargetingDetectionInterval, 1, 200),
            config.DrawRecognitionResults,
            config.LockLostWaitTime,
            config.DamageNumberRecognitionMode);
    }

    /// <summary>
    /// 根据配置的伤害数字识别模式寻找伤害数字/反应文字。
    ///   - Disabled：直接返回 null
    ///   - Ocr：使用 OCR 识别
    ///   - Color：使用颜色分析识别
    /// 配置来源：<see cref="GetVisualRecognitionConfig"/>
    /// </summary>
    /// <param name="runtime">未传入截图时用于截图的运行环境，同时提供素材缩放比例</param>
    /// <param name="existingCapture">已有截图，由调用方负责释放</param>
    public static (int centerX, int centerY, string text, int x, int y, int width, int height)? FindDamageNumber(GameRuntime runtime, ImageRegion? existingCapture = null)
    {
        var mode = GetVisualRecognitionConfig().DamageNumberRecognitionMode;
        switch (mode)
        {
            case DamageNumberRecognitionMode.Disabled:
                return null;
            case DamageNumberRecognitionMode.Color:
                return FindDamageNumberByColor(runtime, existingCapture);
            case DamageNumberRecognitionMode.Ocr:
            default:
                return FindDamageNumberByOcr(runtime, existingCapture);
        }
    }

    /// <summary>
    /// OCR 寻找伤害数字/反应文字作为追踪目标（备用寻敌）。
    /// 在 450,240-1600,900 区域 OCR，过滤条件：
    ///   - 有效项1：排除首位 '+'，去除非数字后纯数字 ≥4 位
    ///   - 有效项2：文本包含反应关键词（免疫/蒸发/感电/结晶/扩散/绽放/冻结/超载/融化/燃烧/超导/激化），跳过数字过滤
    /// 按 h²×文本字数 加权得到中心坐标，返回离加权中心最近的有效项。
    /// </summary>
    private static (int centerX, int centerY, string text, int x, int y, int width, int height)? FindDamageNumberByOcr(GameRuntime runtime, ImageRegion? existingCapture = null)
    {
        // 资源缩放比例
        var assetScale = runtime.SystemInfo.AssetScale;
        var selfCapture = existingCapture == null ? runtime.CaptureToRectArea() : null;
        using (selfCapture)
        {
            var ra = existingCapture ?? selfCapture!;
            var ocrResults = ra.FindMulti(RecognitionObject.Ocr((int)(450 * assetScale), (int)(240 * assetScale), (int)(1150 * assetScale), (int)(660 * assetScale)));

            string[] reactionKeywords = ["免疫", "蒸发", "感电", "结晶", "扩散", "绽放", "冻结", "超载", "融化", "燃烧", "超导", "激化"];
            var validItems = new List<(int cx, int cy, int area, string text, int x, int y, int w, int h)>();

            foreach (var r in ocrResults)
            {
                var text = r.Text?.Trim();
                if (string.IsNullOrEmpty(text)) continue;

                // 有效项2：反应关键词（跳过所有过滤）
                if (reactionKeywords.Any(k => text.Contains(k)))
                {
                    validItems.Add((r.X + r.Width / 2, r.Y + r.Height / 2, r.Height * r.Height * text.Length, text, r.X, r.Y, r.Width, r.Height));
                    continue;
                }

                // 有效项1：排除 '+' 开头
                if (text[0] == '+') continue;

                // 去除非数字，纯数字 ≥4 位
                var digits = new string(text.Where(char.IsDigit).ToArray());
                if (digits.Length >= 4)
                {
                    validItems.Add((r.X + r.Width / 2, r.Y + r.Height / 2, r.Height * r.Height * text.Length, text, r.X, r.Y, r.Width, r.Height));
                }
            }

            if (validItems.Count == 0) return null;

            int totalArea = validItems.Sum(i => i.area);
            if (totalArea == 0) return null;

            double avgX = (double)validItems.Sum(i => i.cx * i.area) / totalArea;
            double avgY = (double)validItems.Sum(i => i.cy * i.area) / totalArea;

            var closest = validItems.OrderBy(i => Math.Abs(i.cx - avgX) + Math.Abs(i.cy - avgY)).First();

            return (closest.cx, closest.cy, closest.text, closest.x, closest.y, closest.w, closest.h);
        }
    }

    /// <summary>
    /// 颜色分析模式：在 450,240-1600,900 区域内查找固定颜色的像素，
    /// 经连通域分析后舍弃高度小于20的区域，返回加权中心。
    /// </summary>
    private static (int centerX, int centerY, string text, int x, int y, int width, int height)? FindDamageNumberByColor(GameRuntime runtime, ImageRegion? existingCapture = null)
    {
        // 资源缩放比例
        var assetScale = runtime.SystemInfo.AssetScale;
        var selfCapture = existingCapture == null ? runtime.CaptureToRectArea() : null;
        using (selfCapture)
        {
            var ra = existingCapture ?? selfCapture!;

            // 目标颜色 (RGB)
            Scalar[] targetColors =
            [
                new(225, 155, 255), // 雷 #E19BFF
                new(153, 255, 255), // 冰 #99FFFF
                new(51, 204, 255),  // 水 #33CCFF
                new(102, 255, 204), // 风 #66FFCC
                new(255, 155, 0),   // 火 #FF9B00
                new(0, 234, 82),    // 草 #00EA52
                new(255, 204, 102), // 岩 #FFCC66
            ];

            int roiX = (int)(450 * assetScale);
            int roiY = (int)(240 * assetScale);
            int roiW = (int)(1150 * assetScale);
            int roiH = (int)(660 * assetScale);

            using var cropped = ra.DeriveCrop(roiX, roiY, roiW, roiH);
            using var rgbMat = new Mat();
            Cv2.CvtColor(cropped.SrcMat, rgbMat, ColorConversionCodes.BGR2RGB);

            using var combinedMask = new Mat(cropped.SrcMat.Size(), MatType.CV_8UC1, Scalar.All(0));

            foreach (var color in targetColors)
            {
                using var mask = new Mat();
                Cv2.InRange(rgbMat, color, color, mask);
                Cv2.BitwiseOr(combinedMask, mask, combinedMask);
            }

            using var labels = new Mat();
            using var stats = new Mat();
            using var centroids = new Mat();
            var numLabels = Cv2.ConnectedComponentsWithStats(combinedMask, labels, stats, centroids,
                connectivity: PixelConnectivity.Connectivity4, ltype: MatType.CV_32S);

            if (numLabels <= 1) return null;

            var validItems = new List<(int cx, int cy, int area, int x, int y, int w, int h)>();
            for (int i = 1; i < numLabels; i++)
            {
                int x = stats.At<int>(i, (int)ConnectedComponentsTypes.Left);
                int y = stats.At<int>(i, (int)ConnectedComponentsTypes.Top);
                int width = stats.At<int>(i, (int)ConnectedComponentsTypes.Width);
                int height = stats.At<int>(i, (int)ConnectedComponentsTypes.Height);

                if (height < (int)(20 * assetScale)) continue;

                int area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
                validItems.Add((x + width / 2 + roiX, y + height / 2 + roiY, area, x + roiX, y + roiY, width, height));
            }

            if (validItems.Count == 0) return null;

            int totalArea = validItems.Sum(i => i.area);
            if (totalArea == 0) return null;

            double avgX = (double)validItems.Sum(i => i.cx * i.area) / totalArea;
            double avgY = (double)validItems.Sum(i => i.cy * i.area) / totalArea;

            var closest = validItems.OrderBy(i => Math.Abs(i.cx - avgX) + Math.Abs(i.cy - avgY)).First();

            return (closest.cx, closest.cy, "", closest.x, closest.y, closest.w, closest.h);
        }
    }

    /// <summary>
    /// 从候选血条中选择持续索敌目标：有任务目标提示点时选离提示最近的，否则选离预瞄点最近的。
    /// </summary>
    /// <param name="bars">候选血条列表（像素坐标）。</param>
    /// <param name="aimX">预瞄点 X（通常为屏幕中心）。</param>
    /// <param name="aimY">预瞄点 Y。</param>
    /// <param name="hintPx">任务目标提示点（像素坐标），可为空。</param>
    /// <returns>选中的血条下标；列表为空时返回 -1。</returns>
    internal static int SelectTargetBarIndex(
        IReadOnlyList<(int x, int y, int width, int height)> bars,
        double aimX,
        double aimY,
        (double X, double Y)? hintPx = null,
        double maxHintDistance = double.PositiveInfinity)
    {
        if (bars.Count == 0)
        {
            return -1;
        }

        var refX = hintPx?.X ?? aimX;
        var refY = hintPx?.Y ?? aimY;
        var bestIndex = 0;
        var bestScore = double.MaxValue;
        for (var i = 0; i < bars.Count; i++)
        {
            var b = bars[i];
            var cx = b.x + b.width / 2.0;
            var cy = b.y + b.height / 2.0;
            var score = Math.Abs(cx - refX) + Math.Abs(cy - refY);
            if (score < bestScore)
            {
                bestScore = score;
                bestIndex = i;
            }
        }

        // 有任务提示点时，离提示过远的血条属于无关怪物，宁可返回 -1 让视角继续朝任务标记转向
        if (hintPx != null && bestScore > maxHintDistance)
        {
            return -1;
        }

        return bestIndex;
    }

    /// <summary>
    /// 判断是否应开始朝目标血条短脉冲前移贴近：仅针对已对准且处于远距的常规血条，
    /// 排除顶部 Boss/传奇血条（高度不反映距离）与偏离中心过远的目标。
    /// </summary>
    /// <param name="barHeight">血条像素高度。</param>
    /// <param name="assetScale">1080P 素材缩放比例。</param>
    /// <param name="offsetX">血条中心相对预瞄点 X 的水平偏移（像素）。</param>
    /// <param name="frameWidth">截图宽度（像素）。</param>
    /// <param name="isLegendaryBar">是否为传奇/Boss 顶部血条。</param>
    /// <returns>满足开始贴近条件时返回 true。</returns>
    internal static bool ShouldApproachTargetBar(
        int barHeight,
        double assetScale,
        double offsetX,
        int frameWidth,
        bool isLegendaryBar)
    {
        if (isLegendaryBar || assetScale <= 0 || frameWidth <= 0)
        {
            return false;
        }

        var normHeight = barHeight / assetScale;
        return normHeight >= 2.0 && normHeight <= 6.5 && Math.Abs(offsetX) <= frameWidth * 0.18;
    }

    /// <summary>
    /// 判断正在进行的贴近前移是否应立即松开前进键：带滞回区间避免边界抖动，近身时仅停止前进、绝不后退。
    /// </summary>
    /// <param name="barHeight">血条像素高度。</param>
    /// <param name="assetScale">1080P 素材缩放比例。</param>
    /// <param name="offsetX">血条中心相对预瞄点 X 的水平偏移（像素）。</param>
    /// <param name="frameWidth">截图宽度（像素）。</param>
    /// <param name="isLegendaryBar">是否为传奇/Boss 顶部血条。</param>
    /// <returns>应停止贴近并松开前进键时返回 true。</returns>
    internal static bool ShouldStopApproachForBar(
        int barHeight,
        double assetScale,
        double offsetX,
        int frameWidth,
        bool isLegendaryBar)
    {
        if (isLegendaryBar || assetScale <= 0 || frameWidth <= 0)
        {
            return true;
        }

        var normHeight = barHeight / assetScale;
        return normHeight > 7.5 || normHeight < 2.0 || Math.Abs(offsetX) > frameWidth * 0.28;
    }

    /// <summary>
    /// 战斗中持续索敌循环：在战斗过程中持续尝试面朝敌人，可选同帧受控轻贴近。
    /// 受 EnableCombatTargeting 配置项控制总开关。
    /// 当 SkipSeek 为 true 时（如部分角色重击索敌期间）跳过本帧。
    /// </summary>
    /// <param name="runtime">截图与输入所用的运行环境</param>
    /// <param name="ct">取消令牌</param>
    /// <param name="isFightEnd">战斗是否已结束（外部标志，为 true 时退出循环）</param>
    /// <param name="targetHintProvider">可选的任务目标提示归一化坐标供应器</param>
    /// <param name="strictTargetHint">是否严格仅锁定提示点附近的血条</param>
    /// <param name="enableApproach">是否同帧启用受控前移贴近（复用当前锁定目标，带脉冲上限与冷却，近身不后退）</param>
    public static async Task ContinuousTargetingLoopAsync(
        GameRuntime runtime,
        CancellationToken ct,
        Func<bool>? isFightEnd = null,
        Func<(double X, double Y)?>? targetHintProvider = null,
        bool strictTargetHint = false,
        bool enableApproach = false)
    {
        const double maxApproachHoldMs = 550;
        const double approachCooldownMs = 700;

        var dpi = runtime.SystemInfo.DpiScale;
        // 资源缩放比例
        var assetScale = runtime.SystemInfo.AssetScale;
        var visConfig = GetVisualRecognitionConfig();
        var frameIntervalMs = visConfig.TargetingDetectionInterval;
        var drawResults = visConfig.DrawRecognitionResults;
        var lockLostWaitTime = visConfig.LockLostWaitTime;
        DateTime? lastSeenTargetTime = null;  // 最后找到目标的时间（null = 从未找到）
        var approachWDown = false;
        DateTime? approachStartedUtc = null;
        var lastApproachEndedUtc = DateTime.MinValue;
        // 取自截图区域，收尾清理时截图已释放，所以单独保存
        IMaskWindowDrawingBoard drawingBoard = NullMaskWindowDrawingBoard.Instance;

        void ReleaseApproachKey()
        {
            if (!approachWDown)
            {
                return;
            }

            InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyUp);
            approachWDown = false;
            approachStartedUtc = null;
            lastApproachEndedUtc = DateTime.UtcNow;
        }

        try
        {
            while (!ct.IsCancellationRequested && !(isFightEnd?.Invoke() ?? false))
            {
                // 快速路径：排他计数 > 0 时先松开贴近前进键再跳过本轮，避免与独占操作抢键
                if (Volatile.Read(ref _skipSeekCount) > 0)
                {
                    ReleaseApproachKey();
                    await Task.Delay(frameIntervalMs, ct);
                    continue;
                }

                using (var capture = runtime.CaptureToRectArea())
                {
                    drawingBoard = capture.DrawingBoard;
                    int preAimX = (int)(capture.Width * 0.5);
                    int preAimY = (int)(capture.Height * (480.0 / 1080.0));

                    // 不在主界面时松开贴近前进键并跳过本轮（避免菜单/地图/对话等界面下误操作；秘境中左上角没有派蒙图标不算主界面）
                    if (!Bv.IsInMainUi(capture) && !Bv.IsInDomain(capture))
                    {
                        ReleaseApproachKey();
                        await Task.Delay(frameIntervalMs, ct);
                        continue;
                    }

                    // 1. 血条识别：检测红色血条并过滤左侧 UI 区域 (x > 200)
                    var bars = FindBloodBars(runtime, capture);
                    var valid = bars.Where(b => b.x > (int)(200 * assetScale)).ToList();

                    // 可选任务目标提示（归一化坐标）：存在时优先锁定该提示附近的血条，避免追着无关怪物打
                    (double X, double Y)? hintNormalized = null;
                    try
                    {
                        hintNormalized = targetHintProvider?.Invoke();
                    }
                    catch
                    {
                        // 提示供应器异常时退化为普通索敌
                    }
                    (double X, double Y)? hintPx = hintNormalized is { } hn
                        ? (hn.X * capture.Width, hn.Y * capture.Height)
                        : null;

                    var drawList = new List<MaskWindowDrawingShape>();

                    bool hasLegendaryBar = valid.Any(b => IsLegendaryBar(b.x, b.y, assetScale));
                    bool onlyLegendaryBars = valid.Count > 0 && valid.All(b => IsLegendaryBar(b.x, b.y, assetScale));

                    // 2. 血条追踪：存在有效普通血条且无传奇时，朝任务提示附近/最近血条方向移动鼠标；
                    //    若任务标记可见但所有血条都离标记很远，则不追无关怪物，继续朝标记方向转视角
                    // 严格模式（气球/护送/挑战）只锁定任务标记附近 16% 画面宽度内的血条，
                    // 普通战斗委托仅用标记点做优先排序，避免误放弃附近可攻击的怪物
                    var strictHintDistance = capture.Width * 0.16;
                    var nearestIndex = valid.Count > 0
                        ? SelectTargetBarIndex(valid, preAimX, preAimY, hintPx,
                            strictTargetHint && hintPx != null ? strictHintDistance : double.PositiveInfinity)
                        : -1;
                    // 有任务提示点时传奇/Boss 血条就是任务目标（狂风之核等），必须锁定；
                    // 场上只有传奇血条（纯Boss战）也锁定；无提示且混有普通怪时保留原"不盲锁传奇"行为
                    if (nearestIndex >= 0 && (!hasLegendaryBar || hintPx != null || onlyLegendaryBars))
                    {
                        lastSeenTargetTime = DateTime.UtcNow;
                        var nearest = valid[nearestIndex];
                        var offsetX = (nearest.x + nearest.width / 2) - preAimX;
                        var offsetY = (nearest.y + nearest.height / 2) - preAimY;
                        var skipped = false;
                        lock (_seekLock)
                        {
                            if (_skipSeekCount > 0)
                            {
                                skipped = true;
                            }
                            else
                            {
                                InputHub.Foreground.Mouse.MoveMouseBy(
                                    (int)(offsetX * 0.35 * dpi), (int)(offsetY * 0.25 * dpi));
                            }
                        }

                        if (skipped)
                        {
                            ReleaseApproachKey();
                            continue;
                        }

                        // 同帧受控轻贴近：复用 SelectTargetBarIndex 锁定的唯一目标，远距且已对准时短脉冲按 W，近身不后退
                        if (enableApproach)
                        {
                            var isTargetLegendary = IsLegendaryBar(nearest.x, nearest.y, assetScale);
                            var nowUtc = DateTime.UtcNow;
                            if (approachWDown)
                            {
                                if ((nowUtc - approachStartedUtc!.Value).TotalMilliseconds >= maxApproachHoldMs
                                    || ShouldStopApproachForBar(nearest.height, assetScale, offsetX, capture.Width, isTargetLegendary)
                                    || Volatile.Read(ref _skipSeekCount) > 0)
                                {
                                    ReleaseApproachKey();
                                }
                            }
                            else if ((nowUtc - lastApproachEndedUtc).TotalMilliseconds >= approachCooldownMs
                                     && ShouldApproachTargetBar(nearest.height, assetScale, offsetX, capture.Width, isTargetLegendary))
                            {
                                lock (_seekLock)
                                {
                                    if (_skipSeekCount == 0)
                                    {
                                        InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                                        approachWDown = true;
                                        approachStartedUtc = nowUtc;
                                    }
                                }
                            }
                        }

                        // 叠加层：最近血条绿色粗框，其余红色细框
                        if (drawResults)
                        {
                            for (var index = 0; index < valid.Count; index++)
                            {
                                var b = valid[index];
                                var rect = new OpenCvSharp.Rect(b.x, b.y, b.width, b.height);
                                drawList.Add(capture.ToMaskWindowDrawingRect(rect,
                                    index == nearestIndex
                                        ? _targetPen
                                        : null));
                            }
                        }
                    }
                    else
                    {
                        // 未锁定有效血条时立即松开贴近前进键，避免盲冲
                        ReleaseApproachKey();

                        // 3. 伤害数字追踪：血条无效时尝试通过伤害数字/反应文字定位；
                        //    严格模式已有任务标记时直接朝标记转向，跳过昂贵的伤害数字 OCR 与无关怪物干扰
                        var damageResult = strictTargetHint && hintPx != null
                            ? null
                            : FindDamageNumber(runtime, capture);
                        if (damageResult.HasValue)
                        {
                            var (dcx, dcy, _, dx, dy, dw, dh) = damageResult.Value;
                            lastSeenTargetTime = DateTime.UtcNow;
                            var offsetX = dcx - preAimX;
                            var offsetY = dcy - preAimY;
                            lock (_seekLock)
                            {
                                if (_skipSeekCount > 0) continue;
                                InputHub.Foreground.Mouse.MoveMouseBy(
                                    (int)(offsetX * 0.35 * dpi), (int)(offsetY * 0.25 * dpi));
                            }

                            // 叠加层：伤害数字区域绿色框
                            if (drawResults)
                            {
                                drawList.Add(capture.ToMaskWindowDrawingRect(
                                    new OpenCvSharp.Rect(dx, dy, dw, dh),
                                    _targetPen));
                            }
                        }

                        // 4. 脱锁旋转：血条和伤害数字都找不到时，脱锁等待后旋转视角
                        if (!damageResult.HasValue)
                        {
                            // 从未找到过目标，或距离上次找到已超过脱锁等待时间 → 开始旋转
                            if (!lastSeenTargetTime.HasValue ||
                                (DateTime.UtcNow - lastSeenTargetTime.Value).TotalSeconds >= lockLostWaitTime)
                            {
                                // 有任务目标提示时只做水平转向（俯仰由目标高度决定，不追标记的屏幕 Y）；
                                // 已对准死区（±40px）时保持不动，避免与向右扫描来回抖动
                                if (hintPx is { } hp)
                                {
                                    var hintOffsetX = hp.X - capture.Width * 0.5;
                                    if (Math.Abs(hintOffsetX) > 40)
                                    {
                                        lock (_seekLock)
                                        {
                                            if (_skipSeekCount > 0) continue;
                                            InputHub.Foreground.Mouse.MoveMouseBy(
                                                (int)(hintOffsetX * 0.35 * dpi), 0);
                                        }
                                    }
                                }
                                else
                                {
                                    lock (_seekLock)
                                    {
                                        if (_skipSeekCount > 0) continue;
                                        InputHub.Foreground.Mouse.MoveMouseBy((int)(250 * dpi), 0);
                                    }
                                }
                            }
                        }
                    }

                    // 提交叠加层
                    drawingBoard.Set("ContinuousTargeting", drawList);
                }

                // 按配置的索敌识别间隔等待
                await Task.Delay(frameIntervalMs, ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            // 复位状态，按键统一由 ReleaseAll 释放，避免单独松键抛异常跳过视角复位与叠加层清理
            // 注意：清理阶段使用 CancellationToken.None，因为 ct 可能在到此之前已被取消，
            // 若使用已取消的 token 会导致 Task.Delay 抛出异常，跳过中键复位和叠加层清理。
            approachWDown = false;
            approachStartedUtc = null;
            InputHub.ReleaseAll();
            await Task.Delay(50, CancellationToken.None);
            InputHub.Foreground.Mouse.MiddleButtonClick();
            drawingBoard.Clear("ContinuousTargeting");
        }
    }
}
