using System;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoCombo.ComboBuild;
using BetterGenshinImpact.GameTask.SmartTask;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GameTask.SoloTask.Execution;
using BetterGenshinImpact.Service.Interface;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>
/// AgentGI 控制台页面视图模型：提供自然语言目标下发、常用智能任务快捷启动、
/// 实时决策与工具轨迹流、人工接管（HITL）交互面板以及统一 LLM 与侧边栏精简模式设置。
/// </summary>
public partial class AgentConsolePageViewModel : ObservableObject, IViewModel, IDisposable
{
    private readonly IConfigService _configService;
    private readonly SoloTaskExecutionService _soloTaskExecution;
    private readonly SmartHumanTakeoverHub _hub;
    private readonly ILogger<AgentConsolePageViewModel> _logger;
    private Guid? _activeRunId;
    private bool _disposed;

    /// <summary>
    /// 全局配置根（直接绑定 SmartTaskConfig 与 CommonConfig.ShowLegacyMenus）。
    /// </summary>
    public AllConfig Config { get; }

    /// <summary>
    /// 可选 LLM 服务商下拉项。
    /// </summary>
    public string[] ProviderOptions { get; } =
    [
        "",
        AutoComboLlmProvider.OpenAiCompatible,
        AutoComboLlmProvider.Anthropic
    ];

    /// <summary>
    /// 实时 Agent 轨迹日志条目。
    /// </summary>
    public ObservableCollection<string> TraceLogs { get; } = [];

    /// <summary>
    /// 用户输入的自然语言任务目标。
    /// </summary>
    [ObservableProperty]
    private string _goalText = string.Empty;

    /// <summary>
    /// 控制台顶部状态摘要。
    /// </summary>
    [ObservableProperty]
    private string _statusText = "就绪：输入自然语言目标或点击下方快捷智能任务即可启动。";

    /// <summary>
    /// 当前是否有 Agent 或独立任务正在运行。
    /// </summary>
    [ObservableProperty]
    private bool _isBusy;

    /// <summary>
    /// 当前是否处于等待人工接管状态。
    /// </summary>
    [ObservableProperty]
    private bool _hasPendingTakeover;

    /// <summary>
    /// 人工接管横幅提示正文。
    /// </summary>
    [ObservableProperty]
    private string _takeoverBannerText = string.Empty;

    /// <summary>
    /// 创建 AgentGI 控制台视图模型。
    /// </summary>
    public AgentConsolePageViewModel(
        IConfigService configService,
        SoloTaskExecutionService soloTaskExecution,
        SmartHumanTakeoverHub hub,
        ILogger<AgentConsolePageViewModel> logger)
    {
        _configService = configService;
        _soloTaskExecution = soloTaskExecution;
        _hub = hub;
        _logger = logger;
        Config = _configService.Get();

        foreach (var evt in _hub.GetRecentEvents())
        {
            TraceLogs.Add(FormatTrace(evt));
        }

        UpdateTakeoverState(_hub.CurrentCheckpoint);
        _hub.TraceReceived += OnTraceReceived;
        _hub.CheckpointChanged += OnCheckpointChanged;
        _hub.RunningStateChanged += OnRunningStateChanged;
        _soloTaskExecution.StatusChanged += OnSoloTaskStatusChanged;
    }

    /// <summary>
    /// 下发自由自然语言任务给通用 Agent 运行时。
    /// </summary>
    [RelayCommand]
    private async Task RunUniversalGoalAsync()
    {
        var goal = GoalText?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(goal))
        {
            StatusText = "请先输入你想让 AgentGI 执行的自然语言目标。";
            return;
        }

        var param = new SmartUniversalAgentParam
        {
            Goal = goal,
            MaxSteps = 60,
            MaxMinutes = Math.Clamp(Config.SmartTaskConfig.MaxMinutes, 5, 180)
        };
        var parameters = JObject.Parse(SoloTaskJson.Serialize(param, typeof(SmartUniversalAgentParam)));
        await StartSoloTaskAsync(SmartUniversalAgentTask.TaskId, $"通用目标：{goal}", parameters);
    }

    /// <summary>
    /// 一键启动智能每日委托。
    /// </summary>
    [RelayCommand]
    private Task QuickRunDailyCommissionAsync() =>
        StartSoloTaskAsync(SmartDailyCommissionTask.TaskId, "智能每日委托", null);

    /// <summary>
    /// 一键启动智能酒馆挑战。
    /// </summary>
    [RelayCommand]
    private Task QuickRunTavernChallengeAsync() =>
        StartSoloTaskAsync(SmartTavernChallengeTask.TaskId, "智能酒馆挑战", null);

    /// <summary>
    /// 一键启动智能七日历练。
    /// </summary>
    [RelayCommand]
    private Task QuickRunWeeklyGuestAsync() =>
        StartSoloTaskAsync(SmartWeeklyGuestTask.TaskId, "智能七日历练", null);

    /// <summary>
    /// 停止当前运行中的智能任务。
    /// </summary>
    [RelayCommand]
    private async Task StopCurrentTaskAsync()
    {
        var snapshot = _soloTaskExecution.GetStatus();
        var runId = snapshot.RunId ?? _activeRunId;
        if (runId == null || runId == Guid.Empty)
        {
            StatusText = "当前没有正在运行的任务。";
            return;
        }

        _hub.ResolveTakeover(SmartTakeoverResolution.Abort);
        var resp = await _soloTaskExecution.StopAsync(new SoloTaskStopRequest { RunId = runId.Value });
        StatusText = resp.Accepted ? "已发送停止信号。" : $"停止失败：{resp.ErrorMessage}";
    }

    /// <summary>
    /// 人工接管完成后继续运行。
    /// </summary>
    [RelayCommand]
    private void ResumeTakeover()
    {
        if (_hub.ResolveTakeover(SmartTakeoverResolution.Resume))
        {
            StatusText = "已通知 Agent 重新截图并继续执行。";
        }
    }

    /// <summary>
    /// 跳过当前卡滞步骤并继续规划。
    /// </summary>
    [RelayCommand]
    private void SkipTakeover()
    {
        if (_hub.ResolveTakeover(SmartTakeoverResolution.SkipStep))
        {
            StatusText = "已跳过当前步骤，等待 Agent 重新规划。";
        }
    }

    /// <summary>
    /// 在人工接管横幅直接终止当前任务。
    /// </summary>
    [RelayCommand]
    private void AbortTakeover()
    {
        if (_hub.ResolveTakeover(SmartTakeoverResolution.Abort))
        {
            StatusText = "已终止本次 Agent 运行。";
        }
    }

    /// <summary>
    /// 清空实时轨迹日志显示。
    /// </summary>
    [RelayCommand]
    private void ClearLogs()
    {
        _hub.ClearTraces();
        TraceLogs.Clear();
    }

    /// <summary>
    /// 立即持久化当前统一 LLM 与界面设置。
    /// </summary>
    [RelayCommand]
    private void SaveConfig()
    {
        _configService.Save();
        var err = SmartLlmClient.ValidateConfiguration(Config, null);
        StatusText = err == null
            ? "配置已保存，LLM 配置校验通过。"
            : $"配置已保存，但 LLM 尚不可用：{err}";
    }

    private async Task StartSoloTaskAsync(string taskId, string label, JObject? parameters)
    {
        _configService.Save();
        var configError = SmartLlmClient.ValidateConfiguration(Config, null);
        if (configError != null)
        {
            StatusText = $"无法启动：{configError}";
            return;
        }

        var runId = Guid.NewGuid();
        var resp = await _soloTaskExecution.StartAsync(new SoloTaskStartRequest
        {
            RunId = runId,
            TaskId = taskId,
            Parameters = parameters
        });

        if (resp.Accepted)
        {
            _activeRunId = runId;
            IsBusy = true;
            StatusText = $"已启动：{label}";
            _logger.LogInformation("AgentGI 控制台启动任务：{TaskId} ({Label})", taskId, label);
        }
        else
        {
            StatusText = $"启动被拒绝：{resp.ErrorMessage}";
        }
    }

    private void OnTraceReceived(object? sender, SmartAgentTraceEvent evt)
    {
        RunOnUiThread(() =>
        {
            TraceLogs.Add(FormatTrace(evt));
            if (TraceLogs.Count > 300)
            {
                TraceLogs.RemoveAt(0);
            }
        });
    }

    private void OnCheckpointChanged(object? sender, SmartTakeoverCheckpoint? checkpoint)
    {
        RunOnUiThread(() => UpdateTakeoverState(checkpoint));
    }

    private void OnRunningStateChanged(object? sender, bool running)
    {
        RunOnUiThread(() =>
        {
            IsBusy = running || _soloTaskExecution.GetStatus().State != SoloTaskRunState.Idle;
            if (!running)
            {
                StatusText = "本次 Agent 运行已结束。";
            }
        });
    }

    private void OnSoloTaskStatusChanged(object? sender, SoloTaskStatusChangedEventArgs e)
    {
        RunOnUiThread(() =>
        {
            var running = e.Status.State != SoloTaskRunState.Idle;
            IsBusy = running || _hub.IsRunning;
            if (!running)
            {
                _activeRunId = null;
            }
        });
    }

    private void UpdateTakeoverState(SmartTakeoverCheckpoint? checkpoint)
    {
        if (checkpoint == null)
        {
            HasPendingTakeover = false;
            TakeoverBannerText = string.Empty;
        }
        else
        {
            HasPendingTakeover = true;
            TakeoverBannerText = $"[步骤 {checkpoint.Step} · {checkpoint.Reason}] {checkpoint.Message}";
            StatusText = "等待人工接管中…";
        }
    }

    private static string FormatTrace(SmartAgentTraceEvent evt)
    {
        var stepTag = evt.Step > 0 ? $"#{evt.Step:00} " : string.Empty;
        return $"[{evt.Timestamp:HH:mm:ss}] [{evt.Level}] {stepTag}{evt.Summary}";
    }

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _ = dispatcher.BeginInvoke(action);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _hub.TraceReceived -= OnTraceReceived;
        _hub.CheckpointChanged -= OnCheckpointChanged;
        _hub.RunningStateChanged -= OnRunningStateChanged;
        _soloTaskExecution.StatusChanged -= OnSoloTaskStatusChanged;
    }
}
