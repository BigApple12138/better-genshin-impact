using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SmartTask;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoWonderland;

/// <summary>
/// 智能奇域视觉与稀疏多模态 LLM 交互助手：封装 OCR 归一化识别、安全坐标点击、白名单按键与 15s 超时视觉兜底。
/// </summary>
internal static class WonderlandVisionHelper
{
    private const string LlmSystemPrompt =
        "你是原神千星奇域（Miliastra Wonderland）界面操作助手。" +
        "请根据当前截图和 OCR 摘要，返回下一步最安全的单个动作，严格只输出 JSON：" +
        "{\"action\":\"click|press_key|wait|done|abort\",\"x\":0.5,\"y\":0.5,\"key\":\"ESC\",\"reason\":\"简短中文原因\"}。" +
        "注意：x/y 为 [0,1] 归一化画面坐标；press_key 仅允许 ESC|SPACE|ENTER|F|E|Q|W|A|S|D。" +
        "切勿点击充值、商城、举报、删除、好友私聊按钮，也切勿点击右上角「搜索奇域」或搜索输入框（无法打字）。" +
        "若当前页面根本没有进入奇域/创建房间/开始游戏按钮，请直接返回 {\"action\":\"abort\",\"reason\":\"无可用开局入口\"}。";

    /// <summary>
    /// 捕获当前游戏画面并执行 OCR，返回归一化坐标列表（所有图像与区域对象均在返回前释放）。
    /// </summary>
    public static List<WonderlandOcrItem> CaptureOcrItems(GameRuntime runtime, Rect? cropRect = null)
    {
        var results = new List<WonderlandOcrItem>();
        using var ra = runtime.CaptureToRectArea();
        if (ra.Width <= 0 || ra.Height <= 0)
        {
            return results;
        }

        var ocrObject = cropRect is { Width: > 0, Height: > 0 } rect
            ? RecognitionObject.Ocr(rect)
            : RecognitionObject.Ocr(0, 0, ra.Width, ra.Height);
        var regions = ra.FindMulti(ocrObject);
        try
        {
            if (regions == null || regions.Count == 0)
            {
                return results;
            }

            foreach (var region in regions)
            {
                var text = region.Text?.Trim();
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                results.Add(new WonderlandOcrItem(
                    text,
                    (region.X + region.Width / 2.0) / ra.Width,
                    (region.Y + region.Height / 2.0) / ra.Height,
                    region.Width / (double)ra.Width,
                    region.Height / (double)ra.Height));
            }
        }
        finally
        {
            if (regions != null)
            {
                foreach (var region in regions)
                {
                    region.Dispose();
                }
            }
        }

        return results;
    }

    /// <summary>
    /// 将归一化坐标 [0, 1] 映射到 1920×1080 逻辑坐标系并执行点击。
    /// </summary>
    public static void ClickNormalized(GameRuntime runtime, double nx, double ny)
    {
        var x = (int)Math.Round(Math.Clamp(nx, 0.02, 0.98) * 1920);
        var y = (int)Math.Round(Math.Clamp(ny, 0.02, 0.98) * 1080);
        runtime.GameRegion1080PPosClick(x, y);
    }

    /// <summary>
    /// 仅发送经过白名单校验的安全按键。
    /// </summary>
    public static bool PressAllowedKey(string? key)
    {
        var vk = key?.Trim().ToUpperInvariant() switch
        {
            "ESC" => User32.VK.VK_ESCAPE,
            "SPACE" => User32.VK.VK_SPACE,
            "ENTER" => User32.VK.VK_RETURN,
            "F" => User32.VK.VK_F,
            "E" => User32.VK.VK_E,
            "Q" => User32.VK.VK_Q,
            "W" => User32.VK.VK_W,
            "A" => User32.VK.VK_A,
            "S" => User32.VK.VK_S,
            "D" => User32.VK.VK_D,
            _ => (User32.VK)0
        };

        if (vk == 0)
        {
            return false;
        }

        InputHub.Foreground.Keyboard.KeyPress(vk);
        return true;
    }

    /// <summary>
    /// 调用稀疏多模态 LLM 分析当前奇域界面（15 秒超时，任何失败静默降级为 null）。
    /// </summary>
    public static async Task<WonderlandLlmAction?> TryAskLlmVisionAsync(
        GameRuntime runtime,
        AllConfig config,
        string goalDescription,
        IReadOnlyList<WonderlandOcrItem> ocrItems,
        ILogger logger,
        CancellationToken ct)
    {
        if (SmartLlmClient.ValidateConfiguration(config, modelNameOverride: null) != null)
        {
            return null;
        }

        byte[]? jpeg;
        using (var ra = runtime.CaptureToRectArea())
        {
            jpeg = SmartScreenshot.ToJpeg(ra, maxWidth: 1280);
        }

        var ocrSummary = string.Join(" | ", ocrItems.Take(40).Select(i =>
            $"{i.Text}@({i.CenterX:0.00},{i.CenterY:0.00})"));
        var userPrompt = $"当前目标：{goalDescription}\nOCR 摘要：{ocrSummary}";

        try
        {
            var res = await SmartLlmClient.AskAsync(
                config,
                modelNameOverride: null,
                LlmSystemPrompt,
                userPrompt,
                jpeg,
                TimeSpan.FromSeconds(15),
                logger,
                ct).ConfigureAwait(false);
            if (res.Error != null || string.IsNullOrWhiteSpace(res.Reply))
            {
                return null;
            }

            return WonderlandEventParser.ParseLlmAction(res.Reply);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "智能奇域：LLM 视觉兜底调用失败（已忽略）");
            return null;
        }
    }
}
