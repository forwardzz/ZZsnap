using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using ZZsnap.Models;

namespace ZZsnap.Services;

/// <summary>可注入的区域像素采集接口，默认实现包装 <see cref="IScreenCaptureService"/>。</summary>
public interface IRegionFrameCapture
{
    CapturedFramePixels CaptureRegion(PhysicalRect virtualRegion);
}

/// <summary>可注入的滚轮/光标控制接口，默认实现使用 Win32 SetCursorPos / GetCursorPos / SendInput。</summary>
public interface IScrollWheelInjector
{
    void MoveCursorTo(int virtualPhysX, int virtualPhysY);
    void SendVerticalWheel(int wheelDelta);
    (int X, int Y) GetCursorPosition();
}

/// <summary>默认区域采集实现：把调用委托给屏幕捕获服务的精确区域 DIB 抓取。</summary>
public sealed class ScreenCaptureRegionFrameCapture : IRegionFrameCapture
{
    private readonly IScreenCaptureService _captureService;

    public ScreenCaptureRegionFrameCapture(IScreenCaptureService captureService)
    {
        ArgumentNullException.ThrowIfNull(captureService);
        _captureService = captureService;
    }

    public CapturedFramePixels CaptureRegion(PhysicalRect virtualRegion) =>
        _captureService.CaptureRegionPixels(virtualRegion);
}

/// <summary>默认滚轮注入实现：Win32 SendInput(MOUSEEVENTF_WHEEL) 与 SetCursorPos/GetCursorPos。</summary>
public sealed class Win32ScrollWheelInjector : IScrollWheelInjector
{
    public void MoveCursorTo(int virtualPhysX, int virtualPhysY)
    {
        if (!NativeScrollMethods.SetCursorPos(virtualPhysX, virtualPhysY))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "移动光标到选区中心失败（SetCursorPos 失败）。");
    }

    public void SendVerticalWheel(int wheelDelta)
    {
        var input = new NativeScrollMethods.INPUT
        {
            Type = NativeScrollMethods.INPUT_MOUSE,
            Union = new NativeScrollMethods.InputUnion
            {
                Mouse = new NativeScrollMethods.MOUSEINPUT
                {
                    Dx = 0,
                    Dy = 0,
                    MouseData = unchecked((uint)wheelDelta),
                    Flags = NativeScrollMethods.MOUSEEVENTF_WHEEL,
                    Time = 0,
                    ExtraInfo = IntPtr.Zero
                }
            }
        };

        uint sent = NativeScrollMethods.SendInput(
            1, new[] { input }, Marshal.SizeOf<NativeScrollMethods.INPUT>());
        if (sent != 1)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "发送垂直滚轮输入失败（SendInput 失败）。");
    }

    public (int X, int Y) GetCursorPosition()
    {
        if (!NativeScrollMethods.GetCursorPos(out NativeScrollMethods.POINT point))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "读取当前光标位置失败（GetCursorPos 失败）。");
        return (point.X, point.Y);
    }

    private static class NativeScrollMethods
    {
        internal const uint INPUT_MOUSE = 0;
        internal const uint MOUSEEVENTF_WHEEL = 0x0800;

        [StructLayout(LayoutKind.Sequential)]
        internal struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct InputUnion
        {
            [FieldOffset(0)]
            public MOUSEINPUT Mouse;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT
        {
            public uint Type;
            public InputUnion Union;
        }

        [DllImport("user32.dll", EntryPoint = "SetCursorPos", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll", EntryPoint = "GetCursorPos", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll", EntryPoint = "SendInput", SetLastError = true)]
        internal static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);
    }
}

/// <summary>
/// 滚动长截图采集驱动：协调区域抓帧、合成滚轮注入、固定栏感知拼接与状态广播。
/// 自动模式逐帧发送滚轮并在每次发送前校验光标仍在选区内；手动模式不发任何输入，仅静默监测画面变化。
/// 所有后台循环可用 <see cref="Dispose"/> 取消，取消/释放后不再广播事件。
/// </summary>
public sealed class ScrollCaptureDriver : IDisposable
{
    private const int MouseLeaveTolerancePx = 40;
    private const int ManualPollIntervalMs = 180;
    private const int WheelDeltaPerNotch = 120;
    private const int DisposeWaitTimeoutMs = 1500;
    private const int ConsecutiveNoMatchPauseThreshold = 5;
    private const int StartupUnchangedThresholdMultiplier = 3;
    private const int MinStartupUnchangedThreshold = 10;
    private const int LowTextureUnchangedThresholdMultiplier = 4;
    private const int MinLowTextureUnchangedThreshold = 12;

    private const string AutoStartedText = "已捕获首帧，开始自动滚动";
    private const string ManualStartedText = "已进入手动监控，请滚动页面或按 PageDown";
    private const string ManualSwitchedText = "已切换为手动监控，已暂停自动滚动，请滚动页面或按 PageDown";
    private const string MouseLeftMessage = "检测到鼠标移出选区，已暂停，可手动滚动或点继续";
    private const string PausedText = "已暂停滚动采集，可手动滚动或点继续";
    private const string ResumedText = "继续自动滚动";
    private const string ResumedManualText = "继续手动监控，请滚动页面或按 PageDown";
    private const string NoMatchPausedText = "连续 5 帧未找到稳定重叠区域，已暂停滚动采集，请确认页面内容后继续";
    private const string CompletedText = "滚动截图已完成";
    private const string CancelledText = "已取消滚动截图";
    private const string UnchangedCompletedText = "滚动截图已完成：画面连续未变化，已触底";
    private const string MaxHeightCompletedText = "滚动截图已完成：已达到最大高度限制";
    private const string MaxFramesCompletedText = "滚动截图已完成：已达到最大帧数限制";

    private readonly object _gate = new();
    private readonly IRegionFrameCapture _regionCapture;
    private readonly IScrollWheelInjector _wheelInjector;

    private VerticalImageStitcher? _stitcher;
    private ScrollCaptureOptions? _options;
    private PhysicalRect _bounds;
    private StitchFrameResult? _lastResult;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private ScrollCaptureState _state = ScrollCaptureState.Idle;
    private int _generation;
    private int _capturedFrameCount;
    private int _unchangedStreak;
    private int _noMatchStreak;
    private bool _hasAppendedContent;
    private bool _pausedFromManual;
    private int _loopThreadId;
    private int _disposed;
    private long _eventSequence;

    public ScrollCaptureDriver()
        : this(new ScreenCaptureService())
    {
    }

    public ScrollCaptureDriver(IScreenCaptureService screenCaptureService)
        : this(new ScreenCaptureRegionFrameCapture(screenCaptureService), new Win32ScrollWheelInjector())
    {
    }

    public ScrollCaptureDriver(IRegionFrameCapture regionCapture, IScrollWheelInjector? wheelInjector = null)
    {
        ArgumentNullException.ThrowIfNull(regionCapture);
        _regionCapture = regionCapture;
        _wheelInjector = wheelInjector ?? new Win32ScrollWheelInjector();
    }

    public event Action<ScrollCaptureProgress>? ProgressChanged;
    public event Action<BitmapSource, ScrollCaptureProgress>? Completed;
    public event Action<string>? Faulted;

    /// <summary>启动自动滚动采集：同步抓取并提交第 0 帧，随后后台按步进延迟滚动并增量拼接。</summary>
    public void StartAuto(PhysicalRect captureBounds, ScrollCaptureOptions? options = null) =>
        StartSession(captureBounds, options, manualMode: false);

    /// <summary>直接启动手动监控采集：同步抓取第 0 帧，不发任何滚轮或光标输入，仅供用户手动滚动。</summary>
    public void StartManual(PhysicalRect captureBounds, ScrollCaptureOptions? options = null) =>
        StartSession(captureBounds, options, manualMode: true);

    /// <summary>暂停当前自动滚动或手动监控；保留已拼接画布与缩略图，不触发 Completed。</summary>
    public void Pause()
    {
        ScrollCaptureProgress? progress;
        int newGeneration;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state is not (ScrollCaptureState.AutoScrolling or ScrollCaptureState.ManualMonitoring) || _stitcher is null)
                return;

            _pausedFromManual = _state == ScrollCaptureState.ManualMonitoring;
            newGeneration = ++_generation;
            _state = ScrollCaptureState.Paused;
            CancellationTokenSource? cts = _cts;
            _cts = null;
            CancelCts(cts);
            progress = BuildProgressLocked(ScrollCaptureState.Paused, PausedText);
        }
        PublishProgress(progress, newGeneration);
    }

    /// <summary>
    /// 从暂停状态继续采集：恢复暂停前的模式（手动监控暂停后继续仍为手动监控，绝不切回自动滚轮/光标注入；
    /// 自动滚动暂停后继续为自动滚动）；若帧数/高度配额已耗尽则直接完成。
    /// </summary>
    public void Resume()
    {
        ScrollCaptureProgress progress;
        BitmapSource? completedBitmap = null;
        CancellationTokenSource? ctsToStart = null;
        int newGeneration;
        bool resumeManual;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state is ScrollCaptureState.AutoScrolling or ScrollCaptureState.ManualMonitoring)
                return;
            if (_state != ScrollCaptureState.Paused || _stitcher is null || _options is null || _lastResult is null)
                throw new InvalidOperationException("仅暂停状态可继续滚动采集。");

            newGeneration = ++_generation;
            _unchangedStreak = 0;
            _noMatchStreak = 0;
            resumeManual = _pausedFromManual;
            if (_capturedFrameCount >= _options.MaxFrames || _stitcher.IsMaxHeightReached)
            {
                _state = ScrollCaptureState.Completed;
                _cts = null;
                _pausedFromManual = false;
                completedBitmap = _stitcher.BuildFinalBitmap();
                string text = _stitcher.IsMaxHeightReached ? MaxHeightCompletedText : MaxFramesCompletedText;
                progress = BuildProgressLocked(ScrollCaptureState.Completed, text);
            }
            else
            {
                _state = resumeManual ? ScrollCaptureState.ManualMonitoring : ScrollCaptureState.AutoScrolling;
                ctsToStart = new CancellationTokenSource();
                _cts = ctsToStart;
                progress = BuildProgressLocked(
                    _state, resumeManual ? ResumedManualText : ResumedText);
            }
        }

        if (completedBitmap is not null)
        {
            PublishProgressAndCompleted(progress, completedBitmap, newGeneration);
            return;
        }

        PublishProgress(progress, newGeneration);
        if (ctsToStart is not null)
            LaunchLoop(newGeneration, ctsToStart, manualMode: resumeManual);
    }

    /// <summary>向后兼容别名：保留原方法名，语义与 <see cref="Resume"/> 一致，始终恢复暂停前模式。</summary>
    public void ResumeAuto() => Resume();

    /// <summary>从自动滚动或暂停切换到手动监控；取消自动滚轮循环，改为每 180ms 静默抓帧拼接。</summary>
    public void SwitchToManual()
    {
        ScrollCaptureProgress progress;
        BitmapSource? completedBitmap = null;
        CancellationTokenSource? ctsToStart = null;
        int newGeneration;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state == ScrollCaptureState.ManualMonitoring)
                return;
            if (_state is not (ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused) ||
                _stitcher is null || _options is null || _lastResult is null)
            {
                throw new InvalidOperationException("仅自动滚动或暂停状态可切换为手动监控。");
            }

            newGeneration = ++_generation;
            CancellationTokenSource? oldCts = _cts;
            _cts = null;
            CancelCts(oldCts);
            _unchangedStreak = 0;
            _noMatchStreak = 0;
            _pausedFromManual = false;

            if (_capturedFrameCount >= _options.MaxFrames || _stitcher.IsMaxHeightReached)
            {
                _state = ScrollCaptureState.Completed;
                completedBitmap = _stitcher.BuildFinalBitmap();
                string text = _stitcher.IsMaxHeightReached ? MaxHeightCompletedText : MaxFramesCompletedText;
                progress = BuildProgressLocked(ScrollCaptureState.Completed, text);
            }
            else
            {
                _state = ScrollCaptureState.ManualMonitoring;
                ctsToStart = new CancellationTokenSource();
                _cts = ctsToStart;
                progress = BuildProgressLocked(ScrollCaptureState.ManualMonitoring, ManualSwitchedText);
            }
        }

        if (completedBitmap is not null)
        {
            PublishProgressAndCompleted(progress, completedBitmap, newGeneration);
            return;
        }

        PublishProgress(progress, newGeneration);
        if (ctsToStart is not null)
            LaunchLoop(newGeneration, ctsToStart, manualMode: true);
    }

    /// <summary>立即结束当前会话，生成最终长图并依次广播 Completed 进度与 Completed 事件。</summary>
    public void CompleteNow()
    {
        ScrollCaptureProgress progress;
        BitmapSource bitmap;
        CancellationTokenSource? cts;
        int newGeneration;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state is not (ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused or ScrollCaptureState.ManualMonitoring) ||
                _stitcher is null || _lastResult is null)
            {
                return;
            }

            bitmap = _stitcher.BuildFinalBitmap();
            _state = ScrollCaptureState.Completed;
            _pausedFromManual = false;
            newGeneration = ++_generation;
            cts = _cts;
            _cts = null;
            progress = BuildProgressLocked(ScrollCaptureState.Completed, CompletedText);
        }
        CancelCts(cts);
        PublishProgressAndCompleted(progress, bitmap, newGeneration);
    }

    /// <summary>取消当前会话并广播 Cancelled 进度；不生成最终长图、不触发 Completed。</summary>
    public void Cancel()
    {
        ScrollCaptureProgress? progress;
        CancellationTokenSource? cts;
        int newGeneration;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state is not (ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused or ScrollCaptureState.ManualMonitoring) ||
                _stitcher is null || _lastResult is null)
            {
                return;
            }

            _state = ScrollCaptureState.Cancelled;
            _pausedFromManual = false;
            newGeneration = ++_generation;
            cts = _cts;
            _cts = null;
            progress = BuildProgressLocked(ScrollCaptureState.Cancelled, CancelledText);
        }
        CancelCts(cts);
        PublishProgress(progress, newGeneration);
    }

    /// <summary>
    /// 立即抓取当前选区一帧并喂给拼接器（不发送滚轮输入），同步返回拼接结果。
    /// 适用于手动模式按需刷新与单元测试的确定性步进；达到配额上限时自动转为 Completed。
    /// </summary>
    public StitchFrameResult CaptureSingleStepNow()
    {
        StitchFrameResult result;
        ScrollCaptureProgress progress;
        BitmapSource? completedBitmap = null;
        CancellationTokenSource? ctsToCancel = null;
        bool completed = false;
        bool paused = false;
        int generation;
        int publishGeneration;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state is not (ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused or ScrollCaptureState.ManualMonitoring) ||
                _stitcher is null || _options is null || _lastResult is null)
            {
                throw new InvalidOperationException("当前状态不允许抓取单帧，请先启动滚动采集且尚未结束。");
            }

            CapturedFramePixels frame = _regionCapture.CaptureRegion(_bounds);
            result = _stitcher.AppendFrame(frame);
            AccountStitchResultLocked(result);
            generation = _generation;
            publishGeneration = generation;

            ScrollCaptureState currentState = _state;
            bool reachedUnchanged = currentState == ScrollCaptureState.AutoScrolling &&
                                    IsUnchangedBottomReachedLocked(result, _options);
            bool reachedNoMatchPause = result.Status == StitchFrameStatus.NoMatch &&
                                       _noMatchStreak >= ConsecutiveNoMatchPauseThreshold;
            bool reachedMaxHeight = result.Status == StitchFrameStatus.MaxHeightReached;
            bool reachedMaxFrames = _capturedFrameCount >= _options.MaxFrames;
            if (reachedUnchanged || reachedMaxHeight || reachedMaxFrames)
            {
                completedBitmap = _stitcher.BuildFinalBitmap();
                _state = ScrollCaptureState.Completed;
                _pausedFromManual = false;
                ctsToCancel = _cts;
                _cts = null;
                completed = true;
                string text = reachedUnchanged
                    ? UnchangedCompletedText
                    : reachedMaxHeight ? MaxHeightCompletedText : MaxFramesCompletedText;
                progress = BuildProgressLocked(ScrollCaptureState.Completed, text);
            }
            else if (reachedNoMatchPause)
            {
                bool wasManual = currentState == ScrollCaptureState.ManualMonitoring ||
                                 (currentState == ScrollCaptureState.Paused && _pausedFromManual);
                _state = ScrollCaptureState.Paused;
                _pausedFromManual = wasManual;
                ctsToCancel = _cts;
                _cts = null;
                _noMatchStreak = 0;
                publishGeneration = ++_generation;
                paused = true;
                progress = BuildProgressLocked(ScrollCaptureState.Paused, NoMatchPausedText);
            }
            else
            {
                progress = BuildProgressLocked(currentState, DescribeFrameStatus(result));
            }
        }

        CancelCts(ctsToCancel);
        if (completed)
            PublishProgressAndCompleted(progress, completedBitmap!, generation);
        else if (paused)
            PublishProgress(progress, publishGeneration);
        else
            PublishProgress(progress, generation);
        return result;
    }

    /// <summary>终止后台循环、取消挂起采集并停止所有后续事件广播；可重复调用。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancellationTokenSource? cts;
        Task? loopTask;
        lock (_gate)
        {
            _generation++;
            cts = _cts;
            _cts = null;
            if (_state is ScrollCaptureState.AutoScrolling or ScrollCaptureState.ManualMonitoring or ScrollCaptureState.Paused)
                _state = ScrollCaptureState.Cancelled;
            loopTask = _loopTask;
        }
        CancelCts(cts);

        if (loopTask is not null && !loopTask.IsCompleted &&
            Volatile.Read(ref _loopThreadId) != Environment.CurrentManagedThreadId)
        {
            try
            {
                _ = loopTask.Wait(DisposeWaitTimeoutMs);
            }
            catch (AggregateException)
            {
                // 后台循环内部已统一捕获异常并转为 Faulted 事件；这里只等待清理完成。
            }
        }
    }

    // ── 会话启动与后台循环 ───────────────────────────────────────────────────

    private void StartSession(PhysicalRect captureBounds, ScrollCaptureOptions? options, bool manualMode)
    {
        if (captureBounds.Width <= 0 || captureBounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(captureBounds), "采集选区宽高必须大于 0。");
        ScrollCaptureOptions resolved = options ?? new ScrollCaptureOptions();
        ValidateOptions(resolved);

        ScrollCaptureProgress progress;
        BitmapSource? immediateBitmap = null;
        CancellationTokenSource? ctsToStart = null;
        string? faultMessage = null;
        int generation;
        lock (_gate)
        {
            ThrowIfDisposed();
            if (_state is ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused or ScrollCaptureState.ManualMonitoring)
                throw new InvalidOperationException("滚动采集仍在进行中，请先完成或取消当前会话。");

            try
            {
                var stitcher = new VerticalImageStitcher(resolved.MaxHeight);
                CapturedFramePixels firstFrame = _regionCapture.CaptureRegion(captureBounds);
                StitchFrameResult firstResult = stitcher.AppendFrame(firstFrame);
                _stitcher = stitcher;
                _options = resolved;
                _bounds = captureBounds;
                _capturedFrameCount = 1;
                _unchangedStreak = 0;
                _noMatchStreak = 0;
                _hasAppendedContent = firstResult.Status == StitchFrameStatus.MaxHeightReached;
                _pausedFromManual = false;
                _lastResult = firstResult;
                generation = ++_generation;

                bool limitReached = _capturedFrameCount >= resolved.MaxFrames ||
                                    firstResult.Status == StitchFrameStatus.MaxHeightReached;
                if (limitReached)
                {
                    _state = ScrollCaptureState.Completed;
                    _cts = null;
                    immediateBitmap = stitcher.BuildFinalBitmap();
                    string text = firstResult.Status == StitchFrameStatus.MaxHeightReached
                        ? MaxHeightCompletedText
                        : MaxFramesCompletedText;
                    progress = BuildProgressLocked(ScrollCaptureState.Completed, text);
                }
                else
                {
                    _state = manualMode ? ScrollCaptureState.ManualMonitoring : ScrollCaptureState.AutoScrolling;
                    ctsToStart = new CancellationTokenSource();
                    _cts = ctsToStart;
                    progress = BuildProgressLocked(_state, manualMode ? ManualStartedText : AutoStartedText);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _stitcher = null;
                _options = null;
                _lastResult = null;
                _capturedFrameCount = 0;
                _unchangedStreak = 0;
                _noMatchStreak = 0;
                _hasAppendedContent = false;
                _pausedFromManual = false;
                _state = ScrollCaptureState.Faulted;
                _cts = null;
                generation = ++_generation;
                string detail = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                faultMessage = $"滚动截图失败：{detail}";
                long faultSequence = ++_eventSequence;
                progress = new ScrollCaptureProgress(
                    ScrollCaptureState.Faulted, StitchFrameStatus.NoMatch, 0, 0, 0, 0, faultMessage, null,
                    faultSequence);
            }
        }

        if (faultMessage is not null)
        {
            PublishFault(faultMessage, progress, generation);
            return;
        }
        if (immediateBitmap is not null)
        {
            PublishProgressAndCompleted(progress, immediateBitmap, generation);
            return;
        }

        // 先广播首帧进度再启动后台循环，保证事件顺序为 Initialized → 后续帧状态。
        PublishProgress(progress, generation);
        if (ctsToStart is not null)
            LaunchLoop(generation, ctsToStart, manualMode);
    }

    private void LaunchLoop(int generation, CancellationTokenSource cts, bool manualMode)
    {
        lock (_gate)
        {
            // 进度回调里可能已同步调用 Pause/Cancel/CompleteNow/Dispose 或开启了新会话；
            // 此时旧会话的循环不能再启动，否则会访问已释放的 CTS 或产生幽灵任务。
            if (Volatile.Read(ref _disposed) != 0 ||
                _generation != generation ||
                !ReferenceEquals(_cts, cts))
            {
                cts.Dispose();
                return;
            }

            _loopTask = Task.Run(() => RunLoopAsync(generation, cts, manualMode));
        }
    }

    private async Task RunLoopAsync(int generation, CancellationTokenSource cts, bool manualMode)
    {
        CancellationToken token = cts.Token;
        Volatile.Write(ref _loopThreadId, Environment.CurrentManagedThreadId);
        try
        {
            if (manualMode)
                await RunManualLoopAsync(generation, token).ConfigureAwait(false);
            else
                await RunAutoLoopAsync(generation, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 暂停/取消/完成/释放导致的正常取消。
        }
        catch (ObjectDisposedException) when (token.IsCancellationRequested)
        {
            // 取消后 CancellationTokenSource 已被释放。
        }
        catch (Exception ex)
        {
            HandleLoopFault(generation, ex);
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task RunAutoLoopAsync(int generation, CancellationToken token)
    {
        int centerX;
        int centerY;
        lock (_gate)
        {
            if (!IsAutoLoopActiveLocked(generation, token))
                return;
            centerX = _bounds.X + _bounds.Width / 2;
            centerY = _bounds.Y + _bounds.Height / 2;
        }

        _wheelInjector.MoveCursorTo(centerX, centerY);

        while (true)
        {
            token.ThrowIfCancellationRequested();
            PhysicalRect bounds;
            ScrollCaptureOptions options;
            lock (_gate)
            {
                if (!IsAutoLoopActiveLocked(generation, token))
                    return;
                bounds = _bounds;
                options = _options!;
            }

            // 每次滚轮前校验光标：用户把鼠标移出选区（含 ±40px 抖动容差）即自动暂停，绝不抢控制权。
            (int cursorX, int cursorY) = _wheelInjector.GetCursorPosition();
            if (!IsCursorInsideSelection(cursorX, cursorY, bounds))
            {
                PauseBecauseMouseLeftSelection(generation);
                return;
            }

            _wheelInjector.SendVerticalWheel(unchecked(-options.WheelNotchesPerStep * WheelDeltaPerNotch));
            await Task.Delay(options.StepDelayMs, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            ScrollCaptureProgress progress;
            BitmapSource? completedBitmap = null;
            bool completed = false;
            bool paused = false;
            int pauseGeneration = 0;
            lock (_gate)
            {
                if (!IsAutoLoopActiveLocked(generation, token) || _stitcher is null || _options is null)
                    return;

                CapturedFramePixels frame = _regionCapture.CaptureRegion(_bounds);
                StitchFrameResult result = _stitcher.AppendFrame(frame);
                AccountStitchResultLocked(result);

                bool reachedUnchanged = IsUnchangedBottomReachedLocked(result, _options);
                bool reachedNoMatchPause = result.Status == StitchFrameStatus.NoMatch &&
                                           _noMatchStreak >= ConsecutiveNoMatchPauseThreshold;
                bool reachedMaxHeight = result.Status == StitchFrameStatus.MaxHeightReached;
                bool reachedMaxFrames = _capturedFrameCount >= _options.MaxFrames;
                if (reachedUnchanged || reachedMaxHeight || reachedMaxFrames)
                {
                    completedBitmap = _stitcher.BuildFinalBitmap();
                    _state = ScrollCaptureState.Completed;
                    _pausedFromManual = false;
                    _cts = null;
                    completed = true;
                    string text = reachedUnchanged
                        ? UnchangedCompletedText
                        : reachedMaxHeight ? MaxHeightCompletedText : MaxFramesCompletedText;
                    progress = BuildProgressLocked(ScrollCaptureState.Completed, text);
                }
                else if (reachedNoMatchPause)
                {
                    _state = ScrollCaptureState.Paused;
                    _pausedFromManual = false;
                    _cts = null;
                    _noMatchStreak = 0;
                    pauseGeneration = ++_generation;
                    paused = true;
                    progress = BuildProgressLocked(ScrollCaptureState.Paused, NoMatchPausedText);
                }
                else
                {
                    progress = BuildProgressLocked(ScrollCaptureState.AutoScrolling, DescribeFrameStatus(result));
                }
            }

            if (completed)
            {
                PublishProgressAndCompleted(progress, completedBitmap!, generation);
                return;
            }
            if (paused)
            {
                PublishProgress(progress, pauseGeneration);
                return;
            }
            PublishProgress(progress, generation);
        }
    }

    private async Task RunManualLoopAsync(int generation, CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(ManualPollIntervalMs, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            ScrollCaptureProgress progress;
            BitmapSource? completedBitmap = null;
            bool completed = false;
            bool paused = false;
            int pauseGeneration = 0;
            lock (_gate)
            {
                if (_generation != generation || token.IsCancellationRequested ||
                    _state != ScrollCaptureState.ManualMonitoring || _stitcher is null || _options is null)
                {
                    return;
                }

                CapturedFramePixels frame = _regionCapture.CaptureRegion(_bounds);
                StitchFrameResult result = _stitcher.AppendFrame(frame);
                AccountStitchResultLocked(result);

                bool reachedNoMatchPause = result.Status == StitchFrameStatus.NoMatch &&
                                           _noMatchStreak >= ConsecutiveNoMatchPauseThreshold;
                bool reachedMaxHeight = result.Status == StitchFrameStatus.MaxHeightReached;
                bool reachedMaxFrames = _capturedFrameCount >= _options.MaxFrames;
                if (reachedMaxHeight || reachedMaxFrames)
                {
                    completedBitmap = _stitcher.BuildFinalBitmap();
                    _state = ScrollCaptureState.Completed;
                    _pausedFromManual = false;
                    _cts = null;
                    completed = true;
                    progress = BuildProgressLocked(
                        ScrollCaptureState.Completed,
                        reachedMaxHeight ? MaxHeightCompletedText : MaxFramesCompletedText);
                }
                else if (reachedNoMatchPause)
                {
                    _state = ScrollCaptureState.Paused;
                    _pausedFromManual = true;
                    _cts = null;
                    _noMatchStreak = 0;
                    pauseGeneration = ++_generation;
                    paused = true;
                    progress = BuildProgressLocked(ScrollCaptureState.Paused, NoMatchPausedText);
                }
                else
                {
                    // 手动模式不因 Unchanged 自动完成：用户可能只是停住阅读，等待继续滚动。
                    progress = BuildProgressLocked(ScrollCaptureState.ManualMonitoring, DescribeFrameStatus(result));
                }
            }

            if (completed)
            {
                PublishProgressAndCompleted(progress, completedBitmap!, generation);
                return;
            }
            if (paused)
            {
                PublishProgress(progress, pauseGeneration);
                return;
            }
            PublishProgress(progress, generation);
        }
    }

    private bool IsAutoLoopActiveLocked(int generation, CancellationToken token) =>
        _generation == generation && !token.IsCancellationRequested &&
        _state == ScrollCaptureState.AutoScrolling && _stitcher is not null && _options is not null;

    private static bool IsCursorInsideSelection(int cursorX, int cursorY, PhysicalRect bounds)
    {
        long left = (long)bounds.X - MouseLeaveTolerancePx;
        long top = (long)bounds.Y - MouseLeaveTolerancePx;
        long right = (long)bounds.X + bounds.Width + MouseLeaveTolerancePx;
        long bottom = (long)bounds.Y + bounds.Height + MouseLeaveTolerancePx;
        return cursorX >= left && cursorX <= right && cursorY >= top && cursorY <= bottom;
    }

    private void PauseBecauseMouseLeftSelection(int generation)
    {
        ScrollCaptureProgress? progress;
        int newGeneration;
        lock (_gate)
        {
            if (_generation != generation || _state != ScrollCaptureState.AutoScrolling || _stitcher is null)
                return;

            _state = ScrollCaptureState.Paused;
            _pausedFromManual = false;
            newGeneration = ++_generation;
            CancellationTokenSource? cts = _cts;
            _cts = null;
            CancelCts(cts);
            progress = BuildProgressLocked(ScrollCaptureState.Paused, MouseLeftMessage);
        }
        PublishProgress(progress, newGeneration);
    }

    private void HandleLoopFault(int generation, Exception ex)
    {
        ScrollCaptureProgress progress;
        string message;
        int newGeneration;
        lock (_gate)
        {
            if (_generation != generation)
                return;
            if (_state is not (ScrollCaptureState.AutoScrolling or ScrollCaptureState.ManualMonitoring))
                return;

            _state = ScrollCaptureState.Faulted;
            _pausedFromManual = false;
            newGeneration = ++_generation;
            CancellationTokenSource? cts = _cts;
            _cts = null;
            CancelCts(cts);

            string detail = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            message = $"滚动截图失败：{detail}";
            if (_stitcher is not null && _lastResult is not null)
            {
                progress = BuildProgressLocked(ScrollCaptureState.Faulted, message);
            }
            else
            {
                long faultSequence = ++_eventSequence;
                progress = new ScrollCaptureProgress(
                    ScrollCaptureState.Faulted, StitchFrameStatus.NoMatch, 0, 0, 0, _unchangedStreak, message, null,
                    faultSequence);
            }
        }
        PublishFault(message, progress, newGeneration);
    }

    // ── 进度构造、事件广播与清理 ─────────────────────────────────────────────

    private void AccountStitchResultLocked(StitchFrameResult result)
    {
        _lastResult = result;
        _capturedFrameCount++;
        if (result.Status is StitchFrameStatus.Appended or StitchFrameStatus.MaxHeightReached)
            _hasAppendedContent = true;
        _unchangedStreak = result.Status == StitchFrameStatus.Unchanged ? _unchangedStreak + 1 : 0;
        _noMatchStreak = result.Status == StitchFrameStatus.NoMatch ? _noMatchStreak + 1 : 0;
    }

    private bool IsUnchangedBottomReachedLocked(StitchFrameResult result, ScrollCaptureOptions options)
    {
        if (result.Status != StitchFrameStatus.Unchanged)
            return false;

        int effectiveThreshold = options.ConsecutiveUnchangedThreshold;
        if (!_hasAppendedContent)
        {
            effectiveThreshold = Math.Max(
                effectiveThreshold,
                Math.Max(
                    options.ConsecutiveUnchangedThreshold * StartupUnchangedThresholdMultiplier,
                    MinStartupUnchangedThreshold));
        }
        if (result.IsLowTexture)
        {
            effectiveThreshold = Math.Max(
                effectiveThreshold,
                Math.Max(
                    options.ConsecutiveUnchangedThreshold * LowTextureUnchangedThresholdMultiplier,
                    MinLowTextureUnchangedThreshold));
        }
        return _unchangedStreak >= effectiveThreshold;
    }

    private ScrollCaptureProgress BuildProgressLocked(ScrollCaptureState state, string statusText)
    {
        StitchFrameResult last = _lastResult!;
        BitmapSource? thumbnail = null;
        if (_stitcher is not null && _stitcher.FrameCount > 0 && _stitcher.TotalHeight > 0)
            thumbnail = _stitcher.BuildPreviewThumbnail();
        long sequence = ++_eventSequence;

        return new ScrollCaptureProgress(
            state,
            last.Status,
            last.TotalWidth,
            last.TotalHeight,
            last.FrameCount,
            _unchangedStreak,
            statusText,
            thumbnail,
            sequence);
    }

    private static string DescribeFrameStatus(StitchFrameResult result) => result.Status switch
    {
        StitchFrameStatus.Initialized => "已捕获首帧",
        StitchFrameStatus.Appended => $"已拼接 +{result.DeltaY}px，总高度 {result.TotalHeight}px",
        StitchFrameStatus.Unchanged => result.IsLowTexture
            ? "画面为空白或低纹理区域且未变化，继续滚动确认是否触底"
            : "画面未变化（可能已触底）",
        StitchFrameStatus.NoMatch => "未找到稳定重叠区域，等待下一次滚动",
        StitchFrameStatus.MaxHeightReached => "已达到最大高度限制",
        _ => string.Empty
    };

    private bool IsCurrentGeneration(int generation)
    {
        lock (_gate)
        {
            return _generation == generation;
        }
    }

    private void PublishProgress(ScrollCaptureProgress progress, int generation)
    {
        // 在锁内完成代次校验与同步回调派发：Pause/Resume/Cancel 不能在“校验通过”与“回调执行”之间插入，
        // 否则后台线程晚到的 AutoScrolling 通知会覆盖 UI 已收到的 Paused/Cancelled 状态。
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || _generation != generation)
                return;
            InvokeProgress(progress);
        }
    }

    private void PublishProgressAndCompleted(ScrollCaptureProgress progress, BitmapSource bitmap, int generation)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsCurrentGeneration(generation))
            return;
        InvokeProgress(progress);
        if (Volatile.Read(ref _disposed) != 0)
            return;
        InvokeCompleted(bitmap, progress);
    }

    private void PublishFault(string message, ScrollCaptureProgress progress, int generation)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsCurrentGeneration(generation))
            return;
        InvokeProgress(progress);
        if (Volatile.Read(ref _disposed) != 0)
            return;
        InvokeFaulted(message);
    }

    private void InvokeProgress(ScrollCaptureProgress progress)
    {
        Action<ScrollCaptureProgress>? handlers = ProgressChanged;
        if (handlers is null)
            return;
        foreach (Action<ScrollCaptureProgress> handler in handlers.GetInvocationList())
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            try
            {
                handler(progress);
            }
            catch (Exception)
            {
                // 订阅方异常不得中断采集循环或污染驱动状态。
            }
        }
    }

    private void InvokeCompleted(BitmapSource bitmap, ScrollCaptureProgress progress)
    {
        Action<BitmapSource, ScrollCaptureProgress>? handlers = Completed;
        if (handlers is null)
            return;
        foreach (Action<BitmapSource, ScrollCaptureProgress> handler in handlers.GetInvocationList())
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            try
            {
                handler(bitmap, progress);
            }
            catch (Exception)
            {
                // 同上：订阅方异常隔离。
            }
        }
    }

    private void InvokeFaulted(string message)
    {
        Action<string>? handlers = Faulted;
        if (handlers is null)
            return;
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            try
            {
                handler(message);
            }
            catch (Exception)
            {
                // 同上：订阅方异常隔离。
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(ScrollCaptureDriver));
    }

    private static void ValidateOptions(ScrollCaptureOptions options)
    {
        if (options.MaxHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxHeight 必须大于 0。");
        if (options.MaxFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxFrames 必须大于等于 1。");
        if (options.StepDelayMs < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "StepDelayMs 不能为负数。");
        if (options.WheelNotchesPerStep < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "WheelNotchesPerStep 必须大于等于 1。");
        if (options.ConsecutiveUnchangedThreshold < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "ConsecutiveUnchangedThreshold 必须大于等于 1。");
    }

    private static void CancelCts(CancellationTokenSource? cts)
    {
        if (cts is null)
            return;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 循环已自行结束并释放 CTS。
        }
    }
}
