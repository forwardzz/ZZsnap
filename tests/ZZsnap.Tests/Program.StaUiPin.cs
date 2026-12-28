using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;
using ZZsnap.UI;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Forms = System.Windows.Forms;
using Keys = System.Windows.Forms.Keys;

namespace ZZsnap.Tests;

internal static partial class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NATIVE_RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out NATIVE_RECT rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetLayeredWindowAttributes(IntPtr hwnd, out uint crKey, out byte bAlpha, out uint dwFlags);

    /// <summary>测试专用 PinWindow 子类：直接调用产品 OnKeyDown 真实快捷键处理器（避免依赖系统前台键盘焦点）。</summary>
    private sealed class DirectPinWindow : PinWindow
    {
        public DirectPinWindow(
            BitmapSource image,
            PhysicalRect? initialVirtualPhysicalBounds,
            IImageExportService exportService,
            AppSettings settings,
            BitmapSource? baseImage,
            IReadOnlyList<AnnotationItem>? annotations,
            Action<PinWindow>? onEditRequested)
            : base(image, initialVirtualPhysicalBounds, exportService, settings, null, baseImage, annotations, onEditRequested)
        {
        }

        public void InjectKey(Keys keyData) => OnKeyDown(new Forms.KeyEventArgs(keyData));
    }

    private static byte[] MakePattern(int width, int height, int seed)
    {
        byte[] px = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = (y * width + x) * 4;
                px[i + 0] = (byte)((x * 7 + y * 3 + seed * 31) & 0xFF);          // B
                px[i + 1] = (byte)((y * 11 + x * 5 + seed * 17) & 0xFF);         // G
                px[i + 2] = (byte)((x * 13 + y * 9 + seed * 7) & 0xFF);          // R
                px[i + 3] = 255;
            }
        }
        return px;
    }

    private static void TestPinWindowHotkeysAndUpdateDocumentSta()
    {
        var settings = new AppSettings();
        settings.DefaultSaveFormat = SaveImageFormat.Png;
        string tempDir = Path.Combine(Path.GetTempPath(), "ZZsnap_PinWindow_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        settings.DefaultSaveDirectory = tempDir;
        PinWindow? pin = null;
        try
        {
            const int W0 = 180, H0 = 130;
            byte[] basePx = MakePattern(W0, H0, 1);
            var baseImg = BitmapSource.Create(W0, H0, 96, 96, PixelFormats.Bgra32, null, basePx, W0 * 4);
            baseImg.Freeze();
            Guid annShapeId = Guid.NewGuid(), annTextId = Guid.NewGuid();
            var annShape = new ShapeAnnotation { Id = annShapeId, ShapeKind = AnnotationToolKind.Ellipse, StartX = 20, StartY = 18, EndX = 120, EndY = 80, StrokeColor = Color.FromRgb(0, 230, 60), StrokeThickness = 4 };
            var annText = new TextAnnotation { Id = annTextId, X = 30, Y = 88, Text = "Pin", FontSize = 24, StrokeColor = Color.FromRgb(255, 220, 0) };
            var annotations = new List<AnnotationItem> { annShape, annText };
            BitmapSource composited = AnnotationRenderer.RenderOnBaseBitmap(baseImg, annotations);
            byte[] compositedPx = ReadBgra(composited);
            Assert(!compositedPx.SequenceEqual(basePx), "fixture: composited pin image must differ from base where annotated");

            int editRequestedCount = 0;
            PinWindow? editRequestedArg = null;
            var bounds = new PhysicalRect(200, 180, W0, H0);
            var directPin = new DirectPinWindow(
                composited,
                bounds,
                new ImageExportService(),
                settings,
                baseImg,
                annotations,
                w => { editRequestedCount++; editRequestedArg = w; });
            pin = directPin;
            void Press(Keys key)
            {
                directPin.InjectKey(key);
                Pump(30);
            }
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible, 5000, "PinWindow visible");
            PumpUntil(() => pin.RenderedFrameCount > 0, 5000, "PinWindow first rendered frame");
            Pump(250);
            IntPtr hwnd = pin.Handle;
            _inputHwnd = hwnd;
            Console.WriteLine($"  [DIAG] PinWindow hwnd=0x{hwnd.ToInt64():X} backend='{pin.RendererBackend}' D2D={pin.IsDirect2DActive} frames={pin.RenderedFrameCount} bounds={pin.CurrentVirtualPhysicalBounds} layered={pin.IsWindowLayered} vsyncThreads={PinWindow.LiveVsyncThreadCount} comRefs={pin.LiveComRefCount} lastErr='{pin.RendererLastError}'");

            // 1) 初始文档状态
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "TestPinWindowSta");
            Assert(pin.IsDirect2DActive, $"PinWindow should use Direct2D hardware path, backend='{pin.RendererBackend}', lastError='{pin.RendererLastError}'");
            Assert(pin.RendererBackend.Contains("Direct2D", StringComparison.OrdinalIgnoreCase), $"unexpected renderer backend: {pin.RendererBackend}");
            Assert(pin.BaseImage.PixelWidth == W0 && pin.BaseImage.PixelHeight == H0 && ReadBgra(pin.BaseImage).SequenceEqual(basePx), "initial BaseImage must be the clean base");
            Assert(pin.CurrentImage.PixelWidth == W0 && pin.CurrentImage.PixelHeight == H0 && ReadBgra(pin.CurrentImage).SequenceEqual(compositedPx), "initial CurrentImage must be the composited image");
            Assert(pin.Annotations.Count == 2 && pin.Annotations[0] is ShapeAnnotation && pin.Annotations[1] is TextAnnotation, "initial annotations snapshot should contain shape + text");
            Assert(pin.WindowPixelWidth == W0 && pin.WindowPixelHeight == H0, $"initial window pixel size mismatch: {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Assert(pin.LiveComRefCount > 0, $"live Direct2D renderer should hold COM refs, got {pin.LiveComRefCount}");
            // 外部修改传入的 annotations 列表 / 对象不得污染窗口文档
            annText.Text = "外部篡改";
            Assert(((TextAnnotation)pin.Annotations[1]).Text == "Pin", "PinWindow must deep-clone annotations passed to constructor");
            annText.Text = "Pin";

            // 2) E / Ctrl+E 触发 onEditRequested
            EnsureForeground(hwnd);
            Press(Keys.E);
            Pump(80);
            Assert(editRequestedCount == 1 && ReferenceEquals(editRequestedArg, pin), $"E should trigger onEditRequested once, count={editRequestedCount}");
            Press(Keys.Control | Keys.E);
            Pump(80);
            Assert(editRequestedCount == 2 && ReferenceEquals(editRequestedArg, pin), $"Ctrl+E should trigger onEditRequested again, count={editRequestedCount}");
            Console.WriteLine($"  [INFO] E / Ctrl+E -> onEditRequested count={editRequestedCount}");

            // 3) + / + / - 缩放动画；0 重置 100%
            EnsureForeground(hwnd);
            Press((Keys)0xBB);
            PumpUntil(() => pin.TargetZoom > 1.10 && pin.CurrentZoom == pin.TargetZoom, 4000, "zoom + settle");
            Assert(Math.Abs(pin.TargetZoom - 1.12) < 1e-9, $"+ should target 1.12, got {pin.TargetZoom}");
            Assert(pin.WindowPixelWidth == 202 && pin.WindowPixelHeight == 146, $"+ zoom window size should be 202x146, got {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Press((Keys)0xBB);
            PumpUntil(() => pin.TargetZoom > 1.25 && pin.CurrentZoom == pin.TargetZoom, 4000, "second zoom + settle");
            Assert(Math.Abs(pin.TargetZoom - 1.12 * 1.12) < 1e-9, $"second + should target 1.2544, got {pin.TargetZoom}");
            Assert(pin.WindowPixelWidth == (int)Math.Round(W0 * 1.12 * 1.12) && pin.WindowPixelHeight == (int)Math.Round(H0 * 1.12 * 1.12), $"second + size mismatch: {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Assert(PinWindow.LiveVsyncThreadCount >= 1, $"zoom should start VSync pacer thread, live={PinWindow.LiveVsyncThreadCount}");
            Press((Keys)0xBD);
            PumpUntil(() => Math.Abs(pin.TargetZoom - 1.12) < 1e-9 && pin.CurrentZoom == pin.TargetZoom, 4000, "zoom - settle");
            Assert(pin.WindowPixelWidth == 202 && pin.WindowPixelHeight == 146, $"- zoom should return to 202x146, got {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Press(Keys.D0);
            PumpUntil(() => Math.Abs(pin.TargetZoom - 1.0) < 1e-9 && Math.Abs(pin.CurrentZoom - 1.0) < 1e-9, 4000, "zoom 0 reset settle");
            Assert(pin.WindowPixelWidth == W0 && pin.WindowPixelHeight == H0, $"0 reset should restore {W0}x{H0}, got {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Assert(PinWindow.LiveVsyncThreadCount >= 1, "VSync pacer thread should still be alive while PinWindow open");
            Console.WriteLine($"  [INFO] zoom +/-/0 OK: target 1.12 -> 1.2544 -> 1.12 -> 1.0, size back to {pin.WindowPixelWidth}x{pin.WindowPixelHeight}, vsyncThreads={PinWindow.LiveVsyncThreadCount}");

            // 4) [ / ] 与 Ctrl+Up / Ctrl+Down 调透明度（含 Win32 分层 alpha 校验）
            Assert(Math.Abs(pin.OpacityLevel - 1.0) < 1e-12 && !pin.IsWindowLayered, "initial opacity should be 1.0 and non-layered");
            Press((Keys)0xDB);
            Pump(120);
            Assert(Math.Abs(pin.OpacityLevel - 0.95) < 1e-9 && pin.IsWindowLayered, $"[ should lower opacity to 0.95 and enable layered window, got {pin.OpacityLevel}, layered={pin.IsWindowLayered}");
            Assert(GetLayeredWindowAttributes(hwnd, out _, out byte alpha95, out _) && Math.Abs(alpha95 - 242) <= 1, $"layered alpha at 0.95 should be ~242, got {alpha95}");
            Press((Keys)0xDD);
            Pump(120);
            Assert(Math.Abs(pin.OpacityLevel - 1.0) < 1e-9, $"] should restore opacity to 1.0, got {pin.OpacityLevel}");
            Press((Keys)0xDB); Press((Keys)0xDB); // 0.95 -> 0.90
            Pump(120);
            Assert(Math.Abs(pin.OpacityLevel - 0.90) < 1e-9, $"double [ should reach 0.90, got {pin.OpacityLevel}");
            Assert(GetLayeredWindowAttributes(hwnd, out _, out byte alpha90, out _) && Math.Abs(alpha90 - 230) <= 1, $"layered alpha at 0.90 should be ~230, got {alpha90}");
            Press((Keys)0xDD);
            Pump(80);
            Press(Keys.Control | Keys.Down); // Ctrl+Down -> 0.90
            Pump(120);
            Assert(Math.Abs(pin.OpacityLevel - 0.90) < 1e-9, $"Ctrl+Down should reach 0.90, got {pin.OpacityLevel}");
            Press(Keys.Control | Keys.Up); // Ctrl+Up -> 0.95
            Pump(120);
            Assert(Math.Abs(pin.OpacityLevel - 0.95) < 1e-9, $"Ctrl+Up should reach 0.95, got {pin.OpacityLevel}");
            Press((Keys)0xDD);
            Pump(120);
            Assert(Math.Abs(pin.OpacityLevel - 1.0) < 1e-9 && !pin.IsWindowLayered, $"opacity should return to 1.0 and non-layered, got {pin.OpacityLevel}, layered={pin.IsWindowLayered}");
            Console.WriteLine("  [INFO] opacity [ ] / Ctrl+Up/Down OK (alpha 242@0.95, 230@0.90, back to 1.0 non-layered)");

            // 5) T 切换 TopMost
            Assert(pin.TopMost, "PinWindow should start TopMost");
            EnsureForeground(hwnd);
            Press(Keys.T);
            Pump(120);
            Assert(!pin.TopMost, "T should toggle TopMost off");
            Press(Keys.T);
            Pump(120);
            Assert(pin.TopMost, "T should toggle TopMost back on");
            Console.WriteLine("  [INFO] T toggles TopMost OK");

            // 6) 方向键 1px / Shift+方向键 10px 微调
            PhysicalRect b0 = pin.CurrentVirtualPhysicalBounds;
            Press(Keys.Right);
            Pump(100);
            PhysicalRect b1 = pin.CurrentVirtualPhysicalBounds;
            Assert(b1.X == b0.X + 1 && b1.Y == b0.Y && b1.Width == b0.Width && b1.Height == b0.Height, $"Right arrow should nudge +1px in X: {b0} -> {b1}");
            Press(Keys.Shift | Keys.Right);
            Pump(100);
            PhysicalRect b2 = pin.CurrentVirtualPhysicalBounds;
            Assert(b2.X == b1.X + 10 && b2.Y == b1.Y && b2.Width == b1.Width && b2.Height == b1.Height, $"Shift+Right should nudge +10px in X: {b1} -> {b2}");
            Press(Keys.Left);
            Pump(100);
            PhysicalRect b3 = pin.CurrentVirtualPhysicalBounds;
            Assert(b3.X == b2.X - 1 && b3.Y == b2.Y, $"Left arrow should nudge -1px in X: {b2} -> {b3}");
            Press(Keys.Up);
            Pump(100);
            PhysicalRect b4 = pin.CurrentVirtualPhysicalBounds;
            Assert(b4.X == b3.X && b4.Y == b3.Y - 1, $"Up arrow should nudge -1px in Y: {b3} -> {b4}");
            Press(Keys.Shift | Keys.Down); // Shift+Down
            Pump(100);
            PhysicalRect b5 = pin.CurrentVirtualPhysicalBounds;
            Assert(b5.X == b4.X && b5.Y == b4.Y + 10, $"Shift+Down should nudge +10px in Y: {b4} -> {b5}");
            Press(Keys.Down);
            Pump(100);
            PhysicalRect b6 = pin.CurrentVirtualPhysicalBounds;
            Assert(b6.X == b5.X && b6.Y == b5.Y + 1, $"Down arrow should nudge +1px in Y: {b5} -> {b6}");
            Assert(b6 != b0, "nudges should move window from its initial bounds");
            Console.WriteLine($"  [INFO] arrow nudges OK: {b0} -> {b6}");

            // 7) R 顺时针旋转 90°：宽高互换 + 全像素映射校验
            byte[] preRotate = ReadBgra(pin.CurrentImage);
            Assert(pin.CurrentImage.PixelWidth == W0 && pin.CurrentImage.PixelHeight == H0, "pre-rotate image dims mismatch");
            Press(Keys.R);
            Pump(300);
            BitmapSource rotated = pin.CurrentImage;
            Assert(rotated.PixelWidth == H0 && rotated.PixelHeight == W0, $"R should swap image dimensions to {H0}x{W0}, got {rotated.PixelWidth}x{rotated.PixelHeight}");
            Assert(pin.BaseImage.PixelWidth == H0 && pin.BaseImage.PixelHeight == W0, "after R BaseImage must be the rotated image");
            Assert(pin.Annotations.Count == 0, "after R annotations should be baked and cleared");
            Assert(pin.WindowPixelWidth == H0 && pin.WindowPixelHeight == W0, $"after R window pixel size should be {H0}x{W0}, got {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Assert(GetWindowRect(hwnd, out NATIVE_RECT rotRect) && rotRect.Right - rotRect.Left == H0 && rotRect.Bottom - rotRect.Top == W0, $"after R actual HWND rect should be {H0}x{W0}, got {rotRect.Right - rotRect.Left}x{rotRect.Bottom - rotRect.Top}");
            byte[] rotatedPx = ReadBgra(rotated);
            int rotMismatch = 0;
            for (int ny = 0; ny < W0; ny++)
                for (int nx = 0; nx < H0; nx++)
                {
                    int oldIdx = ((H0 - 1 - nx) * W0 + ny) * 4; // new(nx,ny)=old(x=ny, y=H0-1-nx)
                    int newIdx = (ny * H0 + nx) * 4;
                    if (rotatedPx[newIdx] != preRotate[oldIdx] || rotatedPx[newIdx + 1] != preRotate[oldIdx + 1] || rotatedPx[newIdx + 2] != preRotate[oldIdx + 2] || rotatedPx[newIdx + 3] != preRotate[oldIdx + 3]) rotMismatch++;
                }
            Assert(rotMismatch == 0, $"R clockwise 90 rotation pixel mapping mismatch: {rotMismatch} pixels");
            Assert(pin.IsDirect2DActive, "Direct2D must remain active after R renderer recreate");
            Console.WriteLine($"  [INFO] R rotate clockwise OK: {W0}x{H0} -> {rotated.PixelWidth}x{rotated.PixelHeight}, pixel mapping 0 mismatches, D2D={pin.IsDirect2DActive}");

            // 8) H 水平翻转：全像素镜像校验
            byte[] preFlip = ReadBgra(pin.CurrentImage);
            int FW = pin.CurrentImage.PixelWidth, FH = pin.CurrentImage.PixelHeight;
            Press(Keys.H);
            Pump(300);
            BitmapSource flipped = pin.CurrentImage;
            Assert(flipped.PixelWidth == FW && flipped.PixelHeight == FH, $"H should keep image dimensions {FW}x{FH}, got {flipped.PixelWidth}x{flipped.PixelHeight}");
            Assert(pin.BaseImage.PixelWidth == FW && pin.BaseImage.PixelHeight == FH, "after H BaseImage should be flipped image with same dimensions");
            Assert(pin.WindowPixelWidth == FW && pin.WindowPixelHeight == FH, $"after H window should remain {FW}x{FH}, got {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            byte[] flippedPx = ReadBgra(flipped);
            int flipMismatch = 0;
            for (int y = 0; y < FH; y++)
                for (int x = 0; x < FW; x++)
                {
                    int oldIdx = (y * FW + (FW - 1 - x)) * 4;
                    int newIdx = (y * FW + x) * 4;
                    if (flippedPx[newIdx] != preFlip[oldIdx] || flippedPx[newIdx + 1] != preFlip[oldIdx + 1] || flippedPx[newIdx + 2] != preFlip[oldIdx + 2] || flippedPx[newIdx + 3] != preFlip[oldIdx + 3]) flipMismatch++;
                }
            Assert(flipMismatch == 0, $"H horizontal mirror pixel mapping mismatch: {flipMismatch} pixels");
            Assert(!flippedPx.SequenceEqual(preFlip), "H should visibly mirror an asymmetric image");
            Assert(pin.Annotations.Count == 0 && pin.IsDirect2DActive, "after H annotations empty and Direct2D active");
            Console.WriteLine($"  [INFO] H horizontal flip OK: {FW}x{FH}, pixel mirror 0 mismatches, D2D={pin.IsDirect2DActive}");

            // 9) Ctrl+Shift+S 快速保存到临时目录
            EnsureForeground(hwnd);
            Press(Keys.Control | Keys.Shift | Keys.S);
            Pump(350);
            string[] savedFiles = Directory.GetFiles(tempDir, "*.png");
            Assert(savedFiles.Length == 1, $"Ctrl+Shift+S should quick-save exactly one PNG into temp dir, found {savedFiles.Length}: [{string.Join(", ", savedFiles)}]");
            Assert(new FileInfo(savedFiles[0]).Length > 500, "quick-saved PNG should be non-trivial");
            BitmapSource savedImg;
            using (var fs = new FileStream(savedFiles[0], FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var decoder = new PngBitmapDecoder(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                savedImg = decoder.Frames[0];
            }
            byte[] savedPx = ReadBgra(savedImg);
            Assert(savedImg.PixelWidth == FW && savedImg.PixelHeight == FH, $"quick-saved PNG dims mismatch: {savedImg.PixelWidth}x{savedImg.PixelHeight} vs {FW}x{FH}");
            Assert(savedPx.SequenceEqual(flippedPx), "quick-saved PNG pixels should equal current displayed image");
            Console.WriteLine($"  [INFO] Ctrl+Shift+S quick save OK: {Path.GetFileName(savedFiles[0])}, {new FileInfo(savedFiles[0]).Length} bytes, {savedImg.PixelWidth}x{savedImg.PixelHeight}, pixels identical");

            // 10) 右键菜单：首项「编辑标注」，关键项带 ShortcutKeyDisplayString
            var menu = GetField<System.Windows.Forms.ContextMenuStrip>(pin, "_contextMenu");
            Assert(menu.Items.Count > 0 && menu.Items[0] is System.Windows.Forms.ToolStripMenuItem, "context menu should have items");
            var firstItem = (System.Windows.Forms.ToolStripMenuItem)menu.Items[0];
            Assert(firstItem.Text == "编辑标注", $"context menu first item should be 编辑标注, got '{firstItem.Text}'");
            Assert(firstItem.ShortcutKeyDisplayString == "E / Ctrl+E", $"edit item shortcut display mismatch: '{firstItem.ShortcutKeyDisplayString}'");
            var byText = new Dictionary<string, System.Windows.Forms.ToolStripMenuItem>();
            foreach (System.Windows.Forms.ToolStripItem item in menu.Items)
                if (item is System.Windows.Forms.ToolStripMenuItem mi && mi.Text is string miText) byText[miText] = mi;
            (string Text, string Shortcut)[] expectedMenu =
            {
                ("编辑标注", "E / Ctrl+E"), ("复制图像", "Ctrl+C"), ("另存为...", "Ctrl+S"), ("快速保存", "Ctrl+Shift+S"),
                ("重置 100% 大小", "0"), ("顺时针旋转 90°", "R"), ("水平翻转", "H"), ("置顶显示", "T"),
                ("透明度", "[ / ]"), ("关闭贴图", "Esc"), ("关闭全部贴图", "Ctrl+Shift+W")
            };
            foreach (var (text, shortcut) in expectedMenu)
            {
                Assert(byText.ContainsKey(text), $"context menu missing item '{text}'");
                Assert(byText[text].ShortcutKeyDisplayString == shortcut, $"menu '{text}' shortcut display mismatch: '{byText[text].ShortcutKeyDisplayString}' vs '{shortcut}'");
            }
            var opacityRoot = byText["透明度"];
            Assert(opacityRoot.DropDownItems.Count == 4 && opacityRoot.DropDownItems[0]?.Text == "100%" && opacityRoot.DropDownItems[1]?.Text == "80%" && opacityRoot.DropDownItems[2]?.Text == "60%" && opacityRoot.DropDownItems[3]?.Text == "40%", "opacity submenu items mismatch");
            Assert(byText["置顶显示"].Checked && ((System.Windows.Forms.ToolStripMenuItem)opacityRoot.DropDownItems[0]!).Checked, "menu refresh should reflect TopMost=true and opacity=100%");
            // 菜单首项点击真实走 onEditRequested
            int beforeMenuEdit = editRequestedCount;
            firstItem.PerformClick();
            Pump(80);
            Assert(editRequestedCount == beforeMenuEdit + 1, "clicking 编辑标注 menu item should invoke onEditRequested");
            Console.WriteLine("  [INFO] context menu items & shortcuts OK; first item 编辑标注 invokes onEditRequested");

            // 11) UpdateDocument：更新文档 / 尺寸 / 渲染器后 Direct2D 仍激活
            byte[] preUpdateDisplayed = ReadBgra(pin.CurrentImage);
            Direct2DPinRenderer oldRenderer = GetField<Direct2DPinRenderer>(pin, "_renderer");
            Assert(oldRenderer.LiveComRefCount > 0, "old renderer should hold COM refs before update");
            PhysicalRect boundsBeforeUpdate = pin.CurrentVirtualPhysicalBounds;
            int framesBeforeUpdate = pin.RenderedFrameCount;
            const int W2 = 220, H2 = 150;
            byte[] newBasePx = MakePattern(W2, H2, 7);
            var newBase = BitmapSource.Create(W2, H2, 96, 96, PixelFormats.Bgra32, null, newBasePx, W2 * 4);
            newBase.Freeze();
            Guid newShapeId = Guid.NewGuid(), newTextId = Guid.NewGuid();
            var newShape = new ShapeAnnotation { Id = newShapeId, ShapeKind = AnnotationToolKind.Rectangle, StartX = 16, StartY = 14, EndX = 110, EndY = 80, StrokeColor = Color.FromRgb(0, 230, 60), StrokeThickness = 5 };
            var newText = new TextAnnotation { Id = newTextId, X = 24, Y = 92, Text = "New", FontSize = 32, StrokeColor = Color.FromRgb(255, 220, 0) };
            var newAnnotations = new List<AnnotationItem> { newShape, newText };
            BitmapSource newComposited = AnnotationRenderer.RenderOnBaseBitmap(newBase, newAnnotations);
            byte[] newCompositedPx = ReadBgra(newComposited);
            Assert(!newCompositedPx.SequenceEqual(newBasePx), "fixture: new composited image must differ from new base");
            Assert(!newCompositedPx.SequenceEqual(preUpdateDisplayed), "fixture: new composited image must differ from old display");

            pin.UpdateDocument(newBase, newAnnotations, newComposited);
            Pump(350);
            Direct2DPinRenderer newRenderer = GetField<Direct2DPinRenderer>(pin, "_renderer");
            Assert(!ReferenceEquals(oldRenderer, newRenderer), "UpdateDocument must rebuild a fresh renderer instance");
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "TestPinWindowSta UpdateDocument");
            Assert(pin.IsDirect2DActive, $"Direct2D must remain active after UpdateDocument, backend='{pin.RendererBackend}', lastError='{pin.RendererLastError}'");
            Assert(pin.RendererBackend.Contains("Direct2D", StringComparison.OrdinalIgnoreCase), "backend after UpdateDocument should be Direct2D");
            Assert(newRenderer.LiveComRefCount > 0, $"new renderer should hold COM refs, got {newRenderer.LiveComRefCount}");
            Assert(pin.LiveComRefCount > 0, "PinWindow should report live COM refs after update");
            Assert(oldRenderer.LiveComRefCount == 0, $"old renderer COM refs must be released on UpdateDocument, got {oldRenderer.LiveComRefCount}");
            Assert(newRenderer.RenderFrameCount > 0 && pin.RenderedFrameCount > 0, $"rebuilt renderer should render frames after UpdateDocument: oldRendererFrames={framesBeforeUpdate}, newRendererFrames={pin.RenderedFrameCount}");
            Assert(pin.BaseImage.PixelWidth == W2 && pin.BaseImage.PixelHeight == H2 && ReadBgra(pin.BaseImage).SequenceEqual(newBasePx), "UpdateDocument BaseImage not updated correctly");
            Assert(pin.CurrentImage.PixelWidth == W2 && pin.CurrentImage.PixelHeight == H2 && ReadBgra(pin.CurrentImage).SequenceEqual(newCompositedPx), "UpdateDocument CurrentImage not updated correctly");
            Assert(pin.Annotations.Count == 2 && pin.Annotations[0].Id == newShapeId && pin.Annotations[1].Id == newTextId, "UpdateDocument annotations snapshot mismatch");
            newText.Text = "外部改新文本";
            Assert(((TextAnnotation)pin.Annotations[1]).Text == "New", "UpdateDocument must clone annotations");
            newText.Text = "New";
            Assert(pin.WindowPixelWidth == W2 && pin.WindowPixelHeight == H2, $"UpdateDocument at zoom 1 should resize window to {W2}x{H2}, got {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            PhysicalRect boundsAfterUpdate = pin.CurrentVirtualPhysicalBounds;
            Assert(boundsAfterUpdate.Width == W2 && boundsAfterUpdate.Height == H2, $"Updated bounds size mismatch: {boundsAfterUpdate}");
            Assert(Math.Abs((boundsAfterUpdate.X + boundsAfterUpdate.Width / 2.0) - (boundsBeforeUpdate.X + boundsBeforeUpdate.Width / 2.0)) <= 1.0, $"UpdateDocument should preserve window center X: {boundsBeforeUpdate} -> {boundsAfterUpdate}");
            Assert(Math.Abs((boundsAfterUpdate.Y + boundsAfterUpdate.Height / 2.0) - (boundsBeforeUpdate.Y + boundsBeforeUpdate.Height / 2.0)) <= 1.0, $"UpdateDocument should preserve window center Y: {boundsBeforeUpdate} -> {boundsAfterUpdate}");
            Assert(GetWindowRect(hwnd, out NATIVE_RECT updRect) && updRect.Right - updRect.Left == W2 && updRect.Bottom - updRect.Top == H2, $"actual HWND rect after update should be {W2}x{H2}, got {updRect.Right - updRect.Left}x{updRect.Bottom - updRect.Top}");
            Console.WriteLine($"  [INFO] UpdateDocument OK: {W0}x{H0} -> {W2}x{H2}, renderer replaced, oldRefs={oldRenderer.LiveComRefCount}, newRefs={newRenderer.LiveComRefCount}, oldRendererFrames={framesBeforeUpdate}, newRendererFrames={pin.RenderedFrameCount}, D2D={pin.IsDirect2DActive}, center=({boundsAfterUpdate.X + boundsAfterUpdate.Width / 2.0},{boundsAfterUpdate.Y + boundsAfterUpdate.Height / 2.0})");

            // 12) Close/Dispose 后零 COM 引用泄漏、零 VSync 线程泄漏
            int vsyncBeforeClose = PinWindow.LiveVsyncThreadCount;
            Assert(vsyncBeforeClose >= 1, "expected a live VSync pacer thread before close");
            pin.Close();
            pin.Dispose();
            PumpUntil(() => PinWindow.LiveVsyncThreadCount == 0, 4000, "VSync pacer thread exit");
            Pump(150);
            Assert(pin.LiveComRefCount == 0, $"PinWindow.LiveComRefCount must be 0 after Close/Dispose, got {pin.LiveComRefCount}");
            Assert(oldRenderer.LiveComRefCount == 0 && newRenderer.LiveComRefCount == 0, $"all renderers must release COM refs after close: old={oldRenderer.LiveComRefCount}, new={newRenderer.LiveComRefCount}");
            Assert(PinWindow.LiveVsyncThreadCount == 0, $"PinWindow.LiveVsyncThreadCount must be 0 after Close/Dispose, got {PinWindow.LiveVsyncThreadCount}");
            Console.WriteLine($"  [INFO] Close/Dispose leak check OK: vsyncThreads {vsyncBeforeClose}->{PinWindow.LiveVsyncThreadCount}, oldRefs={oldRenderer.LiveComRefCount}, newRefs={newRenderer.LiveComRefCount}, pinRefs={pin.LiveComRefCount}");
            pin = null;
        }
        finally
        {
            try { pin?.Dispose(); } catch { }
            try { Pump(100); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }
}
