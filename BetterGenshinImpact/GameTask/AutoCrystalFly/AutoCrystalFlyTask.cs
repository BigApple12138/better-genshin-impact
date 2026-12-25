using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Dependence.Model.TimerConfig;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoCrystalFly;

/// <summary>
/// 自动采晶蝶独立任务（同时接入 Pulonia 新一条龙与传统一条龙）：
/// 运行前先按背包「晶核」库存智能决定是否跳过；库存不足时自动切防惊飞队伍（早柚/瑶瑶）、
/// 启用安全极速拾取 + Yap 轻量识别与多行白名单滚轮兜底，并优先执行枫丹水下不惊飞晶蝶路线。
/// </summary>
[SoloTaskInfo(TaskId, "自动采晶蝶",
    Description = "按背包晶核库存智能补采：库存充足自动跳过，不足时自动切防惊飞队伍、启用安全极速拾取并优先执行枫丹水下晶蝶路线",
    Group = "采集与生活", Order = 340, OneDragonOrder = 3)]
public sealed class AutoCrystalFlyTask : ISoloTask<AutoCrystalFlyParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "auto_crystal_fly";

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;

    /// <summary>
    /// 创建自动采晶蝶任务。
    /// </summary>
    /// <param name="runtime">本次运行环境。</param>
    /// <param name="config">全局配置根。</param>
    public AutoCrystalFlyTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    /// <inheritdoc />
    public async Task<SoloTaskResult<NoData>> RunAsync(AutoCrystalFlyParam param, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var cfg = _config.AutoCrystalFlyConfig ?? new AutoCrystalFlyConfig();
        var checkInventory = param?.CheckInventoryBeforeRun ?? cfg.CheckInventoryBeforeRun;
        var targetCount = param?.TargetCrystalCoreCount ?? cfg.TargetCrystalCoreCount;
        var maxRoutes = Math.Clamp(param?.MaxRoutesPerRun ?? cfg.MaxRoutesPerRun, 1, 20);
        var partyName = param?.PartyName ?? cfg.PartyName;
        var routeDir = param?.RouteDirectory ?? cfg.RouteDirectory;
        var preferUnderwater = param?.PreferUnderwaterRoutes ?? cfg.PreferUnderwaterRoutes;
        var enableFastPick = param?.EnableFastPick ?? cfg.EnableFastPick;

        // 1. 智能库存门控：晶核库存已达安全下限则直接跳过（异常时保证返回主界面）
        if (checkInventory && targetCount > 0)
        {
            int? observedCount = null;
            var inventoryFailed = false;
            try
            {
                var countParam = new CountInventoryItemParam
                {
                    ItemNames = [CrystalFlyRoutePlanner.CrystalCoreItemName],
                    IconRecognitionMode = _config.OtherConfig.ItemIconRecognitionMode,
                    StopByItemSort = true
                };
                var countResult = await new CountInventoryItem(_runtime).RunAsync(countParam, ct).ConfigureAwait(false);
                if (countResult.Data != null
                    && countResult.Data.Counts.TryGetValue(CrystalFlyRoutePlanner.CrystalCoreItemName, out var foundCount))
                {
                    observedCount = foundCount;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is not NormalEndException)
            {
                inventoryFailed = true;
                TaskControl.Logger.LogWarning(e, "自动采晶蝶：检查背包晶核库存失败，将继续执行采集");
            }
            finally
            {
                if (inventoryFailed && !ct.IsCancellationRequested)
                {
                    try
                    {
                        await new ReturnMainUiTask(_runtime).Start(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not NormalEndException and not OperationCanceledException)
                    {
                        TaskControl.Logger.LogDebug(ex, "自动采晶蝶：库存检查失败后返回主界面异常");
                    }
                }
            }

            if (CrystalFlyRoutePlanner.ShouldSkipForSufficientStock(checkInventory, targetCount, observedCount))
            {
                var skipMsg = $"当前背包晶核库存 {observedCount} ≥ 目标安全下限 {targetCount}，本次自动跳过采集。";
                TaskControl.Logger.LogInformation("自动采晶蝶：{Msg}", skipMsg);
                return SoloTaskResult.Skipped("stock_sufficient", skipMsg);
            }

            if (observedCount == -2)
            {
                TaskControl.Logger.LogWarning("自动采晶蝶：晶核数量 OCR 识别失败（-2），按未达安全下限 {Target} 处理并继续采集", targetCount);
            }
            else
            {
                TaskControl.Logger.LogInformation(
                    "自动采晶蝶：当前晶核库存 {Count}，低于安全下限 {Target}，启动自动补采",
                    observedCount is >= 0 ? observedCount.Value.ToString() : "未找到",
                    targetCount);
            }
        }

        // 2. 智能发现与稳定性排序晶蝶路线（优先枫丹水下固定不惊飞路线）
        var routes = CrystalFlyRoutePlanner.DiscoverRoutes(routeDir, null, preferUnderwater, maxRoutes);
        if (routes.Count == 0)
        {
            return SoloTaskResult.Skipped(
                "no_routes",
                "未找到晶蝶地图追踪路线：请在「地图追踪」订阅社区晶蝶/晶核路线，或将路线 JSON 放入 User\\AutoPathing\\CrystalFly 目录。");
        }

        // 3. 自动选择/切换采集队（优先早柚/瑶瑶防惊飞天赋）
        var targetParty = partyName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetParty) && _config.LlmPartySelectConfig.Enabled)
        {
            try
            {
                targetParty = await LlmPartySelector.ChooseAsync(
                    _config,
                    "自动采晶蝶：大世界高速采集晶蝶，优先选择带早柚或瑶瑶（不惊动晶蝶天赋）及跑图加速角色的队伍",
                    string.Empty,
                    TaskControl.Logger,
                    ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogWarning(e, "自动采晶蝶：LLM 选队失败，沿用当前队伍");
            }
        }

        if (!string.IsNullOrWhiteSpace(targetParty))
        {
            try
            {
                await new SwitchPartyTask(_runtime).Start(targetParty, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogWarning(e, "自动采晶蝶：切换队伍「{Party}」失败，沿用当前队伍继续采集", targetParty);
            }
        }

        // 4. 挂载强化自动拾取（安全极速拾取 + Yap 优先 + 多行白名单滚轮）与自动吃药租约
        IDisposable? autoPickLease = null;
        IDisposable? autoEatLease = null;
        var succeeded = 0;
        var failed = 0;

        try
        {
            if (!TaskTriggerDispatcher.Instance().IsInTask)
            {
                TaskControl.Logger.LogWarning("自动采晶蝶：当前调度器未处于任务模式，强化自动拾取租约可能不会生效");
            }

            try
            {
                autoPickLease = TaskTriggerDispatcher.Instance().AddTrigger(
                    "AutoPick",
                    new AutoPickExternalConfig
                    {
                        FastPickNonExcluded = enableFastPick,
                        PreferYapOcr = true,
                        FastPickLogName = CrystalFlyRoutePlanner.CrystalCoreItemName
                    });
                if (autoPickLease == null)
                {
                    TaskControl.Logger.LogWarning("自动采晶蝶：未成功获取 AutoPick 触发器租约，本次将按默认拾取运行");
                }
            }
            catch (Exception e)
            {
                TaskControl.Logger.LogWarning(e, "自动采晶蝶：启用强化自动拾取租约失败，继续执行");
            }

            if (_config.SmartTaskConfig.EnableAutoEatInSmartTask)
            {
                try
                {
                    autoEatLease = TaskTriggerDispatcher.Instance().AddTrigger("AutoEat");
                }
                catch (Exception e)
                {
                    TaskControl.Logger.LogWarning(e, "自动采晶蝶：启用自动吃药租约失败，继续执行");
                }
            }

            // 5. 逐条执行已排序的晶蝶路线
            for (var i = 0; i < routes.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var routePath = routes[i];
                var routeName = Path.GetFileNameWithoutExtension(routePath);
                TaskControl.Logger.LogInformation("自动采晶蝶：执行第 {Index}/{Total} 条路线「{Name}」", i + 1, routes.Count, routeName);

                try
                {
                    var task = PathingTask.BuildFromFilePath(routePath);
                    if (task == null)
                    {
                        failed++;
                        TaskControl.Logger.LogWarning("自动采晶蝶：跳过不兼容路线「{Name}」", routeName);
                        continue;
                    }

                    var pathResult = await new PathExecutor(_runtime, _config, ct).Pathing(task).ConfigureAwait(false);
                    if (pathResult.IsSuccess)
                    {
                        succeeded++;
                    }
                    else
                    {
                        failed++;
                        TaskControl.Logger.LogWarning("自动采晶蝶：路线「{Name}」未完全走完：{Error}", routeName, pathResult.ErrorMessage);
                    }
                }
                catch (NormalEndException) when (!ct.IsCancellationRequested)
                {
                    succeeded++;
                    TaskControl.Logger.LogInformation("自动采晶蝶：路线「{Name}」触发正常结束，继续下一条", routeName);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failed++;
                    TaskControl.Logger.LogWarning(e, "自动采晶蝶：执行路线「{Name}」异常", routeName);
                }
            }
        }
        finally
        {
            autoEatLease?.Dispose();
            autoPickLease?.Dispose();
            TaskControl.Logger.LogInformation("自动采晶蝶：本次执行统计 成功 {Succeeded}/{Total}，失败 {Failed}",
                succeeded, routes.Count, failed);
        }

        var summary = $"自动采晶蝶结束：成功 {succeeded}/{routes.Count} 条路线（失败 {failed} 条）。";
        TaskControl.Logger.LogInformation("自动采晶蝶：{Summary}", summary);

        if (succeeded == routes.Count)
        {
            return SoloTaskResult.Success(summary);
        }

        if (succeeded > 0)
        {
            return SoloTaskResult.Partial("crystal_fly_partial", summary);
        }

        return SoloTaskResult.Failed("crystal_fly_failed", summary);
    }
}
