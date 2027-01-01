using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ZZsnap.Models;
using ZZsnap.Native;
using ZZsnap.Services;

namespace ZZsnap.UI;

/// <summary>滚动长截图完成后的结果动作。</summary>
public enum ScrollCaptureOutputAction
{
    Cancelled,
    Copy,
    Save,
    Pin,
    Ocr,
    Edit,
}

/// <summary>滚动长截图输出：动作 + 最终长图（取消或未完成时可能为空）+ 原始选区物理坐标。</summary>
public sealed record ScrollCaptureOutput(ScrollCaptureOutputAction Action, BitmapSource? Image, PhysicalRect CaptureBounds);

/// <summary>
/// 滚动长截图控制卡片：无边框置顶紧凑卡片，实时展示总尺寸 / 帧数 / 尾部缩略图与阶段按钮，
/// 并在选区外侧托管一个 2px 品牌蓝外框穿透窗口（均对屏幕捕获免疫，避免遮挡或污染长图）。
/// </summary>
public partial class ScrollCaptureWindow : Window
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x80;
    private const int WsExTransparent = 0x20;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;
    private const int OverlayBorderPhysicalPx = 2;
    private static readonly IntPtr HwndTopmost = new(-1);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref NativeMethods.RECT lprc, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref NativeMethods.MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    private readonly PhysicalRect _captureBounds;
    private readonly ScrollCaptureDriver _driver;
    private readonly ScrollCaptureOptions _options;
    private CaptureFrameOverlayWindow? _overlay;
    private volatile ScrollCaptureProgress? _lastProgress;
    private volatile BitmapSource? _finalImage;
    private volatile bool _captureFinished;
    private volatile bool _captureFaulted;
    private volatile bool _isClosed;
    private int _cleanupStarted;
    private int _outputDelivered;
    private long _lastAppliedProgressSequence;
    private long _pendingFaultSequence;
    private ScrollCaptureState _lastAppliedProgressState = ScrollCaptureState.Idle;
    private bool _isDarkTheme;
    private bool _placingCard;
    private bool _userMovedCard;

    /// <summary>
    /// 构造滚动长截图控制卡片。
    /// <paramref name="autoStart"/> 仅控制是否在构造末尾立即调用 driver.StartAuto；
    /// 无论是否自动开始，窗口都会订阅驱动事件，外部启动 driver 后同样实时刷新。
    /// </summary>
    public ScrollCaptureWindow(
        PhysicalRect captureBounds,
        ScrollCaptureDriver driver,
        ScrollCaptureOptions options,
        bool isDarkTheme = true,
        bool autoStart = true)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentNullException.ThrowIfNull(options);
        if (captureBounds.Width <= 0 || captureBounds.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(captureBounds), "长截图采集区域宽高必须大于 0。");
        }

        _captureBounds = captureBounds;
        _driver = driver;
        _options = options;

        InitializeComponent();
        AppIconProvider.TryApplyWindowIcon(this);
        ApplyTheme(isDarkTheme);
        UpdateMetrics(null);
        UpdateCaptureButtons(ScrollCaptureState.Idle);
        Loaded += Window_Loaded;

        _driver.ProgressChanged += OnDriverProgress;
        _driver.Completed += OnDriverCompleted;
        _driver.Faulted += OnDriverFaulted;

        if (autoStart)
        {
            RunDriver(() => _driver.StartAuto(_captureBounds, _options));
        }
    }

    /// <summary>结果动作选择完成（或取消 / 直接关闭窗口）时触发一次。</summary>
    public event Action<ScrollCaptureOutput>? Finished;

    /// <summary>当前是否使用暗色主题。</summary>
    public bool IsDarkTheme => _isDarkTheme;

    /// <summary>最近一次采集进度；驱动尚未广播进度时为 null。</summary>
    public ScrollCaptureProgress? LastProgress => _lastProgress;

    /// <summary>最终拼接长图；采集完成前为 null。</summary>
    public BitmapSource? FinalImage => _finalImage;

    /// <summary>当前会话是否已完成采集（与 FinalImage 同步置位）。</summary>
    public bool IsCaptureFinished => _captureFinished;

    /// <summary>动态切换 Dark / Light 主题：更新窗口资源字典中的全部主题画刷。</summary>
    public void ApplyTheme(bool isDarkTheme)
    {
        _isDarkTheme = isDarkTheme;
        SetBrush("WindowBackgroundBrush", isDarkTheme ? Rgb(0x14, 0x17, 0x1C) : Rgb(0xF3, 0xF5, 0xF8));
        SetBrush("SurfaceBrush", isDarkTheme ? Rgb(0x1D, 0x21, 0x28) : Rgb(0xFF, 0xFF, 0xFF));
        SetBrush("BorderBrush", isDarkTheme ? Rgb(0x2D, 0x33, 0x3D) : Rgb(0xDD, 0xE2, 0xE9));
        SetBrush("TextPrimaryBrush", isDarkTheme ? Rgb(0xF3, 0xF5, 0xF7) : Rgb(0x1F, 0x23, 0x29));
        SetBrush("TextSecondaryBrush", isDarkTheme ? Rgb(0x9C, 0xA6, 0xB5) : Rgb(0x6B, 0x72, 0x80));
        SetBrush("InputBackgroundBrush", isDarkTheme ? Rgb(0x1B, 0x1F, 0x26) : Rgb(0xF7, 0xF9, 0xFB));
        SetBrush("ButtonHoverBrush", isDarkTheme ? Rgb(0x2E, 0x35, 0x40) : Rgb(0xEA, 0xF2, 0xFB));
        SetBrush("FieldBorderBrush", isDarkTheme ? Rgb(0x3A, 0x42, 0x50) : Rgb(0xD2, 0xD8, 0xE0));
        SetBrush("PreviewBackdropBrush", isDarkTheme ? Rgb(0x11, 0x14, 0x19) : Rgb(0xED, 0xF0, 0xF4));
        SetBrush("AccentBrush", Rgb(0x12, 0xB7, 0xF5));
        SetBrush("AccentHoverBrush", isDarkTheme ? Rgb(0x28, 0xBE, 0xF7) : Rgb(0x0E, 0xA5, 0xE0));
        SetBrush("AccentPressedBrush", Rgb(0x0B, 0x8F, 0xC5));
        SetBrush("SuccessBrush", isDarkTheme ? Rgb(0x3D, 0xD1, 0x70) : Rgb(0x1F, 0x9E, 0x57));
        SetBrush("WarningBrush", isDarkTheme ? Rgb(0xF5, 0xB3, 0x42) : Rgb(0xD9, 0x8A, 0x12));
        SetBrush("ManualBrush", isDarkTheme ? Rgb(0xA7, 0x8B, 0xFA) : Rgb(0x7C, 0x5C, 0xFC));
        SetBrush("DangerBrush", isDarkTheme ? Rgb(0xFF, 0x7B, 0x7F) : Rgb(0xD9, 0x30, 0x36));
    }

    // ───────────────────────── 内部测试钩子 ─────────────────────────

    internal void TriggerPauseOrResume()
    {
        if (_isClosed || _captureFaulted || _captureFinished)
        {
            return;
        }
        ScrollCaptureState? state = _lastProgress?.State;
        if (state == ScrollCaptureState.AutoScrolling)
        {
            RunDriver(() => _driver.Pause());
        }
        else if (state == ScrollCaptureState.Paused)
        {
            RunDriver(() => _driver.Resume());
        }
        else if (state == ScrollCaptureState.ManualMonitoring)
        {
            RunDriver(() => _driver.Pause());
        }
    }

    internal void TriggerSwitchManual()
    {
        if (_isClosed || _captureFaulted || _captureFinished)
        {
            return;
        }
        ScrollCaptureState? state = _lastProgress?.State;
        if (state is ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused)
        {
            RunDriver(() => _driver.SwitchToManual());
        }
    }

    internal void TriggerCompleteCapture()
    {
        if (_isClosed || _captureFaulted || _captureFinished)
        {
            return;
        }
        RunDriver(() => _driver.CompleteNow());
    }

    internal void TriggerOutputAction(ScrollCaptureOutputAction action)
    {
        if (_isClosed)
        {
            return;
        }
        if (action == ScrollCaptureOutputAction.Cancelled)
        {
            CancelAndClose();
            return;
        }
        if (!_captureFinished || _finalImage is null)
        {
            return;
        }
        DeliverOutput(action);
    }

    internal void TriggerCancel() => TriggerOutputAction(ScrollCaptureOutputAction.Cancelled);

    // ───────────────────────── 生命周期与原生窗口状态 ─────────────────────────

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            TrySetExcludedFromCapture(hwnd);
        }
        EnsureOverlayShown();
        PlaceCard();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (_isClosed)
        {
            return;
        }
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_isClosed)
                {
                    return;
                }
                UpdateLayout();
                PlaceCard();
            }));
        }
        catch (InvalidOperationException)
        {
            // Dispatcher 正在关闭。
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        CleanupResources();
        base.OnClosed(e);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            TrySetExcludedFromCapture(hwnd);
        }
        EnsureOverlayShown();
        UpdateLayout();
        PlaceCard();
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isClosed || _placingCard || !IsLoaded)
        {
            return;
        }
        PlaceCard();
    }

    private void TrySetExcludedFromCapture(IntPtr hwnd)
    {
        try
        {
            _ = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        }
        catch (Exception)
        {
            // 旧系统不支持 WDA_EXCLUDEFROMCAPTURE 时退化为普通置顶窗口。
        }
    }

    private void EnsureOverlayShown()
    {
        if (_overlay is not null || _isClosed)
        {
            return;
        }
        CaptureFrameOverlayWindow? overlay = null;
        try
        {
            MonitorLayout layout = ResolveMonitor(_captureBounds);
            overlay = new CaptureFrameOverlayWindow(_captureBounds, layout.DpiX, layout.DpiY);
            overlay.Show();
            overlay.ApplyNativeState();
            _overlay = overlay;
        }
        catch (Exception)
        {
            if (overlay is not null)
            {
                try { overlay.Close(); } catch (Exception) { }
            }
            _overlay = null;
        }
    }

    private void CloseOverlay()
    {
        CaptureFrameOverlayWindow? overlay = _overlay;
        _overlay = null;
        if (overlay is null)
        {
            return;
        }
        try { overlay.Close(); } catch (Exception) { }
    }

    private void CleanupResources()
    {
        if (Interlocked.Exchange(ref _cleanupStarted, 1) != 0)
        {
            return;
        }
        _isClosed = true;
        UnsubscribeDriver();
        CloseOverlay();
        try { _driver.Dispose(); } catch (Exception) { }

        if (Interlocked.Exchange(ref _outputDelivered, 1) == 0)
        {
            RaiseFinished(new ScrollCaptureOutput(ScrollCaptureOutputAction.Cancelled, _finalImage, _captureBounds));
        }
    }

    private void CloseAndCleanup()
    {
        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
            // 窗口从未显示或正在关闭时，Close 可能不可用；由幂等清理兜底。
        }
        CleanupResources();
    }

    private void DeliverOutput(ScrollCaptureOutputAction action)
    {
        if (Interlocked.Exchange(ref _outputDelivered, 1) != 0)
        {
            return;
        }
        ScrollCaptureOutput output = new(action, _finalImage, _captureBounds);
        RaiseFinished(output);
        CloseAndCleanup();
    }

    private void CancelAndClose()
    {
        if (!_captureFinished)
        {
            try
            {
                _driver.Cancel();
            }
            catch (InvalidOperationException)
            {
                // 包括 ObjectDisposedException：驱动已释放或状态已变化。
            }
        }
        DeliverOutput(ScrollCaptureOutputAction.Cancelled);
    }

    private void RaiseFinished(ScrollCaptureOutput output)
    {
        Delegate? handlers = Finished;
        if (handlers is null)
        {
            return;
        }
        foreach (Delegate candidate in handlers.GetInvocationList())
        {
            if (candidate is not Action<ScrollCaptureOutput> handler)
            {
                continue;
            }
            try
            {
                handler(output);
            }
            catch (Exception)
            {
                // 订阅方异常不得阻断窗口关闭与驱动释放。
            }
        }
    }

    // ───────────────────────── 驱动事件（任意线程 → UI 线程） ─────────────────────────

    private void OnDriverProgress(ScrollCaptureProgress progress)
    {
        if (progress is null)
        {
            return;
        }
        if (progress.State == ScrollCaptureState.Faulted)
        {
            Interlocked.Exchange(ref _pendingFaultSequence, progress.Sequence);
        }
        PostToUi(() => ApplyProgress(progress));
    }

    private void OnDriverCompleted(BitmapSource bitmap, ScrollCaptureProgress progress)
    {
        if (bitmap is null || progress is null)
        {
            return;
        }
        PostToUi(() => ApplyCompleted(bitmap, progress));
    }

    private void OnDriverFaulted(string message)
    {
        string text = message ?? string.Empty;
        long sequence = Interlocked.Read(ref _pendingFaultSequence);
        PostToUi(() => ApplyFaulted(text, sequence));
    }

    private void UnsubscribeDriver()
    {
        try
        {
            _driver.ProgressChanged -= OnDriverProgress;
            _driver.Completed -= OnDriverCompleted;
            _driver.Faulted -= OnDriverFaulted;
        }
        catch (Exception)
        {
            // Dispose 后的驱动已无事件可退订。
        }
    }

    private void PostToUi(Action action)
    {
        if (_isClosed)
        {
            return;
        }
        try
        {
            if (Dispatcher.CheckAccess())
            {
                if (!_isClosed)
                {
                    SafeInvoke(action);
                }
                return;
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    SafeInvoke(action);
                }
            }));
        }
        catch (InvalidOperationException)
        {
            // Dispatcher 已关闭。
        }
        catch (TaskCanceledException)
        {
            // 调度被取消。
        }
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
            // UI 状态刷新异常不得回传并打断驱动循环。
        }
    }

    private void ApplyProgress(ScrollCaptureProgress progress)
    {
        if (_isClosed)
        {
            return;
        }
        long sequence = progress.Sequence;
        if (sequence > 0 && sequence <= _lastAppliedProgressSequence)
        {
            return;
        }
        if (_captureFinished)
        {
            return;
        }
        if (_captureFaulted && progress.State != ScrollCaptureState.Faulted)
        {
            return;
        }
        if (sequence > 0)
        {
            _lastAppliedProgressSequence = sequence;
            _lastAppliedProgressState = progress.State;
        }
        _lastProgress = progress;
        UpdateMetrics(progress);
        UpdatePreview(progress.PreviewThumbnail);
        string status = progress.StatusText ?? string.Empty;

        switch (progress.State)
        {
            case ScrollCaptureState.AutoScrolling:
                SetMode("自动滚动中", "AccentBrush");
                break;
            case ScrollCaptureState.Paused:
                SetMode("已暂停", "WarningBrush");
                break;
            case ScrollCaptureState.ManualMonitoring:
                SetMode("手动滚动监听中", "ManualBrush");
                break;
            case ScrollCaptureState.Completed:
                SetMode(status.Contains("触底", StringComparison.Ordinal) ? "已触底" : "已完成", "SuccessBrush");
                break;
            case ScrollCaptureState.Faulted:
                _captureFaulted = true;
                SetMode("采集失败", "DangerBrush");
                break;
            case ScrollCaptureState.Cancelled:
                SetMode("已取消", "TextSecondaryBrush");
                break;
            default:
                SetMode("准备中", "TextSecondaryBrush");
                break;
        }

        if (progress.State != ScrollCaptureState.Completed)
        {
            DetailText.Text = string.IsNullOrWhiteSpace(status) ? DescribeStateFallback(progress.State) : status;
            DetailText.ToolTip = DetailText.Text;
        }
        if (progress.State != ScrollCaptureState.Completed && !_captureFinished)
        {
            UpdateCaptureButtons(progress.State);
            if (progress.State == ScrollCaptureState.Faulted)
            {
                HintText.Text = "采集失败 · Esc 取消并关闭";
            }
        }
    }

    private void ApplyCompleted(BitmapSource bitmap, ScrollCaptureProgress progress)
    {
        if (_isClosed)
        {
            return;
        }
        long sequence = progress.Sequence;
        if (sequence > 0)
        {
            if (sequence < _lastAppliedProgressSequence)
            {
                return;
            }
            if (sequence == _lastAppliedProgressSequence &&
                _lastAppliedProgressState != ScrollCaptureState.Completed)
            {
                return;
            }
        }
        if (_captureFinished || _captureFaulted)
        {
            return;
        }
        if (sequence > 0)
        {
            _lastAppliedProgressSequence = sequence;
            _lastAppliedProgressState = ScrollCaptureState.Completed;
        }
        _finalImage = bitmap;
        _lastProgress = progress;
        _captureFaulted = false;
        _captureFinished = true;
        UpdateMetrics(progress);
        PreviewImage.Source = progress.PreviewThumbnail ?? bitmap;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;

        string status = progress.StatusText ?? string.Empty;
        bool reachedBottom = status.Contains("触底", StringComparison.Ordinal);
        SetMode(reachedBottom ? "已触底" : "已完成", "SuccessBrush");
        DetailText.Text = "采集完成，请选择下一步动作";
        DetailText.ToolTip = DetailText.Text;
        ShowResultActions();
    }

    private void ApplyFaulted(string message, long sequence)
    {
        if (_isClosed)
        {
            return;
        }
        if (_captureFinished)
        {
            return;
        }
        if (sequence > 0)
        {
            if (sequence < _lastAppliedProgressSequence)
            {
                return;
            }
            if (sequence == _lastAppliedProgressSequence &&
                _lastAppliedProgressState != ScrollCaptureState.Faulted)
            {
                return;
            }
            _lastAppliedProgressSequence = sequence;
            _lastAppliedProgressState = ScrollCaptureState.Faulted;
        }
        _captureFaulted = true;
        SetMode("采集失败", "DangerBrush");
        string text = string.IsNullOrWhiteSpace(message) ? "采集过程发生错误，已停止" : message.Trim();
        DetailText.Text = text;
        DetailText.ToolTip = text;
        if (!_captureFinished)
        {
            UpdateCaptureButtons(ScrollCaptureState.Faulted);
            HintText.Text = "采集失败 · Esc 取消并关闭";
        }
    }

    private static string DescribeStateFallback(ScrollCaptureState state) => state switch
    {
        ScrollCaptureState.AutoScrolling => "自动滚动采集进行中",
        ScrollCaptureState.Paused => "采集已暂停",
        ScrollCaptureState.ManualMonitoring => "手动滚动监听中",
        ScrollCaptureState.Completed => "采集完成",
        ScrollCaptureState.Cancelled => "采集已取消",
        ScrollCaptureState.Faulted => "采集失败",
        _ => "等待开始采集",
    };

    private void UpdateMetrics(ScrollCaptureProgress? progress)
    {
        if (progress is null)
        {
            SizeText.Text = "— × — px";
            FrameCountText.Text = "0 帧";
            return;
        }
        int width = Math.Max(0, progress.TotalWidth);
        int height = Math.Max(0, progress.TotalHeight);
        SizeText.Text = string.Format(CultureInfo.InvariantCulture, "{0:N0} × {1:N0} px", width, height);
        FrameCountText.Text = $"{Math.Max(0, progress.FrameCount)} 帧";
    }

    private void UpdatePreview(BitmapSource? preview)
    {
        if (preview is null)
        {
            return;
        }
        PreviewImage.Source = preview;
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void SetMode(string text, string dotBrushKey)
    {
        StatusText.Text = text;
        StatusDot.SetResourceReference(Shape.FillProperty, dotBrushKey);
    }

    private void UpdateCaptureButtons(ScrollCaptureState state)
    {
        bool active = state is ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused or ScrollCaptureState.ManualMonitoring;
        PauseResumeButton.IsEnabled = active;
        ManualButton.IsEnabled = state is ScrollCaptureState.AutoScrolling or ScrollCaptureState.Paused;
        CompleteButton.IsEnabled = active;
        CancelButton.IsEnabled = true;
        PauseResumeButton.Content = state == ScrollCaptureState.Paused ? "继续 (Space)" : "暂停 (Space)";
    }

    private void ShowResultActions()
    {
        CaptureButtonsPanel.Visibility = Visibility.Collapsed;
        ResultButtonsPanel.Visibility = Visibility.Visible;
        HintText.Text = "Enter 复制 · Esc 取消 · 拖动标题栏可移动";
        UpdateLayout();
        PlaceCard();
    }

    private void RunDriver(Action action)
    {
        try
        {
            action();
        }
        catch (ObjectDisposedException)
        {
            // 驱动已被释放。
        }
        catch (InvalidOperationException ex)
        {
            DetailText.Text = ex.Message;
            DetailText.ToolTip = ex.Message;
        }
    }

    // ───────────────────────── 卡片停靠与 DPI 换算 ─────────────────────────

    private readonly record struct MonitorLayout(NativeMethods.RECT Work, NativeMethods.RECT Monitor, uint DpiX, uint DpiY);

    private static MonitorLayout ResolveMonitor(PhysicalRect bounds)
    {
        var rect = new NativeMethods.RECT { Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom };
        IntPtr monitor = MonitorFromRect(ref rect, MonitorDefaultToNearest);
        NativeMethods.MONITORINFOEX info = default;
        info.cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>();
        bool hasInfo = monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info);
        uint dpiX = 96;
        uint dpiY = 96;
        if (monitor != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                {
                    dpiX = dx;
                    dpiY = dy;
                }
            }
            catch (Exception)
            {
                // 旧系统无 Shcore 时保持 96 DPI。
            }
        }
        if (!hasInfo)
        {
            int screenW = Math.Max(1, NativeMethods.GetSystemMetrics(0));
            int screenH = Math.Max(1, NativeMethods.GetSystemMetrics(1));
            var fallback = new NativeMethods.RECT { Left = 0, Top = 0, Right = screenW, Bottom = screenH };
            return new MonitorLayout(fallback, fallback, dpiX, dpiY);
        }
        return new MonitorLayout(info.rcWork, info.rcMonitor, dpiX, dpiY);
    }

    private void PlaceCard()
    {
        if (_isClosed || _placingCard)
        {
            return;
        }
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        double actualWidth = ActualWidth > 0 ? ActualWidth : Width;
        double actualHeight = ActualHeight > 0 ? ActualHeight : 0;
        if (!(actualWidth > 0) || !(actualHeight > 0) || double.IsNaN(actualHeight) || double.IsInfinity(actualHeight))
        {
            return;
        }

        _placingCard = true;
        try
        {
            MonitorLayout layout = ResolveMonitor(_captureBounds);
            if (layout.DpiX == 96 && GetDpiForWindow(hwnd) is uint windowDpi and > 0)
            {
                layout = layout with { DpiX = windowDpi, DpiY = windowDpi };
            }
            double scaleX = Math.Max(0.5, layout.DpiX / 96.0);
            double scaleY = Math.Max(0.5, layout.DpiY / 96.0);
            int cardWidth = Math.Max(1, (int)Math.Ceiling(actualWidth * scaleX));
            int cardHeight = Math.Max(1, (int)Math.Ceiling(actualHeight * scaleY));
            NativeMethods.RECT work = layout.Work;
            int workWidth = Math.Max(1, work.Right - work.Left);
            int workHeight = Math.Max(1, work.Bottom - work.Top);
            int maxX = work.Left + Math.Max(0, workWidth - cardWidth);
            int maxY = work.Top + Math.Max(0, workHeight - cardHeight);

            if (_userMovedCard)
            {
                if (NativeMethods.GetWindowRect(hwnd, out NativeMethods.RECT current))
                {
                    int clampedX = Math.Clamp(current.Left, work.Left, Math.Max(work.Left, maxX));
                    int clampedY = Math.Clamp(current.Top, work.Top, Math.Max(work.Top, maxY));
                    _ = SetWindowPos(hwnd, HwndTopmost, clampedX, clampedY, 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
                    return;
                }
            }

            int gap = Math.Max(6, (int)Math.Round(12.0 * scaleX));
            int topY = Math.Clamp(_captureBounds.Top, work.Top, Math.Max(work.Top, maxY));
            int rightX = _captureBounds.Right + gap;
            int leftX = _captureBounds.Left - gap - cardWidth;
            int belowY = _captureBounds.Bottom + gap;
            int x;
            int y;
            if (rightX >= work.Left && rightX <= maxX)
            {
                x = rightX;
                y = topY;
            }
            else if (leftX >= work.Left && leftX <= maxX)
            {
                x = leftX;
                y = topY;
            }
            else if (belowY >= work.Top && belowY <= maxY)
            {
                x = Math.Clamp(_captureBounds.Left, work.Left, Math.Max(work.Left, maxX));
                y = belowY;
            }
            else
            {
                // 四周空间都不足：停靠到当前屏幕工作区边缘，保证卡片可见可操作。
                x = Math.Clamp(rightX, work.Left, Math.Max(work.Left, maxX));
                y = Math.Clamp(topY, work.Top, Math.Max(work.Top, maxY));
            }
            x = Math.Clamp(x, work.Left, Math.Max(work.Left, maxX));
            y = Math.Clamp(y, work.Top, Math.Max(work.Top, maxY));
            _ = SetWindowPos(hwnd, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
        }
        catch (Exception)
        {
            // 定位失败不阻断采集。
        }
        finally
        {
            _placingCard = false;
        }
    }

    // ───────────────────────── 小工具与交互 ─────────────────────────

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private void SetBrush(string key, Color color)
    {
        if (Resources[key] is SolidColorBrush existing && !existing.IsFrozen)
        {
            if (existing.Color != color)
            {
                existing.Color = color;
            }
            return;
        }
        Resources[key] = new SolidColorBrush(color);
    }

    private void TitleDragArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }
        try
        {
            DragMove();
            _userMovedCard = true;
        }
        catch (InvalidOperationException)
        {
            // 鼠标已释放。
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            TriggerCancel();
        }
        else if (e.Key == Key.Space)
        {
            e.Handled = true;
            TriggerPauseOrResume();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (_captureFinished)
            {
                TriggerOutputAction(ScrollCaptureOutputAction.Copy);
            }
            else
            {
                TriggerCompleteCapture();
            }
        }
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e) => TriggerPauseOrResume();

    private void ManualButton_Click(object sender, RoutedEventArgs e) => TriggerSwitchManual();

    private void CompleteButton_Click(object sender, RoutedEventArgs e) => TriggerCompleteCapture();

    private void CancelButton_Click(object sender, RoutedEventArgs e) => TriggerCancel();

    private void ResultActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } &&
            Enum.TryParse(tag, ignoreCase: true, out ScrollCaptureOutputAction action))
        {
            TriggerOutputAction(action);
        }
    }

    // ───────────────────────── 选区高亮外框（独立穿透窗口） ─────────────────────────

    /// <summary>
    /// 选区高亮外框：无边框透明分层窗口，仅在 captureBounds 外侧 2px 绘制品牌蓝描边，
    /// 扩展样式带 WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE，
    /// 并调用 SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) 保证界面不进入 BitBlt 长图。
    /// </summary>
    private sealed class CaptureFrameOverlayWindow : Window
    {
        private readonly PhysicalRect _bounds;
        private readonly Border _frameBorder;
        private bool _dpiAdjusted;

        public CaptureFrameOverlayWindow(PhysicalRect bounds, uint dpiX, uint dpiY)
        {
            _bounds = bounds;
            Title = "ZZsnap 长截图选区外框";
            Left = 0;
            Top = 0;
            Width = Math.Max(16, bounds.Width + OverlayBorderPhysicalPx * 2);
            Height = Math.Max(16, bounds.Height + OverlayBorderPhysicalPx * 2);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;
            Focusable = false;
            IsHitTestVisible = false;
            WindowStartupLocation = WindowStartupLocation.Manual;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            double scaleX = Math.Max(1.0, dpiX / 96.0);
            double scaleY = Math.Max(1.0, dpiY / 96.0);
            double scale = Math.Max(scaleX, scaleY);
            var accent = new SolidColorBrush(Color.FromRgb(0x12, 0xB7, 0xF5));
            accent.Freeze();
            _frameBorder = new Border
            {
                BorderBrush = accent,
                BorderThickness = new Thickness(OverlayBorderPhysicalPx / scale),
                Background = Brushes.Transparent,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true,
            };
            Content = _frameBorder;
            Loaded += (_, _) => ApplyNativeState();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyNativeState();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            if (newDpi.DpiScaleX > 0 && newDpi.DpiScaleY > 0)
            {
                double scale = Math.Max(newDpi.DpiScaleX, newDpi.DpiScaleY);
                _frameBorder.BorderThickness = new Thickness(OverlayBorderPhysicalPx / scale);
            }
            _dpiAdjusted = true;
            ApplyNativeState();
        }

        public void ApplyNativeState()
        {
            if (!IsInitialized)
            {
                return;
            }
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }
            int exStyle = GetWindowLong32(hwnd, GwlExStyle);
            int newExStyle = exStyle | WsExTransparent | WsExLayered | WsExToolWindow | WsExNoActivate;
            if (newExStyle != exStyle)
            {
                _ = SetWindowLong32(hwnd, GwlExStyle, newExStyle);
            }
            try
            {
                _ = SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
            }
            catch (Exception)
            {
            }
            int x = _bounds.Left - OverlayBorderPhysicalPx;
            int y = _bounds.Top - OverlayBorderPhysicalPx;
            int width = _bounds.Width + OverlayBorderPhysicalPx * 2;
            int height = _bounds.Height + OverlayBorderPhysicalPx * 2;
            _ = SetWindowPos(hwnd, HwndTopmost, x, y, width, height, SwpNoActivate | SwpShowWindow);
            _ = _dpiAdjusted;
        }
    }
}
