using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.I18n;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 冒险之证委托页的一次读取结果。
/// </summary>
/// <param name="List">解析后的委托进度与候选委托。</param>
/// <param name="OcrText">委托页区域的原始 OCR 文本（按行拼接），用于日志与回放。</param>
/// <param name="ScreenshotJpeg">读取时整帧截图的压缩 JPEG；压缩失败时为 null。</param>
public sealed record CommissionPageCapture(CommissionList List, string OcrText, byte[]? ScreenshotJpeg);

/// <summary>
/// 委托页上识别到的一条可点击委托行。
/// </summary>
/// <param name="Index">候选序号，与 <see cref="CommissionEntry.Index"/> 对齐。</param>
/// <param name="Text">该行的 OCR 文本。</param>
/// <param name="Region">该行右侧“追踪”图钉按钮的可点击区域；调用方负责释放其持有的图像内存。</param>
public sealed record ObservedCommissionRow(int Index, string Text, ImageRegion Region);

/// <summary>
/// 冒险之证委托页读取器：F1 打开冒险之证并切换到委托页，OCR 进度与候选委托，按需提供可点击的委托行。
/// </summary>
public sealed class CommissionPageReader
{
    /// <summary>
    /// 打开冒险之证前等待主界面稳定的延时（毫秒）。
    /// </summary>
    private const int MainUiStableDelayMs = 200;

    /// <summary>
    /// 按下 F1 后等待冒险之证打开的延时（毫秒）。
    /// </summary>
    private const int HandbookOpenDelayMs = 1000;

    /// <summary>
    /// 委托页签查找失败后的重试次数。
    /// </summary>
    private const int OpenRetryCount = 5;

    /// <summary>
    /// 每次重试查找委托页签前的等待间隔（毫秒）。
    /// </summary>
    private const int OpenRetryDelayMs = 500;

    /// <summary>
    /// 点击委托页签后等待页面切换完成的延时（毫秒）。
    /// </summary>
    private const int PageSwitchDelayMs = 1000;

    /// <summary>
    /// 冒险之证左侧页签的 OCR 搜索宽度（1080P 坐标）。
    /// </summary>
    private const double LeftTabWidth = 380;

    /// <summary>
    /// 委托页内容区域的左边界（1080P 坐标）。
    /// </summary>
    private const double PageLeft = 366;

    /// <summary>
    /// 委托页内容区域的上边界（1080P 坐标）。
    /// </summary>
    private const double PageTop = 161;

    /// <summary>
    /// 委托页内容区域的宽度（1080P 坐标）。
    /// </summary>
    private const double PageWidth = 1260;

    /// <summary>
    /// 委托页内容区域的高度（1080P 坐标）。
    /// </summary>
    private const double PageHeight = 749;

    /// <summary>
    /// 本次运行使用的运行环境。
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根，用于读取游戏语言取委托页签文本。
    /// </summary>
    private readonly AllConfig _config;

    /// <summary>
    /// 构造时传入的默认取消令牌：方法未传入可取消令牌时作为兜底。
    /// </summary>
    private readonly CancellationToken _defaultCt;

    /// <summary>
    /// 返回主界面子任务，用于关闭冒险之证等界面。
    /// </summary>
    private readonly ReturnMainUiTask _returnMainUiTask;

    /// <summary>
    /// 当前游戏语言下的“委托”页签文本（可能是正则）。
    /// </summary>
    private readonly string _commissionsLabel;

    /// <summary>
    /// 创建冒险之证委托页读取器。
    /// </summary>
    /// <param name="runtime">本次运行使用的运行环境。</param>
    /// <param name="config">配置根。</param>
    /// <param name="ct">默认取消令牌；各方法显式传入可取消令牌时以方法参数为准。</param>
    public CommissionPageReader(GameRuntime runtime, AllConfig config, CancellationToken ct)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _defaultCt = ct;
        _returnMainUiTask = new ReturnMainUiTask(runtime);
        _commissionsLabel = GameTextService.Instance.Get(GameTextKeys.Common.Commissions, config.OtherConfig.GameCultureInfoName);
    }

    /// <summary>
    /// 读取委托页：打开委托页 → OCR 页面文本并压缩整帧截图 → 解析进度与候选委托 → 返回主界面。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>读取结果；委托页打不开或读取异常时返回 null。</returns>
    public async Task<CommissionPageCapture?> ReadAsync(CancellationToken ct)
    {
        var token = ResolveToken(ct);
        CommissionPageCapture? capture = null;
        try
        {
            // 1. 打开委托页；打不开则无需继续读取
            if (await OpenCommissionPageAsync(token))
            {
                // 2. 截屏、OCR 委托页区域并解析
                capture = CapturePage();
            }
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：读取委托页失败");
        }
        finally
        {
            // 3. 无论成败都尽量回到主界面，避免停留在冒险之证；取消/停止时不再操作
            if (!token.IsCancellationRequested)
            {
                await CloseAsync(token);
            }
        }

        return capture;
    }

    /// <summary>
    /// 打开委托页并返回页面上识别到的委托行，页面保持打开状态，由调用方负责后续关闭。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>与候选委托序号对齐的可点击行；未找到页、无候选委托或异常时返回空列表。</returns>
    public async Task<IReadOnlyList<ObservedCommissionRow>> ReadRowsAsync(CancellationToken ct)
    {
        var token = ResolveToken(ct);
        try
        {
            // 1. 打开委托页
            if (!await OpenCommissionPageAsync(token))
            {
                return [];
            }

            var scale = _runtime.SystemInfo.AssetScale;
            using var ra = _runtime.CaptureToRectArea();
            var pageRect = ClampToImage(BuildPageRect(scale), ra.Width, ra.Height);
            if (pageRect.Width <= 0 || pageRect.Height <= 0)
            {
                return [];
            }

            // 2. OCR 页面区域，并复用委托页解析器得到候选委托名，保证行序号与候选序号一致
            var regions = ra.FindMulti(RecognitionObject.Ocr(pageRect));
            try
            {
                var lines = regions
                    .Select(region => region.Text.Trim())
                    .Where(text => text.Length > 0)
                    .ToList();
                var list = ParseLines(lines, string.Join("\n", lines));

                // 3. 按候选委托顺序匹配对应 OCR 行，保留其图像区域供调用方点击
                var rows = new List<ObservedCommissionRow>(list.Entries.Count);
                var usedRegions = new HashSet<int>();
                try
                {
                    foreach (var entry in list.Entries)
                    {
                        for (var i = 0; i < regions.Count; i++)
                        {
                            if (usedRegions.Contains(i) || CompactText(regions[i].Text) != entry.Name)
                            {
                                continue;
                            }

                            usedRegions.Add(i);
                            // 点击目标改为行右侧的“追踪”图钉按钮：旧实现点击 OCR 文本行不会切换追踪目标。
                            // 图钉按钮在委托页内容区右侧边缘附近（1080P 下约在帧宽 - 365px 处），垂直对齐委托文本行中心。
                            var frameScale = ra.Height / 1080.0;
                            var pinCenterX = ra.Width - (int)Math.Round(365 * frameScale);
                            var pinCenterY = regions[i].Y + regions[i].Height / 2;
                            var halfSize = Math.Max(6, (int)Math.Round(12 * frameScale));
                            var pinRect = ClampToImage(
                                new Rect(pinCenterX - halfSize, pinCenterY - halfSize, halfSize * 2, halfSize * 2),
                                ra.Width, ra.Height);
                            if (pinRect.Width <= 0 || pinRect.Height <= 0)
                            {
                                continue;
                            }
                            rows.Add(new ObservedCommissionRow(entry.Index, regions[i].Text.Trim(), ra.DeriveCrop(pinRect)));
                            break;
                        }
                    }
                }
                catch
                {
                    // 构建行过程中出错时释放已转换出的图像区域，避免泄漏
                    foreach (var row in rows)
                    {
                        row.Region.Dispose();
                    }

                    throw;
                }

                return rows;
            }
            finally
            {
                // 4. OCR 结果区域为无图像内存的派生 Region；返回的行持有独立 ImageRegion，不在此释放
                foreach (var region in regions)
                {
                    region.Dispose();
                }
            }
        }
        catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
        {
            TaskControl.Logger.LogWarning(e, "智能委托：读取委托页行失败");
            return [];
        }
    }

    /// <summary>
    /// 打开冒险之证并切换到委托页。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    /// <returns>成功切换到委托页返回 true；未找到委托页签返回 false。</returns>
    public async Task<bool> OpenCommissionPageAsync(CancellationToken ct)
    {
        var token = ResolveToken(ct);

        // 0. 对话界面禁止调用返回主界面（ReturnMainUiTask 会按 ESC 退出对话），直接判定未能打开委托页
        using (var initial = _runtime.CaptureToRectArea())
        {
            if (Bv.IsInTalkUi(initial))
            {
                TaskControl.Logger.LogInformation("智能委托：当前处于对话界面，跳过打开委托页以免退出对话");
                return false;
            }
        }

        // 1. 先回到主界面，再按 F1 打开冒险之证（与领取阅历点奖励的打开方式保持一致）
        await _returnMainUiTask.Start(token);
        await _runtime.Delay(MainUiStableDelayMs, token);
        InputHub.Background.SimulateAction(GIActions.OpenAdventurerHandbook);
        await _runtime.Delay(HandbookOpenDelayMs, token);

        // 2. 在左侧页签 OCR 文本中查找“委托”并点击，最多尝试 5 次
        var scale = _runtime.SystemInfo.AssetScale;
        for (var attempt = 0; attempt < OpenRetryCount; attempt++)
        {
            if (attempt > 0)
            {
                await _runtime.Delay(OpenRetryDelayMs, token);
            }

            using var ra = _runtime.CaptureToRectArea();
            var leftTabs = ra.FindMulti(RecognitionObject.Ocr(0, 0, LeftTabWidth * scale, ra.Height));
            try
            {
                var commissionsTab = leftTabs.FirstOrDefault(tab => IsCommissionsTab(tab.Text));
                if (commissionsTab != null)
                {
                    commissionsTab.Click();
                    await _runtime.Delay(PageSwitchDelayMs, token);
                    return true;
                }
            }
            finally
            {
                foreach (var tab in leftTabs)
                {
                    tab.Dispose();
                }
            }
        }

        TaskControl.Logger.LogWarning("智能委托：F1 打开冒险之证后未找到委托页签");
        return false;
    }

    /// <summary>
    /// 返回主界面，关闭冒险之证等界面；当前处于对话界面时跳过，避免按 ESC 退出对话。
    /// </summary>
    /// <param name="ct">取消令牌。</param>
    public async Task CloseAsync(CancellationToken ct)
    {
        var token = ResolveToken(ct);

        // 对话界面按 ESC 会退出对话，直接跳过关闭，保留 TrackCommissionSkill 等流程的对话保护
        using (var capture = _runtime.CaptureToRectArea())
        {
            if (Bv.IsInTalkUi(capture))
            {
                TaskControl.Logger.LogInformation("智能委托：当前处于对话界面，跳过关闭委托页以免退出对话");
                return;
            }
        }

        await _returnMainUiTask.Start(token);
    }

    /// <summary>
    /// 截取整帧，OCR 委托页区域并解析进度与候选委托，同时压缩整帧截图。
    /// </summary>
    /// <returns>委托页读取结果。</returns>
    private CommissionPageCapture CapturePage()
    {
        var scale = _runtime.SystemInfo.AssetScale;
        using var ra = _runtime.CaptureToRectArea();
        var pageRect = ClampToImage(BuildPageRect(scale), ra.Width, ra.Height);

        // 1. OCR 页面区域，收集非空行文本
        var lines = new List<string>();
        if (pageRect.Width > 0 && pageRect.Height > 0)
        {
            var regions = ra.FindMulti(RecognitionObject.Ocr(pageRect));
            try
            {
                foreach (var region in regions)
                {
                    var text = region.Text.Trim();
                    if (text.Length > 0)
                    {
                        lines.Add(text);
                    }
                }
            }
            finally
            {
                foreach (var region in regions)
                {
                    region.Dispose();
                }
            }
        }

        // 2. 解析进度与候选委托，并压缩整帧截图供多模态决策
        var rawOcr = string.Join("\n", lines);
        var list = ParseLines(lines, rawOcr);
        var jpeg = SmartScreenshot.ToJpeg(ra);
        return new CommissionPageCapture(list, rawOcr, jpeg);
    }

    /// <summary>
    /// 用委托页解析器解析 OCR 行文本，标签取当前游戏语言。
    /// </summary>
    /// <param name="lines">OCR 分行文本。</param>
    /// <param name="rawOcr">页面原始 OCR 文本。</param>
    /// <returns>委托页解析结果。</returns>
    private CommissionList ParseLines(IReadOnlyList<string> lines, string rawOcr)
    {
        var language = _config.OtherConfig.GameCultureInfoName;
        var rewardsLabel = GameTextService.Instance.Get(GameTextKeys.Rewards.DailyCommissionRewards, language);
        var claimedLabel = GameTextService.Instance.Get(GameTextKeys.Rewards.DailyClaimed, language);
        return CommissionListParser.Parse(lines, rawOcr, rewardsLabel, claimedLabel);
    }

    /// <summary>
    /// 判断 OCR 文本是否命中当前语言下的“委托”页签。
    /// </summary>
    /// <param name="text">页签 OCR 文本。</param>
    /// <returns>命中返回 true。</returns>
    private bool IsCommissionsTab(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrEmpty(_commissionsLabel))
        {
            return false;
        }

        try
        {
            // 游戏文本表可能使用正则（如繁中的“委[託話]”），与既有领取历练点流程保持一致的匹配方式
            return Regex.IsMatch(text.Trim(), _commissionsLabel, RegexOptions.IgnoreCase);
        }
        catch (ArgumentException)
        {
            // 语言包中的文本不是合法正则时退化为普通包含匹配
            return text.Contains(_commissionsLabel, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 解析本次调用实际使用的取消令牌：方法传入可取消令牌时优先使用，否则使用构造时的默认令牌。
    /// </summary>
    /// <param name="ct">方法参数传入的取消令牌。</param>
    /// <returns>实际使用的取消令牌。</returns>
    private CancellationToken ResolveToken(CancellationToken ct)
    {
        return ct.CanBeCanceled ? ct : _defaultCt;
    }

    /// <summary>
    /// 按当前截图缩放比例计算委托页内容区域的 ROI（1080P 坐标）。
    /// </summary>
    /// <param name="scale">1080P 素材缩放比例。</param>
    /// <returns>委托页内容区域。</returns>
    private static Rect BuildPageRect(double scale)
    {
        return new Rect(
            (int)Math.Round(PageLeft * scale),
            (int)Math.Round(PageTop * scale),
            (int)Math.Round(PageWidth * scale),
            (int)Math.Round(PageHeight * scale));
    }

    /// <summary>
    /// 把 ROI 裁剪到截图范围内，避免创建越界的 Mat 视图。
    /// </summary>
    /// <param name="rect">原始 ROI。</param>
    /// <param name="width">截图宽度。</param>
    /// <param name="height">截图高度。</param>
    /// <returns>裁剪后的 ROI。</returns>
    private static Rect ClampToImage(Rect rect, int width, int height)
    {
        return rect.Intersect(new Rect(0, 0, width, height));
    }

    /// <summary>
    /// 去掉文本中的全部空白字符，用于与解析器输出的委托名比对。
    /// </summary>
    /// <param name="text">OCR 文本。</param>
    /// <returns>去空白后的文本。</returns>
    private static string CompactText(string text)
    {
        return new string(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
    }
}
