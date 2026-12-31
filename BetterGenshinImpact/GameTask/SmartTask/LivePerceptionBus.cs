using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.MapMask;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GuideRoute.Pointer;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.SmartTask;

/// <summary>
/// 后台常驻感知总线发布的不可变实时世界状态快照（“眼睛”的实时输出）。
/// 动作层（“手”）可直接以零阻塞、零耗时方式读取该快照，实现边看（视觉/OCR/地图定位）边动（走路/转向/战斗）。
/// </summary>
public sealed record LiveWorldState(
    SmartUiState UiState,
    bool InteractionPromptVisible,
    double? MarkerCenterX,
    int FrameWidth,
    TrackerObservation? Tracker,
    MapCoordinate? PlayerPosition,
    DateTimeOffset VisionUpdatedUtc,
    DateTimeOffset OcrUpdatedUtc,
    long FrameSequence,
    MotionStatus Motion = MotionStatus.Normal,
    bool WaterAhead = false,
    bool VoidAhead = false,
    double? MarkerCenterY = null,
    bool EnemyVisible = false,
    float? CameraAngle = null,
    DateTimeOffset? PlayerPositionUpdatedUtc = null,
    bool FogBlocked = false)
{
    public static LiveWorldState Empty { get; } = new(
        SmartUiState.Unknown,
        false,
        null,
        0,
        null,
        null,
        DateTimeOffset.MinValue,
        DateTimeOffset.MinValue,
        0);

    public bool IsPlayerPositionFresh(TimeSpan maxAge, DateTimeOffset? nowUtc = null)
    {
        if (PlayerPosition == null || PlayerPositionUpdatedUtc is not { } updated || updated == DateTimeOffset.MinValue)
        {
            return false;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        return (now - updated) <= maxAge;
    }

    public bool IsVisionFresh(TimeSpan maxAge, DateTimeOffset? nowUtc = null)
    {
        if (VisionUpdatedUtc == DateTimeOffset.MinValue)
        {
            return false;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        return (now - VisionUpdatedUtc) <= maxAge;
    }

    public bool IsOcrFresh(TimeSpan maxAge, DateTimeOffset? nowUtc = null)
    {
        if (OcrUpdatedUtc == DateTimeOffset.MinValue)
        {
            return false;
        }

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        return (now - OcrUpdatedUtc) <= maxAge;
    }
}

/// <summary>
/// 异步后台感知总线（System 1“眼睛”）：
/// - 视觉快环（~10 Hz）：持续检测界面状态、F 交互提示与紫色追踪标记位置，永不阻塞键盘鼠标操作；
/// - 异步 OCR & 小地图定位环（~2.8 Hz）：仅在主界面后台执行追踪器 OCR 与提瓦特坐标定位，
///   将结果原子合并到共享 <see cref="LiveWorldState"/>，彻底消除“要么 OCR 要么走路”的串行卡顿。
/// </summary>
public sealed class LivePerceptionBus : IAsyncDisposable, IDisposable
{
    private const int VisionLoopIntervalMs = 90;
    private const int OcrLoopIntervalMs = 350;
    private const int ErrorBackoffMs = 250;

    private readonly GameRuntime? _runtime;
    private readonly AllConfig? _config;
    private readonly SmartSkillSession _session;
    private readonly ILogger? _logger;
    private readonly TrackerReader _tracker = new();
    private readonly object _mergeLock = new();
    private readonly CameraAngleFilter _cameraAngleFilter = new();
    private readonly MiniMapSceneLocator _sceneLocator = new();
    private readonly NavigationInstance _navigation = new();
    private int _fogEnterStreak;
    private int _fogExitStreak;
    private bool _isFogMinimap;
    private bool _wasFogSuppressed;
    private CameraAngleReader? _cameraAngleReader;
    private volatile bool _stopping;
    private int _visionUnknownStreak;

    private CancellationTokenSource? _cts;
    private Task? _visionTask;
    private Task? _ocrTask;
    private LiveWorldState _latest = LiveWorldState.Empty;
    private long _frameSeq;
    private int _disposed;
    private int _visionTick;
    private int _waterStreak;
    private int _voidStreak;
    private int _enemyStreak;

    public LivePerceptionBus(
        GameRuntime runtime,
        AllConfig config,
        SmartSkillSession session,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(session);
        _runtime = runtime;
        _config = config;
        _session = session;
        _logger = logger;
        _cameraAngleReader = new CameraAngleReader();
    }

    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private int _nonMainUiConsecutiveCount;
    private int _consecutiveEmptyOcrReads;

    /// <summary>
    /// 仅供单元测试使用：不启动后台截屏线程，仅验证原子快照发布与过期判断逻辑。
    /// </summary>
    internal LivePerceptionBus(SmartSkillSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _session = session;
    }

    /// <summary>
    /// 当前最新实时世界状态快照（无锁原子读取）。
    /// </summary>
    public LiveWorldState Latest => Volatile.Read(ref _latest);

    /// <summary>
    /// 启动后台视觉快环与异步 OCR/小地图定位环。
    /// </summary>
    public void Start(CancellationToken externalCt)
    {
        if (_cts != null || _runtime == null || _config == null)
        {
            return;
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var token = _cts.Token;
        _visionTask = Task.Run(() => RunVisionLoopAsync(token), token);
        _ocrTask = Task.Run(() => RunOcrAndMapLoopAsync(token), token);
        _logger?.LogInformation("智能委托：后台实时感知总线（眼睛）已启动（视觉 ~10Hz + 异步 OCR/地图定位 ~2.8Hz）");
    }

    /// <summary>
    /// 仅在截屏门锁内执行截图，取得独立 <see cref="ImageRegion"/> 后立即释放锁，
    /// 让视觉快环与 OCR/小地图定位在锁外并行计算，避免慢 OCR 饿死 10Hz 安全门反射。
    /// </summary>
    /// <param name="runtime">游戏运行环境。</param>
    /// <param name="waitTimeoutMs">等待截屏门锁的最长时间（毫秒）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>成功截取时返回独立图像区域（调用方负责释放）；等待超时返回 null。</returns>
    private async Task<ImageRegion?> TryCaptureAsync(GameRuntime runtime, int waitTimeoutMs, CancellationToken ct)
    {
        if (!await _captureGate.WaitAsync(waitTimeoutMs, ct).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            return runtime.CaptureToRectArea();
        }
        finally
        {
            _captureGate.Release();
        }
    }

    private async Task RunVisionLoopAsync(CancellationToken ct)
    {
        var runtime = _runtime!;
        try
        {
            while (!ct.IsCancellationRequested && !_stopping)
            {
                try
                {
                    using var ra = await TryCaptureAsync(runtime, 50, ct).ConfigureAwait(false);
                    if (ra != null)
                    {
                        var frameTime = DateTimeOffset.UtcNow; // 截屏时刻打时间戳，避免低估帧龄
                        var uiState = GameObserver.DetectUiState(ra);
                        var hasF = false;
                        double? markerX = null;
                        double? markerY = null;
                        var motion = MotionStatus.Normal;
                        var water = false;
                        var voidAhead = false;
                        var enemy = false;
                        float? cameraAngle = null;
                        var width = ra.Width;

                        if (uiState == SmartUiState.MainUi)
                        {
                            _visionUnknownStreak = 0;
                            hasF = Bv.FindF(ra);
                            var center = QuestMarkerDetector.FindPixelCenter(ra, ignoreCharacterBodyMask: false, mode: _session.MarkerMode);
                            markerX = center?.X;
                            markerY = center?.Y;
                            // 读取小地图镜头朝向（向右为 0°、顺时针为正，约 1.5ms/帧），供无紫标时罗盘精准转向
                            if (_cameraAngleReader != null)
                            {
                                using var miniView = _cameraAngleReader.Read(ra.SrcMat);
                                if (miniView != null)
                                {
                                    cameraAngle = _cameraAngleFilter.Update(miniView.Angle, miniView.Confidence, Environment.TickCount64);
                                }
                            }
                            // 眼睛直接产出运动状态与前方水/悬崖，供手的安全门 10Hz 反射，避免手重复截屏
                            motion = Bv.GetMotionStatus(ra);
                            var (wRaw, vRaw) = Skills.LocomotionSafetyGate.ProbeForward(ra.SrcMat);
                            _waterStreak = wRaw ? _waterStreak + 1 : 0;
                            _voidStreak = vRaw ? _voidStreak + 1 : 0;
                            water = _waterStreak >= 2;   // 连续 2 帧确认，抑制单帧误报
                            voidAhead = _voidStreak >= 2;
                            // 敌人血条低频（~3Hz）+尺寸过滤+连续确认，只读不污染传奇血条计数
                            if (_visionTick % 3 == 0)
                            {
                                var bars = AutoFight.Model.AvatarRecognition.FindBloodBars(runtime, ra, updateLegendaryTracker: false);
                                var raw = bars.Any(b => b.x > (int)(200 * runtime.SystemInfo.AssetScale)
                                    && b.width >= 15 && b.width <= 250 && b.height >= 3 && b.height <= 40);
                                _enemyStreak = raw ? _enemyStreak + 1 : 0;
                            }
                            enemy = _enemyStreak >= 2;
                        }
                        else
                        {
                            // 与 PublishVisionUpdate 同步：连续 3 帧 Unknown 或明确离开主界面时统一清零消抖计数并重置镜头朝向
                            _visionUnknownStreak = uiState == SmartUiState.Unknown ? _visionUnknownStreak + 1 : 3;
                            if (_visionUnknownStreak >= 3)
                            {
                                _waterStreak = 0;
                                _voidStreak = 0;
                                _enemyStreak = 0;
                                _cameraAngleFilter.Reset();
                            }
                        }

                        _visionTick++;
                        PublishVisionUpdate(uiState, hasF, markerX, width, frameTime, motion, water, voidAhead, markerY, enemy, cameraAngle);
                    }

                    await Task.Delay(VisionLoopIntervalMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (NormalEndException)
                {
                    break;
                }
                catch (Exception e)
                {
                    _logger?.LogDebug(e, "实时感知总线：视觉快环单帧异常，稍后重试");
                    try { await Task.Delay(ErrorBackoffMs, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }
        finally
        {
            // 单线程使用方负责释放，杜绝 DisposeAsync 超时时与 Read 并发释放原生缓冲
            Interlocked.Exchange(ref _cameraAngleReader, null)?.Dispose();
        }
    }

    private async Task RunOcrAndMapLoopAsync(CancellationToken ct)
    {
        var runtime = _runtime!;
        var config = _config!;
        while (!ct.IsCancellationRequested && !_stopping)
        {
            try
            {
                // 仅在视觉快环确认处于主界面（或尚未初始化）时才执行 OCR 与小地图定位，避免在地图/对话/菜单页空耗 CPU
                var snap = Latest;
                if (snap.UiState is not (SmartUiState.MainUi or SmartUiState.Unknown))
                {
                    await Task.Delay(OcrLoopIntervalMs, ct).ConfigureAwait(false);
                    continue;
                }

                using var ra = await TryCaptureAsync(runtime, 120, ct).ConfigureAwait(false);
                var frameTime = DateTimeOffset.UtcNow;
                if (ra != null && GameObserver.IsPlayableMainUi(ra))
                {
                    var trackerObs = _tracker.Read(ra, _session.MarkerMode, modalChecked: true);
                    var rawDark = GameObserver.IsDarkFeaturelessMiniMap(ra);
                    if (rawDark)
                    {
                        _fogEnterStreak++;
                        _fogExitStreak = 0;
                    }
                    else
                    {
                        _fogExitStreak++;
                        _fogEnterStreak = 0;
                    }

                    if (_isFogMinimap && _fogExitStreak >= 3)
                    {
                        _isFogMinimap = false;
                    }
                    else if (!_isFogMinimap && _fogEnterStreak >= 2)
                    {
                        _isFogMinimap = true;
                    }

                    var fogBlocked = _isFogMinimap || rawDark;
                    MapCoordinate? playerCoord = null;
                    if (fogBlocked)
                    {
                        _session.LastPlayerPosition = null;
                        _session.LastPlayerPositionUpdatedUtc = null;
                        _session.PendingJumpPosition = null;
                        ResetPlayerPosition();
                        if (!_wasFogSuppressed)
                        {
                            _sceneLocator.Reset();
                            _navigation.Reset();
                        }
                    }
                    else
                    {
                        playerCoord = GameObserver.TryLocatePlayer(ra, config, _sceneLocator, _navigation, out var singleFrameFog);
                        if (singleFrameFog)
                        {
                            fogBlocked = true;
                            _session.LastPlayerPosition = null;
                            _session.LastPlayerPositionUpdatedUtc = null;
                            _session.PendingJumpPosition = null;
                            ResetPlayerPosition();
                        }
                        else if (playerCoord != null)
                        {
                            playerCoord = GameObserver.AcceptOrRejectPlayerPosition(_session, playerCoord, frameTime);
                        }
                    }

                    _wasFogSuppressed = fogBlocked;
                    PublishOcrUpdate(trackerObs, playerCoord, frameTime, ocrReadAttempted: true, fogBlocked: fogBlocked);
                }

                await Task.Delay(OcrLoopIntervalMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (NormalEndException)
            {
                break;
            }
            catch (Exception e)
            {
                _logger?.LogDebug(e, "实时感知总线：异步 OCR/定位环异常，稍后重试");
                try { await Task.Delay(ErrorBackoffMs, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    /// <summary>
    /// 原子合并视觉快环更新：单帧 Unknown 波动（如技能特效遮挡派蒙）保留最新 OCR 追踪，
    /// 明确离开主界面或连续 3 帧 Unknown 时同步清空 Tracker 与 OcrUpdatedUtc，杜绝“新鲜的 null”。
    /// </summary>
    internal void PublishVisionUpdate(
        SmartUiState uiState,
        bool interactionPromptVisible,
        double? markerCenterX,
        int frameWidth,
        DateTimeOffset nowUtc,
        MotionStatus motion = MotionStatus.Normal,
        bool waterAhead = false,
        bool voidAhead = false,
        double? markerCenterY = null,
        bool enemyVisible = false,
        float? cameraAngle = null)
    {
        lock (_mergeLock)
        {
            var prev = _latest;
            var seq = Interlocked.Increment(ref _frameSeq);
            var isMainUi = uiState == SmartUiState.MainUi;
            bool shouldClearOcr;
            if (isMainUi)
            {
                _nonMainUiConsecutiveCount = 0;
                shouldClearOcr = false;
            }
            else if (uiState == SmartUiState.Unknown)
            {
                _nonMainUiConsecutiveCount++;
                shouldClearOcr = _nonMainUiConsecutiveCount >= 3;
            }
            else
            {
                _nonMainUiConsecutiveCount = 3;
                shouldClearOcr = true;
            }

            if (shouldClearOcr)
            {
                _consecutiveEmptyOcrReads = 0;
                _tracker.ResetMarkerDistanceCache();
            }

            var next = prev with
            {
                UiState = uiState,
                InteractionPromptVisible = isMainUi && interactionPromptVisible,
                MarkerCenterX = isMainUi ? markerCenterX : null,
                MarkerCenterY = isMainUi ? markerCenterY : null,
                // 单帧 Unknown（特效遮派蒙）保留前值安全字段，避免滑翔/临崖瞬间安全门放行；明确离开主界面才清空
                Motion = isMainUi ? motion : (shouldClearOcr ? MotionStatus.Normal : prev.Motion),
                WaterAhead = isMainUi ? waterAhead : (!shouldClearOcr && prev.WaterAhead),
                VoidAhead = isMainUi ? voidAhead : (!shouldClearOcr && prev.VoidAhead),
                EnemyVisible = isMainUi ? enemyVisible : (!shouldClearOcr && prev.EnemyVisible),
                CameraAngle = isMainUi ? cameraAngle : (shouldClearOcr ? null : prev.CameraAngle),
                FrameWidth = frameWidth > 0 ? frameWidth : prev.FrameWidth,
                Tracker = shouldClearOcr ? null : prev.Tracker,
                OcrUpdatedUtc = shouldClearOcr ? DateTimeOffset.MinValue : prev.OcrUpdatedUtc,
                VisionUpdatedUtc = nowUtc,
                FrameSequence = seq
            };
            Volatile.Write(ref _latest, next);
        }
    }

    /// <summary>
    /// 原子合并异步 OCR 与小地图坐标更新（若玩家定位单帧失败则保留上次有效坐标）。
    /// 当在可操作主界面连续 2 次执行 OCR 均未读到追踪目标时，显式清空陈旧 <see cref="LiveWorldState.Tracker"/>，
    /// 兼顾单帧漏读防抖与追踪清除后的及时感知。
    /// </summary>
    internal void PublishOcrUpdate(
        TrackerObservation? tracker,
        MapCoordinate? playerPosition,
        DateTimeOffset nowUtc,
        bool ocrReadAttempted = false,
        bool fogBlocked = false)
    {
        lock (_mergeLock)
        {
            var prev = _latest;
            if (prev.UiState is not (SmartUiState.MainUi or SmartUiState.Unknown))
            {
                _consecutiveEmptyOcrReads = 0;
                return;
            }

            TrackerObservation? nextTracker;
            DateTimeOffset nextOcrUtc;
            if (tracker != null)
            {
                _consecutiveEmptyOcrReads = 0;
                nextTracker = tracker;
                nextOcrUtc = nowUtc;
            }
            else if (ocrReadAttempted && prev.UiState == SmartUiState.MainUi)
            {
                _consecutiveEmptyOcrReads++;
                if (_consecutiveEmptyOcrReads >= 2)
                {
                    nextTracker = null;
                    nextOcrUtc = nowUtc;
                }
                else
                {
                    nextTracker = prev.Tracker;
                    nextOcrUtc = prev.OcrUpdatedUtc;
                }
            }
            else
            {
                nextTracker = prev.Tracker;
                nextOcrUtc = prev.OcrUpdatedUtc;
            }

            var next = prev with
            {
                Tracker = nextTracker,
                PlayerPosition = fogBlocked ? null : (playerPosition ?? prev.PlayerPosition),
                PlayerPositionUpdatedUtc = fogBlocked ? null : (playerPosition != null ? nowUtc : prev.PlayerPositionUpdatedUtc),
                OcrUpdatedUtc = nextOcrUtc,
                FogBlocked = fogBlocked
            };
            Volatile.Write(ref _latest, next);
        }
    }

    /// <summary>
    /// 传送前后主动清空缓存的玩家坐标及其时间戳，避免进入黑雾区定位失败时误读旧地图坐标。
    /// </summary>
    public void ResetPlayerPosition()
    {
        lock (_mergeLock)
        {
            var next = _latest with
            {
                PlayerPosition = null,
                PlayerPositionUpdatedUtc = null
            };
            Volatile.Write(ref _latest, next);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stopping = true;
        if (_cts != null)
        {
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        }

        try
        {
            var tasks = new[] { _visionTask, _ocrTask };
            foreach (var t in tasks)
            {
                if (t != null)
                {
                    try { await t.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
                }
            }
        }
        finally
        {
            ReleaseResourcesWhenStopped();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stopping = true;
        try { _cts?.Cancel(); } catch { }
        try { _visionTask?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        try { _ocrTask?.Wait(TimeSpan.FromMilliseconds(500)); } catch { }
        ReleaseResourcesWhenStopped();
    }

    /// <summary>
    /// 在两个后台循环彻底退出后释放原生缓冲、CTS 与截屏门锁；若当前仍未退出，则挂接完成延续延后回收避免泄漏或并发释放。
    /// </summary>
    private void ReleaseResourcesWhenStopped()
    {
        var pending = new[] { _visionTask, _ocrTask }
            .Where(t => t != null && !t.IsCompleted)
            .Cast<Task>()
            .ToArray();

        if (pending.Length == 0)
        {
            DisposeNativeResources();
            return;
        }

        _logger?.LogWarning("实时感知总线：释放等待超时，尚有 {Count} 个后台环未退出，将在退出后自动回收 CTS 与门锁", pending.Length);
        _ = Task.WhenAll(pending).ContinueWith(_ => DisposeNativeResources(), TaskScheduler.Default);
    }

    private void DisposeNativeResources()
    {
        Interlocked.Exchange(ref _cameraAngleReader, null)?.Dispose();
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        try { _captureGate.Dispose(); } catch { }
    }
}
