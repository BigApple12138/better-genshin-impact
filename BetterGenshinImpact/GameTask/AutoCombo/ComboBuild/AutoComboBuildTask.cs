using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Llm;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild.FishRelief;
using BetterGenshinImpact.GameTask.AutoCombo.ComboRun;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.ViewModel.Windows;
using CsTrees.Blackboard;
using CsTrees.Composites;
using CsTrees.MEAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;

/// <summary>
/// 自动连招任务
/// 识别队伍 → 调用 LLM 通过 Function Calling 逐节点构建连招行为树 → 打印树给用户
/// 建树发生在战斗开始之前，树暂存内存中，后续集成进 AutoFight 运行
/// </summary>
[SoloTaskInfo(TaskId, "自动连招构建", Group = "工具", Order = 440, Scopes = SoloTaskScopes.Standalone)]
public class AutoComboBuildTask : ISoloTask<NoParam, NoData>
{
    /// <summary>
    /// 任务稳定标识
    /// </summary>
    public const string TaskId = "auto_combo_build";

    /// <summary>日志中使用的任务名</summary>
    private const string TaskName = "自动连招";

    /// <summary>FunctionInvokingChatClient 单次 GetResponseAsync 允许的最大工具调用循环轮数</summary>
    private const int MaxToolCallIterations = 128;

    /// <summary>
    /// 识别队伍所用的运行环境
    /// </summary>
    private readonly GameRuntime _runtime;

    /// <summary>
    /// 配置根
    /// </summary>
    private readonly AllConfig _config;

    /// <summary>
    /// 创建自动连招建树任务
    /// </summary>
    /// <param name="runtime">识别队伍所用的运行环境</param>
    /// <param name="config">配置根</param>
    public AutoComboBuildTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime;
        _config = config;
    }

    /// <summary>
    /// 识别当前队伍并调用 LLM 构建连招行为树，构建完成后暂存到 <see cref="AutoComboRuntime.Session"/>。
    /// 拿到建树会话即确认构建完成，返回 Success；取消时抛出 OperationCanceledException
    /// </summary>
    /// <param name="param">无业务参数</param>
    /// <param name="ct">取消令牌</param>
    /// <returns>任务结果</returns>
    public async Task<SoloTaskResult<NoData>> RunAsync(NoParam param, CancellationToken ct)
    {
        try
        {
            Logger.LogInformation("{Name}任务启动", TaskName);

            var avatars = await EnsureMainUiAndRecognizeTeamAsync(_runtime, _config, Logger, ct);
            var avatarNames = avatars.Select(a => a.Name).ToList();
            Logger.LogInformation("识别队伍：{Avatars}", string.Join("、", avatarNames));

            // 只暂存建树会话；CombatScenes 的绑定与生命周期由消费方（测试按钮/后续 AutoFight）负责
            AutoComboRuntime.Session = await BuildComboTreeAsync(avatars, _config, Logger, ct);

            // 建树会话已生成并暂存，构建结果可确认
            return SoloTaskResult.Success("连招行为树构建完成");
        }
        catch (Exception e)
        {
            Logger.LogError(e, "{Name}任务异常", TaskName);
            throw;
        }
        finally
        {
            Logger.LogInformation("{Name}任务结束", TaskName);
        }
    }

    /// <summary>
    /// 确保当前队伍已有可用的连招行为树会话：优先复用同队内存会话 → 其次命中 User\AutoComboCache 本地缓存（0 LLM 调用秒级重放）→ 未命中或换队时自动调用 LLM 建树并落盘更新。
    /// </summary>
    public static async Task<ComboTreeSession> EnsureComboSessionAsync(
        GameRuntime runtime,
        AllConfig config,
        ILogger logger,
        CancellationToken ct,
        bool forceRebuild = false)
    {
        var avatars = await EnsureMainUiAndRecognizeTeamAsync(runtime, config, logger, ct).ConfigureAwait(false);
        var avatarNames = avatars.Select(a => a.Name).ToList();

        if (!forceRebuild)
        {
            var existing = AutoComboRuntime.Session;
            if (existing != null && existing.Avatars.Select(a => a.Name).SequenceEqual(avatarNames, StringComparer.Ordinal))
            {
                logger.LogInformation("自动连招：命中当前内存连招会话，跳过 LLM 建树");
                return existing;
            }

            var cached = await AutoComboCacheStore.TryLoadAsync(avatars, logger, ct).ConfigureAwait(false);
            if (cached != null)
            {
                AutoComboRuntime.Session = cached;
                return cached;
            }
        }

        logger.LogInformation("自动连招：当前队伍 [{Avatars}] 无可用本地缓存，开始调用 LLM 建树", string.Join("、", avatarNames));
        var built = await BuildComboTreeAsync(avatars, config, logger, ct).ConfigureAwait(false);
        AutoComboRuntime.Session = built;
        return built;
    }

    /// <summary>
    /// 后台建树入口（供秘境等并行场景）：优先命中本地缓存（0 LLM 秒级重放），未命中才调用 LLM 建树并落盘。
    /// 避免每次运行都重新 LLM 建树，保证本地持久化生效。
    /// </summary>
    public static async Task<ComboTreeSession> BuildOrLoadComboAsync(
        Avatar[] avatars, AllConfig config, ILogger logger, CancellationToken ct)
    {
        // 同队内存会话优先：已建过树时直接复用，省去磁盘读取与重放开销
        var existing = AutoComboRuntime.Session;
        if (existing != null && existing.Avatars.Select(a => a.Name).SequenceEqual(avatars.Select(a => a.Name), StringComparer.Ordinal))
        {
            logger.LogInformation("自动连招：命中当前内存连招会话，跳过 LLM 建树");
            return existing;
        }

        var cached = await AutoComboCacheStore.TryLoadAsync(avatars, logger, ct).ConfigureAwait(false);
        if (cached != null)
        {
            AutoComboRuntime.Session = cached;
            logger.LogInformation("自动连招：命中本地持久化缓存，0 LLM 调用重放");
            return cached;
        }

        var built = await BuildComboTreeAsync(avatars, config, logger, ct).ConfigureAwait(false);
        AutoComboRuntime.Session = built;
        return built;
    }

    /// <summary>
    /// 统一解析 LLM 连接：优先使用新的统一 <see cref="LlmConfig"/>，若未配置模型则回退兼容旧的 <see cref="SmartTaskConfig"/>。
    /// </summary>
    internal static LlmConnection? TryResolveConnection(
        AllConfig allConfig,
        string? modelNameOverride = null,
        bool allowsFishRelief = false,
        bool preferSmartConfig = false)
    {
        var smart = allConfig.SmartTaskConfig;
        LlmConnection? FromSmart()
        {
            var api = ParseLlmApi(smart.Provider);
            // 仅当旧配置本身具备独立端点（或 Anthropic 显式填了密钥可走官方端点）时才视为独立连接，
            // 避免只填了旧 ModelName 覆盖值时截断回退到统一 LlmConfig。
            var hasIndependentEndpoint = !string.IsNullOrWhiteSpace(smart.Endpoint)
                                         || (api == LlmApi.Anthropic && !string.IsNullOrWhiteSpace(smart.ApiKey));
            if (!hasIndependentEndpoint)
            {
                return null;
            }

            var endpoint = !string.IsNullOrWhiteSpace(smart.Endpoint)
                ? smart.Endpoint.Trim()
                : LlmEndpoint.AnthropicDefaultBaseUrl;
            var model = !string.IsNullOrWhiteSpace(modelNameOverride) ? modelNameOverride.Trim() : (smart.ModelName?.Trim() ?? string.Empty);
            return new LlmConnection(api, endpoint, smart.ApiKey ?? string.Empty, model);
        }

        LlmConnection? FromLlmConfig()
        {
            var selected = allConfig.LlmConfig.Find(allConfig.AutoComboBuildConfig.SelectedModel, allowsFishRelief);
            if (selected == null)
            {
                return null;
            }

            var conn = selected.Connect();
            var overrideModel = !string.IsNullOrWhiteSpace(modelNameOverride)
                ? modelNameOverride.Trim()
                : (preferSmartConfig && !string.IsNullOrWhiteSpace(smart.ModelName) ? smart.ModelName.Trim() : null);
            return overrideModel != null
                ? conn with { Model = overrideModel }
                : conn;
        }

        return preferSmartConfig
            ? (FromSmart() ?? FromLlmConfig())
            : (FromLlmConfig() ?? FromSmart());
    }

    /// <summary>
    /// 将配置中的供应商字符串归一化为 <see cref="LlmApi"/> 枚举。
    /// </summary>
    internal static LlmApi ParseLlmApi(string? provider)
    {
        if (string.Equals(provider?.Trim(), "Anthropic", StringComparison.OrdinalIgnoreCase))
        {
            return LlmApi.Anthropic;
        }

        if (string.Equals(provider?.Trim(), "FishRelief", StringComparison.OrdinalIgnoreCase))
        {
            return LlmApi.FishRelief;
        }

        return LlmApi.OpenAi;
    }

    /// <summary>
    /// 确保处于主界面或秘境中后识别队伍角色并返回识别出的队伍成员
    /// 秘境中左上角没有派蒙图标不算主界面，且按 ESC 打开的是秘境菜单，跳过返回主界面
    /// </summary>
    /// <param name="runtime">截图与识别所用的运行环境，识别出的成员绑定到它</param>
    /// <param name="config">配置根</param>
    /// <param name="logger">日志</param>
    /// <param name="ct">取消令牌</param>
    public static async Task<Avatar[]> EnsureMainUiAndRecognizeTeamAsync(GameRuntime runtime, AllConfig config, ILogger logger, CancellationToken ct)
    {
        // 秘境中按 ESC 打开的是秘境菜单而非关闭界面，不能走返回主界面流程
        using (var initialCapture = runtime.CaptureToRectArea())
        {
            if (Bv.IsInDomain(initialCapture))
            {
                logger.LogInformation("当前处于秘境中，跳过返回主界面");
            }
            else
            {
                await new ReturnMainUiTask(runtime).Start(ct);
            }
        }

        using var capture = runtime.CaptureToRectArea();
        if (!Bv.IsInMainUi(capture) && !Bv.IsInDomain(capture))
        {
            throw new InvalidOperationException("未能返回主界面或识别到秘境界面，无法识别队伍角色");
        }

        var combatScenes = CombatScenes.GetCombatScenesWithRetry(runtime, config);
        var avatars = combatScenes.GetAvatars().ToArray();
        // 启用 E 技能 ONNX 分类识别
        foreach (var avatar in avatars)
        {
            avatar.EnableESkillClassify = true;
        }

        return avatars;
    }

    /// <summary>
    /// 从已知队伍成员开始，调用 LLM 通过 Function Calling 逐节点构建连招行为树（不含角色识别，可脱离游戏运行）
    /// 队伍成员实例会存入建树会话
    /// 日志由调用方注入：主任务传 TaskControl.Logger，单测可传自定义实现，避免触及主程序静态初始化
    /// 返回建树会话（含构建器、黑板与队伍成员）；异常退出时尝试打印当前已构建的行为树预览，便于定位 LLM 建树进度
    /// </summary>
    public static async Task<ComboTreeSession> BuildComboTreeAsync(Avatar[] avatars, AllConfig allConfig, ILogger logger, CancellationToken ct)
    {
        var config = allConfig.AutoComboBuildConfig;
        var connection = TryResolveConnection(allConfig, allowsFishRelief: true)
            ?? throw new Exception("还没有添加模型：请在任务设置页的“自动连招”卡片或 Agent 控制台添加");

        // 展示行为树浮窗：建树过程（含 LLM 多轮 preview）实时可见
        AutoComboTreeWindowService.Instance.Show();
        AutoComboTreeViewModel.Instance.Clear();
        var avatarNames = avatars.Select(a => a.Name).ToList();
        AutoComboBuildBuilder? builder = null;
        try
        {
            // 队伍名单随构建器注入 Catalog，Build 时按名解析节点目标角色；成员实例同时注入工具宿主，供设置类工具修改其状态
            var blackboard = new Blackboard();
            builder = new AutoComboBuildBuilder(avatars).WithBlackboard(blackboard);
            var tools = new AutoComboBuildTools(builder, avatars);

            var chatClient = CreateChatClient(connection, logger, tools, builder);

            var aiFunctions = tools.Tools
                // 禁止 LLM 调用 RunTree/ShowTreeStatus
                .Where(d => !new[] { nameof(AutoComboBuildTools.RunTree), nameof(AutoComboBuildTools.ShowTreeStatus) }.Contains(d.Method.Name))
                .Select(d => AIFunctionFactory.Create(d))
                .ToArray();

            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, BuildSystemMessage(connection.Api, config, avatarNames, logger, isFallback: false)),
                new(ChatRole.User, $"请为当前队伍构建战斗策略行为树"),
            };
            var options = new ChatOptions { Tools = aiFunctions };

            logger.LogInformation("开始调用 LLM 构建行为树（模型：{Model}）", connection.Model);
            var response = await chatClient.GetResponseAsync(messages, options, ct);
            logger.LogInformation("LLM 返回：{Text}", response.Text);

            // 校验工具调用全部配对执行（捕获达轮次上限未执行的半成品退出路径）
            EnsureAllToolCallsPaired(response);

            // LLM 已通过 BuildTree 工具完成构建；此处再次 Build 获取根节点用于打印
            var root = builder.Build();

            var ascii = CsTrees.Display.Display.AsciiTree(root);
            // 更新行为树浮窗数据源（建树预览一次性，INPC 通知自动推送到 UI）
            AutoComboTreeViewModel.Instance.LatestTreeAscii = ascii;
            logger.LogInformation("生成的行为树：\n{Tree}", ascii);

            var mainCalls = AutoComboCacheStore.ExtractExecutedCalls(response);

            // 自动质检 + 最多 1 轮自动修正（发鱼站提示词由网关接管，跳过本地修复重建）
            var criticIssues = AutoComboTreeCritic.Inspect(avatarNames, mainCalls);
            if (connection.Api != LlmApi.FishRelief && criticIssues.Count > 0)
            {
                logger.LogWarning("自动连招质检发现 {Count} 项角色机制缺陷，开始执行单轮自动修正：{Issues}",
                    criticIssues.Count, string.Join("；", criticIssues));
                var savedManualCds = avatars.Select(a => a.ManualSkillCd).ToArray();
                void RestoreInitialState()
                {
                    for (var i = 0; i < avatars.Length; i++)
                    {
                        avatars[i].ManualSkillCd = savedManualCds[i];
                    }

                    AutoComboTreeViewModel.Instance.LatestTreeAscii = ascii;
                }

                try
                {
                    var repairBlackboard = new Blackboard();
                    var repairBuilder = new AutoComboBuildBuilder(avatars).WithBlackboard(repairBlackboard);
                    var repairTools = new AutoComboBuildTools(repairBuilder, avatars);
                    var repairChatClient = CreateChatClient(connection, logger, repairTools, repairBuilder);
                    var repairFunctions = repairTools.Tools
                        .Where(d => !new[] { nameof(AutoComboBuildTools.RunTree), nameof(AutoComboBuildTools.ShowTreeStatus) }.Contains(d.Method.Name))
                        .Select(d => AIFunctionFactory.Create(d))
                        .ToArray();
                    var repairMessages = new List<ChatMessage>
                    {
                        new(ChatRole.System, BuildSystemMessage(connection.Api, config, avatarNames, logger, isFallback: false)),
                        new(ChatRole.User, $"{AutoComboTreeCritic.FormatRepairPrompt(criticIssues)}\n\n【上一版行为树预览（请在此基础上最小改动修正）】\n{ascii}")
                    };
                    var repairResponse = await repairChatClient.GetResponseAsync(repairMessages, new ChatOptions { Tools = repairFunctions }, ct);
                    EnsureAllToolCallsPaired(repairResponse);
                    var repairRoot = repairBuilder.Build();
                    var repairCalls = AutoComboCacheStore.ExtractExecutedCalls(repairResponse);
                    var repairIssues = AutoComboTreeCritic.Inspect(avatarNames, repairCalls);
                    if (repairCalls.Count > 0 && repairIssues.Count < criticIssues.Count)
                    {
                        blackboard = repairBlackboard;
                        builder = repairBuilder;
                        mainCalls = repairCalls;
                        ascii = CsTrees.Display.Display.AsciiTree(repairRoot);
                        AutoComboTreeViewModel.Instance.LatestTreeAscii = ascii;
                        logger.LogInformation("自动连招单轮修正完成：缺陷数 {Before} → {After}\n{Tree}",
                            criticIssues.Count, repairIssues.Count, ascii);
                    }
                    else
                    {
                        RestoreInitialState();
                        logger.LogWarning("自动连招单轮修正未严格改善（{Before} → {After}），保留首次有效行为树并已回滚状态",
                            criticIssues.Count, repairIssues.Count);
                    }
                }
                catch (Exception repairEx) when (repairEx is not OperationCanceledException and not NormalEndException && !ct.IsCancellationRequested)
                {
                    RestoreInitialState();
                    logger.LogWarning(repairEx, "自动连招单轮修正失败，已回滚状态并安全保留首次有效行为树");
                }
            }

            // 第二次调用：兜底攻击建树，失败则降级为使用队伍第一个角色普攻
            AutoComboBuildFallbackBuilder? fallbackBuilder = null;
            var fallbackAscii = string.Empty;
            var fallbackCalls = new List<AutoComboCacheStore.RecordedToolCall>();
            try
            {
                (fallbackBuilder, fallbackAscii, fallbackCalls) = await BuildFallbackTreeAsync(avatars, blackboard, connection, config, logger, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "兜底建树失败，降级为单个普攻叶子");
                fallbackBuilder = new AutoComboBuildFallbackBuilder(avatars)
                    .WithBlackboard(blackboard)
                        .PushComposite(children => new Sequence("兜底攻击序列", true, children))
                            .Attack("降级普攻", avatars[0].Name)
                        .End()
                    .End();
            }

            var builtAt = DateTimeOffset.Now;
            try
            {
                if (mainCalls.Count > 0)
                {
                    AutoComboCacheStore.Save(
                        avatarNames,
                        connection.Model,
                        ascii,
                        fallbackAscii,
                        mainCalls,
                        fallbackCalls,
                        builtAt,
                        logger);
                }
            }
            catch (Exception cacheEx)
            {
                logger.LogWarning(cacheEx, "自动连招：保存本地行为树缓存失败（不影响本次战斗使用）");
            }

            return new ComboTreeSession
            {
                Builder = builder,
                Blackboard = blackboard,
                FallbackBuilder = fallbackBuilder!,
                Avatars = avatars,
                BuiltAt = builtAt,
            };
        }
        catch (Exception e)
        {
            logger.LogError(e, "建树异常");
            if (builder is not null)
            {
                try
                {
                    // Preview 不消耗 builder，未关闭作用域以占位节点呈现并自动回滚
                    var preview = builder.Preview();
                    var previewAscii = CsTrees.Display.Display.AsciiTree(preview);
                    AutoComboTreeViewModel.Instance.LatestTreeAscii = previewAscii;
                    logger.LogInformation("异常时的行为树预览：\n{Tree}", previewAscii);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("行为树预览失败：{Message}", ex.Message);
                }
            }

            throw;
        }
        finally
        {
            AutoComboTreeWindowService.Instance.Hide();
        }
    }

    /// <summary>
    /// 调用 LLM 构建兜底攻击行为树（根 Sequence 已预建，工具调用只含基础动作叶子）
    /// 调用方需容错：本方法异常时兜底树缺位，运行时降级为单个普攻叶子
    /// </summary>
    private static async Task<(AutoComboBuildFallbackBuilder Builder, string Ascii, List<AutoComboCacheStore.RecordedToolCall> Calls)> BuildFallbackTreeAsync(
        Avatar[] avatars, Blackboard blackboard, LlmConnection connection, AutoComboBuildConfig config, ILogger logger, CancellationToken ct)
    {
        var avatarNames = avatars.Select(a => a.Name).ToList();

        var builder = new AutoComboBuildFallbackBuilder(avatars).WithBlackboard(blackboard).PushComposite(children => new Sequence("兜底攻击序列", true, children));
        var tools = new AutoComboBuildFallbackTools(builder);

        var chatClient = CreateChatClient(connection, logger, tools, null, builder);

        var aiFunctions = tools.Tools
            // 禁止 LLM 调用 RunTree/ShowTreeStatus
            .Where(d => !new[] { nameof(AutoComboBuildTools.RunTree), nameof(AutoComboBuildTools.ShowTreeStatus) }.Contains(d.Method.Name))
            .Select(d => AIFunctionFactory.Create(d))
            .ToArray();

        var messages = new List<ChatMessage>
        {
            new(ChatRole.System, BuildSystemMessage(connection.Api, config, avatarNames, logger, isFallback: true)),
            new(ChatRole.User, $"请为当前队伍构建兜底攻击行为树"),
        };
        var options = new ChatOptions { Tools = aiFunctions };

        logger.LogInformation("开始调用 LLM 构建兜底行为树（模型：{Model}）", connection.Model);
        var response = await chatClient.GetResponseAsync(messages, options, ct);
        logger.LogInformation("兜底建树 LLM 返回：{Text}", response.Text);

        // 与主建树相同的配对校验：达到迭代上限时最后一轮调用不执行，以此显式报错
        var executedCallIds = response.Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet();
        if (response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .Any(c => !executedCallIds.Contains(c.CallId)))
        {
            throw new Exception($"兜底建树的工具调用循环达到上限（{MaxToolCallIterations} 轮）仍未完成，最后响应中还有未执行的工具调用");
        }

        var root = builder.Build();
        var ascii = CsTrees.Display.Display.AsciiTree(root);
        // 兜底树写入浮窗的兜底栏位（INPC 通知自动推送到 UI）
        AutoComboTreeViewModel.Instance.LatestFallbackTreeAscii = ascii;
        logger.LogInformation("生成的兜底行为树：\n{Tree}", ascii);

        return (builder, ascii, AutoComboCacheStore.ExtractExecutedCalls(response));
    }

    /// <summary>
    /// 系统消息：走发鱼站时发送渲染信封（提示词与工具由网关按清单重建），其余供应商发送内置/自定义提示词
    /// </summary>
    /// <summary>
    /// 校验响应中所有工具调用均有配对执行结果（捕获达轮次上限未执行的半成品退出路径）。
    /// </summary>
    private static void EnsureAllToolCallsPaired(ChatResponse response)
    {
        var executedCallIds = response.Messages.SelectMany(m => m.Contents)
            .OfType<FunctionResultContent>().Select(r => r.CallId).ToHashSet();
        if (response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()
            .Any(c => !executedCallIds.Contains(c.CallId)))
        {
            throw new Exception($"LLM 工具调用循环达到上限（{MaxToolCallIterations} 轮）仍未完成建树，最后响应中还有未执行的工具调用");
        }
    }

    private static string BuildSystemMessage(LlmApi api, AutoComboBuildConfig config, List<string> avatarNames, ILogger logger, bool isFallback)
    {
        if (api == LlmApi.FishRelief)
        {
            return FishReliefEnvelope.Build(
                isFallback ? FishReliefEnvelope.TaskFallback : FishReliefEnvelope.TaskMain,
                avatarNames);
        }

        return isFallback
            ? AutoComboBuildPrompts.BuildFallback(avatarNames, config, logger)
            : AutoComboBuildPrompts.BuildMain(avatarNames, config, logger);
    }

    /// <summary>
    /// 根据连接配置创建带工具调用循环的 IChatClient
    /// </summary>
    private static IChatClient CreateChatClient(LlmConnection connection, ILogger logger, IBuildToolsState buildTools, AutoComboBuildBuilder? mainBuilder, AutoComboBuildFallbackBuilder? fallbackBuilder = null)
    {
        // 地址和密钥的检查在连接中进行，见 LlmConnection.ResolveEndpoint
        var client = connection.CreateClient();

        // CsTrees.MEAI 自带 tree 字段裁剪装饰：每次请求前移除历史中旧的树预览（只保留最后一个），降低多轮 token 消耗
        client = new CompactResultChatClient(client);

        // 对话记录装饰：逐轮记录发给 LLM 与 LLM 发出的内容（回退解析前的原始响应，含藏在 reasoning/文本里的 XML 原文），便于观察 FunctionInvokingChatClient 的中间多轮过程
        client = new ConversationLoggingChatClient(client, logger);

        // XML 工具调用回退解析装饰：解析模型塞进 reasoning/文本里的 XML tool_calls 并注入单独的 tool_calls 字段；
        // 放在记录层外层，回退解析告警会先于"LLM 发出"日志打印
        client = new XmlToolCallFallbackParseChatClient(client, logger);

        // CsTrees.MEAI 自带工具屏蔽装饰：builder 尚在初始检查点（空树）时屏蔽 ResetTree/Undo，避免模型在没有任何上下文时误用
        client = new ResetTreeGuardChatClient(client, buildTools);

        // 中途行为树 preview 刷新装饰：每轮请求入口把当前 builder 预览写入 AutoComboRuntime 供 UI 浮窗展示
        client = new TreePreviewRefreshChatClient(client, logger, buildTools, mainBuilder, fallbackBuilder);

        // 外层装饰：自动执行 LLM 的工具调用并把结果回传，循环直至 LLM 输出最终回复
        client = new FunctionInvokingChatClient(client)
        {
            MaximumIterationsPerRequest = MaxToolCallIterations,
            IncludeDetailedErrors = true
        };

        // 截断检查装饰：LLM 因上下文耗尽或达到 max_tokens 被截断时（finish_reason=length）显式报错
        return new LengthCutoffCheckChatClient(client, logger);
    }
}
