using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.Windows.Media.Imaging;
using MediaPixelFormats = System.Windows.Media.PixelFormats;
using MediaRotateTransform = System.Windows.Media.RotateTransform;
using MediaScaleTransform = System.Windows.Media.ScaleTransform;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;

namespace ZZsnap.UI;

/// <summary>浮点物理像素矩形：缩放动画期间锚点与尺寸在浮点空间推导，最终只做一次取整，避免累计漂移。</summary>
public readonly record struct PinFloatingRect(double X, double Y, double Width, double Height);

/// <summary>
/// 贴图缩放几何与动画的纯函数（不依赖任何 UI 类型，便于单测）：
/// 缩放步进 1.12、25%–400% 钳制、Mipmap 选择转发、指数平滑插值（rate=24、收敛阈值 0.0012）与锚点取整。
/// </summary>
public static class PinZoomGeometry
{
    public const double MinZoom = 0.25;
    public const double MaxZoom = 4.0;
    public const double ZoomStep = 1.12;
    public const double SmoothingRate = 24.0;
    public const double MaxFrameDtSeconds = 0.05;
    public const double SettleEpsilon = 0.0012;
    public const double ExactOneTolerance = PinMipmapPolicy.ExactOneTolerance;

    /// <summary>5 级 Mipmap 比例：100% / 70% / 50% / 35% / 25%。</summary>
    public static readonly double[] MipScales = PinMipmapPolicy.MipScales;

    /// <summary>按滚轮步数累加目标缩放：target = clamp(target × 1.12^steps, 0.25, 4.0)。</summary>
    public static double ComputeTargetZoom(double currentZoom, double wheelSteps)
    {
        if (!double.IsFinite(currentZoom) || currentZoom <= 0) currentZoom = 1.0;
        if (!double.IsFinite(wheelSteps)) wheelSteps = 0;
        return Math.Clamp(currentZoom * Math.Pow(ZoomStep, wheelSteps), MinZoom, MaxZoom);
    }

    /// <summary>
    /// 单帧指数逼近：k = 1 − exp(−24 × min(dt, 0.05))；next = current + (target − current) × k；
    /// 当 |target − next| 小于 0.0012 时精确落位 target（调用方随即停止动画并渲染最终清晰帧）。
    /// </summary>
    public static double ComputeAnimatedZoom(double currentZoom, double targetZoom, double dtSeconds)
    {
        if (!double.IsFinite(currentZoom)) currentZoom = 1.0;
        if (!double.IsFinite(targetZoom)) targetZoom = currentZoom;
        if (!double.IsFinite(dtSeconds) || dtSeconds <= 0) return currentZoom;
        double dt = Math.Min(dtSeconds, MaxFrameDtSeconds);
        double k = 1.0 - Math.Exp(-SmoothingRate * dt);
        double next = currentZoom + (targetZoom - currentZoom) * k;
        return Math.Abs(targetZoom - next) < SettleEpsilon ? targetZoom : next;
    }

    /// <summary>按当前缩放选择 Mip 索引：100% 用原始 Mip，其余选 ≥ zoom 的最小 Mip；放大用 100% Mip。</summary>
    public static int SelectMipIndex(double zoom) => PinMipmapPolicy.SelectMipIndex(zoom);

    /// <summary>选择 Direct2D 插值模式：0 = NEAREST_NEIGHBOR（100% 精确态），1 = LINEAR（其余任意缩放）。</summary>
    public static int SelectMipInterpolationMode(double zoom) => PinMipmapPolicy.SelectInterpolationMode(zoom);

    public static double GetEffectiveSampleRatio(double zoom, int mipIndex) => PinMipmapPolicy.GetEffectiveSampleRatio(zoom, mipIndex);

    /// <summary>把物理光标映射为矩形内的比例锚点；光标在矩形外返回 false（调用方回退中心 0.5,0.5）。</summary>
    public static bool TryComputeAnchorFraction(PhysicalRect bounds, int cursorPhysX, int cursorPhysY, out double fx, out double fy)
        => TryComputeAnchorFraction(bounds.X, bounds.Y, bounds.Width, bounds.Height, cursorPhysX, cursorPhysY, out fx, out fy);

    public static bool TryComputeAnchorFraction(double left, double top, double width, double height, int cursorX, int cursorY, out double fx, out double fy)
    {
        fx = 0.5;
        fy = 0.5;
        if (!(width > 0) || !(height > 0)) return false;
        double rx = (cursorX - left) / width;
        double ry = (cursorY - top) / height;
        if (rx < 0.0 || rx > 1.0 || ry < 0.0 || ry > 1.0) return false;
        fx = rx;
        fy = ry;
        return true;
    }

    /// <summary>由浮点锚点与比例计算当前缩放的浮点窗口矩形：锚点屏幕位置在任何缩放下严格不变。</summary>
    public static PinFloatingRect ComputeAnchoredRect(double anchorScreenX, double anchorScreenY, double fx, double fy, double pixelWidth, double pixelHeight, double zoom)
    {
        double w = Math.Max(1.0, pixelWidth) * zoom;
        double h = Math.Max(1.0, pixelHeight) * zoom;
        return new PinFloatingRect(anchorScreenX - fx * w, anchorScreenY - fy * h, w, h);
    }

    /// <summary>
    /// 按浮点锚点计算取整物理窗口矩形：宽高四舍五入后，再以 anchor - fraction × 取整宽高 反推 left/top，
    /// 使实际渲染矩形上的锚点误差 ≤ 0.5px；每帧只依赖不变的浮点锚点，不从上次取整矩形反算，无累计漂移。
    /// </summary>
    public static PhysicalRect ComputeAnchoredBounds(double anchorScreenX, double anchorScreenY, double fx, double fy, double pixelWidth, double pixelHeight, double zoom)
    {
        int width = Math.Max(1, (int)Math.Round(Math.Max(1.0, pixelWidth) * zoom, MidpointRounding.AwayFromZero));
        int height = Math.Max(1, (int)Math.Round(Math.Max(1.0, pixelHeight) * zoom, MidpointRounding.AwayFromZero));
        int left = (int)Math.Round(anchorScreenX - fx * width, MidpointRounding.AwayFromZero);
        int top = (int)Math.Round(anchorScreenY - fy * height, MidpointRounding.AwayFromZero);
        return new PhysicalRect(left, top, width, height);
    }

    /// <summary>取整到物理像素：left/top 与宽高各自四舍五入（AwayFromZero），宽高至少 1px。</summary>
    public static PhysicalRect RoundToPhysicalRect(PinFloatingRect rect)
    {
        int left = (int)Math.Round(rect.X, MidpointRounding.AwayFromZero);
        int top = (int)Math.Round(rect.Y, MidpointRounding.AwayFromZero);
        int width = Math.Max(1, (int)Math.Round(rect.Width, MidpointRounding.AwayFromZero));
        int height = Math.Max(1, (int)Math.Round(rect.Height, MidpointRounding.AwayFromZero));
        return new PhysicalRect(left, top, width, height);
    }
}

/// <summary>
/// 贴图悬停工具条几何布局（物理像素坐标，纯函数、确定性、可单测）：
/// 底部居中悬浮胶囊，高 32px、底部留白 8px，内含 4 个 26×26 按钮（间距 4px、左右内边距 6px，总宽 128px）。
/// 按钮顺序固定：0=编辑 / 1=复制 / 2=保存 / 3=关闭；客户区小于 132×44 时整条隐藏。
/// </summary>
internal readonly record struct PinHoverToolbarGeometry
{
    public int ClientWidth { get; init; }
    public int ClientHeight { get; init; }
    public float X { get; init; }
    public float Y { get; init; }
    public float Width { get; init; }
    public float Height { get; init; }
    public float CornerRadius { get; init; }
    public float ButtonSize { get; init; }
    public float ButtonSpacing { get; init; }
    public float PaddingX { get; init; }
    public float FirstButtonX { get; init; }
    public float ButtonY { get; init; }
    public float ButtonCornerRadius { get; init; }

    public float Left => X;
    public float Top => Y;
    public float Right => X + Width;
    public float Bottom => Y + Height;
    public float BarX => X;
    public float BarY => Y;
    public float BarLeft => X;
    public float BarTop => Y;
    public float BarWidth => Width;
    public float BarHeight => Height;
    public float BarRight => Right;
    public float BarBottom => Bottom;
    public float FirstButtonY => ButtonY;

    public float GetButtonLeft(int index) => FirstButtonX + index * (ButtonSize + ButtonSpacing);
    public float GetButtonTop(int index) => ButtonY;
    public float GetButtonRight(int index) => GetButtonLeft(index) + ButtonSize;
    public float GetButtonBottom(int index) => ButtonY + ButtonSize;
    public float GetButtonCenterX(int index) => GetButtonLeft(index) + ButtonSize * 0.5f;
    public float GetButtonCenterY(int index) => ButtonY + ButtonSize * 0.5f;
}

internal static class PinHoverToolbarLayout
{
    public const int ButtonCount = 4;
    public const int EditButtonIndex = 0;
    public const int CopyButtonIndex = 1;
    public const int SaveButtonIndex = 2;
    public const int CloseButtonIndex = 3;

    public const int MinClientWidth = 132;
    public const int MinClientHeight = 44;
    public const float ButtonSize = 26f;
    public const float ButtonSpacing = 4f;
    public const float PaddingX = 6f;
    public const float BarHeight = 32f;
    public const float BarWidth = PaddingX * 2f + ButtonCount * ButtonSize + (ButtonCount - 1) * ButtonSpacing;
    public const float BottomMargin = 8f;
    public const float CornerRadius = 16f;
    public const float ButtonCornerRadius = 8f;

    /// <summary>计算底部居中悬浮胶囊与按钮布局；客户区小于 132×44 时返回 false（不显示、不命中、不绘制）。</summary>
    public static bool TryCompute(int clientWidth, int clientHeight, out PinHoverToolbarGeometry layout)
    {
        layout = default;
        if (clientWidth < MinClientWidth || clientHeight < MinClientHeight) return false;

        float x = (clientWidth - BarWidth) / 2f;
        float y = clientHeight - BottomMargin - BarHeight;
        if (x < 0f || y < 0f || x + BarWidth > clientWidth || y + BarHeight > clientHeight) return false;

        layout = new PinHoverToolbarGeometry
        {
            ClientWidth = clientWidth,
            ClientHeight = clientHeight,
            X = x,
            Y = y,
            Width = BarWidth,
            Height = BarHeight,
            CornerRadius = CornerRadius,
            ButtonSize = ButtonSize,
            ButtonSpacing = ButtonSpacing,
            PaddingX = PaddingX,
            FirstButtonX = x + PaddingX,
            ButtonY = y + (BarHeight - ButtonSize) / 2f,
            ButtonCornerRadius = ButtonCornerRadius
        };
        return true;
    }

    /// <summary>命中测试：返回 0..3（编辑/复制/保存/关闭），未命中或布局不可用返回 -1。</summary>
    public static int HitTest(int clientWidth, int clientHeight, int x, int y)
    {
        if (!TryCompute(clientWidth, clientHeight, out PinHoverToolbarGeometry layout)) return -1;
        for (int i = 0; i < ButtonCount; i++)
        {
            float left = layout.GetButtonLeft(i);
            float top = layout.ButtonY;
            if (x >= left && x < left + layout.ButtonSize && y >= top && y < top + layout.ButtonSize)
                return i;
        }
        return -1;
    }
}

/// <summary>
/// 缩放会话的浮点锚点：记录锚点的屏幕绝对浮点坐标与窗口内比例，以及最近一次光标物理位置。
/// 连续滚轮期间鼠标移动 ≤ 3px 时沿用原锚点（仅载入一次，之后不再从取整后的窗口矩形反算）；
/// 移动 > 3px 时才基于当前浮点矩形更新锚点。
/// </summary>
public struct PinZoomAnchor
{
    public const int CursorLockTolerancePixels = 3;

    public double AnchorScreenX;
    public double AnchorScreenY;
    public double FractionX;
    public double FractionY;
    public int LastCursorX;
    public int LastCursorY;
    public bool IsValid;

    public static PinZoomAnchor CreateFromBounds(PhysicalRect bounds, int cursorX, int cursorY)
    {
        if (!PinZoomGeometry.TryComputeAnchorFraction(bounds, cursorX, cursorY, out double fx, out double fy))
        {
            fx = 0.5;
            fy = 0.5;
        }
        return new PinZoomAnchor
        {
            AnchorScreenX = bounds.X + fx * bounds.Width,
            AnchorScreenY = bounds.Y + fy * bounds.Height,
            FractionX = fx,
            FractionY = fy,
            LastCursorX = cursorX,
            LastCursorY = cursorY,
            IsValid = true
        };
    }

    public static PinZoomAnchor CreateCentered(PinFloatingRect rect, int cursorX, int cursorY) => new()
    {
        AnchorScreenX = rect.X + rect.Width * 0.5,
        AnchorScreenY = rect.Y + rect.Height * 0.5,
        FractionX = 0.5,
        FractionY = 0.5,
        LastCursorX = cursorX,
        LastCursorY = cursorY,
        IsValid = true
    };

    public bool IsCursorLocked(int cursorX, int cursorY)
        => IsValid && Math.Abs(cursorX - LastCursorX) <= CursorLockTolerancePixels && Math.Abs(cursorY - LastCursorY) <= CursorLockTolerancePixels;

    /// <summary>鼠标明显移动后：以当前浮点矩形重新定位比例锚点与屏幕锚点，并记录新的光标位置。</summary>
    public PinZoomAnchor MoveCursorTo(PinFloatingRect currentFloatRect, int cursorX, int cursorY)
    {
        double fx = 0.5;
        double fy = 0.5;
        if (PinZoomGeometry.TryComputeAnchorFraction(currentFloatRect.X, currentFloatRect.Y, currentFloatRect.Width, currentFloatRect.Height, cursorX, cursorY, out double rx, out double ry))
        {
            fx = rx;
            fy = ry;
        }
        return new PinZoomAnchor
        {
            AnchorScreenX = currentFloatRect.X + fx * currentFloatRect.Width,
            AnchorScreenY = currentFloatRect.Y + fy * currentFloatRect.Height,
            FractionX = fx,
            FractionY = fy,
            LastCursorX = cursorX,
            LastCursorY = cursorY,
            IsValid = true
        };
    }

    public readonly PinFloatingRect GetFloatingRect(double pixelWidth, double pixelHeight, double zoom)
        => PinZoomGeometry.ComputeAnchoredRect(AnchorScreenX, AnchorScreenY, FractionX, FractionY, pixelWidth, pixelHeight, zoom);

    /// <summary>当前缩放下的取整物理窗口矩形。</summary>
    public readonly PhysicalRect GetRoundedBounds(double pixelWidth, double pixelHeight, double zoom)
        => PinZoomGeometry.ComputeAnchoredBounds(AnchorScreenX, AnchorScreenY, FractionX, FractionY, pixelWidth, pixelHeight, zoom);
}

/// <summary>
/// 贴图置顶窗（原生 WinForms Form + Direct2D 1.0 同步渲染）：
/// 1) 同步消息循环：滚轮/动画帧都在 UI 线程同步 SetWindowPos → Render → ValidateRect，绝不等 WPF 异步渲染线程；
/// 2) 零重影：拦截 WM_ERASEBKGND、WM_NCCALCSIZE（返回 WVR_REDRAW=0x0300）、几何变更带 SWP_NOCOPYBITS|SWP_NOREDRAW；
/// 3) 丝滑线性缩放：DwmFlush() VSync 节拍器 + 指数平滑 + 浮点锚点锁定 + 5 级 Mipmap；
/// 4) DWM 原生阴影/透明度、完整右键菜单与快捷键与旧版保持兼容。
/// </summary>
public partial class PinWindow : Form
{
    private const double MinOpacity = 0.30;
    private const double MaxOpacity = 1.00;
    private const double OpacityStep = 0.05;
    private const double HoverRate = 22.0;
    private const double HoverSnapEpsilon = 0.002;
    private const double BadgeFadeSeconds = 0.240;
    private const double BadgeAlphaEpsilon = 0.003;
    private const int BadgeHoldMs = 1000;
    private const int StatusBadgeHoldMs = 1400;
    private const double HoverBarFadeRate = 28.0;
    private const float HoverBarSnapEpsilon = 0.002f;
    private const int HoverBarTimerIntervalMs = 15;

    // Win32 / Direct2D 消息与样式常量
    private const int WmPaint = 0x000F;
    private const int WmEraseBkgnd = 0x0014;
    private const int WmNcCalcSize = 0x0083;
    private const int WmNcLButtonDown = 0x00A1;
    private const int WmDpiChanged = 0x02E0;
    private const int WmAppVsync = 0x8000 + 0x0150;
    private static readonly IntPtr HtCaption = new(2);

    private const int GwlExStyle = -20;
    private const long WsExLayered = 0x00080000L;
    private const uint LwaAlpha = 0x00000002;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoRedraw = 0x0008;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpNoCopyBits = 0x0100;

    private const uint RdwInvalidate = 0x0001;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;

    private const int DwmwaNcRenderingPolicy = 2;
    private const int DwmNcrpEnabled = 2;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmcpDoNotRound = 1;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);

    private BitmapSource _baseImage;
    private BitmapSource _image;
    private List<AnnotationItem> _annotations;
    private readonly IImageExportService _exportService;
    private readonly AppSettings _settings;
    private readonly Action? _onCloseAllRequested;
    private readonly Action<PinWindow>? _onEditRequested;
    private readonly Action<PinWindow>? _onOcrRequested;
    private int _pixelWidth;
    private int _pixelHeight;
    private readonly ContextMenuStrip _contextMenu;
    private readonly Font _menuFont;
    private readonly Font _menuBoldFont;
    private readonly ToolStripMenuItem _topmostMenuItem;
    private readonly List<(ToolStripMenuItem Item, double Value)> _opacityMenuItems;
    private readonly BadgeState _zoomBadge = new();
    private readonly BadgeState _opacityBadge = new();
    private readonly BadgeState _statusBadge = new();

    private Direct2DPinRenderer? _renderer;
    private IntPtr _rendererHwnd;
    private VsyncPacer? _pacer;
    private bool _pacerActive;
    private double _lastTickSeconds;

    private double _currentZoom = 1.0;
    private double _targetZoom = 1.0;
    private PinZoomAnchor _anchor;
    private int _windowLeft;
    private int _windowTop;
    private int _windowWidth;
    private int _windowHeight;
    private double _opacity = 1.0;
    private double _borderHoverAlpha;
    private double _borderHoverTarget;

    // 悬停浮条状态：_hoverAlpha 为当前淡入淡出透明度（0f..1f），由 WinForms UI Timer 驱动，不新增后台线程。
    private float _hoverAlpha;
    private float _targetHoverAlpha;
    private int _hoveredButtonIndex = -1;
    private int _pressedButtonIndex = -1;
    private bool _isDarkTheme = true;
    private readonly System.Windows.Forms.Timer _hoverBarTimer;
    private double _lastHoverBarTickSeconds;
    private bool _hoverBarTimerDisposed;
    private bool _closed;
    private long _lastLeftDownTimestamp;
    private int _lastLeftDownX;
    private int _lastLeftDownY;

    // 轻量化就地标注状态（Wave 2B）：浮条是独立 WPF 窗口，WinForms Controls 始终保持 0 个子控件。
    private bool _isQuickAnnotating;
    private PinQuickAnnotateBarWindow? _quickAnnotateBar;
    private AnnotationEngine? _quickEngine;
    private CapturedDesktop? _quickMosaicContext;
    private AnnotationToolKind _quickTool = PinQuickAnnotateDefaults.DefaultTool;
    private System.Windows.Media.Color _quickColor = PinQuickAnnotateDefaults.DefaultColor;
    private double _quickThickness = PinQuickAnnotateDefaults.DefaultThickness;
    private int _quickMosaicBlock = PinQuickAnnotateDefaults.DefaultMosaicBlock;
    private bool _isQuickDrawing;
    private bool _isSpacePanning;
    private System.Windows.Point _quickDraftStart;
    private bool _isMiddlePanning;
    private NativePoint _lastPanCursor;
    private ToolStripMenuItem? _quickAnnotateMenuItem;

    public PinWindow(
        BitmapSource image,
        PhysicalRect? initialVirtualPhysicalBounds,
        IImageExportService exportService,
        AppSettings settings,
        Action? onCloseAllRequested = null,
        BitmapSource? baseImage = null,
        IReadOnlyList<AnnotationItem>? annotations = null,
        Action<PinWindow>? onEditRequested = null,
        Action<PinWindow>? onOcrRequested = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(exportService);
        ArgumentNullException.ThrowIfNull(settings);

        _image = image;
        _baseImage = baseImage ?? image;
        _annotations = CloneAnnotations(annotations);
        _exportService = exportService;
        _settings = settings;
        _onCloseAllRequested = onCloseAllRequested;
        _onEditRequested = onEditRequested;
        _onOcrRequested = onOcrRequested;
        _pixelWidth = Math.Max(1, image.PixelWidth);
        _pixelHeight = Math.Max(1, image.PixelHeight);

        if (initialVirtualPhysicalBounds is PhysicalRect bounds && !bounds.IsEmpty)
        {
            _windowLeft = bounds.X;
            _windowTop = bounds.Y;
        }
        else
        {
            Rectangle workArea = GetPrimaryWorkArea();
            _windowLeft = workArea.Left + Math.Max(0, (workArea.Width - _pixelWidth) / 2);
            _windowTop = workArea.Top + Math.Max(0, (workArea.Height - _pixelHeight) / 2);
        }
        _windowWidth = _pixelWidth;
        _windowHeight = _pixelHeight;

        _menuFont = new Font("Microsoft YaHei UI", 9f);
        _menuBoldFont = new Font(_menuFont, FontStyle.Bold);
        _contextMenu = BuildContextMenu(out _topmostMenuItem, out _opacityMenuItems);
        _contextMenu.Opening += (_, _) => RefreshMenuState();

        _isDarkTheme = AppSettings.ResolveIsDarkTheme(settings.ThemeMode);
        _hoverBarTimer = new System.Windows.Forms.Timer { Interval = HoverBarTimerIntervalMs };
        _hoverBarTimer.Tick += OnHoverBarTimerTick;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        KeyPreview = true;
        Text = "ZZsnap 贴图";
        ThemeTokens pinTheme = ThemePalette.Get(_isDarkTheme);
        BackColor = Color.FromArgb(pinTheme.WindowBackdrop.R, pinTheme.WindowBackdrop.G, pinTheme.WindowBackdrop.B);
        DoubleBuffered = true;
        ContextMenuStrip = _contextMenu;
        SetStyle(
            ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw | ControlStyles.Selectable,
            true);
        RefreshMenuState();
    }

    // ───────────────────────── 对外兼容属性 / 诊断属性 ─────────────────────────

    /// <summary>与 App.xaml.cs 兼容的可见性成员（App 中仅用于隐藏/恢复贴图）。</summary>
    public bool IsVisible => Visible;

    /// <summary>与 WPF Window.Closed 语义一致的非过时关闭事件（Form.Closed 在 WinForms 中已标记过时）。</summary>
    public new event EventHandler? Closed;

    public bool IsDirect2DActive => _renderer?.IsDirect2DActive ?? false;
    public bool IsGdiFallbackActive => _renderer?.IsGdiFallbackActive ?? false;
    public string RendererBackend => _renderer?.BackendName ?? "未初始化";
    public int BuiltMipLevelCount => _renderer?.BuiltMipLevelCount ?? 0;
    public int GpuMipCount => _renderer?.GpuMipCount ?? 0;
    public int RenderedFrameCount => _renderer?.RenderFrameCount ?? 0;
    public int TargetRecreateCount => _renderer?.TargetRecreateCount ?? 0;
    public int LiveComRefCount => _renderer?.LiveComRefCount ?? 0;
    public double LastRenderMs => _renderer?.LastRenderMs ?? 0.0;
    public double AverageRenderMs => _renderer?.AverageRenderMs ?? 0.0;
    public double MaxRenderMs => _renderer?.MaxRenderMs ?? 0.0;
    public string? RendererLastError => _renderer?.LastError;
    public double CurrentZoom => _currentZoom;
    public double TargetZoom => _targetZoom;
    public double OpacityLevel => _opacity;
    public double HoverAlpha => _borderHoverAlpha;
    public bool IsVsyncPacerAlive => _pacer?.IsAlive ?? false;
    /// <summary>节拍器是否处于活跃投递状态；空闲自动休眠后为 false（后台线程阻塞在事件上，OnVsyncTick 不再被调用）。</summary>
    public bool IsVsyncPacerActive => _pacerActive;
    public static int LiveVsyncThreadCount => VsyncPacer.LiveThreadCount;
    public bool IsWindowLayered => IsHandleCreated && (GetWindowLongPtr(Handle, GwlExStyle).ToInt64() & WsExLayered) != 0;
    public int WindowPixelWidth => _windowWidth;
    public int WindowPixelHeight => _windowHeight;

    /// <summary>当前是否处于轻量化就地标注模式（独立 WPF 浮条激活中，WinForms 子控件数仍为 0）。</summary>
    public bool IsQuickAnnotating => _isQuickAnnotating;

    // ───────────────────────── 悬停浮条诊断 / 主题同步 / 测试接缝 ─────────────────────────

    /// <summary>悬停浮条当前透明度（0f..1f）。</summary>
    internal float HoverBarAlpha => _hoverAlpha;

    /// <summary>当前悬停按钮索引（0=编辑 / 1=复制 / 2=保存 / 3=关闭 / -1=未悬停）。</summary>
    internal int HoveredButtonIndex => _hoveredButtonIndex;

    /// <summary>当前贴图窗口是否使用深色主题。</summary>
    internal bool IsDarkTheme => _isDarkTheme;

    /// <summary>主题切换时立即更新明暗配色并重绘（不切换后台线程，不重建渲染器）。</summary>
    public void RefreshTheme(bool isDarkTheme)
    {
        _isDarkTheme = isDarkTheme;
        if (_closed || IsDisposed) return;
        ThemeTokens pinTheme = ThemePalette.Get(isDarkTheme);
        BackColor = Color.FromArgb(pinTheme.WindowBackdrop.R, pinTheme.WindowBackdrop.G, pinTheme.WindowBackdrop.B);
        try { _quickAnnotateBar?.ApplyTheme(isDarkTheme); } catch { /* 浮条可能正在关闭 */ }
        if (IsHandleCreated) RenderAndValidate(_windowWidth, _windowHeight);
    }

    /// <summary>测试接缝：直接设定浮条透明度与悬停/按下按钮并立即重绘（停止动画定时器，避免被后续 Tick 覆盖）。</summary>
    internal void SetHoverStateForTest(float alpha, int hoveredIndex, int pressedIndex = -1)
    {
        if (_closed) return;
        float clampedAlpha = float.IsFinite(alpha) ? Math.Clamp(alpha, 0f, 1f) : 0f;
        StopHoverBarTimer();
        _hoverAlpha = clampedAlpha;
        _targetHoverAlpha = clampedAlpha;
        _hoveredButtonIndex = NormalizeHoverButtonIndex(hoveredIndex);
        _pressedButtonIndex = NormalizeHoverButtonIndex(pressedIndex);
        UpdateHoverCursor(_hoveredButtonIndex);
        if (IsHandleCreated) RenderAndValidate(_windowWidth, _windowHeight);
    }

    // ───────────────────────── 贴图文档：无损底图 / 标注 / 二次编辑 ─────────────────────────

    /// <summary>无损底图（不含已烘焙标注）；旋转/翻转后为新烘焙的底图。</summary>
    public BitmapSource BaseImage => _baseImage;

    /// <summary>当前显示/导出的合成图（底图 + 标注烘焙结果）。</summary>
    public BitmapSource CurrentImage => _image;

    /// <summary>取当前显示/导出所用合成图（含旋转 90° / 水平翻转等已烘焙方向），供 OCR 等下游使用。</summary>
    public BitmapSource GetDisplayImageForExport() => _image;

    /// <summary>贴图文档的标注深拷贝列表，外部修改不会污染窗口内部状态。</summary>
    public IReadOnlyList<AnnotationItem> Annotations => _annotations.Select(a => a.Clone()).ToList();

    public PhysicalRect CurrentVirtualPhysicalBounds => new(_windowLeft, _windowTop, _windowWidth, _windowHeight);

    private static List<AnnotationItem> CloneAnnotations(IReadOnlyList<AnnotationItem>? annotations)
    {
        var copy = new List<AnnotationItem>();
        if (annotations is null) return copy;
        foreach (AnnotationItem? item in annotations)
        {
            if (item is not null) copy.Add(item.Clone());
        }
        return copy;
    }

    /// <summary>进入二次编辑：由 App 挂载的回调负责无残影取景与覆盖层回写；未挂载时给出胶囊提示。</summary>
    public void RequestSecondaryEdit()
    {
        if (_closed) return;
        if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
        Action<PinWindow>? handler = _onEditRequested;
        if (handler is null)
        {
            ShowStatusBadge("当前模式不支持二次编辑", isError: true);
            return;
        }
        try
        {
            handler(this);
        }
        catch (Exception ex)
        {
            ShowStatusBadge("进入二次编辑失败：" + ex.Message, isError: true);
        }
    }

    /// <summary>
    /// 用新的底图/标注/合成图就地更新文档：保持窗口中心与当前缩放，重建 Direct2D 渲染器并释放旧实例。
    /// </summary>
    public void UpdateDocument(BitmapSource baseImage, IReadOnlyList<AnnotationItem> annotations, BitmapSource compositedImage)
    {
        ApplyDocumentUpdate(baseImage, annotations, compositedImage, "已更新贴图");
    }

    private void ApplyDocumentUpdate(
        BitmapSource baseImage,
        IReadOnlyList<AnnotationItem> annotations,
        BitmapSource compositedImage,
        string statusMessage)
    {
        ArgumentNullException.ThrowIfNull(baseImage);
        ArgumentNullException.ThrowIfNull(compositedImage);
        if (_closed) return;
        if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);

        double centerX = _windowLeft + _windowWidth / 2.0;
        double centerY = _windowTop + _windowHeight / 2.0;

        _baseImage = baseImage;
        _annotations = CloneAnnotations(annotations);
        _image = compositedImage;
        _pixelWidth = Math.Max(1, compositedImage.PixelWidth);
        _pixelHeight = Math.Max(1, compositedImage.PixelHeight);

        int newWidth = Math.Max(1, (int)Math.Round(_pixelWidth * _currentZoom, MidpointRounding.AwayFromZero));
        int newHeight = Math.Max(1, (int)Math.Round(_pixelHeight * _currentZoom, MidpointRounding.AwayFromZero));
        int newLeft = (int)Math.Round(centerX - newWidth / 2.0, MidpointRounding.AwayFromZero);
        int newTop = (int)Math.Round(centerY - newHeight / 2.0, MidpointRounding.AwayFromZero);
        (newLeft, newTop) = ClampToVirtualScreen(newLeft, newTop, newWidth, newHeight);

        // 先释放旧渲染器持有的 Direct2D 资源，再用新合成图重建，避免 COM 引用滞留。
        Direct2DPinRenderer? previousRenderer = _renderer;
        _renderer = null;
        _rendererHwnd = IntPtr.Zero;
        if (previousRenderer is not null)
        {
            try { previousRenderer.Dispose(); } catch { /* 旧设备可能已丢失，释放失败不阻断新文档渲染 */ }
        }

        _anchor = default;
        if (IsHandleCreated)
        {
            bool forceGdi = string.Equals(Environment.GetEnvironmentVariable("ZZSNAP_FORCE_GDI_FALLBACK"), "1", StringComparison.Ordinal);
            _renderer = new Direct2DPinRenderer(_image, Handle, GetUiScale(Handle), forceGdi);
            _rendererHwnd = Handle;
            ApplyPhysicalBounds(newLeft, newTop, newWidth, newHeight, force: true);
            if (TopMost) ApplyTopMostHardware();
            RenderAndValidate(_windowWidth, _windowHeight);
        }
        else
        {
            _windowLeft = newLeft;
            _windowTop = newTop;
            _windowWidth = newWidth;
            _windowHeight = newHeight;
        }

        ShowStatusBadge(statusMessage);
    }

    private static (int Left, int Top) ClampToVirtualScreen(int left, int top, int width, int height)
    {
        Rectangle screen;
        try { screen = SystemInformation.VirtualScreen; }
        catch { return (left, top); }
        if (screen.Width <= 0 || screen.Height <= 0) return (left, top);

        if (width >= screen.Width) left = screen.Left;
        else left = Math.Clamp(left, screen.Left, screen.Right - width);
        if (height >= screen.Height) top = screen.Top;
        else top = Math.Clamp(top, screen.Top, screen.Bottom - height);
        return (left, top);
    }

    /// <summary>Ctrl+Shift+S：按当前保存目录/格式直接落盘，不弹另存对话框。</summary>
    public void QuickSaveImage()
    {
        if (_closed) return;
        SaveImageFormat format = _settings.DefaultSaveFormat;
        if (!Enum.IsDefined(format)) format = SaveImageFormat.Png;
        try
        {
            string directory = ResolveSaveDirectory();
            Directory.CreateDirectory(directory);
            string filePath = _exportService.GenerateDefaultFilePath(directory, format);
            _exportService.SaveToFile(_image, filePath, format);
            ShowStatusBadge("已保存");
        }
        catch (Exception ex)
        {
            ShowStatusBadge("保存失败：" + ex.Message, isError: true);
        }
    }

    /// <summary>T：切换窗口置顶并同步菜单勾选状态。</summary>
    public void ToggleTopMost()
    {
        if (_closed) return;
        TopMost = !TopMost;
        if (TopMost) ApplyTopMostHardware();
        RefreshMenuState();
        ShowStatusBadge(TopMost ? "已置顶" : "已取消置顶");
    }

    /// <summary>R：把当前合成图顺时针旋转 90° 并烘焙为新底图，清空标注文档。</summary>
    public void Rotate90Clockwise()
    {
        if (_closed) return;
        if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
        BitmapSource rotated = RotateClockwise90(_image);
        ApplyDocumentUpdate(rotated, Array.Empty<AnnotationItem>(), rotated, "已旋转 90°");
    }

    /// <summary>H：把当前合成图水平翻转并烘焙为新底图，清空标注文档。</summary>
    public void FlipHorizontal()
    {
        if (_closed) return;
        if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
        BitmapSource flipped = FlipBitmapHorizontal(_image);
        ApplyDocumentUpdate(flipped, Array.Empty<AnnotationItem>(), flipped, "已水平翻转");
    }

    private static BitmapSource RotateClockwise90(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var transform = new MediaRotateTransform(90);
        transform.Freeze();
        var rotated = new TransformedBitmap(source, transform);
        return ConvertToFrozenBgra32(rotated);
    }

    private static BitmapSource FlipBitmapHorizontal(BitmapSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var transform = new MediaScaleTransform(-1, 1);
        transform.Freeze();
        var flipped = new TransformedBitmap(source, transform);
        return ConvertToFrozenBgra32(flipped);
    }

    private static BitmapSource ConvertToFrozenBgra32(BitmapSource source)
    {
        var converted = new FormatConvertedBitmap(source, MediaPixelFormats.Bgra32, null, 0.0);
        converted.Freeze();
        return converted;
    }

    /// <summary>识别文字（O / Ctrl+Shift+O）：仅当 App 挂载了 OCR 回调时触发，否则静默忽略。</summary>
    internal void RequestOcr()
    {
        if (_closed || _onOcrRequested is null) return;
        // 与二次编辑一致：先提交并退出就地快标，确保 OCR 源图不夹带未提交草稿。
        if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
        _onOcrRequested(this);
    }

    public void CopyImageToClipboard()
    {
        if (_closed) return;
        try
        {
            if (_exportService.CopyToClipboard(_image, out string? error))
                ShowStatusBadge("已复制到剪贴板");
            else
                ShowStatusBadge("复制失败：" + (string.IsNullOrWhiteSpace(error) ? "剪贴板暂不可用" : error), isError: true);
        }
        catch (Exception ex)
        {
            ShowStatusBadge("复制失败：" + ex.Message, isError: true);
        }
    }

    public void SaveImageAs()
    {
        if (_closed) return;
        SaveImageFormat format = _settings.DefaultSaveFormat;
        if (!Enum.IsDefined(format)) format = SaveImageFormat.Png;
        string directory = ResolveSaveDirectory();

        try
        {
            try
            {
                if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            }
            catch
            {
                // 目录暂时不可创建时，退回系统图片目录；不阻断另存对话框。
            }
            if (!Directory.Exists(directory))
            {
                directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ZZsnap");
            }

            string suggestedName;
            try
            {
                suggestedName = Path.GetFileName(_exportService.GenerateDefaultFilePath(directory, format));
            }
            catch
            {
                suggestedName = string.Empty;
            }
            if (string.IsNullOrWhiteSpace(suggestedName))
            {
                string ext = format switch { SaveImageFormat.Jpeg => "jpg", SaveImageFormat.Bmp => "bmp", _ => "png" };
                suggestedName = $"ZZsnap_{DateTime.Now:yyyyMMdd_HHmmss}.{ext}";
            }

            using var dialog = new SaveFileDialog
            {
                Title = "另存截图",
                InitialDirectory = directory,
                FileName = suggestedName,
                Filter = "PNG 图像 (*.png)|*.png|JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg|BMP 图像 (*.bmp)|*.bmp",
                FilterIndex = format switch { SaveImageFormat.Png => 1, SaveImageFormat.Jpeg => 2, SaveImageFormat.Bmp => 3, _ => 1 },
                DefaultExt = format switch { SaveImageFormat.Jpeg => "jpg", SaveImageFormat.Bmp => "bmp", _ => "png" },
                AddExtension = true,
                OverwritePrompt = true,
                ValidateNames = true,
                CheckPathExists = true,
                RestoreDirectory = true
            };

            bool accepted = dialog.ShowDialog(this) == DialogResult.OK;
            if (!accepted) return;

            string filePath = dialog.FileName;
            SaveImageFormat chosen = ResolveFormatFromPath(filePath, (SaveImageFormat)(dialog.FilterIndex - 1));
            string? parent = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
                Directory.CreateDirectory(parent);

            _exportService.SaveToFile(_image, filePath, chosen);
            ShowStatusBadge("已保存：" + Path.GetFileName(filePath));
        }
        catch (Exception ex)
        {
            try
            {
                MessageBox.Show(this, "保存截图失败：" + Environment.NewLine + ex.Message, "ZZsnap", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            catch
            {
                // 对话框不可用（如窗口已关闭）时忽略。
            }
        }
    }

    private string ResolveSaveDirectory()
    {
        string configured = _settings.DefaultSaveDirectory;
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "ZZsnap");
        }
        try
        {
            configured = Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"'));
        }
        catch
        {
            // 保留原始配置值。
        }
        return configured;
    }

    private static SaveImageFormat ResolveFormatFromPath(string filePath, SaveImageFormat fallback)
    {
        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext switch
        {
            ".png" => SaveImageFormat.Png,
            ".jpg" or ".jpeg" => SaveImageFormat.Jpeg,
            ".bmp" => SaveImageFormat.Bmp,
            _ => Enum.IsDefined(fallback) ? fallback : SaveImageFormat.Png
        };
    }

    // ───────────────────────── WinForms 生命周期与原生消息 ─────────────────────────

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (_closed) return;
        IntPtr hwnd = Handle;
        if (_renderer is not null && _rendererHwnd != hwnd)
        {
            DisposePacer();
            _renderer.Dispose();
            _renderer = null;
        }
        if (_renderer is null)
        {
            bool forceGdi = string.Equals(Environment.GetEnvironmentVariable("ZZSNAP_FORCE_GDI_FALLBACK"), "1", StringComparison.Ordinal);
            _renderer = new Direct2DPinRenderer(_image, hwnd, GetUiScale(hwnd), forceGdi);
            _rendererHwnd = hwnd;
            _pacer = new VsyncPacer(hwnd);
            _pacerActive = false;
            _lastTickSeconds = 0;
        }
        EnableNativeShadow(hwnd);
        if (TopMost) ApplyTopMostHardware();
        if (_opacity < 0.999) ApplyOpacityHardware();
        ApplyPhysicalBounds(_windowLeft, _windowTop, _windowWidth, _windowHeight, force: true);
    }

    protected override void SetVisibleCore(bool value)
    {
        if (value && IsDisposed) return;
        base.SetVisibleCore(value);
        if (value && !_closed && IsHandleCreated)
        {
            // WinForms/Win32 显示流程可能按系统建议矩形改动窗口；此处用当前物理矩形原子钉回并同步出帧。
            ApplyPhysicalBounds(_windowLeft, _windowTop, _windowWidth, _windowHeight, force: true);
            // 构造期设置的 TopMost 在首个 HWND 创建时不会自动写入 WS_EX_TOPMOST；显示时显式钉到顶层。
            if (TopMost) ApplyTopMostHardware();
            try
            {
                Activate();
                Focus();
            }
            catch
            {
                // 激活失败不影响显示。
            }
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WmEraseBkgnd:
                // 禁止系统擦除背景，杜绝尺寸变化瞬间的白闪。
                m.Result = new IntPtr(1);
                return;
            case WmNcCalcSize:
                // 客户区 = 整个窗口；WVR_REDRAW (0x0300) 强制丢弃旧客户区内容，根治文字缩放双影。
                m.Result = m.WParam != IntPtr.Zero ? new IntPtr(0x0300) : IntPtr.Zero;
                return;
            case WmPaint:
                HandlePaintMessage();
                m.Result = IntPtr.Zero;
                return;
            case WmDpiChanged:
                // 忽略系统强制 DPI 缩放：保持物理像素尺寸与锚点稳定（Direct2D 使用 96 DPI + 物理像素 1:1）。
                m.Result = IntPtr.Zero;
                return;
            case WmAppVsync:
                OnVsyncTick();
                m.Result = IntPtr.Zero;
                return;
        }
        base.WndProc(ref m);
    }

    private void HandlePaintMessage()
    {
        if (!IsHandleCreated) return;
        IntPtr hwnd = Handle;
        IntPtr hdc = BeginPaint(hwnd, out PaintStruct ps);
        try
        {
            if (!_closed && _renderer is not null)
            {
                PinOverlayState overlay = BuildOverlayState();
                PinHoverBarRenderState hoverBar = BuildHoverBarRenderState();
                _renderer.Render(_windowWidth, _windowHeight, _currentZoom, overlay, hoverBar, hdc);
            }
        }
        finally
        {
            EndPaint(hwnd, ref ps);
        }
    }

    /// <summary>物理像素几何变更的唯一入口：SetWindowPos（NOZORDER|NOACTIVATE|NOCOPYBITS|NOREDRAW）→ 同步渲染 → ValidateRect。</summary>
    private void ApplyPhysicalBounds(int left, int top, int width, int height, bool force)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        bool changed = left != _windowLeft || top != _windowTop || width != _windowWidth || height != _windowHeight;
        _windowLeft = left;
        _windowTop = top;
        _windowWidth = width;
        _windowHeight = height;
        if (_closed || !IsHandleCreated) return;

        IntPtr hwnd = Handle;
        if (changed || force)
        {
            _ = SetWindowPos(
                hwnd,
                IntPtr.Zero,
                left,
                top,
                width,
                height,
                SwpNoZOrder | SwpNoActivate | SwpNoCopyBits | SwpNoRedraw);
        }
        RenderAndValidate(width, height);
        if (_isQuickAnnotating) SyncQuickBarPosition();
    }

    private void RenderAndValidate(int width, int height, IntPtr paintDc = default)
    {
        if (_closed || _renderer is null || !IsHandleCreated) return;
        PinOverlayState overlay = BuildOverlayState();
        PinHoverBarRenderState hoverBar = BuildHoverBarRenderState();
        _renderer.Render(width, height, _currentZoom, overlay, hoverBar, paintDc);
        _ = ValidateRect(Handle, IntPtr.Zero);
    }

    private void ApplyTopMostHardware()
    {
        if (_closed || !IsHandleCreated) return;
        _ = SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private void EnableNativeShadow(IntPtr hwnd)
    {
        try
        {
            var margins = new DwmMargins { Left = 0, Right = 0, Top = 0, Bottom = 1 };
            _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
            int policy = DwmNcrpEnabled;
            _ = DwmSetWindowAttribute(hwnd, DwmwaNcRenderingPolicy, ref policy, sizeof(int));
            int corner = DwmcpDoNotRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
            int border = DwmColorNone;
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
        }
        catch
        {
            // 原生 DWM 阴影不可用时静默降级为无阴影无边框窗口，不阻断贴图显示。
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closed)
        {
            if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
            ResetSpacePanningState();
            _closed = true;
            PauseVsync();
            StopHoverBarTimer();
        }
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _closed = true;
        if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
        ResetSpacePanningState();
        StopHoverBarTimer();
        DisposeRendererAndPacer();
        Closed?.Invoke(this, EventArgs.Empty);
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closed = true;
            if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
            ResetSpacePanningState();
            StopHoverBarTimer();
            DisposeHoverBarTimer();
            DisposeRendererAndPacer();
            _contextMenu.Dispose();
            _menuFont.Dispose();
            _menuBoldFont.Dispose();
        }
        base.Dispose(disposing);
    }

    private void DisposeRendererAndPacer()
    {
        DisposePacer();
        _renderer?.Dispose();
        _renderer = null;
        _rendererHwnd = IntPtr.Zero;
    }

    // ───────────────────────── VSync 节拍器与缩放动画 ─────────────────────────

    private static double NowSeconds() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    private void EnsureVsyncRunning()
    {
        if (_closed || !IsHandleCreated) return;
        if (_pacer is null) _pacer = new VsyncPacer(Handle);
        if (_pacerActive) return;
        _pacerActive = true;
        _lastTickSeconds = NowSeconds();
        try
        {
            _pacer.Start();
        }
        catch (Exception ex)
        {
            _pacerActive = false;
            if (_renderer is not null) _renderer.LastError = "启动 VSync 节拍器失败: " + ex.Message;
        }
    }

    private void PauseVsync()
    {
        _pacerActive = false;
        _pacer?.Pause();
    }

    private void DisposePacer()
    {
        _pacerActive = false;
        VsyncPacer? pacer = _pacer;
        _pacer = null;
        pacer?.Dispose();
    }

    private void OnVsyncTick()
    {
        if (_closed || _pacer is null) return;
        // 每条 WM_APP_VSYNC 已送达 UI 线程：立刻释放合并标志，节拍器线程下一 VBlank 才能继续投递。
        _pacer.NotifyTickProcessed();
        double now = NowSeconds();
        double dt = _lastTickSeconds > 0 ? now - _lastTickSeconds : 1.0 / 60.0;
        _lastTickSeconds = now;
        if (!double.IsFinite(dt) || dt < 0) dt = 1.0 / 60.0;

        bool zoomChanged = false;
        if (Math.Abs(_targetZoom - _currentZoom) > 1e-12)
        {
            double next = PinZoomGeometry.ComputeAnimatedZoom(_currentZoom, _targetZoom, dt);
            if (Math.Abs(next - _currentZoom) > 1e-12)
            {
                _currentZoom = next;
                zoomChanged = true;
            }
        }

        bool hoverChanged = false;
        if (Math.Abs(_borderHoverAlpha - _borderHoverTarget) > 1e-9)
        {
            double clampedDt = Math.Min(Math.Max(dt, 0.0), PinZoomGeometry.MaxFrameDtSeconds);
            double k = 1.0 - Math.Exp(-HoverRate * clampedDt);
            double nextHover = _borderHoverAlpha + (_borderHoverTarget - _borderHoverAlpha) * k;
            if (Math.Abs(_borderHoverTarget - nextHover) < HoverSnapEpsilon) nextHover = _borderHoverTarget;
            if (Math.Abs(nextHover - _borderHoverAlpha) > 1e-6)
            {
                _borderHoverAlpha = nextHover;
                hoverChanged = true;
            }
        }

        bool badgeChanged = UpdateBadgeAlphas(now);

        if (zoomChanged)
        {
            if (_anchor.IsValid)
            {
                // 直接由锁存的浮点锚点 + 当前缩放推导整数窗口矩形：锚点误差 ≤ 0.5px，永不从取整后的 GetWindowRect 反算。
                PhysicalRect bounds = _anchor.GetRoundedBounds(_pixelWidth, _pixelHeight, _currentZoom);
                ApplyPhysicalBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height, force: false);
            }
            else
            {
                int width = Math.Max(1, (int)Math.Round(_pixelWidth * _currentZoom, MidpointRounding.AwayFromZero));
                int height = Math.Max(1, (int)Math.Round(_pixelHeight * _currentZoom, MidpointRounding.AwayFromZero));
                ApplyPhysicalBounds(_windowLeft, _windowTop, width, height, force: false);
            }
        }
        else if (hoverChanged || badgeChanged)
        {
            RenderAndValidate(_windowWidth, _windowHeight);
        }

        bool zoomAnimating = Math.Abs(_targetZoom - _currentZoom) > 1e-12;
        bool hoverAnimating = Math.Abs(_borderHoverAlpha - _borderHoverTarget) > 1e-9;
        bool badgesActive = IsAnyBadgeActive(now);
        if (!zoomAnimating && !hoverAnimating && !badgesActive)
        {
            PauseVsync();
        }
    }

    /// <summary>从实际窗口矩形同步跟踪状态（仅当外部移动/改变窗口后调用）。</summary>
    private void SyncWindowFromActual()
    {
        if (_closed || !IsHandleCreated) return;
        if (GetWindowRect(Handle, out NativeRect rect) && rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (rect.Left != _windowLeft || rect.Top != _windowTop || width != _windowWidth || height != _windowHeight)
            {
                _windowLeft = rect.Left;
                _windowTop = rect.Top;
                _windowWidth = width;
                _windowHeight = height;
                _anchor = default;
            }
        }
    }

    private void SyncWindowFromActualIfIdle()
    {
        if (Math.Abs(_targetZoom - _currentZoom) > 1e-12) return;
        SyncWindowFromActual();
    }

    // ───────────────────────── 鼠标交互 ─────────────────────────

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        ResetSpacePanningState();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        ResetSpacePanningState();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        ResetSpacePanningState();
    }

    /// <summary>复位快标 Space 平移态并刷新光标：失焦 / 捕获变更 / 关闭 / 退出快标时调用，避免 KeyUp 丢失后卡死为平移模式。</summary>
    private void ResetSpacePanningState()
    {
        bool wasPanning = _isSpacePanning;
        _isSpacePanning = false;
        if (!wasPanning || _closed || IsDisposed || !IsHandleCreated) return;
        UpdateHoverCursor(_isQuickAnnotating ? -1 : _hoveredButtonIndex);
    }

    private static bool IsSpaceKeyCurrentlyDown()
        => (GetAsyncKeyState((int)Keys.Space) & 0x8000) != 0;

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (_closed)
        {
            base.OnMouseDown(e);
            return;
        }
        if (_isQuickAnnotating)
        {
            if (e.Button == MouseButtons.Middle)
            {
                _isMiddlePanning = true;
                _ = GetCursorPos(out _lastPanCursor);
                Capture = true;
                return;
            }
            if (e.Button == MouseButtons.Left)
            {
                _lastLeftDownTimestamp = 0;
                if (_isSpacePanning)
                {
                    // Space 平移前二次校验真实物理按键（Control.ModifierKeys 不含 Space），
                    // 防止失焦导致 KeyUp 丢失后残留的 _isSpacePanning 卡死画布落笔。
                    if (!IsSpaceKeyCurrentlyDown())
                    {
                        ResetSpacePanningState();
                    }
                    else
                    {
                        // 按住 Space + 左键：沿用原生窗口拖动（HT_CAPTION），松手后同步浮条停靠位置。
                        try
                        {
                            Activate();
                            ReleaseCapture();
                            _ = SendMessage(Handle, WmNcLButtonDown, HtCaption, IntPtr.Zero);
                        }
                        finally
                        {
                            if (!_closed && IsHandleCreated)
                            {
                                SyncWindowFromActual();
                                _anchor = default;
                                RenderAndValidate(_windowWidth, _windowHeight);
                                SyncQuickBarPosition();
                            }
                        }
                        return;
                    }
                }
                if (!_isQuickDrawing)
                {
                    BeginQuickStroke(ClientToImagePoint(e.X, e.Y));
                }
                return;
            }
            base.OnMouseDown(e);
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            // 悬停浮条命中：进入按钮按下态并吞掉本次左键，绝不启动窗口拖动 / 双击关闭。
            int hoverHit = HitTestHoverButton(e.X, e.Y);
            if (hoverHit >= 0)
            {
                _lastLeftDownTimestamp = 0;
                _hoveredButtonIndex = hoverHit;
                _pressedButtonIndex = hoverHit;
                _targetHoverAlpha = 1f;
                UpdateHoverCursor(hoverHit);
                StartHoverBarAnimation();
                if (IsHandleCreated) RenderAndValidate(_windowWidth, _windowHeight);
                return;
            }

            long now = Stopwatch.GetTimestamp();
            bool doubleClickByTime = false;
            if (_lastLeftDownTimestamp != 0)
            {
                double seconds = (now - _lastLeftDownTimestamp) / (double)Stopwatch.Frequency;
                Size doubleClickSize = SystemInformation.DoubleClickSize;
                if (seconds <= SystemInformation.DoubleClickTime / 1000.0 &&
                    Math.Abs(e.X - _lastLeftDownX) <= Math.Max(1, doubleClickSize.Width) &&
                    Math.Abs(e.Y - _lastLeftDownY) <= Math.Max(1, doubleClickSize.Height))
                {
                    doubleClickByTime = true;
                }
            }
            if (e.Clicks >= 2 || doubleClickByTime)
            {
                _lastLeftDownTimestamp = 0;
                Close();
                return;
            }
            _lastLeftDownTimestamp = now;
            _lastLeftDownX = e.X;
            _lastLeftDownY = e.Y;
            try
            {
                Activate();
                ReleaseCapture();
                _ = SendMessage(Handle, WmNcLButtonDown, HtCaption, IntPtr.Zero);
            }
            finally
            {
                if (!_closed && IsHandleCreated)
                {
                    SyncWindowFromActual();
                    _anchor = default;
                    RenderAndValidate(_windowWidth, _windowHeight);
                }
            }
            return;
        }
        base.OnMouseDown(e);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (_closed) return;
        double steps = e.Delta / 120.0;
        if (Math.Abs(steps) < 0.01) steps = Math.Sign(e.Delta);
        if (steps == 0) return;

        if ((ModifierKeys & Keys.Control) != 0)
        {
            // Ctrl + 滚轮：30%–100% 透明度（每格 5%），直接走 Win32 分层窗口硬件 alpha。
            SetOpacity(_opacity + steps * OpacityStep, showBadge: true);
            return;
        }
        HandleZoomWheel(steps);
    }

    private void HandleZoomWheel(double steps)
    {
        if (_closed) return;
        SyncWindowFromActualIfIdle();

        double newTarget = PinZoomGeometry.ComputeTargetZoom(_targetZoom, steps);
        bool targetChanged = Math.Abs(newTarget - _targetZoom) > 1e-12;
        _targetZoom = newTarget;

        if (targetChanged && GetCursorPos(out NativePoint cursor))
        {
            if (_anchor.IsValid && _anchor.IsCursorLocked(cursor.X, cursor.Y))
            {
                // 光标在 3px 锁定范围内：沿用原浮点锚点，绝不从取整后的 GetWindowRect 反算，避免文字左右微抖。
            }
            else if (_anchor.IsValid)
            {
                // 光标明显移动：基于当前浮点矩形平滑更新锚点。
                PinFloatingRect currentFloat = _anchor.GetFloatingRect(_pixelWidth, _pixelHeight, _currentZoom);
                _anchor = _anchor.MoveCursorTo(currentFloat, cursor.X, cursor.Y);
            }
            else
            {
                _anchor = PinZoomAnchor.CreateFromBounds(new PhysicalRect(_windowLeft, _windowTop, _windowWidth, _windowHeight), cursor.X, cursor.Y);
            }
        }

        ShowZoomBadge();
        EnsureVsyncRunning();
        if (!targetChanged)
        {
            // 已到达 25% / 400% 边界：仍刷新缩放胶囊，并立即补偿渲染。
            RenderAndValidate(_windowWidth, _windowHeight);
        }
    }

    private void ResetZoom()
    {
        if (_closed) return;
        SyncWindowFromActualIfIdle();
        PinFloatingRect currentFloat = _anchor.IsValid
            ? _anchor.GetFloatingRect(_pixelWidth, _pixelHeight, _currentZoom)
            : new PinFloatingRect(_windowLeft, _windowTop, _windowWidth, _windowHeight);
        int cursorX = _windowLeft + _windowWidth / 2;
        int cursorY = _windowTop + _windowHeight / 2;
        if (GetCursorPos(out NativePoint cursor))
        {
            cursorX = cursor.X;
            cursorY = cursor.Y;
        }
        _anchor = PinZoomAnchor.CreateCentered(currentFloat, cursorX, cursorY);
        _targetZoom = 1.0;
        ShowBadge(_zoomBadge, "100%", false, BadgeHoldMs / 1000.0);
        EnsureVsyncRunning();
        if (Math.Abs(_currentZoom - 1.0) < 1e-12)
        {
            RenderAndValidate(_windowWidth, _windowHeight);
        }
    }

    private void NudgeWindowPhysical(int deltaX, int deltaY)
    {
        if (_closed) return;
        if (Math.Abs(_targetZoom - _currentZoom) <= 1e-12)
            SyncWindowFromActual();
        _anchor = default;
        ApplyPhysicalBounds(_windowLeft + deltaX, _windowTop + deltaY, _windowWidth, _windowHeight, force: true);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_closed) return;
        if (_isMiddlePanning)
        {
            if ((e.Button & MouseButtons.Middle) == 0)
            {
                EndMiddlePan();
                return;
            }
            if (GetCursorPos(out NativePoint cursor))
            {
                int dx = cursor.X - _lastPanCursor.X;
                int dy = cursor.Y - _lastPanCursor.Y;
                _lastPanCursor = cursor;
                if (dx != 0 || dy != 0)
                    ApplyPhysicalBounds(_windowLeft + dx, _windowTop + dy, _windowWidth, _windowHeight, force: true);
            }
            return;
        }
        if (_isQuickAnnotating)
        {
            if (_isQuickDrawing)
            {
                bool constrain = (ModifierKeys & (Keys.Shift | Keys.Alt)) != 0;
                UpdateQuickStroke(ClientToImagePoint(e.X, e.Y), constrain);
            }
            return;
        }
        UpdateHoverBarFromPointer(e.X, e.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (_closed)
        {
            base.OnMouseUp(e);
            return;
        }
        if (_isMiddlePanning && e.Button == MouseButtons.Middle)
        {
            EndMiddlePan();
            return;
        }
        if (_isQuickAnnotating)
        {
            if (e.Button == MouseButtons.Left && _isQuickDrawing)
            {
                EndQuickStroke();
            }
            return;
        }
        if (e.Button == MouseButtons.Left && _pressedButtonIndex >= 0)
        {
            int pressed = _pressedButtonIndex;
            _pressedButtonIndex = -1;
            int hit = HitTestHoverButton(e.X, e.Y);
            _hoveredButtonIndex = hit;
            UpdateHoverCursor(hit);
            if (IsHandleCreated) RenderAndValidate(_windowWidth, _windowHeight);
            if (hit == pressed)
            {
                switch (pressed)
                {
                    case PinHoverToolbarLayout.EditButtonIndex:
                        RequestSecondaryEdit();
                        break;
                    case PinHoverToolbarLayout.CopyButtonIndex:
                        CopyImageToClipboard();
                        break;
                    case PinHoverToolbarLayout.SaveButtonIndex:
                        SaveImageAs();
                        break;
                    case PinHoverToolbarLayout.CloseButtonIndex:
                        Close();
                        break;
                }
            }
            return;
        }
        base.OnMouseUp(e);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (_closed) return;
        _borderHoverTarget = 1.0;
        EnsureVsyncRunning();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_closed) return;
        _borderHoverTarget = 0.0;
        // 鼠标移出窗口：浮条目标透明度归 0、清空悬停/按下态并淡出，恢复原拖动光标。
        _targetHoverAlpha = 0f;
        _hoveredButtonIndex = -1;
        _pressedButtonIndex = -1;
        UpdateHoverCursor(-1);
        if (!_isQuickAnnotating) StartHoverBarAnimation();
        EnsureVsyncRunning();
    }

    // ───────────────────────── 悬停浮条交互与淡入淡出（UI Timer，零后台线程） ─────────────────────────

    private static int NormalizeHoverButtonIndex(int index)
        => index >= 0 && index < PinHoverToolbarLayout.ButtonCount ? index : -1;

    private const float HoverBarHitAlphaThreshold = 0.5f;

    private bool IsHoverBarVisibleForHitTest
        => _hoverAlpha >= HoverBarHitAlphaThreshold && _targetHoverAlpha > HoverBarHitAlphaThreshold;

    private int HitTestHoverButton(int x, int y)
        => IsHoverBarVisibleForHitTest
            ? PinHoverToolbarLayout.HitTest(_windowWidth, _windowHeight, x, y)
            : -1;

    /// <summary>胶囊不可命中时清空按下态；淡出跌破可见阈值后同时清空悬停索引并恢复光标，避免松手误触发按钮。</summary>
    private void ClearHoverHitStateIfHidden()
    {
        if (IsHoverBarVisibleForHitTest) return;
        _pressedButtonIndex = -1;
        if (_hoverAlpha < HoverBarHitAlphaThreshold && _targetHoverAlpha <= HoverBarHitAlphaThreshold)
        {
            _hoveredButtonIndex = -1;
            if (!_isQuickAnnotating) UpdateHoverCursor(-1);
        }
    }

    private void UpdateHoverCursor(int hoveredButtonIndex)
    {
        if (_isQuickAnnotating)
        {
            Cursor desiredQuick = _isSpacePanning ? Cursors.SizeAll : Cursors.Cross;
            if (!ReferenceEquals(Cursor, desiredQuick)) Cursor = desiredQuick;
            return;
        }
        Cursor desired = hoveredButtonIndex >= 0 ? Cursors.Hand : Cursors.Default;
        if (!ReferenceEquals(Cursor, desired)) Cursor = desired;
    }

    private void UpdateHoverBarFromPointer(int x, int y)
    {
        bool layoutValid = PinHoverToolbarLayout.TryCompute(_windowWidth, _windowHeight, out _);
        int hit = layoutValid ? PinHoverToolbarLayout.HitTest(_windowWidth, _windowHeight, x, y) : -1;
        bool hoveredChanged = hit != _hoveredButtonIndex;
        _hoveredButtonIndex = hit;
        UpdateHoverCursor(hit);
        float wanted = layoutValid ? 1f : 0f;
        bool targetChanged = Math.Abs(_targetHoverAlpha - wanted) > 1e-6f;
        if (targetChanged) _targetHoverAlpha = wanted;
        if (targetChanged || Math.Abs(_hoverAlpha - _targetHoverAlpha) > 1e-6f)
            StartHoverBarAnimation();
        if (hoveredChanged && IsHandleCreated)
            RenderAndValidate(_windowWidth, _windowHeight);
    }

    private void StartHoverBarAnimation()
    {
        if (_closed || IsDisposed || _hoverBarTimerDisposed) return;
        if (Math.Abs(_hoverAlpha - _targetHoverAlpha) <= 1e-6f)
        {
            _hoverAlpha = _targetHoverAlpha;
            StopHoverBarTimer();
            return;
        }
        _lastHoverBarTickSeconds = NowSeconds();
        if (!_hoverBarTimer.Enabled) _hoverBarTimer.Start();
    }

    private void StopHoverBarTimer()
    {
        if (_hoverBarTimerDisposed) return;
        _hoverBarTimer.Stop();
        _lastHoverBarTickSeconds = 0;
    }

    private void DisposeHoverBarTimer()
    {
        if (_hoverBarTimerDisposed) return;
        _hoverBarTimerDisposed = true;
        _hoverBarTimer.Tick -= OnHoverBarTimerTick;
        _hoverBarTimer.Dispose();
    }

    private void OnHoverBarTimerTick(object? sender, EventArgs e)
    {
        if (_closed || IsDisposed || _hoverBarTimerDisposed)
        {
            StopHoverBarTimer();
            return;
        }
        double now = NowSeconds();
        double dt = _lastHoverBarTickSeconds > 0 ? now - _lastHoverBarTickSeconds : HoverBarTimerIntervalMs / 1000.0;
        _lastHoverBarTickSeconds = now;
        if (!double.IsFinite(dt) || dt <= 0) dt = HoverBarTimerIntervalMs / 1000.0;
        dt = Math.Min(dt, 0.05);

        float current = _hoverAlpha;
        float target = _targetHoverAlpha;
        if (Math.Abs(target - current) <= 1e-6f)
        {
            _hoverAlpha = target;
            StopHoverBarTimer();
            ClearHoverHitStateIfHidden();
            return;
        }
        float k = (float)(1.0 - Math.Exp(-HoverBarFadeRate * dt));
        float next = current + (target - current) * k;
        bool reached = Math.Abs(target - next) <= HoverBarSnapEpsilon;
        if (reached) next = target;
        next = Math.Clamp(next, 0f, 1f);
        if (Math.Abs(next - current) > 1e-7f || reached)
        {
            _hoverAlpha = next;
            ClearHoverHitStateIfHidden();
            if (!_closed && IsHandleCreated) RenderAndValidate(_windowWidth, _windowHeight);
        }
        if (reached) StopHoverBarTimer();
    }

    // ───────────────────────── 键盘快捷键 ─────────────────────────

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_closed)
        {
            base.OnKeyDown(e);
            return;
        }

        Keys key = e.KeyCode;
        bool ctrl = e.Control;
        bool shift = e.Shift;
        bool alt = e.Alt;

        // A（无修饰键）：切换进入 / 退出轻量化就地标注模式。
        if (key == Keys.A && !ctrl && !alt && !shift)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
            else EnterQuickAnnotateMode();
            return;
        }

        if (_isQuickAnnotating)
        {
            // Esc 在快标态下只退出快标、不关闭贴图窗口；退出后再按 Esc 才关闭贴图。
            if (key == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ExitQuickAnnotateMode(commitActiveDraft: true);
                return;
            }
            if (ctrl && !alt && key == Keys.Z)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                if (shift) QuickAnnotateRedo();
                else QuickAnnotateUndo();
                return;
            }
            if (ctrl && !alt && key == Keys.Y)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                QuickAnnotateRedo();
                return;
            }
            if (!ctrl && !alt && !shift)
            {
                AnnotationToolKind? digitTool = key switch
                {
                    Keys.D1 or Keys.NumPad1 => AnnotationToolKind.Brush,
                    Keys.D2 or Keys.NumPad2 => AnnotationToolKind.Highlighter,
                    Keys.D3 or Keys.NumPad3 => AnnotationToolKind.Arrow,
                    Keys.D4 or Keys.NumPad4 => AnnotationToolKind.Rectangle,
                    Keys.D5 or Keys.NumPad5 => AnnotationToolKind.NumberMarker,
                    Keys.D6 or Keys.NumPad6 => AnnotationToolKind.Mosaic,
                    _ => null
                };
                if (digitTool is AnnotationToolKind quickTool)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    SelectQuickTool(quickTool);
                    return;
                }
                if (key == Keys.Space)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    if (!_isSpacePanning)
                    {
                        _isSpacePanning = true;
                        UpdateHoverCursor(-1);
                    }
                    return;
                }
            }
        }

        if (key == Keys.Escape)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            Close();
            return;
        }

        // Ctrl 组合键：关闭 / 复制 / 保存 / 透明度微调。
        if (ctrl && !alt)
        {
            if (key == Keys.W)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                if (shift) CloseAllPins();
                else Close();
                return;
            }
            if (key == Keys.C)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                CopyImageToClipboard();
                return;
            }
            if (key == Keys.S)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                if (shift) QuickSaveImage();
                else SaveImageAs();
                return;
            }
            if (key == Keys.O && shift)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                RequestOcr();
                return;
            }
            if (key == Keys.Down || key == Keys.Up)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                SetOpacity(key == Keys.Down ? _opacity - OpacityStep : _opacity + OpacityStep, showBadge: true);
                return;
            }
        }

        // E / Ctrl+E：二次编辑。
        if (key == Keys.E && !alt && !shift)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            RequestSecondaryEdit();
            return;
        }

        // + / - 与 0 / 1：平滑缩放与 100% 复位（有无 Ctrl 均可）。
        if (!alt && (key == Keys.Oemplus || key == Keys.Add))
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            HandleZoomWheel(1.0);
            return;
        }
        if (!alt && (key == Keys.OemMinus || key == Keys.Subtract))
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            HandleZoomWheel(-1.0);
            return;
        }
        if (!alt && (key == Keys.D0 || key == Keys.NumPad0 || key == Keys.D1 || key == Keys.NumPad1))
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            ResetZoom();
            return;
        }

        // [ / ]：步进调整透明度（Ctrl+Up / Ctrl+Down 已在上方处理）。
        if (!alt && key == Keys.OemOpenBrackets)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            SetOpacity(_opacity - OpacityStep, showBadge: true);
            return;
        }
        if (!alt && key == Keys.OemCloseBrackets)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            SetOpacity(_opacity + OpacityStep, showBadge: true);
            return;
        }

        // 无修饰键单键：T 置顶 / R 旋转 / H 翻转。
        if (!ctrl && !alt && !shift)
        {
            if (key == Keys.T)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ToggleTopMost();
                return;
            }
            if (key == Keys.R)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                Rotate90Clockwise();
                return;
            }
            if (key == Keys.H)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                FlipHorizontal();
                return;
            }
            if (key == Keys.O)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                RequestOcr();
                return;
            }
        }

        // 方向键微调：普通 1px，按住 Shift 加速到 10px。
        if (!ctrl && !alt && (key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down))
        {
            int step = shift ? 10 : 1;
            int dx = key == Keys.Left ? -step : key == Keys.Right ? step : 0;
            int dy = key == Keys.Up ? -step : key == Keys.Down ? step : 0;
            NudgeWindowPhysical(dx, dy);
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space)
        {
            ResetSpacePanningState();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }
        base.OnKeyUp(e);
    }

    // ───────────────────────── 透明度（Win32 分层窗口硬件 alpha） ─────────────────────────

    private void SetOpacity(double value, bool showBadge)
    {
        if (_closed) return;
        _opacity = Math.Clamp(double.IsFinite(value) ? value : 1.0, MinOpacity, MaxOpacity);
        ApplyOpacityHardware();
        RefreshMenuState();
        if (showBadge)
        {
            string label = "Opacity " + Math.Round(_opacity * 100.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";
            ShowBadge(_opacityBadge, label, false, BadgeHoldMs / 1000.0);
            EnsureVsyncRunning();
            RenderAndValidate(_windowWidth, _windowHeight);
        }
    }

    /// <summary>低于 100% 时加 WS_EX_LAYERED + SetLayeredWindowAttributes(LWA_ALPHA)；恢复 100% 时移除分层样式并同步重绘。</summary>
    private void ApplyOpacityHardware()
    {
        if (_closed || !IsHandleCreated) return;
        IntPtr hwnd = Handle;
        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if (_opacity >= 0.999)
        {
            if ((exStyle & WsExLayered) != 0)
            {
                _ = SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle & ~WsExLayered));
                _ = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
                _ = RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RdwInvalidate | RdwAllChildren | RdwUpdateNow);
                RenderAndValidate(_windowWidth, _windowHeight);
            }
            return;
        }

        bool addedLayered = false;
        if ((exStyle & WsExLayered) == 0)
        {
            _ = SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle | WsExLayered));
            addedLayered = true;
        }
        byte alpha = (byte)Math.Clamp((int)Math.Round(_opacity * 255.0, MidpointRounding.AwayFromZero), 0, 254);
        _ = SetLayeredWindowAttributes(hwnd, 0, alpha, LwaAlpha);
        if (addedLayered)
        {
            _ = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
        }
    }

    // ───────────────────────── 胶囊状态 ─────────────────────────

    private sealed class BadgeState
    {
        public string Text = string.Empty;
        public bool IsError;
        public double HoldUntilSeconds;
        public double Alpha;
    }

    private static void ShowBadge(BadgeState state, string text, bool isError, double holdSeconds)
    {
        state.Text = text;
        state.IsError = isError;
        state.HoldUntilSeconds = NowSeconds() + holdSeconds;
        state.Alpha = 1.0;
    }

    private static double ComputeBadgeAlpha(BadgeState state, double now)
    {
        if (string.IsNullOrEmpty(state.Text)) return 0.0;
        if (now < state.HoldUntilSeconds) return 1.0;
        double elapsed = now - state.HoldUntilSeconds;
        if (elapsed >= BadgeFadeSeconds) return 0.0;
        return 1.0 - elapsed / BadgeFadeSeconds;
    }

    private static bool UpdateBadgeAlpha(BadgeState state, double now)
    {
        double alpha = ComputeBadgeAlpha(state, now);
        if (Math.Abs(alpha - state.Alpha) > 1e-6)
        {
            state.Alpha = alpha;
            return true;
        }
        return false;
    }

    private bool UpdateBadgeAlphas(double now)
    {
        bool changed = UpdateBadgeAlpha(_zoomBadge, now);
        changed |= UpdateBadgeAlpha(_opacityBadge, now);
        changed |= UpdateBadgeAlpha(_statusBadge, now);
        return changed;
    }

    private bool IsAnyBadgeActive(double now)
    {
        return IsBadgeActive(_zoomBadge, now) || IsBadgeActive(_opacityBadge, now) || IsBadgeActive(_statusBadge, now);
    }

    private static bool IsBadgeActive(BadgeState state, double now)
        => !string.IsNullOrEmpty(state.Text) && (state.Alpha > 1e-6 || now < state.HoldUntilSeconds + BadgeFadeSeconds);

    private PinOverlayState BuildOverlayState() => new()
    {
        RimAlpha = 1.0,
        HoverAlpha = _borderHoverAlpha,
        ZoomBadgeAlpha = _zoomBadge.Alpha,
        ZoomBadgeText = _zoomBadge.Alpha > BadgeAlphaEpsilon ? _zoomBadge.Text : string.Empty,
        OpacityBadgeAlpha = _opacityBadge.Alpha,
        OpacityBadgeText = _opacityBadge.Alpha > BadgeAlphaEpsilon ? _opacityBadge.Text : string.Empty,
        StatusBadgeAlpha = _statusBadge.Alpha,
        StatusBadgeText = _statusBadge.Alpha > BadgeAlphaEpsilon ? _statusBadge.Text : string.Empty,
        StatusIsError = _statusBadge.IsError
    };

    private PinHoverBarRenderState BuildHoverBarRenderState()
    {
        // 就地快标期间强制隐藏悬停 4 按钮浮条，杜绝绘制时误触编辑/复制/保存/关闭。
        if (_isQuickAnnotating) return PinHoverBarRenderState.Hidden;
        // 仅当按下按钮与当前悬停按钮一致时呈现按下高亮（拖出按钮即恢复普通悬停态）。
        int effectivePressed = _pressedButtonIndex >= 0 && _pressedButtonIndex == _hoveredButtonIndex ? _pressedButtonIndex : -1;
        return new PinHoverBarRenderState(_hoverAlpha, _hoveredButtonIndex, effectivePressed, _isDarkTheme);
    }

    private void ShowZoomBadge(string? text = null)
    {
        string label = text ?? (Math.Round(_targetZoom * 100.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%");
        ShowBadge(_zoomBadge, label, false, BadgeHoldMs / 1000.0);
    }

    private void ShowStatusBadge(string message, bool isError = false)
    {
        if (_closed) return;
        string text = message.Length > 48 ? message[..47] + "…" : message;
        ShowBadge(_statusBadge, text, isError, StatusBadgeHoldMs / 1000.0);
        EnsureVsyncRunning();
        RenderAndValidate(_windowWidth, _windowHeight);
    }

    // ───────────────────────── 右键菜单 ─────────────────────────

    private ContextMenuStrip BuildContextMenu(
        out ToolStripMenuItem topmostItem,
        out List<(ToolStripMenuItem Item, double Value)> opacityItems)
    {
        var menu = new ContextMenuStrip { ShowImageMargin = false, Font = _menuFont };

        var editItem = new ToolStripMenuItem("编辑标注")
        {
            ShortcutKeyDisplayString = "E / Ctrl+E",
            Font = _menuBoldFont
        };
        editItem.Click += (_, _) => RequestSecondaryEdit();

        var quickAnnotateItem = new ToolStripMenuItem("就地快标")
        {
            ShortcutKeyDisplayString = "A",
            CheckOnClick = false
        };
        quickAnnotateItem.Click += (_, _) =>
        {
            if (_isQuickAnnotating) ExitQuickAnnotateMode(commitActiveDraft: true);
            else EnterQuickAnnotateMode();
        };
        _quickAnnotateMenuItem = quickAnnotateItem;

        var ocrItem = new ToolStripMenuItem("识别文字")
        {
            ShortcutKeyDisplayString = "O",
            Enabled = _onOcrRequested is not null
        };
        ocrItem.Click += (_, _) => RequestOcr();

        var copyItem = new ToolStripMenuItem("复制图像") { ShortcutKeyDisplayString = "Ctrl+C" };
        copyItem.Click += (_, _) => CopyImageToClipboard();

        var saveAsItem = new ToolStripMenuItem("另存为...") { ShortcutKeyDisplayString = "Ctrl+S" };
        saveAsItem.Click += (_, _) => SaveImageAs();

        var quickSaveItem = new ToolStripMenuItem("快速保存") { ShortcutKeyDisplayString = "Ctrl+Shift+S" };
        quickSaveItem.Click += (_, _) => QuickSaveImage();

        var resetZoomItem = new ToolStripMenuItem("重置 100% 大小") { ShortcutKeyDisplayString = "0" };
        resetZoomItem.Click += (_, _) => ResetZoom();

        var rotateItem = new ToolStripMenuItem("顺时针旋转 90°") { ShortcutKeyDisplayString = "R" };
        rotateItem.Click += (_, _) => Rotate90Clockwise();

        var flipItem = new ToolStripMenuItem("水平翻转") { ShortcutKeyDisplayString = "H" };
        flipItem.Click += (_, _) => FlipHorizontal();

        topmostItem = new ToolStripMenuItem("置顶显示") { CheckOnClick = true, Checked = true, ShortcutKeyDisplayString = "T" };
        ToolStripMenuItem topItem = topmostItem;
        topItem.Click += (_, _) =>
        {
            TopMost = topItem.Checked;
            RefreshMenuState();
            ShowStatusBadge(TopMost ? "已置顶" : "已取消置顶");
        };

        var opacityRoot = new ToolStripMenuItem("透明度") { ShortcutKeyDisplayString = "[ / ]" };
        opacityItems = new List<(ToolStripMenuItem Item, double Value)>();
        foreach (double value in new[] { 1.0, 0.8, 0.6, 0.4 })
        {
            double captured = value;
            var item = new ToolStripMenuItem(Math.Round(value * 100.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%")
            {
                Checked = Math.Abs(_opacity - value) < 0.005
            };
            item.Click += (_, _) => SetOpacity(captured, showBadge: true);
            opacityRoot.DropDownItems.Add(item);
            opacityItems.Add((item, value));
        }

        var closeItem = new ToolStripMenuItem("关闭贴图") { ShortcutKeyDisplayString = "Esc" };
        closeItem.Click += (_, _) => Close();

        var closeAllItem = new ToolStripMenuItem("关闭全部贴图") { ShortcutKeyDisplayString = "Ctrl+Shift+W" };
        closeAllItem.Click += (_, _) => CloseAllPins();

        menu.Items.AddRange(new ToolStripItem[]
        {
            editItem,
            quickAnnotateItem,
            ocrItem,
            copyItem,
            saveAsItem,
            quickSaveItem,
            new ToolStripSeparator(),
            resetZoomItem,
            rotateItem,
            flipItem,
            topmostItem,
            opacityRoot,
            new ToolStripSeparator(),
            closeItem,
            closeAllItem
        });
        return menu;
    }

    private void RefreshMenuState()
    {
        _topmostMenuItem.Checked = TopMost;
        if (_quickAnnotateMenuItem is not null) _quickAnnotateMenuItem.Checked = _isQuickAnnotating;
        foreach ((ToolStripMenuItem item, double value) in _opacityMenuItems)
            item.Checked = Math.Abs(_opacity - value) < 0.005;
    }

    private void CloseAllPins()
    {
        if (_onCloseAllRequested is not null)
        {
            _onCloseAllRequested();
            return;
        }
        var pins = new List<PinWindow>();
        foreach (Form form in Application.OpenForms)
        {
            if (form is PinWindow pin) pins.Add(pin);
        }
        if (pins.Count > 0)
        {
            foreach (PinWindow pin in pins)
            {
                try { pin.Close(); } catch { /* 关闭全部时容忍已关闭窗口 */ }
            }
        }
        else
        {
            Close();
        }
    }

    // ───────────────────────── 轻量化就地标注（Wave 2B：独立 WPF 浮条 + Direct2D 纹理就地更新） ─────────────────────────

    internal PinQuickAnnotateBarWindow? QuickAnnotateBarForTest => _quickAnnotateBar;

    /// <summary>
    /// 进入就地标注：以无损底图 + 既有标注初始化独立标注引擎，创建无焦点 WPF 浮条并停靠在贴图旁；
    /// WinForms 子控件数量保持为 0，贴图仍由 Direct2D 硬件直绘、仅就地替换 GPU 纹理。
    /// </summary>
    internal void EnterQuickAnnotateMode()
    {
        if (_closed || IsDisposed || _isQuickAnnotating) return;
        PinQuickAnnotateBarWindow? bar = null;
        try
        {
            var engine = new AnnotationEngine();
            // 逐条载入既有标注并建立逐条可撤销快照：Ctrl+Z 既能撤新画的，也能一路回退旧标注。
            engine.LoadInitialItems(_annotations);

            _quickEngine = engine;
            _quickMosaicContext = null;
            _quickDraftStart = default;
            _isQuickDrawing = false;
            ResetSpacePanningState();
            _isMiddlePanning = false;
            _isQuickAnnotating = true;

            // 隐藏悬停 4 按钮浮条：快标期间鼠标移动只作用于画布，避免误触编辑 / 复制 / 保存 / 关闭。
            _targetHoverAlpha = 0f;
            _hoverAlpha = 0f;
            _hoveredButtonIndex = -1;
            _pressedButtonIndex = -1;
            StopHoverBarTimer();

            bar = new PinQuickAnnotateBarWindow(_isDarkTheme);
            bar.ToolSelected += OnQuickBarToolSelected;
            bar.ColorSelected += OnQuickBarColorSelected;
            bar.ThicknessSelected += OnQuickBarThicknessSelected;
            bar.UndoRequested += OnQuickBarUndoRequested;
            bar.RedoRequested += OnQuickBarRedoRequested;
            bar.FinishRequested += OnQuickBarFinishRequested;
            _quickAnnotateBar = bar;

            PushQuickBarState();
            bar.PositionNearPin(CurrentVirtualPhysicalBounds);
            bar.Show();
            bar.PositionNearPin(CurrentVirtualPhysicalBounds);

            Cursor = Cursors.Cross;
            RefreshMenuState();
            RenderAndValidate(_windowWidth, _windowHeight);
            ShowStatusBadge("就地标注：A / Esc 完成");
        }
        catch (Exception ex)
        {
            _isQuickAnnotating = false;
            _isQuickDrawing = false;
            ResetSpacePanningState();
            _isMiddlePanning = false;
            _quickEngine = null;
            _quickMosaicContext = null;
            _quickAnnotateBar = null;
            if (bar is not null)
            {
                UnbindQuickBar(bar);
                try { bar.Close(); } catch { /* 浮条可能未完成创建 */ }
            }
            if (!_closed && !IsDisposed)
            {
                Cursor = Cursors.SizeAll;
                RefreshMenuState();
                ShowStatusBadge("进入就地标注失败：" + ex.Message, isError: true);
            }
        }
    }

    /// <summary>
    /// 退出就地标注：按 commitActiveDraft 提交 / 取消进行中草稿，将引擎条目深拷贝写回 _annotations，
    /// 以无损底图重算最终合成图 _image 并就地刷新纹理；随后解绑关闭浮条并释放马赛克上下文。幂等。
    /// </summary>
    internal void ExitQuickAnnotateMode(bool commitActiveDraft = false)
    {
        if (!_isQuickAnnotating) return;
        _isQuickAnnotating = false;
        _isQuickDrawing = false;
        ResetSpacePanningState();
        _isMiddlePanning = false;

        AnnotationEngine? engine = _quickEngine;
        bool shouldRender = !_closed && !IsDisposed;
        try
        {
            if (engine is not null)
            {
                if (engine.ActiveDraft is not null)
                {
                    if (commitActiveDraft) engine.CommitDraft();
                    else engine.CancelDraft();
                }
                _annotations = engine.Items.Select(item => item.Clone()).ToList();
                if (shouldRender)
                {
                    BitmapSource composite = BuildQuickComposite(engine.Items, activeDraft: null);
                    ApplyQuickImageToRenderer(composite);
                }
            }
        }
        catch (Exception ex)
        {
            if (shouldRender) ShowStatusBadge("保存标注失败：" + ex.Message, isError: true);
        }
        finally
        {
            PinQuickAnnotateBarWindow? bar = _quickAnnotateBar;
            _quickAnnotateBar = null;
            if (bar is not null)
            {
                UnbindQuickBar(bar);
                try { bar.Close(); } catch { /* 浮条可能已自行关闭 */ }
            }
            _quickEngine = null;
            _quickMosaicContext = null;
            _isQuickDrawing = false;
            ResetSpacePanningState();
            _isMiddlePanning = false;
            if (shouldRender)
            {
                try { Capture = false; } catch { /* 句柄可能已释放 */ }
                Cursor = Cursors.SizeAll;
                RefreshMenuState();
            }
        }
    }

    private void UnbindQuickBar(PinQuickAnnotateBarWindow bar)
    {
        try
        {
            bar.ToolSelected -= OnQuickBarToolSelected;
            bar.ColorSelected -= OnQuickBarColorSelected;
            bar.ThicknessSelected -= OnQuickBarThicknessSelected;
            bar.UndoRequested -= OnQuickBarUndoRequested;
            bar.RedoRequested -= OnQuickBarRedoRequested;
            bar.FinishRequested -= OnQuickBarFinishRequested;
        }
        catch
        {
            // 已关闭的 WPF 窗口解绑失败不阻断清理。
        }
    }

    private void OnQuickBarToolSelected(AnnotationToolKind tool) => SelectQuickTool(tool);

    private void OnQuickBarColorSelected(System.Windows.Media.Color color)
    {
        _quickColor = color;
        PushQuickBarState();
    }

    private void OnQuickBarThicknessSelected(double thickness)
    {
        if (!double.IsFinite(thickness) || thickness <= 0) return;
        _quickThickness = thickness;
        PushQuickBarState();
    }

    private void OnQuickBarUndoRequested() => QuickAnnotateUndo();

    private void OnQuickBarRedoRequested() => QuickAnnotateRedo();

    private void OnQuickBarFinishRequested() => ExitQuickAnnotateMode(commitActiveDraft: true);

    private static bool IsQuickToolSupported(AnnotationToolKind tool)
        => tool is AnnotationToolKind.Brush or AnnotationToolKind.Highlighter or AnnotationToolKind.Arrow
            or AnnotationToolKind.Rectangle or AnnotationToolKind.NumberMarker or AnnotationToolKind.Mosaic;

    private void SelectQuickTool(AnnotationToolKind tool)
    {
        if (!IsQuickToolSupported(tool)) return;
        _quickTool = tool;
        PushQuickBarState();
        if (_isQuickAnnotating) UpdateHoverCursor(-1);
    }

    private void PushQuickBarState()
    {
        PinQuickAnnotateBarWindow? bar = _quickAnnotateBar;
        AnnotationEngine? engine = _quickEngine;
        if (bar is null || engine is null) return;
        try
        {
            bar.UpdateState(new PinQuickAnnotateToolState(
                _quickTool,
                _quickColor,
                _quickThickness,
                _quickMosaicBlock,
                engine.CanUndo,
                engine.CanRedo,
                engine.Items.Count));
        }
        catch
        {
            // 浮条正在关闭时容忍状态推送失败。
        }
    }

    private void SyncQuickAnnotationsFromEngine()
    {
        AnnotationEngine? engine = _quickEngine;
        if (engine is null) return;
        _annotations = engine.Items.Select(item => item.Clone()).ToList();
    }

    private BitmapSource BuildQuickComposite(IReadOnlyList<AnnotationItem> items, AnnotationItem? activeDraft)
    {
        // 马赛克取样上下文按需惰性构建一次，后续每帧直接采样真实底图像素。
        _quickMosaicContext ??= AnnotationRenderer.CreateLocalMosaicContext(_baseImage);
        return AnnotationRenderer.RenderLocalComposite(_baseImage, _quickMosaicContext, items, activeDraft);
    }

    private void ApplyQuickImageToRenderer(BitmapSource composite)
    {
        _image = composite;
        if (_closed || IsDisposed) return;
        if (IsHandleCreated && _renderer is not null && _rendererHwnd == Handle)
        {
            try
            {
                _renderer.UpdateSourceBitmap(composite);
            }
            catch (Exception ex)
            {
                _renderer.LastError = "就地标注纹理更新失败: " + ex.Message;
            }
            RenderAndValidate(_windowWidth, _windowHeight);
        }
    }

    private void RefreshQuickView()
    {
        AnnotationEngine? engine = _quickEngine;
        if (engine is null) return;
        BitmapSource composite = BuildQuickComposite(engine.Items, engine.ActiveDraft);
        ApplyQuickImageToRenderer(composite);
    }

    /// <summary>客户端物理坐标 → 底图局部像素坐标（按当前缩放逆映射并夹紧到图像范围）。</summary>
    private System.Windows.Point ClientToImagePoint(int clientX, int clientY)
    {
        double zoom = Math.Max(0.01, _currentZoom);
        double x = Math.Clamp(clientX / zoom, 0.0, _pixelWidth);
        double y = Math.Clamp(clientY / zoom, 0.0, _pixelHeight);
        return new System.Windows.Point(x, y);
    }

    private void BeginQuickStroke(System.Windows.Point imagePoint)
    {
        AnnotationEngine? engine = _quickEngine;
        if (engine is null) return;
        if (_quickTool == AnnotationToolKind.NumberMarker)
        {
            // 序号笔：单击即按当前最大序号自增落点并提交。
            engine.Add(new NumberMarkerAnnotation
            {
                X = imagePoint.X,
                Y = imagePoint.Y,
                Number = engine.GetNextMarkerNumber(),
                Radius = 14.0,
                StrokeColor = _quickColor,
                StrokeThickness = _quickThickness
            });
            SyncQuickAnnotationsFromEngine();
            RefreshQuickView();
            PushQuickBarState();
            return;
        }

        AnnotationItem? draft = _quickTool switch
        {
            AnnotationToolKind.Arrow or AnnotationToolKind.Rectangle => new ShapeAnnotation
            {
                ShapeKind = _quickTool,
                StartX = imagePoint.X,
                StartY = imagePoint.Y,
                EndX = imagePoint.X,
                EndY = imagePoint.Y,
                StrokeColor = _quickColor,
                StrokeThickness = _quickThickness
            },
            AnnotationToolKind.Brush => CreateQuickBrushDraft(imagePoint),
            AnnotationToolKind.Highlighter => CreateQuickHighlighterDraft(imagePoint),
            AnnotationToolKind.Mosaic => CreateQuickMosaicDraft(imagePoint),
            _ => null
        };
        if (draft is null) return;
        _quickDraftStart = imagePoint;
        _isQuickDrawing = true;
        engine.ActiveDraft = draft;
        RefreshQuickView();
        PushQuickBarState();
    }

    private BrushAnnotation CreateQuickBrushDraft(System.Windows.Point pt)
    {
        var brush = new BrushAnnotation
        {
            StrokeColor = _quickColor,
            StrokeThickness = _quickThickness
        };
        brush.Points.Add(pt);
        return brush;
    }

    private HighlighterAnnotation CreateQuickHighlighterDraft(System.Windows.Point pt)
    {
        var highlighter = new HighlighterAnnotation
        {
            StrokeColor = _quickColor,
            StrokeThickness = _quickThickness,
            Opacity = 0.42
        };
        highlighter.Points.Add(pt);
        return highlighter;
    }

    private MosaicAnnotation CreateQuickMosaicDraft(System.Windows.Point pt)
    {
        var mosaic = new MosaicAnnotation
        {
            StrokeColor = _quickColor,
            BlockSize = _quickMosaicBlock,
            BrushRadius = 16.0
        };
        mosaic.Points.Add(pt);
        return mosaic;
    }

    private void UpdateQuickStroke(System.Windows.Point rawImagePoint, bool constrain)
    {
        AnnotationEngine? engine = _quickEngine;
        if (!_isQuickDrawing || engine?.ActiveDraft is not AnnotationItem draft) return;
        switch (draft)
        {
            case ShapeAnnotation shape:
                System.Windows.Point start = new(shape.StartX, shape.StartY);
                System.Windows.Point end = AnnotationGeometryPolicy.ApplyConstraint(shape.ShapeKind, start, rawImagePoint, constrain);
                end = new System.Windows.Point(
                    Math.Clamp(end.X, 0.0, _pixelWidth),
                    Math.Clamp(end.Y, 0.0, _pixelHeight));
                shape.EndX = end.X;
                shape.EndY = end.Y;
                break;

            case BrushAnnotation brush:
                AppendQuickLinePoint(brush.Points, AnnotationToolKind.Brush, rawImagePoint, constrain, 0.75);
                break;

            case HighlighterAnnotation highlighter:
                AppendQuickLinePoint(highlighter.Points, AnnotationToolKind.Highlighter, rawImagePoint, constrain, Math.Max(1.0, _quickThickness * 0.35));
                break;

            case MosaicAnnotation mosaic:
                double step = Math.Max(1.5, mosaic.BrushRadius * 0.35);
                if (mosaic.Points.Count == 0 || QuickDistance(mosaic.Points[^1], rawImagePoint) >= step)
                    mosaic.Points.Add(rawImagePoint);
                break;
        }
        RefreshQuickView();
    }

    private void AppendQuickLinePoint(List<System.Windows.Point> points, AnnotationToolKind kind, System.Windows.Point raw, bool constrain, double minStep)
    {
        System.Windows.Point target = raw;
        if (constrain && points.Count > 0)
            target = AnnotationGeometryPolicy.ApplyConstraint(kind, _quickDraftStart, raw, true);
        target = new System.Windows.Point(
            Math.Clamp(target.X, 0.0, _pixelWidth),
            Math.Clamp(target.Y, 0.0, _pixelHeight));
        if (points.Count == 0 || QuickDistance(points[^1], target) >= minStep)
            points.Add(target);
    }

    private static double QuickDistance(System.Windows.Point a, System.Windows.Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void EndQuickStroke()
    {
        AnnotationEngine? engine = _quickEngine;
        _isQuickDrawing = false;
        if (engine is null) return;
        if (engine.ActiveDraft is not null)
        {
            // 无效草稿（如 Shape 长度不足 2px）由引擎自动丢弃；有效草稿提交并清空重做栈。
            engine.CommitDraft();
            SyncQuickAnnotationsFromEngine();
            RefreshQuickView();
        }
        PushQuickBarState();
    }

    internal void QuickAnnotateUndo()
    {
        if (!_isQuickAnnotating || _quickEngine is null) return;
        AnnotationEngine engine = _quickEngine;
        if (engine.ActiveDraft is not null)
        {
            // 草稿存在时 Ctrl+Z 只取消当前草稿，直接返回，绝不连带 Undo 上一条已提交标注。
            _isQuickDrawing = false;
            _quickDraftStart = default;
            engine.CancelDraft();
            SyncQuickAnnotationsFromEngine();
            RefreshQuickView();
            PushQuickBarState();
            return;
        }
        if (!engine.Undo())
        {
            PushQuickBarState();
            return;
        }
        SyncQuickAnnotationsFromEngine();
        RefreshQuickView();
        PushQuickBarState();
    }

    internal void QuickAnnotateRedo()
    {
        if (!_isQuickAnnotating || _quickEngine is null) return;
        AnnotationEngine engine = _quickEngine;
        if (engine.ActiveDraft is not null)
        {
            // 草稿存在时 Ctrl+Y / Ctrl+Shift+Z 只取消当前草稿，直接返回，绝不连带 Redo 上一条已撤销标注。
            _isQuickDrawing = false;
            _quickDraftStart = default;
            engine.CancelDraft();
            SyncQuickAnnotationsFromEngine();
            RefreshQuickView();
            PushQuickBarState();
            return;
        }
        if (!engine.Redo())
        {
            PushQuickBarState();
            return;
        }
        SyncQuickAnnotationsFromEngine();
        RefreshQuickView();
        PushQuickBarState();
    }

    /// <summary>测试钩子：设定当前工具 / 颜色 / 线宽并同步到浮条；颜色与线宽为空时保持原值。</summary>
    internal void SetQuickAnnotateToolForTest(AnnotationToolKind tool, System.Windows.Media.Color? color = null, double? thickness = null)
    {
        if (IsQuickToolSupported(tool)) _quickTool = tool;
        if (color is System.Windows.Media.Color c) _quickColor = c;
        if (thickness is double t && double.IsFinite(t) && t > 0) _quickThickness = t;
        PushQuickBarState();
        if (_isQuickAnnotating) UpdateHoverCursor(-1);
    }

    /// <summary>
    /// 测试钩子：模拟一次真实客户端按下 → 移动 → 抬起，完整走客户端坐标 → 缩放逆映射 → AnnotationEngine →
    /// RenderLocalComposite → Direct2DPinRenderer.UpdateSourceBitmap 链路。
    /// </summary>
    internal void SimulateQuickStrokeForTest(System.Drawing.Point clientStart, System.Drawing.Point clientEnd)
    {
        if (!_isQuickAnnotating || _quickEngine is null) return;
        System.Windows.Point start = ClientToImagePoint(clientStart.X, clientStart.Y);
        System.Windows.Point end = ClientToImagePoint(clientEnd.X, clientEnd.Y);
        BeginQuickStroke(start);
        if (!_isQuickDrawing) return; // 序号笔单击即提交，无草稿阶段
        UpdateQuickStroke(end, constrain: false);
        EndQuickStroke();
    }

    private void SyncQuickBarPosition()
    {
        PinQuickAnnotateBarWindow? bar = _quickAnnotateBar;
        if (bar is null || _closed || IsDisposed) return;
        try { bar.PositionNearPin(CurrentVirtualPhysicalBounds); } catch { /* 浮条关闭中 */ }
    }

    private void EndMiddlePan()
    {
        if (!_isMiddlePanning) return;
        _isMiddlePanning = false;
        try { Capture = false; } catch { /* 句柄可能已释放 */ }
        SyncQuickBarPosition();
    }

    // ───────────────────────── VSync 节拍器（后台线程仅 DwmFlush + PostMessage） ─────────────────────────

    /// <summary>
    /// 显示器 VSync 节拍器：仅在动画/淡出活跃期运行；线程阻塞在 DwmFlush()，每个 VBlank 通过 Interlocked
    /// 合并标志最多投递一条 WM_APP_VSYNC；暂停后线程阻塞在事件上，空闲 0 唤醒。
    /// </summary>
    private sealed class VsyncPacer : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly AutoResetEvent _wake = new(false);
        private readonly Thread _thread;
        private volatile bool _active;
        private volatile bool _stop;
        private bool _started;
        private int _pending;
        private int _disposed;
        private static int s_liveThreadCount;

        public static int LiveThreadCount => Volatile.Read(ref s_liveThreadCount);
        public bool IsAlive => _thread.IsAlive;

        public VsyncPacer(IntPtr hwnd)
        {
            _hwnd = hwnd;
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "ZZsnap.PinWindow.VsyncPacer"
            };
        }

        public void Start()
        {
            if (_stop) return;
            _active = true;
            if (!_started)
            {
                _started = true;
                Interlocked.Increment(ref s_liveThreadCount);
                try
                {
                    _thread.Start();
                }
                catch
                {
                    _started = false;
                    Interlocked.Decrement(ref s_liveThreadCount);
                    throw;
                }
            }
            _wake.Set();
        }

        public void Pause() => _active = false;

        /// <summary>UI 线程处理完一条 VSync 消息后清除合并标志，允许下一 VBlank 继续投递。</summary>
        public void NotifyTickProcessed() => Interlocked.Exchange(ref _pending, 0);

        private void Run()
        {
            try
            {
                while (true)
                {
                    _wake.WaitOne();
                    if (_stop) break;
                    while (_active && !_stop)
                    {
                        // 阻塞至显示器下一 VBlank；DWM 不可用时退化为 8ms 定时。
                        int hr = DwmFlush();
                        if (hr < 0) Thread.Sleep(8);
                        if (!_active || _stop) break;
                        if (Interlocked.Exchange(ref _pending, 1) == 0)
                        {
                            if (!PostMessage(_hwnd, WmAppVsync, IntPtr.Zero, IntPtr.Zero))
                            {
                                Interlocked.Exchange(ref _pending, 0);
                                Thread.Sleep(4);
                            }
                        }
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref s_liveThreadCount);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop = true;
            _active = false;
            _wake.Set();
            if (_started && _thread.IsAlive && Thread.CurrentThread.ManagedThreadId != _thread.ManagedThreadId)
            {
                _thread.Join(1500);
            }
            if (!_thread.IsAlive)
            {
                _wake.Dispose();
            }
        }
    }

    // ───────────────────────── Win32 P/Invoke ─────────────────────────

    private static Rectangle GetPrimaryWorkArea()
    {
        try
        {
            Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? Rectangle.Empty;
            if (area.Width > 0 && area.Height > 0) return area;
        }
        catch
        {
            // 无桌面会话时退回默认工作区。
        }
        return new Rectangle(0, 0, 1920, 1080);
    }

    private static double GetUiScale(IntPtr hwnd)
    {
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi > 0) return Math.Clamp(dpi / 96.0, 0.75, 3.0);
        }
        catch
        {
            // 旧系统无 GetDpiForWindow 时使用 96 DPI。
        }
        return 1.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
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
    private struct DwmMargins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr hdc;
        public int fErase;
        public NativeRect rcPaint;
        public int fRestore;
        public int fIncUpdate;
        public long Reserved0;
        public long Reserved1;
        public long Reserved2;
        public long Reserved3;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageW", SetLastError = true)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", EntryPoint = "BeginPaint", SetLastError = true)]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PaintStruct lpPaint);

    [DllImport("user32.dll", EntryPoint = "EndPaint", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPaint(IntPtr hWnd, ref PaintStruct lpPaint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ValidateRect(IntPtr hWnd, IntPtr lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins pMarInset);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
