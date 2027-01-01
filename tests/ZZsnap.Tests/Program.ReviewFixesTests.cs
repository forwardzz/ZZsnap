using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;
using ZZsnap.UI;
using Brushes = System.Windows.Media.Brushes;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Forms = System.Windows.Forms;
using IOPath = System.IO.Path;
using Point = System.Windows.Point;
using WpfButton = System.Windows.Controls.Button;

namespace ZZsnap.Tests;

internal static partial class Program
{
    /// <summary>P1-13 测试专用 App：隔离单实例互斥 / 弹窗 / 托盘 / Shutdown 等真实启动副作用。</summary>
    private sealed class ReviewGuardApp : App
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            // 测试隔离：绝不触发单实例互斥、模态弹窗、托盘或 Shutdown。
        }
    }

    private static TException ReviewAssertThrows<TException>(Action action, string what) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"{what}: expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new Exception($"{what}: expected {typeof(TException).Name}, but no exception was thrown");
    }

    private static void ReviewSetField(object target, string name, object? value)
    {
        Type? t = target.GetType();
        FieldInfo? f = null;
        while (t is not null && f is null)
        {
            f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            t = t.BaseType;
        }
        if (f is null) throw new Exception($"Field '{name}' not found on {target.GetType().Name}");
        f.SetValue(target, value);
    }

    private static int ReviewHitTestHoverButton(PinWindow pin, int x, int y)
    {
        MethodInfo? mi = typeof(PinWindow).GetMethod("HitTestHoverButton", BindingFlags.Instance | BindingFlags.NonPublic);
        if (mi is null) throw new Exception("PinWindow.HitTestHoverButton not found");
        return (int)mi.Invoke(pin, new object[] { x, y })!;
    }

    private static BitmapSource ReviewTransparentTextBitmap(int width, int height, string text, double fontSize, double x, double y)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            var typeface = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
            var ft = new FormattedText(text, CultureInfo.GetCultureInfo("en-US"), System.Windows.FlowDirection.LeftToRight,
                typeface, fontSize, Brushes.Black, 1.0);
            dc.DrawText(ft, new Point(x, y));
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private sealed class ReviewPinWindow : PinWindow
    {
        public int CaptionDragRequests;

        public ReviewPinWindow(
            BitmapSource image,
            PhysicalRect bounds,
            IImageExportService exportService,
            AppSettings settings,
            BitmapSource? baseImage,
            IReadOnlyList<AnnotationItem>? annotations,
            Action<PinWindow>? onEditRequested = null,
            Action<PinWindow>? onOcrRequested = null)
            : base(image, bounds, exportService, settings, null, baseImage, annotations, onEditRequested, onOcrRequested)
        {
        }

        public void InjectKey(Keys key) => OnKeyDown(new Forms.KeyEventArgs(key));

        public void SimulateLeftDown(int x, int y)
            => OnMouseDown(new Forms.MouseEventArgs(Forms.MouseButtons.Left, 1, x, y, 0));

        public void SimulateLeftUp(int x, int y)
            => OnMouseUp(new Forms.MouseEventArgs(Forms.MouseButtons.Left, 1, x, y, 0));

        public void RaiseDeactivate() => OnDeactivate(EventArgs.Empty);

        public void RaiseLostFocus() => OnLostFocus(EventArgs.Empty);

        public void RaiseMouseCaptureChanged() => OnMouseCaptureChanged(EventArgs.Empty);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0xA1) // WM_NCLBUTTONDOWN
            {
                CaptionDragRequests++;
                return;
            }
            base.WndProc(ref m);
        }
    }

    private sealed class ReviewNoMatchCapture : IRegionFrameCapture, IScrollWheelInjector
    {
        private readonly object _gate = new object();
        private readonly int _width;
        private readonly int _height;
        private readonly PhysicalRect _bounds;
        private int _frame;
        public int WheelCount;

        public ReviewNoMatchCapture(int width, int height, PhysicalRect bounds)
        {
            _width = width;
            _height = height;
            _bounds = bounds;
        }

        public void MoveCursorTo(int virtualPhysX, int virtualPhysY) { }

        public void SendVerticalWheel(int wheelDelta)
        {
            lock (_gate) WheelCount++;
        }

        public (int X, int Y) GetCursorPosition() => (_bounds.X + 10, _bounds.Y + 10);

        public CapturedFramePixels CaptureRegion(PhysicalRect virtualRegion)
        {
            int n;
            lock (_gate) n = ++_frame;
            byte[] pixels = P1MakeTexturePage(_width, _height, 7000 + n * 37);
            return new CapturedFramePixels(_width, _height, _width * 4, pixels);
        }
    }

    private sealed class ReviewSolidCapture : IRegionFrameCapture, IScrollWheelInjector
    {
        private readonly object _gate = new object();
        private readonly int _width;
        private readonly int _height;
        private readonly byte[] _frame;
        public int WheelCount;
        public int CaptureCount;

        public ReviewSolidCapture(int width, int height)
        {
            _width = width;
            _height = height;
            _frame = new byte[width * height * 4];
            for (int i = 0; i < _frame.Length; i += 4)
            {
                _frame[i] = 30;
                _frame[i + 1] = 40;
                _frame[i + 2] = 50;
                _frame[i + 3] = 255;
            }
        }

        public void MoveCursorTo(int virtualPhysX, int virtualPhysY) { }

        public void SendVerticalWheel(int wheelDelta)
        {
            lock (_gate) WheelCount++;
        }

        public (int X, int Y) GetCursorPosition() => (110, 110);

        public CapturedFramePixels CaptureRegion(PhysicalRect virtualRegion)
        {
            lock (_gate) CaptureCount++;
            return new CapturedFramePixels(_width, _height, _width * 4, (byte[])_frame.Clone());
        }
    }

    private sealed class ReviewNullCropCaptureService : IScreenCaptureService
    {
        public CapturedDesktop CaptureVirtualDesktop() => throw new NotSupportedException("not used in this test");
        public BitmapSource CropImagePixels(CapturedDesktop desktop, PhysicalRect imageLocalRect) => null!;
        public CapturedFramePixels CaptureRegionPixels(PhysicalRect virtualRegion) => throw new NotSupportedException("not used in this test");
    }

    // =====================================================================
    // P1-01 多边形选区方向键微调（含边界 Clamp）+ 透明导出裁剪一致
    // =====================================================================
    private static void TestReviewP1_01_PolygonNudgeClampAndTransparentExport()
    {
        EnsureScreenAtLeast(950, 750, "P1-01 polygon nudge/export");
        using var clipboardScope = new ClipboardScope();
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ZZsnap_ReviewP1_01_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        CaptureOverlayWindow? overlay = null;
        CaptureOverlayWindow? clampOverlay = null;
        try
        {
            var settings = new AppSettings { DefaultSaveDirectory = tempDir, DefaultSaveFormat = SaveImageFormat.Png };
            var export = new ImageExportService();
            CapturedDesktop desktop = CreateSyntheticDesktop(0, 0, 900, 700);
            overlay = ShowOverlay(desktop, settings, export);

            Point[] lShape =
            {
                new(200, 150), new(700, 150), new(700, 350),
                new(450, 350), new(450, 550), new(200, 550)
            };
            Assert(overlay.CompletePolygonForTest(lShape), "P1-01 L-shaped polygon fixture must be accepted");
            PhysicalRect before = GetField<PhysicalRect>(overlay, "_selection");
            Assert(before == new PhysicalRect(200, 150, 500, 400), $"P1-01 initial selection bbox expected (200,150,500,400), got {before}");
            IReadOnlyList<Point>? ptsBefore = overlay.ActivePolygonImagePoints;
            Assert(ptsBefore is not null && ptsBefore.Count == lShape.Length, "P1-01 active polygon points must be exposed after CompletePolygonForTest");

            WpfKey(overlay, Key.Right);
            PhysicalRect afterRight = GetField<PhysicalRect>(overlay, "_selection");
            IReadOnlyList<Point>? ptsAfterRight = overlay.ActivePolygonImagePoints;
            Assert(afterRight == new PhysicalRect(201, 150, 500, 400), $"P1-01 Right arrow must nudge selection +1 X, expected (201,150,500,400), got {afterRight}");
            Assert(ptsAfterRight is not null && ptsAfterRight.Count == lShape.Length, "P1-01 polygon points count must remain stable after nudge");
            for (int i = 0; i < lShape.Length; i++)
                Assert(ptsAfterRight![i] == new Point(lShape[i].X + 1, lShape[i].Y), $"P1-01 point[{i}] must move +1 X with selection, expected ({lShape[i].X + 1},{lShape[i].Y}), got {ptsAfterRight![i]}");

            WpfKey(overlay, Key.Down);
            PhysicalRect afterDown = GetField<PhysicalRect>(overlay, "_selection");
            IReadOnlyList<Point> ptsAfterDown = overlay.ActivePolygonImagePoints!;
            Assert(afterDown == new PhysicalRect(201, 151, 500, 400), $"P1-01 Down arrow must nudge selection +1 Y, expected (201,151,500,400), got {afterDown}");
            for (int i = 0; i < lShape.Length; i++)
                Assert(ptsAfterDown[i] == new Point(lShape[i].X + 1, lShape[i].Y + 1), $"P1-01 point[{i}] must move +1 Y with selection, got {ptsAfterDown[i]}");

            WpfKey(overlay, Key.Left);
            WpfKey(overlay, Key.Up);
            PhysicalRect back = GetField<PhysicalRect>(overlay, "_selection");
            IReadOnlyList<Point> backPts = overlay.ActivePolygonImagePoints!;
            Assert(back == before, $"P1-01 Left+Up must restore original selection {before}, got {back}");
            for (int i = 0; i < lShape.Length; i++)
                Assert(backPts[i] == lShape[i], $"P1-01 Left+Up must restore point[{i}] to {lShape[i]}, got {backPts[i]}");

            // 再右移/下移各 1px，随后透明导出验证裁剪与位移一致
            WpfKey(overlay, Key.Right);
            WpfKey(overlay, Key.Down);
            PhysicalRect nudgeSel = GetField<PhysicalRect>(overlay, "_selection");
            Assert(nudgeSel == new PhysicalRect(201, 151, 500, 400), $"P1-01 nudged selection expected (201,151,500,400), got {nudgeSel}");
            ClickButtonViaAutomation(overlay.CompleteButton!);
            PumpUntil(() => overlay.Result.Action == CaptureResultAction.Copied, 5000, "P1-01 polygon export copied");
            BitmapSource finalImage = overlay.Result.FinalImage ?? throw new Exception("P1-01 export FinalImage is null");
            Assert(finalImage.PixelWidth == 500 && finalImage.PixelHeight == 400,
                $"P1-01 transparent export must be cropped to nudged bbox 500x400, got {finalImage.PixelWidth}x{finalImage.PixelHeight}");
            byte[] px = ReadBgra(finalImage);
            int AlphaAt(int x, int y) => px[(y * 500 + x) * 4 + 3];
            // L 形：顶部横臂与左竖臂在选区局部坐标内 alpha=255；缺口区域 alpha=0
            Assert(AlphaAt(350 - 201, 250 - 151) == 255, "P1-01 top arm interior must be opaque after nudge/export");
            Assert(AlphaAt(330 - 201, 480 - 151) == 255, "P1-01 left leg interior must be opaque after nudge/export");
            Assert(AlphaAt(600 - 201, 480 - 151) == 0, "P1-01 L-shape cutout must be transparent (alpha=0) after nudge/export");
            Assert(AlphaAt(498, 1) == 255 && AlphaAt(1, 398) == 255, "P1-01 bbox top-right/bottom-left arms must be opaque");
            Assert(AlphaAt(498, 398) == 0 && AlphaAt(499, 399) == 0, "P1-01 bbox bottom-right cutout must be transparent");
            Console.WriteLine($"  [INFO] P1-01 polygon nudge: selection {before} -> {afterRight} -> {afterDown}; exported 500x400 transparent clip, L-shape cutout alpha=0");
            CloseOverlaySafe(overlay);
            overlay = null;

            // ---- 边界 Clamp：右上与左下分别贴边，多次方向键不得越界 ----
            clampOverlay = ShowOverlay(desktop, settings, export);
            Point[] edgePoly =
            {
                new(650, 350), new(890, 350), new(890, 590), new(650, 590)
            };
            Assert(clampOverlay.CompletePolygonForTest(edgePoly), "P1-01 boundary polygon fixture must be accepted");
            PhysicalRect edgeBefore = GetField<PhysicalRect>(clampOverlay, "_selection");
            Assert(edgeBefore == new PhysicalRect(650, 350, 240, 240), $"P1-01 edge polygon bbox expected (650,350,240,240), got {edgeBefore}");
            for (int k = 0; k < 20; k++) WpfKey(clampOverlay, Key.Right);
            for (int k = 0; k < 130; k++) WpfKey(clampOverlay, Key.Down);
            PhysicalRect clamped = GetField<PhysicalRect>(clampOverlay, "_selection");
            Assert(clamped == new PhysicalRect(660, 460, 240, 240),
                $"P1-01 selection must clamp to desktop right/bottom edge (660,460,240,240), got {clamped}");
            IReadOnlyList<Point> clampedPts = clampOverlay.ActivePolygonImagePoints!;
            for (int i = 0; i < edgePoly.Length; i++)
                Assert(clampedPts[i] == new Point(edgePoly[i].X + 10, edgePoly[i].Y + 110),
                    $"P1-01 clamped polygon point[{i}] must move by actual clamped delta (+10,+110), got {clampedPts[i]}");

            // 左/上边界：从贴边位置反向多次按键仍不得越过 0
            Point[] topLeftPoly =
            {
                new(0, 0), new(250, 0), new(250, 200), new(0, 200)
            };
            Assert(clampOverlay.CompletePolygonForTest(topLeftPoly), "P1-01 top-left boundary polygon fixture must be accepted");
            for (int k = 0; k < 8; k++) { WpfKey(clampOverlay, Key.Left); WpfKey(clampOverlay, Key.Up); }
            PhysicalRect topLeft = GetField<PhysicalRect>(clampOverlay, "_selection");
            Assert(topLeft == new PhysicalRect(0, 0, 250, 200), $"P1-01 selection must clamp at top-left (0,0,250,200), got {topLeft}");
            IReadOnlyList<Point> topLeftPts = clampOverlay.ActivePolygonImagePoints!;
            for (int i = 0; i < topLeftPoly.Length; i++)
                Assert(topLeftPts[i] == topLeftPoly[i], $"P1-01 top-left clamped point[{i}] must remain at {topLeftPoly[i]}, got {topLeftPts[i]}");
            Console.WriteLine($"  [INFO] P1-01 boundary clamp: right/bottom -> {clamped}, left/top -> {topLeft}; polygon points synchronized");
        }
        finally
        {
            CloseOverlaySafe(overlay);
            CloseOverlaySafe(clampOverlay);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // P1-02 文字编辑态右键：框内保留原生菜单；框外提交；空文本清草稿；Esc 丢弃
    // =====================================================================
    private static void TestReviewP1_02_TextEditingRightClickAndEsc()
    {
        EnsureScreenAtLeast(1700, 1050, "P1-02 text editing right click");
        var settings = new AppSettings();
        var export = new ImageExportService();
        CapturedDesktop desktop = CreateUiDesktop();
        CaptureOverlayWindow? overlay = null;
        try
        {
            overlay = ShowOverlay(desktop, settings, export);
            object o = overlay;
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            EnsureForeground(hwnd);
            CanvasDrag(overlay, 40, 40, 1640, 990, steps: 14);
            Pump(180);
            Assert(GetField<object>(o, "_state").ToString() == "Selected", "P1-02 selection drag must enter Selected");
            AnnotationEngine engine = GetField<AnnotationEngine>(o, "_engine");

            // ---- 进入文字编辑并输入 ----
            WpfKey(overlay, Key.D6);
            Assert(GetField<AnnotationToolKind>(o, "_activeTool") == AnnotationToolKind.Text, "P1-02 D6 must activate Text tool");
            CanvasClick(overlay, 260, 180);
            Pump(120);
            Assert(GetField<bool>(o, "_isEditingText"), "P1-02 clicking with Text tool must enter editing state");
            EnsureForeground(hwnd);
            TypeText("Hello ZZsnap");
            Pump(120);

            // 1) 右键点在 InlineTextBox 内部：不提交、不拦截，留给原生菜单
            var insideArgs = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            SetTestMousePosition(overlay, ImageToDip(overlay, 275, 195));
            overlay.InlineTextBox.RaiseEvent(insideArgs);
            Pump(80);
            Assert(!insideArgs.Handled, "P1-02 right click inside InlineTextBox must NOT be handled (native text menu must remain available)");
            Assert(GetField<bool>(o, "_isEditingText"), "P1-02 right click inside InlineTextBox must not cancel text editing");
            Assert(engine.Items.Count == 0, "P1-02 right click inside InlineTextBox must not commit the draft annotation");

            // 2) 右键点在框外：提交文字但不退出截图
            var outsideArgs = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            SetTestMousePosition(overlay, ImageToDip(overlay, 90, 90));
            overlay.RootGrid.RaiseEvent(outsideArgs);
            Pump(140);
            Assert(outsideArgs.Handled, "P1-02 right click outside text box must be handled after committing edit");
            Assert(!GetField<bool>(o, "_isEditingText"), "P1-02 right click outside text box must exit editing state");
            Assert(engine.Items.Count == 1, $"P1-02 right click outside must commit exactly one text annotation, got {engine.Items.Count}");
            Assert(overlay.IsVisible && overlay.Result.Action != CaptureResultAction.Copied, $"P1-02 right click commit must not close overlay; visible={overlay.IsVisible}, action={overlay.Result.Action}");

            // 3) 重进编辑、不输入任何文字直接点外侧：空文本提交必须清掉草稿
            int itemsBeforeEmpty = engine.Items.Count;
            CanvasClick(overlay, 420, 360);
            Pump(100);
            Assert(GetField<bool>(o, "_isEditingText"), "P1-02 second click with Text tool must start a new edit draft");
            CanvasClick(overlay, 90, 90);
            Pump(120);
            Assert(!GetField<bool>(o, "_isEditingText"), "P1-02 outside click must commit/clear empty text editing");
            Assert(engine.Items.Count == itemsBeforeEmpty, $"P1-02 empty text commit must not add annotation; before={itemsBeforeEmpty} after={engine.Items.Count}");

            // 4) 重进编辑输入文字后 Esc：取消并丢弃草稿
            CanvasClick(overlay, 430, 370);
            Pump(100);
            Assert(GetField<bool>(o, "_isEditingText"), "P1-02 third click must start edit for Esc cancellation");
            EnsureForeground(hwnd);
            TypeText("DiscardMe");
            Pump(100);
            WpfKey(overlay, Key.Escape);
            Pump(140);
            Assert(!GetField<bool>(o, "_isEditingText"), "P1-02 Esc must cancel text editing state");
            Assert(engine.Items.Count == itemsBeforeEmpty, $"P1-02 Esc must discard draft text without adding annotation; before={itemsBeforeEmpty} after={engine.Items.Count}");
            Console.WriteLine("  [INFO] P1-02 text right-click: inside InlineTextBox unhandled/editing preserved; outside commits 1 item and keeps overlay; empty submit adds 0; Esc discards draft");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            CloseOverlaySafe(overlay);
        }
    }

    // =====================================================================
    // P1-03 文字编辑态双击选区空白：提交文字但不触发 CompleteFromDoubleClick
    // =====================================================================
    private static void TestReviewP1_03_TextEditingDoubleClickSuppress()
    {
        EnsureScreenAtLeast(1700, 1050, "P1-03 text editing double click");
        using var clipboardScope = new ClipboardScope();
        var settings = new AppSettings();
        var export = new ImageExportService();
        CapturedDesktop desktop = CreateUiDesktop();
        CaptureOverlayWindow? overlay = null;
        try
        {
            overlay = ShowOverlay(desktop, settings, export);
            object o = overlay;
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            CanvasDrag(overlay, 40, 40, 1640, 990, steps: 14);
            Pump(180);
            Assert(GetField<object>(o, "_state").ToString() == "Selected", "P1-03 initial selection drag must enter Selected");
            AnnotationEngine engine = GetField<AnnotationEngine>(o, "_engine");

            WpfKey(overlay, Key.D6);
            CanvasClick(overlay, 300, 220);
            Pump(120);
            Assert(GetField<bool>(o, "_isEditingText"), "P1-03 Text tool click must enter text editing");
            EnsureForeground(hwnd);
            TypeText("Hello");
            Pump(120);

            // 第一次单击空白处：提交文字 + 抑制随后的双击完成
            CanvasClick(overlay, 90, 90, 1);
            Pump(100);
            Assert(!GetField<bool>(o, "_isEditingText"), "P1-03 outside single click must commit and exit editing");
            Assert(engine.Items.Count == 1, $"P1-03 outside click must commit the typed text, got {engine.Items.Count} items");
            // 紧接着的双击（同一位置、仍在双击时间窗内）只应被消耗，不得完成截图
            CanvasClick(overlay, 90, 90, 2);
            Pump(120);
            Assert(overlay.IsVisible, "P1-03 immediate double click after text commit must not close overlay");
            Assert(overlay.Result.Action != CaptureResultAction.Copied, $"P1-03 immediate double click must not trigger CompleteFromDoubleClick, got action={overlay.Result.Action}");
            Assert(!GetField<bool>(o, "_isEditingText"), "P1-03 suppressed double click must not re-enter text editing");

            // 等待双击抑制窗口过期，切回 None 工具，再次正常双击选区内部应完成截图
            Pump(Forms.SystemInformation.DoubleClickTime + 350);
            WpfKey(overlay, Key.D6);
            Pump(80);
            Assert(GetField<AnnotationToolKind>(o, "_activeTool") == AnnotationToolKind.None,
                $"P1-03 D6 toggling off Text must return active tool to None, got {GetField<AnnotationToolKind>(o, "_activeTool")}");
            CanvasClick(overlay, 500, 420, 2);
            PumpUntil(() => overlay.Result.Action == CaptureResultAction.Copied, 5000, "P1-03 later double click completes capture");
            Assert(!overlay.IsVisible || GetField<object>(o, "_state").ToString() == "Completed" || overlay.Result.Action == CaptureResultAction.Copied,
                "P1-03 completion should be represented by Copied result");
            Console.WriteLine("  [INFO] P1-03 text edit double-click suppression: immediate double-click ignored (overlay stayed open), subsequent double-click after timeout completed (Copied)");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            CloseOverlaySafe(overlay);
        }
    }

    // =====================================================================
    // P1-04 PinWindow 悬停胶囊不可见/淡出中/目标 0 时按钮区域不可点击
    // =====================================================================
    private static void TestReviewP1_04_PinHoverBarInvisibleHitTest()
    {
        using var clipboardScope = new ClipboardScope();
        const string sentinel = "ZZsnap_P1_04_sentinel";
        Clipboard.SetText(sentinel);
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ZZsnap_ReviewP1_04_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settings = new AppSettings { DefaultSaveDirectory = tempDir, DefaultSaveFormat = SaveImageFormat.Png };
        const int W = 320, H = 220;
        int editCount = 0;
        var pin = new MouseTestPinWindow(CreateSolidBitmap(W, H, 70, 84, 98), new PhysicalRect(420, 260, W, H), new ImageExportService(), settings,
            onEditRequested: _ => editCount++);
        try
        {
            Assert(PinHoverToolbarLayout.TryCompute(W, H, out PinHoverToolbarGeometry layout), "P1-04 hover layout must compute for 320x220 pin");
            int[] buttons = { PinHoverToolbarLayout.EditButtonIndex, PinHoverToolbarLayout.CopyButtonIndex, PinHoverToolbarLayout.CloseButtonIndex };

            void AssertInvisibleButtonsInert(string scenario)
            {
                foreach (int idx in buttons)
                {
                    int bx = (int)Math.Round(layout.GetButtonCenterX(idx));
                    int by = (int)Math.Round(layout.GetButtonCenterY(idx));
                    int hit = ReviewHitTestHoverButton(pin, bx, by);
                    Assert(hit == -1, $"P1-04[{scenario}] HitTestHoverButton must return -1 for button {idx}, got {hit}");
                    ReviewSetField(pin, "_lastLeftDownTimestamp", 0L);
                    pin.SimulateMouseDown(bx, by);
                    pin.SimulateMouseUp(bx, by);
                    Assert(editCount == 0, $"P1-04[{scenario}] clicking hidden Edit button must not trigger edit; count={editCount}");
                    Assert(Clipboard.GetText() == sentinel, $"P1-04[{scenario}] clicking hidden Copy button must not overwrite clipboard");
                    Assert(!GetField<bool>(pin, "_closed"), $"P1-04[{scenario}] clicking hidden Close button must not close pin");
                }
            }

            // 1) alpha=0
            pin.SetHoverStateForTest(0f, -1);
            AssertInvisibleButtonsInert("alpha=0");

            // 2) alpha < 0.5
            pin.SetHoverStateForTest(0.4f, PinHoverToolbarLayout.CopyButtonIndex);
            AssertInvisibleButtonsInert("alpha=0.4");

            // 3) alpha >= 0.5 但 target = 0（正在淡出，目标不可见）
            pin.SetHoverStateForTest(0.8f, PinHoverToolbarLayout.CopyButtonIndex);
            ReviewSetField(pin, "_targetHoverAlpha", 0f);
            AssertInvisibleButtonsInert("target=0");

            // 4) 按下 Copy 后胶囊淡出跌破阈值再松开：不得触发复制
            pin.SetHoverStateForTest(1f, PinHoverToolbarLayout.CopyButtonIndex, PinHoverToolbarLayout.CopyButtonIndex);
            int copyX = (int)Math.Round(layout.GetButtonCenterX(PinHoverToolbarLayout.CopyButtonIndex));
            int copyY = (int)Math.Round(layout.GetButtonCenterY(PinHoverToolbarLayout.CopyButtonIndex));
            ReviewSetField(pin, "_lastLeftDownTimestamp", 0L);
            pin.SimulateMouseDown(copyX, copyY);
            Assert(GetField<int>(pin, "_pressedButtonIndex") == PinHoverToolbarLayout.CopyButtonIndex,
                $"P1-04 press-fade setup: Copy press must arm _pressedButtonIndex={PinHoverToolbarLayout.CopyButtonIndex}, got {GetField<int>(pin, "_pressedButtonIndex")}");
            pin.SetHoverStateForTest(0.4f, PinHoverToolbarLayout.CopyButtonIndex, PinHoverToolbarLayout.CopyButtonIndex);
            pin.SimulateMouseUp(copyX, copyY);
            Assert(Clipboard.GetText() == sentinel, "P1-04 press then fade below threshold then release must NOT copy to clipboard");
            Assert(GetField<int>(pin, "_pressedButtonIndex") == -1, "P1-04 release after fade must clear _pressedButtonIndex");
            Assert(!GetField<bool>(pin, "_closed") && editCount == 0, "P1-04 press/fade/release must not close pin or request edit");
            Console.WriteLine("  [INFO] P1-04 hover gate: alpha=0 / alpha=0.4 / target=0 all HitTest=-1 and inert; press+fade+release no copy");
        }
        finally
        {
            try { pin.Dispose(); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // P1-05 PinWindow 快标已有标注 + 草稿：Undo/Redo 仅取消草稿，不动已提交/重做栈
    // =====================================================================
    private static void TestReviewP1_05_PinQuickUndoRedoDraftIsolation()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ZZsnap_ReviewP1_05_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        ReviewPinWindow? pin = null;
        try
        {
            var settings = new AppSettings { DefaultSaveDirectory = tempDir, DefaultSaveFormat = SaveImageFormat.Png };
            var export = new ImageExportService();
            BitmapSource baseImg = CreateSolidBitmap(320, 220, 90, 100, 110);
            var initial = new List<AnnotationItem>
            {
                new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StrokeColor = Colors.Red, StrokeThickness = 3, StartX = 20, StartY = 20, EndX = 90, EndY = 70 },
                new ShapeAnnotation { ShapeKind = AnnotationToolKind.Ellipse, StrokeColor = Colors.Blue, StrokeThickness = 3, StartX = 120, StartY = 30, EndX = 200, EndY = 100 }
            };
            pin = new ReviewPinWindow(baseImg, new PhysicalRect(120, 120, 320, 220), export, settings, baseImg, initial);
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible && pin.RenderedFrameCount > 0, 5000, "P1-05 pin rendered");
            Pump(180);
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "P1-05 quick undo/redo");

            pin.EnterQuickAnnotateMode();
            Pump(160);
            Assert(pin.IsQuickAnnotating, "P1-05 EnterQuickAnnotateMode must set IsQuickAnnotating");
            AnnotationEngine engine = GetField<AnnotationEngine>(pin, "_quickEngine");
            Assert(engine.Items.Count == 2, $"P1-05 quick engine must load 2 committed annotations, got {engine.Items.Count}");

            BrushAnnotation MakeDraft()
            {
                var d = new BrushAnnotation { StrokeColor = Colors.Red, StrokeThickness = 3 };
                d.Points.Add(new Point(30, 30));
                d.Points.Add(new Point(70, 80));
                return d;
            }

            // ---- 草稿存在时 Undo 只取消草稿 ----
            engine.ActiveDraft = MakeDraft();
            Assert(engine.ActiveDraft is not null, "P1-05 fixture must set ActiveDraft");
            pin.QuickAnnotateUndo();
            Pump(60);
            Assert(engine.ActiveDraft is null, "P1-05 QuickAnnotateUndo with ActiveDraft must cancel the draft");
            Assert(engine.Items.Count == 2, $"P1-05 Undo with draft must keep 2 committed annotations, got {engine.Items.Count}");
            Assert(pin.Annotations.Count == 2, $"P1-05 Undo with draft must keep pin.Annotations count 2, got {pin.Annotations.Count}");

            // ---- 无草稿时 Undo 撤销一条已提交，CanRedo=true ----
            pin.QuickAnnotateUndo();
            Pump(60);
            Assert(engine.Items.Count == 1 && engine.CanRedo, $"P1-05 Undo without draft must remove 1 committed item and enable redo; items={engine.Items.Count}, canRedo={engine.CanRedo}");
            Assert(pin.Annotations.Count == 1, $"P1-05 pin.Annotations must sync to 1 after real undo, got {pin.Annotations.Count}");

            // ---- 有可重做项 + 构造草稿时 Redo 只取消草稿，保留 CanRedo ----
            engine.ActiveDraft = MakeDraft();
            pin.QuickAnnotateRedo();
            Pump(60);
            Assert(engine.ActiveDraft is null, "P1-05 QuickAnnotateRedo with ActiveDraft must cancel the draft");
            Assert(engine.Items.Count == 1, $"P1-05 Redo with draft must not re-apply committed item; items={engine.Items.Count}");
            Assert(engine.CanRedo, "P1-05 Redo with draft must keep CanRedo=true");
            Assert(pin.Annotations.Count == 1, $"P1-05 pin.Annotations must remain 1 after draft-cancel redo, got {pin.Annotations.Count}");

            // ---- 无草稿时 Redo 正常恢复第 2 条 ----
            pin.QuickAnnotateRedo();
            Pump(60);
            Assert(engine.Items.Count == 2 && !engine.CanRedo, $"P1-05 Redo without draft must restore 2 items and clear redo; items={engine.Items.Count}, canRedo={engine.CanRedo}");
            Assert(pin.Annotations.Count == 2, $"P1-05 pin.Annotations must sync to 2 after real redo, got {pin.Annotations.Count}");
            Console.WriteLine("  [INFO] P1-05 quick undo/redo: draft-cancel leaves committed items=2 and redo stack intact; real undo 2->1 (CanRedo), redo 1->2");
        }
        finally
        {
            if (pin is not null)
            {
                try { pin.ExitQuickAnnotateMode(commitActiveDraft: false); } catch { }
                try { pin.Close(); } catch { }
                try { pin.Dispose(); } catch { }
                try { Pump(120); } catch { }
            }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // P1-06 PinWindow 快标 Space 平移态失焦复位 + 无物理按键点击不卡死拖动
    // =====================================================================
    private static void TestReviewP1_06_PinQuickSpacePanResetOnFocusLoss()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ZZsnap_ReviewP1_06_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        ReviewPinWindow? pin = null;
        try
        {
            var settings = new AppSettings { DefaultSaveDirectory = tempDir, DefaultSaveFormat = SaveImageFormat.Png };
            var export = new ImageExportService();
            BitmapSource baseImg = CreateSolidBitmap(320, 220, 90, 100, 110);
            pin = new ReviewPinWindow(baseImg, new PhysicalRect(140, 140, 320, 220), export, settings, baseImg, Array.Empty<AnnotationItem>());
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible && pin.RenderedFrameCount > 0, 5000, "P1-06 pin rendered");
            Pump(180);
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "P1-06 quick Space pan reset");
            pin.EnterQuickAnnotateMode();
            Pump(140);
            Assert(pin.IsQuickAnnotating, "P1-06 must enter quick annotate mode");

            void PressSpaceThenAssertReset(string eventName, Action raise)
            {
                pin.InjectKey(Keys.Space);
                Pump(30);
                Assert(GetField<bool>(pin, "_isSpacePanning"), $"P1-06 Space key must arm _isSpacePanning before {eventName}");
                raise();
                Pump(30);
                Assert(!GetField<bool>(pin, "_isSpacePanning"), $"P1-06 {eventName} must reset _isSpacePanning=false");
            }

            PressSpaceThenAssertReset("OnDeactivate", pin.RaiseDeactivate);
            PressSpaceThenAssertReset("OnLostFocus", pin.RaiseLostFocus);
            PressSpaceThenAssertReset("OnMouseCaptureChanged", pin.RaiseMouseCaptureChanged);

            // 无物理 Space 键，但状态残留：点击画布必须自愈并落笔，而不是进入窗口拖动
            ReviewSetField(pin, "_isSpacePanning", true);
            pin.CaptionDragRequests = 0;
            pin.SimulateLeftDown(160, 110);
            Assert(!GetField<bool>(pin, "_isSpacePanning"), "P1-06 quick mode click with stale Space state and no physical key must reset _isSpacePanning");

            // 在按压期间移动一点再抬起，模拟正常绘制而非拖动窗口
            pin.SimulateLeftUp(180, 130);
            Pump(80);
            Assert(!GetField<bool>(pin, "_isSpacePanning"), "P1-06 after stale-state click stroke _isSpacePanning must stay false");
            Assert(!GetField<bool>(pin, "_isQuickDrawing"), "P1-06 quick stroke must finish on mouse up (not stuck drawing)");
            Assert(pin.CaptionDragRequests == 0, $"P1-06 stale Space with no physical key must never request HT_CAPTION drag, got {pin.CaptionDragRequests}");
            Console.WriteLine("  [INFO] P1-06 quick Space pan: Deactivate/LostFocus/CaptureChanged each reset _isSpacePanning; stale state click resets and draws (CaptionDragRequests=0)");
        }
        finally
        {
            if (pin is not null)
            {
                try { pin.ExitQuickAnnotateMode(commitActiveDraft: false); } catch { }
                try { pin.Close(); } catch { }
                try { pin.Dispose(); } catch { }
                try { Pump(120); } catch { }
            }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // P1-07 拼接链式 NoMatch 重同步 + Driver 连续 5 次 NoMatch 自动 Paused
    // =====================================================================
    private static void TestReviewP1_07_StitchResyncAndDriverNoMatchPause()
    {
        const int W = 640, H = 420, PAGE_H = 3000;
        byte[] page = P1MakeTexturePage(W, PAGE_H, 1201);

        // A(0) -> B(360, 大跨步造成 NoMatch) -> C(540, 与 B 重叠) => 重同步恢复且不丢段
        var stitcher = new VerticalImageStitcher(30000);
        var rA = stitcher.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 0, H));
        Assert(rA.Status == StitchFrameStatus.Initialized && stitcher.TotalHeight == 420, $"P1-07 A expected Initialized/420, got {rA.Status}/{stitcher.TotalHeight}");
        var rB = stitcher.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 360, H));
        Assert(rB.Status == StitchFrameStatus.NoMatch, $"P1-07 B(offset=360) must be NoMatch, got {rB.Status} matchError={rB.MatchError:F3}");
        Assert(stitcher.TotalHeight == 420, $"P1-07 NoMatch must not grow height before resync, got {stitcher.TotalHeight}");
        var rC = stitcher.AppendFrame(P1FrameFromPage(page, W, PAGE_H, 540, H));
        Assert(rC.Status == StitchFrameStatus.Appended, $"P1-07 C(offset=540, overlaps B) must resync and append, got {rC.Status} matchError={rC.MatchError:F3}");
        Assert(stitcher.TotalHeight == 960, $"P1-07 chain resync must produce 960 rows (A 420 + B new 360 + C new 180), got {stitcher.TotalHeight}");
        Assert(rC.DeltaY == 540, $"P1-07 resync reported delta must equal 540 (360+180), got {rC.DeltaY}");
        BitmapSource resyncFinal = stitcher.BuildFinalBitmap();
        Assert(resyncFinal.PixelWidth == W && resyncFinal.PixelHeight == 960, $"P1-07 resync final must be 640x960, got {resyncFinal.PixelWidth}x{resyncFinal.PixelHeight}");
        byte[] resyncPx = ReadBgra(resyncFinal);
        double resyncMad = P1MeanAbsDiff(resyncPx, page, W, 960, 0, W, 0, 960);
        Assert(resyncMad < 1.0, $"P1-07 resynced output rows 0..959 must match ground-truth page without gaps/duplication, MAD={resyncMad:F4}");
        Console.WriteLine($"  [INFO] P1-07 stitcher chain resync A0->B360(NoMatch)->C540: Appended delta={rC.DeltaY}, height=960, MAD={resyncMad:F4}");

        // Driver: 连续 5 次 NoMatch 自动 Paused + 提示文案 + 停止发滚轮
        var bounds = new PhysicalRect(100, 100, 640, 420);
        var noMatchFake = new ReviewNoMatchCapture(640, 420, bounds);
        var states = new ConcurrentQueue<ScrollCaptureProgress>();
        var pauseTcs = new TaskCompletionSource<ScrollCaptureProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var driver = new ScrollCaptureDriver(noMatchFake, noMatchFake))
        {
            driver.ProgressChanged += p =>
            {
                states.Enqueue(p);
                if (p.State == ScrollCaptureState.Paused)
                    pauseTcs.TrySetResult(p);
            };
            driver.StartAuto(bounds, new ScrollCaptureOptions
            {
                MaxHeight = 30000,
                MaxFrames = 30,
                StepDelayMs = 25,
                WheelNotchesPerStep = 1,
                ConsecutiveUnchangedThreshold = 3
            });
            PumpUntil(() => pauseTcs.Task.IsCompleted, 8000, "P1-07 driver 5 consecutive NoMatch pauses");
            ScrollCaptureProgress pausedProgress = pauseTcs.Task.GetAwaiter().GetResult();
            Assert(pausedProgress.State == ScrollCaptureState.Paused, $"P1-07 after 5 NoMatch driver must enter Paused, got {pausedProgress.State}");
            Assert(pausedProgress.StatusText.Contains("未找到稳定重叠区域", StringComparison.Ordinal) && pausedProgress.StatusText.Contains("已暂停", StringComparison.Ordinal),
                $"P1-07 Paused status text must explain NoMatch + pause, got '{pausedProgress.StatusText}'");
            int wheelsAtPause = noMatchFake.WheelCount;
            int framesAtPause = pausedProgress.FrameCount;
            Pump(220);
            Assert(noMatchFake.WheelCount == wheelsAtPause, $"P1-07 Paused must stop wheel injection, before={wheelsAtPause} after={noMatchFake.WheelCount}");
            Assert(states.All(p => p.State != ScrollCaptureState.Completed && p.State != ScrollCaptureState.Faulted),
                "P1-07 NoMatch pause must not emit Completed/Faulted");
            Console.WriteLine($"  [INFO] P1-07 driver NoMatch: paused at frames={framesAtPause}, wheelCount locked at {wheelsAtPause}; text='{pausedProgress.StatusText}'");
        }
    }

    // =====================================================================
    // P1-08 Driver Pause/Resume 恢复正确模式（ManualMonitoring vs AutoScrolling）
    // =====================================================================
    private static void TestReviewP1_08_DriverPauseResumeModes()
    {
        var bounds = new PhysicalRect(100, 100, 640, 420);

        // ---- Manual: StartManual -> Pause -> Resume 仍为 ManualMonitoring 且 wheelCount==0 ----
        var manualFake = new P1FakeScrollTransport(640, 420, 2400, 1408, autoAdvance: false);
        ScrollCaptureProgress? manualLast = null;
        using (var driver = new ScrollCaptureDriver(manualFake, manualFake))
        {
            driver.ProgressChanged += p => manualLast = p;
            driver.StartManual(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 40, StepDelayMs = 30, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 });
            PumpUntil(() => manualLast?.State == ScrollCaptureState.ManualMonitoring, 4000, "P1-08 manual started");
            driver.Pause();
            PumpUntil(() => manualLast?.State == ScrollCaptureState.Paused, 3000, "P1-08 manual paused");
            driver.Resume();
            PumpUntil(() => manualLast?.State == ScrollCaptureState.ManualMonitoring, 3000, "P1-08 manual resumed");
            Pump(120);
            Assert(manualLast!.State == ScrollCaptureState.ManualMonitoring, $"P1-08 manual Resume must restore ManualMonitoring, got {manualLast.State}");
            Assert(manualFake.WheelCount == 0, $"P1-08 manual mode must never inject wheel, got {manualFake.WheelCount}");
            driver.Cancel();
            Console.WriteLine("  [INFO] P1-08 manual: ManualMonitoring -> Paused -> ManualMonitoring, wheelCount=0");
        }

        // ---- Auto: StartAuto -> Pause -> Resume 恢复 AutoScrolling ----
        var autoFake = new P1FakeScrollTransport(640, 420, 3000, 1409, step: 60);
        ScrollCaptureProgress? autoLast = null;
        using (var driver = new ScrollCaptureDriver(autoFake, autoFake))
        {
            driver.ProgressChanged += p => autoLast = p;
            driver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 60, StepDelayMs = 120, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 });
            PumpUntil(() => autoLast?.State == ScrollCaptureState.AutoScrolling, 3000, "P1-08 auto started");
            driver.Pause();
            PumpUntil(() => autoLast?.State == ScrollCaptureState.Paused, 3000, "P1-08 auto paused");
            int wheelsPaused = autoFake.WheelCount;
            driver.Resume();
            PumpUntil(() => autoLast?.State == ScrollCaptureState.AutoScrolling, 3000, "P1-08 auto resumed");
            PumpUntil(() => autoFake.WheelCount > wheelsPaused, 3000, "P1-08 auto resumed wheel injection");
            Assert(autoLast!.State == ScrollCaptureState.AutoScrolling, $"P1-08 auto Resume must restore AutoScrolling, got {autoLast.State}");
            driver.Cancel();
            Console.WriteLine($"  [INFO] P1-08 auto: AutoScrolling -> Paused (wheels={wheelsPaused}) -> AutoScrolling (wheels={autoFake.WheelCount})");
        }
    }

    // =====================================================================
    // P1-09 Progress.Sequence 单调递增 + 窗口低序号旧进度不得覆盖 Paused/Completed/Failed
    // =====================================================================
    private static void TestReviewP1_09_ProgressSequenceAndWindowStaleGuard()
    {
        // ---- Driver 发出的 Progress.Sequence 严格递增 ----
        var bounds = new PhysicalRect(100, 100, 640, 420);
        var fake = new P1FakeScrollTransport(640, 420, 1300, 1509, step: 120);
        var seqs = new List<long>();
        int completed = 0;
        long completedSeq = -1;
        long lastProgressSeq = -1;
        using (var driver = new ScrollCaptureDriver(fake, fake))
        {
            driver.ProgressChanged += p => { lock (seqs) { seqs.Add(p.Sequence); lastProgressSeq = p.Sequence; } };
            driver.Completed += (_, p) => { completedSeq = p.Sequence; Interlocked.Increment(ref completed); };
            driver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 40, StepDelayMs = 25, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = 3 });
            PumpUntil(() => Volatile.Read(ref completed) > 0, 7000, "P1-09 driver sequence run completes");
            Assert(seqs.Count >= 3, $"P1-09 driver must emit multiple sequenced progress events, got {seqs.Count}");
            for (int i = 1; i < seqs.Count; i++)
                Assert(seqs[i] > seqs[i - 1], $"P1-09 ProgressChanged Sequence must strictly increase: index {i - 1}->{i} had {seqs[i - 1]}->{seqs[i]}");
            Assert(completedSeq > 0 && completedSeq == lastProgressSeq,
                $"P1-09 Completed must carry the same sequence as its final ProgressChanged broadcast; completed={completedSeq}, lastProgress={lastProgressSeq}");
            Console.WriteLine($"  [INFO] P1-09 driver monotonic ProgressChanged sequences: [{string.Join(", ", seqs)}]; Completed seq={completedSeq}");
        }

        ScrollCaptureProgress MakeProgress(ScrollCaptureState state, long sequence, string status = "test") =>
            new(state, StitchFrameStatus.Appended, 640, 420, (int)Math.Max(1, sequence), 0, status, null, sequence);

        // ---- Paused 不被较低序号 AutoScrolling 覆盖 ----
        var pausedFake = new P1FakeScrollTransport(640, 420, 1000, 1510);
        var pausedDriver = new ScrollCaptureDriver(pausedFake, pausedFake);
        ScrollCaptureWindow? pausedWin = null;
        try
        {
            pausedWin = new ScrollCaptureWindow(bounds, pausedDriver, new ScrollCaptureOptions(), isDarkTheme: true, autoStart: false);
            InvokeWindowApply(pausedWin, "ApplyProgress", MakeProgress(ScrollCaptureState.Paused, 6, "已暂停"));
            Assert(pausedWin.LastProgress?.State == ScrollCaptureState.Paused && pausedWin.LastProgress.Sequence == 6,
                $"P1-09 setup Paused seq=6 expected, got {pausedWin.LastProgress?.State}/{pausedWin.LastProgress?.Sequence}");
            InvokeWindowApply(pausedWin, "ApplyProgress", MakeProgress(ScrollCaptureState.AutoScrolling, 5, "旧自动滚动"));
            Assert(pausedWin.LastProgress!.State == ScrollCaptureState.Paused && pausedWin.LastProgress.Sequence == 6,
                $"P1-09 stale lower-sequence AutoScrolling must NOT overwrite Paused; got state={pausedWin.LastProgress.State} seq={pausedWin.LastProgress.Sequence}");
            InvokeWindowApply(pausedWin, "ApplyProgress", MakeProgress(ScrollCaptureState.AutoScrolling, 3, "更旧自动滚动"));
            Assert(pausedWin.LastProgress!.State == ScrollCaptureState.Paused && pausedWin.LastProgress.Sequence == 6,
                "P1-09 even older AutoScrolling must be ignored while Paused");
        }
        finally
        {
            try { pausedWin?.Close(); } catch { }
            try { pausedDriver.Dispose(); } catch { }
        }

        // ---- Completed 不被较低序号 AutoScrolling 覆盖 ----
        var compFake = new P1FakeScrollTransport(640, 420, 1000, 1511);
        var compDriver = new ScrollCaptureDriver(compFake, compFake);
        ScrollCaptureWindow? compWin = null;
        try
        {
            compWin = new ScrollCaptureWindow(bounds, compDriver, new ScrollCaptureOptions(), isDarkTheme: true, autoStart: false);
            BitmapSource finalBmp = CreateSolidBitmap(640, 420, 11, 22, 33);
            InvokeWindowApply(compWin, "ApplyProgress", MakeProgress(ScrollCaptureState.AutoScrolling, 10, "自动滚动"));
            InvokeWindowApply(compWin, "ApplyCompleted", finalBmp, MakeProgress(ScrollCaptureState.Completed, 11, "采集完成"));
            Assert(compWin.IsCaptureFinished && ReferenceEquals(compWin.FinalImage, finalBmp) && compWin.LastProgress?.State == ScrollCaptureState.Completed && compWin.LastProgress.Sequence == 11,
                $"P1-09 setup Completed seq=11 expected, got finished={compWin.IsCaptureFinished} finalNull={compWin.FinalImage is null} state={compWin.LastProgress?.State} seq={compWin.LastProgress?.Sequence}");
            InvokeWindowApply(compWin, "ApplyProgress", MakeProgress(ScrollCaptureState.AutoScrolling, 8, "旧自动滚动"));
            Assert(compWin.LastProgress!.State == ScrollCaptureState.Completed && compWin.LastProgress.Sequence == 11,
                $"P1-09 lower-sequence AutoScrolling must NOT overwrite Completed; got state={compWin.LastProgress.State} seq={compWin.LastProgress.Sequence}");
            Assert(compWin.IsCaptureFinished && ReferenceEquals(compWin.FinalImage, finalBmp), "P1-09 stale progress must not clear FinalImage/finished flag");
        }
        finally
        {
            try { compWin?.Close(); } catch { }
            try { compDriver.Dispose(); } catch { }
        }

        // ---- Failed 不被较低序号 AutoScrolling 覆盖 ----
        var failFake = new P1FakeScrollTransport(640, 420, 1000, 1512);
        var failDriver = new ScrollCaptureDriver(failFake, failFake);
        ScrollCaptureWindow? failWin = null;
        try
        {
            failWin = new ScrollCaptureWindow(bounds, failDriver, new ScrollCaptureOptions(), isDarkTheme: true, autoStart: false);
            InvokeWindowApply(failWin, "ApplyProgress", MakeProgress(ScrollCaptureState.AutoScrolling, 20, "自动滚动"));
            InvokeWindowApply(failWin, "ApplyFaulted", "采集失败测试", 21L);
            Assert(GetField<bool>(failWin, "_captureFaulted"), "P1-09 setup ApplyFaulted must set _captureFaulted=true");
            long afterFaultSeq = GetField<long>(failWin, "_lastAppliedProgressSequence");
            string afterFaultState = GetField<ScrollCaptureState>(failWin, "_lastAppliedProgressState").ToString();
            InvokeWindowApply(failWin, "ApplyProgress", MakeProgress(ScrollCaptureState.AutoScrolling, 18, "旧自动滚动"));
            Assert(GetField<bool>(failWin, "_captureFaulted"), "P1-09 stale AutoScrolling after Faulted must keep _captureFaulted=true");
            Assert(GetField<long>(failWin, "_lastAppliedProgressSequence") == afterFaultSeq && GetField<ScrollCaptureState>(failWin, "_lastAppliedProgressState").ToString() == afterFaultState,
                $"P1-09 Faulted state/sequence must not be overwritten by lower-sequence AutoScrolling; got seq={GetField<long>(failWin, "_lastAppliedProgressSequence")} state={GetField<ScrollCaptureState>(failWin, "_lastAppliedProgressState")}");
            Assert(failWin.LastProgress!.State == ScrollCaptureState.AutoScrolling && failWin.LastProgress.Sequence == 20,
                $"P1-09 Faulted last progress should remain the accepted seq=20 AutoScrolling progress, got {failWin.LastProgress.State}/{failWin.LastProgress.Sequence}");
        }
        finally
        {
            try { failWin?.Close(); } catch { }
            try { failDriver.Dispose(); } catch { }
        }
        Console.WriteLine("  [INFO] P1-09 stale guards: low-seq AutoScrolling ignored for Paused(6), Completed(11), Faulted(21)");
    }

    private static void InvokeWindowApply(ScrollCaptureWindow win, string methodName, params object[] args)
    {
        Type[]? argTypes = args.Length == 2 && args[0] is BitmapSource && args[1] is ScrollCaptureProgress
            ? new[] { typeof(BitmapSource), typeof(ScrollCaptureProgress) }
            : args.Length == 2 && args[0] is string
                ? new[] { typeof(string), typeof(long) }
                : new[] { typeof(ScrollCaptureProgress) };
        MethodInfo? mi = typeof(ScrollCaptureWindow).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic, null, argTypes, null);
        if (mi is null) throw new Exception($"ScrollCaptureWindow.{methodName}({string.Join(",", argTypes.Select(t => t.Name))}) not found");
        mi.Invoke(win, args);
    }

    // =====================================================================
    // P1-10 低纹理 IsLowTexture 标记 + Driver 连续纯色不提前触底、有纹理单页仍收敛
    // =====================================================================
    private static void TestReviewP1_10_LowTextureUnchangedAndBottomBehavior()
    {
        const int W = 640, H = 420;
        byte[] solidFrame = new byte[W * H * 4];
        for (int i = 0; i < solidFrame.Length; i += 4)
        {
            solidFrame[i] = 21;
            solidFrame[i + 1] = 42;
            solidFrame[i + 2] = 63;
            solidFrame[i + 3] = 255;
        }
        byte[] lowTextureFrame = new byte[W * H * 4];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                byte v = (byte)(100 + ((x + y) & 1));
                lowTextureFrame[i] = v;
                lowTextureFrame[i + 1] = v;
                lowTextureFrame[i + 2] = v;
                lowTextureFrame[i + 3] = 255;
            }
        }

        // ---- Stitcher: 纯色/低纹理重复帧必须标记 IsLowTexture=true ----
        var solidStitcher = new VerticalImageStitcher(30000);
        var s0 = solidStitcher.AppendFrame(new CapturedFramePixels(W, H, W * 4, (byte[])solidFrame.Clone()));
        Assert(s0.Status == StitchFrameStatus.Initialized, $"P1-10 solid first frame expected Initialized, got {s0.Status}");
        for (int k = 1; k <= 3; k++)
        {
            var sr = solidStitcher.AppendFrame(new CapturedFramePixels(W, H, W * 4, (byte[])solidFrame.Clone()));
            Assert(sr.Status == StitchFrameStatus.Unchanged, $"P1-10 solid repeat {k} must be Unchanged, got {sr.Status}");
            Assert(sr.IsLowTexture, $"P1-10 solid Unchanged repeat {k} must have IsLowTexture=true");
        }
        var lowStitcher = new VerticalImageStitcher(30000);
        var l0 = lowStitcher.AppendFrame(new CapturedFramePixels(W, H, W * 4, (byte[])lowTextureFrame.Clone()));
        Assert(l0.Status == StitchFrameStatus.Initialized, $"P1-10 low-texture first frame expected Initialized, got {l0.Status}");
        var l1 = lowStitcher.AppendFrame(new CapturedFramePixels(W, H, W * 4, (byte[])lowTextureFrame.Clone()));
        Assert(l1.Status == StitchFrameStatus.Unchanged && l1.IsLowTexture, $"P1-10 low-texture repeat must be Unchanged + IsLowTexture=true, got {l1.Status}/{l1.IsLowTexture}");

        // ---- Driver: 连续纯色低纹理达到 3 帧不提前 Completed，按加严阈值 12 收敛 ----
        var bounds = new PhysicalRect(100, 100, W, H);
        var solidCapture = new ReviewSolidCapture(W, H);
        var solidProgress = new ConcurrentQueue<ScrollCaptureProgress>();
        int solidCompleted = 0;
        ScrollCaptureProgress? solidCompletedProgress = null;
        int th = 3;
        using (var driver = new ScrollCaptureDriver(solidCapture, solidCapture))
        {
            driver.ProgressChanged += p => solidProgress.Enqueue(p);
            driver.Completed += (_, p) => { solidCompletedProgress = p; Interlocked.Increment(ref solidCompleted); };
            driver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 60, StepDelayMs = 12, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = th });
            PumpUntil(() => Volatile.Read(ref solidCompleted) > 0, 8000, "P1-10 low-texture driver eventually completes");
            Pump(80);
            Assert(Volatile.Read(ref solidCompleted) == 1, $"P1-10 solid driver must complete exactly once at hardened threshold, got {solidCompleted}");
            var snapshot = solidProgress.ToArray();
            Assert(snapshot.Any(p => p.State == ScrollCaptureState.AutoScrolling && p.LastFrameStatus == StitchFrameStatus.Unchanged && p.UnchangedStreak >= th && p.UnchangedStreak < 12),
                $"P1-10 solid driver must NOT treat 3 unchanged low-texture frames as bottom; progress streaks=[{string.Join(",", snapshot.Select(p => p.UnchangedStreak + ":" + p.State))}]");
            Assert(solidCompletedProgress is not null && solidCompletedProgress!.UnchangedStreak >= 12,
                $"P1-10 solid driver must only complete after hardened 12-frame streak, got {solidCompletedProgress?.UnchangedStreak}");
            Assert(solidCapture.WheelCount > 0, "P1-10 solid driver should continue scrolling before hardened threshold");
        }

        // ---- Driver: 有纹理单页到底仍按预期快速收敛 Completed ----
        var texturedFake = new P1FakeScrollTransport(W, H, H, 1610, step: 180, autoAdvance: true);
        int texturedCompleted = 0;
        ScrollCaptureProgress? texturedLast = null;
        using (var driver = new ScrollCaptureDriver(texturedFake, texturedFake))
        {
            driver.ProgressChanged += p => texturedLast = p;
            driver.Completed += (_, p) => { texturedLast = p; Interlocked.Increment(ref texturedCompleted); };
            driver.StartAuto(bounds, new ScrollCaptureOptions { MaxHeight = 30000, MaxFrames = 40, StepDelayMs = 15, WheelNotchesPerStep = 1, ConsecutiveUnchangedThreshold = th });
            PumpUntil(() => Volatile.Read(ref texturedCompleted) > 0, 6000, "P1-10 textured single page completes");
            Pump(80);
            Assert(Volatile.Read(ref texturedCompleted) == 1, $"P1-10 textured single page must complete once, got {texturedCompleted}");
            Assert(texturedLast is not null && texturedLast!.State == ScrollCaptureState.Completed && texturedLast.UnchangedStreak >= th,
                $"P1-10 textured single page should converge with Completed and >= {th} unchanged frames, got {texturedLast?.State}/{texturedLast?.UnchangedStreak}");
        }
        Console.WriteLine($"  [INFO] P1-10 low texture: stitcher flags IsLowTexture=true; solid driver completes at streak={solidCompletedProgress?.UnchangedStreak} (>=12); textured single-page completes at streak={texturedLast?.UnchangedStreak}");
    }

    // =====================================================================
    // P1-11 滚动条净化（body 右缘滑块区为静止轨道底色）+ 无滚动条/同步右缘像素保留
    // =====================================================================
    private static void TestReviewP1_11_ScrollbarScrubAndNoScrollbarPreservation()
    {
        const int W = 640, TOP = 60, BOTTOM = 48, HS = 480, STRIDE = W * 4;
        const int CONTENT_H = 1080, VIEW = HS - TOP - BOTTOM;
        byte[] content = P1MakeTexturePage(W, CONTENT_H, 1711);
        byte[] topBar = P1MakeBarPattern(W, TOP, 0);
        byte[] bottomBar = P1MakeBarPattern(W, BOTTOM, 1);
        int[] offsets = { 0, 180, 420, 708 };

        byte[] BuildFrame(int frameIndex, int offset, int thumbY)
        {
            byte[] f = new byte[STRIDE * HS];
            for (int r = 0; r < TOP; r++) Buffer.BlockCopy(topBar, r * STRIDE, f, r * STRIDE, STRIDE);
            for (int r = 0; r < VIEW; r++)
            {
                int dstRow = TOP + r;
                Buffer.BlockCopy(content, (offset + r) * STRIDE, f, dstRow * STRIDE, STRIDE);
                for (int x = W - 14; x < W - 4; x++)
                {
                    int i = dstRow * STRIDE + x * 4;
                    bool isThumb = (dstRow - TOP) >= thumbY && (dstRow - TOP) < thumbY + 90;
                    f[i] = isThumb ? (byte)(240 - (frameIndex * 13) % 90) : (byte)32;
                    f[i + 1] = isThumb ? (byte)(180 + frameIndex * 7 % 50) : (byte)36;
                    f[i + 2] = isThumb ? (byte)(60 + frameIndex * 11 % 80) : (byte)44;
                    f[i + 3] = 0xFF;
                }
            }
            for (int r = 0; r < BOTTOM; r++) Buffer.BlockCopy(bottomBar, r * STRIDE, f, (TOP + VIEW + r) * STRIDE, STRIDE);
            return f;
        }

        var stitcher = new VerticalImageStitcher(30000);
        for (int i = 0; i < offsets.Length; i++)
        {
            byte[] frame = BuildFrame(i, offsets[i], 10 + i * 22);
            var r = stitcher.AppendFrame(new CapturedFramePixels(W, HS, STRIDE, frame));
            if (i == 0) Assert(r.Status == StitchFrameStatus.Initialized, $"P1-11 frame 0 expected Initialized, got {r.Status}");
            else Assert(r.Status == StitchFrameStatus.Appended, $"P1-11 frame {i} (offset={offsets[i]}) expected Appended, got {r.Status} matchError={r.MatchError:F3}");
        }
        int expectedTotal = TOP + CONTENT_H + BOTTOM;
        Assert(stitcher.TotalHeight == expectedTotal, $"P1-11 sticky scrollbar total expected {expectedTotal}, got {stitcher.TotalHeight}");
        BitmapSource finalBmp = stitcher.BuildFinalBitmap();
        Assert(finalBmp.PixelWidth == W && finalBmp.PixelHeight == expectedTotal, $"P1-11 final bitmap expected {W}x{expectedTotal}, got {finalBmp.PixelWidth}x{finalBmp.PixelHeight}");
        byte[] px = ReadBgra(finalBmp);

        // 顶/底吸顶吸底栏只出现一次
        for (int r = 0; r < TOP; r++)
            Assert(P1ByteEqual(px, topBar, r * STRIDE, r * STRIDE, STRIDE), $"P1-11 top bar row {r} mismatch");
        for (int r = 0; r < BOTTOM; r++)
            Assert(P1ByteEqual(px, bottomBar, (TOP + CONTENT_H + r) * STRIDE, r * STRIDE, STRIDE), $"P1-11 bottom bar row {r} mismatch");

        // 正文每行：滚动条整条矩形区域 [W-14, W-4) 已净化为静止轨道底色；两侧内容逐字节等于 ground truth
        for (int r = 0; r < CONTENT_H; r++)
        {
            int dst = (TOP + r) * STRIDE;
            int src = r * STRIDE;
            Assert(P1ByteEqual(px, content, dst, src, (W - 14) * 4),
                $"P1-11 body row {r} left of scrollbar differs from content");
            for (int x = W - 14; x < W - 4; x++)
            {
                int i = dst + x * 4;
                Assert(px[i] == 32 && px[i + 1] == 36 && px[i + 2] == 44 && px[i + 3] == 255,
                    $"P1-11 body row {r} x={x} scrollbar scrub expected track (32,36,44,255), got ({px[i]},{px[i + 1]},{px[i + 2]},{px[i + 3]})");
            }
            Assert(P1ByteEqual(px, content, dst + (W - 4) * 4, src + (W - 4) * 4, 4 * 4),
                $"P1-11 body row {r} right edge past scrollbar must equal content");
        }
        Console.WriteLine($"  [INFO] P1-11 scrollbar scrub: 4 frames, {expectedTotal} rows; body scrollbar strip [W-14,W-4) fully track color, content + right edge exact");

        // ---- 无滚动条：右缘随主内容同步滚动，整页右缘像素必须完整保留 ----
        const int P_W = 640, P_H = 420, PAGE_H = 840;
        byte[] page = P1MakeTexturePage(P_W, PAGE_H, 1712);
        var plain = new VerticalImageStitcher(30000);
        int[] plainOffsets = { 0, 180, 420 };
        for (int i = 0; i < plainOffsets.Length; i++)
        {
            var r = plain.AppendFrame(P1FrameFromPage(page, P_W, PAGE_H, plainOffsets[i], P_H));
            if (i == 0) Assert(r.Status == StitchFrameStatus.Initialized, $"P1-11 plain frame 0 expected Initialized, got {r.Status}");
            else Assert(r.Status == StitchFrameStatus.Appended, $"P1-11 plain frame {i} expected Appended, got {r.Status}");
        }
        Assert(plain.TotalHeight == PAGE_H, $"P1-11 plain page total expected {PAGE_H}, got {plain.TotalHeight}");
        BitmapSource plainBmp = plain.BuildFinalBitmap();
        byte[] plainPx = ReadBgra(plainBmp);
        Assert(plainPx.Length == page.Length, $"P1-11 plain result length expected {page.Length}, got {plainPx.Length}");
        for (int i = 0; i < page.Length; i++)
            if (plainPx[i] != page[i])
                throw new Exception($"P1-11 no-scrollbar page pixels must be preserved exactly (including right edge); first mismatch at byte {i} (row {i / (P_W * 4)}, x {(i / 4) % P_W}, ch {i % 4}): expected {page[i]}, got {plainPx[i]}");
        Console.WriteLine($"  [INFO] P1-11 no-scrollbar page {P_W}x{PAGE_H}: exact byte equality preserved (right-edge content untouched)");
    }

    // =====================================================================
    // P1-12 OCR 预乘 BGRA 白底展平 + 真实 WindowsOcrService 透明底深色文字识别零 COM 泄漏
    // =====================================================================
    private static void TestReviewP1_12_OcrPremultipliedFlattenAndTransparentRecognition()
    {
        // 1) FlattenPremultipliedBgraOnWhite 单元规则
        byte[] pixels =
        {
            10, 20, 30, 0,      // 全透明（任意 RGB）-> 纯白
            0, 0, 0, 128,       // 半透明黑 128 -> (127,127,127,255)
            0, 0, 0, 255,       // 不透明黑 -> 不变
            10, 20, 30, 255     // 不透明彩色 -> 不变
        };
        WindowsOcrService.FlattenPremultipliedBgraOnWhite(pixels);
        Assert(pixels[0] == 255 && pixels[1] == 255 && pixels[2] == 255 && pixels[3] == 255,
            $"P1-12 fully transparent pixel must flatten to white (255,255,255,255), got ({pixels[0]},{pixels[1]},{pixels[2]},{pixels[3]})");
        Assert(pixels[4] == 127 && pixels[5] == 127 && pixels[6] == 127 && pixels[7] == 255,
            $"P1-12 alpha=128 black pixel must flatten to (127,127,127,255), got ({pixels[4]},{pixels[5]},{pixels[6]},{pixels[7]})");
        Assert(pixels[8] == 0 && pixels[9] == 0 && pixels[10] == 0 && pixels[11] == 255,
            $"P1-12 opaque black pixel must remain unchanged, got ({pixels[8]},{pixels[9]},{pixels[10]},{pixels[11]})");
        Assert(pixels[12] == 10 && pixels[13] == 20 && pixels[14] == 30 && pixels[15] == 255,
            $"P1-12 opaque colored pixel must remain unchanged, got ({pixels[12]},{pixels[13]},{pixels[14]},{pixels[15]})");

        // 2) PreparePixelsForOcr 输出必须全不透明
        BitmapSource transparentText = ReviewTransparentTextBitmap(860, 260, "ZZsnap OCR 2026", 72, 36, 52);
        var prepared = WindowsOcrService.PreparePixelsForOcr(transparentText);
        Assert(prepared.Width == 860 && prepared.Height == 260, $"P1-12 PreparePixelsForOcr dims expected 860x260, got {prepared.Width}x{prepared.Height}");
        Assert(prepared.Pixels.Length == prepared.Width * prepared.Height * 4, $"P1-12 prepared pixel length mismatch: {prepared.Pixels.Length}");
        int nonOpaque = 0;
        for (int i = 3; i < prepared.Pixels.Length; i += 4)
            if (prepared.Pixels[i] != 255) nonOpaque++;
        Assert(nonOpaque == 0, $"P1-12 PreparePixelsForOcr must flatten all pixels to alpha=255; nonOpaque={nonOpaque}");

        // 3) 真实 WindowsOcrService 识别透明底深色文字并释放全部 COM 引用
        EnsureOcrLanguagePack("en-US");
        Assert(WindowsOcrService.LiveComRefCount == 0, $"P1-12 pre-OCR LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");
        var svc = new WindowsOcrService();
        var result = svc.RecognizeAsync(transparentText, "en-US", CancellationToken.None).GetAwaiter().GetResult();
        Assert(result.Success, $"P1-12 real OCR on transparent-background dark text must succeed, error='{result.ErrorMessage}'");
        Assert(!string.IsNullOrWhiteSpace(result.Text), "P1-12 OCR text must be non-empty");
        Assert(result.Text.Contains("ZZsnap", StringComparison.OrdinalIgnoreCase) && result.Text.Contains("2026"),
            $"P1-12 OCR should recognize ZZsnap and 2026 from flattened transparent image, got '{result.Text}'");
        Assert(WindowsOcrService.LiveComRefCount == 0, $"P1-12 after transparent OCR LiveComRefCount must be 0, got {WindowsOcrService.LiveComRefCount}");
        Console.WriteLine($"  [INFO] P1-12 OCR flatten: transparent->white, alpha128->127, opaque unchanged; PreparePixels opaque all; real transparent OCR='{result.Text.Replace("\r", "").Replace("\n", " / ")}', refs=0");
    }

    // =====================================================================
    // P1-13 滚动长截图全局互斥守卫 + 贴图隐藏/恢复路径
    // =====================================================================
    private static void TestReviewP1_13_ScrollCaptureGuardsAndPinHideRestore()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ZZsnap_ReviewP1_13_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        ReviewPinWindow? pin = null;
        App? app = null;
        ScrollCaptureDriver? activeDriver = null;
        ScrollCaptureWindow? activeWin = null;
        try
        {
            var settings = new AppSettings { DefaultSaveDirectory = tempDir, DefaultSaveFormat = SaveImageFormat.Png };
            var export = new ImageExportService();
            BitmapSource img = CreateSolidBitmap(220, 160, 80, 90, 100);
            pin = new ReviewPinWindow(img, new PhysicalRect(420, 260, 220, 160), export, settings, img, Array.Empty<AnnotationItem>());
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible, 4000, "P1-13 pin visible");
            Pump(120);

            // 1) 隐藏/恢复：正常结束应恢复显示且清空记录
            var hidden = new List<PinWindow>();
            App.HidePinsForScrollCapture(new PinWindow[] { pin }, hidden);
            Pump(60);
            Assert(!pin.IsVisible && hidden.Count == 1 && ReferenceEquals(hidden[0], pin),
                $"P1-13 HidePinsForScrollCapture must hide visible pin and record it; visible={pin.IsVisible} count={hidden.Count}");
            App.RestorePinsAfterScrollCapture(hidden, isExiting: false);
            Pump(120);
            Assert(hidden.Count == 0 && pin.IsVisible, $"P1-13 RestorePinsAfterScrollCapture must show pin and clear list; count={hidden.Count} visible={pin.IsVisible}");

            // 2) 退出中恢复：不显示、仍清空列表
            App.HidePinsForScrollCapture(new PinWindow[] { pin }, hidden);
            Pump(60);
            Assert(!pin.IsVisible && hidden.Count == 1, "P1-13 second hide for exiting path failed");
            App.RestorePinsAfterScrollCapture(hidden, isExiting: true);
            Pump(80);
            Assert(hidden.Count == 0 && !pin.IsVisible, $"P1-13 restore with isExiting=true must keep pin hidden and clear list; count={hidden.Count} visible={pin.IsVisible}");
            pin.Show();
            Pump(120);
            Assert(pin.IsVisible, "P1-13 pin must be showable again before App guard checks");

            // 3) App 守卫：未启动前不隐藏贴图
            app = (System.Windows.Application.Current as App) ?? new ReviewGuardApp { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var appPins = GetField<List<PinWindow>>(app, "_pinWindows");
            appPins.Add(pin);
            ReviewSetField(app, "_captureService", new ScreenCaptureService());
            MethodInfo beginMethod = typeof(App).GetMethod("BeginScrollCapture", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new Exception("App.BeginScrollCapture private method not found");
            var probeBounds = new PhysicalRect(0, 0, 120, 100);

            // _isScrollStarting=true 时直接返回（原 _isScrollStarting 保持不变，pin 不被隐藏）
            ReviewSetField(app, "_isScrollStarting", true);
            beginMethod.Invoke(app, new object[] { probeBounds });
            Pump(80);
            Assert(pin.IsVisible, "P1-13 _isScrollStarting guard must not hide pins or launch another scroll capture");
            Assert(GetField<bool>(app, "_isScrollStarting"), "P1-13 _isScrollStarting guard must return without clearing active start flag");
            Assert(GetField<ScrollCaptureWindow?>(app, "_activeScrollWindow") is null, "P1-13 _isScrollStarting guard must not create a scroll window");
            ReviewSetField(app, "_isScrollStarting", false);

            // _activeScrollWindow 非空时直接返回，不改绑窗口、不隐藏 pin
            var fake = new P1FakeScrollTransport(640, 420, 1000, 1790);
            activeDriver = new ScrollCaptureDriver(fake, fake);
            activeWin = new ScrollCaptureWindow(probeBounds, activeDriver, new ScrollCaptureOptions(), isDarkTheme: true, autoStart: false);
            ReviewSetField(app, "_activeScrollWindow", activeWin);
            beginMethod.Invoke(app, new object[] { probeBounds });
            Pump(80);
            Assert(pin.IsVisible, "P1-13 existing _activeScrollWindow guard must not hide pins");
            Assert(ReferenceEquals(GetField<ScrollCaptureWindow?>(app, "_activeScrollWindow"), activeWin),
                "P1-13 existing _activeScrollWindow guard must keep the active window reference unchanged");
            ReviewSetField(app, "_activeScrollWindow", null);

            // _isExiting=true 时直接返回，不隐藏 pin
            ReviewSetField(app, "_isExiting", true);
            beginMethod.Invoke(app, new object[] { probeBounds });
            Pump(60);
            Assert(pin.IsVisible && GetField<ScrollCaptureWindow?>(app, "_activeScrollWindow") is null,
                "P1-13 _isExiting guard must return without hiding pins/creating window");
            ReviewSetField(app, "_isExiting", false);
            Console.WriteLine("  [INFO] P1-13 scroll guards: hide/restore visible->hidden->visible, isExiting restore stays hidden; _isScrollStarting/_activeScrollWindow/_isExiting guard probes leave pins visible and no zombie window");
        }
        finally
        {
            if (app is not null)
            {
                try
                {
                    var appPins = GetField<List<PinWindow>>(app, "_pinWindows");
                    appPins.Clear();
                }
                catch { }
                try { ReviewSetField(app, "_isScrollStarting", false); } catch { }
                try { ReviewSetField(app, "_isExiting", false); } catch { }
                try { ReviewSetField(app, "_activeScrollWindow", null); } catch { }
                try { ReviewSetField(app, "_captureService", null); } catch { }
            }
            try { activeWin?.Close(); } catch { }
            try { activeDriver?.Dispose(); } catch { }
            if (pin is not null)
            {
                try { pin.Close(); } catch { }
                try { pin.Dispose(); } catch { }
            }
            try { Pump(120); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // 关键 P2 回归 1：ImageExportService.SaveToFile 原子写
    // =====================================================================
    private static void TestReviewP2_01_ImageExportAtomicSave()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ZZsnap_ReviewP2_01_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var export = new ImageExportService();
            BitmapSource bmp = CreateSolidBitmap(12, 10, 12, 34, 56);
            string target = IOPath.Combine(tempDir, "atomic.png");
            byte[] sentinel = { 79, 76, 68, 95, 83, 69, 78, 84, 73, 78, 69, 76 }; // "OLD_SENTINEL"
            File.WriteAllBytes(target, sentinel);

            // 失败路径：目标被独占锁，Move 覆盖必失败；旧文件不能破坏，临时文件不能残留
            using (var exclusiveLock = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Exception? failure = null;
                try { export.SaveToFile(bmp, target); }
                catch (Exception ex) { failure = ex; }
                Assert(failure is not null, "P2-01 SaveToFile must fail while target file is exclusively locked");
            }
            byte[] afterFailed = File.ReadAllBytes(target);
            Assert(afterFailed.SequenceEqual(sentinel), "P2-01 failed atomic save must NOT corrupt/replace existing target file");
            string[] leftTmp = Directory.GetFiles(tempDir, "*.tmp-*");
            Assert(leftTmp.Length == 0, $"P2-01 failed save must clean up temporary files, found [{string.Join(", ", leftTmp)}]");

            // 成功路径：覆盖旧文件、解码合法、无 tmp 残留
            export.SaveToFile(bmp, target);
            Assert(File.Exists(target), "P2-01 successful save must create target file");
            leftTmp = Directory.GetFiles(tempDir, "*.tmp-*");
            Assert(leftTmp.Length == 0, $"P2-01 successful save must leave no .tmp-* files, found [{string.Join(", ", leftTmp)}]");
            using (var fs = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                BitmapFrame frame = BitmapFrame.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                Assert(frame.PixelWidth == 12 && frame.PixelHeight == 10, $"P2-01 saved PNG must decode to 12x10, got {frame.PixelWidth}x{frame.PixelHeight}");
            }
            Console.WriteLine("  [INFO] P2-01 atomic save: locked target failure kept sentinel bytes + zero tmp residue; subsequent overwrite decoded 12x10 with zero tmp residue");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =====================================================================
    // 关键 P2 回归 2：AnnotationRenderer.RenderFinalBitmap 4 参 null cropped 参数名
    // =====================================================================
    private static void TestReviewP2_02_AnnotationNullCroppedParamName()
    {
        CapturedDesktop desktop = CreateSyntheticDesktop(0, 0, 120, 80);
        var service = new ReviewNullCropCaptureService();
        ArgumentNullException ex = ReviewAssertThrows<ArgumentNullException>(
            () => AnnotationRenderer.RenderFinalBitmap(desktop, new PhysicalRect(0, 0, 20, 20), Array.Empty<AnnotationItem>(), service),
            "P2-02 RenderFinalBitmap null cropped");
        Assert(ex.ParamName == "cropped", $"P2-02 RenderFinalBitmap null crop must throw ParamName 'cropped', got '{ex.ParamName}'");
        Console.WriteLine($"  [INFO] P2-02 RenderFinalBitmap 4-arg null cropped ArgumentNullException.ParamName='{ex.ParamName}'");
    }

    // =====================================================================
    // 关键 P2 回归 3：CaptureOverlayWindow 双击缩放手柄不触发完成截图（W1 P2-1）
    // =====================================================================
    private static void TestReviewP2_03_OverlayDoubleClickResizeHandleNotComplete()
    {
        EnsureScreenAtLeast(1700, 1050, "P2-03 overlay resize handle double click");
        using var clipboardScope = new ClipboardScope();
        var settings = new AppSettings();
        var export = new ImageExportService();
        CapturedDesktop desktop = CreateUiDesktop();
        CaptureOverlayWindow? overlay = null;
        try
        {
            overlay = ShowOverlay(desktop, settings, export);
            object o = overlay;
            CanvasDrag(overlay, 40, 40, 560, 400, steps: 12);
            Pump(180);
            PhysicalRect sel = GetField<PhysicalRect>(o, "_selection");
            Assert(sel.Width > 400 && sel.Height > 280, $"P2-03 setup selection too small: {sel}");

            // 双击左上缩放手柄：应命中 Handle 走 Resize，绝不 CompleteFromDoubleClick
            CanvasClick(overlay, sel.X, sel.Y, 2);
            Pump(160);
            Assert(overlay.IsVisible, "P2-03 double-clicking resize handle must not close overlay");
            Assert(overlay.Result.Action != CaptureResultAction.Copied,
                $"P2-03 double-clicking resize handle must not complete capture; action={overlay.Result.Action}");
            Assert(GetField<bool>(o, "_isEditingText") == false, "P2-03 handle double click must not enter text editing");

            // 对照：双击选区内部空白处仍应正常完成
            CanvasClick(overlay, sel.X + sel.Width / 2.0, sel.Y + sel.Height / 2.0, 2);
            PumpUntil(() => overlay.Result.Action == CaptureResultAction.Copied, 5000, "P2-03 center double click completes");
            Assert(overlay.Result.Action == CaptureResultAction.Copied, "P2-03 center double-click must still complete capture");
            Console.WriteLine($"  [INFO] P2-03 overlay double-click: handle at ({sel.X},{sel.Y}) kept overlay open; center double-click completed (Copied)");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            CloseOverlaySafe(overlay);
        }
    }

    // =====================================================================
    // 关键 P2 回归 4：PinWindow 快标中 RequestOcr 自动先退出快标态（W4 P2-1）
    // =====================================================================
    private static void TestReviewP2_04_PinRequestOcrExitsQuickAnnotate()
    {
        string tempDir = IOPath.Combine(IOPath.GetTempPath(), "ZZsnap_ReviewP2_04_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        ReviewPinWindow? pin = null;
        try
        {
            var settings = new AppSettings { DefaultSaveDirectory = tempDir, DefaultSaveFormat = SaveImageFormat.Png };
            var export = new ImageExportService();
            BitmapSource baseImg = CreateSolidBitmap(320, 220, 90, 100, 110);
            int ocrCount = 0;
            PinWindow? ocrArg = null;
            pin = new ReviewPinWindow(baseImg, new PhysicalRect(130, 130, 320, 220), export, settings, baseImg, Array.Empty<AnnotationItem>(),
                onOcrRequested: p => { ocrArg = p; ocrCount++; });
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible && pin.RenderedFrameCount > 0, 5000, "P2-04 pin rendered");
            Pump(180);
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "P2-04 RequestOcr exits quick mode");

            pin.EnterQuickAnnotateMode();
            Pump(160);
            Assert(pin.IsQuickAnnotating, "P2-04 setup must enter quick annotate mode");
            pin.RequestOcr();
            Pump(180);
            Assert(!pin.IsQuickAnnotating, "P2-04 RequestOcr while quick annotating must exit quick mode first");
            Assert(ocrCount == 1 && ReferenceEquals(ocrArg, pin),
                $"P2-04 RequestOcr must invoke OCR callback exactly once with this pin; count={ocrCount}, argMatch={ReferenceEquals(ocrArg, pin)}");
            Assert(pin.QuickAnnotateBarForTest is null || !pin.QuickAnnotateBarForTest.IsVisible,
                "P2-04 quick annotate bar must be hidden after RequestOcr exits quick mode");
            Console.WriteLine("  [INFO] P2-04 RequestOcr in quick mode: IsQuickAnnotating false, callbackCount=1, quick bar hidden");
        }
        finally
        {
            if (pin is not null)
            {
                try { pin.ExitQuickAnnotateMode(commitActiveDraft: false); } catch { }
                try { pin.Close(); } catch { }
                try { pin.Dispose(); } catch { }
                try { Pump(120); } catch { }
            }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
