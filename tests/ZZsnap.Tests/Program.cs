using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;
using ZZsnap.UI;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace ZZsnap.Tests;

internal static partial class Program
{
    private static int _passed;
    private static int _skipped;
    private static int _failed;
    private static bool _unitOnly;
    private static string? _nameFilter;

    [STAThread]
    private static int Main(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--unit") _unitOnly = true;
            else if (arg == "--all") _unitOnly = false;
            else if (arg == "--filter")
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    Console.Error.WriteLine("--filter requires a non-empty test name substring");
                    return 2;
                }
                _nameFilter = args[++i];
            }
            else if (arg.StartsWith("--filter=", StringComparison.Ordinal))
            {
                _nameFilter = arg.Substring("--filter=".Length);
                if (string.IsNullOrWhiteSpace(_nameFilter))
                {
                    Console.Error.WriteLine("--filter requires a non-empty test name substring");
                    return 2;
                }
            }
            else
            {
                Console.Error.WriteLine($"Unknown argument: {arg}\nUsage: ZZsnap.Tests [--all|--unit] [--filter <substring>]");
                return 2;
            }
        }
        Console.WriteLine(_unitOnly
            ? $"[INFO] mode=--unit filter={_nameFilter ?? "(none)"}"
            : $"[INFO] mode=--all filter={_nameFilter ?? "(none)"}");

        Run("PhysicalRect.Normalize & Intersect & MultiMonitorNegativeCoords", TestPhysicalRect);
        Run("CapturedDesktop.PixelLookupAndCoordinateMapping", TestCapturedDesktop);
        Run("ScreenCaptureService.CropImagePixelsExactFidelity", TestCropImagePixels);
        Run("WindowDetectorService.ZOrderAndFallback", TestWindowDetector);
        Run("AnnotationEngine.UndoRedoDraftLifecycle", TestAnnotationEngine);
        Run("AnnotationRenderer.RenderAllToolsAndMosaic", TestAnnotationRenderer);
        Run("ImageExportService.SavePngJpegBmpRoundtrip", TestImageExport);
        Run("SettingsService.SaveLoadAndCorruptFallback", TestSettingsService);
        Run("PinWindow.ZoomStepAndAnchorFraction", TestPinWindowZoomGeometry);
        Run("PinWindow.MipmapPolicySelection", TestPinMipmapSelection);
        Run("PinWindow.SmoothZoomConvergence", TestPinSmoothZoomConvergence);
        Run("PinWindow.FloatingAnchorNoDriftAndCursorLock", TestPinAnchorNoDriftAndCursorLock);
        Run("TextFontSizePolicy.PresetsStepClampCustomDrag", TestTextFontSizePolicy);
        Run("AppSettings.PinHotkeyFormatCloneAndSettingsNormalization", TestAppSettingsPinHotkeyPersistence);
        Run("AnnotationEngine.SnapshotIsolationAndMutationsUndoRedo", TestAnnotationSnapshotUndoAndMutations);
        Run("AnnotationRenderer.TextMeasureHitTestAndPinEditDesktop", TestAnnotationRendererTextAndPinDesktop);
        Run("CaptureOverlayWindow.FreeTextEditingSta", TestOverlayFreeTextEditingSta, requiresDesktop: true);
        Run("CaptureOverlayWindow.PinSecondaryEditSta", TestOverlayPinSecondaryEditSta, requiresDesktop: true);
        Run("PinWindow.HotkeysMenuUpdateDocumentAndLeakCheckSta", TestPinWindowHotkeysAndUpdateDocumentSta, requiresDesktop: true);
        Run("AppSettings.ThemeModesAndPersistence", TestAppSettingsThemeModesAndPersistence);
        Run("AnnotationGeometryPolicy.ApplyConstraint", TestAnnotationGeometryPolicy);
        Run("AnnotationEngine.NumberMarkerSequenceAndRender", TestNumberMarkerSequenceAndRender);
        Run("AnnotationRenderer.HighlighterUniformOpacity", TestHighlighterUniformOpacity);
        Run("PinHoverToolbarLayout.GeometryAndHitTest", TestPinHoverToolbarLayout);
        Run("CaptureOverlayWindow.P0FeaturesSta", TestCaptureOverlayP0FeaturesSta, requiresDesktop: true);
        Run("PinWindow.P0HoverBarAndThemeSta", TestPinWindowP0HoverBarAndThemeSta, requiresDesktop: true);
        Run("SettingsWindow.ThemeModeSta", TestSettingsWindowThemeModeSta, requiresDesktop: true);
        Run("OcrTextFormatter.CjkEnglishPunctuationAndDocument", TestOcrTextFormatter);
        Run("WindowsOcrService.RealOfflineRecognitionScaleAndZeroLeak", TestWindowsOcrRealScaleAndLeak);
        Run("VerticalImageStitcher.MultiStepStickyBarsAndEdgeCases", TestVerticalImageStitcherCases);
        Run("ScrollCaptureDriver.AutoManualPauseCancelAndCallbackSafety", TestScrollCaptureDriver);
        Run("AppSettings.P1PersistenceBackwardCompatibility", TestAppSettingsP1Persistence);
        Run("CaptureOverlayWindow.P1OcrAndScrollActionsSta", TestCaptureOverlayP1ActionsSta, requiresDesktop: true);
        Run("OcrResultWindow.RealOcrThemeCopyExportAndSwitchLangSta", TestOcrResultWindowSta, requiresDesktop: true);
        Run("ScrollCaptureWindowAndPinOcr.EndToEndSta", TestScrollWindowAndPinOcrSta, requiresDesktop: true);
        Run("PolygonSelectionPolicy.SimplifyAreaPointInAndFlatten", TestPolygonSelectionPolicyP2);
        Run("AnnotationRenderer.PolygonTransparentClipAndLocalComposite", TestAnnotationRendererPolygonClipAndLocalCompositeP2);
        Run("PinQuickAnnotateBarWindow.NonActivatingThemeAndPositioningSta", TestPinQuickAnnotateBarP2Sta, requiresDesktop: true);
        Run("CaptureOverlayWindow.P2PolygonFreeformAndTransparentExportSta", TestCaptureOverlayP2PolygonSta, requiresDesktop: true);
        Run("PinWindow.P2QuickAnnotateAndTransparentDisplaySta", TestPinWindowP2QuickAnnotateSta, requiresDesktop: true);
        Run("PinWindow.P2QuickAnnotateToFullSecondaryEditRoundtripSta", TestPinWindowP2QuickToSecondaryEditRoundtripSta, requiresDesktop: true);
        Run("ReviewFix.P1_01_PolygonNudgeClampAndTransparentExportSta", TestReviewP1_01_PolygonNudgeClampAndTransparentExport, requiresDesktop: true);
        Run("ReviewFix.P1_02_TextEditingRightClickAndEscSta", TestReviewP1_02_TextEditingRightClickAndEsc, requiresDesktop: true);
        Run("ReviewFix.P1_03_TextEditingDoubleClickSuppressSta", TestReviewP1_03_TextEditingDoubleClickSuppress, requiresDesktop: true);
        Run("ReviewFix.P1_04_PinHoverBarInvisibleHitTest", TestReviewP1_04_PinHoverBarInvisibleHitTest, requiresDesktop: true);
        Run("ReviewFix.P1_05_PinQuickUndoRedoDraftIsolationSta", TestReviewP1_05_PinQuickUndoRedoDraftIsolation, requiresDesktop: true);
        Run("ReviewFix.P1_06_PinQuickSpacePanResetOnFocusLossSta", TestReviewP1_06_PinQuickSpacePanResetOnFocusLoss, requiresDesktop: true);
        Run("ReviewFix.P1_07_StitchResyncAndDriverNoMatchPause", TestReviewP1_07_StitchResyncAndDriverNoMatchPause);
        Run("ReviewFix.P1_08_DriverPauseResumeModes", TestReviewP1_08_DriverPauseResumeModes);
        Run("ReviewFix.P1_09_ProgressSequenceAndWindowStaleGuard", TestReviewP1_09_ProgressSequenceAndWindowStaleGuard);
        Run("ReviewFix.P1_10_LowTextureUnchangedAndBottomBehavior", TestReviewP1_10_LowTextureUnchangedAndBottomBehavior);
        Run("ReviewFix.P1_11_ScrollbarScrubAndNoScrollbarPreservation", TestReviewP1_11_ScrollbarScrubAndNoScrollbarPreservation);
        Run("ReviewFix.P1_12_OcrPremultipliedFlattenAndTransparentRecognition", TestReviewP1_12_OcrPremultipliedFlattenAndTransparentRecognition);
        Run("ReviewFix.P1_13_ScrollCaptureGuardsAndPinHideRestoreSta", TestReviewP1_13_ScrollCaptureGuardsAndPinHideRestore, requiresDesktop: true);
        Run("ReviewFix.P2_01_ImageExportAtomicSave", TestReviewP2_01_ImageExportAtomicSave);
        Run("ReviewFix.P2_02_AnnotationNullCroppedParamName", TestReviewP2_02_AnnotationNullCroppedParamName);
        Run("ReviewFix.P2_03_OverlayDoubleClickResizeHandleNotCompleteSta", TestReviewP2_03_OverlayDoubleClickResizeHandleNotComplete, requiresDesktop: true);
        Run("ReviewFix.P2_04_PinRequestOcrExitsQuickAnnotateSta", TestReviewP2_04_PinRequestOcrExitsQuickAnnotate, requiresDesktop: true);

        Run("AppIconProvider.EmbeddedIcoTrayAndWindowIconSta", TestAppIconProviderEmbeddedIcoSta, requiresDesktop: true);
        Run("UIElementSnapshotSession.AsyncHierarchyZOrderOcclusionAndCancel", TestUIElementSnapshotSessionP3);
        Run("CaptureOverlayWindow.P3HoverHierarchyAnimationAndBottomCapsuleSta", TestCaptureOverlayP3HoverAnimationAndCapsuleSta, requiresDesktop: true);

        // P4: 几何标注（矩形 / 椭圆 / 箭头）点击选中与二次编辑 + Icon-A 图标替换
        Run("P4.ShapeHitTestBorderVsHollow", TestP4ShapeHitTestBorderVsHollow);
        Run("P4.ShapeHandlesAndResizeGeometry", TestP4ShapeHandlesAndResizeGeometry);
        Run("AppIconProvider.P4IconAAssetVerificationSta", TestP4IconAAssetVerification, requiresDesktop: true);
        Run("CaptureOverlayWindow.P4ShapeEditingWorkflowSta", TestP4OverlayShapeEditingWorkflowSta, requiresDesktop: true);
        Run("CaptureOverlayWindow.P4VisualScreenshotsSta", TestP4VisualScreenshotsSta, requiresDesktop: true);

        Console.WriteLine($"\n=== ZZsnap Test Summary: {_passed} passed, {_skipped} skipped, {_failed} failed ===");
        return _failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test, bool requiresDesktop = false)
    {
        if (_nameFilter is not null && !name.Contains(_nameFilter, StringComparison.OrdinalIgnoreCase)) return;
        if (_unitOnly && requiresDesktop)
        {
            _skipped++;
            Console.WriteLine($"[SKIP] {name}: requires desktop (excluded by --unit)");
            return;
        }
        if (requiresDesktop && !HasInteractiveDesktop())
        {
            _skipped++;
            Console.WriteLine($"[SKIP] {name}: no interactive desktop session available");
            return;
        }
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (SkipTestException ex)
        {
            _skipped++;
            Console.WriteLine($"[SKIP] {name}: {ex.Message}");
        }
        catch (Exception ex)
        {
            _failed++;
            string where = ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim() ?? "";
            Console.WriteLine($"[FAIL] {name}: {ex.Message} {where}");
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new Exception(msg);
    }

    private static CapturedDesktop CreateSyntheticDesktop(int originX, int originY, int width, int height)
    {
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int idx = y * stride + x * 4;
                pixels[idx + 0] = (byte)(x % 256);         // B
                pixels[idx + 1] = (byte)(y % 256);         // G
                pixels[idx + 2] = (byte)((x + y) % 256);   // R
                pixels[idx + 3] = 255;                     // A
            }
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        var bounds = new PhysicalRect(originX, originY, width, height);
        return new CapturedDesktop
        {
            Image = bmp,
            BgraPixels = pixels,
            Stride = stride,
            VirtualBounds = bounds,
            Monitors = new[] { new MonitorInfo("DISPLAY1", bounds, 1.0, 1.0, true) }
        };
    }

    private static void TestPhysicalRect()
    {
        var norm = PhysicalRect.Normalize(200, 300, 50, 100);
        Assert(norm == new PhysicalRect(50, 100, 150, 200), $"Unexpected normalize: {norm}");
        Assert(norm.Contains(50, 100), "Should contain top-left");
        Assert(!norm.Contains(200, 300), "Right/Bottom should be exclusive");

        var neg = new PhysicalRect(-1920, 0, 3840, 1080);
        var win = new PhysicalRect(-2000, -50, 500, 500);
        var clipped = neg.Intersect(win);
        Assert(clipped == new PhysicalRect(-1920, 0, 420, 450), $"Unexpected intersect: {clipped}");
    }

    private static void TestCapturedDesktop()
    {
        var desktop = CreateSyntheticDesktop(-1920, 0, 200, 100);
        var c = desktop.GetPixelColorAtVirtualPos(-1910, 20);
        // image pos = (10, 20) => B=10, G=20, R=30
        Assert(c == new RgbColor(30, 20, 10), $"Unexpected color: {c}");
        Assert(c.ToHex() == "#1E140A", $"Unexpected hex: {c.ToHex()}");

        var imgRect = desktop.VirtualToImageRect(new PhysicalRect(-1910, 10, 50, 40));
        Assert(imgRect == new PhysicalRect(10, 10, 50, 40), $"Unexpected VirtualToImageRect: {imgRect}");
    }

    private static void TestCropImagePixels()
    {
        var desktop = CreateSyntheticDesktop(0, 0, 120, 80);
        var svc = new ScreenCaptureService();
        var cropped = svc.CropImagePixels(desktop, new PhysicalRect(10, 20, 40, 30));
        Assert(cropped.PixelWidth == 40 && cropped.PixelHeight == 30, "Cropped dimensions mismatch");
        Assert(cropped.IsFrozen, "Cropped BitmapSource must be frozen");

        byte[] buf = new byte[40 * 30 * 4];
        cropped.CopyPixels(buf, 40 * 4, 0);
        // Top-left of crop corresponds to (10, 20): B=10, G=20, R=30
        Assert(buf[0] == 10 && buf[1] == 20 && buf[2] == 30, $"Cropped pixel mismatch: {buf[2]},{buf[1]},{buf[0]}");
    }

    private static void TestWindowDetector()
    {
        var desktop = CreateSyntheticDesktop(0, 0, 1920, 1080);
        var detector = new WindowDetectorService();
        var candidates = new List<WindowCandidate>
        {
            new((IntPtr)1, "Front", new PhysicalRect(100, 100, 400, 300), 0),
            new((IntPtr)2, "Back", new PhysicalRect(50, 50, 800, 600), 1),
        };
        var hitFront = detector.FindSnapRectAtVirtualPoint(150, 150, candidates, desktop);
        Assert(hitFront == new PhysicalRect(100, 100, 400, 300), $"Expected front window, got {hitFront}");

        var hitBack = detector.FindSnapRectAtVirtualPoint(60, 60, candidates, desktop);
        Assert(hitBack == new PhysicalRect(50, 50, 800, 600), $"Expected back window, got {hitBack}");

        var fallback = detector.FindSnapRectAtVirtualPoint(1800, 900, candidates, desktop);
        Assert(fallback == desktop.VirtualBounds, $"Expected monitor fallback, got {fallback}");
    }

    private static void TestAnnotationEngine()
    {
        var engine = new AnnotationEngine();
        Assert(!engine.CanUndo && !engine.CanRedo, "Initial stacks should be empty");

        // Empty draft should be ignored on commit
        engine.ActiveDraft = new TextAnnotation { X = 10, Y = 10, Text = "   " };
        engine.CommitDraft();
        Assert(engine.Items.Count == 0, "Blank text should not commit");

        engine.ActiveDraft = new ShapeAnnotation
        {
            ShapeKind = AnnotationToolKind.Rectangle,
            StartX = 10, StartY = 10, EndX = 80, EndY = 60
        };
        engine.CommitDraft();
        Assert(engine.Items.Count == 1 && engine.CanUndo, "Committed shape should be in Items");

        Assert(engine.Undo() && engine.Items.Count == 0 && engine.CanRedo, "Undo failed");
        Assert(engine.Redo() && engine.Items.Count == 1 && !engine.CanRedo, "Redo failed");
        engine.Clear();
        Assert(engine.Items.Count == 0 && !engine.CanUndo && !engine.CanRedo, "Clear failed");
    }

    private static void TestAnnotationRenderer()
    {
        var desktop = CreateSyntheticDesktop(0, 0, 200, 150);
        var captureSvc = new ScreenCaptureService();
        var sel = new PhysicalRect(20, 20, 120, 100);

        var plain = AnnotationRenderer.RenderFinalBitmap(desktop, sel, Array.Empty<AnnotationItem>(), captureSvc);
        Assert(plain.PixelWidth == 120 && plain.PixelHeight == 100, "Plain final size mismatch");

        var brush = new BrushAnnotation { StrokeColor = Color.FromRgb(255, 0, 0), StrokeThickness = 4 };
        brush.Points.Add(new Point(30, 30));
        brush.Points.Add(new Point(90, 80));

        var mosaic = new MosaicAnnotation { BlockSize = 10, BrushRadius = 15 };
        mosaic.Points.Add(new Point(40, 60));
        mosaic.Points.Add(new Point(80, 60));

        var items = new List<AnnotationItem>
        {
            new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 25, StartY = 25, EndX = 100, EndY = 90, StrokeColor = Color.FromRgb(255, 0, 0), StrokeThickness = 3 },
            new ShapeAnnotation { ShapeKind = AnnotationToolKind.Ellipse, StartX = 35, StartY = 35, EndX = 95, EndY = 85, StrokeColor = Color.FromRgb(0, 255, 0), StrokeThickness = 3 },
            new ShapeAnnotation { ShapeKind = AnnotationToolKind.Arrow, StartX = 30, StartY = 100, EndX = 110, EndY = 40, StrokeColor = Color.FromRgb(0, 180, 255), StrokeThickness = 4 },
            brush,
            mosaic,
            new TextAnnotation { X = 30, Y = 40, Text = "ZZsnap测试", FontSize = 18, StrokeColor = Color.FromRgb(255, 255, 0) }
        };

        var annotated = AnnotationRenderer.RenderFinalBitmap(desktop, sel, items, captureSvc);
        Assert(annotated.PixelWidth == 120 && annotated.PixelHeight == 100, "Annotated final size mismatch");

        byte[] p1 = new byte[120 * 100 * 4];
        byte[] p2 = new byte[120 * 100 * 4];
        plain.CopyPixels(p1, 120 * 4, 0);
        annotated.CopyPixels(p2, 120 * 4, 0);
        int diffBytes = 0;
        for (int i = 0; i < p1.Length; i++)
            if (p1[i] != p2[i]) diffBytes++;
        Assert(diffBytes > 1000, $"Expected visible annotation pixels, diffBytes={diffBytes}");
    }

    private static void TestImageExport()
    {
        var desktop = CreateSyntheticDesktop(0, 0, 64, 48);
        var exporter = new ImageExportService();
        string tempDir = Path.Combine(Path.GetTempPath(), "ZZsnap_Tests_" + Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var fmt in new[] { SaveImageFormat.Png, SaveImageFormat.Jpeg, SaveImageFormat.Bmp })
            {
                string path = exporter.GenerateDefaultFilePath(tempDir, fmt);
                exporter.SaveToFile(desktop.Image, path, fmt);
                Assert(File.Exists(path) && new FileInfo(path).Length > 100, $"Failed saving {fmt} at {path}");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static void TestSettingsService()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"zzsnap_settings_{Guid.NewGuid():N}.json");
        try
        {
            var svc = new SettingsService(tempFile);
            var def = svc.Load();
            Assert(def.CaptureHotkeyVirtualKey == 0x41, "Default key should be A");

            def.CaptureHotkeyModifiers = HotkeyModifiers.Alt;
            def.CaptureHotkeyVirtualKey = 0x51; // Q
            def.DefaultSaveFormat = SaveImageFormat.Jpeg;
            svc.Save(def);

            var reloaded = new SettingsService(tempFile).Load();
            Assert(reloaded.CaptureHotkeyModifiers == HotkeyModifiers.Alt && reloaded.CaptureHotkeyVirtualKey == 0x51, "Hotkey roundtrip failed");
            Assert(reloaded.DefaultSaveFormat == SaveImageFormat.Jpeg, "Format roundtrip failed");

            File.WriteAllText(tempFile, "{ corrupt json !!!");
            var fallback = new SettingsService(tempFile).Load();
            Assert(fallback.CaptureHotkeyVirtualKey == 0x41, "Corrupt JSON should fallback cleanly");
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    // ───────────────────────── 贴图 Direct2D / 平滑缩放纯函数单测 ─────────────────────────

    private static void TestPinWindowZoomGeometry()
    {
        // 缩放步进 1.12× 与 25%–400% 钳制；快速连续滚轮动量按目标值累加
        Assert(Math.Abs(PinZoomGeometry.ComputeTargetZoom(1.0, 1) - 1.12) < 1e-9, "target zoom step 1.12 mismatch");
        Assert(Math.Abs(PinZoomGeometry.ComputeTargetZoom(1.0, -1) - 1.0 / 1.12) < 1e-9, "target zoom -1 step mismatch");
        Assert(Math.Abs(PinZoomGeometry.ComputeTargetZoom(1.0, 100) - 4.0) < 1e-9, "max zoom clamp failed");
        Assert(Math.Abs(PinZoomGeometry.ComputeTargetZoom(1.0, -100) - 0.25) < 1e-9, "min zoom clamp failed");
        double accumulated = 1.0;
        for (int i = 0; i < 6; i++) accumulated = PinZoomGeometry.ComputeTargetZoom(accumulated, 1);
        Assert(Math.Abs(accumulated - Math.Pow(1.12, 6)) < 1e-9, "wheel momentum accumulation mismatch");
        Assert(Math.Abs(PinZoomGeometry.ComputeTargetZoom(4.0, 1) - 4.0) < 1e-9 && Math.Abs(PinZoomGeometry.ComputeTargetZoom(0.25, -1) - 0.25) < 1e-9, "boundary saturation failed");
        Assert(Math.Abs(PinZoomGeometry.ComputeTargetZoom(double.NaN, 1) - 1.12) < 1e-9 && Math.Abs(PinZoomGeometry.ComputeTargetZoom(1.5, double.NaN) - 1.5) < 1e-9, "non-finite inputs not guarded");

        // 物理光标比例锚点（正/负坐标），窗口外回退中心
        var start = new PhysicalRect(100, 200, 400, 300);
        Assert(PinZoomGeometry.TryComputeAnchorFraction(start, 200, 350, out double fx0, out double fy0)
            && Math.Abs(fx0 - 0.25) < 1e-9 && Math.Abs(fy0 - 0.5) < 1e-9, "anchor fraction mismatch");
        Assert(!PinZoomGeometry.TryComputeAnchorFraction(start, 50, 100, out fx0, out fy0) && fx0 == 0.5 && fy0 == 0.5, "outside point should fallback to center");
        var negStart = new PhysicalRect(-1920, -10, 301, 207);
        Assert(PinZoomGeometry.TryComputeAnchorFraction(negStart, -1790, 90, out double nfx, out double nfy), "negative coords anchor lookup failed");
        Assert(Math.Abs(nfx - (-1790 + 1920) / 301.0) < 1e-12 && Math.Abs(nfy - (90 + 10) / 207.0) < 1e-12, "negative coords anchor fraction mismatch");

        // 浮点取整辅助
        var roundedFloat = PinZoomGeometry.RoundToPhysicalRect(new PinFloatingRect(10.4, -20.6, 199.5, 150.4));
        Assert(roundedFloat == new PhysicalRect(10, -21, 200, 150), $"RoundToPhysicalRect mismatch: {roundedFloat}");
    }

    private static void TestPinMipmapSelection()
    {
        Assert(PinZoomGeometry.MipScales.Length == 5 && PinZoomGeometry.MipScales[0] == 1.0
            && PinZoomGeometry.MipScales[1] == 0.70 && PinZoomGeometry.MipScales[2] == 0.50
            && PinZoomGeometry.MipScales[3] == 0.35 && PinZoomGeometry.MipScales[4] == 0.25, "5-level mip scale table mismatch");

        // 100% 精确态：100% Mip + NEAREST_NEIGHBOR(0)，1:1 像素级锐利
        Assert(PinZoomGeometry.SelectMipIndex(1.0) == 0 && PinZoomGeometry.SelectMipInterpolationMode(1.0) == 0, "100% must use mip0 + nearest");
        Assert(PinZoomGeometry.SelectMipIndex(1.0019) == 0 && PinZoomGeometry.SelectMipInterpolationMode(1.0019) == 0, "within 0.002 of 100% must use nearest");
        Assert(PinZoomGeometry.SelectMipIndex(0.9981) == 0 && PinZoomGeometry.SelectMipInterpolationMode(0.9981) == 0, "within 0.002 below 100% must use nearest");
        // 超出 0.002 容差：100% Mip + LINEAR(1)；放大仅用 100% Mip + LINEAR
        Assert(PinZoomGeometry.SelectMipIndex(1.0021) == 0 && PinZoomGeometry.SelectMipInterpolationMode(1.0021) == 1, "just outside 0.002 uses linear on mip0");
        Assert(PinZoomGeometry.SelectMipIndex(2.0) == 0 && PinZoomGeometry.SelectMipInterpolationMode(2.0) == 1, "zoom-in must use 100% mip with linear");
        Assert(PinZoomGeometry.SelectMipIndex(4.0) == 0 && PinZoomGeometry.SelectMipInterpolationMode(4.0) == 1, "400% mip/interp mismatch");

        // 精确边界：选满足 mipScale >= zoom 的最小一级
        Assert(PinZoomGeometry.SelectMipIndex(0.70) == 1, "70% exact boundary should select 70% mip");
        Assert(PinZoomGeometry.SelectMipIndex(0.72) == 0, "72% should select 100% mip (ratio 1.389)");
        Assert(PinZoomGeometry.SelectMipIndex(0.60) == 1, "60% should select 70% mip");
        Assert(PinZoomGeometry.SelectMipIndex(0.50) == 2 && PinZoomGeometry.SelectMipIndex(0.51) == 1, "50% boundary mismatch");
        Assert(PinZoomGeometry.SelectMipIndex(0.35) == 3 && PinZoomGeometry.SelectMipIndex(0.36) == 2, "35% boundary mismatch");
        Assert(PinZoomGeometry.SelectMipIndex(0.25) == 4 && PinZoomGeometry.SelectMipIndex(0.26) == 3, "25% boundary mismatch");

        // 在 [0.25, 1.0) 逐点验证：选中满足 mipScale >= zoom 的最小 Mip，倍率永远落在 [1.0, 1.43]（奈奎斯特采样）
        double maxRatio = 0.0;
        double minRatio = double.MaxValue;
        for (int i = 0; i <= 7500; i++)
        {
            double zoom = 0.25 + i * (0.75 / 7500.0);
            if (Math.Abs(zoom - 1.0) < 0.002) continue;
            int mip = PinZoomGeometry.SelectMipIndex(zoom);
            Assert(mip >= 0 && mip <= 4, $"zoom {zoom} selected invalid mip {mip}");
            double scale = PinZoomGeometry.MipScales[mip];
            Assert(scale + 1e-12 >= zoom, $"mip scale {scale} smaller than zoom {zoom}");
            // 最小合格级：(0.70, 1.0) 区间内 100% Mip 本身即最小满足 >= zoom 的级别，倍率 1.0/zoom ≤ 1.43
            Assert(mip == 4 || PinZoomGeometry.MipScales[mip + 1] + 1e-12 < zoom, $"mip {mip} is not the smallest qualifying mip for zoom {zoom}");
            double ratio = PinZoomGeometry.GetEffectiveSampleRatio(zoom, mip);
            Assert(ratio >= 1.0 - 1e-9 && ratio <= 1.43 + 1e-9, $"sample ratio {ratio} out of [1.0, 1.43] at zoom {zoom} (mip {mip})");
            maxRatio = Math.Max(maxRatio, ratio);
            minRatio = Math.Min(minRatio, ratio);
            Assert(PinZoomGeometry.SelectMipInterpolationMode(zoom) == 1, $"downscale zoom {zoom} must use LINEAR");
        }
        Assert(minRatio >= 1.0 - 1e-9 && maxRatio <= 1.43 + 1e-9 && maxRatio > 1.38, $"ratio coverage unexpected: min={minRatio}, max={maxRatio}");

        // 任意非 100% 缩放均为双线性
        foreach (double z in new[] { 0.25, 0.35, 0.5, 0.7, 0.9, 1.1, 1.93 })
            Assert(PinZoomGeometry.SelectMipInterpolationMode(z) == 1, $"expected LINEAR at zoom {z}");
    }

    private static void TestPinSmoothZoomConvergence()
    {
        const double dt = 1.0 / 60.0;
        // 非正/非有限 dt 不推进
        Assert(PinZoomGeometry.ComputeAnimatedZoom(1.0, 2.0, 0) == 1.0, "dt=0 must not move");
        Assert(PinZoomGeometry.ComputeAnimatedZoom(1.0, 2.0, -0.01) == 1.0, "negative dt must not move");
        Assert(PinZoomGeometry.ComputeAnimatedZoom(1.0, 2.0, double.NaN) == 1.0, "NaN dt must not move");
        // 单帧公式：current + (target − current) × (1 − exp(−24 × min(dt, 0.05)))
        double expected = 1.0 + (2.0 - 1.0) * (1.0 - Math.Exp(-24.0 * dt));
        Assert(Math.Abs(PinZoomGeometry.ComputeAnimatedZoom(1.0, 2.0, dt) - expected) < 1e-12, "exponential step formula mismatch");
        // dt 上限 0.05：长卡顿恢复后一帧不会跳变到位
        Assert(Math.Abs(PinZoomGeometry.ComputeAnimatedZoom(1.0, 4.0, 10.0) - PinZoomGeometry.ComputeAnimatedZoom(1.0, 4.0, 0.05)) < 1e-12, "dt clamp 0.05 mismatch");
        Assert(Math.Abs(PinZoomGeometry.ComputeAnimatedZoom(1.0, 4.0, 10.0) - 4.0) > 0.5, "single long frame must not snap to target");

        // 60 帧/秒驱动 100% → 200% → 40% → 100%：每段单调不过冲，在 0.0012 阈值精确落位
        double current = 1.0;
        double[] targets = { 2.0, 0.40, 1.0 };
        int totalFrames = 0;
        var legFrames = new List<int>();
        foreach (double target in targets)
        {
            int frames = 0;
            while (frames < 300)
            {
                double prev = current;
                double next = PinZoomGeometry.ComputeAnimatedZoom(current, target, dt);
                frames++;
                totalFrames++;
                if (target > prev)
                    Assert(next >= prev - 1e-15 && next <= target + 1e-15, $"zoom-in overshoot/regression at frame {frames}: {prev} -> {next} (target {target})");
                else
                    Assert(next <= prev + 1e-15 && next >= target - 1e-15, $"zoom-out overshoot/regression at frame {frames}: {prev} -> {next} (target {target})");
                current = next;
                if (current == target) break;
            }
            Assert(current == target, $"zoom animation did not settle exactly to {target} within 300 frames (at {current})");
            Assert(frames >= 8 && frames <= 40, $"settle frame count unreasonable for target {target}: {frames}");
            legFrames.Add(frames);
        }
        Assert(totalFrames >= 30 && totalFrames <= 100, $"total settle frames unreasonable: {totalFrames}");

        // 逐帧差值严格递减（指数收敛），且前 12 帧无任何一帧跳变到位
        double c = 1.0;
        double prevDiff = 1.0;
        for (int i = 0; i < 12; i++)
        {
            double n = PinZoomGeometry.ComputeAnimatedZoom(c, 2.0, dt);
            double diff = Math.Abs(2.0 - n);
            Assert(diff < prevDiff, $"frame difference did not shrink at frame {i}: {diff} >= {prevDiff}");
            Assert(n != 2.0, "should not have snapped within first 12 frames");
            c = n;
            prevDiff = diff;
        }

        // 收敛阈值 0.0012 边界：剩余 0.0017 时下一帧落位；剩余 0.0020 时下一帧尚未落位
        Assert(PinZoomGeometry.ComputeAnimatedZoom(2.0 - 0.0017, 2.0, dt) == 2.0, "should snap when next-frame gap < 0.0012");
        Assert(PinZoomGeometry.ComputeAnimatedZoom(2.0 - 0.0020, 2.0, dt) != 2.0, "should not snap when next-frame gap > 0.0012");
        // 目标与当前相等时保持稳定
        Assert(PinZoomGeometry.ComputeAnimatedZoom(1.5, 1.5, dt) == 1.5, "stable target must not drift");
    }

    private static void TestPinAnchorNoDriftAndCursorLock()
    {
        const int pixelW = 333;
        const int pixelH = 217;
        var start = new PhysicalRect(-1920, -40, pixelW, pixelH);
        const int cursorX = -1800;
        const int cursorY = 20;
        var anchor = PinZoomAnchor.CreateFromBounds(start, cursorX, cursorY);
        Assert(anchor.IsValid && Math.Abs(anchor.AnchorScreenX - cursorX) < 1e-9 && Math.Abs(anchor.AnchorScreenY - cursorY) < 1e-9, "initial float anchor must equal cursor");
        double fx = anchor.FractionX;
        double fy = anchor.FractionY;
        Assert(Math.Abs(fx - 120.0 / 333.0) < 1e-12 && Math.Abs(fy - 60.0 / 217.0) < 1e-12, "initial anchor fractions mismatch");

        // 3px 锁定容差
        Assert(anchor.IsCursorLocked(cursorX, cursorY), "0px move must stay locked");
        Assert(anchor.IsCursorLocked(cursorX + 3, cursorY - 3), "3px move must stay locked");
        Assert(anchor.IsCursorLocked(cursorX - 3, cursorY + 3), "-3px move must stay locked");
        Assert(!anchor.IsCursorLocked(cursorX + 4, cursorY), "+4px move must release lock");
        Assert(!anchor.IsCursorLocked(cursorX, cursorY - 4), "-4px move must release lock");

        // 固定光标连续 40 次变焦（负物理坐标、非整除尺寸）：重复使用同一浮点锚点，无累计漂移，四舍五入后误差 ≤ 0.5px
        var baseAnchor = anchor;
        double zoom = 1.0;
        int[] steps = { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 3, 3, 3, 5, -2, -2, -4, -7, -3, 2, 2, 2, 6, -9, 1, 1, 1, 1, 4, -3, -3, 8, 2, -5, 1, 1, -1, -1, 2, -2 };
        double maxError = 0.0;
        foreach (int step in steps)
        {
            zoom = PinZoomGeometry.ComputeTargetZoom(zoom, step);
            Assert(zoom >= 0.25 - 1e-12 && zoom <= 4.0 + 1e-12, $"zoom out of range: {zoom}");
            PhysicalRect rounded = baseAnchor.GetRoundedBounds(pixelW, pixelH, zoom);
            int expW = Math.Max(1, (int)Math.Round(pixelW * zoom, MidpointRounding.AwayFromZero));
            int expH = Math.Max(1, (int)Math.Round(pixelH * zoom, MidpointRounding.AwayFromZero));
            Assert(rounded.Width == expW && rounded.Height == expH, $"size mismatch at zoom {zoom}: {rounded} expected {expW}x{expH}");
            double ax = rounded.X + fx * rounded.Width;
            double ay = rounded.Y + fy * rounded.Height;
            double ex = Math.Abs(ax - cursorX);
            double ey = Math.Abs(ay - cursorY);
            maxError = Math.Max(maxError, Math.Max(ex, ey));
            Assert(ex <= 0.5 + 1e-9 && ey <= 0.5 + 1e-9, $"anchor drift at zoom {zoom}: screen=({ax},{ay}) err=({ex},{ey})");
            Assert(Math.Abs(baseAnchor.AnchorScreenX - cursorX) < 1e-9 && Math.Abs(baseAnchor.AnchorScreenY - cursorY) < 1e-9, "stored float anchor must never be recomputed from rounded bounds");
        }
        Assert(maxError <= 0.5 + 1e-9, $"cumulative anchor drift exceeded 0.5px: maxError={maxError}");
        Assert(Math.Abs(baseAnchor.FractionX - fx) < 1e-15 && Math.Abs(baseAnchor.FractionY - fy) < 1e-15, "anchor fractions must remain untouched across repeated wheels");

        // 连续动画插值域（浮点矩形）：锚点位置严格守恒，无任何取整误差累积
        foreach (double z in new[] { 0.25, 0.3517, 0.4, 0.5, 0.6999, 1.0, 1.3, 2.0, 4.0 })
        {
            PinFloatingRect fr = baseAnchor.GetFloatingRect(pixelW, pixelH, z);
            Assert(Math.Abs(fr.Width - pixelW * z) < 1e-9 && Math.Abs(fr.Height - pixelH * z) < 1e-9, "float rect size mismatch");
            Assert(Math.Abs(fr.X + fx * fr.Width - cursorX) < 1e-9 && Math.Abs(fr.Y + fy * fr.Height - cursorY) < 1e-9, $"float anchor not conserved at zoom {z}");
        }

        // 鼠标明显移动 > 3px：基于当前浮点矩形重算锚点，新锚点落在新光标处
        PinFloatingRect currentFloat = baseAnchor.GetFloatingRect(pixelW, pixelH, 1.6);
        int newCursorX = (int)Math.Round(currentFloat.X + 0.25 * currentFloat.Width, MidpointRounding.AwayFromZero);
        int newCursorY = (int)Math.Round(currentFloat.Y + 0.75 * currentFloat.Height, MidpointRounding.AwayFromZero);
        PinZoomAnchor moved = baseAnchor.MoveCursorTo(currentFloat, newCursorX, newCursorY);
        Assert(moved.IsValid, "moved anchor invalid");
        Assert(Math.Abs(moved.AnchorScreenX - newCursorX) < 0.5 + 1e-9 && Math.Abs(moved.AnchorScreenY - newCursorY) < 0.5 + 1e-9, "moved anchor should land on new cursor");
        Assert(Math.Abs(moved.FractionX - 0.25) < 0.005 && Math.Abs(moved.FractionY - 0.75) < 0.005, $"moved fractions unexpected: {moved.FractionX},{moved.FractionY}");
        Assert(moved.IsCursorLocked(newCursorX - 2, newCursorY + 2), "moved anchor should lock to its new cursor baseline");
        Assert(!moved.IsCursorLocked(newCursorX + 5, newCursorY), "moved anchor lock exceeded 3px");

        // 光标在浮点矩形外时回退中心 0.5/0.5
        PinZoomAnchor outside = baseAnchor.MoveCursorTo(currentFloat, (int)currentFloat.X - 50, (int)currentFloat.Y - 50);
        Assert(Math.Abs(outside.FractionX - 0.5) < 1e-12 && Math.Abs(outside.FractionY - 0.5) < 1e-12, "outside cursor should fallback to center anchor");
        Assert(Math.Abs(outside.AnchorScreenX - (currentFloat.X + 0.5 * currentFloat.Width)) < 1e-9 && Math.Abs(outside.AnchorScreenY - (currentFloat.Y + 0.5 * currentFloat.Height)) < 1e-9, "outside cursor anchor should be float rect center");

        // 居中重置锚点：中心点固定
        var centered = PinZoomAnchor.CreateCentered(currentFloat, 10, 20);
        Assert(Math.Abs(centered.AnchorScreenX - (currentFloat.X + currentFloat.Width * 0.5)) < 1e-9 && Math.Abs(centered.AnchorScreenY - (currentFloat.Y + currentFloat.Height * 0.5)) < 1e-9, "centered anchor mismatch");
        Assert(centered.FractionX == 0.5 && centered.FractionY == 0.5 && centered.IsCursorLocked(12, 18), "centered anchor fraction/lock mismatch");

        // 正坐标整型场景：中心 / 左上角 / 右下角锚点不动
        var centerAnchor = new PinZoomAnchor { AnchorScreenX = 300, AnchorScreenY = 350, FractionX = 0.5, FractionY = 0.5, IsValid = true };
        PhysicalRect cb = centerAnchor.GetRoundedBounds(400, 300, 1.1);
        Assert(cb.Width == 440 && cb.Height == 330 && cb.X == 80 && cb.Y == 185, $"center anchor bounds mismatch: {cb}");
        Assert(Math.Abs(cb.X + 0.5 * cb.Width - 300) <= 0.5 && Math.Abs(cb.Y + 0.5 * cb.Height - 350) <= 0.5, "center anchor drift");
        var tlAnchor = new PinZoomAnchor { AnchorScreenX = 100, AnchorScreenY = 200, FractionX = 0.0, FractionY = 0.0, IsValid = true };
        PhysicalRect tb2 = tlAnchor.GetRoundedBounds(400, 300, 0.5);
        Assert(tb2.X == 100 && tb2.Y == 200 && tb2.Width == 200 && tb2.Height == 150, $"top-left anchor moved: {tb2}");
        var brAnchor = new PinZoomAnchor { AnchorScreenX = 500, AnchorScreenY = 500, FractionX = 1.0, FractionY = 1.0, IsValid = true };
        PhysicalRect bb = brAnchor.GetRoundedBounds(400, 300, 0.5);
        Assert(bb.X + bb.Width == 500 && bb.Y + bb.Height == 500 && bb.Width == 200 && bb.Height == 150, $"bottom-right anchor moved: {bb}");
    }

    // ───────────────────────── 文字字号策略纯函数单测 ─────────────────────────

    private static void TestTextFontSizePolicy()
    {
        double[] expected = { 12, 14, 16, 18, 20, 24, 28, 32, 36, 44, 56, 72, 96, 128 };
        Assert(ReferenceEquals(TextFontSizePolicy.Presets, TextFontSizePolicy.PresetSizes), "Presets alias must reference PresetSizes");
        Assert(TextFontSizePolicy.PresetSizes.Length == 14 && expected.Length == 14, "preset count mismatch");
        for (int i = 0; i < expected.Length; i++)
            Assert(Math.Abs(TextFontSizePolicy.PresetSizes[i] - expected[i]) < 1e-9, $"preset {i} mismatch");
        Assert(TextFontSizePolicy.MinFontSize == 8 && TextFontSizePolicy.MaxFontSize == 240 && TextFontSizePolicy.DefaultFontSize == 28, "range/default mismatch");
        Assert(TextFontSizePolicy.Min == 8 && TextFontSizePolicy.Max == 240 && TextFontSizePolicy.Default == 28, "legacy aliases mismatch");

        // Clamp：上下界钳制、区间内原值保留、非有限值回退默认 28
        Assert(TextFontSizePolicy.Clamp(5) == 8, "clamp low");
        Assert(TextFontSizePolicy.Clamp(7.9) == 8, "clamp just below min");
        Assert(TextFontSizePolicy.Clamp(500) == 240, "clamp high");
        Assert(TextFontSizePolicy.Clamp(240.1) == 240, "clamp just above max");
        Assert(TextFontSizePolicy.Clamp(28) == 28, "clamp passthrough");
        Assert(TextFontSizePolicy.Clamp(44.5) == 44.5, "fraction inside range preserved");
        Assert(TextFontSizePolicy.Clamp(8) == 8 && TextFontSizePolicy.Clamp(240) == 240, "bounds inclusive");
        Assert(TextFontSizePolicy.Clamp(double.NaN) == 28, "NaN should fallback to default");
        Assert(TextFontSizePolicy.Clamp(double.PositiveInfinity) == 28 && TextFontSizePolicy.Clamp(double.NegativeInfinity) == 28, "infinite should fallback to default");

        // StepUp：28 → 32 → 36 → 44 → 56 → 72 → 96 → 128 → +2 … → 240 饱和
        Assert(TextFontSizePolicy.StepUp(28) == 32, "28 -> 32");
        Assert(TextFontSizePolicy.StepUp(8) == 12, "8 -> 12");
        Assert(TextFontSizePolicy.StepUp(12) == 14, "12 -> 14");
        Assert(TextFontSizePolicy.StepUp(14) == 16, "14 -> 16");
        Assert(TextFontSizePolicy.StepUp(30) == 32, "off-grid 30 -> 32");
        Assert(TextFontSizePolicy.StepUp(96) == 128, "96 -> 128");
        Assert(TextFontSizePolicy.StepUp(126) == 128, "off-grid 126 -> 128");
        Assert(TextFontSizePolicy.StepUp(128) == 130, "128 -> 130 (+2)");
        Assert(TextFontSizePolicy.StepUp(129) == 131, "129 -> 131 (+2)");
        Assert(TextFontSizePolicy.StepUp(238) == 240 && TextFontSizePolicy.StepUp(239) == 240 && TextFontSizePolicy.StepUp(240) == 240, "upper saturation");
        Assert(TextFontSizePolicy.CanStepUp(239) && !TextFontSizePolicy.CanStepUp(240), "CanStepUp boundary");

        // StepDown：28 → 24 → 20 → 18 → 16 → 14 → 12 → 10 → 8 饱和
        Assert(TextFontSizePolicy.StepDown(28) == 24, "28 -> 24");
        Assert(TextFontSizePolicy.StepDown(14) == 12, "14 -> 12");
        Assert(TextFontSizePolicy.StepDown(13) == 12, "13 -> 12");
        Assert(TextFontSizePolicy.StepDown(12) == 10, "12 -> 10 (-2 below min preset)");
        Assert(TextFontSizePolicy.StepDown(10) == 8 && TextFontSizePolicy.StepDown(8) == 8, "lower saturation 8");
        Assert(TextFontSizePolicy.StepDown(9) == 8, "9 -> 8");
        Assert(TextFontSizePolicy.StepDown(30) == 28, "off-grid 30 -> 28");
        Assert(TextFontSizePolicy.StepDown(240) == 128, "240 -> 128");
        Assert(TextFontSizePolicy.StepDown(127) == 96, "127 -> 96");
        Assert(TextFontSizePolicy.CanStepDown(9) && !TextFontSizePolicy.CanStepDown(8), "CanStepDown boundary");

        // 自定义字号解析：数字、px/pt 后缀、空白、四舍五入、钳制与非法输入
        (string Input, double Expected)[] validCases =
        {
            ("42", 42), (" 42 ", 42), ("135px", 135), ("135PX", 135), ("135Px", 135), ("135 px", 135),
            ("72pt", 72), (" 72 PT ", 72), ("44.5", 45), ("44.4", 44), ("44.6px", 45), ("+30", 30),
            ("1e2", 100), ("1e2px", 100), ("0.4", 8), ("0.5", 8), ("7.4", 8), ("1", 8), ("-50", 8),
            ("8", 8), ("240", 240), ("239.4", 239), ("239.5", 240), ("999", 240), ("1e9", 240),
            ("10000pt", 240), ("28.5", 29), ("29.5", 30), ("3.5e1", 35)
        };
        foreach (var (input, exp) in validCases)
        {
            bool ok = TextFontSizePolicy.TryParseCustomSize(input, out double parsed);
            Assert(ok, $"TryParseCustomSize should accept '{input}'");
            Assert(Math.Abs(parsed - exp) < 1e-12, $"TryParseCustomSize('{input}') = {parsed}, expected {exp}");
        }
        string?[] invalidCases =
        {
            null, "", "   ", "\t\n", "px", "pt", " px ", "abc", "12abc", "12pxx", "12 px extra", "12%", "$12",
            "NaN", "nanpx", "Infinity", "Infinitypx", "-Infinity", "1,5", "1,234", "0x10", "12.3.4", "--12", "12 34"
        };
        foreach (string? input in invalidCases)
        {
            bool ok = TextFontSizePolicy.TryParseCustomSize(input, out double parsed);
            Assert(!ok, $"TryParseCustomSize should reject '{input?.Replace("\n", "\\n")}'");
            Assert(parsed == 0, $"TryParseCustomSize('{input}') must write size=0 on failure, got {parsed}");
        }

        // 拖拽连续缩放：整数步进、比例换算、四舍五入、边界钳制、非有限输入防护
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, 0) == 28, "zero drag should keep size");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, 10) == 31, "28 * 1.1 = 30.8 -> 31");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, 50) == 42, "28 * 1.5 = 42");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, -10) == 25, "28 * 0.9 = 25.2 -> 25");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, -50) == 14, "28 * 0.5 = 14");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(40, 200, 200) == 80, "40 * 2 = 80");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(40, 200, 100) == 60, "40 * 1.5 = 60");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(40, 200, -100) == 20, "40 * 0.5 = 20");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(25, 100, -50) == 13, "12.5 should round away from zero to 13");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, -80) == 8, "5.6 clamps to min 8");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, -99) == 8, "0.28 clamps to min 8");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, -1000) == 8, "negative ratio clamps to min 8");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, 100000) == 240, "huge drag clamps to max 240");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(240, 100, 50) == 240, "max stays clamped");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(5, 100, 0) == 8, "start below range clamps first");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(500, 100, 0) == 240, "start above range clamps first");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(double.NaN, 100, 0) == 28, "NaN start falls back to default via Clamp");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 0, 50) == 240, "non-positive height falls back to 1.0 and saturates");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, double.NaN, 50) == 240, "NaN height falls back to 1.0");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, double.NaN) == 28, "NaN delta treated as 0");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, double.PositiveInfinity) == 28, "infinite delta treated as 0");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(28, 100, double.NegativeInfinity) == 28, "negative infinite delta treated as 0");

        // 单调性 + 整数精度 + 边界：多组起点/高度/拖拽增量扫描
        foreach (double start in new[] { 8.0, 12.0, 28.0, 42.0, 135.0, 200.0, 240.0 })
        {
            foreach (double h in new[] { 16.0, 100.0, 153.5, 460.0 })
            {
                double prev = double.NegativeInfinity;
                int distinct = 0;
                for (double delta = -h * 1.2; delta <= 900; delta += Math.Max(0.5, h / 40.0))
                {
                    double s = TextFontSizePolicy.ScaleFontSizeFromDrag(start, h, delta);
                    Assert(s >= 8 && s <= 240, $"drag size out of [8,240]: start={start}, h={h}, delta={delta}, s={s}");
                    Assert(s == Math.Round(s, MidpointRounding.AwayFromZero) && Math.Abs(s - Math.Round(s)) < 1e-9, $"drag size must be integer: {s}");
                    Assert(s >= prev - 1e-12, $"drag size must be monotonic non-decreasing: start={start}, h={h}, delta={delta}, prev={prev}, s={s}");
                    if (s > prev + 1e-12) distinct++;
                    prev = s;
                }
                Assert(distinct >= 2, "drag sweep should produce size changes");
            }
        }
        // 小增量连续拖动：同一整数步进内保持稳定，跨过半阈值才 +1
        for (double d = 0.0; d <= 0.4; d += 0.1)
        {
            double actual = TextFontSizePolicy.ScaleFontSizeFromDrag(100, 100, d);
            Assert(actual == 100, $"sub-half-pixel drag must stay 100 at delta={d}, got {actual}");
        }
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(100, 100, 0.6) == 101, "0.6% drag 100.6 -> 101");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(100, 100, 1.0) == 101, "1% drag 101");
        Assert(TextFontSizePolicy.ScaleFontSizeFromDrag(100, 100, 2.0) == 102, "2% drag 102");
    }

    // ───────────────────────── 配置 / 快照 / 渲染器 单元测试 ─────────────────────────

    private static void TestAppSettingsPinHotkeyPersistence()
    {
        var def = new AppSettings();
        Assert(def.PinHotkeyModifiers == (HotkeyModifiers.Control | HotkeyModifiers.Alt), $"default pin modifiers mismatch: {def.PinHotkeyModifiers}");
        Assert(def.PinHotkeyVirtualKey == 0x50, $"default pin virtual key mismatch: {def.PinHotkeyVirtualKey}");
        Assert(def.GetPinHotkeyDisplayString() == "Ctrl + Alt + P", $"default pin display mismatch: {def.GetPinHotkeyDisplayString()}");
        Assert(def.GetHotkeyDisplayString() == "Ctrl + Alt + A", $"default capture display mismatch: {def.GetHotkeyDisplayString()}");

        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.Control | HotkeyModifiers.Shift | HotkeyModifiers.Win, 0x41) == "Ctrl + Shift + Win + A", "modifier ordering mismatch");
        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.Alt, 0x70) == "Alt + F1", "Alt+F1 format mismatch");
        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.None, 0x2C) == "PrintScreen", "PrintScreen format mismatch");
        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.None, 0x20) == "Space", "Space format mismatch");
        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.None, 0x09) == "Tab", "Tab format mismatch");
        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.None, 0x87) == "F24", "F24 format mismatch");
        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.None, 0x05) == "VK_05", "unknown VK format mismatch");
        Assert(AppSettings.FormatHotkeyDisplayString(HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win, 0x30) == "Ctrl + Alt + Shift + Win + 0", "full modifier ordering mismatch");

        // Clone 必须是完全独立副本
        var original = new AppSettings
        {
            CaptureHotkeyModifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift,
            CaptureHotkeyVirtualKey = 0x51,
            PinHotkeyModifiers = HotkeyModifiers.Alt | HotkeyModifiers.Shift,
            PinHotkeyVirtualKey = 0x78,
            DefaultSaveDirectory = "D:\\ZZsnapShots",
            DefaultSaveFormat = SaveImageFormat.Jpeg,
            ColorCopyFormat = ColorCopyFormat.Rgb,
            LaunchAtStartup = true
        };
        AppSettings clone = original.Clone();
        Assert(clone.CaptureHotkeyModifiers == original.CaptureHotkeyModifiers && clone.CaptureHotkeyVirtualKey == original.CaptureHotkeyVirtualKey, "clone capture hotkey mismatch");
        Assert(clone.PinHotkeyModifiers == original.PinHotkeyModifiers && clone.PinHotkeyVirtualKey == original.PinHotkeyVirtualKey, "clone pin hotkey mismatch");
        Assert(clone.DefaultSaveDirectory == original.DefaultSaveDirectory && clone.DefaultSaveFormat == original.DefaultSaveFormat, "clone save settings mismatch");
        Assert(clone.ColorCopyFormat == original.ColorCopyFormat && clone.LaunchAtStartup == original.LaunchAtStartup, "clone misc mismatch");
        Assert(!ReferenceEquals(clone, original), "clone must be a new instance");
        clone.CaptureHotkeyVirtualKey = 0x57;
        clone.PinHotkeyVirtualKey = 0x45;
        clone.PinHotkeyModifiers = HotkeyModifiers.Control;
        clone.DefaultSaveDirectory = "E:\\Other";
        clone.DefaultSaveFormat = SaveImageFormat.Bmp;
        clone.ColorCopyFormat = ColorCopyFormat.Hex;
        clone.LaunchAtStartup = false;
        Assert(original.CaptureHotkeyVirtualKey == 0x51 && original.PinHotkeyVirtualKey == 0x78 && original.PinHotkeyModifiers == (HotkeyModifiers.Alt | HotkeyModifiers.Shift), "mutating clone leaked into original hotkeys");
        Assert(original.DefaultSaveDirectory == "D:\\ZZsnapShots" && original.DefaultSaveFormat == SaveImageFormat.Jpeg && original.ColorCopyFormat == ColorCopyFormat.Rgb && original.LaunchAtStartup, "mutating clone leaked into original settings");

        string tempDir = Path.Combine(Path.GetTempPath(), "ZZsnap_PinHotkey_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string settingsPath = Path.Combine(tempDir, "settings.json");
        try
        {
            // 旧版 settings.json 缺少 PinHotkey 字段：平滑回退 Ctrl+Alt+P，且 Save 后落盘
            File.WriteAllText(settingsPath, "{\n  \"CaptureHotkeyModifiers\": \"Control, Alt\",\n  \"CaptureHotkeyVirtualKey\": 65,\n  \"DefaultSaveDirectory\": \"C:\\\\Shots\",\n  \"DefaultSaveFormat\": \"Jpeg\",\n  \"ColorCopyFormat\": \"Rgb\",\n  \"LaunchAtStartup\": false\n}", new UTF8Encoding(false));
            var legacySvc = new SettingsService(settingsPath);
            AppSettings legacy = legacySvc.Load();
            Assert(legacy.PinHotkeyModifiers == (HotkeyModifiers.Control | HotkeyModifiers.Alt) && legacy.PinHotkeyVirtualKey == 0x50, "legacy JSON missing pin fields should fallback to Ctrl+Alt+P");
            Assert(legacy.GetPinHotkeyDisplayString() == "Ctrl + Alt + P", "legacy fallback pin display mismatch");
            Assert(legacy.CaptureHotkeyVirtualKey == 0x41 && legacy.DefaultSaveFormat == SaveImageFormat.Jpeg && legacy.ColorCopyFormat == ColorCopyFormat.Rgb, "legacy existing fields should be preserved");
            legacySvc.Save(legacy);
            string savedJson = File.ReadAllText(settingsPath, Encoding.UTF8);
            Assert(savedJson.Contains("PinHotkeyVirtualKey") && savedJson.Contains("PinHotkeyModifiers"), "Save should persist pin hotkey fields");
            AppSettings legacyReloaded = new SettingsService(settingsPath).Load();
            Assert(legacyReloaded.PinHotkeyModifiers == legacy.PinHotkeyModifiers && legacyReloaded.PinHotkeyVirtualKey == 0x50, "saved legacy pin hotkey roundtrip failed");

            // 非法 VK / 非法修饰键 / 裸字母 在 Load 时自动规范化
            (string Json, HotkeyModifiers ExpMods, int ExpVk)[] normalizeCases =
            {
                ("{\"PinHotkeyVirtualKey\":0}", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x50),
                ("{\"PinHotkeyVirtualKey\":300}", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x50),
                ("{\"PinHotkeyVirtualKey\":-5}", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x50),
                ("{\"PinHotkeyModifiers\":\"None\",\"PinHotkeyVirtualKey\":80}", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x50),
                ("{\"PinHotkeyModifiers\":\"None\",\"PinHotkeyVirtualKey\":32}", HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x50),
                ("{\"PinHotkeyModifiers\":\"None\",\"PinHotkeyVirtualKey\":112}", HotkeyModifiers.None, 0x70),
                ("{\"PinHotkeyModifiers\":255,\"PinHotkeyVirtualKey\":80}", HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win, 0x50),
                ("{\"PinHotkeyModifiers\":\"Control, Shift\",\"PinHotkeyVirtualKey\":120}", HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x78),
                ("{\"PinHotkeyModifiers\":\"Alt\",\"PinHotkeyVirtualKey\":65,\"CaptureHotkeyModifiers\":\"None\",\"CaptureHotkeyVirtualKey\":65}", HotkeyModifiers.Alt, 0x41)
            };
            foreach (var (json, expMods, expVk) in normalizeCases)
            {
                File.WriteAllText(settingsPath, json, new UTF8Encoding(false));
                AppSettings normalized = new SettingsService(settingsPath).Load();
                Assert(normalized.PinHotkeyModifiers == expMods && normalized.PinHotkeyVirtualKey == expVk, $"normalize failed for {json}: got {normalized.PinHotkeyModifiers}/{normalized.PinHotkeyVirtualKey}, expected {expMods}/{expVk}");
                if (json.Contains("CaptureHotkeyModifiers"))
                    Assert(normalized.CaptureHotkeyModifiers == (HotkeyModifiers.Control | HotkeyModifiers.Alt) && normalized.CaptureHotkeyVirtualKey == 0x41, "capture hotkey None+A must normalize to Ctrl+Alt+A");
            }

            // Save 路径同样规范化非法热键并正确往返合法自定义热键
            var svc = new SettingsService(settingsPath);
            var illegal = new AppSettings { PinHotkeyModifiers = HotkeyModifiers.None, PinHotkeyVirtualKey = 0x50 };
            svc.Save(illegal);
            Assert(svc.Current.PinHotkeyModifiers == (HotkeyModifiers.Control | HotkeyModifiers.Alt) && svc.Current.PinHotkeyVirtualKey == 0x50, "Save should normalize bare-letter pin hotkey to default");
            AppSettings afterIllegal = new SettingsService(settingsPath).Load();
            Assert(afterIllegal.PinHotkeyModifiers == (HotkeyModifiers.Control | HotkeyModifiers.Alt) && afterIllegal.PinHotkeyVirtualKey == 0x50, "normalized illegal pin hotkey should roundtrip");

            var custom = new AppSettings { PinHotkeyModifiers = HotkeyModifiers.Control | HotkeyModifiers.Shift, PinHotkeyVirtualKey = 0x78 };
            Assert(custom.GetPinHotkeyDisplayString() == "Ctrl + Shift + F9", "custom pin display mismatch");
            svc.Save(custom);
            AppSettings reloaded = new SettingsService(settingsPath).Load();
            Assert(reloaded.PinHotkeyModifiers == (HotkeyModifiers.Control | HotkeyModifiers.Shift) && reloaded.PinHotkeyVirtualKey == 0x78, "custom pin hotkey roundtrip failed");
            Assert(reloaded.GetPinHotkeyDisplayString() == "Ctrl + Shift + F9", "reloaded pin display mismatch");
            Assert(!File.Exists(settingsPath + ".tmp"), "Save must not leave .tmp file");
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    private static void TestAnnotationSnapshotUndoAndMutations()
    {
        static ShapeAnnotation Rect(double x1, double y1, double x2, double y2, Guid? id = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            ShapeKind = AnnotationToolKind.Rectangle,
            StartX = x1, StartY = y1, EndX = x2, EndY = y2,
            StrokeColor = Color.FromRgb(255, 59, 48),
            StrokeThickness = 3
        };
        static TextAnnotation Txt(string text, double x, double y, double fontSize = 28, Guid? id = null) => new()
        {
            Id = id ?? Guid.NewGuid(), X = x, Y = y, Text = text, FontSize = fontSize,
            StrokeColor = Color.FromRgb(255, 255, 0), StrokeThickness = 3
        };

        // ── 预载入：过滤非法项、按序克隆、逐条可回退 ──
        Guid preShapeId = Guid.NewGuid(), preTextId = Guid.NewGuid();
        var preShape = Rect(10, 20, 110, 90, preShapeId);
        var preText = Txt("原文字", 30, 40, 32, preTextId);
        var invalidBlank = Txt("   ", 0, 0, 28);
        var invalidTiny = Rect(0, 0, 1, 0);
        var invalidKind = new ShapeAnnotation { ShapeKind = AnnotationToolKind.Text, StartX = 0, StartY = 0, EndX = 50, EndY = 50 };
        var invalidFar = Rect(double.NaN, 0, 10, 10);
        var preload = new List<AnnotationItem> { preShape, invalidBlank, invalidTiny, invalidKind, invalidFar, null!, preText };
        var engine = new AnnotationEngine();
        int changed = 0;
        engine.Changed += (_, _) => changed++;
        engine.LoadInitialItems(preload);
        Assert(engine.Items.Count == 2, $"LoadInitialItems should keep only 2 valid items, got {engine.Items.Count}");
        Assert(engine.Items[0].Id == preShapeId && engine.Items[1].Id == preTextId, "LoadInitialItems order/Id mismatch");
        Assert(engine.CanUndo && !engine.CanRedo, "LoadInitialItems should create per-item undo and clear redo");
        Assert(changed == 1, $"LoadInitialItems should raise Changed once, got {changed}");
        // 外部修改源对象 / 非法项不影响已载入副本
        preShape.StartX = 9999;
        preText.Text = "被外部篡改";
        invalidBlank.Text = "仍非法?";
        Assert(((ShapeAnnotation)engine.Items[0]).StartX == 10, "loaded shape must be cloned");
        Assert(((TextAnnotation)engine.Items[1]).Text == "原文字", "loaded text must be cloned");
        // 逐条撤销预载入项
        Assert(engine.Undo() && engine.Items.Count == 1 && engine.Items[0].Id == preShapeId, "undo #1 should drop second preloaded item");
        Assert(engine.Undo() && engine.Items.Count == 0 && !engine.CanUndo, "undo #2 should drop first preloaded item");
        Assert(!engine.Undo(), "undo on empty stack must return false");
        Assert(engine.Redo() && engine.Items.Count == 1 && engine.Items[0].Id == preShapeId, "redo #1 should restore first preloaded item");
        Assert(engine.Redo() && engine.Items.Count == 2 && engine.Items[1].Id == preTextId, "redo #2 should restore second preloaded item");
        Assert(((ShapeAnnotation)engine.Items[0]).StartX == 10 && ((TextAnnotation)engine.Items[1]).Text == "原文字", "redo snapshot content corrupted");
        Assert(!engine.Redo() && !engine.CanRedo, "redo on empty stack must return false");

        // ── 快照深拷贝隔离 ──
        var brush = new BrushAnnotation { StrokeColor = Color.FromRgb(0, 180, 255), StrokeThickness = 4 };
        brush.Points.Add(new Point(5, 6)); brush.Points.Add(new Point(15, 26));
        var mosaic = new MosaicAnnotation { BlockSize = 14, BrushRadius = 18 };
        mosaic.Points.Add(new Point(40, 50)); mosaic.Points.Add(new Point(60, 70));
        var baseText = Txt("快照", 12, 34, 20);
        var src = new AnnotationEngine();
        src.Add(brush);
        src.Add(mosaic);
        src.Add(baseText);
        IReadOnlyList<AnnotationItem> snap = src.SnapshotItems();
        Assert(snap.Count == 3 && snap[0].Id == brush.Id && snap[1].Id == mosaic.Id && snap[2].Id == baseText.Id, "SnapshotItems Id/order mismatch");
        Assert(!ReferenceEquals(snap[0], src.Items[0]) && !ReferenceEquals(snap[1], src.Items[1]) && !ReferenceEquals(snap[2], src.Items[2]), "SnapshotItems must deep clone each item");
        ((BrushAnnotation)snap[0]).Points[0] = new Point(-999, -999);
        ((BrushAnnotation)snap[0]).StrokeThickness = 99;
        ((MosaicAnnotation)snap[1]).Points.Clear();
        ((MosaicAnnotation)snap[1]).BlockSize = 99;
        ((TextAnnotation)snap[2]).Text = "已改快照";
        ((TextAnnotation)snap[2]).FontSize = 99;
        Assert(((BrushAnnotation)src.Items[0]).Points[0] == new Point(5, 6) && src.Items[0].StrokeThickness == 4, "mutating SnapshotItems leaked into brush item");
        Assert(((MosaicAnnotation)src.Items[1]).Points.Count == 2 && ((MosaicAnnotation)src.Items[1]).BlockSize == 14, "mutating SnapshotItems leaked into mosaic item");
        Assert(((TextAnnotation)src.Items[2]).Text == "快照" && ((TextAnnotation)src.Items[2]).FontSize == 20, "mutating SnapshotItems leaked into text item");

        IReadOnlyList<AnnotationItem> moved = src.SnapshotTranslated(100, -50);
        Assert(moved.Count == 3 && moved[0].Id == brush.Id && moved[1].Id == mosaic.Id && moved[2].Id == baseText.Id, "SnapshotTranslated Id/order mismatch");
        Assert(!ReferenceEquals(moved[0], src.Items[0]) && !ReferenceEquals(moved[1], src.Items[1]) && !ReferenceEquals(moved[2], src.Items[2]), "SnapshotTranslated must return new instances");
        Assert(((BrushAnnotation)moved[0]).Points[0] == new Point(105, -44) && ((BrushAnnotation)moved[0]).Points[1] == new Point(115, -24), "brush translation wrong");
        Assert(((MosaicAnnotation)moved[1]).Points[0] == new Point(140, 0) && ((MosaicAnnotation)moved[1]).Points[1] == new Point(160, 20), "mosaic translation wrong");
        Assert(((TextAnnotation)moved[2]).X == 112 && ((TextAnnotation)moved[2]).Y == -16, "text translation wrong");
        Assert(((MosaicAnnotation)moved[1]).BlockSize == 14 && ((MosaicAnnotation)moved[1]).BrushRadius == 18, "mosaic metadata not preserved in translation");
        Assert(((TextAnnotation)moved[2]).Text == "快照" && ((TextAnnotation)moved[2]).FontSize == 20, "text metadata not preserved in translation");
        Assert(((BrushAnnotation)moved[0]).Points[0] == new Point(105, -44), "translated brush point mismatch");
        ((BrushAnnotation)moved[0]).Points[0] = new Point(0, 0);
        ((TextAnnotation)moved[2]).Text = "篡改";
        Assert(((BrushAnnotation)src.Items[0]).Points[0] == new Point(5, 6) && ((TextAnnotation)src.Items[2]).Text == "快照", "mutating translated snapshot leaked into engine");
        Assert(((BrushAnnotation)src.Items[0]).Points[0] == new Point(5, 6) && ((MosaicAnnotation)src.Items[1]).Points[0] == new Point(40, 50), "original items must not be translated in place");

        // ── UpdateItem / RemoveItem 语义（原位替换、无操作不压栈、克隆隔离、重做栈清空） ──
        var eng = new AnnotationEngine();
        int changes = 0;
        eng.Changed += (_, _) => changes++;
        Guid gA = Guid.NewGuid(), gB = Guid.NewGuid(), gC = Guid.NewGuid();
        eng.Add(Rect(0, 0, 10, 10, gA));
        eng.Add(Txt("B", 5, 5, 28, gB));
        eng.Add(Rect(20, 20, 80, 60, gC));
        Assert(changes == 3 && eng.Items.Count == 3, "Add should raise Changed per item");
        changes = 0;
        Assert(!eng.UpdateItem(Guid.NewGuid(), Txt("X", 0, 0)), "UpdateItem unknown id must fail");
        Assert(!eng.UpdateItem(gB, Txt(" ", 0, 0)), "UpdateItem invalid replacement must fail");
        Assert(!eng.UpdateItem(gB, null!), "UpdateItem null replacement must fail");
        Assert(changes == 0 && eng.Items.Count == 3, "failed UpdateItem must not change state or raise Changed");
        Assert(eng.UpdateItem(gB, Txt("B2", 7, 8, 44, gB)) && changes == 1, "UpdateItem valid should succeed and raise Changed once");
        Assert(eng.Items.Count == 3 && eng.Items[1].Id == gB && eng.Items[0].Id == gA && eng.Items[2].Id == gC, "UpdateItem must preserve position and z-order");
        Assert(((TextAnnotation)eng.Items[1]).Text == "B2" && ((TextAnnotation)eng.Items[1]).FontSize == 44, "UpdateItem content mismatch");
        var replacement = Txt("B2", 7, 8, 44, gB);
        Assert(eng.UpdateItem(gB, replacement), "second UpdateItem with same-id replacement should succeed");
        replacement.Text = "外部篡改";
        Assert(((TextAnnotation)eng.Items[1]).Text == "B2", "UpdateItem must store a clone of replacement");
        // 先撤销一次，制造 redo 栈，再做新 Update 清空 redo
        Assert(eng.Undo() && eng.CanRedo, "undo before UpdateItem should fill redo");
        Assert(eng.UpdateItem(gB, Txt("B3", 7, 8, 50, gB)) && !eng.CanRedo, "new UpdateItem must clear redo stack");
        Assert(eng.Undo() && ((TextAnnotation)eng.Items[1]).Text == "B2" && ((TextAnnotation)eng.Items[1]).FontSize == 44, "undo after UpdateItem should restore replaced version");
        Assert(eng.Redo() && ((TextAnnotation)eng.Items[1]).Text == "B3" && ((TextAnnotation)eng.Items[1]).FontSize == 50, "redo should reapply update");
        // RemoveItem
        changes = 0;
        Assert(!eng.RemoveItem(Guid.NewGuid()) && changes == 0, "RemoveItem unknown id must return false without Changed");
        Assert(eng.RemoveItem(gB) && changes == 1 && eng.Items.Count == 2 && !eng.CanRedo, "RemoveItem valid should remove and raise Changed once");
        Assert(eng.Items[0].Id == gA && eng.Items[1].Id == gC, "RemoveItem must preserve remaining order");
        Assert(!eng.RemoveItem(gB), "removing same id twice must return false");
        Assert(eng.Undo() && eng.Items.Count == 3 && eng.Items[1].Id == gB && ((TextAnnotation)eng.Items[1]).Text == "B3", "undo remove should restore item at original index");
        Assert(eng.Redo() && eng.Items.Count == 2 && eng.Items[1].Id == gC, "redo remove should remove again");

        // ── 全链路多步 Undo/Redo：Add → Add → Edit → Delete → CommitDraft → Edit ──
        var flow = new AnnotationEngine();
        Guid fA = Guid.NewGuid(), fB = Guid.NewGuid(), fC = Guid.NewGuid();
        flow.Add(Rect(1, 2, 30, 40, fA));                                             // S1 [A]
        flow.Add(Txt("B", 3, 4, 28, fB));                                             // S2 [A,B]
        flow.UpdateItem(fB, Txt("B2", 3, 4, 40, fB));                                 // S3 [A,B2]
        flow.RemoveItem(fA);                                                          // S4 [B2]
        flow.ActiveDraft = Txt("C", 9, 10, 32, fC);
        flow.CommitDraft();                                                           // S5 [B2,C]
        flow.UpdateItem(fC, Txt("C2", 11, 12, 56, fC));                               // S6 [B2,C2]
        Assert(flow.Items.Count == 2 && ((TextAnnotation)flow.Items[0]).Text == "B2" && ((TextAnnotation)flow.Items[1]).Text == "C2", "flow final state mismatch");
        Assert(flow.Undo() && flow.Items.Count == 2 && ((TextAnnotation)flow.Items[1]).Text == "C" && ((TextAnnotation)flow.Items[1]).FontSize == 32, "undo #1 -> S5 failed");
        Assert(flow.Undo() && flow.Items.Count == 1 && flow.Items[0].Id == fB && ((TextAnnotation)flow.Items[0]).Text == "B2", "undo #2 -> S4 failed");
        Assert(flow.Undo() && flow.Items.Count == 2 && flow.Items[0].Id == fA && flow.Items[1].Id == fB && ((TextAnnotation)flow.Items[1]).Text == "B2", "undo #3 -> S3 failed");
        Assert(flow.Undo() && flow.Items.Count == 2 && ((TextAnnotation)flow.Items[1]).Text == "B" && ((TextAnnotation)flow.Items[1]).FontSize == 28, "undo #4 -> S2 failed");
        Assert(flow.Undo() && flow.Items.Count == 1 && flow.Items[0].Id == fA && ((ShapeAnnotation)flow.Items[0]).StartX == 1, "undo #5 -> S1 failed");
        Assert(flow.Undo() && flow.Items.Count == 0 && !flow.CanUndo, "undo #6 -> S0 failed");
        Assert(!flow.Undo(), "extra undo must return false");
        Assert(flow.Redo() && flow.Items.Count == 1 && flow.Items[0].Id == fA, "redo #1 -> S1 failed");
        Assert(flow.Redo() && flow.Items.Count == 2 && ((TextAnnotation)flow.Items[1]).Text == "B", "redo #2 -> S2 failed");
        Assert(flow.Redo() && ((TextAnnotation)flow.Items[1]).Text == "B2" && ((TextAnnotation)flow.Items[1]).FontSize == 40, "redo #3 -> S3 failed");
        Assert(flow.Redo() && flow.Items.Count == 1 && flow.Items[0].Id == fB, "redo #4 -> S4 failed");
        Assert(flow.Redo() && flow.Items.Count == 2 && flow.Items[1].Id == fC && ((TextAnnotation)flow.Items[1]).Text == "C", "redo #5 -> S5 failed");
        Assert(flow.Redo() && ((TextAnnotation)flow.Items[1]).Text == "C2" && ((TextAnnotation)flow.Items[1]).FontSize == 56 && !flow.CanRedo, "redo #6 -> S6 failed");
        Assert(!flow.Redo(), "extra redo must return false");
        // 分支：撤销两次后做新动作，重做栈必须清空
        flow.Undo();
        Assert(flow.CanRedo && flow.Items.Count == 2 && ((TextAnnotation)flow.Items[0]).Text == "B2" && ((TextAnnotation)flow.Items[1]).Text == "C", "branch starting point wrong");
        Assert(flow.UpdateItem(fB, Txt("B3", 5, 6, 60, fB)) && !flow.CanRedo, "branch action must clear redo");
        Assert(flow.Items.Count == 2 && ((TextAnnotation)flow.Items[0]).Text == "B3" && ((TextAnnotation)flow.Items[1]).Text == "C", "branch state mismatch");
        Assert(flow.Undo() && ((TextAnnotation)flow.Items[0]).Text == "B2" && ((TextAnnotation)flow.Items[0]).FontSize == 40, "branch undo should restore B2");
        Assert(flow.Redo() && ((TextAnnotation)flow.Items[0]).Text == "B3" && ((TextAnnotation)flow.Items[0]).FontSize == 60, "branch redo should restore B3");
        // Clear 重置全部状态
        flow.Clear();
        Assert(flow.Items.Count == 0 && !flow.CanUndo && !flow.CanRedo && flow.ActiveDraft is null, "Clear must reset items/draft/history");
        // 无效草稿不压栈
        flow.ActiveDraft = Txt("   ", 0, 0);
        flow.CommitDraft();
        Assert(flow.Items.Count == 0 && !flow.CanUndo, "blank draft must not push undo");
    }

    private static void TestAnnotationRendererTextAndPinDesktop()
    {
        // ── MeasureTextBounds ──
        Assert(AnnotationRenderer.MeasureTextBounds(new TextAnnotation { X = 0, Y = 0, Text = "   ", FontSize = 28 }).IsEmpty, "blank text bounds must be empty");
        Assert(AnnotationRenderer.MeasureTextBounds(new TextAnnotation { X = double.NaN, Y = 0, Text = "Hi", FontSize = 28 }).IsEmpty, "NaN X bounds must be empty");
        Assert(AnnotationRenderer.MeasureTextBounds(new TextAnnotation { X = 0, Y = double.PositiveInfinity, Text = "Hi", FontSize = 28 }).IsEmpty, "infinite Y bounds must be empty");
        var t14 = new TextAnnotation { X = 11, Y = 13, Text = "ZZsnap文字", FontSize = 14 };
        var t28 = new TextAnnotation { X = 11, Y = 13, Text = "ZZsnap文字", FontSize = 28 };
        var t56 = new TextAnnotation { X = 11, Y = 13, Text = "ZZsnap文字", FontSize = 56 };
        Rect b14 = AnnotationRenderer.MeasureTextBounds(t14), b28 = AnnotationRenderer.MeasureTextBounds(t28), b56 = AnnotationRenderer.MeasureTextBounds(t56);
        Assert(!b14.IsEmpty && !b28.IsEmpty && !b56.IsEmpty, "valid text bounds must not be empty");
        Assert(Math.Abs(b28.X - 11) < 1e-9 && Math.Abs(b28.Y - 13) < 1e-9, $"bounds origin should equal text origin: {b28}");
        Assert(b28.Width > b14.Width && b56.Width > b28.Width, $"width must grow with font size: {b14.Width}, {b28.Width}, {b56.Width}");
        Assert(b28.Height > b14.Height && b56.Height > b28.Height, $"height must grow with font size: {b14.Height}, {b28.Height}, {b56.Height}");
        var tLong = new TextAnnotation { X = 11, Y = 13, Text = "ZZsnap文字更长的内容", FontSize = 28 };
        Rect bLong = AnnotationRenderer.MeasureTextBounds(tLong);
        Assert(bLong.Width > b28.Width + 10 && Math.Abs(bLong.Height - b28.Height) < 1e-6, "longer single-line text should only widen bounds");
        var tMulti = new TextAnnotation { X = 11, Y = 13, Text = "第一行\n第二行\nZZsnap", FontSize = 28 };
        Rect bMulti = AnnotationRenderer.MeasureTextBounds(tMulti);
        var tSingle = new TextAnnotation { X = 11, Y = 13, Text = "ZZsnap", FontSize = 28 };
        Rect bSingle = AnnotationRenderer.MeasureTextBounds(tSingle);
        Assert(bMulti.Height > bSingle.Height * 2.0, $"3 lines should be much taller than 1: {bMulti.Height} vs {bSingle.Height}");
        Assert(bMulti.Width >= bSingle.Width - 1e-6 && bMulti.Width < b28.Width, $"multi-line width should equal widest line: multi={bMulti.Width}, single={bSingle.Width}, b28={b28.Width}");
        var tCrlf = new TextAnnotation { X = 11, Y = 13, Text = "第一行\r\n第二行\r\nZZsnap", FontSize = 28 };
        Rect bCrlf = AnnotationRenderer.MeasureTextBounds(tCrlf);
        Assert(Math.Abs(bCrlf.Height - bMulti.Height) < 1e-6 && Math.Abs(bCrlf.Width - bMulti.Width) < 1e-6, "CRLF must normalize to LF bounds");
        var tBlankLine = new TextAnnotation { X = 11, Y = 13, Text = "\n\n", FontSize = 28 };
        Assert(AnnotationRenderer.MeasureTextBounds(tBlankLine).IsEmpty, "only whitespace lines must be empty");

        // ── HitTestText：后画优先、padding、非文字忽略、非法输入防护 ──
        var hitA = new TextAnnotation { X = 20, Y = 20, Text = "Alpha", FontSize = 36 };
        var hitB = new TextAnnotation { X = 28, Y = 24, Text = "Beta", FontSize = 36 };
        Rect ha = AnnotationRenderer.MeasureTextBounds(hitA), hb = AnnotationRenderer.MeasureTextBounds(hitB);
        Assert(ha.IntersectsWith(hb), "overlap fixture invalid");
        double overlapX = (Math.Max(ha.Left, hb.Left) + Math.Min(ha.Right, hb.Right)) / 2.0;
        double overlapY = (Math.Max(ha.Top, hb.Top) + Math.Min(ha.Bottom, hb.Bottom)) / 2.0;
        var mixed = new List<AnnotationItem>
        {
            new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 0, StartY = 0, EndX = 200, EndY = 200 },
            hitA,
            new BrushAnnotation(),
            hitB,
            new ShapeAnnotation { ShapeKind = AnnotationToolKind.Ellipse, StartX = 0, StartY = 0, EndX = 200, EndY = 200 }
        };
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(mixed, new Point(overlapX, overlapY), 6.0), hitB), "later drawn text must win in overlapping hit test");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(mixed, new Point(21, 21), 6.0), hitA), "point only within A should hit A");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(new List<AnnotationItem> { hitB, hitA }, new Point(overlapX, overlapY), 6.0), hitA), "z-order must follow list order (last wins)");
        Assert(AnnotationRenderer.HitTestText(new List<AnnotationItem> { hitA, hitB }, new Point(overlapX, overlapY), 0.0) is null || ReferenceEquals(AnnotationRenderer.HitTestText(new List<AnnotationItem> { hitA, hitB }, new Point(overlapX, overlapY), 0.0), hitB), "zero-padding hit test must not crash");
        Assert(AnnotationRenderer.HitTestText(mixed, new Point(double.NaN, 30), 6.0) is null, "NaN point must miss");
        Assert(AnnotationRenderer.HitTestText(Array.Empty<AnnotationItem>(), new Point(25, 25), 6.0) is null, "empty list must miss");
        Assert(AnnotationRenderer.HitTestText(new List<AnnotationItem> { new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 20, StartY = 20, EndX = 120, EndY = 80 } }, new Point(30, 30), 6.0) is null, "shape-only list must miss text");
        var padText = new TextAnnotation { X = 40, Y = 50, Text = "Padding", FontSize = 32 };
        Rect pb = AnnotationRenderer.MeasureTextBounds(padText);
        var padList = new List<AnnotationItem> { padText };
        double midY = pb.Top + pb.Height / 2.0, midX = pb.Left + pb.Width / 2.0;
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(padList, new Point(pb.Left - 5.5, midY), 6.0), padText), "5.5px left outside should hit with 6px padding");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(padList, new Point(pb.Right + 5.5, midY), 6.0), padText), "5.5px right outside should hit with 6px padding");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(padList, new Point(midX, pb.Top - 5.5), 6.0), padText), "5.5px above should hit with 6px padding");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(padList, new Point(midX, pb.Bottom + 5.5), 6.0), padText), "5.5px below should hit with 6px padding");
        Assert(AnnotationRenderer.HitTestText(padList, new Point(pb.Left - 7, midY), 6.0) is null, "7px left outside must miss with 6px padding");
        Assert(AnnotationRenderer.HitTestText(padList, new Point(pb.Right + 7, midY), 6.0) is null, "7px right outside must miss with 6px padding");
        Assert(AnnotationRenderer.HitTestText(padList, new Point(midX, pb.Top - 7), 6.0) is null, "7px above must miss with 6px padding");
        Assert(AnnotationRenderer.HitTestText(padList, new Point(midX, pb.Bottom + 7), 6.0) is null, "7px below must miss with 6px padding");
        Assert(AnnotationRenderer.HitTestText(padList, new Point(pb.Left - 5.5, midY), 5.0) is null, "5.5px outside must miss with 5px padding");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(padList, new Point(pb.Left - 5.5, midY), 0.0), null), "0 padding must not expand hit rect");
        Assert(AnnotationRenderer.HitTestText(padList, new Point(pb.Left - 5.5, midY), -10.0) is null, "negative padding must behave as 0");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(padList, new Point(pb.Left + 2, midY), 0.0), padText), "inside point should hit with 0 padding");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(padList, new Point(pb.Left + 2, midY), double.NaN), padText), "NaN padding must fall back to 0");
        // 后画文字仅 padding 区域覆盖前画文字实际区域时仍然后画优先
        var overA = new TextAnnotation { X = 10, Y = 10, Text = "AAAAAAAAAA", FontSize = 36 };
        var overB = new TextAnnotation { X = 10, Y = 10, Text = "BB", FontSize = 36 };
        Rect oa = AnnotationRenderer.MeasureTextBounds(overA), ob = AnnotationRenderer.MeasureTextBounds(overB);
        double outsideBInsidePad = ob.Right + 3.0;
        Assert(outsideBInsidePad < oa.Right, "fixture: A must extend beyond B+padding");
        var overlapList = new List<AnnotationItem> { overA, overB };
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(overlapList, new Point(ob.Right + 3.0, ob.Top + ob.Height / 2.0), 6.0), overB), "later text padded rect must take priority even outside its glyphs");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(new List<AnnotationItem> { overA }, new Point(ob.Right + 3.0, ob.Top + ob.Height / 2.0), 6.0), overA),
            "A alone should be hit at B+3 even with 6px padding (inside A's own bounds)");
        Assert(ReferenceEquals(AnnotationRenderer.HitTestText(new List<AnnotationItem> { overA }, new Point(ob.Right + 3.0, ob.Top + ob.Height / 2.0), 0.0), overA), "A alone should still contain the point");

        // ── RenderOnBaseBitmap：无标注像素恒等、文字、马赛克 ──
        const int W = 240, H = 180;
        var fullDesktop = CreateSyntheticDesktop(0, 0, W, H);
        byte[] basePixels = ReadBgra(fullDesktop.Image);
        BitmapSource baseBmp = fullDesktop.Image;
        BitmapSource plain = AnnotationRenderer.RenderOnBaseBitmap(baseBmp, Array.Empty<AnnotationItem>());
        Assert(plain.IsFrozen && plain.PixelWidth == W && plain.PixelHeight == H, "plain RenderOnBaseBitmap must be frozen same-size");
        Assert(ReadBgra(plain).SequenceEqual(basePixels), "plain RenderOnBaseBitmap must be pixel-identical to base");
        BitmapSource plainNull = AnnotationRenderer.RenderOnBaseBitmap(baseBmp, null!);
        Assert(ReadBgra(plainNull).SequenceEqual(basePixels), "null annotations should behave like empty");
        // 独立拷贝：修改返回数组不影响下次渲染
        BitmapSource plain2 = AnnotationRenderer.RenderOnBaseBitmap(baseBmp, Array.Empty<AnnotationItem>());
        Assert(!ReferenceEquals(plain, plain2), "each call should return a new bitmap");

        var markText = new TextAnnotation { X = 30, Y = 30, Text = "ZZsnap文字", FontSize = 36, StrokeColor = Color.FromRgb(255, 59, 48) };
        BitmapSource textRendered = AnnotationRenderer.RenderOnBaseBitmap(baseBmp, new List<AnnotationItem> { markText });
        Assert(textRendered.IsFrozen && textRendered.PixelWidth == W && textRendered.PixelHeight == H, "text render size/frozen mismatch");
        byte[] textPixels = ReadBgra(textRendered);
        Rect tb = AnnotationRenderer.MeasureTextBounds(markText);
        int textChanged = 0, textOutside = 0, redPixels = 0;
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                int i = (y * W + x) * 4;
                if (textPixels[i] == basePixels[i] && textPixels[i + 1] == basePixels[i + 1] && textPixels[i + 2] == basePixels[i + 2] && textPixels[i + 3] == basePixels[i + 3]) continue;
                textChanged++;
                if (x < tb.Left - 4 || x > tb.Right + 4 || y < tb.Top - 4 || y > tb.Bottom + 4) textOutside++;
                byte r = textPixels[i + 2], g = textPixels[i + 1], b = textPixels[i];
                if (r >= 200 && r - g >= 60 && r - b >= 60) redPixels++;
            }
        }
        Assert(textChanged > 100 && redPixels > 80, $"text rendering should change visible red pixels: changed={textChanged}, red={redPixels}");
        Assert(textOutside == 0, $"text pixels leaked outside measured bounds(+4px): {textOutside}");

        // 马赛克：在黑白棋盘底图上按 10px 块求均值；被覆盖块内部像素必须完全一致且与原始棋盘不同
        const int MW = 160, MH = 120;
        byte[] checker = new byte[MW * MH * 4];
        for (int y = 0; y < MH; y++)
            for (int x = 0; x < MW; x++)
            {
                int i = (y * MW + x) * 4;
                byte v = (byte)(((x + y) & 1) == 0 ? 255 : 0);
                checker[i] = v; checker[i + 1] = v; checker[i + 2] = v; checker[i + 3] = 255;
            }
        BitmapSource checkerBmp = BitmapSource.Create(MW, MH, 96, 96, PixelFormats.Bgra32, null, checker, MW * 4);
        checkerBmp.Freeze();
        var markMosaic = new MosaicAnnotation { BlockSize = 10, BrushRadius = 25 };
        markMosaic.Points.Add(new Point(50, 50));
        BitmapSource mosaicRendered = AnnotationRenderer.RenderOnBaseBitmap(checkerBmp, new List<AnnotationItem> { markMosaic });
        byte[] mosaicPixels = ReadBgra(mosaicRendered);
        // 块 (4,4) = [40..49]×[40..49]，完全落在半径 25 的覆盖内
        byte firstB = mosaicPixels[(40 * MW + 40) * 4], firstG = mosaicPixels[(40 * MW + 40) * 4 + 1], firstR = mosaicPixels[(40 * MW + 40) * 4 + 2];
        Assert(firstR >= 120 && firstR <= 135 && Math.Abs(firstR - firstG) <= 1 && Math.Abs(firstG - firstB) <= 1, $"mosaic cell average expected ~127 gray, got RGB({firstR},{firstG},{firstB})");
        int blockNonUniform = 0;
        for (int y = 40; y < 50; y++)
            for (int x = 40; x < 50; x++)
            {
                int i = (y * MW + x) * 4;
                if (mosaicPixels[i] != firstB || mosaicPixels[i + 1] != firstG || mosaicPixels[i + 2] != firstR) blockNonUniform++;
            }
        Assert(blockNonUniform == 0, $"mosaic block should be uniform, non-uniform pixels={blockNonUniform}");
        // 远处像素必须保持原棋盘格
        for (int y = 0; y < 12; y++)
            for (int x = 0; x < 12; x++)
            {
                int i = (y * MW + x) * 4;
                Assert(mosaicPixels[i] == checker[i] && mosaicPixels[i + 1] == checker[i + 1] && mosaicPixels[i + 2] == checker[i + 2], "mosaic leaked outside brush radius");
            }
        for (int y = 105; y < MH; y++)
            for (int x = 140; x < MW; x++)
            {
                int i = (y * MW + x) * 4;
                Assert(mosaicPixels[i] == checker[i] && mosaicPixels[i + 1] == checker[i + 1] && mosaicPixels[i + 2] == checker[i + 2], "mosaic leaked far corner");
            }
        int mosaicChanged = 0;
        for (int i = 0; i < checker.Length; i += 4)
            if (mosaicPixels[i] != checker[i] || mosaicPixels[i + 1] != checker[i + 1] || mosaicPixels[i + 2] != checker[i + 2]) mosaicChanged++;
        Assert(mosaicChanged > 500, $"mosaic should change a substantial region, changed={mosaicChanged}");
        // 文本 + 马赛克叠加：同时包含文字红像素与马赛克变化
        BitmapSource combined = AnnotationRenderer.RenderOnBaseBitmap(checkerBmp, new List<AnnotationItem> { markMosaic, markText });
        byte[] combinedPixels = ReadBgra(combined);
        int combinedRed = 0;
        for (int i = 0; i < combinedPixels.Length; i += 4)
            if (combinedPixels[i + 2] >= 180 && combinedPixels[i + 2] - combinedPixels[i + 1] >= 50) combinedRed++;
        Assert(combinedRed > 80, $"combined render should include text pixels, red={combinedRed}");

        // ── CreatePinEditDesktop：像素级底图合成 + 不修改原桌面 ──
        var bg = CreateSyntheticDesktop(100, 50, 400, 300);
        byte[] bgSnapshot = (byte[])bg.BgraPixels.Clone();
        const int PW = 80, PH = 60;
        byte[] pinPx = new byte[PW * PH * 4];
        for (int y = 0; y < PH; y++)
            for (int x = 0; x < PW; x++)
            {
                int i = (y * PW + x) * 4;
                pinPx[i] = (byte)(200 - y);           // B
                pinPx[i + 1] = (byte)(80 + x);        // G
                pinPx[i + 2] = (byte)(30 + (x * 2));  // R
                pinPx[i + 3] = 255;
            }
        BitmapSource pinBase = BitmapSource.Create(PW, PH, 96, 96, PixelFormats.Bgra32, null, pinPx, PW * 4);
        pinBase.Freeze();
        var placement = new PhysicalRect(120, 90, PW, PH);
        CapturedDesktop edit = AnnotationRenderer.CreatePinEditDesktop(bg, pinBase, placement);
        Assert(edit.VirtualBounds == bg.VirtualBounds && edit.Image.PixelWidth == 400 && edit.Image.PixelHeight == 300, "pin edit desktop dimensions/bounds mismatch");
        Assert(edit.Image.IsFrozen && edit.Image.Format == PixelFormats.Bgra32, "pin edit desktop image must be frozen Bgra32");
        Assert(edit.Stride == 400 * 4 && edit.BgraPixels.Length == 400 * 300 * 4, "pin edit desktop stride/buffer mismatch");
        Assert(edit.BgraPixels.SequenceEqual(bgSnapshot) == false, "pin edit desktop must differ from background where pin is placed");
        Assert(bg.BgraPixels.SequenceEqual(bgSnapshot), "CreatePinEditDesktop must not modify source desktop pixels");
        byte[] editFromImage = ReadBgra(edit.Image);
        Assert(editFromImage.SequenceEqual(edit.BgraPixels), "edit desktop Image must agree with BgraPixels");
        // 贴图区域内部逐点等于 pinBase
        for (int y = 0; y < PH; y++)
            for (int x = 0; x < PW; x++)
            {
                int dst = ((placement.Y + y) * 400 + placement.X + x) * 4;
                int src = (y * PW + x) * 4;
                Assert(edit.BgraPixels[dst] == pinPx[src] && edit.BgraPixels[dst + 1] == pinPx[src + 1] && edit.BgraPixels[dst + 2] == pinPx[src + 2] && edit.BgraPixels[dst + 3] == 255, $"pin pixel mismatch at ({x},{y})");
            }
        // 贴图四周边界外逐点等于背景
        (int X, int Y)[] outsidePoints = { (0, 0), (119, 90), (120, 89), (199, 89), (200, 90), (119, 149), (120, 150), (199, 150), (200, 149), (399, 299), (120, 90) };
        foreach (var (ox, oy) in outsidePoints)
        {
            if (ox >= 120 && ox <= 199 && oy >= 90 && oy <= 149) continue;
            int i = (oy * 400 + ox) * 4;
            Assert(edit.BgraPixels[i] == bgSnapshot[i] && edit.BgraPixels[i + 1] == bgSnapshot[i + 1] && edit.BgraPixels[i + 2] == bgSnapshot[i + 2] && edit.BgraPixels[i + 3] == bgSnapshot[i + 3], $"background pixel changed at ({ox},{oy})");
        }
        // 贴图超出桌面右下角时自动裁切，不抛异常
        CapturedDesktop clipped = AnnotationRenderer.CreatePinEditDesktop(CreateSyntheticDesktop(0, 0, 100, 80), pinBase, new PhysicalRect(70, 60, PW, PH));
        int ci = ((60) * 100 + 70) * 4;
        Assert(clipped.BgraPixels[ci] == pinPx[0] && clipped.BgraPixels[ci + 1] == pinPx[1] && clipped.BgraPixels[ci + 2] == pinPx[2], "clipped pin top-left pixel mismatch");
        int ciInside = ((79) * 100 + 99) * 4;
        int piInside = ((19) * PW + 29) * 4;
        Assert(clipped.BgraPixels[ciInside] == pinPx[piInside] && clipped.BgraPixels[ciInside + 1] == pinPx[piInside + 1], "clipped pin interior pixel mismatch");

        // ── CreateSyntheticPinEditDesktop：深色画布 + 贴图叠加 + 负坐标虚拟桌面 ──
        var synthBounds = new PhysicalRect(-320, -180, 500, 350);
        var synthPlacement = new PhysicalRect(30, 40, PW, PH);
        var monitors = new[] { new MonitorInfo("SYNTH", synthBounds, 1.5, 1.5, true) };
        CapturedDesktop synth = AnnotationRenderer.CreateSyntheticPinEditDesktop(pinBase, synthBounds, synthPlacement, monitors);
        Assert(synth.VirtualBounds == synthBounds && synth.Image.PixelWidth == 500 && synth.Image.PixelHeight == 350, "synthetic desktop bounds/dimensions mismatch");
        Assert(synth.Monitors.Count == 1 && ReferenceEquals(synth.Monitors[0], monitors[0]), "synthetic desktop monitors not propagated");
        Assert(synth.Image.IsFrozen && synth.Image.Format == PixelFormats.Bgra32, "synthetic desktop must be frozen Bgra32");
        (int X, int Y)[] canvasPoints = { (0, 0), (29, 40), (30, 39), (110, 40), (30, 120), (499, 349), (123, 222), (0, 119) };
        foreach (var (cx, cy) in canvasPoints)
        {
            int i = (cy * 500 + cx) * 4;
            Assert(synth.BgraPixels[i] == 0x1C && synth.BgraPixels[i + 1] == 0x17 && synth.BgraPixels[i + 2] == 0x14 && synth.BgraPixels[i + 3] == 0xFF, $"synthetic canvas color mismatch at ({cx},{cy}): {synth.BgraPixels[i]},{synth.BgraPixels[i+1]},{synth.BgraPixels[i+2]},{synth.BgraPixels[i+3]}");
        }
        foreach (var (px, py) in new[] { (30, 40), (89, 79), (60, 60), (31, 41), (88, 78) })
        {
            int dst = (py * 500 + px) * 4;
            int src = ((py - 40) * PW + (px - 30)) * 4;
            Assert(synth.BgraPixels[dst] == pinPx[src] && synth.BgraPixels[dst + 1] == pinPx[src + 1] && synth.BgraPixels[dst + 2] == pinPx[src + 2] && synth.BgraPixels[dst + 3] == 255, $"synthetic pin pixel mismatch at ({px},{py})");
        }
        Assert(ReadBgra(synth.Image).SequenceEqual(synth.BgraPixels), "synthetic desktop Image must agree with BgraPixels");
        // 负向裁切：placement 从画布外开始
        CapturedDesktop synthClipped = AnnotationRenderer.CreateSyntheticPinEditDesktop(pinBase, new PhysicalRect(0, 0, 100, 80), new PhysicalRect(-10, -10, PW, PH), Array.Empty<MonitorInfo>());
        int c0 = 0; int src0 = (10 * PW + 10) * 4;
        Assert(synthClipped.BgraPixels[c0] == pinPx[src0] && synthClipped.BgraPixels[c0 + 1] == pinPx[src0 + 1] && synthClipped.BgraPixels[c0 + 2] == pinPx[src0 + 2], "negative placement top-left should show pin pixel (10,10)");
        int cEdge = ((29) * 100 + 49) * 4; int srcEdge = ((39) * PW + 59) * 4;
        Assert(synthClipped.BgraPixels[cEdge] == pinPx[srcEdge] && synthClipped.BgraPixels[cEdge + 1] == pinPx[srcEdge + 1], "negative placement inner edge mismatch");
        int cBg = (60 * 100 + 80) * 4;
        Assert(synthClipped.BgraPixels[cBg] == 0x1C && synthClipped.BgraPixels[cBg + 1] == 0x17 && synthClipped.BgraPixels[cBg + 2] == 0x14, "synthetic background after clipped pin mismatch");
    }

    // ───────────────────────── Wave 3 测试辅助方法 ─────────────────────────

    private static byte[] ReadBgra(BitmapSource source)
    {
        int width = source.PixelWidth, height = source.PixelHeight, stride = width * 4;
        byte[] buffer = new byte[stride * height];
        BitmapSource bgra = source.Format == PixelFormats.Bgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0.0);
        bgra.CopyPixels(buffer, stride, 0);
        return buffer;
    }
}
