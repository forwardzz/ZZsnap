using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using ZZsnap.Models;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Path = System.Windows.Shapes.Path;
using Size = System.Windows.Size;

namespace ZZsnap.UI;

/// <summary>
/// 贴图「轻量化就地标注」独立无焦点工具条：单行紧凑胶囊卡片，提供 6 工具 / 6 色 / 3 档线宽 / 撤销重做 / 完成。
/// 通过 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW 与 WM_MOUSEACTIVATE 返回 MA_NOACTIVATE，保证点击工具条不抢走贴图焦点；
/// PositionNearPin 按贴图所在屏幕 DPI 换算为 WPF DIP，优先停靠贴图下方 8px，空间不足翻到上方 8px，最终夹紧到屏幕工作区内。
/// </summary>
public partial class PinQuickAnnotateBarWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x00000080L;
    private const long WsExNoActivate = 0x08000000L;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const int MdtEffectiveDpi = 0;
    private const double DockGap = 8.0;
    private const double DisabledOpacity = 0.36;
    private static readonly IntPtr HwndTopmost = new(-1);

    private readonly Dictionary<AnnotationToolKind, Button> _toolButtons = new();
    private readonly Dictionary<AnnotationToolKind, Path> _toolIcons = new();
    private readonly Dictionary<Color, Button> _colorButtons = new();
    private readonly Dictionary<double, Button> _thicknessButtons = new();
    private readonly Dictionary<double, Ellipse> _thicknessDots = new();

    private HwndSource? _source;
    private bool _isDarkTheme;
    private AnnotationToolKind _activeTool = PinQuickAnnotateDefaults.DefaultTool;
    private Color _activeColor = PinQuickAnnotateDefaults.DefaultColor;
    private double _strokeThickness = PinQuickAnnotateDefaults.DefaultStrokeThickness;
    private int _mosaicBlockSize = PinQuickAnnotateDefaults.DefaultMosaicBlockSize;
    private bool _canUndo;
    private bool _canRedo;
    private int _annotationCount;
    private bool _hasPinBounds;
    private PhysicalRect _pinBounds;
    private bool _applyingPosition;

    public PinQuickAnnotateBarWindow(bool isDarkTheme = true)
    {
        InitializeComponent();
        BuildVisualLookups();
        AttachHandlers();
        Loaded += OnBarLoaded;
        ApplyTheme(isDarkTheme);
    }

    /// <summary>当前是否使用暗色主题。</summary>
    public bool IsDarkTheme => _isDarkTheme;

    /// <summary>当前激活工具（最近一次 UpdateState 或本地点击选择的结果）。</summary>
    public AnnotationToolKind ActiveTool => _activeTool;

    /// <summary>当前激活颜色（最近一次 UpdateState 或本地点击选择的结果）。</summary>
    public Color ActiveColor => _activeColor;

    /// <summary>当前线宽（最近一次 UpdateState 或本地点击选择的结果）。</summary>
    public double StrokeThickness => _strokeThickness;

    /// <summary>当前马赛克块大小（仅由 UpdateState 同步，工具条本身不改写）。</summary>
    public int MosaicBlockSize => _mosaicBlockSize;

    /// <summary>当前是否可撤销。</summary>
    public bool CanUndo => _canUndo;

    /// <summary>当前是否可重做。</summary>
    public bool CanRedo => _canRedo;

    /// <summary>当前标注数量（仅由 UpdateState 同步）。</summary>
    public int AnnotationCount => _annotationCount;

    /// <summary>用户选择了某个标注工具（6 个快捷工具之一）。</summary>
    public event Action<AnnotationToolKind>? ToolSelected;

    /// <summary>用户选择了某个颜色。</summary>
    public event Action<Color>? ColorSelected;

    /// <summary>用户选择了某个线宽。</summary>
    public event Action<double>? ThicknessSelected;

    /// <summary>用户点击撤销（仅当 CanUndo 为 true 时触发）。</summary>
    public event Action? UndoRequested;

    /// <summary>用户点击重做（仅当 CanRedo 为 true 时触发）。</summary>
    public event Action? RedoRequested;

    /// <summary>用户点击「完成」或 finish 钩子触发。</summary>
    public event Action? FinishRequested;

    /// <summary>动态切换暗色 / 亮色主题：刷新背景、边框、图标、分隔线、悬停态等全部主题画刷，可反复调用。</summary>
    public void ApplyTheme(bool isDarkTheme)
    {
        _isDarkTheme = isDarkTheme;
        SetBrush("BarBackgroundBrush", isDarkTheme ? Argb(0xEE, 0x1B, 0x1F, 0x26) : Argb(0xF5, 0xFF, 0xFF, 0xFF));
        SetBrush("BarBorderBrush", isDarkTheme ? Argb(0x3D, 0xFF, 0xFF, 0xFF) : Argb(0x2E, 0x1F, 0x23, 0x29));
        SetBrush("IconBrush", isDarkTheme ? Rgb(0xF2, 0xF4, 0xF8) : Rgb(0x1F, 0x23, 0x29));
        SetBrush("DividerBrush", isDarkTheme ? Argb(0x33, 0xFF, 0xFF, 0xFF) : Argb(0x26, 0x1F, 0x23, 0x29));
        SetBrush("HoverPillBrush", isDarkTheme ? Argb(0x24, 0xFF, 0xFF, 0xFF) : Argb(0x14, 0x1F, 0x23, 0x29));
        SetBrush("PressedPillBrush", isDarkTheme ? Argb(0x3A, 0xFF, 0xFF, 0xFF) : Argb(0x24, 0x1F, 0x23, 0x29));
        SetBrush("AccentBrush", Rgb(0x12, 0xB7, 0xF5));
        SetBrush("AccentHoverBrush", isDarkTheme ? Rgb(0x2B, 0xC1, 0xF8) : Rgb(0x0E, 0xA5, 0xE0));
        SetBrush("AccentPressedBrush", Rgb(0x0B, 0x8F, 0xC5));
        SetBrush("AccentTintBrush", isDarkTheme ? Argb(0x2E, 0x12, 0xB7, 0xF5) : Argb(0x1F, 0x12, 0xB7, 0xF5));
        SetBrush("ColorDotStrokeBrush", isDarkTheme ? Argb(0x4D, 0xFF, 0xFF, 0xFF) : Argb(0x33, 0x1F, 0x23, 0x29));
        RefreshVisualState();
    }

    /// <summary>由宿主推送权威状态，刷新激活态、撤销 / 重做可用性与透明度。</summary>
    public void UpdateState(PinQuickAnnotateToolState state)
    {
        if (state is null)
        {
            return;
        }
        _activeTool = state.ActiveTool;
        _activeColor = state.ActiveColor;
        _strokeThickness = state.StrokeThickness;
        _mosaicBlockSize = state.MosaicBlockSize;
        _canUndo = state.CanUndo;
        _canRedo = state.CanRedo;
        _annotationCount = state.AnnotationCount;
        RefreshVisualState();
    }

    /// <summary>
    /// 停靠在贴图附近：按贴图所在屏幕的 DPI 将物理坐标 pinVirtualBounds 换算为 WPF DIP；
    /// 水平居中于贴图并夹紧在工作区内；优先贴图下方 8 DIP，空间不足翻到上方 8 DIP，仍不足则贴边夹紧。
    /// 可在 Show() 之前或之后调用；窗口加载 / 尺寸 / DPI 变化时会按最近一次 pin 位置重新贴靠。
    /// </summary>
    public void PositionNearPin(PhysicalRect pinVirtualBounds)
    {
        _pinBounds = pinVirtualBounds;
        _hasPinBounds = true;
        ApplyPositionNearPin();
    }

    // ───────────────────────── 内部测试钩子 ─────────────────────────

    internal void SimulateClickTool(AnnotationToolKind tool)
    {
        if (!_toolButtons.ContainsKey(tool))
        {
            return;
        }
        _activeTool = tool;
        RefreshVisualState();
        ToolSelected?.Invoke(tool);
    }

    internal void SimulateClickColor(Color color)
    {
        _activeColor = color;
        RefreshVisualState();
        ColorSelected?.Invoke(color);
    }

    internal void SimulateClickThickness(double thickness)
    {
        if (double.IsNaN(thickness) || double.IsInfinity(thickness) || thickness <= 0)
        {
            return;
        }
        _strokeThickness = thickness;
        RefreshVisualState();
        ThicknessSelected?.Invoke(thickness);
    }

    internal void SimulateClickUndo()
    {
        if (!_canUndo)
        {
            return;
        }
        UndoRequested?.Invoke();
    }

    internal void SimulateClickRedo()
    {
        if (!_canRedo)
        {
            return;
        }
        RedoRequested?.Invoke();
    }

    internal void SimulateClickFinish()
    {
        FinishRequested?.Invoke();
    }

    // ───────────────────────── 视觉树映射与事件绑定 ─────────────────────────

    private void MapTool(AnnotationToolKind tool, Button button, Path icon)
    {
        _toolButtons[tool] = button;
        _toolIcons[tool] = icon;
    }

    private void BuildVisualLookups()
    {
        MapTool(AnnotationToolKind.Brush, ToolBrushButton, ToolBrushIcon);
        MapTool(AnnotationToolKind.Highlighter, ToolHighlighterButton, ToolHighlighterIcon);
        MapTool(AnnotationToolKind.Arrow, ToolArrowButton, ToolArrowIcon);
        MapTool(AnnotationToolKind.Rectangle, ToolRectangleButton, ToolRectangleIcon);
        MapTool(AnnotationToolKind.NumberMarker, ToolNumberMarkerButton, ToolNumberMarkerIcon);
        MapTool(AnnotationToolKind.Mosaic, ToolMosaicButton, ToolMosaicIcon);

        Button[] colorButtons = { ColorRedButton, ColorOrangeButton, ColorYellowButton, ColorGreenButton, ColorBlueButton, ColorInkButton };
        for (int i = 0; i < colorButtons.Length && i < PinQuickAnnotateDefaults.QuickColors.Count; i++)
        {
            _colorButtons[PinQuickAnnotateDefaults.QuickColors[i]] = colorButtons[i];
        }

        Button[] thicknessButtons = { ThicknessThinButton, ThicknessMediumButton, ThicknessThickButton };
        Ellipse[] thicknessDots = { ThicknessThinDot, ThicknessMediumDot, ThicknessThickDot };
        for (int i = 0; i < thicknessButtons.Length && i < PinQuickAnnotateDefaults.ThicknessPresets.Count; i++)
        {
            double preset = PinQuickAnnotateDefaults.ThicknessPresets[i];
            _thicknessButtons[preset] = thicknessButtons[i];
            _thicknessDots[preset] = thicknessDots[i];
        }
    }

    private void AttachHandlers()
    {
        foreach (KeyValuePair<AnnotationToolKind, Button> pair in _toolButtons)
        {
            AnnotationToolKind tool = pair.Key;
            pair.Value.Click += (_, _) => SimulateClickTool(tool);
        }
        foreach (KeyValuePair<Color, Button> pair in _colorButtons)
        {
            Color color = pair.Key;
            pair.Value.Click += (_, _) => SimulateClickColor(color);
        }
        foreach (KeyValuePair<double, Button> pair in _thicknessButtons)
        {
            double thickness = pair.Key;
            pair.Value.Click += (_, _) => SimulateClickThickness(thickness);
        }
        UndoButton.Click += (_, _) => SimulateClickUndo();
        RedoButton.Click += (_, _) => SimulateClickRedo();
        FinishButton.Click += (_, _) => SimulateClickFinish();
    }

    /// <summary>按当前主题画刷与状态刷新全部按钮的激活态 / 可用态；不触发任何事件。</summary>
    private void RefreshVisualState()
    {
        Brush iconBrush = GetBrush("IconBrush");
        Brush accentBrush = GetBrush("AccentBrush");
        Brush accentTintBrush = GetBrush("AccentTintBrush");

        foreach (KeyValuePair<AnnotationToolKind, Button> pair in _toolButtons)
        {
            bool isActive = pair.Key == _activeTool;
            pair.Value.Tag = isActive ? "Active" : null;
            pair.Value.Background = isActive ? accentBrush : Brushes.Transparent;
            if (_toolIcons.TryGetValue(pair.Key, out Path? icon))
            {
                icon.Stroke = isActive ? Brushes.White : iconBrush;
            }
        }

        foreach (KeyValuePair<Color, Button> pair in _colorButtons)
        {
            bool isActive = SameRgb(pair.Key, _activeColor);
            pair.Value.Tag = isActive ? "Active" : null;
            pair.Value.Background = isActive ? accentTintBrush : Brushes.Transparent;
            pair.Value.BorderBrush = isActive ? accentBrush : Brushes.Transparent;
        }

        foreach (KeyValuePair<double, Button> pair in _thicknessButtons)
        {
            bool isActive = Math.Abs(pair.Key - _strokeThickness) < 1e-6;
            pair.Value.Tag = isActive ? "Active" : null;
            pair.Value.Background = isActive ? accentBrush : Brushes.Transparent;
            if (_thicknessDots.TryGetValue(pair.Key, out Ellipse? dot))
            {
                dot.Fill = isActive ? Brushes.White : iconBrush;
            }
        }

        UndoButton.IsEnabled = _canUndo;
        UndoButton.Opacity = _canUndo ? 1.0 : DisabledOpacity;
        RedoButton.IsEnabled = _canRedo;
        RedoButton.Opacity = _canRedo ? 1.0 : DisabledOpacity;
    }

    private static bool SameRgb(Color left, Color right)
        => left.R == right.R && left.G == right.G && left.B == right.B;

    private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

    private static Color Argb(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);

    private Brush GetBrush(string key) => Resources[key] as Brush ?? Brushes.Transparent;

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

    // ───────────────────────── 生命周期与原生无焦点窗口样式 ─────────────────────────

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        ApplyNoActivateStyles(hwnd);
        HwndSource? source = HwndSource.FromHwnd(hwnd);
        if (source is not null && !ReferenceEquals(source, _source))
        {
            _source?.RemoveHook(WndProc);
            _source = source;
            _source.AddHook(WndProc);
        }
        if (_hasPinBounds)
        {
            ApplyPositionNearPin();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_source is not null)
        {
            _source.RemoveHook(WndProc);
            _source = null;
        }
        base.OnClosed(e);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_hasPinBounds && IsLoaded && !_applyingPosition)
        {
            ApplyPositionNearPin();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!_hasPinBounds || _applyingPosition)
        {
            return;
        }
        try
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (_hasPinBounds)
                {
                    ApplyPositionNearPin();
                }
            }));
        }
        catch (InvalidOperationException)
        {
            // Dispatcher 正在关闭。
        }
    }

    private void OnBarLoaded(object sender, RoutedEventArgs e)
    {
        if (_hasPinBounds)
        {
            ApplyPositionNearPin();
        }
    }

    private static void ApplyNoActivateStyles(IntPtr hwnd)
    {
        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        long updated = exStyle | WsExNoActivate | WsExToolWindow;
        if (updated != exStyle)
        {
            _ = SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(updated));
            _ = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmMouseActivate)
        {
            // 点击工具条按钮时返回 MA_NOACTIVATE：按钮正常响应，但贴图保持活动状态与键盘焦点。
            handled = true;
            return new IntPtr(MaNoActivate);
        }
        return IntPtr.Zero;
    }

    // ───────────────────────── 贴靠定位与 DPI 换算 ─────────────────────────

    private readonly record struct MonitorMetrics(PhysicalRect WorkPixels, double DpiScaleX, double DpiScaleY);

    private readonly record struct DockPlacement(double Left, double Top);

    private void ApplyPositionNearPin()
    {
        if (!_hasPinBounds || _applyingPosition)
        {
            return;
        }
        _applyingPosition = true;
        try
        {
            double barWidth = ActualWidth;
            double barHeight = ActualHeight;
            if (!(barWidth > 0) || !(barHeight > 0))
            {
                // Show() 之前 Window.Measure 不会产出有效 DesiredSize，改测根卡片 Border：
                // 宿主在 Show() 之前调用 PositionNearPin，也能按真实卡片宽度精确居中与上下翻转。
                try
                {
                    BarRoot.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    barWidth = BarRoot.DesiredSize.Width;
                    barHeight = BarRoot.DesiredSize.Height;
                }
                catch (InvalidOperationException)
                {
                    // 布局进行中无法 Measure 时退回默认尺寸估算。
                }
                if (!(barWidth > 0) || !(barHeight > 0))
                {
                    barWidth = 560.0;
                    barHeight = 41.0;
                }
            }

            MonitorMetrics metrics = ResolveMonitorMetrics(_pinBounds);
            DockPlacement placement = ComputeDockPlacement(_pinBounds, metrics, barWidth, barHeight);
            Left = placement.Left;
            Top = placement.Top;

            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int x = (int)Math.Round(placement.Left * metrics.DpiScaleX, MidpointRounding.AwayFromZero);
                int y = (int)Math.Round(placement.Top * metrics.DpiScaleY, MidpointRounding.AwayFromZero);
                _ = SetWindowPos(hwnd, HwndTopmost, x, y, 0, 0, SwpNoSize | SwpNoActivate);

                // 物理像素兜底：WPF 的 DIP→物理取整在非整数缩放下可能让右/下缘多出 1px，
                // 这里按真实窗口矩形再夹紧一次，保证连 1px 都不出屏。
                if (GetWindowRect(hwnd, out NativeRect actual) && actual.Right > actual.Left && actual.Bottom > actual.Top)
                {
                    PhysicalRect work = metrics.WorkPixels;
                    int clampedX = ClampAxis(x, actual.Right - actual.Left, work.Left, work.Right);
                    int clampedY = ClampAxis(y, actual.Bottom - actual.Top, work.Top, work.Bottom);
                    if (clampedX != x || clampedY != y)
                    {
                        _ = SetWindowPos(hwnd, HwndTopmost, clampedX, clampedY, 0, 0, SwpNoSize | SwpNoActivate);
                        Left = clampedX / metrics.DpiScaleX;
                        Top = clampedY / metrics.DpiScaleY;
                    }
                }
            }
        }
        finally
        {
            _applyingPosition = false;
        }
    }

    private static DockPlacement ComputeDockPlacement(PhysicalRect pinBounds, MonitorMetrics metrics, double barWidth, double barHeight)
    {
        double scaleX = metrics.DpiScaleX;
        double scaleY = metrics.DpiScaleY;
        double workLeft = metrics.WorkPixels.Left / scaleX;
        double workTop = metrics.WorkPixels.Top / scaleY;
        double workRight = metrics.WorkPixels.Right / scaleX;
        double workBottom = metrics.WorkPixels.Bottom / scaleY;

        double pinLeft = pinBounds.Left / scaleX;
        double pinTop = pinBounds.Top / scaleY;
        double pinRight = pinBounds.Right / scaleX;
        double pinBottom = pinBounds.Bottom / scaleY;

        double maxLeft = Math.Max(workLeft, workRight - barWidth);
        double maxTop = Math.Max(workTop, workBottom - barHeight);

        double centeredLeft = pinLeft + (pinRight - pinLeft - barWidth) * 0.5;
        double left = Math.Clamp(centeredLeft, workLeft, maxLeft);

        double belowTop = pinBottom + DockGap;
        double aboveTop = pinTop - DockGap - barHeight;
        double top;
        if (belowTop + barHeight <= workBottom + 0.01)
        {
            top = belowTop;
        }
        else if (aboveTop >= workTop - 0.01)
        {
            top = aboveTop;
        }
        else
        {
            top = belowTop;
        }
        top = Math.Clamp(top, workTop, maxTop);
        return new DockPlacement(left, top);
    }

    private MonitorMetrics ResolveMonitorMetrics(PhysicalRect pinBounds)
    {
        var rect = new NativeRect { Left = pinBounds.Left, Top = pinBounds.Top, Right = pinBounds.Right, Bottom = pinBounds.Bottom };
        IntPtr monitor = MonitorFromRect(ref rect, MonitorDefaultToNearest);
        var info = new MonitorInfoNative { cbSize = Marshal.SizeOf<MonitorInfoNative>() };
        bool hasInfo = monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info);

        uint dpiX = 96;
        uint dpiY = 96;
        bool dpiResolved = false;
        if (monitor != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(monitor, MdtEffectiveDpi, out uint dx, out uint dy) == 0 && dx > 0 && dy > 0)
                {
                    dpiX = dx;
                    dpiY = dy;
                    dpiResolved = true;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                dpiResolved = false;
            }
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (!dpiResolved && hwnd != IntPtr.Zero)
        {
            try
            {
                uint windowDpi = GetDpiForWindow(hwnd);
                if (windowDpi > 0)
                {
                    dpiX = windowDpi;
                    dpiY = windowDpi;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // 旧系统无 GetDpiForWindow 时保持 96 DPI。
            }
        }

        NativeRect work;
        if (hasInfo)
        {
            work = info.rcWork;
        }
        else
        {
            int screenWidth = Math.Max(1, GetSystemMetrics(0));
            int screenHeight = Math.Max(1, GetSystemMetrics(1));
            work = new NativeRect { Left = 0, Top = 0, Right = screenWidth, Bottom = screenHeight };
        }

        double scaleX = Math.Max(0.25, dpiX / 96.0);
        double scaleY = Math.Max(0.25, dpiY / 96.0);
        return new MonitorMetrics(new PhysicalRect(work.Left, work.Top, work.Right - work.Left, work.Bottom - work.Top), scaleX, scaleY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoNative
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private static int ClampAxis(int coordinate, int windowExtent, int workStart, int workEnd)
    {
        int max = Math.Max(workStart, workEnd - windowExtent);
        return Math.Clamp(coordinate, workStart, max);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr MonitorFromRect(ref NativeRect lprc, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoNative lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
