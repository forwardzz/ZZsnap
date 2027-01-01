using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using ZZsnap.Models;
using ZZsnap.Native;
using ZZsnap.Rendering;
using ZZsnap.Services;

// WPF 与 WindowsForms 的隐式 using 同时生效：所有易冲突类型显式限定/起别名，杜绝 CS0104。
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using ToolTip = System.Windows.Controls.ToolTip;
using WpfPath = System.Windows.Shapes.Path;
using WpfEllipse = System.Windows.Shapes.Ellipse;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;
using WpfRect = System.Windows.Rect;
using WpfColor = System.Windows.Media.Color;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfPen = System.Windows.Media.Pen;
using WpfCursor = System.Windows.Input.Cursor;
using WpfCursors = System.Windows.Input.Cursors;
using WpfModifierKeys = System.Windows.Input.ModifierKeys;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfMouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;
using WpfTextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using WpfKeyboardFocusChangedEventArgs = System.Windows.Input.KeyboardFocusChangedEventArgs;
using WpfMessageBox = System.Windows.MessageBox;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfSeparator = System.Windows.Controls.Separator;
using UniformGrid = System.Windows.Controls.Primitives.UniformGrid;
using WpfFlowDirection = System.Windows.FlowDirection;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using IOPath = System.IO.Path;

namespace ZZsnap.UI;

/// <summary>
/// 全屏定格截图遮罩：智能窗口吸附、自由框选、八向锚点、像素放大镜、悬浮工具栏与全部标注工具。
/// 坐标契约：选区与标注统一使用 Image Pixel Space（虚拟桌面截图像素，原点为 VirtualBounds 左上角）；
/// 画布使用 WPF DIP，比例 = ActualWidth / VirtualBounds.Width、ActualHeight / VirtualBounds.Height。
/// </summary>
public partial class CaptureOverlayWindow : Window
{
    private const int MinSelectionSize = 4;
    private const int PinEditMinSelectionSize = 16;
    private const double AnchorHalfSize = 4.0;
    private const double AnchorHitTolerance = 8.0;
    private const int MagnifierGrid = 11;
    private const int MagnifierCell = 132;
    private const string DefaultTextFontFamily = "Microsoft YaHei UI";
    // InlineTextBox 编辑态边框 + 内边距（DIP）：提交坐标时补偿，保证编辑态与最终渲染位置一致。
    private const double InlineTextBorderDip = 1.0;
    private const double InlineTextPaddingX = 2.0;
    private const double InlineTextPaddingY = 1.0;
    private const double InlineTextInsetX = InlineTextBorderDip + InlineTextPaddingX;
    private const double InlineTextInsetY = InlineTextBorderDip + InlineTextPaddingY;
    // WPF TextBoxView 内部在内容左侧自带 2 DIP 光标留白；实测（150% DPI）编辑态字形比边框+内边距再右移 3 物理px。
    private const double InlineTextInternalLeftDip = 2.0;
    private const double InlineTextGlyphOffsetX = InlineTextInsetX + InlineTextInternalLeftDip;
    private const double InlineTextGlyphOffsetY = InlineTextInsetY;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private const int DefaultColorIndex = 10;
    private const double MosaicBlurMin = 6.0;
    private const double MosaicBlurMax = 36.0;
    private const double MosaicBlurDefault = 12.0;
    private const double HighlighterOpacity = 0.42;

    private static readonly double[] StrokeLevels = { 2.0, 3.0, 5.5 };
    private static readonly double[] MosaicRadiusLevels = { 11.0, 16.0, 24.0 };
    private static readonly double[] NumberMarkerRadiusLevels = { 11.0, 14.0, 18.0 };
    private static readonly double[] HighlighterStrokeLevels = { 16.0, 24.0, 34.0 };

    // 16 色调色板（2 行 × 8 列）；默认选中第 2 行第 3 个 #FB3838。
    private static readonly WpfColor[] PaletteColors =
    {
        WpfColor.FromRgb(0x00, 0x00, 0x00), WpfColor.FromRgb(0x80, 0x80, 0x80),
        WpfColor.FromRgb(0x80, 0x00, 0x00), WpfColor.FromRgb(0xF7, 0x88, 0x3A),
        WpfColor.FromRgb(0x30, 0x84, 0x30), WpfColor.FromRgb(0x38, 0x5A, 0xD3),
        WpfColor.FromRgb(0x80, 0x00, 0x80), WpfColor.FromRgb(0x00, 0x99, 0x99),
        WpfColor.FromRgb(0xFF, 0xFF, 0xFF), WpfColor.FromRgb(0xC0, 0xC0, 0xC0),
        WpfColor.FromRgb(0xFB, 0x38, 0x38), WpfColor.FromRgb(0xFF, 0xFF, 0x00),
        WpfColor.FromRgb(0x99, 0xCC, 0x00), WpfColor.FromRgb(0x38, 0x94, 0xE4),
        WpfColor.FromRgb(0xF3, 0x1B, 0xF3), WpfColor.FromRgb(0x16, 0xDC, 0xDC)
    };
    private static readonly string[] PaletteColorNames =
    {
        "黑色", "灰色", "深红", "橙色", "深绿", "靛蓝", "紫色", "青色",
        "白色", "银灰", "红色", "黄色", "草绿", "天蓝", "品红", "亮青"
    };
    private static readonly WpfBrush[] PaletteBrushes = CreatePaletteBrushes();

    // 自绘层画刷/画笔统一来自 ThemePalette，ApplyTheme 时原地换新（全部冻结，热路径零分配）。
    private static WpfBrush DimBrush = CreateFrozenBrush(ThemePalette.Get(true).MaskDim);
    private static WpfBrush AccentBrush = CreateFrozenBrush(ThemePalette.Get(true).SelectionBorder);
    private static readonly WpfBrush WhiteBrush = CreateFrozenBrush(0xFF, 0xFF, 0xFF, 0xFF);
    private static WpfBrush HoverAnchorBrush = CreateFrozenBrush(ThemePalette.Get(true).AccentBorder);
    private static WpfBrush FlashSuccessBrush = CreateFrozenBrush(WithAlpha(ThemePalette.Get(true).Success, 0xE6));
    private static WpfBrush FlashErrorBrush = CreateFrozenBrush(WithAlpha(ThemePalette.Get(true).Danger, 0xE6));

    private static WpfPen AccentPen = CreateFrozenPen(AccentBrush, 2.0);
    private static WpfPen HoverGlowPen = CreateFrozenPen(CreateFrozenBrush(WithAlpha(ThemePalette.Get(true).SelectionBorder, 0x38)), 6.0);
    private static WpfPen AnchorBorderPen = CreateFrozenPen(AccentBrush, 1.3);
    private static WpfPen PixelGridPen = CreateFrozenPen(CreateFrozenBrush(WithAlpha(ThemePalette.Get(true).TextPrimary, 0x20)), 1.0);
    private static readonly WpfPen CrossOutlinePen = CreateFrozenPen(CreateFrozenBrush(0xB8, 0x00, 0x00, 0x00), 3.4);
    private static WpfPen CrossPen = CreateFrozenPen(CreateFrozenBrush(ThemePalette.Get(true).Accent), 1.8);
    private static WpfPen CenterCellPen = CreateFrozenPen(CreateFrozenBrush(WithAlpha(ThemePalette.Get(true).AccentOnFill, 0xE6)), 1.25);
    private static WpfPen TextHoverDashPen = CreateTextHoverDashPen();
    private static WpfPen PolygonGuideDashPen = CreateShapeDashPen(CreateFrozenBrush(WithAlpha(ThemePalette.Get(true).AccentOnFill, 0xD0)), 1.0, 4.0, 3.0);
    private static WpfPen ShapeCloseDashPen = CreateShapeDashPen(AccentBrush, 1.6, 4.0, 3.0);
    private static readonly WpfPen ShapeShadowPen = CreateFrozenPen(CreateFrozenBrush(0x66, 0x00, 0x00, 0x00), 4.5);
    private static WpfPen ShapeSelectionDashPen = CreateShapeDashPen(AccentBrush, 1.2, 4.0, 3.0);
    private static WpfPen ShapeHoverDashPen = CreateShapeDashPen(CreateFrozenBrush(WithAlpha(ThemePalette.Get(true).AccentBorder, 0xC8)), 1.25, 4.0, 3.0);
    private static WpfPen ShapeHandlePen = CreateFrozenPen(AccentBrush, 1.6);

    private const string IconRectangle = "M 3.5,4.5 H 16.5 A 1,1 0 0 1 17.5,5.5 V 14.5 A 1,1 0 0 1 16.5,15.5 H 3.5 A 1,1 0 0 1 2.5,14.5 V 5.5 A 1,1 0 0 1 3.5,4.5 Z";
    private const string IconEllipse = "M 2.5,10 A 7.5,5.8 0 1 1 17.5,10 A 7.5,5.8 0 1 1 2.5,10 Z";
    private const string IconArrow = "M 3.5,16.5 L 16.2,3.8 M 8.8,3.8 L 16.4,3.6 L 16.2,11.2";
    private const string IconBrush = "M 3.5,16.5 L 4.6,12.5 L 13,4 L 16,7 L 7.5,15.4 Z M 11.3,5.7 L 14.3,8.7";
    private const string IconMosaic = "M 3,3 H 8 V 8 H 3 Z M 12,3 H 17 V 8 H 12 Z M 7.5,7.5 H 12.5 V 12.5 H 7.5 Z M 3,12 H 8 V 17 H 3 Z M 12,12 H 17 V 17 H 12 Z";
    private const string IconText = "M 4,5 V 3.6 H 16 V 5 M 10,3.6 V 16.4 M 7.4,16.4 H 12.6";
    private const string IconNumberMarker = "M 10,2.6 A 7.4,7.4 0 1 1 10,17.4 A 7.4,7.4 0 1 1 10,2.6 Z M 8.3,8.2 L 10.5,6.4 V 14 M 8.3,14 H 12.6";
    private const string IconHighlighter = "M 4.2,16 L 5.6,12.2 L 13.2,4.6 A 1.5,1.5 0 0 1 15.3,4.6 L 15.5,4.8 A 1.5,1.5 0 0 1 15.5,6.9 L 7.9,14.5 Z M 11.4,6.4 L 13.6,8.6 M 3.2,17.2 H 9.2";
    private const string IconUndo = "M 7.2,4 L 3.6,7.6 L 7.2,11.2 M 3.6,7.6 H 11.6 A 4.4,4.4 0 0 1 11.6,16.4 H 7";
    private const string IconRedo = "M 12.8,4 L 16.4,7.6 L 12.8,11.2 M 16.4,7.6 H 8.4 A 4.4,4.4 0 0 0 8.4,16.4 H 13";
    private const string IconPin = "M 6.4,3.5 H 13.6 L 12.2,8 L 15.2,10.9 H 4.8 L 7.8,8 Z M 10,10.9 V 17";
    private const string IconSave = "M 4,3.5 H 14 L 16.5,6 V 16.5 H 3.5 V 4.5 Z M 6.6,3.6 V 8 H 13 V 3.6 M 6,16.4 V 11.6 H 14 V 16.4";
    private const string IconCancel = "M 5,5 L 15,15 M 15,5 L 5,15";
    private const string IconOcr = "M 3.2,6.6 V 3.4 H 6.4 M 13.6,3.4 H 16.8 V 6.6 M 16.8,13.4 V 16.6 H 13.6 M 6.4,16.6 H 3.2 V 13.4 M 6.6,8.2 H 13.4 M 6.6,11.8 H 11.6";
    private const string IconScrollCapture = "M 5.5,2.8 H 14.5 V 14.6 L 12.8,17.2 H 5.5 Z M 8.2,6 L 10,7.8 L 11.8,6 M 8.2,9.6 L 10,11.4 L 11.8,9.6";

    private enum OverlayState
    {
        Hovering,
        Selecting,
        Selected,
        Drawing
    }

    private enum GestureMode
    {
        None,
        PendingSelect,
        Selecting,
        Resize,
        Move,
        DrawDraft,
        PolygonVertexDrag,
        FreeformSelect,
        ShapeResize,
        ShapeMove
    }

    private enum TextEditDragMode
    {
        None,
        Move,
        ResizeNW,
        ResizeNE,
        ResizeSW,
        ResizeSE
    }

    private CapturedDesktop _desktop;
    private readonly IReadOnlyList<WindowCandidate> _windowCandidates;
    private readonly IScreenCaptureService _captureService;
    private readonly IWindowDetectorService _windowDetector;
    private readonly IImageExportService _exportService;
    private readonly AppSettings _settings;
    private readonly AnnotationEngine _engine = new();

    private readonly AnnotationCanvasElement _annotationLayer;
    private readonly OverlayChromeElement _chromeLayer;
    private readonly MagnifierOverlayElement _magnifierOverlay;
    private WriteableBitmap _magnifierBitmap;
    private readonly DispatcherTimer _flashTimer;

    private readonly List<Button> _sizeButtons = new();
    private readonly List<Button> _colorButtons = new();
    private readonly List<Button> _fontSizeItemButtons = new();
    private FrameworkElement? _fontSizeGroup;
    private Button? _fontSizeDecreaseButton;
    private Button? _fontSizeIncreaseButton;
    private Button? _fontSizeValueButton;
    private bool _fontSizeInputReady;
    private readonly Dictionary<AnnotationToolKind, Button> _toolButtons = new();
    private Button? _undoButton;
    private Button? _redoButton;
    private Button? _pinButton;
    private Button? _ocrButton;
    private Button? _scrollCaptureButton;
    private Button? _completeButton;
    private Button? _numberMarkerToolButton;
    private Button? _highlighterToolButton;
    private Button? _shapeRectangleButton;
    private Button? _shapePolygonButton;
    private Button? _shapeFreeformButton;

    // P2 自由选区：形状模式、已确立多边形与草稿
    private const double FreeformSampleMinDistancePx = 2.5;
    private SelectionShapeMode _shapeMode = SelectionShapeMode.Rectangle;
    private List<WpfPoint>? _activePolygonPoints;
    private List<WpfPoint>? _dragStartPolygonPoints;
    private readonly List<WpfPoint> _polygonDraftPoints = new();
    private readonly List<WpfPoint> _freeformDraftPoints = new();
    private WpfPoint _shapePreviewImagePoint;
    private bool _hasShapePreviewPoint;
    private bool _polygonSnapCloseCandidate;
    private int _hoveredVertexIndex = -1;
    private int _activeVertexIndex = -1;
    private bool _suppressNextSelectedDoubleClick;
    private bool _suppressDoubleClickCompleteAfterTextCommit;
    private WpfPoint _suppressDoubleClickCompletePoint;
    private long _suppressDoubleClickCompleteUntilMs;
    private const double SuppressDoubleClickCompleteRadiusDip = 12.0;
    private WpfRect _shapeCapsuleRect = WpfRect.Empty;

    private OverlayState _state = OverlayState.Hovering;
    private AnnotationToolKind _activeTool = AnnotationToolKind.None;
    private GestureMode _gesture = GestureMode.None;

    private bool _layersReady;
    private bool _contentRenderedHandled;
    private bool _finalized;
    private bool _closed;
    private HwndSource? _hwndSource;

    private double _scaleX = 1.0;
    private double _scaleY = 1.0;

    // 选区与悬停预览（Image Pixel Space）
    private PhysicalRect _selection;
    private bool _hasSelection;
    private PhysicalRect _dragStartSelection;
    private PhysicalRect _hoverImageRect;
    private bool _hasHoverPreview;
    private bool _lastSnapValid;
    private int _lastSnapVx;
    private int _lastSnapVy;

    // 精细子元素快照与悬停层级链
    private const double HoverAnimTauSeconds = 0.032;
    private const double HoverAnimEpsilonDip = 0.5;
    private UIElementSnapshotSession? _uiElementSession;
    private int _uiElementsRefreshQueued;
    private IReadOnlyList<SnapElementCandidate> _hoverHierarchy = Array.Empty<SnapElementCandidate>();
    private int _hoverHierarchyIndex;
    private bool _hasManualSnapLevel;
    private int _manualSnapAnchorVx;
    private int _manualSnapAnchorVy;
    private WpfRect _animatedHoverDipRect;
    private bool _hasAnimatedHoverRect;
    private bool _hoverAnimRunning;
    private long _hoverAnimLastTimestamp;

    // 形状切换栏滑动高亮指示器
    private bool _shapeIndicatorReady;
    private bool _shapeIndicatorTargetValid;
    private double _shapeIndicatorTargetX;
    private double _shapeIndicatorTargetWidth;

    // 指针状态（Canvas DIP 与截图像素）
    private WpfPoint _cursorDip;
    private WpfPoint _downDip;
    private int _downPx;
    private int _downPy;
    private int _cursorImgX;
    private int _cursorImgY;
    private bool _pointerInside;
    private bool _pointerOverChrome;
    private int _hoveredAnchor = -1;
    private int _activeAnchor = -1;

    // 几何标注（矩形 / 椭圆 / 箭头）选中与二次编辑
    private Guid? _selectedShapeId;
    private Guid? _hoveredShapeId;
    private int _hoveredShapeHandle = -1;
    private int _activeShapeHandle = -1;
    private ShapeAnnotation? _shapeDragOriginal;
    private ShapeAnnotation? _shapeDragPreview;
    private WpfPoint _shapeDragStartImagePoint;

    // 叠加卡片命中区域（Canvas DIP）
    private WpfRect _toolbarRect = WpfRect.Empty;
    private WpfRect _optionsRect = WpfRect.Empty;
    private WpfRect _magnifierRect = WpfRect.Empty;

    // 标注工具选项
    private int _sizeIndex = 1;
    private int _colorIndex = DefaultColorIndex;
    private double _mosaicBlurValue = MosaicBlurDefault;
    private bool _lineConstrainActive;
    private bool _isToolbarManuallyHidden;
    private bool _isDarkThemeActive = true;
    private WpfContextMenu? _selectionContextMenu;

    // 文字字号（独立于画笔/马赛克粗细 _sizeIndex）与字号下拉面板
    private double _textFontSize = TextFontSizePolicy.Default;
    private bool _fontSizePopupOpen;
    private WpfRect _fontSizeGroupRect = WpfRect.Empty;
    private WpfRect _fontSizePopupRect = WpfRect.Empty;

    // 行内文字编辑
    private bool _isEditingText;
    private double _textEditImgX;
    private double _textEditImgY;
    private Guid? _editingExistingTextId;
    private TextAnnotation? _editingOriginalTextSnapshot;
    private Guid? _hoveredTextId;
    // 重编已有文字时，若原色不在 16 色色板中，暂存原色以保留其原始颜色（用户点选色板后失效）。
    private WpfColor? _textColorOverride;

    // 行内文字编辑外框：拖拽移动 / 四角连续缩放
    private TextEditDragMode _textEditDrag = TextEditDragMode.None;
    private WpfPoint _textEditDragStartDip;
    private double _textEditDragStartImgX;
    private double _textEditDragStartImgY;
    private double _textEditDragStartFontSize;
    private double _textEditDragStartBoxWidthDip;
    private double _textEditDragStartBoxHeightDip;
    private int _textEditDragStartCaret;
    private int _textEditDragStartSelectionStart;
    private int _textEditDragStartSelectionLength;

    // 贴图无损二次编辑（null 表示普通截图流程）
    private readonly bool _createdForPinEdit;
    private PhysicalRect? _pinEditBounds;
    private BitmapSource? _pinCleanBaseImage;

    // 放大镜采样缓存与复制闪烁
    private int _lastMagnifierCx = -1;
    private int _lastMagnifierCy = -1;
    private RgbColor _lastMagnifierColor;
    private bool _hasLastMagnifierColor;
    private long _flashUntilUtcTicks;
    private readonly SolidColorBrush _magnifierSwatchBrush = new(WpfColor.FromRgb(0, 0, 0));

    // 高频移动浮层用 RenderTransform 驱动位移，避免 Canvas.SetLeft/Top 触发 Measure/Arrange。
    private readonly TranslateTransform _toolbarTransform = new();
    private readonly TranslateTransform _optionsTransform = new();
    private readonly TranslateTransform _fontSizePopupTransform = new();
    private readonly TranslateTransform _sizeCapsuleTransform = new();
    private readonly TranslateTransform _magnifierTransform = new();
    private readonly TranslateTransform _textEditSizeCapsuleTransform = new();
    private readonly TranslateTransform _shapeModeCapsuleTransform = new();

    // 自绘层几何缓存：原地更新 Rect/Geometry2，避免每帧分配 RectangleGeometry/CombinedGeometry。
    private readonly RectangleGeometry _annotationClipRectGeometry = new();
    private readonly RectangleGeometry _chromeFullGeometry = new();
    private readonly RectangleGeometry _chromeCutoutGeometry = new();
    private readonly CombinedGeometry _chromeCombinedGeometry;
    private WpfSize _optionsArrangedSize;
    private bool _optionsArranged;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    public CaptureResult Result { get; private set; } = new(CaptureResultAction.Cancelled, null, null);

    /// <summary>测试接缝：非 null 时以注入的 RootGrid DIP 坐标代替真实鼠标位置；生产路径保持 null 走 e.GetPosition。</summary>
    internal static Func<WpfMouseEventArgs, WpfPoint>? TestMousePositionResolver;

    /// <summary>测试接缝：非 null 时替代 Keyboard.Modifiers 供 Shift/Alt 吸附判定；生产路径保持 null。</summary>
    internal static Func<WpfModifierKeys>? TestModifiersResolver;

    internal bool IsDarkThemeActive => _isDarkThemeActive;
    internal bool IsToolbarHidden => _isToolbarManuallyHidden;
    internal Button? NumberMarkerToolButton => _numberMarkerToolButton;
    internal Button? HighlighterToolButton => _highlighterToolButton;
    internal Button? CompleteButton => _completeButton;
    internal Button? OcrButton => _ocrButton;
    internal Button? ScrollCaptureButton => _scrollCaptureButton;
    internal WpfContextMenu? SelectionContextMenu => _selectionContextMenu;
    internal SelectionShapeMode CurrentShapeMode => _shapeMode;
    internal IReadOnlyList<WpfPoint>? ActivePolygonImagePoints => _activePolygonPoints;
    internal bool IsShapeModeCapsuleVisible => ShapeModeCapsule.Visibility == Visibility.Visible;
    internal IReadOnlyList<SnapElementCandidate> CurrentHoverHierarchy => _hoverHierarchy;
    internal int CurrentHoverHierarchyIndex => _hoverHierarchyIndex;
    internal PhysicalRect CurrentHoverImageRect => _hoverImageRect;
    internal WpfRect AnimatedHoverDipRect => _animatedHoverDipRect;
    internal bool IsHoverAnimationRunning => _hoverAnimRunning;
    internal WpfRect ShapeCapsuleBoundsDip => _shapeCapsuleRect;

    private WpfPoint ResolveEventPosition(WpfMouseEventArgs e) =>
        TestMousePositionResolver is not null ? TestMousePositionResolver(e) : e.GetPosition(RootGrid);

    private static WpfModifierKeys ReadActiveModifiers() =>
        TestModifiersResolver is not null ? TestModifiersResolver() : Keyboard.Modifiers;

    public CaptureOverlayWindow(
        CapturedDesktop desktop,
        IReadOnlyList<WindowCandidate> windowCandidates,
        IScreenCaptureService captureService,
        IWindowDetectorService windowDetector,
        IImageExportService exportService,
        AppSettings settings)
        : this(desktop, windowCandidates, captureService, windowDetector, exportService, settings, isPinEditMode: false)
    {
    }

    private CaptureOverlayWindow(
        CapturedDesktop desktop,
        IReadOnlyList<WindowCandidate> windowCandidates,
        IScreenCaptureService captureService,
        IWindowDetectorService windowDetector,
        IImageExportService exportService,
        AppSettings settings,
        bool isPinEditMode)
    {
        _createdForPinEdit = isPinEditMode;
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _windowCandidates = windowCandidates ?? Array.Empty<WindowCandidate>();
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        _windowDetector = windowDetector ?? throw new ArgumentNullException(nameof(windowDetector));
        _exportService = exportService ?? throw new ArgumentNullException(nameof(exportService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        InitializeComponent();
        ApplyTheme(AppSettings.ResolveIsDarkTheme(_settings.ThemeMode));

        _chromeCombinedGeometry = new CombinedGeometry(GeometryCombineMode.Exclude, _chromeFullGeometry, _chromeCutoutGeometry);
        ToolbarCard.RenderTransform = _toolbarTransform;
        OptionsCard.RenderTransform = _optionsTransform;
        FontSizePopupCard.RenderTransform = _fontSizePopupTransform;
        SizeCapsule.RenderTransform = _sizeCapsuleTransform;
        MagnifierCard.RenderTransform = _magnifierTransform;
        TextEditSizeCapsule.RenderTransform = _textEditSizeCapsuleTransform;
        ShapeModeCapsule.RenderTransform = _shapeModeCapsuleTransform;
        MagnifierSwatch.Background = _magnifierSwatchBrush;

        DesktopImage.Source = _desktop.Image;

        _magnifierBitmap = new WriteableBitmap(MagnifierGrid, MagnifierGrid, 96, 96, PixelFormats.Bgra32, null);
        MagnifierImage.Source = _magnifierBitmap;
        RenderOptions.SetBitmapScalingMode(MagnifierImage, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetEdgeMode(MagnifierImage, EdgeMode.Aliased);

        _magnifierOverlay = new MagnifierOverlayElement(this);
        MagnifierZoomHost.Children.Insert(1, _magnifierOverlay);

        _annotationLayer = new AnnotationCanvasElement(this);
        _chromeLayer = new OverlayChromeElement(this);
        RootGrid.Children.Insert(1, _annotationLayer);
        RootGrid.Children.Insert(2, _chromeLayer);

        _flashTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(80) };
        _flashTimer.Tick += OnFlashTimerTick;

        BuildToolbar();
        BuildFontSizePopup();
        BuildShapeModeCapsule();
        UpdateToolbarStates();

        _engine.Changed += OnEngineChanged;
        InlineTextBox.TextChanged += OnInlineTextBoxTextChanged;
        FontSizeInputBox.PreviewMouseLeftButtonDown += OnFontSizeInputBoxPreviewMouseLeftButtonDown;
        FontSizeInputBox.GotKeyboardFocus += OnFontSizeInputBoxGotKeyboardFocus;
        FontSizeInputBox.LostKeyboardFocus += OnFontSizeInputBoxLostKeyboardFocus;
        MosaicBlurSlider.ValueChanged += OnMosaicBlurSliderValueChanged;
        // XAML 中的移动手柄 ToolTip 是字符串，不参与 RefreshToolTipTheme；替换成随主题刷新的 ToolTip 对象。
        TextEditMoveHandle.ToolTip = CreateDarkToolTip("按住拖动移动文字");
        HookTextEditFrameInteractions();

        RootGrid.SizeChanged += OnRootGridSizeChanged;
        RootGrid.MouseMove += OnRootMouseMove;
        RootGrid.MouseLeftButtonDown += OnRootMouseLeftButtonDown;
        RootGrid.MouseLeftButtonUp += OnRootMouseLeftButtonUp;
        RootGrid.MouseLeave += OnRootMouseLeave;
        RootGrid.LostMouseCapture += OnRootLostMouseCapture;

        PreviewMouseLeftButtonDown += OnWindowPreviewMouseLeftButtonDown;
        PreviewMouseRightButtonDown += OnWindowPreviewRightButtonDown;
        PreviewMouseWheel += OnWindowPreviewMouseWheel;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Loaded += OnWindowLoaded;
        ContentRendered += OnWindowContentRendered;

        _layersReady = true;
        InitializeUIElementSession();
    }

    // =====================================================================
    // 窗口生命周期 / 虚拟桌面精确铺满
    // =====================================================================

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        _hwndSource = HwndSource.FromHwnd(handle);
        _hwndSource?.AddHook(WndProc);
        ApplyPhysicalBounds();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        ResetHoverAnimation();
        DetachUIElementSession();
        ShapeModeCapsule.LayoutUpdated -= OnShapeModeCapsuleLayoutUpdated;
        StopShapeIndicatorAnimations();
        _flashTimer.Stop();
        _engine.Changed -= OnEngineChanged;
        InlineTextBox.TextChanged -= OnInlineTextBoxTextChanged;
        MosaicBlurSlider.ValueChanged -= OnMosaicBlurSliderValueChanged;
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
        ReleasePointerCaptureSafe();

        // 释放大对象引用：桌面 BitmapSource / 像素数组（随 CapturedDesktop 释放）、放大镜位图与离屏贴图底图。
        // 不动 Result / _engine / 选区等关闭后仍会被外部读取的结果属性。
        DesktopImage.Source = null;
        MagnifierImage.Source = null;
        _magnifierBitmap = null!;
        _pinCleanBaseImage = null;
        _desktop = null!;

        base.OnClosed(e);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_DPICHANGED = 0x02E0;
        const int WM_DISPLAYCHANGE = 0x007E;
        if (msg == WM_DPICHANGED || msg == WM_DISPLAYCHANGE)
        {
            // DPI 切换后 WPF 可能按系统建议矩形重排；排队等到 WndProc 返回后再钉回整个虚拟桌面。
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (_closed)
                    return;
                ApplyPhysicalBounds();
                RefreshScale();
                ResetHoverAnimation();
                if (_pointerInside && TryReadMouseDip(out WpfPoint mouseDip))
                {
                    _cursorDip = mouseDip;
                    UpdateCursorPixelFromDip(mouseDip);
                }
                if (_state == OverlayState.Hovering)
                    UpdateHoverPreviewAt(_cursorDip, force: true);
                RefreshEverything();
            }));
        }
        return IntPtr.Zero;
    }

    private void ApplyPhysicalBounds()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;
        PhysicalRect bounds = _desktop.VirtualBounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        // Per-Monitor V2 进程内坐标即物理像素：直接铺满覆盖全部显示器的虚拟桌面矩形。
        SetWindowPos(handle, HWND_TOPMOST, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOACTIVATE);
    }

    private void RefreshScale()
    {
        double width = RootGrid.ActualWidth;
        double height = RootGrid.ActualHeight;
        if (!(width > 0) || !(height > 0))
        {
            width = ActualWidth;
            height = ActualHeight;
        }
        int virtualWidth = Math.Max(1, _desktop.VirtualBounds.Width);
        int virtualHeight = Math.Max(1, _desktop.VirtualBounds.Height);
        if (width > 0 && height > 0 && double.IsFinite(width) && double.IsFinite(height))
        {
            _scaleX = width / virtualWidth;
            _scaleY = height / virtualHeight;
        }
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        ApplyPhysicalBounds();
        RefreshScale();

        try
        {
            Activate();
        }
        catch (InvalidOperationException)
        {
            // 窗口尚未呈现时忽略；Loaded 后系统会自动激活。
        }

        RootGrid.Focus();
        Keyboard.Focus(RootGrid);

        if (TryReadMouseDip(out WpfPoint mouseDip))
        {
            _cursorDip = mouseDip;
        }
        else
        {
            _cursorDip = new WpfPoint(Math.Max(0, RootGrid.ActualWidth * 0.5), Math.Max(0, RootGrid.ActualHeight * 0.5));
        }

        _pointerInside = IsPointInsideRoot(_cursorDip);
        _pointerOverChrome = false;
        UpdateCursorPixelFromDip(_cursorDip);
        UpdateHoverPreviewAt(_cursorDip, force: true);
        RefreshEverything();

        // 等 WPF 完成首次布局/激活后再钉一次物理边界并刷新映射，避免首帧尺寸滞后。
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed)
                return;
            ApplyPhysicalBounds();
            RefreshScale();
            if (_pointerInside && TryReadMouseDip(out WpfPoint p))
            {
                _cursorDip = p;
                UpdateCursorPixelFromDip(p);
            }
            if (_state == OverlayState.Hovering)
                UpdateHoverPreviewAt(_cursorDip, force: true);
            RefreshEverything();
            RootGrid.Focus();
        }));
    }

    private void OnWindowContentRendered(object? sender, EventArgs e)
    {
        // 只做一次首帧收口：后续 InvalidateVisual 不应再次触发边界重设与布局。
        if (_closed || _contentRenderedHandled)
            return;
        _contentRenderedHandled = true;
        ApplyPhysicalBounds();
        RefreshScale();
        ResetHoverAnimation();
        if (_state == OverlayState.Hovering)
            UpdateHoverPreviewAt(_cursorDip, force: true);
        RefreshEverything();
    }

    private void OnRootGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_closed)
            return;
        RefreshScale();
        ResetHoverAnimation();
        if (_state == OverlayState.Hovering && _hasHoverPreview)
            UpdateHoverAnimationTarget();
        if (!_layersReady)
            return;
        RefreshEverything();
    }

    private void RefreshEverything()
    {
        if (_closed)
            return;
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private bool TryReadMouseDip(out WpfPoint point)
    {
        point = default;
        try
        {
            WpfPoint p = Mouse.GetPosition(RootGrid);
            if (!IsFinitePoint(p))
                return false;
            point = p;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private bool IsPointInsideRoot(WpfPoint p) =>
        IsFinitePoint(p) && p.X >= 0 && p.Y >= 0 && p.X <= RootGrid.ActualWidth && p.Y <= RootGrid.ActualHeight;

    // =====================================================================
    // 标注引擎 / 悬浮 UI 构建
    // =====================================================================

    private void OnEngineChanged(object? sender, EventArgs e)
    {
        if (!_layersReady)
            return;
        if (_selectedShapeId.HasValue && FindShape(_selectedShapeId.Value) is null)
        {
            // 选中图形被撤销 / 删除后自动清空选中态，避免残留失效手柄。
            _selectedShapeId = null;
            _hoveredShapeId = null;
            _hoveredShapeHandle = -1;
            _activeShapeHandle = -1;
            _shapeDragOriginal = null;
            _shapeDragPreview = null;
            if (_gesture == GestureMode.ShapeResize || _gesture == GestureMode.ShapeMove)
            {
                _gesture = GestureMode.None;
                ReleasePointerCaptureSafe();
            }
            if (_state == OverlayState.Selected && _activeTool == AnnotationToolKind.None)
                RebuildOptions();
        }
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateToolbarStates();
    }

    private bool IsPinEditMode => _pinEditBounds.HasValue;

    private void ConfigurePinEditToolbar()
    {
        if (_pinButton is not null)
            _pinButton.Visibility = Visibility.Collapsed;
        if (_scrollCaptureButton is not null)
            _scrollCaptureButton.Visibility = Visibility.Collapsed;
        if (_ocrButton is not null)
            _ocrButton.Visibility = Visibility.Visible;
        UpdateCompleteButtonAppearance();
    }

    /// <summary>同步「✓ 完成 / ✓ 更新」图文复合主按钮的文案、提示与无障碍名称。</summary>
    private void UpdateCompleteButtonAppearance()
    {
        if (_completeButton is null)
            return;
        bool pinEdit = IsPinEditMode;
        if (_completeButton.Content is TextBlock label)
            label.Text = pinEdit ? "✓ 更新" : "✓ 完成";
        else
            _completeButton.Content = CreateCompleteButtonContent(pinEdit);
        string tip = pinEdit ? "更新贴图 (Enter)" : "完成并复制 (Enter)";
        if (_completeButton.ToolTip is ToolTip tooltip)
            tooltip.Content = tip;
        System.Windows.Automation.AutomationProperties.SetName(_completeButton, tip);
    }

    private static TextBlock CreateCompleteButtonContent(bool pinEdit)
    {
        var label = new TextBlock
        {
            Text = pinEdit ? "✓ 更新" : "✓ 完成",
            FontFamily = new WpfFontFamily("Segoe UI, Microsoft YaHei UI"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = WpfVerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        label.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(Button.Foreground))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
        });
        return label;
    }

    private Button CreateCompleteButton(Action onClick)
    {
        const string tip = "完成并复制 (Enter)";
        var button = new Button
        {
            Style = (Style)FindResource("ToolButtonStyle"),
            Tag = "Complete",
            Content = CreateCompleteButtonContent(false),
            ToolTip = CreateDarkToolTip(tip),
            Width = 78
        };
        ToolTipService.SetInitialShowDelay(button, 260);
        ToolTipService.SetBetweenShowDelay(button, 100);
        ToolTipService.SetShowDuration(button, 6000);
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private void BuildToolbar()
    {
        ToolbarPanel.Children.Clear();
        _toolButtons.Clear();
        _undoButton = null;
        _redoButton = null;
        _pinButton = null;
        _ocrButton = null;
        _scrollCaptureButton = null;
        _completeButton = null;
        _numberMarkerToolButton = null;
        _highlighterToolButton = null;

        AddToolButton(AnnotationToolKind.Rectangle, IconRectangle, "矩形 (1)");
        AddToolButton(AnnotationToolKind.Ellipse, IconEllipse, "椭圆 (2)");
        AddToolButton(AnnotationToolKind.Arrow, IconArrow, "箭头 (3)");
        AddToolButton(AnnotationToolKind.Brush, IconBrush, "画笔 (4)");
        AddToolButton(AnnotationToolKind.Mosaic, IconMosaic, "马赛克 (5)");
        AddToolButton(AnnotationToolKind.Text, IconText, "文字 (6)");
        AddToolButton(AnnotationToolKind.NumberMarker, IconNumberMarker, "序号 (7)");
        AddToolButton(AnnotationToolKind.Highlighter, IconHighlighter, "荧光笔 (8)");

        Button numberMarkerButton = _toolButtons[AnnotationToolKind.NumberMarker];
        numberMarkerButton.Name = "NumberMarkerToolButton";
        RegisterName("NumberMarkerToolButton", numberMarkerButton);
        _numberMarkerToolButton = numberMarkerButton;
        Button highlighterButton = _toolButtons[AnnotationToolKind.Highlighter];
        highlighterButton.Name = "HighlighterToolButton";
        RegisterName("HighlighterToolButton", highlighterButton);
        _highlighterToolButton = highlighterButton;

        ToolbarPanel.Children.Add(CreateSeparator());

        _undoButton = CreateIconButton(IconUndo, "撤销 (Ctrl+Z)", "Normal", 1.75, () => PerformUndo());
        _redoButton = CreateIconButton(IconRedo, "重做 (Ctrl+Y)", "Normal", 1.75, () => PerformRedo());
        ToolbarPanel.Children.Add(_undoButton);
        ToolbarPanel.Children.Add(_redoButton);

        ToolbarPanel.Children.Add(CreateSeparator());

        _ocrButton = CreateIconButton(IconOcr, "识别文字 (O)", "Normal", 1.7, () =>
        {
            if (CanCommitFinal())
                RequestOcr();
        });
        _ocrButton.Name = "OcrButton";
        RegisterName("OcrButton", _ocrButton);
        ToolbarPanel.Children.Add(_ocrButton);

        _scrollCaptureButton = CreateIconButton(IconScrollCapture, "滚动长截图 (L)", "Normal", 1.7, () =>
        {
            if (CanCommitFinal())
                RequestScrollCapture();
        });
        _scrollCaptureButton.Name = "ScrollCaptureButton";
        RegisterName("ScrollCaptureButton", _scrollCaptureButton);
        ToolbarPanel.Children.Add(_scrollCaptureButton);

        _pinButton = CreateIconButton(IconPin, "贴图到桌面 (T / Ctrl+T / F3)", "Normal", 1.75, () =>
        {
            if (CanCommitFinal())
                FinishPin();
        });
        ToolbarPanel.Children.Add(_pinButton);
        ToolbarPanel.Children.Add(CreateIconButton(IconSave, "保存 (Ctrl+S)", "Normal", 1.75, () =>
        {
            if (CanCommitFinal())
                SaveWithDialog();
        }));
        ToolbarPanel.Children.Add(CreateIconButton(IconCancel, "取消 (Esc)", "Normal", 1.9, ExitCancelled));
        Button completeButton = CreateCompleteButton(() =>
        {
            if (!CanCommitFinal())
                return;
            if (IsPinEditMode)
                FinishPinEditApply();
            else
                FinishCopy();
        });
        completeButton.Name = "CompleteButton";
        RegisterName("CompleteButton", completeButton);
        _completeButton = completeButton;
        ToolbarPanel.Children.Add(completeButton);

        UpdateCompleteButtonAppearance();
        if (IsPinEditMode)
            ConfigurePinEditToolbar();
    }

    private void AddToolButton(AnnotationToolKind kind, string iconData, string tooltip)
    {
        Button button = CreateIconButton(iconData, tooltip, "Normal", 1.75, () => HandleToolButtonClick(kind));
        _toolButtons[kind] = button;
        ToolbarPanel.Children.Add(button);
    }

    private static Border CreateSeparator()
    {
        var separator = new Border
        {
            Width = 1,
            Height = 18,
            Margin = new Thickness(5, 0, 5, 0),
            VerticalAlignment = WpfVerticalAlignment.Center,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        separator.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        return separator;
    }

    private static Border CreateOptionSeparator()
    {
        var separator = new Border
        {
            Width = 1,
            Height = 16,
            Margin = new Thickness(5, 0, 5, 0),
            VerticalAlignment = WpfVerticalAlignment.Center,
            SnapsToDevicePixels = true,
            IsHitTestVisible = false
        };
        separator.SetResourceReference(Border.BackgroundProperty, "DividerBrush");
        return separator;
    }

    private Button CreateIconButton(string iconData, string tooltip, string tag, double strokeThickness, Action onClick, double width = 0)
    {
        var button = new Button
        {
            Style = (Style)FindResource("ToolButtonStyle"),
            Tag = tag,
            Content = CreateIcon(iconData, strokeThickness),
            ToolTip = CreateDarkToolTip(tooltip)
        };
        if (width > 0)
            button.Width = width;
        ToolTipService.SetInitialShowDelay(button, 260);
        ToolTipService.SetBetweenShowDelay(button, 100);
        ToolTipService.SetShowDuration(button, 6000);
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Canvas CreateIcon(string data, double strokeThickness)
    {
        var canvas = new Canvas
        {
            Width = 20,
            Height = 20,
            Background = WpfBrushes.Transparent,
            SnapsToDevicePixels = true
        };
        var path = new WpfPath
        {
            Data = Geometry.Parse(data),
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Fill = null,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true
        };
        var strokeBinding = new System.Windows.Data.Binding(nameof(Button.Foreground))
        {
            RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
        };
        path.SetBinding(WpfPath.StrokeProperty, strokeBinding);
        canvas.Children.Add(path);
        return canvas;
    }

    private ToolTip CreateDarkToolTip(string text)
    {
        return new ToolTip
        {
            Content = text,
            Style = (Style)FindResource(typeof(ToolTip)),
            Background = (WpfBrush)Resources["ToolTipBackgroundBrush"],
            BorderBrush = (WpfBrush)Resources["ToolTipBorderBrush"],
            Foreground = (WpfBrush)Resources["ToolTipForegroundBrush"]
        };
    }

    private void RefreshToolTipTheme(FrameworkElement? element)
    {
        if (element?.ToolTip is not ToolTip tip)
            return;
        tip.Background = (WpfBrush)Resources["ToolTipBackgroundBrush"];
        tip.BorderBrush = (WpfBrush)Resources["ToolTipBorderBrush"];
        tip.Foreground = (WpfBrush)Resources["ToolTipForegroundBrush"];
    }

    private void RefreshAllToolTipThemes()
    {
        foreach (Button button in _toolButtons.Values)
            RefreshToolTipTheme(button);
        RefreshToolTipTheme(_undoButton);
        RefreshToolTipTheme(_redoButton);
        RefreshToolTipTheme(_pinButton);
        RefreshToolTipTheme(_ocrButton);
        RefreshToolTipTheme(_scrollCaptureButton);
        RefreshToolTipTheme(_completeButton);
        RefreshToolTipTheme(_fontSizeDecreaseButton);
        RefreshToolTipTheme(_fontSizeIncreaseButton);
        RefreshToolTipTheme(_fontSizeValueButton);
        RefreshToolTipTheme(CurrentColorPreview);
        foreach (Button button in _sizeButtons)
            RefreshToolTipTheme(button);
        foreach (Button button in _colorButtons)
            RefreshToolTipTheme(button);
        foreach (Button button in _fontSizeItemButtons)
            RefreshToolTipTheme(button);
        if (TextEditMoveHandle.ToolTip is string moveHandleTipText)
            TextEditMoveHandle.ToolTip = CreateDarkToolTip(moveHandleTipText);
        RefreshToolTipTheme(TextEditMoveHandle);
    }

    private void UpdateToolbarStates()
    {
        foreach (KeyValuePair<AnnotationToolKind, Button> pair in _toolButtons)
        {
            bool active = _state == OverlayState.Drawing && _activeTool == pair.Key;
            string tag = active ? "Active" : "Normal";
            if (!Equals(pair.Value.Tag, tag))
                pair.Value.Tag = tag;
        }
        if (_undoButton is not null)
            _undoButton.IsEnabled = _engine.CanUndo;
        if (_redoButton is not null)
            _redoButton.IsEnabled = _engine.CanRedo;
    }

    private void RebuildOptions()
    {
        _fontSizeInputReady = false;
        // 字号输入框、当前色预览块与马赛克模糊度控件在 XAML 中声明以获得生成字段；重建前先摘离旧父级，避免重复挂载异常。
        DetachOptionsPanelStatic(FontSizeInputBox);
        DetachOptionsPanelStatic(CurrentColorPreview);
        DetachOptionsPanelStatic(MosaicBlurLabel);
        DetachOptionsPanelStatic(MosaicBlurSlider);
        DetachOptionsPanelStatic(MosaicBlurValueText);
        OptionsPanel.Children.Clear();
        _sizeButtons.Clear();
        _colorButtons.Clear();
        _fontSizeGroup = null;
        _fontSizeDecreaseButton = null;
        _fontSizeIncreaseButton = null;
        _fontSizeValueButton = null;
        _fontSizeGroupRect = WpfRect.Empty;
        FontSizeInputBox.Visibility = Visibility.Collapsed;
        CurrentColorPreview.Visibility = Visibility.Collapsed;
        MosaicBlurLabel.Visibility = Visibility.Collapsed;
        MosaicBlurSlider.Visibility = Visibility.Collapsed;
        MosaicBlurValueText.Visibility = Visibility.Collapsed;

        bool showStyleForSelectedShape = _selectedShapeId.HasValue && _state == OverlayState.Selected;
        if (_activeTool == AnnotationToolKind.None && !showStyleForSelectedShape)
        {
            OptionsCard.Visibility = Visibility.Collapsed;
            _optionsRect = WpfRect.Empty;
            SetFontSizePopupOpen(false);
            return;
        }

        if (_activeTool == AnnotationToolKind.Text)
        {
            BuildFontSizeControls();
        }
        else
        {
            if (_fontSizePopupOpen)
                SetFontSizePopupOpen(false);

            string[] sizeNames = _activeTool switch
            {
                AnnotationToolKind.Mosaic => new[] { "小颗粒", "中颗粒", "大颗粒" },
                AnnotationToolKind.NumberMarker => new[] { "小号序号", "中号序号", "大号序号" },
                AnnotationToolKind.Highlighter => new[] { "细笔触", "中笔触", "粗笔触" },
                _ => new[] { "细线条", "中线条", "粗线条" }
            };
            double[] dotDiameters = _activeTool switch
            {
                AnnotationToolKind.NumberMarker => new[] { 10.0, 13.0, 17.0 },
                AnnotationToolKind.Highlighter => new[] { 5.0, 8.0, 11.0 },
                _ => new[] { 4.0, 6.0, 9.0 }
            };

            for (int i = 0; i < 3; i++)
            {
                int index = i;
                var dot = new WpfEllipse
                {
                    Width = dotDiameters[i],
                    Height = dotDiameters[i],
                    IsHitTestVisible = false
                };
                dot.SetBinding(WpfEllipse.FillProperty, new System.Windows.Data.Binding(nameof(Button.Foreground))
                {
                    RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor, typeof(Button), 1)
                });
                var button = new Button
                {
                    Style = (Style)FindResource("OptionDotButtonStyle"),
                    Content = dot,
                    Tag = i == _sizeIndex ? "Active" : "Normal",
                    ToolTip = CreateDarkToolTip(sizeNames[i])
                };
                System.Windows.Automation.AutomationProperties.SetName(button, sizeNames[i]);
                button.Click += (_, _) =>
                {
                    _sizeIndex = index;
                    UpdateOptionSelection();
                    if (_selectedShapeId.HasValue)
                        ApplyStyleToSelectedShape(null, CurrentStrokeThickness);
                };
                _sizeButtons.Add(button);
                OptionsPanel.Children.Add(button);
            }

            if (_activeTool == AnnotationToolKind.Mosaic)
            {
                OptionsPanel.Children.Add(CreateOptionSeparator());
                MosaicBlurLabel.Visibility = Visibility.Visible;
                MosaicBlurValueText.Visibility = Visibility.Visible;
                MosaicBlurValueText.Text = FormatMosaicBlurValue(CurrentMosaicBlockSize);
                MosaicBlurSlider.Visibility = Visibility.Visible;
                MosaicBlurSlider.Value = _mosaicBlurValue;
                OptionsPanel.Children.Add(MosaicBlurLabel);
                OptionsPanel.Children.Add(MosaicBlurSlider);
                OptionsPanel.Children.Add(MosaicBlurValueText);
            }
        }

        OptionsPanel.Children.Add(CreateOptionSeparator());

        UpdateCurrentColorPreview();
        CurrentColorPreview.Visibility = Visibility.Visible;
        OptionsPanel.Children.Add(CurrentColorPreview);

        var palette = new UniformGrid
        {
            Rows = 2,
            Columns = 8,
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        for (int i = 0; i < PaletteColors.Length; i++)
        {
            int index = i;
            var swatch = new WpfEllipse
            {
                Width = 15,
                Height = 15,
                Fill = PaletteBrushes[i],
                StrokeThickness = 1.0,
                IsHitTestVisible = false
            };
            swatch.SetResourceReference(WpfEllipse.StrokeProperty, "SwatchOutlineBrush");
            string label = PaletteColorNames[i];
            string tip = label + " " + ToHex(PaletteColors[i]);
            var button = new Button
            {
                Style = (Style)FindResource("SwatchButtonStyle"),
                Content = swatch,
                Tag = i == _colorIndex ? "Active" : "Normal",
                ToolTip = CreateDarkToolTip(tip)
            };
            System.Windows.Automation.AutomationProperties.SetName(button, tip);
                button.Click += (_, _) =>
                {
                    _colorIndex = index;
                    _textColorOverride = null;
                    if (_activeTool == AnnotationToolKind.Text && _fontSizePopupOpen)
                        SetFontSizePopupOpen(false);
                    UpdateOptionSelection();
                    if (_selectedShapeId.HasValue)
                        ApplyStyleToSelectedShape(CurrentColor, null);
                    if (_isEditingText)
                    {
                        UpdateInlineTextBoxLayout();
                        RestoreInlineTextFocusPreservingSelection();
                    }
                };
            _colorButtons.Add(button);
            palette.Children.Add(button);
        }
        OptionsPanel.Children.Add(palette);
        UpdateOptionSelection();
    }

    private static void DetachOptionsPanelStatic(FrameworkElement element)
    {
        if (element.Parent is System.Windows.Controls.Panel oldParent)
            oldParent.Children.Remove(element);
    }

    private static string FormatMosaicBlurValue(int blockSize) =>
        blockSize.ToString(CultureInfo.InvariantCulture) + " px";

    private void UpdateCurrentColorPreview()
    {
        WpfColor color = CurrentColor;
        if (_textColorOverride.HasValue || _colorIndex < 0 || _colorIndex >= PaletteColors.Length)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            CurrentColorPreview.Background = brush;
        }
        else
        {
            CurrentColorPreview.Background = PaletteBrushes[_colorIndex];
        }
        string tip = "当前颜色 " + ToHex(color);
        CurrentColorPreview.ToolTip = CreateDarkToolTip(tip);
        System.Windows.Automation.AutomationProperties.SetName(CurrentColorPreview, tip);
    }

    private void OnMosaicBlurSliderValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        double value = e.NewValue;
        if (double.IsNaN(value) || double.IsInfinity(value))
            return;
        _mosaicBlurValue = Math.Clamp(value, MosaicBlurMin, MosaicBlurMax);
        if (_engine.ActiveDraft is MosaicAnnotation mosaicDraft)
        {
            mosaicDraft.BlockSize = CurrentMosaicBlockSize;
            _annotationLayer.InvalidateVisual();
        }
        UpdateMosaicBlurUi();
    }

    private void UpdateMosaicBlurUi()
    {
        int blockSize = CurrentMosaicBlockSize;
        MosaicBlurValueText.Text = FormatMosaicBlurValue(blockSize);
        System.Windows.Automation.AutomationProperties.SetName(MosaicBlurSlider, "马赛克模糊度 " + blockSize + " 像素");
    }

    private void UpdateOptionSelection()
    {
        for (int i = 0; i < _sizeButtons.Count; i++)
            _sizeButtons[i].Tag = i == _sizeIndex ? "Active" : "Normal";
        for (int i = 0; i < _colorButtons.Count; i++)
            _colorButtons[i].Tag = i == _colorIndex ? "Active" : "Normal";
        UpdateCurrentColorPreview();
        UpdateFontSizeUi();
    }

    private void UpdateFontSizeUi()
    {
        double current = CurrentFontSize;
        string text = FormatFontSize(current);
        if (_fontSizeInputReady)
        {
            if (!string.Equals(FontSizeInputBox.Text, text, StringComparison.Ordinal))
                FontSizeInputBox.Text = text;
            System.Windows.Automation.AutomationProperties.SetName(FontSizeInputBox, "自定义字号 " + text);
        }
        if (_fontSizeValueButton is not null)
            System.Windows.Automation.AutomationProperties.SetName(_fontSizeValueButton, "选择预设字号 " + text);
        if (_fontSizeDecreaseButton is not null)
            _fontSizeDecreaseButton.IsEnabled = TextFontSizePolicy.CanStepDown(current);
        if (_fontSizeIncreaseButton is not null)
            _fontSizeIncreaseButton.IsEnabled = TextFontSizePolicy.CanStepUp(current);
        for (int i = 0; i < _fontSizeItemButtons.Count && i < TextFontSizePolicy.Presets.Length; i++)
        {
            double preset = TextFontSizePolicy.Presets[i];
            bool active = Math.Abs(preset - current) <= 1e-6;
            _fontSizeItemButtons[i].Tag = active ? "Active" : "Normal";
        }
    }

    private static string FormatFontSize(double size) =>
        ((int)Math.Round(size)).ToString(CultureInfo.InvariantCulture);

    /// <summary>构建文字字号控件组：− / 可直接输入任意数值的字号输入框 / ▼ 预设下拉 / +。</summary>
    private void BuildFontSizeControls()
    {
        double current = CurrentFontSize;
        string currentText = FormatFontSize(current);

        _fontSizeDecreaseButton = CreateFontSizeStepButton("−", "减小字号 (Ctrl+- / Ctrl+滚轮)", () => StepTextFontSizeFromButton(-1));
        _fontSizeIncreaseButton = CreateFontSizeStepButton("+", "增大字号 (Ctrl++ / Ctrl+滚轮)", () => StepTextFontSizeFromButton(1));

        FontSizeInputBox.Text = currentText;
        FontSizeInputBox.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(FontSizeInputBox, "自定义字号 " + currentText);

        _fontSizeValueButton = new Button
        {
            Style = (Style)FindResource("FontSizePresetButtonStyle"),
            Content = "▼",
            ToolTip = CreateDarkToolTip("选择预设字号")
        };
        System.Windows.Automation.AutomationProperties.SetName(_fontSizeValueButton, "选择预设字号 " + currentText);
        ToolTipService.SetInitialShowDelay(_fontSizeValueButton, 260);
        ToolTipService.SetBetweenShowDelay(_fontSizeValueButton, 100);
        ToolTipService.SetShowDuration(_fontSizeValueButton, 6000);
        _fontSizeValueButton.Click += (_, _) => SetFontSizePopupOpen(!_fontSizePopupOpen);

        var group = new StackPanel
        {
            Orientation = WpfOrientation.Horizontal,
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        group.Children.Add(_fontSizeDecreaseButton);
        group.Children.Add(FontSizeInputBox);
        group.Children.Add(_fontSizeValueButton);
        group.Children.Add(_fontSizeIncreaseButton);
        _fontSizeGroup = group;
        OptionsPanel.Children.Add(group);
        _fontSizeInputReady = true;
        UpdateFontSizeUi();
    }

    private Button CreateFontSizeStepButton(string glyph, string tooltip, Action onClick)
    {
        var button = new Button
        {
            Style = (Style)FindResource("FontSizeStepButtonStyle"),
            Content = glyph,
            ToolTip = CreateDarkToolTip(tooltip)
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        ToolTipService.SetInitialShowDelay(button, 260);
        ToolTipService.SetBetweenShowDelay(button, 100);
        ToolTipService.SetShowDuration(button, 6000);
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>构建字号下拉面板的 14 个预设按钮（只建一次，高亮由 UpdateFontSizeUi 驱动）。</summary>
    private void BuildFontSizePopup()
    {
        FontSizePopupPanel.Children.Clear();
        _fontSizeItemButtons.Clear();
        foreach (double preset in TextFontSizePolicy.Presets)
        {
            double size = preset;
            string label = FormatFontSize(size);
            var button = new Button
            {
                Style = (Style)FindResource("FontSizeItemButtonStyle"),
                Content = label,
                Tag = "Normal"
            };
            System.Windows.Automation.AutomationProperties.SetName(button, "字号 " + label);
            button.Click += (_, _) =>
            {
                ApplyTextFontSize(size);
                SetFontSizePopupOpen(false);
                if (!_isEditingText)
                {
                    RootGrid.Focus();
                    Keyboard.Focus(RootGrid);
                }
            };
            _fontSizeItemButtons.Add(button);
            FontSizePopupPanel.Children.Add(button);
        }
    }

    /// <summary>实时调整字号：更新控件状态；编辑中立即重排 InlineTextBox，按需保选区恢复焦点。</summary>
    private void ApplyTextFontSize(double size, bool restoreInlineFocus = true)
    {
        _textFontSize = TextFontSizePolicy.Clamp(size);
        UpdateOptionSelection();
        if (!_isEditingText)
            return;
        UpdateInlineTextBoxLayout();
        if (restoreInlineFocus)
            RestoreInlineTextFocusPreservingSelection();
    }

    private void AdjustTextFontSize(int direction)
    {
        if (direction == 0)
            return;
        double next = direction > 0
            ? TextFontSizePolicy.StepUp(CurrentFontSize)
            : TextFontSizePolicy.StepDown(CurrentFontSize);
        ApplyTextFontSize(next);
    }

    /// <summary>点击 − / + 前先提交输入框中尚未确认的字号，保证步进从用户键入值出发。</summary>
    private void StepTextFontSizeFromButton(int direction)
    {
        if (_fontSizeInputReady && IsFontSizeInputFocused)
            CommitFontSizeInputText(apply: true, restoreInlineFocus: false);
        AdjustTextFontSize(direction);
    }

    /// <summary>字号输入框内 Up/Down ±1px 微调：保留输入框焦点并全选新值，便于连续微调。</summary>
    private double StepTextFontSizeBy(double delta)
    {
        double baseSize = CurrentFontSize;
        if (_fontSizeInputReady && TextFontSizePolicy.TryParseCustomSize(FontSizeInputBox.Text, out double typed))
            baseSize = typed;
        double next = Math.Clamp(Math.Round(baseSize + delta, MidpointRounding.AwayFromZero), TextFontSizePolicy.MinFontSize, TextFontSizePolicy.MaxFontSize);
        ApplyTextFontSize(next, restoreInlineFocus: false);
        return next;
    }

    private bool IsFontSizeInputFocused =>
        _fontSizeInputReady && (ReferenceEquals(Keyboard.FocusedElement, FontSizeInputBox) || FontSizeInputBox.IsKeyboardFocused);

    private void OnFontSizeInputBoxPreviewMouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (!_fontSizeInputReady)
            return;
        // 点击字号输入框：立即取得键盘焦点并全选当前数值，便于直接键入任意数字（不触发 InlineTextBox 提交）。
        FontSizeInputBox.Focus();
        Keyboard.Focus(FontSizeInputBox);
        FontSizeInputBox.SelectAll();
        e.Handled = true;
    }

    private void OnFontSizeInputBoxGotKeyboardFocus(object sender, WpfKeyboardFocusChangedEventArgs e)
    {
        if (!_fontSizeInputReady)
            return;
        FontSizeInputBox.SelectAll();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closed || !_fontSizeInputReady || !FontSizeInputBox.IsKeyboardFocused)
                return;
            FontSizeInputBox.SelectAll();
        }));
    }

    private void OnFontSizeInputBoxLostKeyboardFocus(object sender, WpfKeyboardFocusChangedEventArgs e)
    {
        if (!_fontSizeInputReady)
            return;
        CommitFontSizeInputText(apply: true, restoreInlineFocus: false);
    }

    /// <summary>提交字号输入框：合法输入立即应用并规范化显示；非法输入回退为当前字号。</summary>
    private bool CommitFontSizeInputText(bool apply, bool restoreInlineFocus)
    {
        if (!_fontSizeInputReady)
            return false;
        bool ok = TextFontSizePolicy.TryParseCustomSize(FontSizeInputBox.Text, out double parsed);
        if (ok)
        {
            if (apply && Math.Abs(parsed - CurrentFontSize) > 1e-9)
                ApplyTextFontSize(parsed, restoreInlineFocus);
            string normalized = FormatFontSize(CurrentFontSize);
            if (!string.Equals(FontSizeInputBox.Text, normalized, StringComparison.Ordinal))
                FontSizeInputBox.Text = normalized;
        }
        else
        {
            RestoreFontSizeInputDisplay();
        }
        return ok;
    }

    private void RestoreFontSizeInputDisplay()
    {
        if (!_fontSizeInputReady)
            return;
        string text = FormatFontSize(CurrentFontSize);
        if (!string.Equals(FontSizeInputBox.Text, text, StringComparison.Ordinal))
            FontSizeInputBox.Text = text;
    }

    private void FocusEditorOrRootAfterFontSizeInput()
    {
        if (_isEditingText)
        {
            RestoreInlineTextFocusPreservingSelection();
        }
        else
        {
            RootGrid.Focus();
            Keyboard.Focus(RootGrid);
        }
    }

    /// <summary>展开 / 收起字号下拉面板；不抢走 InlineTextBox 的键盘焦点与选区。</summary>
    private void SetFontSizePopupOpen(bool open)
    {
        bool effective = open && !_closed && _activeTool == AnnotationToolKind.Text;
        if (_fontSizePopupOpen == effective)
        {
            if (!effective)
            {
                FontSizePopupCard.Visibility = Visibility.Collapsed;
                _fontSizePopupRect = WpfRect.Empty;
            }
            return;
        }
        _fontSizePopupOpen = effective;
        if (!effective)
        {
            FontSizePopupCard.Visibility = Visibility.Collapsed;
            _fontSizePopupRect = WpfRect.Empty;
        }
        UpdateFontSizeUi();
        LayoutOverlays();
        if (_isEditingText)
            RestoreInlineTextFocusPreservingSelection();
    }

    /// <summary>编辑中改字号/颜色/展开面板后，延迟到本次输入事件收尾再把焦点与选区原样还给 InlineTextBox。</summary>
    private void RestoreInlineTextFocusPreservingSelection()
    {
        if (!_isEditingText)
            return;
        int caret = InlineTextBox.CaretIndex;
        int selectionStart = InlineTextBox.SelectionStart;
        int selectionLength = InlineTextBox.SelectionLength;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closed || !_isEditingText)
                return;
            InlineTextBox.Focus();
            Keyboard.Focus(InlineTextBox);
            int length = InlineTextBox.Text?.Length ?? 0;
            if (selectionLength > 0)
            {
                int start = Math.Clamp(selectionStart, 0, length);
                int len = Math.Clamp(selectionLength, 0, length - start);
                if (len > 0)
                {
                    InlineTextBox.Select(start, len);
                    return;
                }
            }
            InlineTextBox.CaretIndex = Math.Clamp(caret, 0, length);
        }));
    }

    private WpfColor CurrentColor => _textColorOverride ?? PaletteColors[Math.Clamp(_colorIndex, 0, PaletteColors.Length - 1)];
    private double CurrentStrokeThickness => StrokeLevels[Math.Clamp(_sizeIndex, 0, StrokeLevels.Length - 1)];
    private int CurrentMosaicBlockSize => Math.Clamp((int)Math.Round(_mosaicBlurValue, MidpointRounding.AwayFromZero), (int)MosaicBlurMin, (int)MosaicBlurMax);
    private double CurrentMosaicRadius => MosaicRadiusLevels[Math.Clamp(_sizeIndex, 0, MosaicRadiusLevels.Length - 1)];
    private double CurrentNumberMarkerRadius => NumberMarkerRadiusLevels[Math.Clamp(_sizeIndex, 0, NumberMarkerRadiusLevels.Length - 1)];
    private double CurrentHighlighterThickness => HighlighterStrokeLevels[Math.Clamp(_sizeIndex, 0, HighlighterStrokeLevels.Length - 1)];
    private double CurrentFontSize => TextFontSizePolicy.Clamp(_textFontSize);

    // =====================================================================
    // 状态与鼠标交互
    // =====================================================================

    private void UpdateCursorPixelFromDip(WpfPoint dip)
    {
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        if (width <= 0 || height <= 0 || _scaleX <= 0 || _scaleY <= 0)
            return;
        int ix = (int)Math.Floor(dip.X / _scaleX);
        int iy = (int)Math.Floor(dip.Y / _scaleY);
        _cursorImgX = Math.Clamp(ix, 0, width - 1);
        _cursorImgY = Math.Clamp(iy, 0, height - 1);
    }

    private WpfPoint DipToImagePoint(WpfPoint dip) => new(dip.X / _scaleX, dip.Y / _scaleY);

    private WpfRect ToDipRect(PhysicalRect rect) =>
        new(rect.X * _scaleX, rect.Y * _scaleY, rect.Width * _scaleX, rect.Height * _scaleY);

    private bool IsInsideSelectionDip(WpfPoint p)
    {
        if (!_hasSelection)
            return false;
        WpfRect r = ToDipRect(_selection);
        return p.X >= r.Left && p.X <= r.Right && p.Y >= r.Top && p.Y <= r.Bottom;
    }

    private double DistanceInImagePx(WpfPoint a, WpfPoint b)
    {
        double dx = (a.X - b.X) / Math.Max(_scaleX, 0.0001);
        double dy = (a.Y - b.Y) / Math.Max(_scaleY, 0.0001);
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private WpfPoint GetAnchorCenterDip(PhysicalRect sel, int index)
    {
        WpfRect r = ToDipRect(sel);
        double midX = (r.Left + r.Right) * 0.5;
        double midY = (r.Top + r.Bottom) * 0.5;
        return index switch
        {
            0 => new WpfPoint(r.Left, r.Top),
            1 => new WpfPoint(midX, r.Top),
            2 => new WpfPoint(r.Right, r.Top),
            3 => new WpfPoint(r.Right, midY),
            4 => new WpfPoint(r.Right, r.Bottom),
            5 => new WpfPoint(midX, r.Bottom),
            6 => new WpfPoint(r.Left, r.Bottom),
            _ => new WpfPoint(r.Left, midY)
        };
    }

    private int HitTestAnchor(WpfPoint pos)
    {
        if (!_hasSelection || IsPolygonSelectionActive)
            return -1;
        for (int i = 0; i < 8; i++)
        {
            WpfPoint c = GetAnchorCenterDip(_selection, i);
            if (Math.Abs(pos.X - c.X) <= AnchorHitTolerance && Math.Abs(pos.Y - c.Y) <= AnchorHitTolerance)
                return i;
        }
        return -1;
    }

    private static WpfCursor CursorForAnchor(int anchor) => anchor switch
    {
        0 or 4 => WpfCursors.SizeNWSE,
        2 or 6 => WpfCursors.SizeNESW,
        1 or 5 => WpfCursors.SizeNS,
        3 or 7 => WpfCursors.SizeWE,
        _ => WpfCursors.Arrow
    };

    private void UpdateCursorForState()
    {
        if (_isEditingText)
        {
            RootGrid.Cursor = _textEditDrag switch
            {
                TextEditDragMode.Move => WpfCursors.SizeAll,
                TextEditDragMode.ResizeNW or TextEditDragMode.ResizeSE => WpfCursors.SizeNWSE,
                TextEditDragMode.ResizeNE or TextEditDragMode.ResizeSW => WpfCursors.SizeNESW,
                _ => WpfCursors.IBeam
            };
            return;
        }
        if (_gesture == GestureMode.ShapeResize && _activeShapeHandle >= 0)
        {
            ShapeAnnotation? resizingArrow = _shapeDragPreview ?? FindSelectedShape();
            if (resizingArrow is not null)
            {
                RootGrid.Cursor = CursorForShapeHandle(resizingArrow, _activeShapeHandle);
                return;
            }
        }
        if (_gesture == GestureMode.ShapeMove)
        {
            RootGrid.Cursor = WpfCursors.SizeAll;
            return;
        }
        switch (_state)
        {
            case OverlayState.Hovering:
            case OverlayState.Selecting:
                RootGrid.Cursor = WpfCursors.Cross;
                break;
            case OverlayState.Selected:
                if (!_hasSelection)
                {
                    RootGrid.Cursor = WpfCursors.Arrow;
                }
                else if (IsPolygonSelectionActive)
                {
                    int vertex = HitTestPolygonVertexDip(_cursorDip);
                    RootGrid.Cursor = vertex >= 0 || IsInsidePolygonDip(_cursorDip) ? WpfCursors.SizeAll : WpfCursors.Arrow;
                }
                else
                {
                    int anchor = HitTestAnchor(_cursorDip);
                    if (anchor >= 0)
                    {
                        RootGrid.Cursor = CursorForAnchor(anchor);
                    }
                    else
                    {
                        ShapeAnnotation? selected = FindSelectedShape();
                        int shapeHandle = -1;
                        if (selected is not null && _scaleX > 0 && _scaleY > 0)
                        {
                            var imgPt = new WpfPoint(_cursorDip.X / _scaleX, _cursorDip.Y / _scaleY);
                            double radiusPx = 9.0 / Math.Min(_scaleX, _scaleY);
                            shapeHandle = AnnotationRenderer.HitTestShapeHandle(selected, imgPt, radiusPx);
                        }
                        if (shapeHandle >= 0 && selected is not null)
                            RootGrid.Cursor = CursorForShapeHandle(selected, shapeHandle);
                        else if (IsInsideSelectionDip(_cursorDip) && HitTestShapeAtDip(_cursorDip) is not null)
                            RootGrid.Cursor = WpfCursors.SizeAll;
                        else
                            RootGrid.Cursor = IsInsideSelectionDip(_cursorDip) ? WpfCursors.SizeAll : WpfCursors.Arrow;
                    }
                }
                break;
            case OverlayState.Drawing:
                if (_activeTool == AnnotationToolKind.Text)
                    RootGrid.Cursor = IsInsideSelectionDip(_cursorDip) ? WpfCursors.IBeam : WpfCursors.Arrow;
                else
                {
                    ShapeAnnotation? selected = FindSelectedShape();
                    int shapeHandle = -1;
                    if (selected is not null && _scaleX > 0 && _scaleY > 0)
                    {
                        var imgPt = new WpfPoint(_cursorDip.X / _scaleX, _cursorDip.Y / _scaleY);
                        double radiusPx = 9.0 / Math.Min(_scaleX, _scaleY);
                        shapeHandle = AnnotationRenderer.HitTestShapeHandle(selected, imgPt, radiusPx);
                    }
                    if (shapeHandle >= 0 && selected is not null)
                        RootGrid.Cursor = CursorForShapeHandle(selected, shapeHandle);
                    else if ((IsShapeEditingTool(_activeTool) || (_selectedShapeId.HasValue && IsFreehandTool(_activeTool))) &&
                             IsInsideActiveSelectionDip(_cursorDip) && HitTestShapeAtDip(_cursorDip) is not null)
                        RootGrid.Cursor = WpfCursors.SizeAll;
                    else
                        RootGrid.Cursor = WpfCursors.Cross;
                }
                break;
        }
    }

    private void InitializeUIElementSession()
    {
        if (_createdForPinEdit || IsPinEditMode || _closed)
            return;
        PhysicalRect bounds = _desktop.VirtualBounds;
        int initVx = bounds.X + bounds.Width / 2;
        int initVy = bounds.Y + bounds.Height / 2;
        try
        {
            if (NativeMethods.GetCursorPos(out NativeMethods.POINT cursor))
            {
                initVx = cursor.X;
                initVy = cursor.Y;
            }
        }
        catch (Exception)
        {
            // 读取物理光标失败时退回虚拟桌面中心。
        }
        try
        {
            var session = new UIElementSnapshotSession(
                _windowCandidates,
                _desktop,
                Environment.ProcessId,
                initVx,
                initVy,
                startBackgroundScan: _windowCandidates.Count > 0);
            _uiElementSession = session;
            session.ElementsUpdated += OnUIElementsUpdated;
        }
        catch (Exception)
        {
            _uiElementSession = null;
        }
    }

    private void DetachUIElementSession()
    {
        UIElementSnapshotSession? session = _uiElementSession;
        _uiElementSession = null;
        if (session is not null)
        {
            session.ElementsUpdated -= OnUIElementsUpdated;
            try
            {
                session.Dispose();
            }
            catch (Exception)
            {
                // Dispose 失败不应影响窗口关闭或测试注入。
            }
        }
        System.Threading.Interlocked.Exchange(ref _uiElementsRefreshQueued, 0);
        _hoverHierarchy = Array.Empty<SnapElementCandidate>();
        _hoverHierarchyIndex = 0;
        _hasManualSnapLevel = false;
        _lastSnapValid = false;
        _hasHoverPreview = false;
        ResetHoverAnimation();
    }

    internal void SetUIElementSessionForTest(UIElementSnapshotSession? session)
    {
        if (ReferenceEquals(_uiElementSession, session))
        {
            _hoverHierarchy = Array.Empty<SnapElementCandidate>();
            _hoverHierarchyIndex = 0;
            _hasManualSnapLevel = false;
            _lastSnapValid = false;
            _hasHoverPreview = false;
            ResetHoverAnimation();
            return;
        }
        DetachUIElementSession();
        _uiElementSession = session;
        if (session is not null)
            session.ElementsUpdated += OnUIElementsUpdated;
    }

    private void OnUIElementsUpdated(object? sender, EventArgs e)
    {
        if (_closed)
            return;
        if (System.Threading.Interlocked.Exchange(ref _uiElementsRefreshQueued, 1) != 0)
            return;
        try
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(OnUIElementsRefreshOnUIThread));
        }
        catch (Exception)
        {
            System.Threading.Interlocked.Exchange(ref _uiElementsRefreshQueued, 0);
        }
    }

    private void OnUIElementsRefreshOnUIThread()
    {
        System.Threading.Interlocked.Exchange(ref _uiElementsRefreshQueued, 0);
        if (_closed || IsPinEditMode)
            return;
        if (_state != OverlayState.Hovering || _shapeMode != SelectionShapeMode.Rectangle ||
            !_pointerInside || _pointerOverChrome)
            return;
        _lastSnapValid = false;
        UpdateHoverPreviewAt(_cursorDip, force: true);
        UpdateMagnifierContent();
        LayoutOverlays();
    }

    private bool TryResolveVirtualPointAtDip(WpfPoint dip, out int vx, out int vy)
    {
        vx = 0;
        vy = 0;
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        if (width <= 0 || height <= 0 || _scaleX <= 0 || _scaleY <= 0)
            return false;
        int imgX = Math.Clamp((int)Math.Floor(dip.X / _scaleX), 0, width - 1);
        int imgY = Math.Clamp((int)Math.Floor(dip.Y / _scaleY), 0, height - 1);
        vx = _desktop.VirtualBounds.X + imgX;
        vy = _desktop.VirtualBounds.Y + imgY;
        return true;
    }

    private void UpdateHoverPreviewAt(WpfPoint dip, bool force = false)
    {
        if (!TryResolveVirtualPointAtDip(dip, out int vx, out int vy))
            return;
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;

        if (!force && _lastSnapValid && vx == _lastSnapVx && vy == _lastSnapVy)
            return;
        _lastSnapVx = vx;
        _lastSnapVy = vy;
        _lastSnapValid = true;

        if (_hasManualSnapLevel &&
            (Math.Abs(vx - _manualSnapAnchorVx) > 3 || Math.Abs(vy - _manualSnapAnchorVy) > 3))
        {
            _hasManualSnapLevel = false;
            _hoverHierarchyIndex = 0;
        }
        if (force && !_hasManualSnapLevel)
            _hoverHierarchyIndex = 0;

        IReadOnlyList<SnapElementCandidate> hierarchy = QueryHoverHierarchy(vx, vy);
        int index = 0;
        if (_hasManualSnapLevel && hierarchy.Count > 0)
        {
            int match = -1;
            for (int i = 0; i < hierarchy.Count; i++)
            {
                PhysicalRect candidateImage = _desktop.VirtualToImageRect(hierarchy[i].PhysicalBounds);
                if (candidateImage == _hoverImageRect)
                {
                    match = i;
                    break;
                }
            }
            index = match >= 0 ? match : Math.Clamp(_hoverHierarchyIndex, 0, hierarchy.Count - 1);
        }
        _hoverHierarchy = hierarchy;
        _hoverHierarchyIndex = index;

        PhysicalRect imageRect;
        if (hierarchy.Count > 0)
        {
            imageRect = _desktop.VirtualToImageRect(hierarchy[index].PhysicalBounds);
            if (imageRect.Width <= 0 || imageRect.Height <= 0)
                imageRect = new PhysicalRect(0, 0, width, height);
        }
        else
        {
            imageRect = new PhysicalRect(0, 0, width, height);
        }

        if (!_hasHoverPreview || imageRect != _hoverImageRect)
        {
            _hoverImageRect = imageRect;
            _hasHoverPreview = true;
            UpdateHoverAnimationTarget();
            _chromeLayer.InvalidateVisual();
        }
        else
        {
            _hasHoverPreview = true;
        }
    }

    private IReadOnlyList<SnapElementCandidate> QueryHoverHierarchy(int vx, int vy)
    {
        UIElementSnapshotSession? session = _uiElementSession;
        if (session is not null)
        {
            try
            {
                session.PrioritizeWindowAtVirtualPoint(vx, vy);
                IReadOnlyList<SnapElementCandidate>? hierarchy = session.QueryHierarchyAtVirtualPoint(vx, vy);
                if (hierarchy is not null && hierarchy.Count > 0)
                    return hierarchy;
            }
            catch (Exception)
            {
                // 快照会话异常时回退到窗口级检测，确保悬停捕捉不中断。
            }
        }

        PhysicalRect snapVirtual;
        try
        {
            snapVirtual = _windowDetector.FindSnapRectAtVirtualPoint(vx, vy, _windowCandidates, _desktop);
        }
        catch (Exception)
        {
            snapVirtual = _desktop.VirtualBounds;
        }
        return new[] { new SnapElementCandidate(snapVirtual, IntPtr.Zero, SnapElementKind.Window, 0) };
    }

    internal void SimulateHoverAtDipForTest(WpfPoint dip, bool force = true)
    {
        if (_closed || !IsFinitePoint(dip))
            return;
        _cursorDip = dip;
        _pointerInside = IsPointInsideRoot(dip);
        _pointerOverChrome = IsPointerOverChrome(dip);
        UpdateCursorPixelFromDip(dip);
        UpdateHoverPreviewAt(dip, force);
        UpdateMagnifierContent();
        LayoutOverlays();
    }

    internal bool StepHoverHierarchyForTest(int delta, bool wrap = false) => StepHoverHierarchy(delta, wrap);

    private bool StepHoverHierarchy(int delta, bool wrap)
    {
        if (_closed || delta == 0 || _hoverHierarchy.Count <= 1)
            return false;
        int count = _hoverHierarchy.Count;
        int next = _hoverHierarchyIndex + delta;
        if (wrap)
            next = ((next % count) + count) % count;
        else
            next = Math.Clamp(next, 0, count - 1);
        if (next == _hoverHierarchyIndex)
            return false;

        _hoverHierarchyIndex = next;
        _hasManualSnapLevel = true;
        int anchorVx = _lastSnapVx;
        int anchorVy = _lastSnapVy;
        if (!_lastSnapValid && TryResolveVirtualPointAtDip(_cursorDip, out int cvx, out int cvy))
        {
            anchorVx = cvx;
            anchorVy = cvy;
        }
        _manualSnapAnchorVx = anchorVx;
        _manualSnapAnchorVy = anchorVy;
        ApplyCurrentHoverHierarchyCandidate();
        return true;
    }

    private void ApplyCurrentHoverHierarchyCandidate()
    {
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        PhysicalRect imageRect;
        if (_hoverHierarchy.Count > 0 && _hoverHierarchyIndex >= 0 && _hoverHierarchyIndex < _hoverHierarchy.Count)
        {
            imageRect = _desktop.VirtualToImageRect(_hoverHierarchy[_hoverHierarchyIndex].PhysicalBounds);
            if (imageRect.Width <= 0 || imageRect.Height <= 0)
                imageRect = new PhysicalRect(0, 0, Math.Max(1, width), Math.Max(1, height));
        }
        else
        {
            imageRect = new PhysicalRect(0, 0, Math.Max(1, width), Math.Max(1, height));
        }
        _hoverImageRect = imageRect;
        _hasHoverPreview = true;
        UpdateHoverAnimationTarget();
        _chromeLayer.InvalidateVisual();
        UpdateMagnifierContent();
        LayoutOverlays();
    }

    private static bool HoverRectEdgesDiffer(WpfRect a, WpfRect b) =>
        Math.Abs(a.Left - b.Left) > HoverAnimEpsilonDip ||
        Math.Abs(a.Top - b.Top) > HoverAnimEpsilonDip ||
        Math.Abs(a.Right - b.Right) > HoverAnimEpsilonDip ||
        Math.Abs(a.Bottom - b.Bottom) > HoverAnimEpsilonDip;

    private void UpdateHoverAnimationTarget()
    {
        WpfRect target = ToDipRect(_hoverImageRect);
        if (!_hasAnimatedHoverRect)
        {
            StopHoverAnimation();
            _animatedHoverDipRect = target;
            _hasAnimatedHoverRect = true;
            return;
        }
        if (HoverRectEdgesDiffer(_animatedHoverDipRect, target))
            StartHoverAnimation();
    }

    private void StartHoverAnimation()
    {
        if (_hoverAnimRunning)
            return;
        _hoverAnimRunning = true;
        _hoverAnimLastTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnHoverAnimRendering;
    }

    private void StopHoverAnimation()
    {
        if (!_hoverAnimRunning)
            return;
        _hoverAnimRunning = false;
        CompositionTarget.Rendering -= OnHoverAnimRendering;
    }

    private void ResetHoverAnimation()
    {
        StopHoverAnimation();
        _hasAnimatedHoverRect = false;
        _animatedHoverDipRect = WpfRect.Empty;
    }

    private void OnHoverAnimRendering(object? sender, EventArgs e)
    {
        if (_closed || !_hoverAnimRunning)
        {
            StopHoverAnimation();
            return;
        }
        if (!_hasHoverPreview || _state != OverlayState.Hovering || _shapeMode != SelectionShapeMode.Rectangle || IsPinEditMode)
        {
            StopHoverAnimation();
            return;
        }
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _hoverAnimLastTimestamp) / (double)Stopwatch.Frequency;
        _hoverAnimLastTimestamp = now;
        StepHoverAnimation(dt);
    }

    private void StepHoverAnimation(double dtSeconds)
    {
        if (!_hasAnimatedHoverRect || !_hasHoverPreview || !double.IsFinite(dtSeconds))
            return;
        WpfRect target = ToDipRect(_hoverImageRect);
        double dt = Math.Clamp(dtSeconds, 0.001, 0.050);
        double alpha = 1.0 - Math.Exp(-dt / HoverAnimTauSeconds);
        WpfRect current = _animatedHoverDipRect;
        double l = current.Left + (target.Left - current.Left) * alpha;
        double t = current.Top + (target.Top - current.Top) * alpha;
        double r = current.Right + (target.Right - current.Right) * alpha;
        double b = current.Bottom + (target.Bottom - current.Bottom) * alpha;
        bool converged =
            Math.Abs(target.Left - l) <= HoverAnimEpsilonDip &&
            Math.Abs(target.Top - t) <= HoverAnimEpsilonDip &&
            Math.Abs(target.Right - r) <= HoverAnimEpsilonDip &&
            Math.Abs(target.Bottom - b) <= HoverAnimEpsilonDip;
        if (converged)
        {
            _animatedHoverDipRect = target;
            StopHoverAnimation();
        }
        else
        {
            _animatedHoverDipRect = new WpfRect(l, t, Math.Max(1.0, r - l), Math.Max(1.0, b - t));
        }
        _chromeLayer.InvalidateVisual();
    }

    internal void AdvanceHoverAnimationForTest(double dtSeconds) => StepHoverAnimation(dtSeconds);

    private bool IsPointerOverChrome(WpfPoint p)
    {
        if (!_toolbarRect.IsEmpty && _toolbarRect.Contains(p))
            return true;
        if (!_optionsRect.IsEmpty && _optionsRect.Contains(p))
            return true;
        if (_fontSizePopupOpen && !_fontSizePopupRect.IsEmpty && _fontSizePopupRect.Contains(p))
            return true;
        if (!_shapeCapsuleRect.IsEmpty && _shapeCapsuleRect.Contains(p))
            return true;
        return false;
    }


    // =====================================================================
    // P2 自由选区：形状模式胶囊、多边形 / 套索草稿与顶点交互
    // =====================================================================

    private void BuildShapeModeCapsule()
    {
        _shapeRectangleButton = ShapeRectangleButton;
        _shapePolygonButton = ShapePolygonButton;
        _shapeFreeformButton = ShapeFreeformButton;
        ShapeModeCapsule.LayoutUpdated += OnShapeModeCapsuleLayoutUpdated;
        UpdateShapeModeCapsuleVisuals();
    }

    private Button? GetShapeModeButton(SelectionShapeMode mode)
    {
        if (mode == SelectionShapeMode.Rectangle)
            return _shapeRectangleButton;
        if (mode == SelectionShapeMode.Polygon)
            return _shapePolygonButton;
        if (mode == SelectionShapeMode.Freeform)
            return _shapeFreeformButton;
        return null;
    }

    private void UpdateShapeModeCapsuleVisuals()
    {
        if (_shapeRectangleButton is not null)
            _shapeRectangleButton.Tag = _shapeMode == SelectionShapeMode.Rectangle ? "Active" : "Normal";
        if (_shapePolygonButton is not null)
            _shapePolygonButton.Tag = _shapeMode == SelectionShapeMode.Polygon ? "Active" : "Normal";
        if (_shapeFreeformButton is not null)
            _shapeFreeformButton.Tag = _shapeMode == SelectionShapeMode.Freeform ? "Active" : "Normal";
        UpdateShapeModeIndicator(animate: true);
    }

    private void OnShapeModeCapsuleLayoutUpdated(object? sender, EventArgs e)
    {
        if (_closed)
            return;
        if (ShapeModeCapsule.Visibility != Visibility.Visible)
            return;
        UpdateShapeModeIndicator(animate: false);
    }

    private bool TryGetShapeIndicatorTarget(Button active, out double x, out double width)
    {
        x = 0.0;
        width = 0.0;
        if (active.ActualWidth <= 0 || ShapeModeCapsuleGrid.ActualWidth <= 0)
            return false;
        try
        {
            WpfPoint origin = active.TranslatePoint(new WpfPoint(0, 0), ShapeModeCapsuleGrid);
            x = origin.X;
            width = active.ActualWidth;
            return double.IsFinite(x) && double.IsFinite(width) && width > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private void UpdateShapeModeIndicator(bool animate)
    {
        Button? active = GetShapeModeButton(_shapeMode);
        if (active is null)
            return;
        if (ShapeModeCapsule.Visibility != Visibility.Visible)
        {
            _shapeIndicatorReady = false;
            _shapeIndicatorTargetValid = false;
            ShapeModeActiveIndicator.Visibility = Visibility.Collapsed;
            ClearShapeModeButtonBackgrounds();
            return;
        }
        if (!TryGetShapeIndicatorTarget(active, out double x, out double width))
        {
            ShapeModeActiveIndicator.Visibility = Visibility.Collapsed;
            SetShapeIndicatorFallback(active);
            return;
        }
        bool same = _shapeIndicatorReady && _shapeIndicatorTargetValid &&
                    Math.Abs(_shapeIndicatorTargetX - x) < 0.01 &&
                    Math.Abs(_shapeIndicatorTargetWidth - width) < 0.01;
        if (same)
            return;

        bool canAnimate = animate && _shapeIndicatorReady && _shapeIndicatorTargetValid;
        _shapeIndicatorTargetX = x;
        _shapeIndicatorTargetWidth = width;
        _shapeIndicatorTargetValid = true;
        _shapeIndicatorReady = true;
        ShapeModeActiveIndicator.Visibility = Visibility.Visible;
        ClearShapeModeButtonBackgrounds();
        if (canAnimate)
            AnimateShapeIndicator(x, width);
        else
            SnapShapeIndicator(x, width);
    }

    private void SnapShapeIndicator(double x, double width)
    {
        StopShapeIndicatorAnimations();
        ShapeModeIndicatorTransform.X = x;
        ShapeModeActiveIndicator.Width = width;
    }

    private void AnimateShapeIndicator(double x, double width)
    {
        TimeSpan duration = TimeSpan.FromMilliseconds(160);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var xAnimation = new DoubleAnimation(x, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        var widthAnimation = new DoubleAnimation(width, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.HoldEnd
        };
        ShapeModeIndicatorTransform.BeginAnimation(TranslateTransform.XProperty, xAnimation, HandoffBehavior.SnapshotAndReplace);
        ShapeModeActiveIndicator.BeginAnimation(FrameworkElement.WidthProperty, widthAnimation, HandoffBehavior.SnapshotAndReplace);
    }

    private void StopShapeIndicatorAnimations()
    {
        ShapeModeIndicatorTransform.BeginAnimation(TranslateTransform.XProperty, null);
        ShapeModeActiveIndicator.BeginAnimation(FrameworkElement.WidthProperty, null);
    }

    private void ClearShapeModeButtonBackgrounds()
    {
        // 清除本地值而非写入 Transparent 本地值，否则会压住样式里的悬停背景触发器。
        if (_shapeRectangleButton is not null)
            _shapeRectangleButton.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
        if (_shapePolygonButton is not null)
            _shapePolygonButton.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
        if (_shapeFreeformButton is not null)
            _shapeFreeformButton.ClearValue(System.Windows.Controls.Control.BackgroundProperty);
    }

    private void SetShapeIndicatorFallback(Button active)
    {
        ClearShapeModeButtonBackgrounds();
        active.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "AccentBrush");
    }

    private void OnShapeModeButtonClick(object sender, RoutedEventArgs e)
    {
        if (_closed || IsPinEditMode)
            return;
        if (ReferenceEquals(sender, _shapeRectangleButton))
            SetShapeMode(SelectionShapeMode.Rectangle);
        else if (ReferenceEquals(sender, _shapePolygonButton))
            SetShapeMode(SelectionShapeMode.Polygon);
        else if (ReferenceEquals(sender, _shapeFreeformButton))
            SetShapeMode(SelectionShapeMode.Freeform);
    }

    private void SetShapeMode(SelectionShapeMode mode)
    {
        if (IsPinEditMode || _hasSelection || _state != OverlayState.Hovering)
            return;
        ClearSuppressedDoubleClickComplete();
        if (_gesture == GestureMode.FreeformSelect)
        {
            _gesture = GestureMode.None;
            ReleasePointerCaptureSafe();
        }
        _shapeMode = mode;
        ClearShapeDrafts();
        _dragStartPolygonPoints = null;
        _hasHoverPreview = false;
        _lastSnapValid = false;
        ResetHoverAnimation();
        _pointerOverChrome = IsPointerOverChrome(_cursorDip);
        UpdateShapeModeCapsuleVisuals();
        if (mode == SelectionShapeMode.Rectangle && _pointerInside && !_pointerOverChrome)
            UpdateHoverPreviewAt(_cursorDip, force: true);
        RootGrid.Cursor = _pointerOverChrome ? WpfCursors.Arrow : WpfCursors.Cross;
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    internal void SetShapeModeForTest(SelectionShapeMode mode)
    {
        _shapeMode = mode;
        ClearShapeDrafts();
        _hasHoverPreview = false;
        _lastSnapValid = false;
        ResetHoverAnimation();
        UpdateShapeModeCapsuleVisuals();
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    internal bool CompletePolygonForTest(IReadOnlyList<WpfPoint> imagePoints, SelectionShapeMode sourceMode = SelectionShapeMode.Polygon)
    {
        return CompletePolygonCore(imagePoints, sourceMode);
    }

    private void ClearShapeDrafts()
    {
        _polygonDraftPoints.Clear();
        _freeformDraftPoints.Clear();
        _hasShapePreviewPoint = false;
        _polygonSnapCloseCandidate = false;
        _hoveredVertexIndex = -1;
        _activeVertexIndex = -1;
    }

    private void ClearPolygonAndLassoState()
    {
        _activePolygonPoints = null;
        _dragStartPolygonPoints = null;
        _suppressNextSelectedDoubleClick = false;
        ClearShapeDrafts();
    }

    private bool IsPolygonSelectionActive => _hasSelection && _activePolygonPoints is { Count: >= 3 };

    private WpfPoint ClampImagePoint(WpfPoint imagePoint)
    {
        double w = Math.Max(0, _desktop.VirtualBounds.Width);
        double h = Math.Max(0, _desktop.VirtualBounds.Height);
        return new WpfPoint(Math.Clamp(imagePoint.X, 0.0, w), Math.Clamp(imagePoint.Y, 0.0, h));
    }

    private static double DistanceSquared(WpfPoint a, WpfPoint b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    private int HitTestPolygonVertexDip(WpfPoint pos)
    {
        if (!_hasSelection || _state != OverlayState.Selected || _activeTool != AnnotationToolKind.None || _activePolygonPoints is not { Count: >= 3 })
            return -1;
        if (_gesture != GestureMode.None && _gesture != GestureMode.PolygonVertexDrag)
            return -1;
        double radius = AnchorHitTolerance;
        double limit = radius * radius;
        for (int i = _activePolygonPoints.Count - 1; i >= 0; i--)
        {
            WpfPoint p = _activePolygonPoints[i];
            var dip = new WpfPoint(p.X * _scaleX, p.Y * _scaleY);
            if (DistanceSquared(dip, pos) <= limit)
                return i;
        }
        return -1;
    }

    private bool IsInsideActiveSelectionDip(WpfPoint pos) =>
        IsPolygonSelectionActive ? IsInsidePolygonDip(pos) : IsInsideSelectionDip(pos);

    private bool IsInsidePolygonDip(WpfPoint pos)
    {
        if (!_hasSelection || _activePolygonPoints is not { Count: >= 3 } || _scaleX <= 0 || _scaleY <= 0)
            return false;
        return PolygonSelectionPolicy.IsPointInPolygon(DipToImagePoint(pos), _activePolygonPoints);
    }

    private bool CompletePolygonCore(IReadOnlyList<WpfPoint> points, SelectionShapeMode sourceMode)
    {
        if (IsPinEditMode || points is null || points.Count < 3)
            return false;
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        if (!PolygonSelectionPolicy.IsValidClosedPolygon(points, width, height))
            return false;
        PhysicalRect bbox = PolygonSelectionPolicy.ComputeBoundingBox(points, width, height);
        if (bbox.Width <= 0 || bbox.Height <= 0)
            return false;

        var copy = new List<WpfPoint>(points.Count);
        for (int i = 0; i < points.Count; i++)
            copy.Add(points[i]);

        _gesture = GestureMode.None;
        ClearShapeDrafts();
        _dragStartPolygonPoints = null;
        _suppressNextSelectedDoubleClick = false;
        _activePolygonPoints = copy;
        _shapeMode = sourceMode;
        _activeAnchor = -1;
        _hoveredAnchor = -1;
        ReleasePointerCaptureSafe();

        if (_engine.ActiveDraft is not null || _engine.Items.Count > 0 || _engine.CanUndo || _engine.CanRedo)
            _engine.Clear();

        _selection = bbox;
        _hasSelection = true;
        _hasHoverPreview = false;
        _lastSnapValid = false;
        ResetHoverAnimation();
        _state = OverlayState.Selected;
        _activeTool = AnnotationToolKind.None;
        RootGrid.Cursor = WpfCursors.Arrow;

        UpdateShapeModeCapsuleVisuals();
        UpdateToolbarStates();
        RebuildOptions();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateCursorForState();
        LayoutOverlays();
        return true;
    }

    private void HandlePolygonVertexClick(WpfPoint pos, WpfMouseButtonEventArgs e)
    {
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        if (width <= 0 || height <= 0 || _scaleX <= 0 || _scaleY <= 0)
            return;
        e.Handled = true;
        WpfPoint img = ClampImagePoint(DipToImagePoint(pos));
        _lastSnapValid = false;
        _hasHoverPreview = false;

        if (e.ClickCount >= 2)
        {
            if (_polygonDraftPoints.Count >= 2 && DistanceSquared(_polygonDraftPoints[^1], img) > 0.0001)
                _polygonDraftPoints.Add(img);
            if (!TryClosePolygonDraft())
            {
                _shapePreviewImagePoint = img;
                _hasShapePreviewPoint = true;
                _polygonSnapCloseCandidate = false;
                _chromeLayer.InvalidateVisual();
            }
            LayoutOverlays();
            return;
        }

        if (_polygonDraftPoints.Count >= 3 &&
            PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(img, _polygonDraftPoints[0], PolygonSelectionPolicy.DefaultCloseSnapRadiusPx))
        {
            if (TryClosePolygonDraft())
                _suppressNextSelectedDoubleClick = e.ClickCount == 1;
            e.Handled = true;
            return;
        }

        if (_polygonDraftPoints.Count == 0 || DistanceSquared(_polygonDraftPoints[^1], img) > 0.0001)
            _polygonDraftPoints.Add(img);
        _shapePreviewImagePoint = img;
        _hasShapePreviewPoint = true;
        _polygonSnapCloseCandidate = false;
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private bool TryClosePolygonDraft()
    {
        if (_polygonDraftPoints.Count < 3)
            return false;
        var snapshot = new List<WpfPoint>(_polygonDraftPoints);
        return CompletePolygonCore(snapshot, SelectionShapeMode.Polygon);
    }

    private bool RemoveLastPolygonDraftVertex()
    {
        if (IsPinEditMode || _hasSelection || _state != OverlayState.Hovering || _shapeMode != SelectionShapeMode.Polygon || _polygonDraftPoints.Count == 0)
            return false;
        _polygonDraftPoints.RemoveAt(_polygonDraftPoints.Count - 1);
        if (_polygonDraftPoints.Count == 0)
        {
            _hasShapePreviewPoint = false;
            _polygonSnapCloseCandidate = false;
        }
        else if (_hasShapePreviewPoint)
        {
            _polygonSnapCloseCandidate = _polygonDraftPoints.Count >= 3 &&
                PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(_shapePreviewImagePoint, _polygonDraftPoints[0], PolygonSelectionPolicy.DefaultCloseSnapRadiusPx);
        }
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
        return true;
    }

    private void ClearPolygonDraftOnly()
    {
        _polygonDraftPoints.Clear();
        _hasShapePreviewPoint = false;
        _polygonSnapCloseCandidate = false;
        RootGrid.Cursor = _pointerOverChrome ? WpfCursors.Arrow : WpfCursors.Cross;
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private void BeginFreeformDraft(WpfPoint pos)
    {
        WpfPoint img = ClampImagePoint(DipToImagePoint(pos));
        _freeformDraftPoints.Clear();
        _freeformDraftPoints.Add(img);
        _shapePreviewImagePoint = img;
        _hasShapePreviewPoint = true;
        _polygonSnapCloseCandidate = false;
        _hasHoverPreview = false;
        _lastSnapValid = false;
        _downDip = pos;
        _downPx = _cursorImgX;
        _downPy = _cursorImgY;
        _gesture = GestureMode.FreeformSelect;
        RootGrid.CaptureMouse();
        RootGrid.Cursor = WpfCursors.Cross;
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private void UpdateFreeformDraftFromPointer(WpfPoint pos)
    {
        WpfPoint img = ClampImagePoint(DipToImagePoint(pos));
        double minDist = FreeformSampleMinDistancePx;
        if (_freeformDraftPoints.Count == 0 || DistanceSquared(_freeformDraftPoints[^1], img) >= minDist * minDist)
            _freeformDraftPoints.Add(img);
        _shapePreviewImagePoint = img;
        _hasShapePreviewPoint = true;
        _chromeLayer.InvalidateVisual();
    }

    private void FinishFreeformDraft()
    {
        _gesture = GestureMode.None;
        ReleasePointerCaptureSafe();
        var raw = new List<WpfPoint>(_freeformDraftPoints);
        _freeformDraftPoints.Clear();
        _hasShapePreviewPoint = false;
        _polygonSnapCloseCandidate = false;
        if (raw.Count >= 3)
        {
            IReadOnlyList<WpfPoint> simplified = PolygonSelectionPolicy.SimplifyFreeformPoints(raw);
            if (simplified.Count >= 3 && CompletePolygonCore(simplified, SelectionShapeMode.Freeform))
                return;
        }
        _pointerOverChrome = IsPointerOverChrome(_cursorDip);
        RootGrid.Cursor = _pointerOverChrome ? WpfCursors.Arrow : WpfCursors.Cross;
        _chromeLayer.InvalidateVisual();
        UpdateToolbarStates();
        LayoutOverlays();
    }

    private void UpdatePolygonVertexDragFromPointer(WpfPoint pos)
    {
        if (!IsPolygonSelectionActive || _activePolygonPoints is null || _activeVertexIndex < 0 || _activeVertexIndex >= _activePolygonPoints.Count)
            return;
        var candidate = new List<WpfPoint>(_activePolygonPoints);
        candidate[_activeVertexIndex] = ClampImagePoint(DipToImagePoint(pos));
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        if (!PolygonSelectionPolicy.IsValidClosedPolygon(candidate, width, height))
            return;
        PhysicalRect bbox = PolygonSelectionPolicy.ComputeBoundingBox(candidate, width, height);
        if (bbox.Width <= 0 || bbox.Height <= 0)
            return;
        _activePolygonPoints = candidate;
        _selection = bbox;
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }


    private void HandleShapeSelectionHoverMove(WpfPoint pos)
    {
        RootGrid.Cursor = _pointerOverChrome ? WpfCursors.Arrow : WpfCursors.Cross;
        if (_shapeMode == SelectionShapeMode.Polygon)
        {
            if (_polygonDraftPoints.Count > 0 && !_pointerOverChrome)
            {
                WpfPoint img = ClampImagePoint(DipToImagePoint(pos));
                _shapePreviewImagePoint = img;
                _hasShapePreviewPoint = true;
                _polygonSnapCloseCandidate = _polygonDraftPoints.Count >= 3 &&
                    PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(img, _polygonDraftPoints[0], PolygonSelectionPolicy.DefaultCloseSnapRadiusPx);
            }
        }
        else if (_shapeMode == SelectionShapeMode.Freeform && !_pointerOverChrome)
        {
            _shapePreviewImagePoint = ClampImagePoint(DipToImagePoint(pos));
            _hasShapePreviewPoint = true;
        }
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    // =====================================================================
    // 几何标注（矩形 / 椭圆 / 箭头）选中与二次编辑
    // =====================================================================

    private static bool IsShapeEditingTool(AnnotationToolKind tool) =>
        tool is AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Arrow;

    private static bool IsFreehandTool(AnnotationToolKind tool) =>
        tool is AnnotationToolKind.Brush or AnnotationToolKind.Mosaic or AnnotationToolKind.Highlighter or AnnotationToolKind.NumberMarker;

    private static bool IsEditableShapeAnnotation(ShapeAnnotation shape) =>
        shape.ShapeKind is AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Arrow;

    private static WpfCursor CursorForShapeHandle(ShapeAnnotation shape, int handleIndex) =>
        shape.ShapeKind == AnnotationToolKind.Arrow ? WpfCursors.SizeAll : CursorForAnchor(handleIndex);

    private ShapeAnnotation? FindShape(Guid id)
    {
        IReadOnlyList<AnnotationItem> items = _engine.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is ShapeAnnotation shape && shape.Id == id)
                return shape;
        }
        return null;
    }

    private ShapeAnnotation? FindSelectedShape() =>
        _selectedShapeId.HasValue ? FindShape(_selectedShapeId.Value) : null;

    private ShapeAnnotation? HitTestShapeAtDip(WpfPoint pos)
    {
        if (!_hasSelection || !IsInsideActiveSelectionDip(pos) || _scaleX <= 0 || _scaleY <= 0)
            return null;
        var imgPt = new WpfPoint(pos.X / _scaleX, pos.Y / _scaleY);
        return AnnotationRenderer.HitTestShape(_engine.Items, imgPt, 8.0);
    }

    private int HitTestSelectedShapeHandleAtDip(WpfPoint pos, out ShapeAnnotation? shape)
    {
        shape = _shapeDragPreview ?? FindSelectedShape();
        if (shape is null || _scaleX <= 0 || _scaleY <= 0)
            return -1;
        var imgPt = new WpfPoint(pos.X / _scaleX, pos.Y / _scaleY);
        double radiusPx = 9.0 / Math.Max(0.0001, Math.Min(_scaleX, _scaleY));
        return AnnotationRenderer.HitTestShapeHandle(shape, imgPt, radiusPx);
    }

    private static bool HasShapeGeometryChanged(ShapeAnnotation a, ShapeAnnotation b)
    {
        const double epsilon = 1e-6;
        return Math.Abs(a.StartX - b.StartX) > epsilon ||
               Math.Abs(a.StartY - b.StartY) > epsilon ||
               Math.Abs(a.EndX - b.EndX) > epsilon ||
               Math.Abs(a.EndY - b.EndY) > epsilon;
    }

    private void SyncOptionIndexesToStyle(WpfColor color, double thickness)
    {
        bool paletteMatch = false;
        for (int i = 0; i < PaletteColors.Length; i++)
        {
            if (PaletteColors[i] == color)
            {
                _colorIndex = i;
                _textColorOverride = null;
                paletteMatch = true;
                break;
            }
        }
        if (!paletteMatch)
        {
            _colorIndex = Math.Clamp(_colorIndex, 0, PaletteColors.Length - 1);
            _textColorOverride = color;
        }

        int bestSize = Math.Clamp(_sizeIndex, 0, StrokeLevels.Length - 1);
        double bestDiff = double.MaxValue;
        for (int i = 0; i < StrokeLevels.Length; i++)
        {
            double diff = Math.Abs(StrokeLevels[i] - thickness);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestSize = i;
            }
        }
        _sizeIndex = bestSize;
    }

    private bool ApplyStyleToSelectedShape(WpfColor? color, double? strokeThickness)
    {
        ShapeAnnotation? selectedShape = FindSelectedShape();
        if (selectedShape is null)
            return false;
        WpfColor newColor = color ?? selectedShape.StrokeColor;
        double newThickness = strokeThickness ?? selectedShape.StrokeThickness;
        if (!double.IsFinite(newThickness) || newThickness <= 0)
            return false;
        if (newColor == selectedShape.StrokeColor && Math.Abs(newThickness - selectedShape.StrokeThickness) <= 1e-9)
        {
            SyncOptionIndexesToStyle(newColor, newThickness);
            UpdateOptionSelection();
            return true;
        }
        ShapeAnnotation updated = selectedShape.Clone();
        updated.StrokeColor = newColor;
        updated.StrokeThickness = newThickness;
        if (!_engine.UpdateItem(selectedShape.Id, updated))
            return false;
        SyncOptionIndexesToStyle(newColor, newThickness);
        UpdateOptionSelection();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        return true;
    }

    private bool SelectShape(Guid? id)
    {
        if (!id.HasValue)
        {
            ClearSelectedShape();
            return true;
        }
        ShapeAnnotation? shape = FindShape(id.Value);
        if (shape is null)
        {
            ClearSelectedShape();
            return false;
        }
        _selectedShapeId = id.Value;
        _hoveredShapeId = null;
        _hoveredShapeHandle = -1;
        _activeShapeHandle = -1;
        _shapeDragOriginal = null;
        _shapeDragPreview = null;
        if (_state == OverlayState.Selected && _activeTool == AnnotationToolKind.None)
        {
            SyncOptionIndexesToStyle(shape.StrokeColor, shape.StrokeThickness);
            RebuildOptions();
        }
        else
        {
            UpdateOptionSelection();
        }
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateCursorForState();
        LayoutOverlays();
        return true;
    }

    private void ClearSelectedShape()
    {
        _selectedShapeId = null;
        _hoveredShapeId = null;
        _hoveredShapeHandle = -1;
        _activeShapeHandle = -1;
        _shapeDragOriginal = null;
        _shapeDragPreview = null;
        if (_state == OverlayState.Selected && _activeTool == AnnotationToolKind.None)
            RebuildOptions();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
    }

    private void ResetShapeEditingState()
    {
        _selectedShapeId = null;
        _hoveredShapeId = null;
        _hoveredShapeHandle = -1;
        _activeShapeHandle = -1;
        _shapeDragOriginal = null;
        _shapeDragPreview = null;
    }

    private void SetShapeHover(int handleIndex, Guid? shapeId)
    {
        if (_hoveredShapeHandle == handleIndex && _hoveredShapeId == shapeId)
            return;
        _hoveredShapeHandle = handleIndex;
        _hoveredShapeId = shapeId;
        _chromeLayer.InvalidateVisual();
    }

    private void ClearShapeHover(bool refresh)
    {
        bool changed = _hoveredShapeId.HasValue || _hoveredShapeHandle != -1;
        _hoveredShapeId = null;
        _hoveredShapeHandle = -1;
        if (changed && refresh)
            _chromeLayer.InvalidateVisual();
    }

    private void ApplyShapeHoverForDrawingTool(WpfPoint pos)
    {
        bool canHit = IsShapeEditingTool(_activeTool) ||
                      (_selectedShapeId.HasValue && IsFreehandTool(_activeTool));
        if (!canHit || !_hasSelection || !IsInsideActiveSelectionDip(pos))
        {
            ClearShapeHover(true);
            RootGrid.Cursor = WpfCursors.Cross;
            return;
        }
        ShapeAnnotation? selectedShape = FindSelectedShape();
        int handle = HitTestSelectedShapeHandleAtDip(pos, out ShapeAnnotation? handleShape);
        if (handle >= 0 && handleShape is not null)
        {
            SetShapeHover(handle, null);
            RootGrid.Cursor = CursorForShapeHandle(handleShape, handle);
            return;
        }
        ShapeAnnotation? hoverHit = IsShapeEditingTool(_activeTool) || _selectedShapeId.HasValue
            ? (IsShapeEditingTool(_activeTool) ? HitTestShapeAtDip(pos) : HitShapeBorderForSelectedOnly(pos, selectedShape))
            : null;
        if (hoverHit is not null)
        {
            SetShapeHover(-1, hoverHit.Id);
            RootGrid.Cursor = WpfCursors.SizeAll;
            return;
        }
        SetShapeHover(-1, null);
        RootGrid.Cursor = WpfCursors.Cross;
    }

    private ShapeAnnotation? HitShapeBorderForSelectedOnly(WpfPoint pos, ShapeAnnotation? selectedShape)
    {
        if (selectedShape is null || !IsInsideActiveSelectionDip(pos) || _scaleX <= 0 || _scaleY <= 0)
            return null;
        var imgPt = new WpfPoint(pos.X / _scaleX, pos.Y / _scaleY);
        ShapeAnnotation? hit = AnnotationRenderer.HitTestShape(new AnnotationItem[] { selectedShape }, imgPt, 8.0);
        return hit;
    }

    private void BeginShapeResizeGesture(WpfPoint pos, int handleIndex, ShapeAnnotation shape)
    {
        _selectedShapeId = shape.Id;
        _hoveredShapeHandle = handleIndex;
        _activeShapeHandle = handleIndex;
        _hoveredShapeId = null;
        _shapeDragOriginal = shape.Clone();
        _shapeDragPreview = null;
        _shapeDragStartImagePoint = new WpfPoint(pos.X / Math.Max(_scaleX, 0.0001), pos.Y / Math.Max(_scaleY, 0.0001));
        _downDip = pos;
        _gesture = GestureMode.ShapeResize;
        RootGrid.CaptureMouse();
        RootGrid.Cursor = CursorForShapeHandle(shape, handleIndex);
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private void BeginShapeMoveGesture(WpfPoint pos, ShapeAnnotation shape)
    {
        _selectedShapeId = shape.Id;
        _hoveredShapeId = shape.Id;
        _hoveredShapeHandle = -1;
        _activeShapeHandle = -1;
        _shapeDragOriginal = shape.Clone();
        _shapeDragPreview = null;
        _shapeDragStartImagePoint = new WpfPoint(pos.X / Math.Max(_scaleX, 0.0001), pos.Y / Math.Max(_scaleY, 0.0001));
        _downDip = pos;
        _gesture = GestureMode.ShapeMove;
        RootGrid.CaptureMouse();
        RootGrid.Cursor = WpfCursors.SizeAll;
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private bool TryBeginShapeEditGesture(WpfPoint pos, bool allowBorderWithoutSelection)
    {
        if (!_hasSelection || _scaleX <= 0 || _scaleY <= 0)
            return false;
        if (_selectedShapeId.HasValue)
        {
            ShapeAnnotation? selectedShape = FindSelectedShape();
            int handle = HitTestSelectedShapeHandleAtDip(pos, out ShapeAnnotation? handleShape);
            if (handle >= 0 && handleShape is not null)
            {
                BeginShapeResizeGesture(pos, handle, handleShape);
                return true;
            }
            if (!allowBorderWithoutSelection)
            {
                ShapeAnnotation? selectedBorderHit = HitShapeBorderForSelectedOnly(pos, selectedShape);
                if (selectedBorderHit is not null)
                {
                    BeginShapeMoveGesture(pos, selectedBorderHit);
                    return true;
                }
                return false;
            }
        }
        if (!allowBorderWithoutSelection)
            return false;
        ShapeAnnotation? hit = HitTestShapeAtDip(pos);
        if (hit is null)
            return false;
        SelectShape(hit.Id);
        BeginShapeMoveGesture(pos, hit);
        return true;
    }

    private void UpdateShapeResizeFromPointer(WpfPoint pos)
    {
        if (_shapeDragOriginal is null || !_selectedShapeId.HasValue)
            return;
        bool shift = (ReadActiveModifiers() & WpfModifierKeys.Shift) != 0;
        var imgPt = new WpfPoint(pos.X / Math.Max(_scaleX, 0.0001), pos.Y / Math.Max(_scaleY, 0.0001));
        _shapeDragPreview = AnnotationRenderer.ResizeShapeByHandle(
            _shapeDragOriginal,
            _activeShapeHandle,
            imgPt,
            shift,
            _hasSelection ? _selection : (PhysicalRect?)null);
    }

    private void UpdateShapeMoveFromPointer(WpfPoint pos)
    {
        if (_shapeDragOriginal is null)
            return;
        double dipDx = pos.X - _downDip.X;
        double dipDy = pos.Y - _downDip.Y;
        if (Math.Sqrt(dipDx * dipDx + dipDy * dipDy) <= 2.0)
        {
            _shapeDragPreview = null;
            return;
        }
        var imgPt = new WpfPoint(pos.X / Math.Max(_scaleX, 0.0001), pos.Y / Math.Max(_scaleY, 0.0001));
        double dx = imgPt.X - _shapeDragStartImagePoint.X;
        double dy = imgPt.Y - _shapeDragStartImagePoint.Y;
        _shapeDragPreview = AnnotationRenderer.MoveShapeByDelta(
            _shapeDragOriginal,
            dx,
            dy,
            _hasSelection ? _selection : (PhysicalRect?)null);
    }

    private void CommitShapeDragOnMouseUp()
    {
        _gesture = GestureMode.None;
        _activeShapeHandle = -1;
        ReleasePointerCaptureSafe();
        ShapeAnnotation? original = _shapeDragOriginal;
        ShapeAnnotation? preview = _shapeDragPreview;
        if (original is not null && preview is not null && HasShapeGeometryChanged(original, preview))
        {
            _engine.UpdateItem(original.Id, preview);
            _selectedShapeId = original.Id;
        }
        _shapeDragOriginal = null;
        _shapeDragPreview = null;
        _pointerOverChrome = IsPointerOverChrome(_cursorDip);
        _hoveredShapeHandle = -1;
        _hoveredShapeId = null;
        UpdateCursorForState();
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        UpdateToolbarStates();
        LayoutOverlays();
    }

    private void CancelShapeDragGesture()
    {
        _gesture = GestureMode.None;
        _activeShapeHandle = -1;
        ReleasePointerCaptureSafe();
        _shapeDragOriginal = null;
        _shapeDragPreview = null;
        UpdateCursorForState();
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private bool DeleteSelectedShape()
    {
        if (!_selectedShapeId.HasValue)
            return false;
        Guid id = _selectedShapeId.Value;
        if (!_engine.RemoveItem(id))
            return false;
        _selectedShapeId = null;
        _hoveredShapeId = null;
        _hoveredShapeHandle = -1;
        _activeShapeHandle = -1;
        _shapeDragOriginal = null;
        _shapeDragPreview = null;
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateCursorForState();
        LayoutOverlays();
        return true;
    }

    private void NudgeSelectedShape(double dx, double dy)
    {
        ShapeAnnotation? shape = FindSelectedShape();
        if (shape is null)
            return;
        ShapeAnnotation moved = AnnotationRenderer.MoveShapeByDelta(shape, dx, dy, _hasSelection ? _selection : (PhysicalRect?)null);
        if (!HasShapeGeometryChanged(shape, moved))
            return;
        if (!_engine.UpdateItem(shape.Id, moved))
            return;
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateToolbarStates();
        LayoutOverlays();
    }

    private void DrawShapeBoundingFrame(DrawingContext dc, ShapeAnnotation shape, WpfPen pen)
    {
        double left = Math.Min(shape.StartX, shape.EndX);
        double right = Math.Max(shape.StartX, shape.EndX);
        double top = Math.Min(shape.StartY, shape.EndY);
        double bottom = Math.Max(shape.StartY, shape.EndY);
        if (shape.ShapeKind == AnnotationToolKind.Arrow)
        {
            dc.DrawLine(
                pen,
                new WpfPoint(shape.StartX * _scaleX, shape.StartY * _scaleY),
                new WpfPoint(shape.EndX * _scaleX, shape.EndY * _scaleY));
            return;
        }
        var rect = new WpfRect(
            left * _scaleX,
            top * _scaleY,
            Math.Max(0, right - left) * _scaleX,
            Math.Max(0, bottom - top) * _scaleY);
        dc.DrawRectangle(null, pen, rect);
    }

    private void DrawShapeSelectionFrame(DrawingContext dc, ShapeAnnotation shape, WpfPen pen)
    {
        // 矩形 / 椭圆统一画外接矩形虚线框；箭头沿起点到终点画提示线。
        DrawShapeBoundingFrame(dc, shape, pen);
    }

    private void DrawShapeHoverOutline(DrawingContext dc, ShapeAnnotation shape, WpfPen pen)
    {
        if (shape.ShapeKind != AnnotationToolKind.Ellipse)
        {
            DrawShapeBoundingFrame(dc, shape, pen);
            return;
        }
        double left = Math.Min(shape.StartX, shape.EndX);
        double right = Math.Max(shape.StartX, shape.EndX);
        double top = Math.Min(shape.StartY, shape.EndY);
        double bottom = Math.Max(shape.StartY, shape.EndY);
        double w = Math.Max(0, right - left) * _scaleX;
        double h = Math.Max(0, bottom - top) * _scaleY;
        if (w <= 0 || h <= 0)
            return;
        dc.DrawEllipse(
            null,
            pen,
            new WpfPoint(left * _scaleX + w * 0.5, top * _scaleY + h * 0.5),
            w * 0.5,
            h * 0.5);
    }

    private void RenderShapeEditingChrome(DrawingContext dc)
    {
        if (!_layersReady || _isEditingText || _scaleX <= 0 || _scaleY <= 0)
            return;
        if (_gesture == GestureMode.None && _hoveredShapeId.HasValue && _hoveredShapeId != _selectedShapeId)
        {
            ShapeAnnotation? hoveredShape = FindShape(_hoveredShapeId.Value);
            if (hoveredShape is not null && IsEditableShapeAnnotation(hoveredShape))
                DrawShapeHoverOutline(dc, hoveredShape, ShapeHoverDashPen);
        }
        if (!_selectedShapeId.HasValue)
            return;
        ShapeAnnotation? selectedShape = _shapeDragPreview ?? FindShape(_selectedShapeId.Value);
        if (selectedShape is null || !IsEditableShapeAnnotation(selectedShape))
            return;
        DrawShapeSelectionFrame(dc, selectedShape, ShapeSelectionDashPen);
        WpfPoint[] handles = AnnotationRenderer.GetShapeHandleImagePoints(selectedShape);
        bool isArrow = selectedShape.ShapeKind == AnnotationToolKind.Arrow;
        for (int i = 0; i < handles.Length; i++)
        {
            var center = new WpfPoint(handles[i].X * _scaleX, handles[i].Y * _scaleY);
            bool highlighted = i == _hoveredShapeHandle ||
                               (_gesture == GestureMode.ShapeResize && i == _activeShapeHandle);
            double radius = isArrow ? (highlighted ? 6.5 : 5.0) : (highlighted ? 5.5 : 4.5);
            if (highlighted)
                dc.DrawEllipse(null, HoverGlowPen, center, radius + 4.0, radius + 4.0);
            dc.DrawEllipse(highlighted ? HoverAnchorBrush : WhiteBrush, ShapeHandlePen, center, radius, radius);
        }
    }

    // ---- 供 Wave 2 测试与视觉截图使用的 internal 接缝 ----
    internal Guid? SelectedShapeIdForTest => _selectedShapeId;
    internal Guid? HoveredShapeIdForTest => _hoveredShapeId;
    internal void SelectShapeForTest(Guid? id) => SelectShape(id);

    internal bool ResizeSelectedShapeHandleForTest(int handleIndex, WpfPoint targetImagePoint, bool constrainShift = false)
    {
        ShapeAnnotation? selectedShape = FindSelectedShape();
        if (selectedShape is null || handleIndex < 0 || handleIndex >= AnnotationRenderer.GetShapeHandleImagePoints(selectedShape).Length)
            return false;
        ShapeAnnotation resized = AnnotationRenderer.ResizeShapeByHandle(
            selectedShape,
            handleIndex,
            targetImagePoint,
            constrainShift,
            _hasSelection ? _selection : (PhysicalRect?)null);
        if (!HasShapeGeometryChanged(selectedShape, resized))
            return true;
        if (!_engine.UpdateItem(selectedShape.Id, resized))
            return false;
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateToolbarStates();
        LayoutOverlays();
        return true;
    }

    internal bool MoveSelectedShapeByDeltaForTest(double dx, double dy)
    {
        ShapeAnnotation? selectedShape = FindSelectedShape();
        if (selectedShape is null)
            return false;
        ShapeAnnotation moved = AnnotationRenderer.MoveShapeByDelta(
            selectedShape,
            dx,
            dy,
            _hasSelection ? _selection : (PhysicalRect?)null);
        if (!HasShapeGeometryChanged(selectedShape, moved))
            return true;
        if (!_engine.UpdateItem(selectedShape.Id, moved))
            return false;
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateToolbarStates();
        LayoutOverlays();
        return true;
    }

    internal bool DeleteSelectedShapeForTest() => DeleteSelectedShape();

    internal bool ApplyStyleToSelectedShapeForTest(WpfColor? color = null, double? strokeThickness = null) =>
        ApplyStyleToSelectedShape(color, strokeThickness);

    private void OnRootMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (_closed)
            return;
        if (_isEditingText && _textEditDrag != TextEditDragMode.None)
            return;
        WpfPoint pos = ResolveEventPosition(e);
        if (!IsFinitePoint(pos))
            return;
        _cursorDip = pos;
        _pointerInside = IsPointInsideRoot(pos);
        _pointerOverChrome = IsPointerOverChrome(pos);
        UpdateCursorPixelFromDip(pos);

        switch (_gesture)
        {
            case GestureMode.PolygonVertexDrag:
                UpdatePolygonVertexDragFromPointer(pos);
                return;
            case GestureMode.FreeformSelect:
                UpdateFreeformDraftFromPointer(pos);
                return;
            case GestureMode.DrawDraft:
                UpdateDraftAt(pos);
                return;
            case GestureMode.ShapeResize:
                UpdateShapeResizeFromPointer(pos);
                _chromeLayer.InvalidateVisual();
                _annotationLayer.InvalidateVisual();
                LayoutOverlays();
                return;
            case GestureMode.ShapeMove:
                UpdateShapeMoveFromPointer(pos);
                _chromeLayer.InvalidateVisual();
                _annotationLayer.InvalidateVisual();
                LayoutOverlays();
                return;
            case GestureMode.Resize:
                UpdateResizeFromPointer(pos);
                _chromeLayer.InvalidateVisual();
                _annotationLayer.InvalidateVisual();
                LayoutOverlays();
                return;
            case GestureMode.Move:
                UpdateMoveFromPointer(pos);
                _chromeLayer.InvalidateVisual();
                _annotationLayer.InvalidateVisual();
                LayoutOverlays();
                return;
            case GestureMode.Selecting:
                UpdateSelectingFromPointer(pos);
                _chromeLayer.InvalidateVisual();
                _annotationLayer.InvalidateVisual();
                LayoutOverlays();
                return;
            case GestureMode.PendingSelect:
                UpdateHoverPreviewAt(pos);
                if (DistanceInImagePx(_downDip, pos) > 3.0)
                {
                    BeginSelectingGesture(pos);
                }
                else
                {
                    LayoutOverlays();
                }
                return;
        }

        switch (_state)
        {
            case OverlayState.Hovering:
                if (!IsPinEditMode && _shapeMode != SelectionShapeMode.Rectangle)
                {
                    HandleShapeSelectionHoverMove(pos);
                    break;
                }
                RootGrid.Cursor = _pointerOverChrome ? WpfCursors.Arrow : WpfCursors.Cross;
                UpdateHoverPreviewAt(pos);
                LayoutOverlays();
                break;

            case OverlayState.Selected:
                if (IsPolygonSelectionActive)
                {
                    if (_pointerOverChrome)
                    {
                        if (_hoveredVertexIndex != -1)
                        {
                            _hoveredVertexIndex = -1;
                            _chromeLayer.InvalidateVisual();
                        }
                        RootGrid.Cursor = WpfCursors.Arrow;
                    }
                    else
                    {
                        int vertex = HitTestPolygonVertexDip(pos);
                        if (vertex != _hoveredVertexIndex)
                        {
                            _hoveredVertexIndex = vertex;
                            _chromeLayer.InvalidateVisual();
                        }
                        RootGrid.Cursor = vertex >= 0 || IsInsidePolygonDip(pos) ? WpfCursors.SizeAll : WpfCursors.Arrow;
                    }
                    LayoutOverlays();
                    break;
                }
                if (_pointerOverChrome)
                {
                    if (_hoveredAnchor != -1)
                    {
                        _hoveredAnchor = -1;
                        _chromeLayer.InvalidateVisual();
                    }
                    ClearShapeHover(true);
                    RootGrid.Cursor = WpfCursors.Arrow;
                }
                else
                {
                    int anchor = HitTestAnchor(pos);
                    if (anchor != _hoveredAnchor)
                    {
                        _hoveredAnchor = anchor;
                        _chromeLayer.InvalidateVisual();
                    }
                    if (anchor >= 0)
                    {
                        ClearShapeHover(true);
                        RootGrid.Cursor = CursorForAnchor(anchor);
                    }
                    else
                    {
                        ShapeAnnotation? selectedShape = FindSelectedShape();
                        int shapeHandle = HitTestSelectedShapeHandleAtDip(pos, out ShapeAnnotation? handleShape);
                        if (shapeHandle >= 0 && handleShape is not null)
                        {
                            SetShapeHover(shapeHandle, null);
                            RootGrid.Cursor = CursorForShapeHandle(handleShape, shapeHandle);
                        }
                        else
                        {
                            ShapeAnnotation? hoverHit = IsInsideSelectionDip(pos) ? HitTestShapeAtDip(pos) : null;
                            SetShapeHover(-1, hoverHit?.Id);
                            RootGrid.Cursor = hoverHit is not null || IsInsideSelectionDip(pos)
                                ? WpfCursors.SizeAll
                                : WpfCursors.Arrow;
                        }
                    }
                }
                LayoutOverlays();
                break;

            case OverlayState.Drawing:
                if (_isEditingText)
                {
                    RootGrid.Cursor = _pointerOverChrome ? WpfCursors.Arrow : WpfCursors.IBeam;
                    LayoutOverlays();
                    break;
                }
                if (_pointerOverChrome)
                {
                    ClearShapeHover(true);
                    RootGrid.Cursor = WpfCursors.Arrow;
                }
                else if (_activeTool == AnnotationToolKind.Text)
                {
                    ClearShapeHover(true);
                    RootGrid.Cursor = IsInsideActiveSelectionDip(pos) ? WpfCursors.IBeam : WpfCursors.Arrow;
                }
                else
                {
                    // 多边形选区的透明空隙不参与绘制：仅轮廓内部显示十字，外部保持箭头，避免误以为可落笔。
                    if (IsPolygonSelectionActive && !IsInsidePolygonDip(pos))
                    {
                        ClearShapeHover(true);
                        RootGrid.Cursor = WpfCursors.Arrow;
                    }
                    else
                    {
                        ApplyShapeHoverForDrawingTool(pos);
                    }
                }
                LayoutOverlays();
                break;
        }
    }

    private void OnRootMouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (_closed)
            return;
        WpfPoint pos = ResolveEventPosition(e);
        if (!IsFinitePoint(pos))
            return;
        _cursorDip = pos;
        _pointerInside = true;
        _pointerOverChrome = IsPointerOverChrome(pos);
        UpdateCursorPixelFromDip(pos);

        if (_isEditingText)
            return;
        if (_pointerOverChrome)
        {
            ClearSuppressedDoubleClickComplete();
            return;
        }
        if (e.ClickCount >= 2)
        {
            if (TryConsumeSuppressedDoubleClickComplete(pos))
            {
                e.Handled = true;
                return;
            }
        }
        else
        {
            ClearSuppressedDoubleClickComplete();
        }

        switch (_state)
        {
            case OverlayState.Hovering:
                if (!IsPinEditMode && _shapeMode == SelectionShapeMode.Polygon)
                {
                    HandlePolygonVertexClick(pos, e);
                    break;
                }
                if (!IsPinEditMode && _shapeMode == SelectionShapeMode.Freeform)
                {
                    BeginFreeformDraft(pos);
                    e.Handled = true;
                    break;
                }
                UpdateHoverPreviewAt(pos, force: true);
                _downDip = pos;
                _downPx = _cursorImgX;
                _downPy = _cursorImgY;
                _gesture = GestureMode.PendingSelect;
                RootGrid.CaptureMouse();
                e.Handled = true;
                break;

            case OverlayState.Selected:
                if (IsPolygonSelectionActive)
                {
                    if (e.ClickCount >= 2 && _suppressNextSelectedDoubleClick)
                    {
                        _suppressNextSelectedDoubleClick = false;
                        e.Handled = true;
                        break;
                    }
                    _suppressNextSelectedDoubleClick = false;
                    int polygonVertex = HitTestPolygonVertexDip(pos);
                    if (e.ClickCount >= 2 && polygonVertex < 0 && IsInsidePolygonDip(pos))
                    {
                        TextAnnotation? hitPolygonDoubleClick = HitTestTextAtDip(pos);
                        if (hitPolygonDoubleClick is not null)
                        {
                            EnterTextToolAndEditExisting(hitPolygonDoubleClick);
                            e.Handled = true;
                            break;
                        }
                        if (_selectedShapeId.HasValue && TryBeginShapeEditGesture(pos, allowBorderWithoutSelection: true))
                        {
                            e.Handled = true;
                            break;
                        }
                        e.Handled = true;
                        CompleteFromDoubleClick();
                        break;
                    }
                    if (polygonVertex >= 0)
                    {
                        _activeVertexIndex = polygonVertex;
                        _hoveredVertexIndex = polygonVertex;
                        _dragStartPolygonPoints = new List<WpfPoint>(_activePolygonPoints!);
                        _downDip = pos;
                        _gesture = GestureMode.PolygonVertexDrag;
                        RootGrid.CaptureMouse();
                        RootGrid.Cursor = WpfCursors.SizeAll;
                        _chromeLayer.InvalidateVisual();
                        LayoutOverlays();
                        e.Handled = true;
                        break;
                    }
                    if (IsInsidePolygonDip(pos))
                    {
                        _activeAnchor = -1;
                        _hoveredAnchor = -1;
                        _dragStartSelection = _selection;
                        _dragStartPolygonPoints = new List<WpfPoint>(_activePolygonPoints!);
                        _downDip = pos;
                        _gesture = GestureMode.Move;
                        RootGrid.CaptureMouse();
                        RootGrid.Cursor = WpfCursors.SizeAll;
                        _chromeLayer.InvalidateVisual();
                        LayoutOverlays();
                        e.Handled = true;
                        break;
                    }
                    if (IsPinEditMode)
                    {
                        e.Handled = true;
                        break;
                    }
                    ClearToHovering(clearAnnotations: true);
                    e.Handled = true;
                    break;
                }

                int anchor = HitTestAnchor(pos);
                if (anchor >= 0)
                {
                    ClearShapeHover(true);
                    _hoveredAnchor = anchor;
                    _activeAnchor = anchor;
                    _dragStartSelection = _selection;
                    _downDip = pos;
                    _gesture = GestureMode.Resize;
                    RootGrid.CaptureMouse();
                    RootGrid.Cursor = CursorForAnchor(anchor);
                    _chromeLayer.InvalidateVisual();
                    LayoutOverlays();
                    e.Handled = true;
                }
                else if (TryBeginShapeEditGesture(pos, allowBorderWithoutSelection: true))
                {
                    e.Handled = true;
                }
                else
                {
                    if (_selectedShapeId.HasValue)
                        ClearSelectedShape();
                    if (e.ClickCount >= 2 && IsInsideSelectionDip(pos))
                    {
                        TextAnnotation? hitOnDoubleClick = HitTestTextAtDip(pos);
                        if (hitOnDoubleClick is not null)
                        {
                            EnterTextToolAndEditExisting(hitOnDoubleClick);
                            e.Handled = true;
                            break;
                        }
                        e.Handled = true;
                        CompleteFromDoubleClick();
                        break;
                    }
                    if (IsInsideSelectionDip(pos))
                    {
                        _activeAnchor = -1;
                        _hoveredAnchor = -1;
                        _dragStartSelection = _selection;
                        _downDip = pos;
                        _gesture = GestureMode.Move;
                        RootGrid.CaptureMouse();
                        RootGrid.Cursor = WpfCursors.SizeAll;
                        _chromeLayer.InvalidateVisual();
                        LayoutOverlays();
                        e.Handled = true;
                    }
                    else
                    {
                        if (IsPinEditMode)
                        {
                            e.Handled = true;
                            break;
                        }
                        ClearToHovering(clearAnnotations: true);
                        e.Handled = true;
                    }
                }
                break;

            case OverlayState.Drawing:
                // 选区空白处双击直接完成（普通模式复制 / 贴图编辑模式应用更新）；命中已有文字则进入重编辑。
                if (e.ClickCount >= 2 && IsInsideActiveSelectionDip(pos))
                {
                    TextAnnotation? hitOnDoubleClick = HitTestTextAtDip(pos);
                    if (hitOnDoubleClick is not null)
                    {
                        EnterTextToolAndEditExisting(hitOnDoubleClick);
                        e.Handled = true;
                        break;
                    }
                    // 双击落在选中图形的控制手柄 / 边框上：进入拖拽调整而不是误提交整张截图。
                    if ((IsShapeEditingTool(_activeTool) || _selectedShapeId.HasValue) &&
                        TryBeginShapeEditGesture(pos, allowBorderWithoutSelection: IsShapeEditingTool(_activeTool)))
                    {
                        e.Handled = true;
                        break;
                    }
                    e.Handled = true;
                    CompleteFromDoubleClick();
                    break;
                }
                if (_activeTool == AnnotationToolKind.None)
                {
                    _state = OverlayState.Selected;
                    ResetHoverAnimation();
                    UpdateToolbarStates();
                    LayoutOverlays();
                    e.Handled = true;
                    break;
                }

                if (!IsInsideActiveSelectionDip(pos))
                {
                    if (IsPinEditMode)
                    {
                        e.Handled = true;
                        break;
                    }
                    ClearToHovering(clearAnnotations: true);
                    e.Handled = true;
                    break;
                }

                if (_activeTool == AnnotationToolKind.Text)
                {
                    TextAnnotation? existingHit = HitTestTextAtDip(pos);
                    if (existingHit is not null)
                        BeginTextEditingExisting(existingHit);
                    else
                        BeginTextEditing(DipToImagePoint(pos));
                    e.Handled = true;
                    break;
                }

                if (IsShapeEditingTool(_activeTool) || IsFreehandTool(_activeTool))
                {
                    if (TryBeginShapeEditGesture(pos, allowBorderWithoutSelection: IsShapeEditingTool(_activeTool)))
                    {
                        e.Handled = true;
                        break;
                    }
                    if (_selectedShapeId.HasValue)
                        ClearSelectedShape();
                    BeginDraft(pos);
                    e.Handled = true;
                    break;
                }

                BeginDraft(pos);
                e.Handled = true;
                break;
        }
    }

    /// <summary>按画布 DIP 位置命中已提交文字（图像像素空间，padding 6px，后绘制优先）。</summary>
    private TextAnnotation? HitTestTextAtDip(WpfPoint pos)
    {
        if (!_hasSelection || !IsInsideActiveSelectionDip(pos) || _scaleX <= 0 || _scaleY <= 0)
            return null;
        var imgPt = new WpfPoint(pos.X / _scaleX, pos.Y / _scaleY);
        return AnnotationRenderer.HitTestText(_engine.Items, imgPt, 6.0);
    }

    private void OnRootMouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
        if (_closed)
            return;
        WpfPoint pos = ResolveEventPosition(e);
        if (IsFinitePoint(pos))
        {
            _cursorDip = pos;
            _pointerInside = IsPointInsideRoot(pos);
            UpdateCursorPixelFromDip(pos);
        }

        switch (_gesture)
        {
            case GestureMode.PendingSelect:
            {
                _gesture = GestureMode.None;
                ReleasePointerCaptureSafe();
                PhysicalRect preview = _hoverImageRect;
                bool hasPreview = _hasHoverPreview;
                if (hasPreview && preview.Width >= 1 && preview.Height >= 1)
                {
                    EnterSelected(FitSelection(preview));
                }
                else
                {
                    UpdateHoverPreviewAt(_cursorDip, force: true);
                    LayoutOverlays();
                }
                break;
            }

            case GestureMode.Selecting:
            {
                _gesture = GestureMode.None;
                ReleasePointerCaptureSafe();
                if (_selection.Width >= MinSelectionSize && _selection.Height >= MinSelectionSize)
                {
                    EnterSelected(_selection);
                }
                else
                {
                    ReturnToHoveringAfterTinySelection();
                }
                break;
            }

            case GestureMode.Resize:
            case GestureMode.Move:
            {
                _gesture = GestureMode.None;
                _activeAnchor = -1;
                _dragStartPolygonPoints = null;
                ReleasePointerCaptureSafe();
                _pointerOverChrome = IsPointerOverChrome(_cursorDip);
                _hoveredAnchor = _pointerOverChrome ? -1 : HitTestAnchor(_cursorDip);
                _hoveredVertexIndex = _pointerOverChrome ? -1 : HitTestPolygonVertexDip(_cursorDip);
                UpdateCursorForState();
                _chromeLayer.InvalidateVisual();
                _annotationLayer.InvalidateVisual();
                LayoutOverlays();
                break;
            }

            case GestureMode.ShapeResize:
            case GestureMode.ShapeMove:
                CommitShapeDragOnMouseUp();
                break;

            case GestureMode.PolygonVertexDrag:
            {
                _gesture = GestureMode.None;
                _activeVertexIndex = -1;
                _dragStartPolygonPoints = null;
                ReleasePointerCaptureSafe();
                _pointerOverChrome = IsPointerOverChrome(_cursorDip);
                _hoveredVertexIndex = _pointerOverChrome ? -1 : HitTestPolygonVertexDip(_cursorDip);
                UpdateCursorForState();
                _chromeLayer.InvalidateVisual();
                _annotationLayer.InvalidateVisual();
                LayoutOverlays();
                break;
            }

            case GestureMode.FreeformSelect:
            {
                FinishFreeformDraft();
                break;
            }

            case GestureMode.DrawDraft:
            {
                _gesture = GestureMode.None;
                ReleasePointerCaptureSafe();
                // 行为 A：画完松手后自动保持选中刚提交的几何图形，直接露出手柄方便微调。
                ShapeAnnotation? committedShape = _engine.ActiveDraft as ShapeAnnotation;
                _engine.CommitDraft();
                if (committedShape is not null && FindShape(committedShape.Id) is not null)
                {
                    _selectedShapeId = committedShape.Id;
                    _hoveredShapeId = null;
                    _hoveredShapeHandle = -1;
                    _activeShapeHandle = -1;
                    SyncOptionIndexesToStyle(committedShape.StrokeColor, committedShape.StrokeThickness);
                    UpdateOptionSelection();
                }
                _annotationLayer.InvalidateVisual();
                _chromeLayer.InvalidateVisual();
                UpdateToolbarStates();
                LayoutOverlays();
                break;
            }
        }
    }

    private void OnRootMouseLeave(object sender, WpfMouseEventArgs e)
    {
        if (_closed)
            return;
        _pointerInside = false;
        _pointerOverChrome = false;
        if (_gesture == GestureMode.None)
        {
            if (_hoveredAnchor != -1)
            {
                _hoveredAnchor = -1;
                _chromeLayer.InvalidateVisual();
            }
            ClearShapeHover(true);
            LayoutOverlays();
        }
    }

    private void OnRootLostMouseCapture(object sender, WpfMouseEventArgs e)
    {
        if (_closed || _gesture == GestureMode.None)
            return;
        // 非主动释放（窗口失活/系统抢占）时安全中止手势，避免状态卡死。
        AbortGesture();
    }

    private PhysicalRect FitSelection(PhysicalRect rect)
    {
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        int left = Math.Clamp(rect.X, 0, Math.Max(0, width - 1));
        int top = Math.Clamp(rect.Y, 0, Math.Max(0, height - 1));
        int w = Math.Clamp(rect.Width, 1, Math.Max(1, width - left));
        int h = Math.Clamp(rect.Height, 1, Math.Max(1, height - top));
        return new PhysicalRect(left, top, w, h);
    }

    private void BeginSelectingGesture(WpfPoint pos)
    {
        ResetHoverAnimation();
        _state = OverlayState.Selecting;
        _gesture = GestureMode.Selecting;
        _hoveredAnchor = -1;
        _activeAnchor = -1;
        RootGrid.Cursor = WpfCursors.Cross;
        UpdateSelectingFromPointer(pos);
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private void UpdateSelectingFromPointer(WpfPoint pos)
    {
        UpdateCursorPixelFromDip(pos);
        int left = Math.Min(_downPx, _cursorImgX);
        int top = Math.Min(_downPy, _cursorImgY);
        int right = Math.Max(_downPx, _cursorImgX) + 1;
        int bottom = Math.Max(_downPy, _cursorImgY) + 1;
        int width = Math.Max(1, right - left);
        int height = Math.Max(1, bottom - top);
        _selection = new PhysicalRect(left, top, width, height);
        _hasSelection = true;
    }

    private void UpdateResizeFromPointer(WpfPoint pos)
    {
        // 普通截图夹紧在虚拟桌面内；PinEditMode 严格夹紧在贴图边界内（最小 16x16，绝不裁出背景桌面）。
        PhysicalRect limits = IsPinEditMode
            ? _pinEditBounds!.Value
            : new PhysicalRect(0, 0, _desktop.VirtualBounds.Width, _desktop.VirtualBounds.Height);
        int minSize = IsPinEditMode ? PinEditMinSelectionSize : MinSelectionSize;
        int minW = Math.Min(minSize, Math.Max(1, limits.Width));
        int minH = Math.Min(minSize, Math.Max(1, limits.Height));

        double dx = (pos.X - _downDip.X) / Math.Max(_scaleX, 0.0001);
        double dy = (pos.Y - _downDip.Y) / Math.Max(_scaleY, 0.0001);

        PhysicalRect start = _dragStartSelection;
        int sL = start.Left;
        int sT = start.Top;
        int sR = start.Right;
        int sB = start.Bottom;

        bool moveLeft = _activeAnchor is 0 or 6 or 7;
        bool moveRight = _activeAnchor is 2 or 3 or 4;
        bool moveTop = _activeAnchor is 0 or 1 or 2;
        bool moveBottom = _activeAnchor is 4 or 5 or 6;

        if (moveLeft)
            sL = (int)Math.Round(Math.Clamp(start.Left + dx, limits.Left, Math.Max(limits.Left, sR - minW)));
        if (moveRight)
            sR = (int)Math.Round(Math.Clamp(start.Right + dx, Math.Min(limits.Right, sL + minW), limits.Right));
        if (moveTop)
            sT = (int)Math.Round(Math.Clamp(start.Top + dy, limits.Top, Math.Max(limits.Top, sB - minH)));
        if (moveBottom)
            sB = (int)Math.Round(Math.Clamp(start.Bottom + dy, Math.Min(limits.Bottom, sT + minH), limits.Bottom));

        if (sR - sL < 1 || sB - sT < 1)
            return;
        _selection = new PhysicalRect(sL, sT, sR - sL, sB - sT);
        _hasSelection = true;
    }

    private void UpdateMoveFromPointer(WpfPoint pos)
    {
        double dx = (pos.X - _downDip.X) / Math.Max(_scaleX, 0.0001);
        double dy = (pos.Y - _downDip.Y) / Math.Max(_scaleY, 0.0001);
        PhysicalRect limits = IsPinEditMode
            ? _pinEditBounds!.Value
            : new PhysicalRect(0, 0, _desktop.VirtualBounds.Width, _desktop.VirtualBounds.Height);
        PhysicalRect start = _dragStartSelection;
        int maxX = Math.Max(limits.Left, limits.Right - start.Width);
        int maxY = Math.Max(limits.Top, limits.Bottom - start.Height);
        int nx = Math.Clamp(start.X + (int)Math.Round(dx), limits.Left, maxX);
        int ny = Math.Clamp(start.Y + (int)Math.Round(dy), limits.Top, maxY);
        _selection = new PhysicalRect(nx, ny, start.Width, start.Height);
        _hasSelection = true;
        if (IsPolygonSelectionActive && _dragStartPolygonPoints is { } startPolygon &&
            _activePolygonPoints is not null && startPolygon.Count == _activePolygonPoints.Count)
        {
            int moveDx = nx - start.X;
            int moveDy = ny - start.Y;
            SetTranslatedPolygonPoints(_activePolygonPoints, startPolygon, moveDx, moveDy);
        }
    }

    private static void SetTranslatedPolygonPoints(List<WpfPoint> target, List<WpfPoint> source, int dx, int dy)
    {
        for (int i = 0; i < target.Count && i < source.Count; i++)
            target[i] = new WpfPoint(source[i].X + dx, source[i].Y + dy);
    }

    private void AbortGesture()
    {
        GestureMode gesture = _gesture;
        _gesture = GestureMode.None;
        _activeAnchor = -1;
        ReleasePointerCaptureSafe();

        if (gesture == GestureMode.DrawDraft)
        {
            if (_engine.ActiveDraft is not null)
                _engine.CancelDraft();
            _annotationLayer.InvalidateVisual();
            UpdateToolbarStates();
        }
        else if (gesture == GestureMode.PendingSelect || gesture == GestureMode.Selecting)
        {
            ClearPolygonAndLassoState();
            _state = OverlayState.Hovering;
            _activeTool = AnnotationToolKind.None;
            _hasSelection = false;
            _selection = default;
            _hasHoverPreview = false;
            _lastSnapValid = false;
            if (_engine.ActiveDraft is not null)
                _engine.CancelDraft();
            if (_engine.Items.Count > 0 || _engine.CanUndo || _engine.CanRedo)
                _engine.Clear();
            UpdateToolbarStates();
            RebuildOptions();
            RootGrid.Cursor = WpfCursors.Cross;
            UpdateHoverPreviewAt(_cursorDip, force: true);
        }
        else if (gesture == GestureMode.Resize || gesture == GestureMode.Move)
        {
            _hoveredAnchor = HitTestAnchor(_cursorDip);
        }
        else if (gesture == GestureMode.ShapeResize || gesture == GestureMode.ShapeMove)
        {
            // 取消本次图形拖拽，丢弃预览并保持选中态。
            _shapeDragOriginal = null;
            _shapeDragPreview = null;
            _activeShapeHandle = -1;
            _hoveredAnchor = HitTestAnchor(_cursorDip);
        }
        else if (gesture == GestureMode.PolygonVertexDrag)
        {
            if (_dragStartPolygonPoints is not null && _activePolygonPoints is not null &&
                _dragStartPolygonPoints.Count == _activePolygonPoints.Count)
            {
                _activePolygonPoints = new List<WpfPoint>(_dragStartPolygonPoints);
                _selection = _dragStartSelection;
            }
            _dragStartPolygonPoints = null;
            _activeVertexIndex = -1;
            _hoveredVertexIndex = -1;
        }
        else if (gesture == GestureMode.FreeformSelect)
        {
            _freeformDraftPoints.Clear();
            _hasShapePreviewPoint = false;
            _polygonSnapCloseCandidate = false;
            _hasHoverPreview = false;
            _lastSnapValid = false;
            RootGrid.Cursor = WpfCursors.Cross;
        }

        UpdateCursorForState();
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private void EnterSelected(PhysicalRect imageRect)
    {
        if (imageRect.Width <= 0 || imageRect.Height <= 0)
            return;
        ClearPolygonAndLassoState();
        _gesture = GestureMode.None;
        _activeAnchor = -1;
        _hoveredAnchor = -1;
        ResetShapeEditingState();
        ReleasePointerCaptureSafe();

        if (_engine.ActiveDraft is not null || _engine.Items.Count > 0 || _engine.CanUndo || _engine.CanRedo)
            _engine.Clear();

        _selection = imageRect;
        _hasSelection = true;
        _hasHoverPreview = false;
        _lastSnapValid = false;
        ResetHoverAnimation();
        _state = OverlayState.Selected;
        _activeTool = AnnotationToolKind.None;
        RootGrid.Cursor = WpfCursors.Arrow;

        UpdateToolbarStates();
        RebuildOptions();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateCursorForState();
        LayoutOverlays();
    }

    private void ReturnToHoveringAfterTinySelection()
    {
        ClearPolygonAndLassoState();
        _state = OverlayState.Hovering;
        _activeTool = AnnotationToolKind.None;
        _gesture = GestureMode.None;
        _hasSelection = false;
        _selection = default;
        _hasHoverPreview = false;
        _lastSnapValid = false;
        ResetHoverAnimation();
        _activeAnchor = -1;
        _hoveredAnchor = -1;
        ResetShapeEditingState();
        RootGrid.Cursor = WpfCursors.Cross;
        if (_engine.ActiveDraft is not null)
            _engine.CancelDraft();
        UpdateToolbarStates();
        RebuildOptions();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateHoverPreviewAt(_cursorDip, force: true);
        LayoutOverlays();
    }

    private void ClearToHovering(bool clearAnnotations)
    {
        ClearPolygonAndLassoState();
        _gesture = GestureMode.None;
        _activeAnchor = -1;
        _hoveredAnchor = -1;
        ResetShapeEditingState();
        ReleasePointerCaptureSafe();

        _state = OverlayState.Hovering;
        _activeTool = AnnotationToolKind.None;
        _hasSelection = false;
        _selection = default;
        _hasHoverPreview = false;
        _lastSnapValid = false;
        ResetHoverAnimation();

        if (_engine.ActiveDraft is not null)
            _engine.CancelDraft();
        if (clearAnnotations && (_engine.Items.Count > 0 || _engine.CanUndo || _engine.CanRedo))
            _engine.Clear();

        RootGrid.Cursor = WpfCursors.Cross;
        UpdateToolbarStates();
        RebuildOptions();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        UpdateHoverPreviewAt(_cursorDip, force: true);
        LayoutOverlays();
    }

    private void DeactivateTool()
    {
        if (_engine.ActiveDraft is not null)
            _engine.CancelDraft();
        _gesture = GestureMode.None;
        ReleasePointerCaptureSafe();
        _activeTool = AnnotationToolKind.None;
        _hoveredAnchor = -1;
        _activeAnchor = -1;
        ResetShapeEditingState();
        _state = _hasSelection ? OverlayState.Selected : OverlayState.Hovering;
        UpdateToolbarStates();
        RebuildOptions();
        UpdateCursorForState();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private void HandleToolButtonClick(AnnotationToolKind kind)
    {
        if (_isEditingText)
            CommitTextEditing();
        if (!_hasSelection)
            return;
        if (_state != OverlayState.Selected && _state != OverlayState.Drawing)
            return;
        if (_gesture != GestureMode.None)
            return;
        ToggleOrSelectTool(kind);
    }

    private void ToggleOrSelectTool(AnnotationToolKind kind)
    {
        ClearSuppressedDoubleClickComplete();
        if (_engine.ActiveDraft is not null)
            _engine.CancelDraft();

        if (_activeTool == kind)
        {
            _activeTool = AnnotationToolKind.None;
            _state = OverlayState.Selected;
        }
        else
        {
            _activeTool = kind;
            _state = OverlayState.Drawing;
        }

        ResetHoverAnimation();
        _gesture = GestureMode.None;
        _hoveredAnchor = -1;
        _activeAnchor = -1;
        ResetShapeEditingState();
        UpdateToolbarStates();
        RebuildOptions();
        UpdateCursorForState();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private void BeginDraft(WpfPoint pos)
    {
        double x = Math.Clamp(pos.X / Math.Max(_scaleX, 0.0001), 0.0, _desktop.VirtualBounds.Width);
        double y = Math.Clamp(pos.Y / Math.Max(_scaleY, 0.0001), 0.0, _desktop.VirtualBounds.Height);
        WpfPoint pt = new(x, y);
        WpfColor color = CurrentColor;
        _lineConstrainActive = false;

        AnnotationItem? draft = _activeTool switch
        {
            AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Arrow => new ShapeAnnotation
            {
                ShapeKind = _activeTool,
                StartX = x,
                StartY = y,
                EndX = x,
                EndY = y,
                StrokeColor = color,
                StrokeThickness = CurrentStrokeThickness
            },
            AnnotationToolKind.Brush => CreateBrushDraft(pt, color),
            AnnotationToolKind.Mosaic => CreateMosaicDraft(pt, color),
            AnnotationToolKind.NumberMarker => CreateNumberMarkerDraft(pt, color),
            AnnotationToolKind.Highlighter => CreateHighlighterDraft(pt, color),
            _ => null
        };
        if (draft is null)
            return;

        _downDip = pos;
        _downPx = _cursorImgX;
        _downPy = _cursorImgY;
        _engine.ActiveDraft = draft;
        _gesture = GestureMode.DrawDraft;
        RootGrid.CaptureMouse();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    private BrushAnnotation CreateBrushDraft(WpfPoint pt, WpfColor color)
    {
        var brush = new BrushAnnotation
        {
            StrokeColor = color,
            StrokeThickness = CurrentStrokeThickness
        };
        brush.Points.Add(pt);
        return brush;
    }

    private MosaicAnnotation CreateMosaicDraft(WpfPoint pt, WpfColor color)
    {
        var mosaic = new MosaicAnnotation
        {
            StrokeColor = color,
            BlockSize = CurrentMosaicBlockSize,
            BrushRadius = CurrentMosaicRadius
        };
        mosaic.Points.Add(pt);
        return mosaic;
    }

    private NumberMarkerAnnotation CreateNumberMarkerDraft(WpfPoint pt, WpfColor color)
    {
        WpfPoint markerPoint = ClampPointToSelection(pt);
        return new NumberMarkerAnnotation
        {
            X = markerPoint.X,
            Y = markerPoint.Y,
            Number = _engine.GetNextMarkerNumber(),
            Radius = CurrentNumberMarkerRadius,
            StrokeColor = color,
            StrokeThickness = CurrentStrokeThickness
        };
    }

    private HighlighterAnnotation CreateHighlighterDraft(WpfPoint pt, WpfColor color)
    {
        var highlighter = new HighlighterAnnotation
        {
            StrokeColor = color,
            StrokeThickness = CurrentHighlighterThickness,
            Opacity = HighlighterOpacity
        };
        highlighter.Points.Add(pt);
        return highlighter;
    }

    private void UpdateDraftAt(WpfPoint pos)
    {
        AnnotationItem? draft = _engine.ActiveDraft;
        if (draft is null)
            return;
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        double x = ClampD(pos.X / Math.Max(_scaleX, 0.0001), 0.0, width);
        double y = ClampD(pos.Y / Math.Max(_scaleY, 0.0001), 0.0, height);
        WpfPoint raw = new(x, y);
        bool constrain = IsSnapModifierActive();
        bool changed = false;

        switch (draft)
        {
            case ShapeAnnotation shape:
                WpfPoint start = new(shape.StartX, shape.StartY);
                WpfPoint end = AnnotationGeometryPolicy.ApplyConstraint(shape.ShapeKind, start, raw, constrain);
                end = ClampPointToImage(end);
                if (shape.EndX != end.X || shape.EndY != end.Y)
                {
                    shape.EndX = end.X;
                    shape.EndY = end.Y;
                    changed = true;
                }
                break;

            case BrushAnnotation brush:
                UpdateLineDraft(brush.Points, AnnotationToolKind.Brush, raw, constrain, 0.35, ref changed);
                break;

            case HighlighterAnnotation highlighter:
                UpdateLineDraft(highlighter.Points, AnnotationToolKind.Highlighter, raw, constrain, 0.35, ref changed);
                break;

            case MosaicAnnotation mosaic:
                double step = Math.Max(1.5, mosaic.BrushRadius * 0.35);
                if (mosaic.Points.Count == 0 || Distance2D(mosaic.Points[^1], raw) >= step)
                {
                    mosaic.Points.Add(raw);
                    changed = true;
                }
                break;

            case NumberMarkerAnnotation marker:
                WpfPoint target = ClampPointToSelection(raw);
                if (marker.X != target.X || marker.Y != target.Y)
                {
                    marker.X = target.X;
                    marker.Y = target.Y;
                    changed = true;
                }
                break;
        }

        if (changed)
            _annotationLayer.InvalidateVisual();
    }

    private static bool IsSnapModifierActive() =>
        (ReadActiveModifiers() & (WpfModifierKeys.Shift | WpfModifierKeys.Alt)) != 0;

    private WpfPoint ClampPointToImage(WpfPoint p)
    {
        int width = _desktop.VirtualBounds.Width;
        int height = _desktop.VirtualBounds.Height;
        return new WpfPoint(ClampD(p.X, 0.0, width), ClampD(p.Y, 0.0, height));
    }

    private WpfPoint ClampPointToSelection(WpfPoint p)
    {
        WpfPoint clamped = ClampPointToImage(p);
        if (!_hasSelection)
            return clamped;
        return new WpfPoint(
            ClampD(clamped.X, _selection.Left, _selection.Right),
            ClampD(clamped.Y, _selection.Top, _selection.Bottom));
    }

    private void UpdateLineDraft(List<WpfPoint> points, AnnotationToolKind kind, WpfPoint rawEnd, bool constrain, double minStep, ref bool changed)
    {
        if (points.Count == 0)
        {
            points.Add(rawEnd);
            changed = true;
            return;
        }

        WpfPoint start = points[0];
        if (constrain)
        {
            WpfPoint end = AnnotationGeometryPolicy.ApplyConstraint(kind, start, rawEnd, true);
            end = ClampPointToImage(end);
            if (points.Count != 2 || points[1] != end)
            {
                points.Clear();
                points.Add(start);
                points.Add(end);
                changed = true;
            }
            _lineConstrainActive = true;
            return;
        }

        if (_lineConstrainActive)
        {
            points.Clear();
            points.Add(start);
            _lineConstrainActive = false;
            changed = true;
        }

        if (points.Count == 0 || Distance2D(points[^1], rawEnd) >= minStep)
        {
            points.Add(rawEnd);
            changed = true;
        }
    }

    private static double Distance2D(WpfPoint a, WpfPoint b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private void PerformUndo()
    {
        if (_gesture != GestureMode.None || !_hasSelection)
            return;
        if (_engine.Undo())
        {
            _annotationLayer.InvalidateVisual();
            UpdateToolbarStates();
            LayoutOverlays();
        }
    }

    private void PerformRedo()
    {
        if (_gesture != GestureMode.None || !_hasSelection)
            return;
        if (_engine.Redo())
        {
            _annotationLayer.InvalidateVisual();
            UpdateToolbarStates();
            LayoutOverlays();
        }
    }

    private void NudgeSelection(int dx, int dy)
    {
        if (!_hasSelection || _state != OverlayState.Selected || _gesture != GestureMode.None)
            return;
        PhysicalRect limits = IsPinEditMode
            ? _pinEditBounds!.Value
            : new PhysicalRect(0, 0, _desktop.VirtualBounds.Width, _desktop.VirtualBounds.Height);
        int nx = Math.Clamp(_selection.X + dx, limits.Left, Math.Max(limits.Left, limits.Right - _selection.Width));
        int ny = Math.Clamp(_selection.Y + dy, limits.Top, Math.Max(limits.Top, limits.Bottom - _selection.Height));
        int actualDx = nx - _selection.X;
        int actualDy = ny - _selection.Y;
        if (actualDx == 0 && actualDy == 0)
            return;
        _selection = new PhysicalRect(nx, ny, _selection.Width, _selection.Height);
        if (_activePolygonPoints is { Count: >= 3 } polygonPoints)
            SetTranslatedPolygonPoints(polygonPoints, polygonPoints, actualDx, actualDy);
        _chromeLayer.InvalidateVisual();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    // =====================================================================
    // 行内文字标注（新建 / 重编已有 / 拖拽移动 / 四角连续缩放）
    // =====================================================================

    private void SuppressDoubleClickCompleteAt(WpfPoint pos)
    {
        _suppressDoubleClickCompleteAfterTextCommit = true;
        _suppressDoubleClickCompletePoint = pos;
        _suppressDoubleClickCompleteUntilMs = Environment.TickCount64 + Math.Max(System.Windows.Forms.SystemInformation.DoubleClickTime, 200) + 150;
    }

    private bool TryConsumeSuppressedDoubleClickComplete(WpfPoint pos)
    {
        if (!_suppressDoubleClickCompleteAfterTextCommit)
            return false;
        if (Environment.TickCount64 > _suppressDoubleClickCompleteUntilMs
            || Math.Abs(pos.X - _suppressDoubleClickCompletePoint.X) > SuppressDoubleClickCompleteRadiusDip
            || Math.Abs(pos.Y - _suppressDoubleClickCompletePoint.Y) > SuppressDoubleClickCompleteRadiusDip)
        {
            ClearSuppressedDoubleClickComplete();
            return false;
        }
        return true;
    }

    private void ClearSuppressedDoubleClickComplete()
    {
        _suppressDoubleClickCompleteAfterTextCommit = false;
    }

    private bool IsPointInsideTextEditInteractionBounds(WpfPoint pos)
    {
        if (!_isEditingText || _scaleX <= 0 || _scaleY <= 0)
            return false;
        double left = _textEditImgX * _scaleX;
        double top = _textEditImgY * _scaleY;
        double width = double.IsFinite(TextEditFrame.Width) && TextEditFrame.Width > 0
            ? TextEditFrame.Width
            : (double.IsFinite(InlineTextBox.Width) ? InlineTextBox.Width : 0.0);
        double height = double.IsFinite(TextEditFrame.Height) && TextEditFrame.Height > 0
            ? TextEditFrame.Height
            : (double.IsFinite(InlineTextBox.Height) ? InlineTextBox.Height : 0.0);
        if (width <= 0 || height <= 0)
            return false;
        // 交互件并非全部落在外框矩形内：顶部移动手柄（Margin 0,-15,0,0、Height 12）、四边 4px 抓手、四角 8px 手柄各外探 4px。
        // 预留少量容差，覆盖 150% DPI 舍入与命中边界，避免拖动移动/缩放手柄被误判为「文本框外点击」而提交编辑。
        const double topExtent = 17.0;
        const double sideExtent = 5.0;
        return pos.X >= left - sideExtent && pos.X <= left + width + sideExtent
            && pos.Y >= top - topExtent && pos.Y <= top + height + sideExtent;
    }

    private void HookTextEditFrameInteractions()
    {
        TextEditMoveHandle.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.Move, e);
        TextEditGripLeft.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.Move, e);
        TextEditGripRight.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.Move, e);
        TextEditGripBottom.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.Move, e);
        TextEditCornerNW.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.ResizeNW, e);
        TextEditCornerNE.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.ResizeNE, e);
        TextEditCornerSW.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.ResizeSW, e);
        TextEditCornerSE.PreviewMouseLeftButtonDown += (_, e) => BeginTextEditDrag(TextEditDragMode.ResizeSE, e);
        TextEditFrame.MouseMove += OnTextEditFrameMouseMove;
        TextEditFrame.MouseLeftButtonUp += OnTextEditFrameMouseLeftButtonUp;
        TextEditFrame.LostMouseCapture += OnTextEditFrameLostMouseCapture;
    }

    private void BeginTextEditing(WpfPoint imagePoint)
    {
        ClearSuppressedDoubleClickComplete();
        _editingExistingTextId = null;
        _editingOriginalTextSnapshot = null;
        _hoveredTextId = null;
        _textColorOverride = null;
        if (_colorIndex < 0)
        {
            _colorIndex = DefaultColorIndex;
            UpdateOptionSelection();
        }
        _textEditDrag = TextEditDragMode.None;
        _textEditImgX = Math.Clamp(imagePoint.X, 0.0, _desktop.VirtualBounds.Width);
        _textEditImgY = Math.Clamp(imagePoint.Y, 0.0, _desktop.VirtualBounds.Height);
        _isEditingText = true;
        _engine.ActiveDraft = null;
        InlineTextBox.Text = string.Empty;
        InlineTextBox.Visibility = Visibility.Visible;
        UpdateInlineTextBoxLayout();
        LayoutOverlays();

        InlineTextBox.Focus();
        Keyboard.Focus(InlineTextBox);
        InlineTextBox.CaretIndex = 0;
        RootGrid.Cursor = WpfCursors.IBeam;

        // 等本次鼠标按下事件收尾后再确认一次输入焦点，避免焦点被随后的鼠标抬起流程夺走。
        ReassertInlineTextBoxFocus(moveCaretToEnd: true);
    }

    private void ReassertInlineTextBoxFocus(bool moveCaretToEnd)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closed || !_isEditingText)
                return;
            InlineTextBox.Focus();
            Keyboard.Focus(InlineTextBox);
            if (moveCaretToEnd)
                InlineTextBox.CaretIndex = InlineTextBox.Text?.Length ?? 0;
        }));
    }

    /// <summary>从已提交文字进入「切换文字工具 + 重编」：双击工具为 None 状态下的已有文字时调用。</summary>
    private void EnterTextToolAndEditExisting(TextAnnotation existing)
    {
        if (_closed || existing is null || _isEditingText)
            return;
        if (_engine.ActiveDraft is not null)
            _engine.CancelDraft();
        SyncTextStyleFromExisting(existing);
        ResetHoverAnimation();
        _activeTool = AnnotationToolKind.Text;
        _state = OverlayState.Drawing;
        _gesture = GestureMode.None;
        _hoveredAnchor = -1;
        _activeAnchor = -1;
        UpdateToolbarStates();
        RebuildOptions();
        UpdateCursorForState();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
        BeginTextEditingExisting(existing);
    }

    /// <summary>将已有文字的样式同步回字号/颜色控件状态（颜色只匹配 16 色色板，未知颜色保留当前选中色）。</summary>
    private void SyncTextStyleFromExisting(TextAnnotation existing)
    {
        _textFontSize = TextFontSizePolicy.Clamp(existing.FontSize);
        WpfColor color = existing.StrokeColor;
        for (int i = 0; i < PaletteColors.Length; i++)
        {
            WpfColor candidate = PaletteColors[i];
            if (candidate.R == color.R && candidate.G == color.G && candidate.B == color.B)
            {
                _colorIndex = i;
                _textColorOverride = null;
                return;
            }
        }
        // 既有颜色不在 16 色色板内：保留原色直至本次编辑结束，避免重开提交时被静默改色。
        _colorIndex = -1;
        _textColorOverride = color;
    }

    /// <summary>
    /// 重新打开已提交文字：保留原 Id 与快照，精确反算 _textEditImgX/Y（扣除 GlyphOffset，保证重开后零像素位移），
    /// 填充 InlineTextBox 并显示编辑外框；提交时走 UpdateItem/RemoveItem，支持 Ctrl+Z 撤销。
    /// </summary>
    private void BeginTextEditingExisting(TextAnnotation existing)
    {
        if (_closed || existing is null || _isEditingText)
            return;
        if (!_hasSelection || _scaleX <= 0 || _scaleY <= 0)
            return;
        ClearSuppressedDoubleClickComplete();
        SyncTextStyleFromExisting(existing);
        SetFontSizePopupOpen(false);
        _editingExistingTextId = existing.Id;
        _editingOriginalTextSnapshot = existing.Clone();
        _hoveredTextId = null;
        _textEditDrag = TextEditDragMode.None;
        _textEditImgX = existing.X - InlineTextGlyphOffsetX / Math.Max(_scaleX, 0.0001);
        _textEditImgY = existing.Y - InlineTextGlyphOffsetY / Math.Max(_scaleY, 0.0001);
        _isEditingText = true;
        _engine.ActiveDraft = null;
        InlineTextBox.Text = existing.Text ?? string.Empty;
        InlineTextBox.Visibility = Visibility.Visible;
        UpdateOptionSelection();
        UpdateInlineTextBoxLayout();
        LayoutOverlays();
        InlineTextBox.Focus();
        Keyboard.Focus(InlineTextBox);
        InlineTextBox.CaretIndex = InlineTextBox.Text.Length;
        RootGrid.Cursor = WpfCursors.IBeam;
        _annotationLayer.InvalidateVisual();
        ReassertInlineTextBoxFocus(moveCaretToEnd: true);
    }

    private void OnInlineTextBoxTextChanged(object sender, WpfTextChangedEventArgs e)
    {
        if (_isEditingText)
            UpdateInlineTextBoxLayout();
    }

    /// <summary>按当前文本与字号测量 InlineTextBox 的 DIP 宽高（与旧实现公式逐项一致，保证对齐不漂移）。</summary>
    private (double Width, double Height) MeasureInlineTextBox(string text, double fontSizeDip)
    {
        string normalized = text ?? string.Empty;
        string[] lines = normalized.Split('\n');
        var family = new WpfFontFamily(DefaultTextFontFamily);
        var typeface = new Typeface(family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        double pixelsPerDip = 1.0;
        try
        {
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            if (dpi > 0 && double.IsFinite(dpi))
                pixelsPerDip = dpi;
        }
        catch (InvalidOperationException)
        {
            // 脱离视觉树时回退 1.0。
        }

        double maxLineWidth = 0;
        foreach (string line in lines)
        {
            string sample = line.Length == 0 ? " " : line;
            var formatted = new FormattedText(
                sample,
                CultureInfo.CurrentUICulture,
                WpfFlowDirection.LeftToRight,
                typeface,
                fontSizeDip,
                WpfBrushes.White,
                pixelsPerDip);
            if (formatted.WidthIncludingTrailingWhitespace > maxLineWidth)
                maxLineWidth = formatted.WidthIncludingTrailingWhitespace;
        }

        // 边框 + 内边距占用的 DIP 计入宽高；文字原点位于 (InsetX, InsetY)，提交时在 CommitTextEditing 中补偿。
        double boxWidth = Math.Max(36.0, Math.Ceiling(maxLineWidth) + 10.0) + InlineTextInsetX * 2.0;
        double boxHeight = Math.Max(fontSizeDip * 1.65, lines.Length * fontSizeDip * 1.45 + 10.0) + InlineTextInsetY * 2.0;
        return (boxWidth, boxHeight);
    }

    private void UpdateInlineTextBoxLayout()
    {
        if (!_isEditingText)
            return;

        string text = InlineTextBox.Text ?? string.Empty;
        double fontSizeDip = Math.Max(8.0, CurrentFontSize * Math.Max(_scaleY, 0.01));
        var family = new WpfFontFamily(DefaultTextFontFamily);
        var foreground = new SolidColorBrush(CurrentColor);
        foreground.Freeze();

        InlineTextBox.FontFamily = family;
        InlineTextBox.FontSize = fontSizeDip;
        InlineTextBox.FontWeight = FontWeights.SemiBold;
        InlineTextBox.Foreground = foreground;
        InlineTextBox.CaretBrush = foreground;
        // 与 AnnotationRenderer 的 FormattedText 默认（Ideal）保持一致，保证编辑态与提交后字形宽度/位置一致。
        TextOptions.SetTextFormattingMode(InlineTextBox, TextFormattingMode.Ideal);

        (double boxWidth, double boxHeight) = MeasureInlineTextBox(text, fontSizeDip);
        InlineTextBox.Width = boxWidth;
        InlineTextBox.Height = boxHeight;
        double left = _textEditImgX * _scaleX;
        double top = _textEditImgY * _scaleY;
        SetCanvasPositionIfChanged(InlineTextBox, left, top);

        // 交互外框与 InlineTextBox 同步几何（同一个左上角与宽高）；外框本身在 OverlayCanvas 中位于 InlineTextBox 之上。
        TextEditFrame.Visibility = Visibility.Visible;
        TextEditFrame.Width = boxWidth;
        TextEditFrame.Height = boxHeight;
        SetCanvasPositionIfChanged(TextEditFrame, left, top);
    }

    private static void SetCanvasPositionIfChanged(FrameworkElement element, double x, double y)
    {
        if (Canvas.GetLeft(element) != x)
            Canvas.SetLeft(element, x);
        if (Canvas.GetTop(element) != y)
            Canvas.SetTop(element, y);
    }

    // ---- 拖拽移动 / 四角连续缩放 ----

    private static bool IsResizeDrag(TextEditDragMode mode) =>
        mode is TextEditDragMode.ResizeNW or TextEditDragMode.ResizeNE or TextEditDragMode.ResizeSW or TextEditDragMode.ResizeSE;

    private void BeginTextEditDrag(TextEditDragMode mode, WpfMouseButtonEventArgs e)
    {
        if (_closed || !_isEditingText || e.ChangedButton != MouseButton.Left)
            return;
        WpfPoint pos = ResolveEventPosition(e);
        if (!IsFinitePoint(pos))
            return;
        _textEditDrag = mode;
        _textEditDragStartDip = pos;
        _textEditDragStartImgX = _textEditImgX;
        _textEditDragStartImgY = _textEditImgY;
        _textEditDragStartFontSize = CurrentFontSize;
        _textEditDragStartBoxWidthDip = double.IsFinite(InlineTextBox.Width) && InlineTextBox.Width > 0 ? InlineTextBox.Width : 48.0;
        _textEditDragStartBoxHeightDip = double.IsFinite(InlineTextBox.Height) && InlineTextBox.Height > 0 ? InlineTextBox.Height : 48.0;
        _textEditDragStartCaret = InlineTextBox.CaretIndex;
        _textEditDragStartSelectionStart = InlineTextBox.SelectionStart;
        _textEditDragStartSelectionLength = InlineTextBox.SelectionLength;
        _cursorDip = pos;
        _pointerInside = IsPointInsideRoot(pos);
        _pointerOverChrome = false;
        TextEditFrame.CaptureMouse();
        UpdateCursorForState();
        LayoutTextEditSizeCapsule();
        e.Handled = true;
    }

    private void OnTextEditFrameMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (!_isEditingText || _textEditDrag == TextEditDragMode.None)
            return;
        WpfPoint pos = ResolveEventPosition(e);
        if (!IsFinitePoint(pos))
            return;
        _cursorDip = pos;
        _pointerInside = IsPointInsideRoot(pos);
        UpdateCursorPixelFromDip(pos);
        double dxDip = pos.X - _textEditDragStartDip.X;
        double dyDip = pos.Y - _textEditDragStartDip.Y;
        double sx = Math.Max(_scaleX, 0.0001);
        double sy = Math.Max(_scaleY, 0.0001);

        if (_textEditDrag == TextEditDragMode.Move)
        {
            double nx = _textEditDragStartImgX + dxDip / sx;
            double ny = _textEditDragStartImgY + dyDip / sy;
            ClampTextEditOriginWithinSelection(ref nx, ref ny, _textEditDragStartBoxWidthDip, _textEditDragStartBoxHeightDip, sx, sy);
            _textEditImgX = nx;
            _textEditImgY = ny;
            UpdateInlineTextBoxLayout();
            e.Handled = true;
            return;
        }

        bool topSide = _textEditDrag is TextEditDragMode.ResizeNW or TextEditDragMode.ResizeNE;
        bool leftSide = _textEditDrag is TextEditDragMode.ResizeNW or TextEditDragMode.ResizeSW;
        // SE/SW：向下拖（dy>0）增大；NE/NW：向上拖（dy<0）增大。统一换成「向外为正」的缩放增量。
        double deltaForScale = topSide ? -dyDip : dyDip;
        double newFontSize = TextFontSizePolicy.ScaleFontSizeFromDrag(
            _textEditDragStartFontSize,
            _textEditDragStartBoxHeightDip,
            deltaForScale);
        _textFontSize = TextFontSizePolicy.Clamp(newFontSize);
        double fontDip = Math.Max(8.0, _textFontSize * Math.Max(_scaleY, 0.01));
        (double newWidth, double newHeight) = MeasureInlineTextBox(InlineTextBox.Text ?? string.Empty, fontDip);

        // 稳定锚定对角：SE 固定左上角；SW 固定右上角（左侧随宽度增量外移）；NE 固定左下角（顶部随高度增量上移）；NW 固定右下角。
        double originX = _textEditDragStartImgX;
        double originY = _textEditDragStartImgY;
        if (leftSide)
            originX -= (newWidth - _textEditDragStartBoxWidthDip) / sx;
        if (topSide)
            originY -= (newHeight - _textEditDragStartBoxHeightDip) / sy;
        // 仅钳制在选区左上边界之内，避免向外放大时反向拖动锚点导致抖动；允许文字框朝右下越出选区（渲染层按选区裁切）。
        originX = Math.Max(originX, _selection.X);
        originY = Math.Max(originY, _selection.Y);
        _textEditImgX = originX;
        _textEditImgY = originY;

        UpdateOptionSelection();
        UpdateInlineTextBoxLayout();
        LayoutTextEditSizeCapsule();
        e.Handled = true;
    }

    private void OnTextEditFrameMouseLeftButtonUp(object sender, WpfMouseButtonEventArgs e)
    {
        if (_textEditDrag == TextEditDragMode.None)
            return;
        EndTextEditDrag(restoreFocus: true);
        e.Handled = true;
    }

    private void OnTextEditFrameLostMouseCapture(object sender, WpfMouseEventArgs e)
    {
        if (_textEditDrag == TextEditDragMode.None)
            return;
        EndTextEditDrag(restoreFocus: _isEditingText && !_closed);
    }

    private void EndTextEditDrag(bool restoreFocus)
    {
        _textEditDrag = TextEditDragMode.None;
        ReleaseTextEditPointerCaptureSafe();
        TextEditSizeCapsule.Visibility = Visibility.Collapsed;
        if (_isEditingText)
        {
            UpdateCursorForState();
            if (restoreFocus)
                RestoreInlineTextFocusAfterDrag();
        }
        LayoutTextEditSizeCapsule();
    }

    /// <summary>拖拽松手后恢复 InlineTextBox 焦点与拖拽前的光标/选区（延迟到鼠标抬起事件收尾后再次确认）。</summary>
    private void RestoreInlineTextFocusAfterDrag()
    {
        if (!_isEditingText)
            return;
        int caret = _textEditDragStartCaret;
        int selectionStart = _textEditDragStartSelectionStart;
        int selectionLength = _textEditDragStartSelectionLength;
        ApplyInlineTextFocusAndSelection(caret, selectionStart, selectionLength);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!CanRestoreInlineTextFocusFromDrag())
                return;
            ApplyInlineTextFocusAndSelection(caret, selectionStart, selectionLength);
            // 窗口激活/输入法/150% DPI 下，输入优先级之后焦点可能再次被 RootGrid 回收；
            // 下一空闲轮次只在焦点仍属于窗口自身或文字外框、且未切到字号输入框等其它控件时再兜底一次。
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(() =>
            {
                if (!CanRestoreInlineTextFocusFromDrag() || ReferenceEquals(Keyboard.FocusedElement, InlineTextBox))
                    return;
                ApplyInlineTextFocusAndSelection(caret, selectionStart, selectionLength);
            }));
        }));
    }

    private bool CanRestoreInlineTextFocusFromDrag()
    {
        if (_closed || !_isEditingText || _textEditDrag != TextEditDragMode.None)
            return false;
        DependencyObject? focused = Keyboard.FocusedElement as DependencyObject;
        if (focused is null || ReferenceEquals(focused, this) || ReferenceEquals(focused, InlineTextBox))
            return true;
        if (IsDescendantOf(focused, TextEditFrame))
            return true;
        // 焦点已切到字号输入框、工具按钮等其它控件时不抢焦点。
        return focused is not System.Windows.Controls.Control;
    }

    private void ApplyInlineTextFocusAndSelection(int caret, int selectionStart, int selectionLength)
    {
        InlineTextBox.Focus();
        Keyboard.Focus(InlineTextBox);
        int length = InlineTextBox.Text?.Length ?? 0;
        if (selectionLength > 0)
        {
            int start = Math.Clamp(selectionStart, 0, length);
            int len = Math.Clamp(selectionLength, 0, length - start);
            if (len > 0)
            {
                InlineTextBox.Select(start, len);
                return;
            }
        }
        InlineTextBox.CaretIndex = Math.Clamp(caret, 0, length);
    }

    /// <summary>移动时把整个文字框夹紧在当前选区内（图像像素坐标系）。</summary>
    private void ClampTextEditOriginWithinSelection(ref double imgX, ref double imgY, double boxWidthDip, double boxHeightDip, double sx, double sy)
    {
        double boxW = boxWidthDip / sx;
        double boxH = boxHeightDip / sy;
        double minX = _selection.X;
        double minY = _selection.Y;
        double maxX = Math.Max(minX, _selection.Right - boxW);
        double maxY = Math.Max(minY, _selection.Bottom - boxH);
        imgX = Math.Clamp(imgX, minX, maxX);
        imgY = Math.Clamp(imgY, minY, maxY);
    }

    /// <summary>缩放拖拽期间的深色字号胶囊（如 42 px），贴靠当前拖拽角并夹紧在当前显示器可见区。</summary>
    private void LayoutTextEditSizeCapsule()
    {
        if (!_isEditingText || !IsResizeDrag(_textEditDrag))
        {
            TextEditSizeCapsule.Visibility = Visibility.Collapsed;
            return;
        }
        string label = FormatFontSize(CurrentFontSize) + " px";
        if (!string.Equals(TextEditSizeCapsuleText.Text, label, StringComparison.Ordinal))
            TextEditSizeCapsuleText.Text = label;
        TextEditSizeCapsule.Visibility = Visibility.Visible;
        TextEditSizeCapsule.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
        WpfSize cap = TextEditSizeCapsule.DesiredSize;
        double left = _textEditImgX * _scaleX;
        double top = _textEditImgY * _scaleY;
        double width = double.IsFinite(InlineTextBox.Width) && InlineTextBox.Width > 0 ? InlineTextBox.Width : 48.0;
        double height = double.IsFinite(InlineTextBox.Height) && InlineTextBox.Height > 0 ? InlineTextBox.Height : 48.0;
        bool rightSide = _textEditDrag is TextEditDragMode.ResizeNE or TextEditDragMode.ResizeSE;
        bool bottomSide = _textEditDrag is TextEditDragMode.ResizeSW or TextEditDragMode.ResizeSE;
        double cornerX = rightSide ? left + width : left;
        double cornerY = bottomSide ? top + height : top;
        double x = rightSide ? cornerX + 12.0 : cornerX - cap.Width - 12.0;
        double y = bottomSide ? cornerY + 12.0 : cornerY - cap.Height - 12.0;
        WpfRect monitor = GetSelectionMonitorDipRect();
        double maxX = Math.Max(monitor.Left + 4.0, monitor.Right - cap.Width - 4.0);
        double maxY = Math.Max(monitor.Top + 4.0, monitor.Bottom - cap.Height - 4.0);
        x = ClampD(x, monitor.Left + 4.0, maxX);
        y = ClampD(y, monitor.Top + 4.0, maxY);
        PlaceTransformed(_textEditSizeCapsuleTransform, x, y);
    }

    private void HideTextEditFrame()
    {
        _textEditDrag = TextEditDragMode.None;
        ReleaseTextEditPointerCaptureSafe();
        TextEditFrame.Visibility = Visibility.Collapsed;
        TextEditSizeCapsule.Visibility = Visibility.Collapsed;
    }

    private void ReleaseTextEditPointerCaptureSafe()
    {
        try
        {
            if (TextEditFrame.IsMouseCaptured)
                TextEditFrame.ReleaseMouseCapture();
        }
        catch (InvalidOperationException)
        {
            // 已脱离输入系统，无需处理。
        }
    }

    private void CommitTextEditing()
    {
        if (!_isEditingText)
            return;
        string text = InlineTextBox.Text ?? string.Empty;
        // 编辑态字形原点在 TextBox 左上角加上 边框+内边距+TextBoxView 内部左侧留白 的偏移；
        // 提交坐标加上同一偏移，保证与编辑态字形位置一致、零漂移。
        double commitX = _textEditImgX + InlineTextGlyphOffsetX / Math.Max(_scaleX, 0.0001);
        double commitY = _textEditImgY + InlineTextGlyphOffsetY / Math.Max(_scaleY, 0.0001);
        Guid? existingId = _editingExistingTextId;
        TextAnnotation? original = _editingOriginalTextSnapshot;
        _isEditingText = false;
        _editingExistingTextId = null;
        _editingOriginalTextSnapshot = null;
        SetFontSizePopupOpen(false);
        HideTextEditFrame();
        InlineTextBox.Visibility = Visibility.Collapsed;
        InlineTextBox.Text = string.Empty;

        if (existingId.HasValue)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                // 清空文字即删除（可 Ctrl+Z 撤销恢复）。
                _engine.RemoveItem(existingId.Value);
            }
            else
            {
                var updatedText = new TextAnnotation
                {
                    Id = existingId.Value,
                    X = commitX,
                    Y = commitY,
                    Text = text,
                    FontSize = CurrentFontSize,
                    FontFamily = string.IsNullOrWhiteSpace(original?.FontFamily) ? DefaultTextFontFamily : original!.FontFamily,
                    StrokeColor = CurrentColor,
                    StrokeThickness = original?.StrokeThickness ?? 3.0
                };
                // 原位替换保留 Id / z-order；无任何实际变化时跳过，避免向撤销栈压入空操作。
                if (original is null || HasTextAnnotationChanged(original, updatedText))
                    _engine.UpdateItem(existingId.Value, updatedText);
            }
        }
        else if (!string.IsNullOrWhiteSpace(text))
        {
            _engine.ActiveDraft = new TextAnnotation
            {
                X = commitX,
                Y = commitY,
                Text = text,
                FontSize = CurrentFontSize,
                FontFamily = DefaultTextFontFamily,
                StrokeColor = CurrentColor
            };
            _engine.CommitDraft();
        }
        else if (_engine.ActiveDraft is not null)
        {
            _engine.CancelDraft();
        }

        if (_textColorOverride.HasValue)
        {
            _textColorOverride = null;
            if (_colorIndex < 0)
                _colorIndex = DefaultColorIndex;
            UpdateOptionSelection();
        }

        _annotationLayer.InvalidateVisual();
        UpdateToolbarStates();
        RootGrid.Focus();
        Keyboard.Focus(RootGrid);
        UpdateCursorForState();
        LayoutOverlays();
    }

    private static bool HasTextAnnotationChanged(TextAnnotation original, TextAnnotation updated)
    {
        return !string.Equals(original.Text, updated.Text, StringComparison.Ordinal)
            || !string.Equals(original.FontFamily, updated.FontFamily, StringComparison.Ordinal)
            || Math.Abs(original.FontSize - updated.FontSize) > 1e-9
            || !original.StrokeColor.Equals(updated.StrokeColor)
            || Math.Abs(original.StrokeThickness - updated.StrokeThickness) > 1e-9
            || Math.Abs(original.X - updated.X) > 1e-9
            || Math.Abs(original.Y - updated.Y) > 1e-9;
    }

    private void CancelTextEditing()
    {
        if (!_isEditingText)
            return;
        _isEditingText = false;
        _editingExistingTextId = null;
        _editingOriginalTextSnapshot = null;
        if (_textColorOverride.HasValue)
        {
            _textColorOverride = null;
            if (_colorIndex < 0)
                _colorIndex = DefaultColorIndex;
            UpdateOptionSelection();
        }
        SetFontSizePopupOpen(false);
        HideTextEditFrame();
        InlineTextBox.Visibility = Visibility.Collapsed;
        InlineTextBox.Text = string.Empty;
        if (_engine.ActiveDraft is not null)
            _engine.CancelDraft();
        RootGrid.Focus();
        Keyboard.Focus(RootGrid);
        UpdateCursorForState();
        _annotationLayer.InvalidateVisual();
        LayoutOverlays();
    }

    // =====================================================================
    // 窗口级输入过滤：点击外部提交文字 / 右键闭环 / 快捷键
    // =====================================================================

    private void OnWindowPreviewMouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (_closed)
            return;
        WpfPoint pos = ResolveEventPosition(e);
        if (IsFinitePoint(pos))
        {
            _cursorDip = pos;
            _pointerInside = true;
            _pointerOverChrome = IsPointerOverChrome(pos);
            UpdateCursorPixelFromDip(pos);
        }

        DependencyObject? source = e.OriginalSource as DependencyObject;
        bool insideTextBox = IsDescendantOf(source, InlineTextBox);
        bool insideTextFrame = IsDescendantOf(source, TextEditFrame);
        bool insideOptions = IsDescendantOf(source, OptionsCard);
        bool insidePopup = IsDescendantOf(source, FontSizePopupCard);
        bool insideToolbar = IsDescendantOf(source, ToolbarCard);
        bool insideFontInput = IsDescendantOf(source, FontSizeInputBox);
        bool insideFontControls = (_fontSizeGroup is not null && IsDescendantOf(source, _fontSizeGroup))
                                  || (!_fontSizeGroupRect.IsEmpty && _fontSizeGroupRect.Contains(pos));
        bool insideShapeCapsule = IsDescendantOf(source, ShapeModeCapsule);

        if (insideShapeCapsule)
            return;

        // 点击字号输入框以外的位置：先提交尚未确认的合法字号，避免键入值被后续操作覆盖或丢失。
        if (_fontSizeInputReady && !insideFontInput && IsFontSizeInputFocused)
            CommitFontSizeInputText(apply: true, restoreInlineFocus: false);

        // 字号下拉面板：点击面板内交给列表项处理；点 +/- / 输入框 / 预设按钮时保留面板；点画布/工具栏/色板等其它区域时收起。
        if (_fontSizePopupOpen && !insidePopup && !insideFontControls)
            SetFontSizePopupOpen(false);

        if (!_isEditingText)
            return;

        // 文字编辑期间：点击文字框、交互外框（移动条 / 四边抓手 / 四角缩放手柄）、二级选项栏（字号输入 / 预设 / 颜色）
        // 或字号下拉面板内部，绝不提交 InlineTextBox。
        if (insideTextBox || insideTextFrame || insideOptions || insidePopup)
            return;

        // 几何兜底：150% DPI / 命中层级异常时 OriginalSource 可能落到外框之外，
        // 但指针实际正按在文字框、移动手柄或四角缩放手柄上，此时绝不提交编辑。
        if (!insideToolbar && !_pointerOverChrome &&
            (_textEditDrag != TextEditDragMode.None || IsPointInsideTextEditInteractionBounds(pos)))
            return;

        // 仅点击画布其他区域或主工具栏时才提交文字。
        bool canvasClick = !insideToolbar && IsInsideSelectionDip(pos) && !IsPointerOverChrome(pos);
        CommitTextEditing();
        // 编辑态点框外提交后，紧随的第二次点击（ClickCount>=2）不得误触发双击完成截图/贴图应用；
        // 记录提交点与时间窗，由根处理器消费；下一次普通单击、切换工具/形状模式或超时后自动失效。
        if (!insideToolbar)
            SuppressDoubleClickCompleteAt(pos);
        // 正在编辑 A 时点击另一处已有文字 B：提交 A 后立即打开 B 继续编辑（同一击不丢）。
        if (canvasClick && _state == OverlayState.Drawing && _activeTool == AnnotationToolKind.Text && !_isEditingText)
        {
            TextAnnotation? hit = HitTestTextAtDip(pos);
            if (hit is not null)
            {
                BeginTextEditingExisting(hit);
                e.Handled = true;
                return;
            }
        }
        if (!insideToolbar)
            e.Handled = true;
    }

    private void OnWindowPreviewMouseWheel(object sender, WpfMouseWheelEventArgs e)
    {
        if (_closed || e.Delta == 0)
            return;
        // 悬停矩形工具下滚轮切换捕捉层级：向上靠近整窗/显示器，向下下钻到更细子元素。
        if (!IsPinEditMode && !_hasSelection && _state == OverlayState.Hovering &&
            _shapeMode == SelectionShapeMode.Rectangle && _gesture == GestureMode.None &&
            !_pointerOverChrome && _hoverHierarchy.Count > 1)
        {
            StepHoverHierarchy(e.Delta > 0 ? 1 : -1, wrap: false);
            e.Handled = true;
            return;
        }
        if (!_isEditingText && _activeTool != AnnotationToolKind.Text)
            return;
        bool ctrl = (Keyboard.Modifiers & WpfModifierKeys.Control) == WpfModifierKeys.Control;
        if (!ctrl)
        {
            WpfPoint pos = e.GetPosition(OverlayCanvas);
            if (!IsPointerOverFontSizeControls(e.OriginalSource as DependencyObject, pos))
                return;
        }
        AdjustTextFontSize(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private bool IsPointerOverFontSizeControls(DependencyObject? source, WpfPoint pos)
    {
        if (_activeTool != AnnotationToolKind.Text)
            return false;
        if (_fontSizeGroup is not null && IsDescendantOf(source, _fontSizeGroup))
            return true;
        if (_fontSizePopupOpen && IsDescendantOf(source, FontSizePopupCard))
            return true;
        if (!_fontSizeGroupRect.IsEmpty && _fontSizeGroupRect.Contains(pos))
            return true;
        if (_fontSizePopupOpen && !_fontSizePopupRect.IsEmpty && _fontSizePopupRect.Contains(pos))
            return true;
        return false;
    }

    private void OnWindowPreviewRightButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (_closed)
            return;
        WpfPoint pos = ResolveEventPosition(e);
        if (IsFinitePoint(pos))
        {
            _cursorDip = pos;
            _pointerInside = IsPointInsideRoot(pos);
            _pointerOverChrome = IsPointerOverChrome(pos);
            UpdateCursorPixelFromDip(pos);
        }

        if (_fontSizePopupOpen)
            SetFontSizePopupOpen(false);

        if (_isEditingText)
        {
            // 右键点在文本框（或其视觉子树）内：放行 WPF TextBox 原生右键菜单（复制/粘贴/剪切），不取消编辑。
            DependencyObject? rightSource = e.OriginalSource as DependencyObject;
            if (IsDescendantOf(rightSource, InlineTextBox))
                return;
            // 文本框外右键：提交当前输入（仅 Esc 丢弃），并拦截事件避免继续冒泡触发取消选区/退出覆盖层。
            CommitTextEditing();
            e.Handled = true;
            return;
        }

        if (IsPointerOverChrome(pos))
        {
            e.Handled = true;
            return;
        }

        e.Handled = true;
        if (_gesture != GestureMode.None)
        {
            AbortGesture();
            return;
        }

        if (!IsPinEditMode && !_hasSelection && _state == OverlayState.Hovering &&
            _shapeMode == SelectionShapeMode.Polygon && _polygonDraftPoints.Count > 0)
        {
            if (_polygonDraftPoints.Count >= 3)
                TryClosePolygonDraft();
            else
                ClearPolygonDraftOnly();
            return;
        }

        // 选区内（非绘制/拖拽手势中）右键：弹出主题化标注与操作菜单，不改变当前选区、工具与标注。
        if (_hasSelection && IsInsideActiveSelectionDip(pos) && (_state == OverlayState.Selected || _state == OverlayState.Drawing))
        {
            OpenSelectionContextMenu(pos);
            return;
        }

        CloseSelectionContextMenu();

        // 贴图二次编辑：无激活工具时右键直接取消编辑（退出覆盖层），绝不退回 Hovering 丢失贴图上下文。
        if (IsPinEditMode && _activeTool == AnnotationToolKind.None)
        {
            ExitCancelled();
            return;
        }

        switch (_state)
        {
            case OverlayState.Hovering:
                ExitCancelled();
                break;
            case OverlayState.Selected:
            case OverlayState.Selecting:
                if (IsPinEditMode)
                    ExitCancelled();
                else
                    ClearToHovering(clearAnnotations: true);
                break;
            case OverlayState.Drawing:
                DeactivateTool();
                break;
        }
    }

    // =====================================================================
    // 选区右键菜单 / 工具栏显隐
    // =====================================================================

    private void OpenSelectionContextMenu(WpfPoint pos)
    {
        CloseSelectionContextMenu();

        WpfContextMenu menu = BuildSelectionContextMenu();
        menu.PlacementTarget = RootGrid;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.RelativePoint;

        const double estimatedWidth = 264.0;
        const double estimatedHeight = 500.0;
        double rootWidth = Math.Max(0.0, RootGrid.ActualWidth);
        double rootHeight = Math.Max(0.0, RootGrid.ActualHeight);
        menu.HorizontalOffset = ClampD(pos.X, 4.0, Math.Max(4.0, rootWidth - estimatedWidth - 4.0));
        menu.VerticalOffset = ClampD(pos.Y, 4.0, Math.Max(4.0, rootHeight - estimatedHeight - 4.0));

        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_selectionContextMenu, menu))
            {
                _selectionContextMenu = null;
                if (ReferenceEquals(RootGrid.ContextMenu, menu))
                    RootGrid.ContextMenu = null;
            }
        };
        menu.Opened += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || !menu.IsOpen)
                return;
            double menuWidth = menu.ActualWidth > 0 ? menu.ActualWidth : estimatedWidth;
            double menuHeight = menu.ActualHeight > 0 ? menu.ActualHeight : estimatedHeight;
            menu.HorizontalOffset = ClampD(pos.X, 4.0, Math.Max(4.0, RootGrid.ActualWidth - menuWidth - 4.0));
            menu.VerticalOffset = ClampD(pos.Y, 4.0, Math.Max(4.0, RootGrid.ActualHeight - menuHeight - 4.0));
        }));

        RootGrid.ContextMenu = menu;
        _selectionContextMenu = menu;
        menu.IsOpen = true;
    }

    private void CloseSelectionContextMenu()
    {
        WpfContextMenu? menu = _selectionContextMenu;
        if (menu is null)
            return;
        _selectionContextMenu = null;
        if (ReferenceEquals(RootGrid.ContextMenu, menu))
            RootGrid.ContextMenu = null;
        if (menu.IsOpen)
            menu.IsOpen = false;
    }

    private WpfContextMenu BuildSelectionContextMenu()
    {
        var menu = new WpfContextMenu
        {
            Style = (Style)FindResource("ThemedContextMenuStyle")
        };

        (AnnotationToolKind Kind, string Label, string Shortcut)[] tools =
        {
            (AnnotationToolKind.Rectangle, "矩形", "1"),
            (AnnotationToolKind.Ellipse, "椭圆", "2"),
            (AnnotationToolKind.Arrow, "箭头", "3"),
            (AnnotationToolKind.Brush, "画笔", "4"),
            (AnnotationToolKind.Mosaic, "马赛克", "5"),
            (AnnotationToolKind.Text, "文字", "6"),
            (AnnotationToolKind.NumberMarker, "序号笔", "7"),
            (AnnotationToolKind.Highlighter, "荧光笔", "8")
        };
        foreach ((AnnotationToolKind kind, string label, string shortcut) in tools)
        {
            bool selected = _state == OverlayState.Drawing && _activeTool == kind;
            AnnotationToolKind targetKind = kind;
            menu.Items.Add(CreateContextMenuItem(label, shortcut, selected, true, () => SelectToolFromMenu(targetKind)));
        }

        menu.Items.Add(CreateContextMenuSeparator());

        menu.Items.Add(CreateContextMenuItem("撤销", "Ctrl+Z", false, _engine.CanUndo, () => PerformUndo()));
        menu.Items.Add(CreateContextMenuItem("重做", "Ctrl+Y", false, _engine.CanRedo, () => PerformRedo()));
        menu.Items.Add(CreateContextMenuItem("识别文字", "O", false, CanCommitFinal(), () =>
        {
            if (CanCommitFinal())
                RequestOcr();
        }));
        if (!IsPinEditMode)
        {
            menu.Items.Add(CreateContextMenuItem("滚动长截图", "L", false, CanCommitFinal(), () =>
            {
                if (!IsPinEditMode && CanCommitFinal())
                    RequestScrollCapture();
            }));
        }
        menu.Items.Add(CreateContextMenuItem("钉在桌面", "T", false, !IsPinEditMode && CanCommitFinal(), () =>
        {
            if (!IsPinEditMode && CanCommitFinal())
                FinishPin();
        }));
        menu.Items.Add(CreateContextMenuItem("保存", "Ctrl+S", false, CanCommitFinal(), () =>
        {
            if (CanCommitFinal())
                SaveWithDialog();
        }));
        menu.Items.Add(CreateContextMenuItem(IsPinEditMode ? "更新" : "完成", "Enter", false, CanCommitFinal(), () =>
        {
            if (!CanCommitFinal())
                return;
            if (IsPinEditMode)
                FinishPinEditApply();
            else
                FinishCopy();
        }));

        menu.Items.Add(CreateContextMenuSeparator());

        menu.Items.Add(CreateContextMenuItem(IsToolbarHidden ? "显示工具栏" : "隐藏工具栏", "H", false, true, ToggleToolbarVisibility));
        menu.Items.Add(CreateContextMenuItem("重新选择区域", "", false, !IsPinEditMode, ResetSelectionFromMenu));
        menu.Items.Add(CreateContextMenuItem("退出截图", "Esc", false, true, ExitCancelled));

        return menu;
    }

    private WpfMenuItem CreateContextMenuItem(string header, string shortcut, bool selected, bool enabled, Action onClick)
    {
        var item = new WpfMenuItem
        {
            Style = (Style)FindResource("ThemedMenuItemStyle"),
            Header = header,
            InputGestureText = shortcut,
            IsEnabled = enabled
        };
        if (selected)
            item.Icon = CreateContextMenuCheckIcon();
        System.Windows.Automation.AutomationProperties.SetName(item, header);
        item.Click += (_, _) =>
        {
            CloseSelectionContextMenu();
            onClick();
        };
        return item;
    }

    private static TextBlock CreateContextMenuCheckIcon()
    {
        var check = new TextBlock
        {
            Text = "✓",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = WpfHorizontalAlignment.Left,
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        check.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        return check;
    }

    private WpfSeparator CreateContextMenuSeparator() => new()
    {
        Style = (Style)FindResource("ThemedMenuSeparatorStyle")
    };

    private void SelectToolFromMenu(AnnotationToolKind kind)
    {
        if (_closed)
            return;
        if (_isEditingText)
            CommitTextEditing();
        if (!_hasSelection || _gesture != GestureMode.None)
            return;
        if (_state != OverlayState.Selected && _state != OverlayState.Drawing)
            return;
        if (_activeTool == kind && _state == OverlayState.Drawing)
            return;
        ToggleOrSelectTool(kind);
    }

    private void ResetSelectionFromMenu()
    {
        if (_closed || IsPinEditMode)
            return;
        ClearToHovering(clearAnnotations: true);
    }

    internal void ToggleToolbarVisibility()
    {
        if (_closed)
            return;
        _isToolbarManuallyHidden = !_isToolbarManuallyHidden;
        if (_isToolbarManuallyHidden)
        {
            SetFontSizePopupOpen(false);
            CloseSelectionContextMenu();
        }
        LayoutOverlays();
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        int guard = 0;
        while (source is not null && guard++ < 512)
        {
            if (ReferenceEquals(source, ancestor))
                return true;
            if (source is Visual)
            {
                source = VisualTreeHelper.GetParent(source);
            }
            else if (source is FrameworkContentElement contentElement)
            {
                source = contentElement.Parent;
            }
            else
            {
                break;
            }
        }
        return false;
    }

    private void OnWindowPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (_closed)
            return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        WpfModifierKeys mods = Keyboard.Modifiers;
        bool ctrl = (mods & WpfModifierKeys.Control) == WpfModifierKeys.Control;
        bool shift = (mods & WpfModifierKeys.Shift) == WpfModifierKeys.Shift;
        bool alt = (mods & WpfModifierKeys.Alt) == WpfModifierKeys.Alt;

        // 字号输入框拥有键盘焦点时：只接管 Enter（提交并归还焦点）/ Esc（回退并归还焦点）/ Up-Down（±1px 微调）/
        // Ctrl+T 与 F3（贴图快捷键）；其余按键全部交给 TextBox 原生文本编辑（数字、退格、选区、复制粘贴等），防止快捷键误触。
        if (IsFontSizeInputFocused)
        {
            if (key == Key.Enter)
            {
                e.Handled = true;
                CommitFontSizeInputText(apply: true, restoreInlineFocus: false);
                SetFontSizePopupOpen(false);
                FocusEditorOrRootAfterFontSizeInput();
                return;
            }
            if (key == Key.Escape)
            {
                e.Handled = true;
                RestoreFontSizeInputDisplay();
                SetFontSizePopupOpen(false);
                FocusEditorOrRootAfterFontSizeInput();
                return;
            }
            if (key == Key.Up || key == Key.Down)
            {
                e.Handled = true;
                StepTextFontSizeBy(key == Key.Up ? 1.0 : -1.0);
                FontSizeInputBox.SelectAll();
                return;
            }
            if (!IsPinEditMode && ((ctrl && key == Key.T) || key == Key.F3))
            {
                e.Handled = true;
                CommitFontSizeInputText(apply: true, restoreInlineFocus: false);
                if (_isEditingText)
                    CommitTextEditing();
                if (CanCommitFinal())
                    FinishPin();
                return;
            }
            return;
        }

        if (_isEditingText)
        {
            // 文字编辑态（非 PinEditMode）：Ctrl+T 或 F3 先提交当前文字，再立即贴图；PinEditMode 下吞掉，不贴图。
            if ((ctrl && key == Key.T) || key == Key.F3)
            {
                e.Handled = true;
                if (IsPinEditMode)
                    return;
                CommitTextEditing();
                if (CanCommitFinal())
                    FinishPin();
                return;
            }
            if (ctrl && (key == Key.OemPlus || key == Key.Add))
            {
                e.Handled = true;
                AdjustTextFontSize(1);
                return;
            }
            if (ctrl && (key == Key.OemMinus || key == Key.Subtract))
            {
                e.Handled = true;
                AdjustTextFontSize(-1);
                return;
            }
            if (key == Key.Escape)
            {
                e.Handled = true;
                if (_fontSizePopupOpen)
                {
                    // 先收起字号面板，不取消正在编辑的文字。
                    SetFontSizePopupOpen(false);
                    return;
                }
                CancelTextEditing();
                return;
            }
            if (key == Key.Enter && ctrl)
            {
                e.Handled = true;
                CommitTextEditing();
                return;
            }
            if (key == Key.S && ctrl)
            {
                e.Handled = true;
                CommitTextEditing();
                if (CanCommitFinal())
                    SaveWithDialog();
                return;
            }
            // 其余按键全部交给行内 TextBox：Enter 换行、Ctrl+Z/Y 文本撤销、数字/T/C 正常输入。
            return;
        }

        // 悬停矩形工具下 Tab / Shift+Tab 循环切换捕捉层级（由细到粗或反向），仅在存在多级层级时接管。
        if (!IsPinEditMode && !_hasSelection && !ctrl && !alt &&
            _state == OverlayState.Hovering && _shapeMode == SelectionShapeMode.Rectangle &&
            _gesture == GestureMode.None && key == Key.Tab && _hoverHierarchy.Count > 1)
        {
            e.Handled = true;
            StepHoverHierarchy(shift ? -1 : 1, wrap: true);
            return;
        }

        // 多边形草稿态键盘：Esc 清空草稿重新落点；Enter 尝试闭合；Backspace / Ctrl+Z 回退上一顶点。
        if (!IsPinEditMode && !_hasSelection && _state == OverlayState.Hovering &&
            _shapeMode == SelectionShapeMode.Polygon && _polygonDraftPoints.Count > 0)
        {
            if (key == Key.Escape && !ctrl && !shift && !alt)
            {
                e.Handled = true;
                ClearPolygonDraftOnly();
                return;
            }
            if (key == Key.Enter && !ctrl && !shift && !alt)
            {
                e.Handled = true;
                if (_polygonDraftPoints.Count >= 3)
                    TryClosePolygonDraft();
                return;
            }
            if ((key == Key.Back && !ctrl && !shift && !alt) ||
                (ctrl && !shift && !alt && key == Key.Z))
            {
                e.Handled = true;
                RemoveLastPolygonDraftVertex();
                return;
            }
        }

        if (key == Key.Escape)
        {
            e.Handled = true;
            if (_fontSizePopupOpen)
            {
                SetFontSizePopupOpen(false);
                return;
            }
            if (_gesture == GestureMode.ShapeResize || _gesture == GestureMode.ShapeMove)
            {
                // 先取消本次图形拖拽（还原预览）并保持选中。
                CancelShapeDragGesture();
                return;
            }
            if (_selectedShapeId.HasValue)
            {
                // 先取消选中图形，再按一次 Esc 才退出截图。
                ClearSelectedShape();
                return;
            }
            ExitCancelled();
            return;
        }

        if (ctrl)
        {
            if (key == Key.Z)
            {
                e.Handled = true;
                if (shift)
                    PerformRedo();
                else
                    PerformUndo();
                return;
            }
            if (key == Key.Y)
            {
                e.Handled = true;
                PerformRedo();
                return;
            }
            if (key == Key.S)
            {
                e.Handled = true;
                if (CanCommitFinal())
                    SaveWithDialog();
                return;
            }
            if (_activeTool == AnnotationToolKind.Text && (key == Key.OemPlus || key == Key.Add))
            {
                e.Handled = true;
                AdjustTextFontSize(1);
                return;
            }
            if (_activeTool == AnnotationToolKind.Text && (key == Key.OemMinus || key == Key.Subtract))
            {
                e.Handled = true;
                AdjustTextFontSize(-1);
                return;
            }
            if (key == Key.T)
            {
                e.Handled = true;
                if (!IsPinEditMode && CanCommitFinal())
                    FinishPin();
                return;
            }
            if (key == Key.O && shift)
            {
                e.Handled = true;
                RequestOcr();
                return;
            }
            if (key == Key.C)
            {
                e.Handled = true;
                if (CanCommitFinal())
                    FinishCopy();
                return;
            }
            return;
        }
        if (alt)
            return;

        if ((key == Key.Delete || key == Key.Back) && !ctrl && !alt && _selectedShapeId.HasValue &&
            _gesture == GestureMode.None)
        {
            e.Handled = true;
            if (DeleteSelectedShape())
                return;
        }

        // 选中图形时方向键平移图形（1px，Shift 10px），不挪动整个截图选区。
        if (_selectedShapeId.HasValue && _gesture == GestureMode.None &&
            (key == Key.Left || key == Key.Right || key == Key.Up || key == Key.Down))
        {
            e.Handled = true;
            double step = shift ? 10.0 : 1.0;
            double dx = key == Key.Left ? -step : (key == Key.Right ? step : 0.0);
            double dy = key == Key.Up ? -step : (key == Key.Down ? step : 0.0);
            NudgeSelectedShape(dx, dy);
            return;
        }

        // 形状模式快捷键：仅普通截图、非文字输入、尚未确立选区的空闲草稿阶段响应，避免与标注工具键冲突。
        if (!IsPinEditMode && !_hasSelection && !ctrl && !alt && !shift && _state == OverlayState.Hovering &&
            (_gesture == GestureMode.None || _gesture == GestureMode.FreeformSelect))
        {
            if (key == Key.R || key == Key.P || key == Key.F)
            {
                e.Handled = true;
                SetShapeMode(key == Key.R
                    ? SelectionShapeMode.Rectangle
                    : (key == Key.P ? SelectionShapeMode.Polygon : SelectionShapeMode.Freeform));
                return;
            }
        }

        switch (key)
        {
            case Key.Enter:
                e.Handled = true;
                if (CanCommitFinal())
                {
                    if (IsPinEditMode)
                        FinishPinEditApply();
                    else
                        FinishCopy();
                }
                return;

            case Key.T:
            case Key.F3:
                e.Handled = true;
                if (!IsPinEditMode && CanCommitFinal())
                    FinishPin();
                return;

            case Key.O:
                if (shift)
                    return;
                e.Handled = true;
                RequestOcr();
                return;

            case Key.L:
                if (shift)
                    return;
                e.Handled = true;
                if (!IsPinEditMode && CanCommitFinal())
                    RequestScrollCapture();
                return;

            case Key.C:
                e.Handled = true;
                CopyCurrentColor();
                return;

            case Key.D1:
            case Key.NumPad1:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.Rectangle);
                return;

            case Key.D2:
            case Key.NumPad2:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.Ellipse);
                return;

            case Key.D3:
            case Key.NumPad3:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.Arrow);
                return;

            case Key.D4:
            case Key.NumPad4:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.Brush);
                return;

            case Key.D5:
            case Key.NumPad5:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.Mosaic);
                return;

            case Key.D6:
            case Key.NumPad6:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.Text);
                return;

            case Key.D7:
            case Key.NumPad7:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.NumberMarker);
                return;

            case Key.D8:
            case Key.NumPad8:
                e.Handled = true;
                if (HasSelectionForToolShortcut())
                    ToggleOrSelectTool(AnnotationToolKind.Highlighter);
                return;

            case Key.H:
                e.Handled = true;
                ToggleToolbarVisibility();
                return;
        }

        if (_state == OverlayState.Selected && _gesture == GestureMode.None)
        {
            switch (key)
            {
                case Key.Left:
                    e.Handled = true;
                    NudgeSelection(-1, 0);
                    break;
                case Key.Right:
                    e.Handled = true;
                    NudgeSelection(1, 0);
                    break;
                case Key.Up:
                    e.Handled = true;
                    NudgeSelection(0, -1);
                    break;
                case Key.Down:
                    e.Handled = true;
                    NudgeSelection(0, 1);
                    break;
            }
        }
    }

    private bool HasSelectionForToolShortcut() =>
        _hasSelection && (_state == OverlayState.Selected || _state == OverlayState.Drawing) && _gesture == GestureMode.None;

    private bool CanCommitFinal() =>
        _hasSelection && (_state == OverlayState.Selected || _state == OverlayState.Drawing) && _gesture == GestureMode.None;

    /// <summary>识别文字：先提交行内文字编辑，再以最终选区图（含标注；贴图二次编辑时含裁切/标注）请求 OCR。</summary>
    internal void RequestOcr()
    {
        if (_closed || _finalized)
            return;
        if (_isEditingText)
            CommitTextEditing();
        if (!CanCommitFinal())
            return;

        BitmapSource? finalImage;
        PhysicalRect virtualBounds;
        if (IsPinEditMode)
        {
            PinEditOutput? output = BuildPinEditOutput(out string? pinError);
            if (output is null)
            {
                ShowError("无法识别文字", pinError);
                return;
            }
            finalImage = output.Value.FinalImage;
            virtualBounds = output.Value.VirtualPhysicalBounds;
        }
        else
        {
            finalImage = BuildFinalImage(out string? error);
            if (finalImage is null)
            {
                ShowError("无法识别文字", error);
                return;
            }
            // 多边形选区的透明外部若直接送入 OCR，透明像素的 RGB 可能是黑色，导致识别率下降；先铺白底再识别。
            if (_activePolygonPoints is { Count: >= 3 })
                finalImage = PolygonSelectionPolicy.FlattenMaskOnOpaqueBackground(finalImage, WpfColor.FromRgb(0xFF, 0xFF, 0xFF));
            virtualBounds = _desktop.ImageToVirtualRect(_selection);
        }

        CompleteAndClose(new CaptureResult(CaptureResultAction.OcrRequested, finalImage, virtualBounds));
    }

    /// <summary>滚动长截图：仅普通截图（非贴图二次编辑）可用，传递当前选区的虚拟桌面物理坐标。</summary>
    internal void RequestScrollCapture()
    {
        if (_closed || _finalized || IsPinEditMode || !CanCommitFinal())
            return;
        PhysicalRect virtualBounds = _desktop.ImageToVirtualRect(_selection);
        CompleteAndClose(new CaptureResult(CaptureResultAction.ScrollCaptureRequested, null, virtualBounds));
    }

    private void CompleteFromDoubleClick()
    {
        if (!CanCommitFinal())
            return;
        if (IsPinEditMode)
            FinishPinEditApply();
        else
            FinishCopy();
    }

    // =====================================================================
    // 完成 / 复制 / 贴图 / 保存 / 取消
    // =====================================================================

    private BitmapSource? BuildFinalImage(out string? error)
    {
        error = null;
        if (!_hasSelection || _selection.Width <= 0 || _selection.Height <= 0)
        {
            error = "当前没有有效选区。";
            return null;
        }
        try
        {
            if (_engine.ActiveDraft is not null)
                _engine.CancelDraft();
            BitmapSource image = AnnotationRenderer.RenderFinalBitmap(_desktop, _selection, _engine.Items, _captureService, _activePolygonPoints);
            if (image is null)
            {
                error = "标注渲染器返回了空图像。";
                return null;
            }
            return image;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private void FinishCopy()
    {
        if (!CanCommitFinal())
            return;
        if (IsPinEditMode)
        {
            FinishPinEditCopy();
            return;
        }
        BitmapSource? final = BuildFinalImage(out string? error);
        if (final is null)
        {
            ShowError("无法完成截图", error);
            return;
        }

        bool copied;
        string? copyError = null;
        try
        {
            copied = _exportService.CopyToClipboard(final, out copyError);
        }
        catch (Exception ex)
        {
            copied = false;
            copyError = ex.Message;
        }
        if (!copied)
        {
            ShowError("复制到剪贴板失败", copyError ?? "剪贴板暂时不可用，请重试。");
            return;
        }

        CompleteAndClose(new CaptureResult(
            CaptureResultAction.Copied,
            final,
            _desktop.ImageToVirtualRect(_selection)));
    }

    private void FinishPin()
    {
        if (IsPinEditMode)
            return;
        if (!CanCommitFinal())
            return;
        BitmapSource? final = BuildFinalImage(out string? error);
        if (final is null)
        {
            ShowError("无法贴图", error);
            return;
        }

        // 贴图二次编辑所需的无损底图与本地标注：仅含已提交标注（ActiveDraft 已在 BuildFinalImage 中取消）。
        BitmapSource baseImage;
        IReadOnlyList<AnnotationItem> localAnnotations;
        try
        {
            baseImage = _captureService.CropImagePixels(_desktop, _selection);
            localAnnotations = _engine.SnapshotTranslated(-_selection.X, -_selection.Y);
        }
        catch (Exception ex)
        {
            ShowError("无法贴图", ex.Message);
            return;
        }

        CompleteAndClose(new CaptureResult(
            CaptureResultAction.Pinned,
            final,
            _desktop.ImageToVirtualRect(_selection),
            null,
            baseImage,
            localAnnotations));
    }

    // =====================================================================
    // 贴图无损二次编辑（PinEditMode）
    // =====================================================================

    private readonly record struct PinEditOutput(
        BitmapSource FinalImage,
        BitmapSource BaseImage,
        IReadOnlyList<AnnotationItem> LocalAnnotations,
        PhysicalRect VirtualPhysicalBounds);

    /// <summary>
    /// 为贴图无损二次编辑构造覆盖层：compositedDesktop 为合成的桌面画布，pinImageBoundsInDesktop 为贴图在其中的图像像素边界，
    /// cleanPinBaseImage 为不含标注的干净底图，existingLocalAnnotations 为相对贴图左上角的既有标注。
    /// </summary>
    public static CaptureOverlayWindow CreateForPinEdit(
        CapturedDesktop compositedDesktop,
        PhysicalRect pinImageBoundsInDesktop,
        BitmapSource cleanPinBaseImage,
        IReadOnlyList<AnnotationItem> existingLocalAnnotations,
        IScreenCaptureService captureService,
        IWindowDetectorService windowDetector,
        IImageExportService exportService,
        AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(compositedDesktop);
        ArgumentNullException.ThrowIfNull(cleanPinBaseImage);
        ArgumentNullException.ThrowIfNull(existingLocalAnnotations);
        if (pinImageBoundsInDesktop.Width <= 0 || pinImageBoundsInDesktop.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(pinImageBoundsInDesktop), "贴图在桌面中的边界宽高必须大于 0。");

        var window = new CaptureOverlayWindow(
            compositedDesktop,
            Array.Empty<WindowCandidate>(),
            captureService,
            windowDetector,
            exportService,
            settings,
            isPinEditMode: true);
        window.InitializePinEditMode(pinImageBoundsInDesktop, cleanPinBaseImage, existingLocalAnnotations);
        return window;
    }

    private void InitializePinEditMode(
        PhysicalRect pinImageBoundsInDesktop,
        BitmapSource cleanPinBaseImage,
        IReadOnlyList<AnnotationItem> existingLocalAnnotations)
    {
        DetachUIElementSession();
        ResetHoverAnimation();
        _pinEditBounds = pinImageBoundsInDesktop;
        _pinCleanBaseImage = cleanPinBaseImage;
        _selection = pinImageBoundsInDesktop;
        _hasSelection = true;
        _hasHoverPreview = false;
        _lastSnapValid = false;
        _state = OverlayState.Selected;
        _activeTool = AnnotationToolKind.None;
        _gesture = GestureMode.None;
        _hoveredAnchor = -1;
        _activeAnchor = -1;
        RootGrid.Cursor = WpfCursors.Arrow;

        // 贴图本地标注 -> 桌面图像坐标系（保留 Id / z-order；逐条建立撤销快照由引擎负责）。
        var translated = new List<AnnotationItem>(existingLocalAnnotations.Count);
        for (int i = 0; i < existingLocalAnnotations.Count; i++)
        {
            AnnotationItem? item = existingLocalAnnotations[i];
            if (item is null)
                continue;
            translated.Add(item.CreateTranslated(pinImageBoundsInDesktop.X, pinImageBoundsInDesktop.Y));
        }
        _engine.LoadInitialItems(translated);

        ConfigurePinEditToolbar();
        UpdateToolbarStates();
        RebuildOptions();
        LayoutOverlays();
        _annotationLayer.InvalidateVisual();
        _chromeLayer.InvalidateVisual();
    }

    /// <summary>
    /// 产出贴图二次编辑结果：按相对裁切矩形从干净底图裁出新 BaseImage（未裁切则复用原 cleanPinBaseImage），
    /// 标注快照平移到选区本地坐标，最终图由 RenderOnBaseBitmap 以 1:1 物理像素烘焙。
    /// </summary>
    private PinEditOutput? BuildPinEditOutput(out string? error)
    {
        error = null;
        if (!IsPinEditMode || _pinCleanBaseImage is null)
        {
            error = "当前不处于贴图编辑模式。";
            return null;
        }
        if (!_hasSelection || _selection.Width <= 0 || _selection.Height <= 0)
        {
            error = "当前没有有效选区。";
            return null;
        }
        try
        {
            if (_engine.ActiveDraft is not null)
                _engine.CancelDraft();

            PhysicalRect pin = _pinEditBounds!.Value;
            BitmapSource clean = _pinCleanBaseImage;
            int relX = _selection.X - pin.X;
            int relY = _selection.Y - pin.Y;
            int width = _selection.Width;
            int height = _selection.Height;
            bool uncropped = relX == 0 && relY == 0 && width == pin.Width && height == pin.Height;

            BitmapSource baseImage;
            if (uncropped)
            {
                baseImage = clean;
            }
            else
            {
                // 防御性夹紧到 cleanPinBaseImage 像素范围，杜绝 CroppedBitmap 越界异常。
                int cropX = Math.Clamp(relX, 0, Math.Max(0, clean.PixelWidth - 1));
                int cropY = Math.Clamp(relY, 0, Math.Max(0, clean.PixelHeight - 1));
                int cropW = Math.Min(width, clean.PixelWidth - cropX);
                int cropH = Math.Min(height, clean.PixelHeight - cropY);
                if (cropW <= 0 || cropH <= 0)
                {
                    error = "裁切区域超出贴图底图范围。";
                    return null;
                }
                var cropped = new CroppedBitmap(clean, new Int32Rect(cropX, cropY, cropW, cropH));
                var converted = new FormatConvertedBitmap(cropped, PixelFormats.Bgra32, null, 0.0);
                converted.Freeze();
                baseImage = converted;
            }

            IReadOnlyList<AnnotationItem> localAnnotations = _engine.SnapshotTranslated(-_selection.X, -_selection.Y);
            BitmapSource finalImage = AnnotationRenderer.RenderOnBaseBitmap(baseImage, localAnnotations);
            return new PinEditOutput(finalImage, baseImage, localAnnotations, _desktop.ImageToVirtualRect(_selection));
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>PinEditMode 完成（✓ / Enter）：更新贴图并带回新底图与本地标注。</summary>
    private void FinishPinEditApply()
    {
        if (!IsPinEditMode || !CanCommitFinal())
            return;
        PinEditOutput? output = BuildPinEditOutput(out string? error);
        if (output is null)
        {
            ShowError("无法更新贴图", error);
            return;
        }
        PinEditOutput value = output.Value;
        CompleteAndClose(new CaptureResult(
            CaptureResultAction.PinEditApplied,
            value.FinalImage,
            value.VirtualPhysicalBounds,
            null,
            value.BaseImage,
            value.LocalAnnotations));
    }

    /// <summary>PinEditMode 复制（Ctrl+C / 复制语义）：复制烘焙后的 finalImg 到剪贴板并带回底图与本地标注。</summary>
    private void FinishPinEditCopy()
    {
        if (!IsPinEditMode || !CanCommitFinal())
            return;
        PinEditOutput? output = BuildPinEditOutput(out string? error);
        if (output is null)
        {
            ShowError("无法复制截图", error);
            return;
        }
        PinEditOutput value = output.Value;
        bool copied;
        string? copyError = null;
        try
        {
            copied = _exportService.CopyToClipboard(value.FinalImage, out copyError);
        }
        catch (Exception ex)
        {
            copied = false;
            copyError = ex.Message;
        }
        if (!copied)
        {
            ShowError("复制到剪贴板失败", copyError ?? "剪贴板暂时不可用，请重试。");
            return;
        }
        CompleteAndClose(new CaptureResult(
            CaptureResultAction.Copied,
            value.FinalImage,
            value.VirtualPhysicalBounds,
            null,
            value.BaseImage,
            value.LocalAnnotations));
    }

    private void SaveWithDialog()
    {
        if (!CanCommitFinal())
            return;
        BitmapSource? final;
        BitmapSource? baseImage = null;
        IReadOnlyList<AnnotationItem>? localAnnotations = null;
        if (IsPinEditMode)
        {
            PinEditOutput? output = BuildPinEditOutput(out string? pinError);
            if (output is null)
            {
                ShowError("无法保存截图", pinError);
                return;
            }
            final = output.Value.FinalImage;
            baseImage = output.Value.BaseImage;
            localAnnotations = output.Value.LocalAnnotations;
        }
        else
        {
            final = BuildFinalImage(out string? error);
            if (final is null)
            {
                ShowError("无法保存截图", error);
                return;
            }
        }

        string directory = _settings.DefaultSaveDirectory ?? string.Empty;
        string recommendedPath;
        try
        {
            if (!string.IsNullOrWhiteSpace(directory))
                System.IO.Directory.CreateDirectory(directory);
            recommendedPath = _exportService.GenerateDefaultFilePath(directory, _settings.DefaultSaveFormat);
        }
        catch (Exception ex)
        {
            ShowError("无法准备保存目录", ex.Message);
            return;
        }

        string? suggestedName = IOPath.GetFileName(recommendedPath);
        if (string.IsNullOrWhiteSpace(suggestedName))
            suggestedName = "ZZsnap_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ExtensionForFormat(_settings.DefaultSaveFormat);
        string? dialogDirectory = IOPath.GetDirectoryName(recommendedPath);
        if (string.IsNullOrWhiteSpace(dialogDirectory))
            dialogDirectory = directory;

        SaveFileDialog dialog = CreateSaveDialog(suggestedName);
        try
        {
            if (!string.IsNullOrWhiteSpace(dialogDirectory) && System.IO.Directory.Exists(dialogDirectory))
                dialog.InitialDirectory = dialogDirectory;
            bool? accepted = dialog.ShowDialog(this);
            if (accepted != true)
            {
                RootGrid.Focus();
                Keyboard.Focus(RootGrid);
                return;
            }
        }
        catch (Exception ex)
        {
            ShowError("打开保存对话框失败", ex.Message);
            return;
        }

        string path = dialog.FileName;
        if (string.IsNullOrWhiteSpace(path))
            return;
        SaveImageFormat format = ResolveSaveFormat(path, _settings.DefaultSaveFormat);
        try
        {
            _exportService.SaveToFile(final, path, format);
        }
        catch (Exception ex)
        {
            ShowError("保存失败", ex.Message);
            return;
        }

        CompleteAndClose(new CaptureResult(
            CaptureResultAction.Saved,
            final,
            _desktop.ImageToVirtualRect(_selection),
            path,
            baseImage,
            localAnnotations));
    }

    private SaveFileDialog CreateSaveDialog(string suggestedName)
    {
        var dialog = new SaveFileDialog
        {
            Title = "保存截图",
            FileName = suggestedName,
            AddExtension = true,
            OverwritePrompt = true,
            CheckPathExists = true
        };
        switch (_settings.DefaultSaveFormat)
        {
            case SaveImageFormat.Jpeg:
                dialog.Filter = "JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg|PNG 图像 (*.png)|*.png|BMP 位图 (*.bmp)|*.bmp";
                dialog.DefaultExt = ".jpg";
                dialog.FilterIndex = 1;
                break;
            case SaveImageFormat.Bmp:
                dialog.Filter = "BMP 位图 (*.bmp)|*.bmp|PNG 图像 (*.png)|*.png|JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg";
                dialog.DefaultExt = ".bmp";
                dialog.FilterIndex = 1;
                break;
            default:
                dialog.Filter = "PNG 图像 (*.png)|*.png|JPEG 图像 (*.jpg;*.jpeg)|*.jpg;*.jpeg|BMP 位图 (*.bmp)|*.bmp";
                dialog.DefaultExt = ".png";
                dialog.FilterIndex = 1;
                break;
        }
        return dialog;
    }

    private static string ExtensionForFormat(SaveImageFormat format) => format switch
    {
        SaveImageFormat.Jpeg => ".jpg",
        SaveImageFormat.Bmp => ".bmp",
        _ => ".png"
    };

    private static SaveImageFormat ResolveSaveFormat(string path, SaveImageFormat fallback)
    {
        string extension = IOPath.GetExtension(path).ToLowerInvariant();
        return extension switch
        {
            ".png" => SaveImageFormat.Png,
            ".jpg" or ".jpeg" => SaveImageFormat.Jpeg,
            ".bmp" => SaveImageFormat.Bmp,
            _ => fallback
        };
    }

    private void ExitCancelled()
    {
        if (_finalized)
            return;
        _finalized = true;
        Result = new CaptureResult(CaptureResultAction.Cancelled, null, null);
        CloseOverlay();
    }

    private void CompleteAndClose(CaptureResult result)
    {
        if (_finalized)
            return;
        _finalized = true;
        Result = result;
        CloseOverlay();
    }

    private void CloseOverlay()
    {
        _flashTimer.Stop();
        _flashUntilUtcTicks = 0;
        _isEditingText = false;
        _editingExistingTextId = null;
        _editingOriginalTextSnapshot = null;
        _hoveredTextId = null;
        _fontSizeInputReady = false;
        _fontSizePopupOpen = false;
        FontSizePopupCard.Visibility = Visibility.Collapsed;
        _fontSizePopupRect = WpfRect.Empty;
        CloseSelectionContextMenu();
        InlineTextBox.Visibility = Visibility.Collapsed;
        HideTextEditFrame();
        _gesture = GestureMode.None;
        _lineConstrainActive = false;
        ClearPolygonAndLassoState();
        _shapeCapsuleRect = WpfRect.Empty;
        ShapeModeCapsule.Visibility = Visibility.Collapsed;
        ReleasePointerCaptureSafe();
        if (_engine.ActiveDraft is not null)
            _engine.CancelDraft();
        if (!_closed)
            Close();
    }

    private void ShowError(string title, string? detail)
    {
        string message = string.IsNullOrWhiteSpace(detail) ? title : title + "\n\n" + detail;
        WpfMessageBox.Show(this, message, "ZZsnap", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // =====================================================================
    // 放大镜 / 复制色值
    // =====================================================================

    private bool IsFlashActive => _flashUntilUtcTicks > DateTime.UtcNow.Ticks;

    private void CopyCurrentColor()
    {
        RgbColor rgb = _desktop.GetPixelColorAtImagePos(_cursorImgX, _cursorImgY);
        string text = _settings.ColorCopyFormat == ColorCopyFormat.Rgb ? rgb.ToRgbString() : rgb.ToHex();

        bool copied;
        string? error = null;
        try
        {
            copied = _exportService.CopyTextToClipboard(text, out error);
        }
        catch (Exception ex)
        {
            copied = false;
            error = ex.Message;
        }

        _flashUntilUtcTicks = DateTime.UtcNow.AddMilliseconds(copied ? 1400 : 1800).Ticks;
        MagnifierCopiedText.Text = copied ? "已复制" : "复制失败";
        MagnifierCopiedBadge.Background = copied ? FlashSuccessBrush : FlashErrorBrush;
        MagnifierCopiedBadge.Visibility = Visibility.Visible;
        _flashTimer.Stop();
        _flashTimer.Start();
        LayoutOverlays();
    }

    private void OnFlashTimerTick(object? sender, EventArgs e)
    {
        if (_closed)
            return;
        if (IsFlashActive)
            return;
        _flashTimer.Stop();
        _flashUntilUtcTicks = 0;
        MagnifierCopiedBadge.Visibility = Visibility.Collapsed;
        LayoutOverlays();
    }

    private bool ShouldShowMagnifier()
    {
        if (_closed || _isEditingText)
            return false;
        if (IsFlashActive)
            return true;
        if (_pointerOverChrome)
            return false;
        if (!_pointerInside && _gesture == GestureMode.None)
            return false;
        if (_state == OverlayState.Hovering || _state == OverlayState.Selecting)
            return true;
        if (_gesture == GestureMode.Resize)
            return true;
        return false;
    }

    private string GetMagnifierSizeText()
    {
        if (_state == OverlayState.Hovering)
            return _hasHoverPreview ? FormatSize(_hoverImageRect.Width, _hoverImageRect.Height) : "0 × 0";
        if (_hasSelection)
            return FormatSize(_selection.Width, _selection.Height);
        return "0 × 0";
    }

    private void UpdateMagnifierContent()
    {
        int cx = _cursorImgX;
        int cy = _cursorImgY;
        if (cx != _lastMagnifierCx || cy != _lastMagnifierCy)
        {
            _lastMagnifierCx = cx;
            _lastMagnifierCy = cy;
            CopyMagnifierPixelsUnsafe(cx, cy);

            RgbColor color = _desktop.GetPixelColorAtImagePos(cx, cy);
            if (!_hasLastMagnifierColor || color != _lastMagnifierColor)
            {
                _lastMagnifierColor = color;
                _hasLastMagnifierColor = true;
                // 复用同一把可写画刷（不冻结），只在颜色真正变化时原地改 Color。
                _magnifierSwatchBrush.Color = WpfColor.FromRgb(color.R, color.G, color.B);
                if (!ReferenceEquals(MagnifierSwatch.Background, _magnifierSwatchBrush))
                    MagnifierSwatch.Background = _magnifierSwatchBrush;
                MagnifierHexText.Text = color.ToHex();
                MagnifierRgbText.Text = color.ToRgbString();
            }
        }

        string coords = "(" + (_desktop.VirtualBounds.X + cx).ToString(CultureInfo.InvariantCulture) + ", " +
                        (_desktop.VirtualBounds.Y + cy).ToString(CultureInfo.InvariantCulture) + ")";
        if (!string.Equals(MagnifierCoordsText.Text, coords, StringComparison.Ordinal))
            MagnifierCoordsText.Text = coords;

        string size = GetMagnifierSizeText();
        if (!string.Equals(MagnifierSizeText.Text, size, StringComparison.Ordinal))
            MagnifierSizeText.Text = size;
    }

    /// <summary>
    /// 放大镜 11×11 像素直接从桌面 BGRA 缓冲 unsafe 写入 WriteableBitmap 后台缓冲：
    /// 零托管数组拷贝、零逐像素方法调用，仅在光标所在物理像素变化时触发。
    /// </summary>
    private unsafe void CopyMagnifierPixelsUnsafe(int cx, int cy)
    {
        byte[] src = _desktop.BgraPixels;
        int stride = _desktop.Stride;
        int srcWidth = _desktop.VirtualBounds.Width;
        int srcHeight = _desktop.VirtualBounds.Height;
        WriteableBitmap bmp = _magnifierBitmap;
        if (src.Length < 4 || stride <= 0 || srcWidth <= 0 || srcHeight <= 0)
            return;

        bmp.Lock();
        try
        {
            IntPtr backBuffer = bmp.BackBuffer;
            if (backBuffer == IntPtr.Zero)
                return;
            int backStride = bmp.BackBufferStride;
            byte* dstBase = (byte*)backBuffer;
            int half = MagnifierGrid / 2;
            int clampedCy = Math.Clamp(cy, 0, srcHeight - 1);
            for (int dy = 0; dy < MagnifierGrid; dy++)
            {
                int sy = Math.Clamp(clampedCy + dy - half, 0, srcHeight - 1);
                int srcRow = sy * stride;
                byte* dstRow = dstBase + dy * backStride;
                for (int dx = 0; dx < MagnifierGrid; dx++)
                {
                    int sx = Math.Clamp(cx + dx - half, 0, srcWidth - 1);
                    int idx = srcRow + sx * 4;
                    byte* d = dstRow + dx * 4;
                    if (idx >= 0 && idx + 3 < src.Length)
                    {
                        d[0] = src[idx];
                        d[1] = src[idx + 1];
                        d[2] = src[idx + 2];
                        d[3] = src[idx + 3];
                    }
                    else
                    {
                        d[0] = 0;
                        d[1] = 0;
                        d[2] = 0;
                        d[3] = 255;
                    }
                }
            }
            bmp.AddDirtyRect(new Int32Rect(0, 0, MagnifierGrid, MagnifierGrid));
        }
        finally
        {
            bmp.Unlock();
        }
    }

    private void LayoutMagnifier()
    {
        if (_closed)
            return;
        if (!ShouldShowMagnifier())
        {
            MagnifierCard.Visibility = Visibility.Collapsed;
            _magnifierRect = WpfRect.Empty;
            return;
        }

        UpdateMagnifierContent();
        MagnifierCard.Visibility = Visibility.Visible;
        MagnifierCard.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
        WpfSize card = MagnifierCard.DesiredSize;

        int vx = _desktop.VirtualBounds.X + _cursorImgX;
        int vy = _desktop.VirtualBounds.Y + _cursorImgY;
        WpfRect monitor = GetMonitorDipRectForVirtualPoint(vx, vy);

        const double margin = 8.0;
        const double offsetX = 18.0;
        const double offsetY = 20.0;
        double x = _cursorDip.X + offsetX;
        double y = _cursorDip.Y + offsetY;

        // 靠近屏幕右/下边自动翻转到左/上象限，再夹紧在当前显示器可见区。
        if (x + card.Width > monitor.Right - margin)
            x = _cursorDip.X - offsetX - card.Width;
        if (y + card.Height > monitor.Bottom - margin)
            y = _cursorDip.Y - offsetY - card.Height;
        x = ClampD(x, monitor.Left + margin, monitor.Right - card.Width - margin);
        y = ClampD(y, monitor.Top + margin, monitor.Bottom - card.Height - margin);

        PlaceTransformed(_magnifierTransform, x, y);
        _magnifierRect = new WpfRect(x, y, card.Width, card.Height);
    }

    // =====================================================================
    // 叠加卡片定位
    // =====================================================================

    private void LayoutOverlays()
    {
        if (!_layersReady || _closed)
            return;
        if (_scaleX <= 0 || _scaleY <= 0)
            RefreshScale();

        WpfRect selDip = _hasSelection ? ToDipRect(_selection) : WpfRect.Empty;
        bool gestureHidesToolbar = _gesture == GestureMode.Resize || _gesture == GestureMode.Move;
        bool showToolbar = !_isToolbarManuallyHidden && _hasSelection && (_state == OverlayState.Selected || _state == OverlayState.Drawing) && !gestureHidesToolbar;
        bool showOptions = false;
        _fontSizeGroupRect = WpfRect.Empty;

        WpfRect selectionMonitor = GetSelectionMonitorDipRect();

        if (showToolbar)
        {
            ToolbarCard.Visibility = Visibility.Visible;
            ToolbarCard.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
            WpfSize bar = ToolbarCard.DesiredSize;
            const double edge = 4.0;
            const double gap = 8.0;

            double bx = selDip.Right - bar.Width;
            bx = ClampD(bx, selectionMonitor.Left + edge, selectionMonitor.Right - bar.Width - edge);

            double belowY = selDip.Bottom + gap;
            double aboveY = selDip.Top - gap - bar.Height;
            double insideY = selDip.Bottom - bar.Height - gap;
            double by;
            bool barAbove;

            bool insideFallback = false;
            if (belowY + bar.Height <= selectionMonitor.Bottom - edge)
            {
                by = belowY;
                barAbove = false;
            }
            else if (aboveY >= selectionMonitor.Top + edge)
            {
                by = aboveY;
                barAbove = true;
            }
            else
            {
                // 下/上都放不下：浮于选区右下内侧，并与选区右缘留出 8 DIP 呼吸位。
                by = insideY;
                barAbove = false;
                insideFallback = true;
            }
            if (insideFallback)
                bx = ClampD(selDip.Right - bar.Width - gap, selectionMonitor.Left + edge, selectionMonitor.Right - bar.Width - edge);
            by = ClampD(by, selectionMonitor.Top + edge, selectionMonitor.Bottom - bar.Height - edge);

            PlaceTransformed(_toolbarTransform, bx, by);
            _toolbarRect = new WpfRect(bx, by, bar.Width, bar.Height);

            showOptions = (_activeTool != AnnotationToolKind.None ||
                           (_selectedShapeId.HasValue && _state == OverlayState.Selected)) &&
                          OptionsPanel.Children.Count > 0;
            if (showOptions)
            {
                bool optionsWasVisible = OptionsCard.Visibility == Visibility.Visible;
                OptionsCard.Visibility = Visibility.Visible;
                OptionsCard.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
                WpfSize opt = OptionsCard.DesiredSize;
                const double optGap = 6.0;

                double oy;
                if (!barAbove)
                {
                    double belowOpt = by + bar.Height + optGap;
                    double aboveOpt = by - optGap - opt.Height;
                    if (belowOpt + opt.Height <= selectionMonitor.Bottom - edge)
                        oy = belowOpt;
                    else if (aboveOpt >= selectionMonitor.Top + edge)
                        oy = aboveOpt;
                    else
                        oy = belowOpt;
                }
                else
                {
                    double aboveOpt = by - optGap - opt.Height;
                    double belowOpt = by + bar.Height + optGap;
                    if (aboveOpt >= selectionMonitor.Top + edge)
                        oy = aboveOpt;
                    else if (belowOpt + opt.Height <= selectionMonitor.Bottom - edge)
                        oy = belowOpt;
                    else
                        oy = aboveOpt;
                }
                oy = ClampD(oy, selectionMonitor.Top + edge, selectionMonitor.Bottom - opt.Height - edge);
                double ox = ClampD(bx, selectionMonitor.Left + edge, selectionMonitor.Right - opt.Width - edge);

                PlaceTransformed(_optionsTransform, ox, oy);
                _optionsRect = new WpfRect(ox, oy, opt.Width, opt.Height);
                // 仅在首次显示或尺寸变化时同步 Arrange，位置由 RenderTransform 承担，避免每帧鼠标移动重排。
                if (!optionsWasVisible || !_optionsArranged || _optionsArrangedSize != opt)
                {
                    OptionsCard.Arrange(new WpfRect(0, 0, opt.Width, opt.Height));
                    _optionsArrangedSize = opt;
                    _optionsArranged = true;
                }
                // 字号控件组的 ActualWidth / TransformToAncestor（含 RenderTransform）立即就绪，用于滚轮命中判定。
                _fontSizeGroupRect = ComputeFontSizeGroupRect();
            }
            else
            {
                OptionsCard.Visibility = Visibility.Collapsed;
                _optionsRect = WpfRect.Empty;
                _optionsArranged = false;
            }
        }
        else
        {
            ToolbarCard.Visibility = Visibility.Collapsed;
            OptionsCard.Visibility = Visibility.Collapsed;
            _toolbarRect = WpfRect.Empty;
            _optionsRect = WpfRect.Empty;
            _optionsArranged = false;
        }

        // 字号下拉面板：紧贴 OptionsCard 下方（放不下则翻到上方），并夹紧在当前显示器可见区，防出界。
        if (showOptions && _fontSizePopupOpen && _activeTool == AnnotationToolKind.Text)
        {
            const double popGap = 4.0;
            const double popEdge = 4.0;
            FontSizePopupCard.Visibility = Visibility.Visible;
            FontSizePopupCard.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
            WpfSize pop = FontSizePopupCard.DesiredSize;
            double anchorLeft = _fontSizeGroupRect.IsEmpty ? _optionsRect.Left + 7.0 : _fontSizeGroupRect.Left;
            double below = _optionsRect.Bottom + popGap;
            double above = _optionsRect.Top - popGap - pop.Height;
            double py;
            if (below + pop.Height <= selectionMonitor.Bottom - popEdge)
                py = below;
            else if (above >= selectionMonitor.Top + popEdge)
                py = above;
            else
                py = below;
            double maxPx = Math.Max(selectionMonitor.Left + popEdge, selectionMonitor.Right - pop.Width - popEdge);
            double maxPy = Math.Max(selectionMonitor.Top + popEdge, selectionMonitor.Bottom - pop.Height - popEdge);
            double px = ClampD(anchorLeft, selectionMonitor.Left + popEdge, maxPx);
            py = ClampD(py, selectionMonitor.Top + popEdge, maxPy);
            PlaceTransformed(_fontSizePopupTransform, px, py);
            _fontSizePopupRect = new WpfRect(px, py, pop.Width, pop.Height);
        }
        else
        {
            FontSizePopupCard.Visibility = Visibility.Collapsed;
            _fontSizePopupRect = WpfRect.Empty;
            if (_fontSizePopupOpen)
                _fontSizePopupOpen = false;
        }

        bool showCapsule = _hasSelection &&
                           (_state == OverlayState.Selecting || _state == OverlayState.Selected || _state == OverlayState.Drawing);
        if (showCapsule)
        {
            string caption = FormatSize(_selection.Width, _selection.Height);
            if (!string.Equals(SizeCapsuleText.Text, caption, StringComparison.Ordinal))
                SizeCapsuleText.Text = caption;
            SizeCapsule.Visibility = Visibility.Visible;
            SizeCapsule.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
            WpfSize capsule = SizeCapsule.DesiredSize;
            const double edge = 4.0;
            double cx = ClampD(selDip.Left, selectionMonitor.Left + edge, selectionMonitor.Right - capsule.Width - edge);
            double cy = selDip.Top - capsule.Height - 6.0;
            if (cy < selectionMonitor.Top + edge)
                cy = selDip.Top + 6.0;
            cy = ClampD(cy, selectionMonitor.Top + edge, selectionMonitor.Bottom - capsule.Height - edge);
            PlaceTransformed(_sizeCapsuleTransform, cx, cy);
        }
        else
        {
            SizeCapsule.Visibility = Visibility.Collapsed;
        }

        // 形状切换胶囊：仅普通截图、尚未确立选区的空闲/草稿阶段显示，居于当前显示器底部居中（距底 28 DIP），
        // 选区确立后立即收起，避免遮挡标注；重新选择区域（回到 Hovering）时自动恢复。
        bool showShapeModeCapsule = !IsPinEditMode && !_hasSelection && _state == OverlayState.Hovering;
        if (showShapeModeCapsule)
        {
            ShapeModeCapsule.Visibility = Visibility.Visible;
            ShapeModeCapsule.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
            WpfSize shapeCapsule = ShapeModeCapsule.DesiredSize;
            const double shapeEdge = 4.0;
            double sx = ClampD(
                selectionMonitor.Left + (selectionMonitor.Width - shapeCapsule.Width) * 0.5,
                selectionMonitor.Left + shapeEdge,
                selectionMonitor.Right - shapeCapsule.Width - shapeEdge);
            double sy = ClampD(
                selectionMonitor.Bottom - 28.0 - shapeCapsule.Height,
                selectionMonitor.Top + shapeEdge,
                selectionMonitor.Bottom - shapeCapsule.Height - shapeEdge);
            PlaceTransformed(_shapeModeCapsuleTransform, sx, sy);
            _shapeCapsuleRect = new WpfRect(sx, sy, shapeCapsule.Width, shapeCapsule.Height);
            UpdateShapeModeIndicator(animate: false);
        }
        else
        {
            ShapeModeCapsule.Visibility = Visibility.Collapsed;
            _shapeCapsuleRect = WpfRect.Empty;
            _shapeIndicatorReady = false;
            _shapeIndicatorTargetValid = false;
            ShapeModeActiveIndicator.Visibility = Visibility.Collapsed;
            ClearShapeModeButtonBackgrounds();
            StopShapeIndicatorAnimations();
        }

        // 卡片位置随选区/状态变化后，先刷新是否悬停在工具条上，再刷新文字悬停提示、字号胶囊与放大镜。
        _pointerOverChrome = IsPointerOverChrome(_cursorDip);
        UpdateHoveredText(_cursorDip);
        LayoutTextEditSizeCapsule();
        LayoutMagnifier();
    }

    /// <summary>
    /// 悬停文字检测：Selected / Drawing、非拖拽、非文本编辑、未悬停工具条，且当前工具为 Text 或 None 时，
    /// 以 6px 扩展命中已提交文字并记录 _hoveredTextId，供标注层绘制淡蓝色虚线框提示可点击/双击重编。
    /// </summary>
    private void UpdateHoveredText(WpfPoint pos)
    {
        Guid? next = null;
        if (_layersReady && !_closed && !_isEditingText && _gesture == GestureMode.None && _pointerInside && !_pointerOverChrome &&
            _hasSelection && (_state == OverlayState.Selected || _state == OverlayState.Drawing) &&
            (_activeTool == AnnotationToolKind.None || _activeTool == AnnotationToolKind.Text) &&
            _scaleX > 0 && _scaleY > 0 && IsInsideActiveSelectionDip(pos))
        {
            var imgPt = new WpfPoint(pos.X / _scaleX, pos.Y / _scaleY);
            TextAnnotation? hit = AnnotationRenderer.HitTestText(_engine.Items, imgPt, 6.0);
            next = hit?.Id;
        }
        if (_hoveredTextId != next)
        {
            _hoveredTextId = next;
            _annotationLayer.InvalidateVisual();
        }
    }

    private static void PlaceTransformed(TranslateTransform transform, double x, double y)
    {
        if (transform.X != x)
            transform.X = x;
        if (transform.Y != y)
            transform.Y = y;
    }

    private WpfRect ComputeFontSizeGroupRect()
    {
        if (_fontSizeGroup is null || _activeTool != AnnotationToolKind.Text)
            return WpfRect.Empty;
        try
        {
            if (_fontSizeGroup.ActualWidth <= 0 || _fontSizeGroup.ActualHeight <= 0)
                return WpfRect.Empty;
            GeneralTransform transform = _fontSizeGroup.TransformToAncestor(OverlayCanvas);
            return transform.TransformBounds(new WpfRect(0, 0, _fontSizeGroup.ActualWidth, _fontSizeGroup.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            return WpfRect.Empty;
        }
    }

    private WpfRect GetSelectionMonitorDipRect()
    {
        PhysicalRect vb = _desktop.VirtualBounds;
        if (_hasSelection && _selection.Width > 0 && _selection.Height > 0)
        {
            int vx = vb.X + _selection.X + _selection.Width / 2;
            int vy = vb.Y + _selection.Y + _selection.Height / 2;
            return GetMonitorDipRectForVirtualPoint(vx, vy);
        }
        return GetMonitorDipRectForVirtualPoint(vb.X + vb.Width / 2, vb.Y + vb.Height / 2);
    }

    private WpfRect GetMonitorDipRectForVirtualPoint(int vx, int vy)
    {
        PhysicalRect vb = _desktop.VirtualBounds;
        PhysicalRect chosen = vb;
        MonitorInfo? best = null;

        if (_desktop.Monitors is not null && _desktop.Monitors.Count > 0)
        {
            long bestDistance = long.MaxValue;
            foreach (MonitorInfo monitor in _desktop.Monitors)
            {
                PhysicalRect b = monitor.PhysicalBounds;
                if (b.Width <= 0 || b.Height <= 0)
                    continue;
                if (b.Contains(vx, vy))
                {
                    chosen = b;
                    best = monitor;
                    break;
                }
                long dx = vx < b.Left ? (long)b.Left - vx : (vx >= b.Right ? (long)vx - b.Right + 1 : 0);
                long dy = vy < b.Top ? (long)b.Top - vy : (vy >= b.Bottom ? (long)vy - b.Bottom + 1 : 0);
                long distance = dx * dx + dy * dy;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    chosen = b;
                }
            }
        }
        if (best is not null)
            chosen = best.PhysicalBounds;

        PhysicalRect clipped = chosen.Intersect(vb);
        if (clipped.Width <= 0 || clipped.Height <= 0)
            clipped = vb;
        return new WpfRect(
            (clipped.X - vb.X) * _scaleX,
            (clipped.Y - vb.Y) * _scaleY,
            clipped.Width * _scaleX,
            clipped.Height * _scaleY);
    }

    // =====================================================================
    // 自绘层：标注 / 暗幕与选区 Chrome / 放大镜准星
    // =====================================================================

    private void RenderAnnotationLayer(DrawingContext dc)
    {
        if (!_layersReady || !_hasSelection)
            return;
        if (_state != OverlayState.Selected && _state != OverlayState.Drawing)
            return;
        if (_scaleX <= 0 || _scaleY <= 0)
            return;

        WpfRect clip = ToDipRect(_selection);
        if (clip.Width <= 0 || clip.Height <= 0)
            return;

        IReadOnlyList<AnnotationItem> items = _engine.Items;
        Guid? editingId = _editingExistingTextId;
        ShapeAnnotation? dragPreviewShape = _shapeDragPreview;
        IReadOnlyList<AnnotationItem> visibleItems = items;
        if ((editingId.HasValue || dragPreviewShape is not null) && items.Count > 0)
        {
            // 重编已有文字：正在编辑的旧条目由 InlineTextBox 承载，不重复绘制，避免下方出现重影。
            // 拖拽调整几何图形：被拖拽条目的旧坐标不绘制，统一由下方预览副本零重影接管。
            var filtered = new List<AnnotationItem>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                if (editingId.HasValue && items[i].Id == editingId.Value)
                    continue;
                if (dragPreviewShape is not null && items[i].Id == dragPreviewShape.Id)
                    continue;
                    filtered.Add(items[i]);
            }
            visibleItems = filtered;
        }

        Geometry clipGeometry;
        if (IsPolygonSelectionActive)
        {
            clipGeometry = PolygonSelectionPolicy.BuildPolygonGeometry(_activePolygonPoints!, _scaleX, _scaleY, 0, 0);
            clipGeometry.Freeze();
        }
        else
        {
            // 复用同一矩形几何，仅原地更新 Rect，避免每次重绘分配新 RectangleGeometry。
            _annotationClipRectGeometry.Rect = clip;
            clipGeometry = _annotationClipRectGeometry;
        }
        dc.PushClip(clipGeometry);
        try
        {
            AnnotationRenderer.RenderAnnotations(
                dc,
                visibleItems,
                _engine.ActiveDraft,
                _desktop,
                _scaleX,
                _scaleY,
                0,
                0);

            if (dragPreviewShape is not null)
            {
                AnnotationRenderer.RenderAnnotations(
                    dc,
                    new AnnotationItem[] { dragPreviewShape },
                    null,
                    _desktop,
                    _scaleX,
                    _scaleY,
                    0,
                    0);
            }

            // 可重编提示：已提交文字在悬停时绘制淡蓝色虚线框（与 HitTestText 的 6px 命中扩展一致）。
            if (_hoveredTextId.HasValue && !_isEditingText)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i] is not TextAnnotation hovered || hovered.Id != _hoveredTextId.Value)
                        continue;
                    WpfRect bounds = AnnotationRenderer.MeasureTextBounds(hovered);
                    if (bounds.IsEmpty)
                        break;
                    const double pad = 6.0;
                    var rectDip = new WpfRect(
                        (bounds.X - pad) * _scaleX,
                        (bounds.Y - pad) * _scaleY,
                        (bounds.Width + pad * 2.0) * _scaleX,
                        (bounds.Height + pad * 2.0) * _scaleY);
                    dc.DrawRectangle(null, TextHoverDashPen, rectDip);
                    break;
                }
            }
        }
        finally
        {
            dc.Pop();
        }
    }

    private WpfRect? GetCutoutDipRect()
    {
        PhysicalRect rect;
        switch (_state)
        {
            case OverlayState.Hovering:
                if (!_hasHoverPreview)
                    return null;
                if (_hasAnimatedHoverRect)
                {
                    WpfRect animated = _animatedHoverDipRect;
                    if (animated.Width <= 0 || animated.Height <= 0)
                        return null;
                    return animated;
                }
                rect = _hoverImageRect;
                break;
            case OverlayState.Selecting:
            case OverlayState.Selected:
            case OverlayState.Drawing:
                if (!_hasSelection)
                    return null;
                rect = _selection;
                break;
            default:
                return null;
        }
        if (rect.Width <= 0 || rect.Height <= 0)
            return null;
        return ToDipRect(rect);
    }

    private void RenderChromeLayer(DrawingContext dc, double width, double height)
    {
        if (!_layersReady || width <= 0 || height <= 0)
            return;

        var full = new WpfRect(0, 0, width, height);
        _chromeFullGeometry.Rect = full;
        RectangleGeometry fullGeometry = _chromeFullGeometry;

        // 多边形选区（已闭合，Selected / Drawing）优先于矩形处理：暗罩精准挖空多边形内部。
        if (IsPolygonSelectionActive && (_state == OverlayState.Selected || _state == OverlayState.Drawing))
        {
            var polygon = PolygonSelectionPolicy.BuildPolygonGeometry(_activePolygonPoints!, _scaleX, _scaleY, 0, 0);
            polygon.Freeze();
            _chromeCombinedGeometry.Geometry1 = fullGeometry;
            _chromeCombinedGeometry.Geometry2 = polygon;
            dc.DrawGeometry(DimBrush, null, _chromeCombinedGeometry);
            dc.DrawGeometry(null, AccentPen, polygon);
            dc.DrawRectangle(null, PolygonGuideDashPen, ToDipRect(_selection));

            if (_state == OverlayState.Selected && _activeTool == AnnotationToolKind.None)
            {
                IReadOnlyList<WpfPoint> points = _activePolygonPoints!;
                for (int i = 0; i < points.Count; i++)
                {
                    var center = new WpfPoint(points[i].X * _scaleX, points[i].Y * _scaleY);
                    bool highlighted = i == _hoveredVertexIndex ||
                                       (_gesture == GestureMode.PolygonVertexDrag && i == _activeVertexIndex);
                    if (highlighted)
                    {
                        dc.DrawEllipse(null, HoverGlowPen, center, 12.0, 12.0);
                        dc.DrawEllipse(HoverAnchorBrush, AccentPen, center, 6.0, 6.0);
                    }
                    else
                    {
                        dc.DrawEllipse(WhiteBrush, AnchorBorderPen, center, 4.0, 4.0);
                    }
                }
            }
            RenderShapeEditingChrome(dc);
            return;
        }

        // 多边形 / 套索草稿态：整屏保持暗罩，自绘折线 / 轨迹、闭合预览与首点吸附高亮。
        if (!IsPinEditMode && !_hasSelection && _state == OverlayState.Hovering && _shapeMode != SelectionShapeMode.Rectangle)
        {
            dc.DrawGeometry(DimBrush, null, fullGeometry);
            if (_shapeMode == SelectionShapeMode.Polygon)
                RenderPolygonDraftChrome(dc);
            else if (_shapeMode == SelectionShapeMode.Freeform)
                RenderFreeformDraftChrome(dc);
            return;
        }

        WpfRect? cutout = GetCutoutDipRect();
        Geometry dimGeometry;

        if (cutout.HasValue)
        {
            WpfRect inner = WpfRect.Intersect(full, cutout.Value);
            if (inner.Width > 0 && inner.Height > 0)
            {
                _chromeCutoutGeometry.Rect = inner;
                _chromeCombinedGeometry.Geometry1 = fullGeometry;
                _chromeCombinedGeometry.Geometry2 = _chromeCutoutGeometry;
                dimGeometry = _chromeCombinedGeometry;
            }
            else
            {
                dimGeometry = fullGeometry;
            }
        }
        else
        {
            dimGeometry = fullGeometry;
        }

        dc.DrawGeometry(DimBrush, null, dimGeometry);

        if (!cutout.HasValue)
            return;

        WpfRect r = cutout.Value;
        bool previewStage = _state == OverlayState.Hovering || _state == OverlayState.Selecting;
        if (previewStage)
            dc.DrawRectangle(null, HoverGlowPen, r);
        dc.DrawRectangle(null, AccentPen, r);

        RenderShapeEditingChrome(dc);

        bool drawAnchors = _hasSelection &&
                           _state == OverlayState.Selected &&
                           _activeTool == AnnotationToolKind.None;
        if (!drawAnchors)
            return;

        for (int i = 0; i < 8; i++)
        {
            WpfPoint c = GetAnchorCenterDip(_selection, i);
            bool highlighted = i == _hoveredAnchor || (_gesture == GestureMode.Resize && i == _activeAnchor);
            WpfBrush fill = highlighted ? HoverAnchorBrush : WhiteBrush;
            dc.DrawRectangle(fill, AnchorBorderPen, new WpfRect(
                c.X - AnchorHalfSize,
                c.Y - AnchorHalfSize,
                AnchorHalfSize * 2,
                AnchorHalfSize * 2));
        }
    }

    private void RenderPolygonDraftChrome(DrawingContext dc)
    {
        IReadOnlyList<WpfPoint> points = _polygonDraftPoints;
        if (points.Count == 0)
            return;

        var firstDip = new WpfPoint(points[0].X * _scaleX, points[0].Y * _scaleY);
        WpfPoint? previewDip = _hasShapePreviewPoint
            ? new WpfPoint(_shapePreviewImagePoint.X * _scaleX, _shapePreviewImagePoint.Y * _scaleY)
            : null;

        // 已落点折线 + 末顶点到鼠标的实时预览线。
        var path = new StreamGeometry();
        using (StreamGeometryContext ctx = path.Open())
        {
            ctx.BeginFigure(firstDip, isFilled: false, isClosed: false);
            for (int i = 1; i < points.Count; i++)
                ctx.LineTo(new WpfPoint(points[i].X * _scaleX, points[i].Y * _scaleY), isStroked: true, isSmoothJoin: false);
            if (previewDip.HasValue)
                ctx.LineTo(previewDip.Value, isStroked: true, isSmoothJoin: false);
        }
        path.Freeze();
        dc.DrawGeometry(null, ShapeShadowPen, path);
        dc.DrawGeometry(null, AccentPen, path);

        // 命中首点 ≤ 12px：虚线提示闭合，首点放大高亮。
        if (_polygonSnapCloseCandidate && points.Count >= 3 && previewDip.HasValue)
        {
            var closeHint = new StreamGeometry();
            using (StreamGeometryContext ctx = closeHint.Open())
            {
                ctx.BeginFigure(previewDip.Value, isFilled: false, isClosed: false);
                ctx.LineTo(firstDip, isStroked: true, isSmoothJoin: false);
            }
            closeHint.Freeze();
            dc.DrawGeometry(null, ShapeCloseDashPen, closeHint);
        }

        for (int i = 0; i < points.Count; i++)
        {
            var center = new WpfPoint(points[i].X * _scaleX, points[i].Y * _scaleY);
            if (i == 0 && _polygonSnapCloseCandidate && points.Count >= 3)
            {
                dc.DrawEllipse(null, HoverGlowPen, center, 14.0, 14.0);
                dc.DrawEllipse(HoverAnchorBrush, AccentPen, center, 9.5, 9.5);
            }
            else
            {
                dc.DrawEllipse(WhiteBrush, AnchorBorderPen, center, 3.8, 3.8);
            }
        }
    }

    private void RenderFreeformDraftChrome(DrawingContext dc)
    {
        IReadOnlyList<WpfPoint> points = _freeformDraftPoints;
        if (points.Count == 0)
            return;

        var firstDip = new WpfPoint(points[0].X * _scaleX, points[0].Y * _scaleY);
        WpfPoint lastDip = new WpfPoint(points[^1].X * _scaleX, points[^1].Y * _scaleY);
        WpfPoint endpoint = lastDip;
        if (_hasShapePreviewPoint)
        {
            var preview = new WpfPoint(_shapePreviewImagePoint.X * _scaleX, _shapePreviewImagePoint.Y * _scaleY);
            if (DistanceSquared(preview, lastDip) > 0.0001)
            {
                endpoint = preview;
                var track = new StreamGeometry();
                using (StreamGeometryContext ctx = track.Open())
                {
                    ctx.BeginFigure(firstDip, isFilled: false, isClosed: false);
                    for (int i = 1; i < points.Count; i++)
                        ctx.LineTo(new WpfPoint(points[i].X * _scaleX, points[i].Y * _scaleY), isStroked: true, isSmoothJoin: true);
                    ctx.LineTo(preview, isStroked: true, isSmoothJoin: true);
                }
                track.Freeze();
                dc.DrawGeometry(null, ShapeShadowPen, track);
                dc.DrawGeometry(null, AccentPen, track);
            }
        }
        if (endpoint == lastDip && points.Count >= 2)
        {
            var track = new StreamGeometry();
            using (StreamGeometryContext ctx = track.Open())
            {
                ctx.BeginFigure(firstDip, isFilled: false, isClosed: false);
                for (int i = 1; i < points.Count; i++)
                    ctx.LineTo(new WpfPoint(points[i].X * _scaleX, points[i].Y * _scaleY), isStroked: true, isSmoothJoin: true);
            }
            track.Freeze();
            dc.DrawGeometry(null, ShapeShadowPen, track);
            dc.DrawGeometry(null, AccentPen, track);
        }

        // 实时虚线从当前末端回到起点，提示松手后的闭合结果。
        if (points.Count >= 2 && DistanceSquared(endpoint, firstDip) > 0.0001)
        {
            var closeHint = new StreamGeometry();
            using (StreamGeometryContext ctx = closeHint.Open())
            {
                ctx.BeginFigure(endpoint, isFilled: false, isClosed: false);
                ctx.LineTo(firstDip, isStroked: true, isSmoothJoin: false);
            }
            closeHint.Freeze();
            dc.DrawGeometry(null, ShapeCloseDashPen, closeHint);
        }

        dc.DrawEllipse(HoverAnchorBrush, AccentPen, firstDip, 5.0, 5.0);
    }

    private void RenderMagnifierOverlay(DrawingContext dc, double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;

        double cellW = width / MagnifierGrid;
        double cellH = height / MagnifierGrid;
        for (int i = 1; i < MagnifierGrid; i++)
        {
            double x = i * cellW;
            double y = i * cellH;
            dc.DrawLine(PixelGridPen, new WpfPoint(x, 0), new WpfPoint(x, height));
            dc.DrawLine(PixelGridPen, new WpfPoint(0, y), new WpfPoint(width, y));
        }

        double cx = width * 0.5;
        double cy = height * 0.5;

        // 中心像素格高亮
        dc.DrawRectangle(null, CenterCellPen, new WpfRect(5 * cellW + 1.0, 5 * cellH + 1.0, cellW - 2.0, cellH - 2.0));

        // 十字准星：深色描边在亮背景上保持可见，青蓝主线居中。
        dc.DrawLine(CrossOutlinePen, new WpfPoint(cx, 0), new WpfPoint(cx, height));
        dc.DrawLine(CrossOutlinePen, new WpfPoint(0, cy), new WpfPoint(width, cy));
        dc.DrawLine(CrossPen, new WpfPoint(cx, 0), new WpfPoint(cx, height));
        dc.DrawLine(CrossPen, new WpfPoint(0, cy), new WpfPoint(width, cy));
    }

    // =====================================================================
    // 小工具
    // =====================================================================

    // =====================================================================
    // 明暗主题（Dark / Light / System）：集中刷新 DynamicResource 画刷与卡片阴影
    // =====================================================================

    internal void ApplyTheme(bool isDarkTheme)
    {
        _isDarkThemeActive = isDarkTheme;
        ThemeTokens t = ThemePalette.Get(isDarkTheme);
        ThemePalette.ApplyToResources(Resources, isDarkTheme);

        // 卡片与形状胶囊统一取自 OverlaySurface 冻结色板（深 #F51A1D23 / 浅 #F7FFFFFF），保证 6 个窗口同源。
        SetThemeBrush("CardBackgroundBrush", t.OverlaySurface);
        SetThemeBrush("ShapeCapsuleBackgroundBrush", t.OverlaySurface);

        // 其余窗口级历史别名统一映射到 ThemePalette 标准 Token。
        SetThemeBrush("CardBorderBrush", t.BorderStrong);
        SetThemeBrush("ToolTipBackgroundBrush", t.OverlaySurface);
        SetThemeBrush("ToolTipBorderBrush", t.OverlayBorder);
        SetThemeBrush("ToolTipForegroundBrush", t.TextPrimary);
        SetThemeBrush("PopupBackgroundBrush", t.OverlaySurface);
        SetThemeBrush("PopupBorderBrush", t.OverlayBorder);
        SetThemeBrush("PopupItemForegroundBrush", t.TextPrimary);
        SetThemeBrush("ToolForegroundBrush", t.TextPrimary);
        SetThemeBrush("ToolHoverBrush", t.SurfaceHover);
        SetThemeBrush("AccentBrush", t.Accent);
        SetThemeBrush("AccentHoverBrush", t.AccentHover);
        SetThemeBrush("CompleteBrush", t.Accent);
        SetThemeBrush("CompleteHoverBrush", t.AccentHover);
        SetThemeBrush("OptionHoverBrush", t.SurfaceHover);
        SetThemeBrush("SwatchHoverBrush", t.SurfaceHover);
        SetThemeBrush("SwatchActiveBackgroundBrush", t.AccentSubtle);
        SetThemeBrush("SwatchActiveHoverBrush", WpfColor.FromArgb(0x3D, t.Accent.R, t.Accent.G, t.Accent.B));
        SetThemeBrush("OptionDotBrush", t.TextPrimary);
        SetThemeBrush("SwatchOutlineBrush", t.BorderStrong);
        SetThemeBrush("PreviewBorderBrush", t.BorderStrong);
        SetThemeBrush("FontInputBackgroundBrush", t.SurfaceSecondary);
        SetThemeBrush("FontInputForegroundBrush", t.TextPrimary);
        SetThemeBrush("FontInputBorderBrush", t.BorderSubtle);
        SetThemeBrush("FontInputHoverBrush", t.SurfaceHover);
        SetThemeBrush("FontInputFocusBackgroundBrush", t.SurfaceElevated);
        SetThemeBrush("SeparatorBrush", t.Divider);
        SetThemeBrush("TextPrimaryBrush", t.TextPrimary);
        SetThemeBrush("TextSecondaryBrush", t.TextSecondary);
        SetThemeBrush("TextMutedBrush", t.TextMuted);
        SetThemeBrush("TextTertiaryBrush", t.TextMuted);
        SetThemeBrush("MagnifierZoomBackgroundBrush", t.SurfaceSecondary);
        SetThemeBrush("MagnifierZoomBorderBrush", t.BorderStrong);
        SetThemeBrush("SliderTrackBrush", t.BorderSubtle);
        SetThemeBrush("SliderThumbBrush", t.AccentOnFill);
        SetThemeBrush("SliderThumbBorderBrush", t.Accent);
        SetThemeBrush("InlineTextBackgroundBrush", t.SurfaceElevated);
        SetThemeBrush("InlineTextBorderBrush", t.AccentBorder);
        SetThemeBrush("ContextMenuBackgroundBrush", t.OverlaySurface);
        SetThemeBrush("ContextMenuBorderBrush", t.OverlayBorder);
        SetThemeBrush("ContextMenuForegroundBrush", t.TextPrimary);
        SetThemeBrush("ContextMenuHoverBrush", t.SurfaceHover);
        SetThemeBrush("ContextMenuShortcutBrush", t.TextSecondary);
        SetThemeBrush("ContextMenuDisabledBrush", t.TextMuted);
        SetThemeBrush("ContextMenuSeparatorBrush", t.Divider);
        SetThemeBrush("ShapeCapsuleBorderBrush", t.OverlayBorder);
        SetThemeBrush("ShapeKeycapBackgroundBrush", t.SurfaceSecondary);
        SetThemeBrush("ShapeKeycapBorderBrush", t.BorderSubtle);
        SetThemeBrush("ShapeKeycapForegroundBrush", t.TextSecondary);

        // 自绘层画刷/画笔随主题刷新（保持静态实例引用不变，原地替换为冻结新实例）。
        DimBrush = CreateFrozenBrush(t.MaskDim);
        AccentBrush = CreateFrozenBrush(t.SelectionBorder);
        HoverAnchorBrush = CreateFrozenBrush(t.AccentBorder);
        FlashSuccessBrush = CreateFrozenBrush(WithAlpha(t.Success, 0xE6));
        FlashErrorBrush = CreateFrozenBrush(WithAlpha(t.Danger, 0xE6));
        AccentPen = CreateFrozenPen(AccentBrush, 2.0);
        HoverGlowPen = CreateFrozenPen(CreateFrozenBrush(WithAlpha(t.SelectionBorder, 0x38)), 6.0);
        AnchorBorderPen = CreateFrozenPen(AccentBrush, 1.3);
        PixelGridPen = CreateFrozenPen(CreateFrozenBrush(WithAlpha(t.TextPrimary, 0x20)), 1.0);
        CrossPen = CreateFrozenPen(CreateFrozenBrush(t.Accent), 1.8);
        CenterCellPen = CreateFrozenPen(CreateFrozenBrush(WithAlpha(t.AccentOnFill, 0xE6)), 1.25);
        TextHoverDashPen = CreateTextHoverDashPen();
        PolygonGuideDashPen = CreateShapeDashPen(CreateFrozenBrush(WithAlpha(t.AccentOnFill, 0xD0)), 1.0, 4.0, 3.0);
        ShapeCloseDashPen = CreateShapeDashPen(AccentBrush, 1.6, 4.0, 3.0);
        ShapeSelectionDashPen = CreateShapeDashPen(AccentBrush, 1.2, 4.0, 3.0);
        ShapeHoverDashPen = CreateShapeDashPen(CreateFrozenBrush(WithAlpha(t.AccentBorder, 0xC8)), 1.25, 4.0, 3.0);
        ShapeHandlePen = CreateFrozenPen(AccentBrush, 1.6);

        // 高频移动浮层（放大镜/尺寸气泡/文字缩放气泡）彻底移除 DropShadowEffect，改用 1px 高对比描边。
        SizeCapsule.Effect = null;
        MagnifierCard.Effect = null;
        TextEditSizeCapsule.Effect = null;

        // 仅静态停靠浮条保留极轻性能阴影（Blur<=10, ShadowDepth<=2, Opacity<=0.22, Performance）。
        WpfColor lightShadow = WpfColor.FromRgb(0x1F, 0x23, 0x29);
        ToolbarCard.Effect = CreateThemeShadow(10, 2, 0.20, 0.20, isDarkTheme, lightShadow);
        OptionsCard.Effect = CreateThemeShadow(10, 2, 0.20, 0.20, isDarkTheme, lightShadow);
        FontSizePopupCard.Effect = CreateThemeShadow(10, 2, 0.22, 0.22, isDarkTheme, lightShadow);
        ShapeModeCapsule.Effect = CreateThemeShadow(10, 2, 0.20, 0.20, isDarkTheme, lightShadow);

        if (_layersReady)
        {
            RefreshAllToolTipThemes();
            UpdateCurrentColorPreview();
            UpdateMosaicBlurUi();
        }
    }

    private void SetThemeBrush(string key, WpfColor color)
    {
        Resources[key] = CreateFrozenBrush(color.A, color.R, color.G, color.B);
    }

    private static DropShadowEffect CreateThemeShadow(double blurRadius, double shadowDepth, double darkOpacity, double lightOpacity, bool isDarkTheme, WpfColor lightColor) => new()
    {
        BlurRadius = blurRadius,
        ShadowDepth = shadowDepth,
        Direction = 270,
        Opacity = isDarkTheme ? darkOpacity : lightOpacity,
        Color = isDarkTheme ? WpfColor.FromRgb(0x00, 0x00, 0x00) : lightColor,
        RenderingBias = RenderingBias.Performance
    };

    private static WpfColor WithAlpha(WpfColor color, byte alpha) =>
        WpfColor.FromArgb(alpha, color.R, color.G, color.B);

    private static WpfColor Lighten(WpfColor color, double amount)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        return WpfColor.FromArgb(
            color.A,
            (byte)Math.Round(color.R + (255 - color.R) * t),
            (byte)Math.Round(color.G + (255 - color.G) * t),
            (byte)Math.Round(color.B + (255 - color.B) * t));
    }

    private static bool IsFinitePoint(WpfPoint p) =>
        double.IsFinite(p.X) && double.IsFinite(p.Y);

    private static double ClampD(double value, double min, double max) =>
        max < min ? min : Math.Min(Math.Max(value, min), max);

    private static string FormatSize(int width, int height) =>
        width.ToString(CultureInfo.InvariantCulture) + " × " + height.ToString(CultureInfo.InvariantCulture);

    private static string ToHex(WpfColor color) => "#" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");

    private static WpfBrush[] CreatePaletteBrushes()
    {
        var brushes = new WpfBrush[PaletteColors.Length];
        for (int i = 0; i < PaletteColors.Length; i++)
        {
            var brush = new SolidColorBrush(PaletteColors[i]);
            brush.Freeze();
            brushes[i] = brush;
        }
        return brushes;
    }

    private static SolidColorBrush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(WpfColor.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static WpfPen CreateFrozenPen(WpfBrush brush, double thickness)
    {
        var pen = new WpfPen(brush, thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static WpfPen CreateTextHoverDashPen()
    {
        var pen = new WpfPen(AccentBrush, 1.25)
        {
            DashStyle = new DashStyle(new double[] { 4.0, 3.0 }, 0.0),
            DashCap = PenLineCap.Flat,
            LineJoin = PenLineJoin.Miter
        };
        pen.Freeze();
        return pen;
    }

    private static WpfPen CreateShapeDashPen(WpfBrush brush, double thickness, double dash, double gap)
    {
        var pen = new WpfPen(brush, thickness)
        {
            DashStyle = new DashStyle(new double[] { dash, gap }, 0.0),
            DashCap = PenLineCap.Flat,
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };
        pen.Freeze();
        return pen;
    }

    private void ReleasePointerCaptureSafe()
    {
        try
        {
            if (RootGrid.IsMouseCaptured)
                RootGrid.ReleaseMouseCapture();
        }
        catch (InvalidOperationException)
        {
            // 已脱离输入系统，无需处理。
        }
    }

    // =====================================================================
    // 内嵌自绘图层
    // =====================================================================

    private sealed class AnnotationCanvasElement : FrameworkElement
    {
        private readonly CaptureOverlayWindow _owner;

        public AnnotationCanvasElement(CaptureOverlayWindow owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            Focusable = false;
            ClipToBounds = true;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            _owner.RenderAnnotationLayer(drawingContext);
        }
    }

    private sealed class OverlayChromeElement : FrameworkElement
    {
        private readonly CaptureOverlayWindow _owner;

        public OverlayChromeElement(CaptureOverlayWindow owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            Focusable = false;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            _owner.RenderChromeLayer(drawingContext, ActualWidth, ActualHeight);
        }
    }

    private sealed class MagnifierOverlayElement : FrameworkElement
    {
        private readonly CaptureOverlayWindow _owner;

        public MagnifierOverlayElement(CaptureOverlayWindow owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
            Focusable = false;
            Width = MagnifierCell;
            Height = MagnifierCell;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            base.OnRender(drawingContext);
            _owner.RenderMagnifierOverlay(drawingContext, ActualWidth, ActualHeight);
        }
    }
}

/// <summary>
/// 文字字号策略（纯函数，便于单测）：预设档位 {12,14,16,18,20,24,28,32,36,44,56,72,96,128}，
/// 允许范围 [8,240]（MinFontSize / MaxFontSize），默认 28；StepUp/StepDown 跳到相邻预设，
/// 超出预设区间后按 ±2 步进并钳制。支持自定义字号解析（TryParseCustomSize）与拖拽连续缩放（ScaleFontSizeFromDrag）。
/// 独立于画笔/矩形/马赛克粗细索引 _sizeIndex。
/// </summary>
public static class TextFontSizePolicy
{
    public const double MinFontSize = 8.0;
    public const double MaxFontSize = 240.0;
    public const double DefaultFontSize = 28.0;

    // 兼容旧成员名（Min / Max / Default / Presets），新需求名称与旧名称指向同一语义。
    public const double Min = MinFontSize;
    public const double Max = MaxFontSize;
    public const double Default = DefaultFontSize;

    private const double PresetFallbackStep = 2.0;
    private const double Epsilon = 1e-6;

    /// <summary>预设字号档位（物理图像像素），共 14 档。</summary>
    public static readonly double[] PresetSizes = { 12.0, 14.0, 16.0, 18.0, 20.0, 24.0, 28.0, 32.0, 36.0, 44.0, 56.0, 72.0, 96.0, 128.0 };

    /// <summary>兼容旧命名的预设数组（与 <see cref="PresetSizes"/> 同一实例）。</summary>
    public static readonly double[] Presets = PresetSizes;

    /// <summary>将任意字号钳制到 [MinFontSize, MaxFontSize]；非有限值回退到默认 28。</summary>
    public static double Clamp(double value)
    {
        if (!double.IsFinite(value))
            return DefaultFontSize;
        return Math.Clamp(value, MinFontSize, MaxFontSize);
    }

    /// <summary>
    /// 解析自定义字号输入：去除首尾空白及可选 px/pt 后缀，解析数值并 Clamp 到 [8,240] 后四舍五入为整数；
    /// 空串、非数字、NaN/Infinity 等非法输入返回 false。
    /// </summary>
    public static bool TryParseCustomSize(string? input, out double size)
    {
        size = 0;
        if (string.IsNullOrWhiteSpace(input))
            return false;
        string text = input.Trim();
        if (text.EndsWith("px", StringComparison.OrdinalIgnoreCase) || text.EndsWith("pt", StringComparison.OrdinalIgnoreCase))
            text = text.Substring(0, text.Length - 2).Trim();
        if (text.Length == 0)
            return false;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return false;
        if (!double.IsFinite(parsed))
            return false;
        double rounded = Math.Round(Clamp(parsed), MidpointRounding.AwayFromZero);
        size = Math.Clamp(rounded, MinFontSize, MaxFontSize);
        return true;
    }

    /// <summary>
    /// 拖拽连续缩放：startFontSize 按 (startBoxHeightDip + deltaYDip) / startBoxHeightDip 的比例缩放，
    /// Clamp 到 [8,240] 并四舍五入到 1px 整数步进；deltaYDip &gt; 0 增大，&lt; 0 减小。
    /// </summary>
    public static double ScaleFontSizeFromDrag(double startFontSize, double startBoxHeightDip, double deltaYDip)
    {
        double start = Clamp(startFontSize);
        if (!double.IsFinite(startBoxHeightDip) || startBoxHeightDip <= 0.01)
            startBoxHeightDip = 1.0;
        if (!double.IsFinite(deltaYDip))
            deltaYDip = 0.0;
        double ratio = Math.Max(0.01, (startBoxHeightDip + deltaYDip) / startBoxHeightDip);
        double scaled = start * ratio;
        if (!double.IsFinite(scaled))
            scaled = start;
        double rounded = Math.Round(Clamp(scaled), MidpointRounding.AwayFromZero);
        return Math.Clamp(rounded, MinFontSize, MaxFontSize);
    }

    /// <summary>增大一档：跳到下一个更大的预设；已是最大预设或以上则 +2。</summary>
    public static double StepUp(double value)
    {
        double current = Clamp(value);
        for (int i = 0; i < PresetSizes.Length; i++)
        {
            if (PresetSizes[i] > current + Epsilon)
                return Clamp(PresetSizes[i]);
        }
        return Clamp(current + PresetFallbackStep);
    }

    /// <summary>减小一档：跳到下一个更小的预设；已是最小预设或以下则 -2。</summary>
    public static double StepDown(double value)
    {
        double current = Clamp(value);
        for (int i = PresetSizes.Length - 1; i >= 0; i--)
        {
            if (PresetSizes[i] < current - Epsilon)
                return Clamp(PresetSizes[i]);
        }
        return Clamp(current - PresetFallbackStep);
    }

    /// <summary>当前字号是否还能继续增大（用于 + 按钮使能态）。</summary>
    public static bool CanStepUp(double value) => StepUp(value) > Clamp(value) + Epsilon;

    /// <summary>当前字号是否还能继续减小（用于 − 按钮使能态）。</summary>
    public static bool CanStepDown(double value) => StepDown(value) < Clamp(value) - Epsilon;
}
