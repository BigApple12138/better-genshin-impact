using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Core.Script.Dependence.Model.TimerConfig;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.View.Pages.SoloTaskSettings;
using BetterGenshinImpact.ViewModel.SoloTaskSettings;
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
[SoloTaskSettingsView(typeof(AutoCrystalFlySettingsView), typeof(AutoCrystalFlySettingsViewModel))]
public sealed class AutoCrystalFlyTask : ISoloTask<AutoCrystalFlyParam, NoData>
{
    /// <summary>
    /// 稳定任务标识。
    /// </summary>
    public const string TaskId = "auto_crystal_fly";

    /// <summary>
    /// 本地社区脚本仓库中的官方晶蝶路线目录相对路径（共 28 条，含枫丹水下不惊飞路线）。
    /// </summary>
    internal const string CommunityCrystalFlyRepoPath = "pathing/食材与炼金/晶蝶";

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
        else if (checkInventory && targetCount <= 0)
        {
            TaskControl.Logger.LogInformation(
                "自动采晶蝶：已开启库存检查但目标晶核下限为 {Target}，将跳过背包检测并直接执行采集（如需库存充足时自动跳过，请将目标数量设为大于 0）",
                targetCount);
        }

        // 2. 智能发现与稳定性排序晶蝶路线（优先枫丹水下固定不惊飞路线）；
        //    读取完整候选池以便跳过切换失败/未解锁区域时自动向后回填其它大区路线；
        //    未指定自定义目录且本地为空时，自动从本地社区脚本仓库静默检出官方「晶蝶」路线（开箱即用）
        const int CandidatePoolLimit = 500;
        var routes = CrystalFlyRoutePlanner.DiscoverRoutes(routeDir, null, preferUnderwater, CandidatePoolLimit);
        var checkedOut = false;
        if (routes.Count == 0 && string.IsNullOrWhiteSpace(routeDir))
        {
            TaskControl.Logger.LogInformation(
                "自动采晶蝶：本地未找到晶蝶路线，尝试从本地社区脚本仓库静默检出「{RepoPath}」",
                CommunityCrystalFlyRepoPath);
            try
            {
                checkedOut = await ScriptRepoUpdater.Instance
                    .TryCheckoutRepoPathSilentlyAsync(CommunityCrystalFlyRepoPath, ct)
                    .ConfigureAwait(false);
                if (checkedOut)
                {
                    routes = CrystalFlyRoutePlanner.DiscoverRoutes(routeDir, null, preferUnderwater, CandidatePoolLimit);
                    if (routes.Count > 0)
                    {
                        TaskControl.Logger.LogInformation(
                            "自动采晶蝶：已从社区仓库自动检出并规划 {Count} 条候选晶蝶路线（本轮最多执行 {Max} 条）",
                            routes.Count,
                            Math.Min(maxRoutes, routes.Count));
                    }
                    else
                    {
                        TaskControl.Logger.LogWarning(
                            "自动采晶蝶：已检出「{RepoPath}」，但路线扫描未命中可用 JSON 文件",
                            CommunityCrystalFlyRepoPath);
                    }
                }
            }
            catch (Exception e) when (e is not NormalEndException and not OperationCanceledException)
            {
                TaskControl.Logger.LogWarning(e, "自动采晶蝶：从本地社区脚本仓库自动检出路线异常");
            }
        }

        if (routes.Count == 0)
        {
            var reason = checkedOut
                ? $"已从社区仓库检出「{CommunityCrystalFlyRepoPath}」，但未扫描到可执行晶蝶路线，请检查目录层级或放入 User\\AutoPathing\\CrystalFly。"
                : "未找到晶蝶地图追踪路线：请先在「脚本仓库」更新一次社区仓库（将自动检出晶蝶路线），或将路线 JSON 放入 User\\AutoPathing\\CrystalFly 目录。";
            return SoloTaskResult.Skipped("no_routes", reason);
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
        const int RegionSwitchFailureThreshold = 2;
        IDisposable? autoPickLease = null;
        IDisposable? autoEatLease = null;
        var plannedCount = Math.Min(maxRoutes, routes.Count);
        var attempted = 0;
        var skippedByRegion = 0;
        var succeeded = 0;
        var failed = 0;
        var regionSwitchFailures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var failedRegions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void RecordRegionSwitchFailure(string? errorMessage, Exception? ex = null)
        {
            var failedRegion = CrystalFlyRoutePlanner.TryExtractFailedSwitchRegion(errorMessage, ex);
            if (failedRegion == null)
            {
                return;
            }

            regionSwitchFailures.TryGetValue(failedRegion, out var count);
            count++;
            regionSwitchFailures[failedRegion] = count;
            if (count >= RegionSwitchFailureThreshold && failedRegions.Add(failedRegion))
            {
                TaskControl.Logger.LogWarning(
                    "自动采晶蝶：区域「{Region}」连续 {Count} 次切换失败（可能尚未解锁），本轮将自动跳过该区域剩余路线",
                    failedRegion,
                    count);
            }
            else if (!failedRegions.Contains(failedRegion))
            {
                TaskControl.Logger.LogWarning(
                    "自动采晶蝶：区域「{Region}」切换失败（第 {Count}/{Threshold} 次），继续尝试以区分瞬态故障与未解锁区域",
                    failedRegion,
                    count,
                    RegionSwitchFailureThreshold);
            }
        }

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
                        FastPickLogName = CrystalFlyRoutePlanner.CrystalCoreItemName,
                        ScrollPick = true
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

            // 5. 逐条执行已排序的晶蝶路线（本轮切换失败的大区自动跳过同区域剩余路线并向后回填）
            for (var i = 0; i < routes.Count; i++)
            {
                if (attempted >= maxRoutes)
                {
                    break;
                }

                ct.ThrowIfCancellationRequested();
                var routePath = routes[i];
                var routeName = Path.GetFileNameWithoutExtension(routePath);
                var matchedFailedRegion = CrystalFlyRoutePlanner.FindMatchedFailedRegion(routePath, failedRegions);
                if (matchedFailedRegion != null)
                {
                    skippedByRegion++;
                    TaskControl.Logger.LogInformation(
                        "自动采晶蝶：跳过同区域路线「{Name}」（区域「{Region}」本轮已多次切换失败，可能尚未解锁）",
                        routeName,
                        matchedFailedRegion);
                    continue;
                }

                attempted++;
                if (skippedByRegion > 0)
                {
                    TaskControl.Logger.LogInformation(
                        "自动采晶蝶：执行第 {Index}/{Total} 条路线（已跳过 {Skipped} 条）：「{Name}」",
                        attempted,
                        plannedCount,
                        skippedByRegion,
                        routeName);
                }
                else
                {
                    TaskControl.Logger.LogInformation(
                        "自动采晶蝶：执行第 {Index}/{Total} 条路线「{Name}」",
                        attempted,
                        plannedCount,
                        routeName);
                }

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
                        RecordRegionSwitchFailure(pathResult.ErrorMessage);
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
                    RecordRegionSwitchFailure(e.Message, e);
                }
            }
        }
        finally
        {
            autoEatLease?.Dispose();
            autoPickLease?.Dispose();
            if (skippedByRegion > 0)
            {
                TaskControl.Logger.LogInformation(
                    "自动采晶蝶：本次执行统计 成功 {Succeeded}/{Attempted}，失败 {Failed}，跳过失败区域 {Skipped}",
                    succeeded, attempted, failed, skippedByRegion);
            }
            else
            {
                TaskControl.Logger.LogInformation("自动采晶蝶：本次执行统计 成功 {Succeeded}/{Attempted}，失败 {Failed}",
                    succeeded, attempted, failed);
            }
        }

        var summary = skippedByRegion > 0
            ? $"自动采晶蝶结束：成功 {succeeded}/{attempted} 条路线（失败 {failed} 条，因区域多次切换失败跳过 {skippedByRegion} 条）。"
            : $"自动采晶蝶结束：成功 {succeeded}/{attempted} 条路线（失败 {failed} 条）。";

        if (succeeded > 0 && failed == 0)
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
