using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;
using ZZsnap.UI;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Brushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfSeparator = System.Windows.Controls.Separator;

namespace ZZsnap.Tests;

internal static partial class Program
{
    // ───────────────────────── P0 Wave 3 共用辅助 ─────────────────────────

    private static BitmapSource CreateSolidBitmap(int width, int height, byte r, byte g, byte b)
    {
        byte[] px = new byte[width * height * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, px, width * 4);
        bmp.Freeze();
        return bmp;
    }

    private static byte[] RenderAnnotationsToBgra(int width, int height, IReadOnlyList<AnnotationItem> items)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            AnnotationRenderer.RenderAnnotations(dc, items, null, null, 1.0, 1.0);
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return ReadBgra(rtb);
    }

    private static (int R, int G, int B, int A) PixelAt(byte[] bgra, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return (bgra[i + 2], bgra[i + 1], bgra[i], bgra[i + 3]);
    }

    private static int MaxRgbDiff((int R, int G, int B, int A) a, (int R, int G, int B, int A) b)
        => Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));

    private static int CountRegionalDiff(byte[] a, byte[] b, int width, int height, int x0, int y0, int rw, int rh, int tolerance = 0)
    {
        int count = 0;
        for (int y = y0; y < y0 + rh && y < height; y++)
            for (int x = x0; x < x0 + rw && x < width; x++)
            {
                int i = (y * width + x) * 4;
                int d = Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2])));
                if (d > tolerance) count++;
            }
        return count;
    }

    private static void ClickButtonViaAutomation(WpfButton button)
    {
        var peer = new ButtonAutomationPeer(button);
        var invoke = peer.GetPattern(PatternInterface.Invoke) as IInvokeProvider
            ?? throw new Exception("ButtonAutomationPeer did not expose IInvokeProvider");
        invoke.Invoke();
        Pump(90);
    }

    private static string CompleteButtonText(CaptureOverlayWindow overlay)
    {
        WpfButton? button = overlay.CompleteButton;
        if (button?.Content is TextBlock tb) return tb.Text;
        return button?.Content?.ToString() ?? string.Empty;
    }

    // ───────────────────────── 单元测试 1：主题设置与持久化 ─────────────────────────

    private static void TestAppSettingsThemeModesAndPersistence()
    {
        var defaults = new AppSettings();
        Assert(defaults.ThemeMode == AppThemeMode.Dark, $"ThemeMode default should be Dark, got {defaults.ThemeMode}");
        Assert(AppSettings.ResolveIsDarkTheme(AppThemeMode.Dark), "ResolveIsDarkTheme(Dark) must be true");
        Assert(!AppSettings.ResolveIsDarkTheme(AppThemeMode.Light), "ResolveIsDarkTheme(Light) must be false");
        bool systemDark = AppSettings.ResolveIsDarkTheme(AppThemeMode.System);
        Assert(systemDark || !systemDark, "ResolveIsDarkTheme(System) must return a bool without throwing");
        Assert(AppSettings.ResolveIsDarkTheme((AppThemeMode)999), "invalid enum should safely resolve dark");

        string dir = Path.Combine(Path.GetTempPath(), "ZZsnap_P0_Settings_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "settings.json");
        try
        {
            var svc = new SettingsService(path);
            var settings = new AppSettings { ThemeMode = AppThemeMode.Dark };
            svc.Save(settings);
            Assert(new SettingsService(path).Load().ThemeMode == AppThemeMode.Dark, "Dark round-trip failed");
            settings.ThemeMode = AppThemeMode.Light;
            svc.Save(settings);
            string savedJson = File.ReadAllText(path);
            Assert(savedJson.Contains("Light"), $"saved JSON should persist enum name Light: {savedJson}");
            Assert(new SettingsService(path).Load().ThemeMode == AppThemeMode.Light, "Light round-trip failed");
            settings.ThemeMode = AppThemeMode.System;
            svc.Save(settings);
            Assert(new SettingsService(path).Load().ThemeMode == AppThemeMode.System, "System round-trip failed");
            Assert(svc.Current.ThemeMode == AppThemeMode.System, "Save should update Current.ThemeMode to System");

            // 旧版 settings.json 缺失 ThemeMode：平滑回退 Dark，且保留其余字段
            File.WriteAllText(path, "{\"DefaultSaveFormat\":\"Jpeg\",\"ColorCopyFormat\":\"Rgb\",\"CaptureHotkeyModifiers\":3,\"CaptureHotkeyVirtualKey\":65,\"PinHotkeyModifiers\":3,\"PinHotkeyVirtualKey\":80}");
            var legacy = new SettingsService(path).Load();
            Assert(legacy.ThemeMode == AppThemeMode.Dark, $"legacy JSON missing ThemeMode must default Dark, got {legacy.ThemeMode}");
            Assert(legacy.DefaultSaveFormat == SaveImageFormat.Jpeg && legacy.ColorCopyFormat == ColorCopyFormat.Rgb, "legacy fields should still load");

            // 非法枚举值（数字/未知字符串/null）归一化为 Dark
            File.WriteAllText(path, "{\"ThemeMode\": 77}");
            Assert(new SettingsService(path).Load().ThemeMode == AppThemeMode.Dark, "invalid numeric ThemeMode must normalize to Dark");
            File.WriteAllText(path, "{\"ThemeMode\": \"Neon\"}");
            Assert(new SettingsService(path).Load().ThemeMode == AppThemeMode.Dark, "unknown string ThemeMode must fall back to Dark");
            File.WriteAllText(path, "{\"ThemeMode\": null}");
            Assert(new SettingsService(path).Load().ThemeMode == AppThemeMode.Dark, "null ThemeMode must fall back to Dark");

            // 写入路径同样校验非法枚举
            svc.Save(new AppSettings { ThemeMode = (AppThemeMode)42 });
            Assert(svc.Current.ThemeMode == AppThemeMode.Dark, "Save must normalize invalid ThemeMode in memory");
            Assert(new SettingsService(path).Load().ThemeMode == AppThemeMode.Dark, "invalid ThemeMode persisted must normalize to Dark");
            Console.WriteLine($"  [INFO] ThemeMode Dark/Light/System round-trip OK; missing/invalid -> Dark; ResolveIsDarkTheme(System)={systemDark}");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    // ───────────────────────── 单元测试 2：AnnotationGeometryPolicy.ApplyConstraint ─────────────────────────

    private static void TestAnnotationGeometryPolicy()
    {
        var start = new Point(100, 100);
        (Point Raw, Point Expected)[] shapeCases =
        {
            (new Point(220, 170), new Point(220, 220)),
            (new Point(60, 140), new Point(60, 140)),
            (new Point(20, 10), new Point(10, 10)),
            (new Point(150, 30), new Point(170, 30)),
        };
        foreach (AnnotationToolKind kind in new[] { AnnotationToolKind.Rectangle, AnnotationToolKind.Ellipse })
        {
            foreach (var (raw, expected) in shapeCases)
            {
                Point got = AnnotationGeometryPolicy.ApplyConstraint(kind, start, raw, constrain: true);
                Assert(Math.Abs(got.X - expected.X) < 1e-9 && Math.Abs(got.Y - expected.Y) < 1e-9, $"{kind} constrain({raw}) should be {expected}, got {got}");
                double dx = got.X - start.X, dy = got.Y - start.Y;
                Assert(Math.Abs(Math.Abs(dx) - Math.Abs(dy)) < 1e-9, $"{kind} result must be square: dx={dx}, dy={dy}");
                Assert(Math.Sign(dx) == Math.Sign(raw.X - start.X) && Math.Sign(dy) == Math.Sign(raw.Y - start.Y), $"{kind} must preserve quadrant signs: raw={raw}, got={got}");
            }
        }

        double[] angles = { 0.0, 22.4, 22.6, 67.4, 67.6, 112.4, 112.6, 157.4, 157.6, 202.4, 202.6, 247.4, 247.6, 292.4, 292.6, 337.4, 337.6, 359.0 };
        foreach (AnnotationToolKind kind in new[] { AnnotationToolKind.Arrow, AnnotationToolKind.Brush, AnnotationToolKind.Highlighter })
        {
            foreach (double angleDeg in angles)
            {
                const double len = 100.0;
                double rad = angleDeg * Math.PI / 180.0;
                var raw = new Point(start.X + Math.Cos(rad) * len, start.Y + Math.Sin(rad) * len);
                Point got = AnnotationGeometryPolicy.ApplyConstraint(kind, start, raw, constrain: true);
                double dx = got.X - start.X, dy = got.Y - start.Y;
                double gotLen = Math.Sqrt(dx * dx + dy * dy);
                double gotAngle = Math.Atan2(dy, dx) * 180.0 / Math.PI;
                double snapped = Math.Round(gotAngle / 45.0) * 45.0;
                double diff = Math.Abs(gotAngle - snapped);
                diff = Math.Min(diff, 360.0 - diff);
                Assert(diff < 1e-6, $"{kind} angle {angleDeg} should snap to 45° multiple, got {gotAngle}° (snap diff {diff}°)");
                Assert(Math.Abs(gotLen - len) < 1e-6, $"{kind} angle {angleDeg} must preserve length {len}, got {gotLen}");
            }
            Point diag = AnnotationGeometryPolicy.ApplyConstraint(kind, start, new Point(140, 160), true);
            double ddx = diag.X - start.X, ddy = diag.Y - start.Y;
            Assert(Math.Abs(ddx - ddy) < 1e-9 && Math.Abs(Math.Sqrt(ddx * ddx + ddy * ddy) - Math.Sqrt(40 * 40 + 60 * 60)) < 1e-9, $"{kind} (40,60) should snap to 45° preserving length, got ({ddx},{ddy})");
        }

        Assert(AnnotationGeometryPolicy.ApplyConstraint(AnnotationToolKind.Rectangle, start, new Point(220, 170), false) == new Point(220, 170), "constrain=false must return rawEnd unchanged");
        Assert(double.IsNaN(AnnotationGeometryPolicy.ApplyConstraint(AnnotationToolKind.Arrow, start, new Point(double.NaN, 50), false).X), "constrain=false must return non-finite rawEnd unchanged");
        Point nanEnd = AnnotationGeometryPolicy.ApplyConstraint(AnnotationToolKind.Rectangle, start, new Point(double.NaN, 10), true);
        Assert(double.IsNaN(nanEnd.X) && nanEnd.Y == 10, "non-finite rawEnd must be returned safely for Rectangle");
        Point infStart = AnnotationGeometryPolicy.ApplyConstraint(AnnotationToolKind.Arrow, new Point(double.PositiveInfinity, 0), new Point(50, 50), true);
        Assert(infStart == new Point(50, 50), "non-finite start must return rawEnd unchanged");
        Point infEnd = AnnotationGeometryPolicy.ApplyConstraint(AnnotationToolKind.Arrow, start, new Point(double.PositiveInfinity, 0), true);
        Assert(double.IsPositiveInfinity(infEnd.X), "infinite rawEnd must be returned safely for Arrow");
        Point zero = AnnotationGeometryPolicy.ApplyConstraint(AnnotationToolKind.Arrow, start, start, true);
        Assert(zero == start, "zero-length arrow constraint should return start safely");
        Console.WriteLine("  [INFO] ApplyConstraint: square 4 quadrants, 8-direction snapping w/ length preserved, constrain=false & NaN/Inf safety OK");
    }

    // ───────────────────────── 单元测试 3：序号笔递增/撤销/上限/克隆 + 渲染像素 ─────────────────────────

    private static void TestNumberMarkerSequenceAndRender()
    {
        var engine = new AnnotationEngine();
        Assert(engine.GetNextMarkerNumber() == 1, "empty engine should propose marker #1");
        for (int expected = 1; expected <= 3; expected++)
        {
            int n = engine.GetNextMarkerNumber();
            Assert(n == expected, $"marker number should be {expected}, got {n}");
            engine.Add(new NumberMarkerAnnotation { X = 100 + expected * 10, Y = 100, Number = n, Radius = 14, StrokeColor = Color.FromRgb(0xFB, 0x38, 0x38) });
        }
        Assert(engine.Items.Count == 3, $"3 markers should be committed, got {engine.Items.Count}");
        Assert(engine.GetNextMarkerNumber() == 4, $"after 1,2,3 next marker should be 4, got {engine.GetNextMarkerNumber()}");
        Assert(engine.Undo() && engine.Items.Count == 2 && engine.GetNextMarkerNumber() == 3, "Undo should remove #3 and naturally roll next number back to 3");
        Assert(engine.CanRedo && engine.Redo() && engine.Items.Count == 3 && engine.GetNextMarkerNumber() == 4, "Redo should restore #3 and next number 4");
        Assert(engine.Undo(), "second Undo should succeed");
        engine.Add(new NumberMarkerAnnotation { X = 130, Y = 100, Number = engine.GetNextMarkerNumber() });
        Assert(engine.Items.Count == 3 && ((NumberMarkerAnnotation)engine.Items[2]).Number == 3, "marker re-added after undo should reuse #3");
        Assert(!engine.CanRedo && engine.GetNextMarkerNumber() == 4, "new marker commit must clear redo and propose #4 next");
        engine.Add(new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 10, StartY = 10, EndX = 60, EndY = 40 });
        Assert(engine.GetNextMarkerNumber() == 4, "non-marker items must not affect marker numbering");

        var cap = new AnnotationEngine();
        cap.Add(new NumberMarkerAnnotation { X = 50, Y = 50, Number = 99 });
        Assert(cap.GetNextMarkerNumber() == 99, $"max marker 99 must clamp next to 99, got {cap.GetNextMarkerNumber()}");
        cap.ActiveDraft = new NumberMarkerAnnotation { X = 60, Y = 60, Number = 100 };
        cap.CommitDraft();
        Assert(cap.Items.Count == 1, "out-of-range Number=100 draft must be rejected by CommitDraft");
        var cap2 = new AnnotationEngine();
        cap2.Add(new NumberMarkerAnnotation { X = 50, Y = 50, Number = 50 });
        Assert(cap2.GetNextMarkerNumber() == 51, "max 50 should propose 51");

        var marker = new NumberMarkerAnnotation { Id = Guid.NewGuid(), X = 10, Y = 20, Number = 7, Radius = 14, StrokeColor = Color.FromRgb(10, 20, 30), StrokeThickness = 5 };
        var clone = marker.Clone();
        Assert(!ReferenceEquals(clone, marker) && clone.Id == marker.Id && clone.Number == 7 && clone.X == 10 && clone.Y == 20 && clone.Radius == 14 && clone.StrokeColor == marker.StrokeColor, "Clone should copy all fields");
        clone.X = 99; clone.Number = 8; clone.StrokeColor = Color.FromRgb(200, 0, 0);
        Assert(marker.X == 10 && marker.Number == 7 && marker.StrokeColor == Color.FromRgb(10, 20, 30), "mutating clone must not affect original");
        var translated = marker.CreateTranslated(30, -5);
        Assert(translated.X == 40 && translated.Y == 15 && translated.Number == 7 && translated.Id == marker.Id && marker.X == 10 && marker.Y == 20, "CreateTranslated should shift only X/Y and keep original intact");
        translated.Number = 9;
        Assert(marker.Number == 7, "mutating translated marker must not affect original");

        const int W = 140, H = 140;
        var items = new List<AnnotationItem>
        {
            new NumberMarkerAnnotation { X = 70, Y = 70, Number = 1, Radius = 18, StrokeThickness = 3, StrokeColor = Color.FromRgb(0xFB, 0x38, 0x38) }
        };
        byte[] px = RenderAnnotationsToBgra(W, H, items);
        int redPixels = 0;
        for (int y = 48; y <= 92; y++)
            for (int x = 48; x <= 92; x++)
            {
                var p = PixelAt(px, W, x, y);
                if (p.R >= 180 && p.R - p.G >= 80 && p.R - p.B >= 80) redPixels++;
            }
        Assert(redPixels > 500, $"solid colored marker disc should cover hundreds of pixels, got {redPixels}");
        int ringColored = 0;
        for (int k = 0; k < 24; k++)
        {
            double a = k * Math.PI / 12.0;
            int sx = (int)Math.Round(70 + 14.2 * Math.Cos(a)), sy = (int)Math.Round(70 + 14.2 * Math.Sin(a));
            var p = PixelAt(px, W, sx, sy);
            if (p.R >= 180 && p.R - p.G >= 80 && p.R - p.B >= 80) ringColored++;
        }
        Assert(ringColored >= 20, $"marker disc interior ring should be solid red at 24 sample angles, got {ringColored}/24");
        int whiteInCenter = 0; double whiteSumX = 0, whiteSumY = 0;
        for (int y = 56; y <= 84; y++)
            for (int x = 56; x <= 84; x++)
            {
                double dx = x - 70, dy = y - 70;
                if (dx * dx + dy * dy > 11.0 * 11.0) continue;
                var p = PixelAt(px, W, x, y);
                if (p.R >= 235 && p.G >= 235 && p.B >= 235 && p.A >= 250) { whiteInCenter++; whiteSumX += x; whiteSumY += y; }
            }
        Assert(whiteInCenter >= 8, $"centered white digit pixels inside marker should exist, got {whiteInCenter}");
        double cx = whiteSumX / whiteInCenter, cy = whiteSumY / whiteInCenter;
        Assert(Math.Abs(cx - 70) <= 2.5 && Math.Abs(cy - 70) <= 2.5, $"white digit should be centered at (70,70), centroid=({cx:F2},{cy:F2})");
        var corner = PixelAt(px, W, 2, 2);
        Assert(corner.R == 255 && corner.G == 255 && corner.B == 255, "background should remain pure white");
        Console.WriteLine($"  [INFO] number markers 1->2->3, undo->3, redo->4, cap 99, Clone/Translate independent; render red={redPixels}, ring={ringColored}/24, whiteDigit={whiteInCenter}, centroid=({cx:F2},{cy:F2})");
    }

    // ───────────────────────── 单元测试 4：荧光笔整笔均匀半透明、自交不叠加 ─────────────────────────

    private static void TestHighlighterUniformOpacity()
    {
        const int W = 220, H = 220;
        var points = new List<Point>();
        void AddLine(Point a, Point b, int steps)
        {
            for (int i = 1; i <= steps; i++)
                points.Add(new Point(a.X + (b.X - a.X) * i / steps, a.Y + (b.Y - a.Y) * i / steps));
        }
        var p0 = new Point(40, 50);
        var p1 = new Point(180, 170);
        var p2 = new Point(180, 50);
        var p3 = new Point(40, 170);
        points.Add(p0);
        AddLine(p0, p1, 14);
        AddLine(p1, p2, 12);
        AddLine(p2, p3, 14);
        AddLine(p3, p0, 12);

        Color ink = Color.FromRgb(255, 0, 0);
        var highlighter = new HighlighterAnnotation { StrokeColor = ink, StrokeThickness = 24.0, Opacity = 0.42 };
        highlighter.Points.AddRange(points);
        byte[] zigzag = RenderAnnotationsToBgra(W, H, new List<AnnotationItem> { highlighter });

        var straight = new HighlighterAnnotation { StrokeColor = ink, StrokeThickness = 24.0, Opacity = 0.42 };
        straight.Points.Add(new Point(25, 110));
        straight.Points.Add(new Point(195, 110));
        byte[] singlePass = RenderAnnotationsToBgra(W, H, new List<AnnotationItem> { straight });

        var crossing = PixelAt(zigzag, W, 110, 110);
        var passA = PixelAt(zigzag, W, 65, 71);
        var passB = PixelAt(zigzag, W, 155, 71);
        var straightMid = PixelAt(singlePass, W, 110, 110);
        var straightOff = PixelAt(singlePass, W, 110, 150);
        Assert(straightOff.R == 255 && straightOff.G == 255 && straightOff.B == 255, $"sample outside stroke should stay white, got {straightOff}");
        Assert(MaxRgbDiff(straightMid, (255, 148, 148, 255)) <= 3, $"single-pass blended color should be ~(255,148,148), got {straightMid}");
        Assert(MaxRgbDiff(crossing, straightMid) <= 2, $"self-intersection pixel must match single-pass color (uniform PushOpacity), crossing={crossing}, single={straightMid}");
        Assert(MaxRgbDiff(passA, straightMid) <= 2, $"first diagonal interior must match straight stroke, passA={passA}, single={straightMid}");
        Assert(MaxRgbDiff(passB, straightMid) <= 2, $"second diagonal interior must match straight stroke, passB={passB}, single={straightMid}");
        Assert(MaxRgbDiff(crossing, passA) <= 2 && MaxRgbDiff(crossing, passB) <= 2, $"crossing vs single-pass interior RGB diff must be <= 2: crossing={crossing}, passA={passA}, passB={passB}");
        Assert(straightMid.R - straightMid.G >= 60, $"highlighter should remain visibly colored, got {straightMid}");
        int minG = 255, maxG = 0, colored = 0;
        for (int i = 0; i < zigzag.Length; i += 4)
        {
            int g = zigzag[i + 1], r = zigzag[i + 2];
            if (r == 255 && g <= 150)
            {
                colored++;
                if (g < minG) minG = g;
                if (g > maxG) maxG = g;
            }
        }
        Assert(colored > 5000 && maxG - minG <= 2, $"all solid highlighter interior pixels should share one uniform blend, got G range {minG}..{maxG} over {colored} pixels");
        Console.WriteLine($"  [INFO] highlighter opacity={highlighter.Opacity}: straight={straightMid}, crossing={crossing}, passA={passA}, passB={passB}, crossing-pass diff={MaxRgbDiff(crossing, passA)}; solid={colored}px G range {minG}..{maxG}");
    }

    // ───────────────────────── 单元测试 5：PinHoverToolbarLayout 边界与命中 ─────────────────────────

    private static void TestPinHoverToolbarLayout()
    {
        (int W, int H)[] tooSmall = { (131, 44), (132, 43), (80, 30), (0, 0), (131, 43), (100, 200) };
        foreach (var (w, h) in tooSmall)
        {
            bool ok = PinHoverToolbarLayout.TryCompute(w, h, out PinHoverToolbarGeometry bad);
            Assert(!ok, $"TryCompute({w},{h}) must return false, got {bad}");
            Assert(PinHoverToolbarLayout.HitTest(w, h, w / 2, Math.Max(0, h - 1)) == -1 && PinHoverToolbarLayout.HitTest(w, h, 0, 0) == -1, $"HitTest({w},{h}) must return -1 for undersized client");
        }

        foreach (var (w, h) in new[] { (132, 44), (320, 220), (400, 300) })
        {
            Assert(PinHoverToolbarLayout.TryCompute(w, h, out PinHoverToolbarGeometry l), $"TryCompute({w},{h}) should return true");
            Assert(l.Width == 128f && l.Height == 32f && l.CornerRadius == 16f && l.X == (w - 128f) / 2f && l.Y == h - 8f - 32f, $"layout geometry mismatch for {w}x{h}: {l}");
            Assert(l.X >= 0 && l.Y >= 0 && l.Right <= w && l.Bottom <= h, $"capsule must stay strictly inside client {w}x{h}: {l}");
            float prevRight = float.NegativeInfinity;
            for (int i = 0; i < PinHoverToolbarLayout.ButtonCount; i++)
            {
                float left = l.GetButtonLeft(i), top = l.ButtonY, right = left + l.ButtonSize, bottom = top + l.ButtonSize;
                Assert(l.ButtonSize == 26f && left >= l.X && right <= l.Right && top >= l.Y && bottom <= l.Bottom, $"button {i} must lie inside capsule: ({left},{top})-({right},{bottom}) vs {l}");
                Assert(left > prevRight, $"button {i} overlaps previous button: left={left}, prevRight={prevRight}");
                prevRight = right;
                int cx = (int)Math.Floor(l.GetButtonCenterX(i)), cy = (int)Math.Floor(l.GetButtonCenterY(i));
                int hit = PinHoverToolbarLayout.HitTest(w, h, cx, cy);
                Assert(hit == i, $"HitTest({w},{h},{cx},{cy}) should be {i}, got {hit}");
                Assert(PinHoverToolbarLayout.HitTest(w, h, (int)left, (int)top) == i && PinHoverToolbarLayout.HitTest(w, h, (int)right - 1, (int)bottom - 1) == i, $"button {i} interior corners should hit");
            }
            for (int i = 0; i < PinHoverToolbarLayout.ButtonCount - 1; i++)
            {
                int gapX = (int)Math.Floor(l.GetButtonRight(i) + 2), gapY = (int)Math.Floor(l.GetButtonCenterY(i));
                Assert(PinHoverToolbarLayout.HitTest(w, h, gapX, gapY) == -1, $"gap between button {i} and {i + 1} at ({gapX},{gapY}) must miss");
            }
            Assert(PinHoverToolbarLayout.HitTest(w, h, (int)l.X + 2, (int)l.GetButtonCenterY(0)) == -1, "left capsule padding must miss");
            Assert(PinHoverToolbarLayout.HitTest(w, h, (int)(l.Right - 2), (int)l.GetButtonCenterY(3)) == -1, "right capsule padding must miss");
            Assert(PinHoverToolbarLayout.HitTest(w, h, (int)l.X - 2, (int)l.Y + 8) == -1, "outside left of capsule must miss");
            Assert(PinHoverToolbarLayout.HitTest(w, h, (int)l.Right + 1, (int)l.Y + 8) == -1, "outside right of capsule must miss");
            Assert(PinHoverToolbarLayout.HitTest(w, h, (int)l.GetButtonCenterX(0), (int)l.Y - 1) == -1, "above capsule must miss");
            Assert(PinHoverToolbarLayout.HitTest(w, h, (int)l.GetButtonCenterX(0), (int)l.Bottom + 1) == -1, "below capsule must miss");
            string ranges = string.Join(",", Enumerable.Range(0, 4).Select(i => $"{(int)l.GetButtonLeft(i)}..{(int)(l.GetButtonLeft(i) + l.ButtonSize)}"));
            Console.WriteLine($"  [INFO] layout {w}x{h}: capsule=({l.X},{l.Y},{l.Width}x{l.Height}), buttons=[{ranges}]");
        }
    }

    // ───────────────────────── STA 集成测试 6：CaptureOverlayWindow P0 全功能 ─────────────────────────

    private static WpfContextMenu? RightClickSelection(CaptureOverlayWindow overlay, double imageX, double imageY)
    {
        Point dip = ImageToDip(overlay, imageX, imageY);
        SetTestMousePosition(overlay, dip);
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent
        };
        overlay.RootGrid.RaiseEvent(args);
        Pump(180);
        if (overlay.SelectionContextMenu is null)
        {
            var args2 = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Right)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            };
            overlay.RaiseEvent(args2);
            Pump(180);
        }
        return overlay.SelectionContextMenu;
    }

    private static void CloseContextMenuSafely(CaptureOverlayWindow overlay)
    {
        WpfContextMenu? menu = overlay.SelectionContextMenu;
        if (menu is null) return;
        menu.IsOpen = false;
        PumpUntil(() => overlay.SelectionContextMenu is null, 2500, "selection context menu closed");
        Pump(60);
    }

    private static void TestCaptureOverlayP0FeaturesSta()
    {
        var settings = new AppSettings(); // Dark
        var export = new ImageExportService();
        CapturedDesktop desktop = CreateUiDesktop();
        CaptureOverlayWindow? overlay = null;
        CaptureOverlayWindow? lightOverlay = null;
        CaptureOverlayWindow? pinEditOverlay = null;
        try
        {
            overlay = ShowOverlay(desktop, settings, export);
            object o = overlay;
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            EnsureForeground(hwnd);

            // 1) 初始 UI 就绪：Dark 主题、P0 按钮/选项存在、滑块 6..36 默认 12
            Assert(overlay.IsDarkThemeActive, "Dark settings must open overlay with IsDarkThemeActive=true");
            Assert(overlay.NumberMarkerToolButton is not null && overlay.HighlighterToolButton is not null && overlay.CompleteButton is not null, "NumberMarkerToolButton, HighlighterToolButton and CompleteButton must all exist");
            string initialComplete = CompleteButtonText(overlay);
            Assert(initialComplete.Contains("完成") && initialComplete.Contains("✓"), $"normal CompleteButton must display '✓ 完成', got '{initialComplete}'");
            Assert(overlay.CurrentColorPreview is not null, "CurrentColorPreview must exist");
            Assert(Math.Abs(overlay.MosaicBlurSlider.Minimum - 6.0) < 1e-9 && Math.Abs(overlay.MosaicBlurSlider.Maximum - 36.0) < 1e-9 && Math.Abs(overlay.MosaicBlurSlider.Value - 12.0) < 1e-9, $"MosaicBlurSlider must be 6..36 default 12, got {overlay.MosaicBlurSlider.Minimum}..{overlay.MosaicBlurSlider.Maximum} value={overlay.MosaicBlurSlider.Value}");
            Assert(GetField<AnnotationEngine>(o, "_engine").Items.Count == 0, "new overlay should start with zero annotations");
            Console.WriteLine($"  [INFO] initial UI ready: dark={overlay.IsDarkThemeActive}, complete='{initialComplete}', tools=NumberMarker+Highlighter, slider=6..36(default 12)");

            // 选区建立（与既有 STA 测试相同的真实拖拽路径）
            CanvasDrag(overlay, 40, 40, 1640, 990, steps: 14);
            Pump(180);
            string state = GetField<object>(o, "_state").ToString() ?? "";
            PhysicalRect sel = GetField<PhysicalRect>(o, "_selection");
            AnnotationEngine engine = GetField<AnnotationEngine>(o, "_engine");
            Assert(state == "Selected", $"drag select should enter Selected, got {state}; sel={sel}");
            Assert(sel.Width > 1500 && sel.Height > 900, $"selection should cover most of virtual desktop, got {sel}");

            // 2) 16 色 2×8 色板：精确颜色 + 点击实时更新 CurrentColorPreview
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D1);
            Pump(120);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Rectangle", "key 1 should activate Rectangle tool");
            var colorButtons = GetField<List<WpfButton>>(o, "_colorButtons");
            Assert(colorButtons.Count == 16, $"palette must contain exactly 16 color buttons, got {colorButtons.Count}");
            var paletteGrid = colorButtons[0].Parent as UniformGrid ?? System.Windows.Media.VisualTreeHelper.GetParent(colorButtons[0]) as UniformGrid;
            Assert(paletteGrid is not null && paletteGrid.Rows == 2 && paletteGrid.Columns == 8, $"palette must be a 2x8 UniformGrid, got rows={paletteGrid?.Rows}, cols={paletteGrid?.Columns}");
            (byte R, byte G, byte B)[] expectedColors =
            {
                (0x00, 0x00, 0x00), (0x80, 0x80, 0x80), (0x80, 0x00, 0x00), (0xF7, 0x88, 0x3A),
                (0x30, 0x84, 0x30), (0x38, 0x5A, 0xD3), (0x80, 0x00, 0x80), (0x00, 0x99, 0x99),
                (0xFF, 0xFF, 0xFF), (0xC0, 0xC0, 0xC0), (0xFB, 0x38, 0x38), (0xFF, 0xFF, 0x00),
                (0x99, 0xCC, 0x00), (0x38, 0x94, 0xE4), (0xF3, 0x1B, 0xF3), (0x16, 0xDC, 0xDC)
            };
            for (int i = 0; i < 16; i++)
            {
                var swatch = colorButtons[i].Content as System.Windows.Shapes.Ellipse;
                var fill = swatch?.Fill as SolidColorBrush;
                Assert(fill is not null, $"palette button {i} should host a solid-color Ellipse swatch");
                Color actual = fill!.Color;
                Assert(actual.R == expectedColors[i].R && actual.G == expectedColors[i].G && actual.B == expectedColors[i].B, $"palette color {i} mismatch: expected #{expectedColors[i].R:X2}{expectedColors[i].G:X2}{expectedColors[i].B:X2}, got #{actual.R:X2}{actual.G:X2}{actual.B:X2}");
                Assert(colorButtons[i].Tag as string == (i == 10 ? "Active" : "Normal"), $"palette button {i} active tag mismatch: '{colorButtons[i].Tag}'");
            }
            Assert(overlay.CurrentColorPreview!.Background is SolidColorBrush initialPreview && initialPreview.Color == Color.FromRgb(0xFB, 0x38, 0x38), "default CurrentColorPreview should be #FB3838");
            Assert(overlay.OptionsCard.Visibility == Visibility.Visible && paletteGrid!.IsVisible && colorButtons[0].ActualWidth > 8, "palette should be actually laid out and visible under active tool");
            ClickButtonViaAutomation(colorButtons[5]); // 靛蓝 #385AD3
            Assert(overlay.CurrentColorPreview.Background is SolidColorBrush preview5 && preview5.Color == Color.FromRgb(0x38, 0x5A, 0xD3), $"clicking swatch 5 must update CurrentColorPreview to #385AD3, got {(overlay.CurrentColorPreview.Background as SolidColorBrush)?.Color}");
            Assert(colorButtons[5].Tag as string == "Active" && colorButtons[10].Tag as string == "Normal", "palette active tag must follow clicked swatch");
            ClickButtonViaAutomation(colorButtons[12]); // 草绿 #99CC00
            Assert(overlay.CurrentColorPreview.Background is SolidColorBrush preview12 && preview12.Color == Color.FromRgb(0x99, 0xCC, 0x00), "clicking swatch 12 must update CurrentColorPreview to #99CC00");
            ClickButtonViaAutomation(colorButtons[10]); // 恢复默认红
            Assert(overlay.CurrentColorPreview.Background is SolidColorBrush previewBack && previewBack.Color == Color.FromRgb(0xFB, 0x38, 0x38), "clicking swatch 10 must restore #FB3838");
            Console.WriteLine("  [INFO] palette: 16/16 palette colors in 2x8 grid; click #385AD3 -> #99CC00 -> #FB3838 live-updated CurrentColorPreview");

            // 3) 序号笔 (7)：点击两次提交 #1 #2，Ctrl+Z 撤销 #2 后新编号仍为 #2
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D7);
            Pump(100);
            Assert(GetField<object>(o, "_activeTool").ToString() == "NumberMarker", "key 7 should activate NumberMarker tool");
            CanvasClick(overlay, 420, 300);
            Pump(90);
            CanvasClick(overlay, 520, 300);
            Pump(110);
            Assert(engine.Items.Count == 2, $"two marker clicks should commit 2 annotations, got {engine.Items.Count}");
            var m1 = (NumberMarkerAnnotation)engine.Items[0];
            var m2 = (NumberMarkerAnnotation)engine.Items[1];
            Assert(m1.Number == 1 && m2.Number == 2, $"markers should be numbered 1 then 2, got {m1.Number},{m2.Number}");
            Assert(Math.Abs(m1.X - 420) < 1.5 && Math.Abs(m1.Y - 300) < 1.5 && Math.Abs(m2.X - 520) < 1.5 && Math.Abs(m2.Y - 300) < 1.5, $"marker positions mismatch: m1=({m1.X},{m1.Y}), m2=({m2.X},{m2.Y})");
            Assert(m1.Radius == 14.0, $"marker radius should use current size level 14, got {m1.Radius}");
            Assert(engine.GetNextMarkerNumber() == 3, $"after #1,#2 next marker should be 3, got {engine.GetNextMarkerNumber()}");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            Assert(engine.Items.Count == 1 && ((NumberMarkerAnnotation)engine.Items[0]).Number == 1, $"Ctrl+Z should undo #2 leaving only #1, count={engine.Items.Count}");
            Assert(engine.GetNextMarkerNumber() == 2, $"after undo next marker should be 2, got {engine.GetNextMarkerNumber()}");
            CanvasClick(overlay, 620, 320);
            Pump(120);
            Assert(engine.Items.Count == 2, $"click after undo should append a marker, count={engine.Items.Count}");
            var m2b = (NumberMarkerAnnotation)engine.Items[1];
            Assert(m2b.Number == 2 && Math.Abs(m2b.X - 620) < 1.5 && Math.Abs(m2b.Y - 320) < 1.5, $"new marker after undo must be #2 at (620,320), got #{m2b.Number} at ({m2b.X},{m2b.Y})");
            Console.WriteLine($"  [INFO] NumberMarker: #1@({m1.X},{m1.Y}), #2@({m2.X},{m2.Y}); Ctrl+Z -> count=1; new marker #2@({m2b.X},{m2b.Y}) color=#{m2b.StrokeColor.R:X2}{m2b.StrokeColor.G:X2}{m2b.StrokeColor.B:X2}");

            // 4) 荧光笔 (8) + Shift：斜向拖动提交严格 2 点 45° 吸附 HighlighterAnnotation (Opacity=0.42)
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D8);
            Pump(100);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Highlighter", "key 8 should activate Highlighter tool");
            CaptureOverlayWindow.TestModifiersResolver = () => ModifierKeys.Shift;
            CanvasDrag(overlay, 300, 360, 420, 470, steps: 10);
            Pump(140);
            CaptureOverlayWindow.TestModifiersResolver = null;
            Assert(engine.Items.Count == 3 && engine.Items[2] is HighlighterAnnotation, $"Shift drag should commit a HighlighterAnnotation, count={engine.Items.Count}, last={engine.Items[^1].Kind}");
            var hl = (HighlighterAnnotation)engine.Items[2];
            Assert(hl.Points.Count == 2, $"constrained highlighter must contain exactly 2 points, got {hl.Points.Count}");
            Point hp0 = hl.Points[0], hp1 = hl.Points[1];
            double hdx = hp1.X - hp0.X, hdy = hp1.Y - hp0.Y;
            double hLen = Math.Sqrt(hdx * hdx + hdy * hdy);
            double expectedLen = Math.Sqrt(120.0 * 120.0 + 110.0 * 110.0);
            Assert(Math.Abs(hp0.X - 300) < 0.05 && Math.Abs(hp0.Y - 360) < 0.05, $"highlighter start mismatch: ({hp0.X},{hp0.Y})");
            Assert(Math.Abs(hdx - hdy) < 1e-6 && hdx > 0 && hdy > 0, $"45° snapped diagonal must satisfy dx==dy>0, got dx={hdx}, dy={hdy}");
            Assert(Math.Abs(Math.Atan2(hdy, hdx) - Math.PI / 4.0) < 1e-6, $"highlighter angle must be 45°, got {Math.Atan2(hdy, hdx) * 180 / Math.PI:F4}°");
            Assert(Math.Abs(hLen - expectedLen) < 0.02, $"highlighter length must be preserved {expectedLen:F4}, got {hLen:F4}");
            Assert(Math.Abs(hl.Opacity - 0.42) < 1e-12, $"highlighter opacity must be 0.42, got {hl.Opacity}");
            Assert(hl.StrokeThickness == 24.0, $"highlighter default stroke thickness should be 24, got {hl.StrokeThickness}");
            Console.WriteLine($"  [INFO] Highlighter+Shift: 2 points ({hp0.X:F2},{hp0.Y:F2})->({hp1.X:F2},{hp1.Y:F2}) angle=45.00° len={hLen:F3} (raw {expectedLen:F3}), opacity={hl.Opacity}, thickness={hl.StrokeThickness}");

            // 5) 矩形 + Shift：非正方形拖动提交严格正方形 ShapeAnnotation
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D1);
            Pump(100);
            CaptureOverlayWindow.TestModifiersResolver = () => ModifierKeys.Shift;
            CanvasDrag(overlay, 500, 360, 660, 440, steps: 8);
            Pump(140);
            CaptureOverlayWindow.TestModifiersResolver = null;
            Assert(engine.Items.Count == 4 && engine.Items[3] is ShapeAnnotation, $"Shift drag should commit a ShapeAnnotation, count={engine.Items.Count}, last={engine.Items[^1].Kind}");
            var sq = (ShapeAnnotation)engine.Items[3];
            double sqW = sq.EndX - sq.StartX, sqH = sq.EndY - sq.StartY;
            Assert(sq.ShapeKind == AnnotationToolKind.Rectangle, $"active shape should be Rectangle, got {sq.ShapeKind}");
            Assert(Math.Abs(sq.StartX - 500) < 0.05 && Math.Abs(sq.StartY - 360) < 0.05, $"square start mismatch: ({sq.StartX},{sq.StartY})");
            Assert(Math.Abs(sqW - 160) < 0.05 && Math.Abs(sqH - 160) < 0.05 && Math.Abs(Math.Abs(sqW) - Math.Abs(sqH)) < 1e-6, $"Shift rectangle must be strict square side 160, got w={sqW}, h={sqH}");
            Console.WriteLine($"  [INFO] Rectangle+Shift: ({sq.StartX:F2},{sq.StartY:F2})->({sq.EndX:F2},{sq.EndY:F2}) w={sqW:F2}, h={sqH:F2}, square={Math.Abs(Math.Abs(sqW) - Math.Abs(sqH)) < 1e-6}");

            // 6) 马赛克 (5) + 模糊度滑块=28：提交 BlockSize=28 且与笔刷半径解耦
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D5);
            Pump(120);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Mosaic", $"key 5 should activate Mosaic tool, got {GetField<object>(o, "_activeTool")}");
            Assert(overlay.OptionsCard.Visibility == Visibility.Visible && overlay.MosaicBlurSlider.Visibility == Visibility.Visible && overlay.MosaicBlurLabel.Visibility == Visibility.Visible, "mosaic options (blur label/slider) should be visible under Mosaic tool");
            Assert(Math.Abs(overlay.MosaicBlurSlider.Value - 12.0) < 1e-9, $"mosaic blur slider should start at 12, got {overlay.MosaicBlurSlider.Value}");
            overlay.MosaicBlurSlider.Value = 28;
            Pump(110);
            Assert(Math.Abs(overlay.MosaicBlurSlider.Value - 28.0) < 1e-9, $"mosaic blur slider should be 28 after set, got {overlay.MosaicBlurSlider.Value}");
            Assert(overlay.MosaicBlurValueText.Text == "28 px", $"mosaic blur value label should read '28 px', got '{overlay.MosaicBlurValueText.Text}'");
            double mosaicRadiusLevel = GetProp<double>(o, "CurrentMosaicRadius");
            CanvasDrag(overlay, 600, 600, 720, 630, steps: 8);
            Pump(130);
            Assert(engine.Items.Count == 5 && engine.Items[4] is MosaicAnnotation, $"mosaic drag should commit MosaicAnnotation, count={engine.Items.Count}, last={engine.Items[^1].Kind}");
            var mos1 = (MosaicAnnotation)engine.Items[4];
            Assert(mos1.BlockSize == 28, $"first mosaic should bake BlockSize=28, got {mos1.BlockSize}");
            Assert(mos1.Points.Count >= 2 && mos1.BrushRadius == mosaicRadiusLevel, $"mosaic points/radius mismatch: points={mos1.Points.Count}, radius={mos1.BrushRadius}, expected radius={mosaicRadiusLevel}");
            overlay.MosaicBlurSlider.Value = 14;
            Pump(100);
            CanvasDrag(overlay, 600, 700, 700, 720, steps: 8);
            Pump(130);
            Assert(engine.Items.Count == 6 && engine.Items[5] is MosaicAnnotation, "second mosaic drag should commit another MosaicAnnotation");
            var mos2 = (MosaicAnnotation)engine.Items[5];
            Assert(mos2.BlockSize == 14 && mos2.BrushRadius == mos1.BrushRadius, $"second mosaic should use BlockSize=14 while BrushRadius stays decoupled at {mos1.BrushRadius}, got BlockSize={mos2.BlockSize}, radius={mos2.BrushRadius}");
            Assert(overlay.MosaicBlurValueText.Text == "14 px", $"mosaic blur label should follow slider to 14 px, got '{overlay.MosaicBlurValueText.Text}'");
            Console.WriteLine($"  [INFO] Mosaic: slider 12 -> 28 -> BlockSize={mos1.BlockSize} (radius {mos1.BrushRadius}); slider -> 14 -> BlockSize={mos2.BlockSize} (radius {mos2.BrushRadius}) decoupled OK");

            // 7) 主题切换：ApplyTheme(false) -> 浅色卡片；恢复深色
            Color darkOverlaySurface = ThemePalette.Get(true).OverlaySurface;
            Color lightOverlaySurface = ThemePalette.Get(false).OverlaySurface;
            Assert(overlay.ToolbarCard.Background is SolidColorBrush darkToolbar && darkToolbar.Color == darkOverlaySurface, $"dark ToolbarCard background should be {darkOverlaySurface}, got {(overlay.ToolbarCard.Background as SolidColorBrush)?.Color}");
            overlay.ApplyTheme(false);
            Pump(150);
            Assert(!overlay.IsDarkThemeActive, "ApplyTheme(false) must set IsDarkThemeActive=false");
            Assert(overlay.ToolbarCard.Background is SolidColorBrush lightToolbar && lightToolbar.Color == lightOverlaySurface, $"light ToolbarCard background should become {lightOverlaySurface}, got {(overlay.ToolbarCard.Background as SolidColorBrush)?.Color}");
            Assert(overlay.OptionsCard.Background is SolidColorBrush lightOptions && lightOptions.Color == lightOverlaySurface, $"light OptionsCard background should become {lightOverlaySurface}, got {(overlay.OptionsCard.Background as SolidColorBrush)?.Color}");
            Assert(overlay.Resources["CardBackgroundBrush"] is SolidColorBrush lightRes && lightRes.Color == lightOverlaySurface, "CardBackgroundBrush resource should update to light OverlaySurface color");
            Assert(engine.Items.Count == 6, "theme switch must not drop annotations");
            overlay.ApplyTheme(true);
            Pump(130);
            Assert(overlay.IsDarkThemeActive && overlay.ToolbarCard.Background is SolidColorBrush darkRestored && darkRestored.Color == darkOverlaySurface, "ApplyTheme(true) should restore dark card background");
            Console.WriteLine($"  [INFO] theme: ToolbarCard/OptionsCard {darkOverlaySurface} -> ApplyTheme(false) {lightOverlaySurface} -> restored {darkOverlaySurface}, annotations preserved");

            // 8) 工具栏显隐：H 键与 ToggleToolbarVisibility() 切换 IsToolbarHidden 并隐藏/恢复 ToolbarCard & OptionsCard
            Assert(!overlay.IsToolbarHidden && overlay.ToolbarCard.Visibility == Visibility.Visible && overlay.OptionsCard.Visibility == Visibility.Visible, "toolbar and options should be visible before toggling");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.H);
            Pump(100);
            Assert(overlay.IsToolbarHidden && overlay.ToolbarCard.Visibility == Visibility.Collapsed && overlay.OptionsCard.Visibility == Visibility.Collapsed, $"H key must hide toolbar+options: hidden={overlay.IsToolbarHidden}, toolbar={overlay.ToolbarCard.Visibility}, options={overlay.OptionsCard.Visibility}");
            WpfKey(overlay, Key.H);
            Pump(100);
            Assert(!overlay.IsToolbarHidden && overlay.ToolbarCard.Visibility == Visibility.Visible && overlay.OptionsCard.Visibility == Visibility.Visible, $"second H key must restore toolbar+options: hidden={overlay.IsToolbarHidden}, toolbar={overlay.ToolbarCard.Visibility}, options={overlay.OptionsCard.Visibility}");
            overlay.ToggleToolbarVisibility();
            Pump(100);
            Assert(overlay.IsToolbarHidden && overlay.ToolbarCard.Visibility == Visibility.Collapsed && overlay.OptionsCard.Visibility == Visibility.Collapsed, "ToggleToolbarVisibility() must hide toolbar+options");
            overlay.ToggleToolbarVisibility();
            Pump(100);
            Assert(!overlay.IsToolbarHidden && overlay.ToolbarCard.Visibility == Visibility.Visible && overlay.OptionsCard.Visibility == Visibility.Visible, "ToggleToolbarVisibility() again must show toolbar+options");
            Console.WriteLine("  [INFO] toolbar visibility: H + ToggleToolbarVisibility toggle IsToolbarHidden and collapse/restore ToolbarCard & OptionsCard");

            // 9) 选区右键菜单：全部 8 工具 + 撤销/重做 + 钉在桌面/保存/完成 + 隐藏/显示工具栏等
            WpfContextMenu? menu = RightClickSelection(overlay, 800, 500);
            Assert(menu is not null && menu.IsOpen, "right-click inside selection must open SelectionContextMenu");
            Assert(ReferenceEquals(overlay.RootGrid.ContextMenu, menu), "RootGrid.ContextMenu should reference the open selection menu");
            var menuLabels = new List<string>();
            var byLabel = new Dictionary<string, WpfMenuItem>();
            int separatorCount = 0;
            foreach (object item in menu!.Items)
            {
                if (item is WpfSeparator) { separatorCount++; continue; }
                if (item is WpfMenuItem mi && mi.Header is string label)
                {
                    menuLabels.Add(label);
                    byLabel[label] = mi;
                }
            }
            string[] expectedMenu = { "矩形", "椭圆", "箭头", "画笔", "马赛克", "文字", "序号笔", "荧光笔", "撤销", "重做", "识别文字", "滚动长截图", "钉在桌面", "保存", "完成", "隐藏工具栏", "重新选择区域", "退出截图" };
            foreach (string label in expectedMenu)
                Assert(byLabel.ContainsKey(label), $"context menu missing item '{label}'; actual=[{string.Join(", ", menuLabels)}]");
            Assert(menuLabels.Count == 18 && separatorCount == 2, $"context menu should have 18 action items + 2 separators, got {menuLabels.Count}+{separatorCount}: [{string.Join(", ", menuLabels)}]");
            Assert(byLabel.ContainsKey("识别文字") && byLabel.ContainsKey("滚动长截图"), $"P1 context menu must explicitly expose 识别文字 and 滚动长截图, got [{string.Join(", ", menuLabels)}]");
            Assert(!byLabel.ContainsKey("显示工具栏"), "toolbar is visible, menu should offer 隐藏工具栏 only");
            Assert(byLabel["撤销"].IsEnabled && !byLabel["重做"].IsEnabled, $"undo should be enabled and redo disabled after fresh commit: undo={byLabel["撤销"].IsEnabled}, redo={byLabel["重做"].IsEnabled}");
            foreach (string label in new[] { "钉在桌面", "保存", "完成", "隐藏工具栏", "重新选择区域", "退出截图" })
                Assert(byLabel[label].IsEnabled, $"menu item '{label}' should be enabled");
            CloseContextMenuSafely(overlay);
            Assert(overlay.SelectionContextMenu is null && overlay.RootGrid.ContextMenu is null, "closing context menu must clear SelectionContextMenu and RootGrid.ContextMenu");

            // 隐藏工具栏后菜单应切换为「显示工具栏」，随后恢复
            overlay.ToggleToolbarVisibility();
            Pump(100);
            WpfContextMenu? menu2 = RightClickSelection(overlay, 800, 500);
            Assert(menu2 is not null && menu2.IsOpen, "right-click must still open menu while toolbar hidden");
            var labels2 = menu2!.Items.OfType<WpfMenuItem>().Select(mi => mi.Header as string).Where(s => s is not null).ToList();
            Assert(labels2.Contains("显示工具栏") && !labels2.Contains("隐藏工具栏"), $"hidden toolbar menu should offer 显示工具栏, got [{string.Join(", ", labels2)}]");
            CloseContextMenuSafely(overlay);
            overlay.ToggleToolbarVisibility();
            Pump(100);
            Assert(!overlay.IsToolbarHidden && overlay.ToolbarCard.Visibility == Visibility.Visible, "toolbar should be restored visible after hidden-menu verification");
            Console.WriteLine($"  [INFO] context menu: {menuLabels.Count} action items + {separatorCount} separators verified; hidden-mode label switches to 显示工具栏; closed cleanly");

            // 10) 选区空白双击完成：窗口完成并产出非空 Result.FinalImage（烘焙全部 P0 标注）
            Assert(CanCommitForTest(overlay), "overlay should be able to commit final output before double-click");
            byte[] rawCrop = ReadBgra(new ScreenCaptureService().CropImagePixels(desktop, sel));
            CanvasClick(overlay, 900, 800, clickCount: 2);
            Pump(320);
            Assert(overlay.Result.Action == CaptureResultAction.Copied, $"double-click blank area must finish copy, got action={overlay.Result.Action}");
            BitmapSource? finalImage = overlay.Result.FinalImage;
            Assert(finalImage is not null && finalImage.PixelWidth == sel.Width && finalImage.PixelHeight == sel.Height, $"Result.FinalImage should be non-null {sel.Width}x{sel.Height}, got {finalImage?.PixelWidth}x{finalImage?.PixelHeight}");
            byte[] finalPx = ReadBgra(finalImage!);
            int bakedDiff = CountRegionalDiff(finalPx, rawCrop, sel.Width, sel.Height, 0, 0, sel.Width, sel.Height);
            Assert(bakedDiff > 1000, $"FinalImage must contain baked P0 annotations vs raw crop, diff={bakedDiff}px");
            Assert(!overlay.IsVisible, "double-click finish must close the overlay window");
            Console.WriteLine($"  [INFO] double-click blank finish: Action={overlay.Result.Action}, FinalImage={finalImage!.PixelWidth}x{finalImage.PixelHeight}, bakedDiff={bakedDiff}px vs raw crop, closed={!overlay.IsVisible}");
            overlay = null;

            // 11) ThemeMode=Light 新窗口初始浅色
            var lightSettings = new AppSettings { ThemeMode = AppThemeMode.Light };
            lightOverlay = ShowOverlay(desktop, lightSettings, export);
            Assert(!lightOverlay.IsDarkThemeActive, "ThemeMode=Light must open new overlay with IsDarkThemeActive=false");
            Assert(lightOverlay.ToolbarCard.Background is SolidColorBrush lightInit && lightInit.Color == ThemePalette.Get(false).OverlaySurface, $"ThemeMode=Light new overlay ToolbarCard should start {ThemePalette.Get(false).OverlaySurface}, got {(lightOverlay.ToolbarCard.Background as SolidColorBrush)?.Color}");
            Assert(lightOverlay.CompleteButton is not null && CompleteButtonText(lightOverlay).Contains("完成"), "ThemeMode=Light overlay should still expose 完成 button");
            Console.WriteLine($"  [INFO] ThemeMode=Light initial overlay: dark={lightOverlay.IsDarkThemeActive}, toolbarBg={(lightOverlay.ToolbarCard.Background as SolidColorBrush)?.Color}");
            CloseOverlaySafe(lightOverlay);
            lightOverlay = null;

            // 12) PinEditMode 新窗口：完成按钮显示「✓ 更新」
            const int PW = 360, PH = 240;
            byte[] pinBasePx = new byte[PW * PH * 4];
            for (int y = 0; y < PH; y++)
                for (int x = 0; x < PW; x++)
                {
                    int i = (y * PW + x) * 4;
                    pinBasePx[i] = (byte)(60 + (x / 9) % 40);
                    pinBasePx[i + 1] = (byte)(50 + (y / 7) % 40);
                    pinBasePx[i + 2] = (byte)(55 + ((x + y) / 13) % 30);
                    pinBasePx[i + 3] = 255;
                }
            BitmapSource cleanBase = BitmapSource.Create(PW, PH, 96, 96, PixelFormats.Bgra32, null, pinBasePx, PW * 4);
            cleanBase.Freeze();
            var pinBounds = new PhysicalRect(60, 60, PW, PH);
            var virtualBounds = new PhysicalRect(0, 0, 1280, 800);
            var monitors = new[] { new MonitorInfo("PIN_EDIT_P0", virtualBounds, 1.0, 1.0, true) };
            CapturedDesktop editDesktop = AnnotationRenderer.CreateSyntheticPinEditDesktop(cleanBase, virtualBounds, pinBounds, monitors);
            pinEditOverlay = CaptureOverlayWindow.CreateForPinEdit(editDesktop, pinBounds, cleanBase, Array.Empty<AnnotationItem>(), new ScreenCaptureService(), new WindowDetectorService(), export, settings);
            ShowAndPump(pinEditOverlay);
            string pinEditComplete = CompleteButtonText(pinEditOverlay);
            Assert(pinEditComplete.Contains("更新") && pinEditComplete.Contains("✓"), $"PinEditMode CompleteButton must display '✓ 更新', got '{pinEditComplete}'");
            Assert(!pinEditComplete.Contains("完成"), $"PinEditMode CompleteButton must not display '完成', got '{pinEditComplete}'");
            Assert(GetField<PhysicalRect?>(pinEditOverlay, "_pinEditBounds") == pinBounds, "PinEdit overlay must carry _pinEditBounds==pinBounds");
            Assert(GetField<object>(pinEditOverlay, "_state").ToString() == "Selected", "PinEdit overlay should start Selected");
            Console.WriteLine($"  [INFO] PinEditMode overlay: complete='{pinEditComplete}', pinEditBounds={GetField<PhysicalRect?>(pinEditOverlay, "_pinEditBounds")}");
            CloseOverlaySafe(pinEditOverlay);
            pinEditOverlay = null;
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            try { CaptureOverlayWindow.TestMousePositionResolver = null; CaptureOverlayWindow.TestModifiersResolver = null; } catch { }
            CloseOverlaySafe(overlay);
            CloseOverlaySafe(lightOverlay);
            CloseOverlaySafe(pinEditOverlay);
            try { Pump(160); } catch { }
            Assert(CaptureOverlayWindow.TestMousePositionResolver is null && CaptureOverlayWindow.TestModifiersResolver is null, "static test hooks must be reset to null");
        }
    }

    private static bool CanCommitForTest(CaptureOverlayWindow overlay)
    {
        string st = GetField<object>(overlay, "_state").ToString() ?? "";
        string gesture = GetField<object>(overlay, "_gesture").ToString() ?? "";
        return GetField<bool>(overlay, "_hasSelection") && (st == "Selected" || st == "Drawing") && gesture == "None";
    }

    // ───────────────────────── STA 集成测试 7：PinWindow 悬停浮条 / 主题 / 点击分发 / 零泄漏 ─────────────────────────

    /// <summary>测试专用 PinWindow 子类：直接调用产品真实的 OnMouseMove/OnMouseDown/OnMouseUp 处理器注入鼠标事件（与 DirectPinWindow.InjectKey 同一测试接缝，避免依赖物理光标位置与窗口前台状态）。</summary>
    private sealed class MouseTestPinWindow : PinWindow
    {
        public MouseTestPinWindow(
            BitmapSource image,
            PhysicalRect? initialVirtualPhysicalBounds,
            IImageExportService exportService,
            AppSettings settings,
            Action<PinWindow>? onEditRequested = null)
            : base(image, initialVirtualPhysicalBounds, exportService, settings, null, null, null, onEditRequested)
        {
        }

        public void SimulateMouseMove(int x, int y)
            => OnMouseMove(new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.None, 0, x, y, 0));

        public void SimulateMouseDown(int x, int y)
            => OnMouseDown(new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, x, y, 0));

        public void SimulateMouseUp(int x, int y)
            => OnMouseUp(new System.Windows.Forms.MouseEventArgs(System.Windows.Forms.MouseButtons.Left, 1, x, y, 0));
    }

    private static void TestPinWindowP0HoverBarAndThemeSta()
    {
        using var clipboardScope = new ClipboardScope();
        string tempDir = Path.Combine(Path.GetTempPath(), "ZZsnap_PinP0_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settings = new AppSettings { DefaultSaveDirectory = tempDir, DefaultSaveFormat = SaveImageFormat.Png };
        const int W = 320, H = 220;
        var bounds = new PhysicalRect(420, 260, W, H);
        MouseTestPinWindow? pin = null;
        MouseTestPinWindow? smallPin = null;
        try
        {
            var baseImg = CreateSolidBitmap(W, H, 70, 84, 98);
            byte[] basePx = ReadBgra(baseImg);
            Assert(PinHoverToolbarLayout.TryCompute(W, H, out PinHoverToolbarGeometry layout), "320x220 must support hover toolbar");
            int editRequestedCount = 0;
            PinWindow? editRequestedArg = null;
            pin = new MouseTestPinWindow(baseImg, bounds, new ImageExportService(), settings, w => { editRequestedCount++; editRequestedArg = w; });
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible, 5000, "PinWindow visible");
            PumpUntil(() => pin.RenderedFrameCount > 0, 5000, "PinWindow first frame");
            Pump(350);
            IntPtr hwnd = pin.Handle;
            _inputHwnd = hwnd;
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "TestPinWindowP0HoverBarAndThemeSta");
            Assert(pin.IsDirect2DActive, $"PinWindow should use Direct2D, backend='{pin.RendererBackend}', lastError='{pin.RendererLastError}'");
            Assert(pin.Controls.Count == 0, $"PinWindow must have zero child controls, got {pin.Controls.Count}");
            Assert(Math.Abs(pin.HoverBarAlpha) < 1e-7f, $"initial HoverBarAlpha must be 0, got {pin.HoverBarAlpha}");
            Assert(pin.WindowPixelWidth == W && pin.WindowPixelHeight == H, $"initial pin size mismatch: {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Console.WriteLine($"  [DIAG] PinWindow hwnd=0x{hwnd.ToInt64():X} backend='{pin.RendererBackend}' D2D={pin.IsDirect2DActive} frames={pin.RenderedFrameCount} bounds={pin.CurrentVirtualPhysicalBounds} comRefs={pin.LiveComRefCount} vsyncThreads={PinWindow.LiveVsyncThreadCount}");

            int barX = (int)Math.Floor(layout.X), barY = (int)Math.Floor(layout.Y);
            int barW = (int)Math.Ceiling(layout.Right) - barX, barH = (int)Math.Ceiling(layout.Bottom) - barY;
            int shadowX = Math.Max(0, barX - 8), shadowY = Math.Max(0, barY - 8);
            int shadowW = Math.Min(W - shadowX, barW + 16), shadowH = Math.Min(H - shadowY, barH + 16);

            // 1) 未悬停 0-diff：除产品固有 1px 半透明白 Rim 边框外，抓屏与无损底图逐像素一致；悬停浮条区域 0 叠加像素；强制 alpha=0 重绘仍 0-diff
            byte[] baseline = CaptureScreenRegion(bounds.X, bounds.Y, W, H);
            int expectedRimPixels = 2 * W + 2 * (H - 2);
            int baselineInteriorVsImage = CountRegionalDiff(baseline, basePx, W, H, 1, 1, W - 2, H - 2);
            int baselineFullVsImage = CountRegionalDiff(baseline, basePx, W, H, 0, 0, W, H);
            int baselineBarVsBase = CountRegionalDiff(baseline, basePx, W, H, barX, barY, barW, barH);
            Console.WriteLine($"  [INFO] no-hover: interior screen vs image diff={baselineInteriorVsImage}/{((W - 2) * (H - 2))}px; full diff={baselineFullVsImage}px (1px Rim expected={expectedRimPixels}px); hover-bar capsule region diff vs base={baselineBarVsBase}/{barW * barH}px; HoverBarAlpha={pin.HoverBarAlpha}");
            Assert(baselineInteriorVsImage == 0, $"unhovered PinWindow interior screen capture must match lossless image 0-diff, got {baselineInteriorVsImage} differing pixels");
            Assert(baselineFullVsImage == expectedRimPixels, $"unhovered PinWindow full-window diff should equal only the 1px Rim ({expectedRimPixels}px), got {baselineFullVsImage}px");
            Assert(baselineBarVsBase == 0, $"unhovered hover-bar capsule region must have 0 overlay pixels, got {baselineBarVsBase} differing pixels");
            pin.SetHoverStateForTest(0f, -1);
            Pump(160);
            byte[] zeroAgain = CaptureScreenRegion(bounds.X, bounds.Y, W, H);
            Assert(CountRegionalDiff(baseline, zeroAgain, W, H, 0, 0, W, H) == 0, "alpha=0 forced redraw must produce 0-diff screen capture");

            // 2) 悬停浮条渲染：alpha=1 底部居中胶囊真实出现
            pin.SetHoverStateForTest(1.0f, hoveredIndex: 0);
            Pump(220);
            byte[] hoverDark = CaptureScreenRegion(bounds.X, bounds.Y, W, H);
            int darkBarDiff = CountRegionalDiff(baseline, hoverDark, W, H, shadowX, shadowY, shadowW, shadowH);
            var barSampleDark = PixelAt(hoverDark, W, barX + 63, barY + 16);
            var baseSample = PixelAt(baseline, W, barX + 63, barY + 16);
            Assert(Math.Abs(pin.HoverBarAlpha - 1f) < 1e-6f && pin.HoveredButtonIndex == 0, $"hover state mismatch: alpha={pin.HoverBarAlpha}, hovered={pin.HoveredButtonIndex}");
            Assert(darkBarDiff > 500, $"hover bar alpha=1 must paint real pixels in bottom-center region, diff={darkBarDiff}");
            Assert(MaxRgbDiff(barSampleDark, baseSample) > 20, $"capsule interior at ({barX + 63},{barY + 16}) must differ from plain base: dark={barSampleDark}, base={baseSample}");
            Console.WriteLine($"  [INFO] hover render: HoverBarAlpha={pin.HoverBarAlpha}, hovered={pin.HoveredButtonIndex}, bar-region diff={darkBarDiff}px, capsule={barSampleDark} vs base={baseSample}");

            // 3) 主题刷新：RefreshTheme(false) -> IsDarkTheme=false 且明暗胶囊真实变化
            Assert(pin.IsDarkTheme, "default pin theme should be dark");
            pin.RefreshTheme(false);
            Pump(220);
            Assert(!pin.IsDarkTheme, "RefreshTheme(false) must set IsDarkTheme=false");
            Assert(pin.IsDirect2DActive, "theme switch must keep Direct2D active");
            byte[] hoverLight = CaptureScreenRegion(bounds.X, bounds.Y, W, H);
            int lightVsDark = CountRegionalDiff(hoverDark, hoverLight, W, H, shadowX, shadowY, shadowW, shadowH);
            var barSampleLight = PixelAt(hoverLight, W, barX + 63, barY + 16);
            int themeDelta = MaxRgbDiff(barSampleDark, barSampleLight);
            Assert(lightVsDark > 300, $"theme switch must visibly change hover bar pixels, diff={lightVsDark}");
            Assert(themeDelta > 30, $"capsule color must change between dark and light theme, delta={themeDelta}, dark={barSampleDark}, light={barSampleLight}");
            pin.RefreshTheme(true);
            Pump(180);
            byte[] hoverDark2 = CaptureScreenRegion(bounds.X, bounds.Y, W, H);
            int backDelta = CountRegionalDiff(hoverDark, hoverDark2, W, H, 0, 0, W, H);
            Assert(backDelta <= 4, $"switching back to dark theme should restore dark hover render, delta={backDelta}px");
            Console.WriteLine($"  [INFO] theme: dark capsule={barSampleDark}, light capsule={barSampleLight}, delta={themeDelta}, region diff={lightVsDark}px, backDelta={backDelta}px");

            // 4) 真实鼠标消息：悬停淡入 -> 按下/松开 1=Copy；位置不漂移
            pin.SetHoverStateForTest(0f, -1);
            Pump(120);
            byte[] resetScreen = CaptureScreenRegion(bounds.X, bounds.Y, W, H);
            Assert(CountRegionalDiff(baseline, resetScreen, W, H, 0, 0, W, H) == 0, "after resetting hover alpha=0 screen must return to 0-diff baseline");
            int copyX = (int)Math.Floor(layout.GetButtonCenterX(PinHoverToolbarLayout.CopyButtonIndex));
            int copyY = (int)Math.Floor(layout.GetButtonCenterY(PinHoverToolbarLayout.CopyButtonIndex));
            pin.SimulateMouseMove(copyX, copyY);
            Pump(60);
            Console.WriteLine($"  [DIAG] simulated mouse move over Copy: hovered={pin.HoveredButtonIndex}, alpha={pin.HoverBarAlpha:F3}");
            PumpUntil(() => pin.HoveredButtonIndex == PinHoverToolbarLayout.CopyButtonIndex && pin.HoverBarAlpha > 0.9f, 2500, "mouse move fades in hover bar on Copy");
            byte[] hoverReal = CaptureScreenRegion(bounds.X, bounds.Y, W, H);
            int realBarDiff = CountRegionalDiff(baseline, hoverReal, W, H, shadowX, shadowY, shadowW, shadowH);
            Assert(realBarDiff > 300, $"real mouse hover must paint bar, diff={realBarDiff}");
            PhysicalRect boundsBeforeCopy = pin.CurrentVirtualPhysicalBounds;
            Assert(GetWindowRect(hwnd, out NATIVE_RECT rectBeforeCopy), "GetWindowRect failed before copy");
            pin.SimulateMouseDown(copyX, copyY);
            Pump(50);
            pin.SimulateMouseUp(copyX, copyY);
            Pump(350);
            Assert(GetWindowRect(hwnd, out NATIVE_RECT rectAfterCopy), "GetWindowRect failed after copy");
            Assert(rectAfterCopy.Left == rectBeforeCopy.Left && rectAfterCopy.Top == rectBeforeCopy.Top && rectAfterCopy.Right == rectBeforeCopy.Right && rectAfterCopy.Bottom == rectBeforeCopy.Bottom && pin.CurrentVirtualPhysicalBounds == boundsBeforeCopy, $"clicking Copy must not move window: {boundsBeforeCopy} -> {pin.CurrentVirtualPhysicalBounds}");
            bool clipHasImage = System.Windows.Clipboard.ContainsImage();
            BitmapSource? clipImage = clipHasImage ? System.Windows.Clipboard.GetImage() : null;
            Assert(clipImage is not null && clipImage.PixelWidth == W && clipImage.PixelHeight == H, $"Copy button click should put {W}x{H} image on clipboard, hasImage={clipHasImage}, clip={clipImage?.PixelWidth}x{clipImage?.PixelHeight}");
            byte[] clipPx = ReadBgra(clipImage!);
            int clipVsBase = CountRegionalDiff(clipPx, basePx, W, H, 0, 0, W, H);
            Console.WriteLine($"  [INFO] real mouse hover fade-in OK (alpha={pin.HoverBarAlpha:F2}, diff={realBarDiff}px); Copy click OK: clipboard {clipImage!.PixelWidth}x{clipImage.PixelHeight}, pixel diff vs base={clipVsBase}, bounds stable {pin.CurrentVirtualPhysicalBounds}");
            Assert(clipVsBase == 0, $"clipboard image pixels should equal pin image 0-diff, got {clipVsBase}");

            // 5) 按钮 0=Edit 触发 onEditRequested，不移动窗口
            int editX = (int)Math.Floor(layout.GetButtonCenterX(PinHoverToolbarLayout.EditButtonIndex));
            int editY = (int)Math.Floor(layout.GetButtonCenterY(PinHoverToolbarLayout.EditButtonIndex));
            pin.SimulateMouseMove(editX, editY);
            PumpUntil(() => pin.HoveredButtonIndex == PinHoverToolbarLayout.EditButtonIndex, 2000, "hover Edit button");
            PhysicalRect beforeEdit = pin.CurrentVirtualPhysicalBounds;
            pin.SimulateMouseDown(editX, editY);
            Pump(50);
            Assert(pin.HoveredButtonIndex == 0, "pressed Edit button should remain hovered");
            pin.SimulateMouseUp(editX, editY);
            Pump(220);
            Assert(editRequestedCount == 1 && ReferenceEquals(editRequestedArg, pin), $"Edit button must invoke onEditRequested exactly once: count={editRequestedCount}, argIsPin={ReferenceEquals(editRequestedArg, pin)}");
            Assert(pin.CurrentVirtualPhysicalBounds == beforeEdit, $"clicking Edit must not move window: {beforeEdit} -> {pin.CurrentVirtualPhysicalBounds}");
            Assert(pin.IsDirect2DActive && pin.IsHandleCreated, "Edit click must keep pin open");
            Console.WriteLine($"  [INFO] Edit button dispatch OK: onEditRequested count={editRequestedCount}, bounds stable {pin.CurrentVirtualPhysicalBounds}");

            // 6) 按钮 3=Close 关闭窗口；零 COM / VSync 泄漏
            int closeX = (int)Math.Floor(layout.GetButtonCenterX(PinHoverToolbarLayout.CloseButtonIndex));
            int closeY = (int)Math.Floor(layout.GetButtonCenterY(PinHoverToolbarLayout.CloseButtonIndex));
            pin.SimulateMouseMove(closeX, closeY);
            PumpUntil(() => pin.HoveredButtonIndex == PinHoverToolbarLayout.CloseButtonIndex, 2000, "hover Close button");
            pin.SimulateMouseDown(closeX, closeY);
            Pump(50);
            pin.SimulateMouseUp(closeX, closeY);
            PumpUntil(() => !pin.IsVisible, 3000, "PinWindow closed by Close button");
            PumpUntil(() => pin.LiveComRefCount == 0 && PinWindow.LiveVsyncThreadCount == 0, 6000, "PinWindow zero COM/VSync after Close button");
            Assert(pin.LiveComRefCount == 0, $"pin.LiveComRefCount must be 0 after close, got {pin.LiveComRefCount}");
            Assert(PinWindow.LiveVsyncThreadCount == 0, $"PinWindow.LiveVsyncThreadCount must be 0 after close, got {PinWindow.LiveVsyncThreadCount}");
            Console.WriteLine($"  [INFO] Close button dispatch OK: pin hidden; LiveComRefCount={pin.LiveComRefCount}, LiveVsyncThreadCount={PinWindow.LiveVsyncThreadCount}");

            // 7) 小窗口保护：< 132x44 不显示、不命中
            const int SW = 120, SH = 40;
            var smallBounds = new PhysicalRect(820, 260, SW, SH);
            smallPin = new MouseTestPinWindow(CreateSolidBitmap(SW, SH, 90, 100, 110), smallBounds, new ImageExportService(), settings);
            smallPin.Show();
            PumpUntil(() => smallPin.IsHandleCreated && smallPin.IsVisible && smallPin.RenderedFrameCount > 0, 5000, "small PinWindow visible");
            Pump(300);
            EnsureDirect2DOrSkip(smallPin.IsDirect2DActive, smallPin.IsGdiFallbackActive, "TestPinWindowP0HoverBarAndThemeSta small pin");
            Assert(smallPin.IsDirect2DActive && smallPin.Controls.Count == 0, $"small pin should render Direct2D with no child controls: D2D={smallPin.IsDirect2DActive}, backend='{smallPin.RendererBackend}', controls={smallPin.Controls.Count}");
            Assert(!PinHoverToolbarLayout.TryCompute(SW, SH, out _), $"{SW}x{SH} must not lay out hover bar");
            Assert(PinHoverToolbarLayout.HitTest(SW, SH, SW / 2, SH - 8) == -1, "undersized HitTest must return -1");
            byte[] smallBase = ReadBgra(smallPin.CurrentImage);
            byte[] smallBefore = CaptureScreenRegion(smallBounds.X, smallBounds.Y, SW, SH);
            int smallExpectedRim = 2 * SW + 2 * (SH - 2);
            int smallBeforeInteriorDiff = CountRegionalDiff(smallBefore, smallBase, SW, SH, 1, 1, SW - 2, SH - 2);
            int smallBeforeDiff = CountRegionalDiff(smallBefore, smallBase, SW, SH, 0, 0, SW, SH);
            smallPin.SimulateMouseMove(SW / 2, SH - 8);
            smallPin.SimulateMouseMove(SW / 2 + 3, SH - 8);
            Pump(300);
            Assert(smallPin.HoveredButtonIndex == -1, $"small pin hover must not hit any button, got {smallPin.HoveredButtonIndex}");
            Assert(smallPin.HoverBarAlpha == 0f, $"small pin hover must not fade in bar, got alpha={smallPin.HoverBarAlpha}");
            byte[] smallAfter = CaptureScreenRegion(smallBounds.X, smallBounds.Y, SW, SH);
            int smallDelta = CountRegionalDiff(smallBefore, smallAfter, SW, SH, 0, 0, SW, SH);
            Assert(smallBeforeInteriorDiff == 0, $"small pin baseline interior screen vs image must be 0-diff, got {smallBeforeInteriorDiff}");
            Assert(smallBeforeDiff == smallExpectedRim, $"small pin full-window diff should equal only the 1px Rim ({smallExpectedRim}px), got {smallBeforeDiff}px");
            Assert(smallDelta == 0, $"small pin must show no hover bar pixels, screen delta={smallDelta}");
            smallPin.Close();
            smallPin.Dispose();
            PumpUntil(() => smallPin.LiveComRefCount == 0 && PinWindow.LiveVsyncThreadCount == 0, 5000, "small PinWindow zero COM/VSync after close");
            Assert(smallPin.LiveComRefCount == 0 && PinWindow.LiveVsyncThreadCount == 0, $"small pin leak check failed: comRefs={smallPin.LiveComRefCount}, vsyncThreads={PinWindow.LiveVsyncThreadCount}");
            Console.WriteLine($"  [INFO] small pin {SW}x{SH}: layout=false, HitTest=-1, HoveredButtonIndex={smallPin.HoveredButtonIndex}, alpha={smallPin.HoverBarAlpha}, screen delta={smallDelta}px; leak-free close OK (comRefs={smallPin.LiveComRefCount}, vsyncThreads={PinWindow.LiveVsyncThreadCount})");
            smallPin = null;
        }
        finally
        {
            try { smallPin?.Dispose(); } catch { }
            try { pin?.Dispose(); } catch { }
            try { Pump(200); } catch { }
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
        }
    }

    // ───────────────────────── STA 集成测试 8：SettingsWindow ThemeMode 持久化 ─────────────────────────

    private static void TestSettingsWindowThemeModeSta()
    {
        SettingsWindow? win = null;
        SettingsWindow? cancelWin = null;
        try
        {
            var settings = new AppSettings { ThemeMode = AppThemeMode.Light };
            win = new SettingsWindow(settings);
            win.Show();
            PumpUntil(() => win.IsLoaded && win.IsVisible, 5000, "SettingsWindow visible");
            Pump(250);
            // 深/浅主题实时切换：WindowBackdropBrush / SurfacePrimaryBrush 与 IsDarkTheme 同步
            Assert(!win.IsDarkTheme, "SettingsWindow constructed with Light ThemeMode should start light");
            Assert(win.Resources["WindowBackdropBrush"] is SolidColorBrush initBackdrop && initBackdrop.Color == ThemePalette.Get(false).WindowBackdrop,
                $"SettingsWindow light WindowBackdropBrush should match ThemePalette.Get(false).WindowBackdrop, got {(win.Resources["WindowBackdropBrush"] as SolidColorBrush)?.Color}");
            Assert(win.Resources["SurfacePrimaryBrush"] is SolidColorBrush initSurface && initSurface.Color == ThemePalette.Get(false).SurfacePrimary,
                $"SettingsWindow light SurfacePrimaryBrush should match ThemePalette.Get(false).SurfacePrimary, got {(win.Resources["SurfacePrimaryBrush"] as SolidColorBrush)?.Color}");
            win.ApplyTheme(true);
            Pump(120);
            Assert(win.IsDarkTheme, "SettingsWindow ApplyTheme(true) must set IsDarkTheme=true");
            Assert(win.Resources["WindowBackdropBrush"] is SolidColorBrush darkBackdrop && darkBackdrop.Color == ThemePalette.Get(true).WindowBackdrop,
                $"SettingsWindow dark WindowBackdropBrush should match ThemePalette.Get(true).WindowBackdrop, got {(win.Resources["WindowBackdropBrush"] as SolidColorBrush)?.Color}");
            Assert(win.Resources["SurfacePrimaryBrush"] is SolidColorBrush darkSurface && darkSurface.Color == ThemePalette.Get(true).SurfacePrimary,
                $"SettingsWindow dark SurfacePrimaryBrush should match ThemePalette.Get(true).SurfacePrimary, got {(win.Resources["SurfacePrimaryBrush"] as SolidColorBrush)?.Color}");
            win.ApplyTheme(false);
            Pump(120);
            Assert(!win.IsDarkTheme, "SettingsWindow ApplyTheme(false) must set IsDarkTheme=false");
            Assert(win.Resources["WindowBackdropBrush"] is SolidColorBrush backBackdrop && backBackdrop.Color == ThemePalette.Get(false).WindowBackdrop,
                $"SettingsWindow light WindowBackdropBrush should restore ThemePalette.Get(false).WindowBackdrop, got {(win.Resources["WindowBackdropBrush"] as SolidColorBrush)?.Color}");
            Assert(win.Resources["SurfacePrimaryBrush"] is SolidColorBrush backSurface && backSurface.Color == ThemePalette.Get(false).SurfacePrimary,
                $"SettingsWindow light SurfacePrimaryBrush should restore ThemePalette.Get(false).SurfacePrimary, got {(win.Resources["SurfacePrimaryBrush"] as SolidColorBrush)?.Color}");
            Console.WriteLine("  [INFO] SettingsWindow theme: Light -> ApplyTheme(true) Dark -> ApplyTheme(false) Light; WindowBackdropBrush/SurfacePrimaryBrush/IsDarkTheme OK");
            Assert(win.ThemeModeComboBox is not null, "ThemeModeComboBox must exist");
            Assert(win.ThemeModeComboBox!.Items.Count == 3, $"ThemeModeComboBox should offer 3 modes (Dark/Light/System), got {win.ThemeModeComboBox.Items.Count}");
            Assert(win.ThemeModeComboBox.SelectedIndex == 1, $"Light ThemeMode should select index 1, got {win.ThemeModeComboBox.SelectedIndex}");
            Assert(win.UpdatedSettings is null, "UpdatedSettings must be null before saving");
            win.ThemeModeComboBox.SelectedIndex = 2; // System
            Pump(100);
            WpfButton saveButton = win.SaveButton;
            Assert(saveButton is not null && saveButton.IsEnabled && saveButton.IsVisible, "SaveButton must be available");
            ClickButtonViaAutomation(saveButton!);
            Pump(280);
            Assert(win.UpdatedSettings is not null, "clicking Save must populate UpdatedSettings");
            AppSettings updated = win.UpdatedSettings!;
            Assert(updated.ThemeMode == AppThemeMode.System, $"UpdatedSettings.ThemeMode must be System, got {updated.ThemeMode}");
            Assert(updated.CaptureHotkeyVirtualKey == settings.CaptureHotkeyVirtualKey && updated.PinHotkeyVirtualKey == settings.PinHotkeyVirtualKey, "saving with untouched hotkeys should preserve them");
            Console.WriteLine($"  [INFO] SettingsWindow: initial Light index=1; set System index=2 -> Saved ThemeMode={updated.ThemeMode}; windowVisible={win.IsVisible}");
            win = null;

            cancelWin = new SettingsWindow(new AppSettings { ThemeMode = AppThemeMode.System });
            cancelWin.Show();
            PumpUntil(() => cancelWin.IsLoaded && cancelWin.IsVisible, 5000, "SettingsWindow cancel visible");
            Pump(220);
            Assert(cancelWin.ThemeModeComboBox!.SelectedIndex == 2, $"System ThemeMode should select index 2, got {cancelWin.ThemeModeComboBox.SelectedIndex}");
            cancelWin.Close();
            Pump(180);
            Assert(cancelWin.UpdatedSettings is null, "closing without save must keep UpdatedSettings null");
            cancelWin = null;
        }
        finally
        {
            try { if (win is not null && win.IsVisible) win.Close(); } catch { }
            try { if (cancelWin is not null && cancelWin.IsVisible) cancelWin.Close(); } catch { }
            try { Pump(150); } catch { }
        }
    }
}
