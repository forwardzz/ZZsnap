using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;
using ZZsnap.Services;
using ZZsnap.UI;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace ZZsnap.Tests;

internal static partial class Program
{
    private sealed class P3StubOcrService : IOcrService
    {
        public IReadOnlyList<OcrLanguageOption> GetAvailableLanguages() => Array.Empty<OcrLanguageOption>();

        public Task<OcrRecognitionResult> RecognizeAsync(BitmapSource image, string? preferredLanguageTag = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new OcrRecognitionResult(
                true,
                "P3 icon verification",
                Array.Empty<OcrLineInfo>(),
                preferredLanguageTag ?? "en-US",
                "English",
                0.0,
                TimeSpan.Zero));
    }

    private static CapturedDesktop P3CreateDesktop(int width, int height, MonitorInfo[]? monitors = null)
    {
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4;
                pixels[i + 0] = (byte)(90 + (x * 50 / Math.Max(1, width)));
                pixels[i + 1] = (byte)(70 + (y * 40 / Math.Max(1, height)));
                pixels[i + 2] = (byte)(50 + ((x + y) * 30 / Math.Max(1, width + height)));
                pixels[i + 3] = 255;
            }
        }
        BitmapSource bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        var bounds = new PhysicalRect(0, 0, width, height);
        return new CapturedDesktop
        {
            Image = bmp,
            BgraPixels = pixels,
            Stride = stride,
            VirtualBounds = bounds,
            Monitors = monitors ?? new[] { new MonitorInfo("P3_MON", bounds, 1.0, 1.0, true) }
        };
    }

    private static IReadOnlyList<SnapElementCandidate> P3TopWindowElements(IntPtr handle)
    {
        return new[]
        {
            new SnapElementCandidate(new PhysicalRect(280, 280, 60, 40), handle, SnapElementKind.Element, 4, "Button", "Button"),
            new SnapElementCandidate(new PhysicalRect(150, 150, 300, 300), handle, SnapElementKind.Element, 3, "Card", "Pane"),
            new SnapElementCandidate(new PhysicalRect(151, 150, 301, 300), handle, SnapElementKind.Element, 3, "CardNearDup", "Pane"),
            new SnapElementCandidate(new PhysicalRect(100, 100, 450, 400), handle, SnapElementKind.Container, 2, "Panel", "Pane")
        };
    }

    private static void TestAppIconProviderEmbeddedIcoSta()
    {
        // 1) 嵌入资源可读且是合法多帧 ICO（小端 ICONDIR：00 00 01 00 count）。
        using (Stream? stream = typeof(AppIconProvider).Assembly.GetManifestResourceStream(AppIconProvider.IconResourceName))
        {
            Assert(stream is not null, "embedded icon resource ZZsnap.Assets.ZZsnap.ico must be readable");
            Assert(stream!.Length > 100, $"embedded icon resource must not be empty, length={stream.Length}");
            var header = new byte[6];
            int read = stream.Read(header, 0, header.Length);
            int count = header[4] | (header[5] << 8);
            Assert(read == 6 && header[0] == 0 && header[1] == 0 && header[2] == 1 && header[3] == 0,
                $"embedded resource must start with a valid ICO header, got {BitConverter.ToString(header)}");
            Assert(count >= 4, $"embedded icon should contain multiple sizes, count={count}");
            Console.WriteLine($"  [INFO] icon resource readable: {stream.Length} bytes, frames={count}");
        }

        // 2) 托盘图标：16/32/48 精确尺寸且可正常释放。
        foreach (int size in new[] { 16, 32, 48 })
        {
            System.Drawing.Icon? tray = AppIconProvider.CreateTrayIcon(size);
            Assert(tray is not null, $"CreateTrayIcon({size}) must not return null");
            try
            {
                Assert(tray!.Width == size && tray.Height == size, $"CreateTrayIcon({size}) must have exact {size}x{size}, got {tray.Width}x{tray.Height}");
                using var bmp = tray.ToBitmap();
                Assert(bmp.Width == size && bmp.Height == size, $"tray icon bitmap for size {size} expected {size}x{size}, got {bmp.Width}x{bmp.Height}");
            }
            finally
            {
                tray?.Dispose();
            }
        }
        Console.WriteLine("  [INFO] CreateTrayIcon 16/32/48 exact sizes and disposed cleanly");

        // 3) 真实 WPF 窗口：SettingsWindow 与 OcrResultWindow 均能应用同一冻结图标。
        SettingsWindow? settingsWin = null;
        OcrResultWindow? ocrWin = null;
        try
        {
            settingsWin = new SettingsWindow(new AppSettings());
            settingsWin.Show();
            Pump(100);
            Assert(AppIconProvider.TryApplyWindowIcon(settingsWin), "TryApplyWindowIcon(SettingsWindow) must return true");
            ImageSource icon = settingsWin.Icon;
            Assert(icon is { IsFrozen: true }, "SettingsWindow.Icon must be set and frozen");
            Assert(icon.Width > 0 && icon.Height > 0, $"SettingsWindow.Icon must have positive size, got {icon.Width}x{icon.Height}");

            CapturedDesktop desktop = P3CreateDesktop(160, 90);
            ocrWin = new OcrResultWindow(desktop.Image, new P3StubOcrService(), new ImageExportService(), initialLanguageTag: "en-US", isDarkTheme: true);
            ocrWin.Show();
            Pump(150);
            Assert(AppIconProvider.TryApplyWindowIcon(ocrWin), "TryApplyWindowIcon(OcrResultWindow) must return true");
            ImageSource ocrIcon = ocrWin.Icon;
            Assert(ocrIcon is { IsFrozen: true }, "OcrResultWindow.Icon must be set and frozen");
            Assert(ocrIcon.Width == icon.Width && ocrIcon.Height == icon.Height,
                $"both windows should share the same embedded icon size, settings={icon.Width}x{icon.Height}, ocr={ocrIcon.Width}x{ocrIcon.Height}");
            Assert(icon.Width > 32 || icon.Height > 32, $"window icon should use the largest embedded frame, got {icon.Width}x{icon.Height}");
            Console.WriteLine($"  [INFO] SettingsWindow/OcrResultWindow icons applied and frozen: {icon.Width}x{icon.Height}");
        }
        finally
        {
            try { if (settingsWin?.IsLoaded == true) settingsWin.Close(); } catch { }
            try { if (ocrWin?.IsLoaded == true) ocrWin.Close(); } catch { }
            Pump(80);
        }
    }

    private static void TestUIElementSnapshotSessionP3()
    {
        CapturedDesktop desktop = P3CreateDesktop(1000, 800, new[] { new MonitorInfo("P3_MON", new PhysicalRect(0, 0, 1000, 600), 1.0, 1.0, true) });
        var a = new WindowCandidate(new IntPtr(0x3001), "A", new PhysicalRect(0, 0, 100, 100), 0);
        var b = new WindowCandidate(new IntPtr(0x3002), "B", new PhysicalRect(200, 0, 100, 100), 1);
        var c = new WindowCandidate(new IntPtr(0x3003), "C", new PhysicalRect(400, 0, 100, 100), 2);

        // 1) 构造零阻塞 + 初始光标所在窗口优先采集（B 非队列首项、也非 Z-Order 首项）+ ElementsUpdated 触发。
        var gate1 = new ManualResetEventSlim(false);
        var order1 = new List<IntPtr>();
        int eventCount = 0;
        using (var session1 = new UIElementSnapshotSession(new[] { a, b, c }, desktop, (w, ct) =>
        {
            lock (order1)
            {
                order1.Add(w.Handle);
                if (order1.Count == 1) gate1.Wait(ct);
            }
            return Array.Empty<SnapElementCandidate>();
        }, 250, 50, startBackgroundScan: true))
        {
            using var gotEvent = new ManualResetEventSlim(false);
            session1.ElementsUpdated += (_, _) =>
            {
                Interlocked.Increment(ref eventCount);
                gotEvent.Set();
            };
            gate1.Set();
            Assert(session1.WaitForCompletion(3000), "session1 must complete within 3s");
            Assert(gotEvent.Wait(1000) && Volatile.Read(ref eventCount) >= 1,
                $"ElementsUpdated must fire at least once, count={Volatile.Read(ref eventCount)}");
            IntPtr[] actualOrder;
            lock (order1) actualOrder = order1.ToArray();
            Assert(actualOrder.SequenceEqual(new[] { b.Handle, a.Handle, c.Handle }),
                $"initial cursor window B must be probed first, then remaining Z-Order A,C; actual={string.Join(",", actualOrder.Select(h => h.ToInt64().ToString("X")))}");
            Console.WriteLine($"  [INFO] initial cursor priority order B,A,C; ElementsUpdated count={Volatile.Read(ref eventCount)}");
        }

        // 2) 初始采集阻塞时，PrioritizeWindowAtVirtualPoint 可把 C 动态插队到 B 之前。
        var gate2 = new ManualResetEventSlim(false);
        var entered2 = new ManualResetEventSlim(false);
        var order2 = new List<IntPtr>();
        using (var session2 = new UIElementSnapshotSession(new[] { a, b, c }, desktop, (w, ct) =>
        {
            lock (order2) order2.Add(w.Handle);
            if (w.Handle == a.Handle)
            {
                entered2.Set();
                gate2.Wait(ct);
            }
            return Array.Empty<SnapElementCandidate>();
        }, 50, 50, startBackgroundScan: true))
        {
            Assert(entered2.Wait(3000), "priority window A probe must start within 3s");
            session2.PrioritizeWindowAtVirtualPoint(450, 50);
            gate2.Set();
            Assert(session2.WaitForCompletion(3000), "session2 must complete within 3s");
            IntPtr[] actualOrder2;
            lock (order2) actualOrder2 = order2.ToArray();
            Assert(actualOrder2.SequenceEqual(new[] { a.Handle, c.Handle, b.Handle }),
                $"PrioritizeWindowAtVirtualPoint(C) must reorder pending queue to A,C,B; actual={string.Join(",", actualOrder2.Select(h => h.ToInt64().ToString("X")))}");
            Console.WriteLine("  [INFO] dynamic prioritize reordered pending queue to A,C,B");
        }

        // 3) 更高层窗口完全遮挡下层：下层不进入采集队列，查询也不穿透。
        var top = new WindowCandidate(new IntPtr(0x3101), "TopWindow", new PhysicalRect(100, 100, 600, 400), 0);
        var under = new WindowCandidate(new IntPtr(0x3102), "UnderWindow", new PhysicalRect(150, 150, 300, 200), 1);
        var probeCalls = new List<IntPtr>();
        using (var querySession = new UIElementSnapshotSession(new[] { under, top }, desktop, (w, ct) =>
        {
            lock (probeCalls) probeCalls.Add(w.Handle);
            if (w.Handle == top.Handle) return P3TopWindowElements(top.Handle);
            return new[] { new SnapElementCandidate(new PhysicalRect(150, 150, 300, 200), under.Handle, SnapElementKind.Element, 2, "UnderChild", "Button") };
        }, 300, 300, startBackgroundScan: true))
        {
            Assert(querySession.WaitForCompletion(3000), "querySession must complete within 3s");
            IntPtr[] calls;
            lock (probeCalls) calls = probeCalls.ToArray();
            Assert(calls.SequenceEqual(new[] { top.Handle }),
                $"fully occluded UnderWindow must be skipped, probed={string.Join(",", calls.Select(h => h.ToInt64().ToString("X")))}");

            var hits = querySession.QueryHierarchyAtVirtualPoint(300, 300);
            string summary = string.Join(" > ", hits.Select(h => $"{h.Kind}:{h.Name}"));
            Assert(hits.Count == 6, $"query(300,300) must return Button,Card,Panel,Window,Monitor,VirtualDesktop (near-dup skipped); count={hits.Count}, got {summary}");
            Assert(hits[0].Kind == SnapElementKind.Element && hits[0].Name == "Button", $"hits[0] must be smallest-area Button, got {summary}");
            Assert(hits[1].Kind == SnapElementKind.Element && hits[1].Name == "Card", $"hits[1] must be Card, got {summary}");
            Assert(hits[2].Kind == SnapElementKind.Container && hits[2].Name == "Panel", $"hits[2] must be Panel, got {summary}");
            Assert(hits[3].Kind == SnapElementKind.Window && hits[3].Name == "TopWindow" && hits[3].OwnerWindowHandle == top.Handle && hits[3].PhysicalBounds == new PhysicalRect(100, 100, 600, 400),
                $"hits[3] must be clipped TopWindow candidate, got {summary} bounds={hits[3].PhysicalBounds}");
            Assert(hits[4].Kind == SnapElementKind.Monitor && hits[4].PhysicalBounds == new PhysicalRect(0, 0, 1000, 600), $"hits[4] must be Monitor, got {summary}");
            Assert(hits[5].Kind == SnapElementKind.VirtualDesktop && hits[5].PhysicalBounds == new PhysicalRect(0, 0, 1000, 800), $"hits[5] must be VirtualDesktop, got {summary}");
            Assert(hits.All(h => h.Name != "CardNearDup" && h.Name != "UnderChild" && h.OwnerWindowHandle != under.Handle),
                $"near-coincident duplicate and occluded window elements must not appear, got {summary}");
            Assert(hits.Zip(hits.Skip(1), (x, y) => new { x, y }).All(p => !(Math.Abs(p.x.PhysicalBounds.Left - p.y.PhysicalBounds.Left) <= 3 && Math.Abs(p.x.PhysicalBounds.Top - p.y.PhysicalBounds.Top) <= 3 && Math.Abs(p.x.PhysicalBounds.Right - p.y.PhysicalBounds.Right) <= 3 && Math.Abs(p.x.PhysicalBounds.Bottom - p.y.PhysicalBounds.Bottom) <= 3)),
                $"adjacent results must not be near-coincident duplicates, got {summary}");

            // Window -> Monitor -> VirtualDesktop 回退链：点不在窗口内时从 Monitor 起；点不在显示器内时只剩 VirtualDesktop。
            var monitorHits = querySession.QueryHierarchyAtVirtualPoint(800, 50);
            string monitorSummary = string.Join(" > ", monitorHits.Select(h => $"{h.Kind}:{h.Name}"));
            Assert(monitorHits.Count == 2 && monitorHits[0].Kind == SnapElementKind.Monitor && monitorHits[1].Kind == SnapElementKind.VirtualDesktop,
                $"outside windows but inside monitor must fall back to Monitor,VirtualDesktop; got {monitorSummary}");
            var desktopHits = querySession.QueryHierarchyAtVirtualPoint(500, 750);
            string desktopSummary = string.Join(" > ", desktopHits.Select(h => $"{h.Kind}:{h.Name}"));
            Assert(desktopHits.Count == 1 && desktopHits[0].Kind == SnapElementKind.VirtualDesktop,
                $"outside monitor must fall back to VirtualDesktop only; got {desktopSummary}");
            Console.WriteLine($"  [INFO] hierarchy order={summary}; fallback outside window=[{monitorSummary}]; outside monitor=[{desktopSummary}]");
        }

        // 4) 阻塞 probe（故意忽略取消令牌）下 Dispose() 仍须在有限时间内返回，不能挂死。
        var gate3 = new ManualResetEventSlim(false);
        var entered3 = new ManualResetEventSlim(false);
        var blockingSession = new UIElementSnapshotSession(new[] { a }, desktop, (w, ct) =>
        {
            entered3.Set();
            gate3.Wait();
            return Array.Empty<SnapElementCandidate>();
        }, 50, 50, startBackgroundScan: true);
        Assert(entered3.Wait(3000), "blocking probe must start within 3s");
        long disposeMs;
        var sw = Stopwatch.StartNew();
        try
        {
            blockingSession.Dispose();
        }
        finally
        {
            sw.Stop();
            disposeMs = sw.ElapsedMilliseconds;
            gate3.Set();
        }
        Assert(disposeMs < 1500, $"Dispose() with a blocked probe must return promptly (Join budget 200ms), elapsed={disposeMs}ms");
        Console.WriteLine($"  [INFO] Dispose with blocked probe returned in {disposeMs}ms");
    }

    private static bool P3Between(double value, double a, double b)
    {
        double lo = Math.Min(a, b);
        double hi = Math.Max(a, b);
        return value >= lo - 1e-9 && value <= hi + 1e-9;
    }

    private static double P3EdgeDistance(Rect a, Rect b) =>
        Math.Abs(a.Left - b.Left) + Math.Abs(a.Top - b.Top) + Math.Abs(a.Right - b.Right) + Math.Abs(a.Bottom - b.Bottom);

    private static double P3MaxEdgeDiff(Rect a, Rect b) =>
        Math.Max(Math.Max(Math.Abs(a.Left - b.Left), Math.Abs(a.Top - b.Top)), Math.Max(Math.Abs(a.Right - b.Right), Math.Abs(a.Bottom - b.Bottom)));

    private static void TestCaptureOverlayP3HoverAnimationAndCapsuleSta()
    {
        const int W = 1280, H = 720;
        CapturedDesktop desktop = P3CreateDesktop(W, H);
        var window = new WindowCandidate(new IntPtr(0x4101), "P3MainWindow", new PhysicalRect(80, 60, 1120, 600), 0);
        var cardRect = new PhysicalRect(150, 160, 260, 180);
        var panelRect = new PhysicalRect(120, 120, 600, 420);
        var toolbarRect = new PhysicalRect(140, 420, 400, 44);
        var windowRect = new PhysicalRect(80, 60, 1120, 600);
        var monitorRect = new PhysicalRect(0, 0, W, H);
        var settings = new AppSettings();
        IImageExportService export = new ImageExportService();
        CaptureOverlayWindow? overlay = null;

        using var session = new UIElementSnapshotSession(new[] { window }, desktop, (w, ct) =>
        {
            if (w.Handle != window.Handle) return Array.Empty<SnapElementCandidate>();
            return new[]
            {
                new SnapElementCandidate(cardRect, window.Handle, SnapElementKind.Element, 3, "CardA", "Pane"),
                new SnapElementCandidate(new PhysicalRect(170, 270, 120, 32), window.Handle, SnapElementKind.Element, 4, "CardButton", "Button"),
                new SnapElementCandidate(panelRect, window.Handle, SnapElementKind.Container, 1, "WorkPanel", "Pane"),
                new SnapElementCandidate(toolbarRect, window.Handle, SnapElementKind.Container, 2, "ToolBar", "ToolBar")
            };
        }, 200, 200, startBackgroundScan: true);
        Assert(session.WaitForCompletion(3000), "P3 overlay session must complete scanning within 3s");

        try
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            overlay = ShowOverlay(desktop, settings, export);
            overlay.SetUIElementSessionForTest(session);

            double sx = overlay.RootGrid.ActualWidth / W;
            double sy = overlay.RootGrid.ActualHeight / H;
            Assert(sx > 0.5 && sy > 0.5, $"overlay root should cover the 1280x720 desktop, actual={overlay.RootGrid.ActualWidth}x{overlay.RootGrid.ActualHeight}, scale={sx:F3}x{sy:F3}");
            Point DipPoint(double imageX, double imageY) => new((imageX + 0.5) * sx, (imageY + 0.5) * sy);
            Rect ExpectedDip(PhysicalRect r) => new(r.X * sx, r.Y * sy, r.Width * sx, r.Height * sy);

            // 1) 首次悬停：直接贴合卡片，动画未启动，且不存在从 (0,0,0,0) 飞入。
            overlay.SimulateHoverAtDipForTest(DipPoint(200, 200), force: true);
            string h1 = string.Join(" > ", overlay.CurrentHoverHierarchy.Select(h => $"{h.Kind}:{h.Name}"));
            Assert(overlay.CurrentHoverHierarchy.Count == 4 && overlay.CurrentHoverHierarchy[0].Name == "CardA" && overlay.CurrentHoverHierarchy[1].Name == "WorkPanel" && overlay.CurrentHoverHierarchy[2].Kind == SnapElementKind.Window && overlay.CurrentHoverHierarchy[3].Kind == SnapElementKind.Monitor,
                $"first hover hierarchy must be CardA,WorkPanel,Window,Monitor; got {h1}");
            Assert(overlay.CurrentHoverHierarchyIndex == 0, $"first hover hierarchy index must be 0, got {overlay.CurrentHoverHierarchyIndex}");
            Assert(overlay.CurrentHoverImageRect == cardRect, $"first hover CurrentHoverImageRect must immediately equal card {cardRect}, got {overlay.CurrentHoverImageRect}");
            Assert(!overlay.IsHoverAnimationRunning, "first hover must snap directly and not start hover animation");
            Rect cardDip = overlay.AnimatedHoverDipRect;
            Assert(cardDip.Width > 1 && cardDip.Height > 1, $"first hover animated rect must be the card, not zero/empty; got {cardDip}");
            Assert(P3MaxEdgeDiff(cardDip, ExpectedDip(cardRect)) <= 1.0,
                $"first hover AnimatedHoverDipRect must match card target within 1 DIP; animated={cardDip}, expected={ExpectedDip(cardRect)}");
            Console.WriteLine($"  [INFO] P3 first hover=[{h1}] rect={overlay.CurrentHoverImageRect} animated={cardDip} running={overlay.IsHoverAnimationRunning}");

            // 2) 悬停移动到工具栏：物理目标立即切换，动画启动；按 16ms 步进单调收敛、无过冲。
            overlay.SimulateHoverAtDipForTest(DipPoint(300, 440), force: true);
            Assert(overlay.CurrentHoverImageRect == toolbarRect, $"moving hover to toolbar must immediately set CurrentHoverImageRect={toolbarRect}, got {overlay.CurrentHoverImageRect}");
            Assert(overlay.CurrentHoverHierarchy.Count > 0 && overlay.CurrentHoverHierarchy[0].Name == "ToolBar", $"toolbar hierarchy top must be ToolBar, got {overlay.CurrentHoverHierarchy.FirstOrDefault()?.Name}");
            Assert(overlay.IsHoverAnimationRunning, "moving hover from card to toolbar must start damped hover animation");
            Rect toolbarDip = ExpectedDip(toolbarRect);
            double prevDist = P3EdgeDistance(overlay.AnimatedHoverDipRect, toolbarDip);
            int animSteps = 0;
            while (overlay.IsHoverAnimationRunning && animSteps < 80)
            {
                Rect before = overlay.AnimatedHoverDipRect;
                overlay.AdvanceHoverAnimationForTest(0.016);
                Rect after = overlay.AnimatedHoverDipRect;
                Assert(P3Between(after.Left, before.Left, toolbarDip.Left) && P3Between(after.Top, before.Top, toolbarDip.Top) && P3Between(after.Right, before.Right, toolbarDip.Right) && P3Between(after.Bottom, before.Bottom, toolbarDip.Bottom),
                    $"hover animation must not overshoot target on step {animSteps + 1}; before={before}, after={after}, target={toolbarDip}");
                double dist = P3EdgeDistance(after, toolbarDip);
                Assert(dist <= prevDist + 1e-6, $"hover animation distance must be non-increasing on step {animSteps + 1}; prev={prevDist:F4}, now={dist:F4}");
                if (overlay.IsHoverAnimationRunning)
                    Assert(dist < prevDist - 1e-4, $"hover animation must make monotonic progress while running on step {animSteps + 1}; prev={prevDist:F4}, now={dist:F4}");
                prevDist = dist;
                animSteps++;
            }
            Assert(!overlay.IsHoverAnimationRunning, $"hover animation must converge and stop within 80 steps, still running after {animSteps} steps");
            Assert(P3MaxEdgeDiff(overlay.AnimatedHoverDipRect, toolbarDip) <= 0.51,
                $"converged hover rect must match toolbar within epsilon 0.5 DIP; animated={overlay.AnimatedHoverDipRect}, expected={toolbarDip}");
            Console.WriteLine($"  [INFO] P3 toolbar transition converged in {animSteps} x 16ms steps, rect={overlay.AnimatedHoverDipRect}");

            // 3) 层级步进：卡片 -> 面板 -> 整窗 -> 显示器（+1 / -1 / clamp / wrap 双向）。
            overlay.SimulateHoverAtDipForTest(DipPoint(200, 200), force: true);
            Assert(overlay.CurrentHoverHierarchy.Count == 4 && overlay.CurrentHoverHierarchyIndex == 0 && overlay.CurrentHoverImageRect == cardRect,
                $"re-hover card must reset hierarchy to CardA index 0; index={overlay.CurrentHoverHierarchyIndex}, rect={overlay.CurrentHoverImageRect}");
            Assert(overlay.StepHoverHierarchyForTest(+1) && overlay.CurrentHoverHierarchyIndex == 1 && overlay.CurrentHoverImageRect == panelRect && overlay.CurrentHoverHierarchy[1].Name == "WorkPanel",
                $"step +1 from card must select WorkPanel and update rect; index={overlay.CurrentHoverHierarchyIndex}, rect={overlay.CurrentHoverImageRect}");
            Assert(overlay.IsHoverAnimationRunning, "stepping hierarchy to a different rect must start hover animation");
            Assert(overlay.StepHoverHierarchyForTest(+1) && overlay.CurrentHoverHierarchyIndex == 2 && overlay.CurrentHoverImageRect == windowRect && overlay.CurrentHoverHierarchy[2].Kind == SnapElementKind.Window && overlay.CurrentHoverHierarchy[2].Name == "P3MainWindow",
                $"step +1 from panel must select whole window and update rect; index={overlay.CurrentHoverHierarchyIndex}, rect={overlay.CurrentHoverImageRect}");
            Assert(overlay.StepHoverHierarchyForTest(+1) && overlay.CurrentHoverHierarchyIndex == 3 && overlay.CurrentHoverImageRect == monitorRect && overlay.CurrentHoverHierarchy[3].Kind == SnapElementKind.Monitor,
                $"step +1 from window must select monitor and update rect; index={overlay.CurrentHoverHierarchyIndex}, rect={overlay.CurrentHoverImageRect}");
            Assert(!overlay.StepHoverHierarchyForTest(+1) && overlay.CurrentHoverHierarchyIndex == 3, "step +1 at monitor without wrap must clamp at index 3");
            Assert(overlay.StepHoverHierarchyForTest(-1) && overlay.CurrentHoverHierarchyIndex == 2 && overlay.CurrentHoverImageRect == windowRect, "step -1 from monitor must select whole window");
            Assert(overlay.StepHoverHierarchyForTest(+1, wrap: true) && overlay.CurrentHoverHierarchyIndex == 3 && overlay.CurrentHoverImageRect == monitorRect, "step +1 wrap from window must select monitor");
            Assert(overlay.StepHoverHierarchyForTest(+1, wrap: true) && overlay.CurrentHoverHierarchyIndex == 0 && overlay.CurrentHoverImageRect == cardRect, "step +1 wrap from monitor must cycle to card");
            Assert(overlay.StepHoverHierarchyForTest(-1, wrap: true) && overlay.CurrentHoverHierarchyIndex == 3 && overlay.CurrentHoverImageRect == monitorRect, "step -1 wrap from card must cycle to monitor");
            Console.WriteLine("  [INFO] hierarchy stepping CardA -> WorkPanel -> Window -> Monitor, clamp and wrap verified");

            // 4) 底部精工切换栏：可见、位于显示器底部居中。
            Assert(overlay.IsShapeModeCapsuleVisible, "ShapeModeCapsule must be visible during idle hover");
            Rect capsule = overlay.ShapeCapsuleBoundsDip;
            double rootW = overlay.RootGrid.ActualWidth;
            double rootH = overlay.RootGrid.ActualHeight;
            Assert(capsule.Width > 0 && capsule.Height > 0, $"ShapeModeCapsule bounds must be non-empty, got {capsule}");
            Assert(capsule.Top > rootH * 0.5, $"ShapeModeCapsule must sit in the bottom half of the desktop; top={capsule.Top:F1}, height={rootH:F1}");
            Assert(Math.Abs((capsule.Left + capsule.Width * 0.5) - rootW * 0.5) <= 1.0,
                $"ShapeModeCapsule must be horizontally centered; center={capsule.Left + capsule.Width * 0.5:F2}, rootCenter={rootW * 0.5:F2}, bounds={capsule}");
            Console.WriteLine($"  [INFO] ShapeModeCapsule visible bounds={capsule}, root={rootW:F1}x{rootH:F1}");

            // 5) Dark / Light 主题切换正常更新切换栏配色，无异常。
            overlay.ApplyTheme(false);
            Pump(120);
            Assert(!overlay.IsDarkThemeActive, "ApplyTheme(false) must switch overlay to light theme");
            SolidColorBrush? lightCapsuleBg = overlay.Resources["ShapeCapsuleBackgroundBrush"] as SolidColorBrush;
            Assert(lightCapsuleBg is not null && lightCapsuleBg.Color == ThemePalette.Get(false).OverlaySurface, $"light ShapeCapsuleBackgroundBrush mismatch: {lightCapsuleBg?.Color}, expected {ThemePalette.Get(false).OverlaySurface}");
            Assert(overlay.IsShapeModeCapsuleVisible, "ShapeModeCapsule must stay visible after switching to Light");
            overlay.ApplyTheme(true);
            Pump(120);
            Assert(overlay.IsDarkThemeActive, "ApplyTheme(true) must switch overlay back to dark theme");
            SolidColorBrush? darkCapsuleBg = overlay.Resources["ShapeCapsuleBackgroundBrush"] as SolidColorBrush;
            Assert(darkCapsuleBg is not null && darkCapsuleBg.Color == ThemePalette.Get(true).OverlaySurface, $"dark ShapeCapsuleBackgroundBrush mismatch: {darkCapsuleBg?.Color}, expected {ThemePalette.Get(true).OverlaySurface}");
            Console.WriteLine("  [INFO] Dark/Light theme toggles applied cleanly to ShapeModeCapsule");

            // 6) 动画进行中关闭窗口：必须停止动画并解除对注入会话的 ElementsUpdated 订阅。
            overlay.SimulateHoverAtDipForTest(DipPoint(300, 440), force: true);
            Assert(overlay.IsHoverAnimationRunning, "hover change before close must leave an active animation subscription to test cleanup");
            CloseOverlaySafe(overlay);
            Assert(!overlay.IsHoverAnimationRunning, "closing overlay must stop hover animation and unsubscribe Rendering");
            EventHandler? remaining = GetField<EventHandler?>(session, "ElementsUpdated");
            Assert(remaining is null, "closing overlay must detach session.ElementsUpdated subscription (no handler leak)");
            Console.WriteLine("  [INFO] overlay closed: hover animation stopped, session.ElementsUpdated detached");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            CloseOverlaySafe(overlay);
        }
    }
}
