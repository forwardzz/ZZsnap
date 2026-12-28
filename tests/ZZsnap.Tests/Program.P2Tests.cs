using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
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
using WpfButton = System.Windows.Controls.Button;
using WpfContextMenu = System.Windows.Controls.ContextMenu;
using WpfMenuItem = System.Windows.Controls.MenuItem;
using WpfSeparator = System.Windows.Controls.Separator;
using WpfEllipse = System.Windows.Shapes.Ellipse;
using WpfIconPath = System.Windows.Shapes.Path;

namespace ZZsnap.Tests;

internal static partial class Program
{
    [StructLayout(LayoutKind.Sequential)]
    private struct P2NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct P2MonitorInfo
    {
        public int cbSize;
        public NATIVE_RECT rcMonitor;
        public NATIVE_RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int P2GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr P2SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "MonitorFromPoint")]
    private static extern IntPtr P2MonitorFromPoint(P2NativePoint pt, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    private static extern bool P2GetMonitorInfo(IntPtr hMonitor, ref P2MonitorInfo lpmi);

    private static int P2CountPixels(byte[] bgra, int width, int x0, int y0, int x1, int y1, Func<int, int, int, int, bool> predicate)
    {
        int height = bgra.Length / Math.Max(1, width * 4);
        x0 = Math.Max(0, x0);
        y0 = Math.Max(0, y0);
        x1 = Math.Min(width - 1, x1);
        y1 = Math.Min(height - 1, y1);
        int count = 0;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                int i = (y * width + x) * 4;
                if (predicate(bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3])) count++;
            }
        }
        return count;
    }

    private static double P2DistancePointToSegment(Point p, Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 <= 1e-12) return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0.0, 1.0);
        double qx = a.X + t * dx;
        double qy = a.Y + t * dy;
        return Math.Sqrt((p.X - qx) * (p.X - qx) + (p.Y - qy) * (p.Y - qy));
    }

    private static double P2DistanceToPolygonBoundary(Point p, IReadOnlyList<Point> polygon)
    {
        double min = double.MaxValue;
        for (int i = 0; i < polygon.Count; i++)
        {
            double d = P2DistancePointToSegment(p, polygon[i], polygon[(i + 1) % polygon.Count]);
            if (d < min) min = d;
        }
        return min;
    }

    private static void P2AssertMenu18Plus2(WpfContextMenu menu, string context)
    {
        string[] expected =
        {
            "矩形", "椭圆", "箭头", "画笔", "马赛克", "文字", "序号笔", "荧光笔",
            "撤销", "重做", "识别文字", "滚动长截图", "钉在桌面", "保存", "完成",
            "隐藏工具栏", "重新选择区域", "退出截图"
        };
        List<string> labels = P1MenuLabels(menu);
        int separators = menu.Items.OfType<WpfSeparator>().Count();
        Assert(labels.Count == 18 && labels.SequenceEqual(expected),
            $"{context}: menu must keep 18 labels in order, got [{string.Join(", ", labels)}]");
        Assert(menu.Items.Count == 20 && separators == 2,
            $"{context}: menu must contain 18 labels + 2 separators, got items={menu.Items.Count}, labels={labels.Count}, separators={separators}");
    }

    // =====================================================================
    // 1) PolygonSelectionPolicy：RDP/面积/边界/点内/吸附/白底展平
    // =====================================================================
    private static void TestPolygonSelectionPolicyP2()
    {
        double eps = PolygonSelectionPolicy.DefaultFreeformSimplifyEpsilon;
        Point[] collinearPath =
        {
            new(0, 0), new(10, 0), new(20, 0), new(30, 0), new(40, 0),
            new(40, 10), new(40, 20), new(40, 30),
            new(30, 30), new(20, 30), new(10, 30), new(0, 30),
            new(0, 20), new(0, 10)
        };
        IReadOnlyList<Point> simplified = PolygonSelectionPolicy.SimplifyFreeformPoints(collinearPath, eps);
        Assert(simplified.Count == 5, $"RDP must drop collinear redundancy and keep corners/endpoints, expected 5 got {simplified.Count}: [{string.Join(", ", simplified)}]");
        Assert(simplified[0] == new Point(0, 0) && simplified[^1] == new Point(0, 10), "RDP must preserve first and last points exactly");
        Assert(simplified[1] == new Point(40, 0) && simplified[2] == new Point(40, 30) && simplified[3] == new Point(0, 30),
            $"RDP must preserve all three turning points, got [{string.Join(", ", simplified)}]");

        Point[] lShape = { new(0, 0), new(5, 0.05), new(10, 0), new(10, 5), new(10, 10), new(5, 10.05), new(0, 10) };
        var lSimplified = PolygonSelectionPolicy.SimplifyFreeformPoints(lShape, eps);
        Assert(lSimplified.Count == 4 && lSimplified[0] == new Point(0, 0) && lSimplified[1] == new Point(10, 0) && lSimplified[2] == new Point(10, 10) && lSimplified[3] == new Point(0, 10),
            $"RDP L-shape must keep endpoints and both corners (4 pts), got {lSimplified.Count}: [{string.Join(", ", lSimplified)}]");
        var deduped = PolygonSelectionPolicy.SimplifyFreeformPoints(new[] { new Point(0, 0), new Point(0.1, 0), new Point(10, 0) }, eps);
        Assert(deduped.Count == 2 && deduped[0] == new Point(0, 0) && deduped[1] == new Point(10, 0), "RDP must remove adjacent <0.5px duplicate points");

        var huge = new Point[40001];
        for (int i = 0; i < huge.Length; i++) huge[i] = new Point(i, (i & 1) == 0 ? 0.0 : 8.0);
        var sw = Stopwatch.StartNew();
        var hugeResult = PolygonSelectionPolicy.SimplifyFreeformPoints(huge, 1.0);
        sw.Stop();
        Assert(hugeResult.Count == 40001 && hugeResult[0] == huge[0] && hugeResult[^1] == huge[^1],
            $"40,001-point zigzag must simplify without stack overflow and keep all sharp vertices/endpoints; got {hugeResult.Count}");
        for (int i = 0; i < huge.Length; i++)
            Assert(hugeResult[i] == huge[i], $"40,001-point zigzag vertex {i} must be preserved exactly: expected {huge[i]}, got {hugeResult[i]}");
        // P1-14 性能门禁：优化前 40,001 点约 31s；显式栈 + 剪枝后 Debug 实测 ~25ms / Release 实测 ~7-8ms。
        // 门禁保留足够 CI 抖动裕量（Debug 1500ms / Release 500ms），同时能捕获回退到秒级/二次复杂度的退化。
#if DEBUG
        const long rdpBudgetMs = 1500;
        const string buildConfig = "Debug";
#else
        const long rdpBudgetMs = 500;
        const string buildConfig = "Release";
#endif
        Assert(sw.ElapsedMilliseconds < rdpBudgetMs,
            $"40,001-point explicit-stack RDP unexpectedly slow ({buildConfig}): {sw.ElapsedMilliseconds} ms >= budget {rdpBudgetMs} ms (pre-fix baseline ~31,000 ms)");
        Console.WriteLine($"  [INFO] RDP: collinear {collinearPath.Length}->{simplified.Count}, L-shape {lShape.Length}->{lSimplified.Count}, giant {huge.Length}->{hugeResult.Count} in {sw.ElapsedMilliseconds} ms ({buildConfig}, budget <{rdpBudgetMs} ms)");

        var square = new[] { new Point(0, 0), new Point(10, 0), new Point(10, 10), new Point(0, 10) };
        double area = PolygonSelectionPolicy.ComputePolygonArea(square);
        double reversedArea = PolygonSelectionPolicy.ComputePolygonArea(new[] { new Point(0, 10), new Point(10, 10), new Point(10, 0), new Point(0, 0) });
        Assert(Math.Abs(area - 100.0) < 1e-9 && Math.Abs(reversedArea - 100.0) < 1e-9, $"shoelace area must be 100 for CW/CCW square, got {area}/{reversedArea}");
        Point[] concave = { new(0, 0), new(100, 0), new(100, 100), new(70, 100), new(70, 30), new(30, 30), new(30, 100), new(0, 100) };
        double concaveArea = PolygonSelectionPolicy.ComputePolygonArea(concave);
        Assert(Math.Abs(concaveArea - 7200.0) < 1e-6, $"concave U area must be 7200, got {concaveArea}");
        Assert(PolygonSelectionPolicy.ComputePolygonArea(new[] { new Point(0, 0), new Point(1, 1) }) == 0.0 &&
               PolygonSelectionPolicy.ComputePolygonArea(Array.Empty<Point>()) == 0.0, "polygons with <3 points must have zero area");

        Point[] bboxInput = { new(10.2, 5.7), new(40.1, 18.3), new(20.6, 30.9) };
        PhysicalRect bbox = PolygonSelectionPolicy.ComputeBoundingBox(bboxInput, 200, 200);
        Assert(bbox == new PhysicalRect(10, 5, 31, 26), $"bbox floor/ceil expected (10,5,31,26), got {bbox}");
        PhysicalRect clippedBbox = PolygonSelectionPolicy.ComputeBoundingBox(bboxInput, 30, 20);
        Assert(clippedBbox == new PhysicalRect(10, 5, 20, 15), $"bbox must clip to [0,maxW]x[0,maxH], expected (10,5,20,15), got {clippedBbox}");
        PhysicalRect zeroClamped = PolygonSelectionPolicy.ComputeBoundingBox(new[] { new Point(-8, -3), new Point(2, 4) }, 100, 100);
        Assert(zeroClamped == new PhysicalRect(0, 0, 2, 4), $"negative bbox coords must clamp to 0, got {zeroClamped}");

        Assert(PolygonSelectionPolicy.MinValidPolygonArea == 16.0, $"MinValidPolygonArea must stay frozen at 16.0, got {PolygonSelectionPolicy.MinValidPolygonArea}");
        var area16 = new[] { new Point(0, 0), new Point(4, 0), new Point(4, 4), new Point(0, 4) };
        var areaBelow = new[] { new Point(0, 0), new Point(4, 0), new Point(4, 3.999), new Point(0, 3.999) };
        Assert(Math.Abs(PolygonSelectionPolicy.ComputePolygonArea(area16) - 16.0) < 1e-9, "area16 fixture must be exactly 16.0");
        Assert(PolygonSelectionPolicy.IsValidClosedPolygon(area16, 100, 100), "area == 16.0 boundary must be valid");
        Assert(!PolygonSelectionPolicy.IsValidClosedPolygon(areaBelow, 100, 100), "area < 16.0 (15.996) must be invalid");
        Assert(!PolygonSelectionPolicy.IsValidClosedPolygon(new[] { new Point(0, 0), new Point(10, 0), new Point(20, 0) }, 100, 100), "degenerate collinear polygon must be invalid");
        Assert(!PolygonSelectionPolicy.IsValidClosedPolygon(new[] { new Point(0, 0), new Point(10, 0) }, 100, 100), "<3 points must be invalid");

        Assert(PolygonSelectionPolicy.IsPointInPolygon(new Point(50, 10), concave), "concave top bar interior must be inside");
        Assert(PolygonSelectionPolicy.IsPointInPolygon(new Point(15, 50), concave), "concave left leg interior must be inside");
        Assert(PolygonSelectionPolicy.IsPointInPolygon(new Point(85, 50), concave), "concave right leg interior must be inside");
        Assert(!PolygonSelectionPolicy.IsPointInPolygon(new Point(50, 50), concave), "concave notch center must be outside");
        Assert(!PolygonSelectionPolicy.IsPointInPolygon(new Point(50, 90), concave), "concave notch deep point must be outside");
        Assert(!PolygonSelectionPolicy.IsPointInPolygon(new Point(-5, 50), concave) && !PolygonSelectionPolicy.IsPointInPolygon(new Point(110, 50), concave), "outside left/right must be outside");
        Assert(PolygonSelectionPolicy.IsPointInPolygon(new Point(0, 0), concave) && PolygonSelectionPolicy.IsPointInPolygon(new Point(30, 30), concave), "outer/concave vertices must count as inside");
        Assert(PolygonSelectionPolicy.IsPointInPolygon(new Point(50, 0), concave) && PolygonSelectionPolicy.IsPointInPolygon(new Point(85, 30), concave) && PolygonSelectionPolicy.IsPointInPolygon(new Point(70, 60), concave),
            "points on outer/notch edges must count as inside");

        Point first = new(10, 10);
        Assert(PolygonSelectionPolicy.DefaultCloseSnapRadiusPx == 12.0, "default snap radius must be 12 px");
        Assert(PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(new Point(22, 10), first), "distance exactly 12 px must snap (inclusive boundary)");
        Assert(PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(new Point(10, 22), first), "vertical distance exactly 12 px must snap");
        Assert(!PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(new Point(22.001, 10), first), "distance 12.001 px must not snap");
        Assert(PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(new Point(10.2, 9.9), first), "nearby point must snap");
        Assert(!PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(new Point(30, 10), first, -1), "negative snap radius must be false");
        Assert(!PolygonSelectionPolicy.ShouldSnapCloseToFirstVertex(new Point(30, 10), first, double.NaN), "NaN snap radius must be false");

        byte[] src = new byte[4 * 4 * 4];
        void SetSrc(int idx, byte b, byte g, byte r, byte a) { src[idx * 4] = b; src[idx * 4 + 1] = g; src[idx * 4 + 2] = r; src[idx * 4 + 3] = a; }
        SetSrc(0, 10, 20, 30, 0);
        SetSrc(1, 0, 0, 255, 128);
        SetSrc(2, 10, 20, 30, 255);
        SetSrc(3, 240, 10, 5, 0);
        SetSrc(4, 0, 0, 0, 1);
        SetSrc(5, 255, 255, 255, 255);
        BitmapSource srcImg = BitmapSource.Create(4, 1, 96, 96, PixelFormats.Bgra32, null, src, 16);
        srcImg.Freeze();
        BitmapSource flat = PolygonSelectionPolicy.FlattenMaskOnOpaqueBackground(srcImg, Colors.White);
        Assert(flat.IsFrozen && flat.Format == PixelFormats.Bgra32, $"Flatten must return frozen Bgra32, got frozen={flat.IsFrozen} format={flat.Format}");
        byte[] flatPx = ReadBgra(flat);
        Assert(flat.PixelWidth == 4 && flat.PixelHeight == 1 && flatPx.Length == 16, "Flatten must preserve dimensions");
        int nonOpaque = P2CountPixels(flatPx, 4, 0, 0, 3, 0, (b, g, r, a) => a != 255);
        Assert(nonOpaque == 0, $"Flatten output must be fully opaque (all Alpha==255), nonOpaque={nonOpaque}");
        Assert(flatPx[0] == 255 && flatPx[1] == 255 && flatPx[2] == 255 && flatPx[3] == 255, "alpha=0 pixel must become pure white");
        Assert(flatPx[12] == 255 && flatPx[13] == 255 && flatPx[14] == 255, "full-transparent with arbitrary RGB must become pure white");
        Assert(flatPx[8] == 10 && flatPx[9] == 20 && flatPx[10] == 30 && flatPx[11] == 255, "opaque pixel must be preserved exactly");
        Assert(flatPx[7] == 255 && flatPx[4] is >= 125 and <= 129 && flatPx[5] is >= 125 and <= 129 && flatPx[6] >= 254,
            $"semi-transparent red must blend onto white as (R255,G127,B127), got B={flatPx[4]},G={flatPx[5]},R={flatPx[6]},A={flatPx[7]}");
        Console.WriteLine($"  [INFO] PolygonSelectionPolicy: RDP {sw.ElapsedMilliseconds}ms, area(square={area}, concave={concaveArea}), MinArea=16 boundary, snap=12px, Flatten frozen Bgra32 all alpha=255 -> transparent regions pure white");
    }

    // =====================================================================
    // 2) AnnotationRenderer：5 参多边形裁剪真透明 + 本地合成/真实马赛克
    // =====================================================================
    private static void TestAnnotationRendererPolygonClipAndLocalCompositeP2()
    {
        var capture = new ScreenCaptureService();
        CapturedDesktop desktop = CreateSyntheticDesktop(0, 0, 160, 140);
        var rect = new PhysicalRect(20, 20, 100, 80);
        Point[] triLocal = { new(5, 5), new(95, 5), new(5, 75) };
        Point[] triImage = triLocal.Select(p => new Point(p.X + rect.X, p.Y + rect.Y)).ToArray();
        Color red = Color.FromRgb(255, 0, 0);
        Color blue = Color.FromRgb(0, 0, 255);
        var redInside = new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = rect.X + 15, StartY = rect.Y + 12, EndX = rect.X + 45, EndY = rect.Y + 28, StrokeColor = red, StrokeThickness = 5 };
        var blueOutside = new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = rect.X + 70, StartY = rect.Y + 55, EndX = rect.X + 92, EndY = rect.Y + 72, StrokeColor = blue, StrokeThickness = 6 };
        AnnotationItem[] annotations = { redInside, blueOutside };

        BitmapSource unclipped = AnnotationRenderer.RenderFinalBitmap(desktop, rect, annotations, capture);
        byte[] u = ReadBgra(unclipped);
        int uBlue = P2CountPixels(u, 100, 70, 55, 99, 79, (b, g, r, a) => b > 180 && g < 80 && r < 80 && a > 0);
        int uRed = P2CountPixels(u, 100, 15, 12, 45, 28, (b, g, r, a) => r > 180 && g < 80 && b < 80 && a > 0);
        Assert(uBlue > 50 && uRed > 50, $"fixture: unclipped output must contain inside red and outside blue annotations, red={uRed}, blue={uBlue}");

        foreach (var (variant, points) in new (string, IReadOnlyList<Point>?)[]
        {
            ("null", null),
            ("empty", Array.Empty<Point>()),
            ("2-points", new[] { triImage[0], triImage[1] })
        })
        {
            BitmapSource legacy = AnnotationRenderer.RenderFinalBitmap(desktop, rect, annotations, capture, points);
            Assert(ReadBgra(legacy).SequenceEqual(u), $"5-arg clip={variant} must delegate to 4-arg path byte-for-byte");
        }
        BitmapSource four = AnnotationRenderer.RenderFinalBitmap(desktop, rect, annotations, capture);
        Assert(ReadBgra(four).SequenceEqual(u), "4-arg baseline must be deterministic");

        BitmapSource clipped = AnnotationRenderer.RenderFinalBitmap(desktop, rect, annotations, capture, triImage);
        Assert(clipped.IsFrozen && clipped.Format == PixelFormats.Pbgra32, $"clipped output must be frozen Pbgra32, got frozen={clipped.IsFrozen} format={clipped.Format}");
        Assert(clipped.PixelWidth == 100 && clipped.PixelHeight == 80, "clipped output dimensions must equal selection rect");
        byte[] c = ReadBgra(clipped);
        int blueTransparent = 0, blueLeaked = 0;
        for (int y = 55; y <= 79; y++)
            for (int x = 70; x <= 99; x++)
            {
                int i = (y * 100 + x) * 4;
                if (u[i] > 180 && u[i + 1] < 80 && u[i + 2] < 80 && u[i + 3] > 0)
                {
                    blueTransparent++;
                    if (c[i + 3] != 0) blueLeaked++;
                }
            }
        Assert(blueTransparent > 50 && blueLeaked == 0, $"outside blue annotation must be clipped to exact Alpha==0, checked={blueTransparent}, leaked={blueLeaked}");
        int outsideCornerOpaque = 0;
        foreach (var (px, py) in new[] { (99, 0), (99, 79), (0, 79), (99, 50), (60, 79) })
        {
            int i = (py * 100 + px) * 4;
            if (c[i + 3] != 0) outsideCornerOpaque++;
        }
        Assert(outsideCornerOpaque == 0, $"outside base/corners must be exact transparent, opaqueOutsideSamples={outsideCornerOpaque}");
        int insideRed = P2CountPixels(c, 100, 15, 12, 45, 28, (b, g, r, a) => r > 200 && g < 60 && b < 60 && a == 255);
        Assert(insideRed > 50, $"inside red annotation must be drawn opaque, insideRed={insideRed}");
        foreach (var (px, py) in new[] { (55, 25), (15, 50), (55, 32) })
        {
            int i = (py * 100 + px) * 4;
            Assert(c[i + 3] == 255 && c[i] == u[i] && c[i + 1] == u[i + 1] && c[i + 2] == u[i + 2],
                $"inside base pixel ({px},{py}) must keep opaque and equal unclipped base, clipped=({c[i]},{c[i + 1]},{c[i + 2]},{c[i + 3]}) raw=({u[i]},{u[i + 1]},{u[i + 2]},{u[i + 3]})");
        }

        // 凹 U 形裁剪：顶部横梁 + 两条腿保留，中央凹口整块透明（含凹口内蓝色标注）
        CapturedDesktop uDesktop = CreateSyntheticDesktop(0, 0, 120, 100);
        var uRect = new PhysicalRect(0, 0, 120, 100);
        Point[] uPolygon = { new(10, 10), new(110, 10), new(110, 90), new(70, 90), new(70, 40), new(50, 40), new(50, 90), new(10, 90) };
        var uRedAnn = new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 25, StartY = 14, EndX = 95, EndY = 32, StrokeColor = red, StrokeThickness = 4 };
        var uBlueAnn = new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 55, StartY = 55, EndX = 65, EndY = 85, StrokeColor = blue, StrokeThickness = 3 };
        AnnotationItem[] uAnns = { uRedAnn, uBlueAnn };
        BitmapSource uRaw = AnnotationRenderer.RenderFinalBitmap(uDesktop, uRect, uAnns, capture);
        byte[] ur = ReadBgra(uRaw);
        int rawNotchBlue = P2CountPixels(ur, 120, 51, 45, 69, 88, (b, g, r, a) => b > 180 && g < 80 && r < 80 && a > 0);
        Assert(rawNotchBlue > 20, $"fixture: unclipped U notch must contain blue annotation, count={rawNotchBlue}");
        BitmapSource uClipped = AnnotationRenderer.RenderFinalBitmap(uDesktop, uRect, uAnns, capture, uPolygon);
        byte[] uc = ReadBgra(uClipped);
        int notchNonTransparent = P2CountPixels(uc, 120, 52, 45, 68, 88, (b, g, r, a) => a != 0);
        Assert(notchNonTransparent == 0, $"concave U notch (including outside annotation) must be exact Alpha==0, nonTransparent={notchNonTransparent}");
        int uInsideRed = P2CountPixels(uc, 120, 25, 14, 95, 32, (b, g, r, a) => r > 200 && g < 60 && b < 60 && a == 255);
        Assert(uInsideRed > 100, $"concave U top band inside red annotation must remain opaque, count={uInsideRed}");
        foreach (var (px, py) in new[] { (60, 37), (25, 70), (95, 70), (60, 12) })
        {
            int i = (py * 120 + px) * 4;
            Assert(uc[i + 3] == 255 && uc[i] == ur[i] && uc[i + 1] == ur[i + 1] && uc[i + 2] == ur[i + 2],
                $"concave U interior ({px},{py}) must be opaque and match unclipped base/annotation");
        }
        Assert(uc[(70 * 120 + 60) * 4 + 3] == 0 && uc[(60 * 120 + 55) * 4 + 3] == 0, "concave U notch center pixels must be transparent");
        Console.WriteLine($"  [INFO] RenderFinalBitmap 5-arg: triangle insideRed={insideRed}, outsideBlue={blueTransparent} all Alpha=0; null/empty/2pts byte-identical; concave U notchNonTransparent={notchNonTransparent}, insideRed={uInsideRed}");

        // 本地合成：空标注独立冻结拷贝、已提交 + 活动草稿均绘制
        const int LW = 64, LH = 64;
        byte[] bgPx = new byte[LW * LH * 4];
        for (int i = 0; i < bgPx.Length; i += 4) { bgPx[i] = 60; bgPx[i + 1] = 70; bgPx[i + 2] = 80; bgPx[i + 3] = 255; }
        BitmapSource bg = P1MakeBitmapFromBgra(bgPx, LW, LH);
        byte[] bgSnapshot = ReadBgra(bg);
        BitmapSource emptyLocal = AnnotationRenderer.RenderLocalComposite(bg, null, Array.Empty<AnnotationItem>());
        Assert(emptyLocal.IsFrozen && emptyLocal.Format == PixelFormats.Bgra32, $"empty local composite must be frozen Bgra32, got frozen={emptyLocal.IsFrozen} format={emptyLocal.Format}");
        Assert(ReadBgra(emptyLocal).SequenceEqual(bgSnapshot), "empty local composite must preserve base pixels exactly");
        Assert(!ReferenceEquals(emptyLocal, bg), "empty local composite must be an independent bitmap copy");
        byte[] bgAfter = ReadBgra(bg);
        Assert(bgAfter.SequenceEqual(bgSnapshot), "local composite must never mutate base image");

        Color pureRed = Color.FromRgb(255, 0, 0);
        Color pureGreen = Color.FromRgb(0, 255, 0);
        var committed = new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 8, StartY = 8, EndX = 32, EndY = 32, StrokeColor = pureRed, StrokeThickness = 4 };
        var draft = new ShapeAnnotation { ShapeKind = AnnotationToolKind.Rectangle, StartX = 36, StartY = 16, EndX = 56, EndY = 48, StrokeColor = pureGreen, StrokeThickness = 4 };
        CapturedDesktop localCtx = AnnotationRenderer.CreateLocalMosaicContext(bg);
        BitmapSource committedOnly = AnnotationRenderer.RenderLocalComposite(bg, localCtx, new AnnotationItem[] { committed }, null);
        byte[] co = ReadBgra(committedOnly);
        int coRed = P2CountPixels(co, LW, 8, 8, 32, 32, (b, g, r, a) => r > 200 && g < 40 && b < 40 && a == 255);
        int coGreen = P2CountPixels(co, LW, 36, 16, 56, 48, (b, g, r, a) => g > 200 && r < 40 && b < 40 && a == 255);
        Assert(committedOnly.IsFrozen && coRed > 50 && coGreen == 0, $"committed-only local composite must draw red and no green draft, red={coRed}, green={coGreen}");
        BitmapSource withDraft = AnnotationRenderer.RenderLocalComposite(bg, localCtx, new AnnotationItem[] { committed }, draft);
        byte[] wd = ReadBgra(withDraft);
        int wdRed = P2CountPixels(wd, LW, 8, 8, 32, 32, (b, g, r, a) => r > 200 && g < 40 && b < 40 && a == 255);
        int wdGreen = P2CountPixels(wd, LW, 36, 16, 56, 48, (b, g, r, a) => g > 200 && r < 40 && b < 40 && a == 255);
        Assert(withDraft.IsFrozen && wdRed > 50 && wdGreen > 50, $"local composite must draw both committed red and active draft green, red={wdRed}, green={wdGreen}");
        Assert(!wd.SequenceEqual(co), "adding active draft must change rendered pixels");

        // 本地马赛克：严格采样真实底图 16x16 块平均色（左半纯红 + 右半纯蓝 => (R127,G0,B127)）
        const int MW = 32, MH = 32;
        byte[] mosPx = new byte[MW * MH * 4];
        for (int y = 0; y < MH; y++)
            for (int x = 0; x < MW; x++)
            {
                int i = (y * MW + x) * 4;
                if (y < 16 && x < 8) { mosPx[i] = 0; mosPx[i + 1] = 0; mosPx[i + 2] = 255; mosPx[i + 3] = 255; }
                else if (y < 16 && x < 16) { mosPx[i] = 255; mosPx[i + 1] = 0; mosPx[i + 2] = 0; mosPx[i + 3] = 255; }
                else { mosPx[i] = 10; mosPx[i + 1] = 20; mosPx[i + 2] = 30; mosPx[i + 3] = 255; }
            }
        BitmapSource mosaicBase = P1MakeBitmapFromBgra(mosPx, MW, MH);
        byte[] mb0 = ReadBgra(mosaicBase);
        var mosaic = new MosaicAnnotation { BlockSize = 16, BrushRadius = 4.0, StrokeColor = pureRed };
        mosaic.Points.Add(new Point(8, 8));
        CapturedDesktop mosaicCtx = AnnotationRenderer.CreateLocalMosaicContext(mosaicBase);
        Assert(mosaicCtx.BgraPixels.SequenceEqual(mb0), "CreateLocalMosaicContext must capture exact base pixels");
        BitmapSource mosRendered = AnnotationRenderer.RenderLocalComposite(mosaicBase, mosaicCtx, new AnnotationItem[] { mosaic });
        byte[] mr = ReadBgra(mosRendered);
        long sumB = 0, sumG = 0, sumR = 0;
        for (int y = 0; y < 16; y++)
            for (int x = 0; x < 16; x++)
            {
                int i = (y * MW + x) * 4;
                sumB += mb0[i]; sumG += mb0[i + 1]; sumR += mb0[i + 2];
            }
        int expB = (int)(sumB / 256), expG = (int)(sumG / 256), expR = (int)(sumR / 256);
        var centerIdx = (8 * MW + 8) * 4;
        int outB = mr[centerIdx], outG = mr[centerIdx + 1], outR = mr[centerIdx + 2], outA = mr[centerIdx + 3];
        Assert(expB == 127 && expG == 0 && expR == 127, $"fixture avg expected (B127,G0,R127), got ({expB},{expG},{expR})");
        Assert(outB == expB && outG == expG && outR == expR && outA == 255,
            $"local mosaic must sample real base 16x16 block average ({expB},{expG},{expR},255), got ({outB},{outG},{outR},{outA})");
        int sameBlock = P2CountPixels(mr, MW, 1, 1, 14, 14, (b, g, r, a) => b == 127 && g == 0 && r == 127 && a == 255);
        Assert(sameBlock == 14 * 14, $"whole 16x16 block must be filled with averaged color, matching pixels={sameBlock}/196");
        Assert(mr[(20 * MW + 12) * 4] == 10 && mr[(20 * MW + 12) * 4 + 1] == 20 && mr[(20 * MW + 12) * 4 + 2] == 30, "outside mosaic brush area must keep original base pixels");
        Console.WriteLine($"  [INFO] RenderLocalComposite: empty frozen copy, committedRed={coRed}, draftGreen={wdGreen}; real mosaic avg=({outB},{outG},{outR},{outA}), blockFill={sameBlock}/196");
    }

    // =====================================================================
    // 3) PinQuickAnnotateBarWindow：STA 非激活/主题/事件与 UI 状态/工作区停靠
    // =====================================================================
    private static void TestPinQuickAnnotateBarP2Sta()
    {
        var bar = new PinQuickAnnotateBarWindow(true);
        try
        {
            bar.Show();
            PumpUntil(() => bar.IsLoaded && bar.ActualWidth > 0 && bar.ActualHeight > 0, 5000, "quick annotate bar shown");
            Pump(150);
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            Assert(hwnd != IntPtr.Zero, "quick bar must have real HWND");
            Assert(!bar.IsActive, "quick bar Show() must not activate window (IsActive must be false)");
            const int GWL_EXSTYLE = -20;
            const int WS_EX_NOACTIVATE = 0x08000000;
            const int WS_EX_TOOLWINDOW = 0x00000080;
            uint exStyle = unchecked((uint)P2GetWindowLong(hwnd, GWL_EXSTYLE));
            Assert((exStyle & WS_EX_NOACTIVATE) != 0, $"WS_EX_NOACTIVATE must be set, exStyle=0x{exStyle:X8}");
            Assert((exStyle & WS_EX_TOOLWINDOW) != 0, $"WS_EX_TOOLWINDOW must be set, exStyle=0x{exStyle:X8}");
            IntPtr activateResult = P2SendMessage(hwnd, 0x0021, IntPtr.Zero, (IntPtr)((0x0201 << 16) | 1));
            Assert(activateResult == (IntPtr)3, $"WM_MOUSEACTIVATE must return MA_NOACTIVATE (3), got {activateResult}");
            Console.WriteLine($"  [INFO] Quick bar hwnd=0x{hwnd.ToInt64():X} IsActive={bar.IsActive} exStyle=0x{exStyle:X8} (NOACTIVATE|TOOLWINDOW) WM_MOUSEACTIVATE={activateResult}");

            var toolButtons = GetField<Dictionary<AnnotationToolKind, WpfButton>>(bar, "_toolButtons");
            var toolIcons = GetField<Dictionary<AnnotationToolKind, WpfIconPath>>(bar, "_toolIcons");
            var colorButtons = GetField<Dictionary<Color, WpfButton>>(bar, "_colorButtons");
            var thicknessButtons = GetField<Dictionary<double, WpfButton>>(bar, "_thicknessButtons");
            var thicknessDots = GetField<Dictionary<double, WpfEllipse>>(bar, "_thicknessDots");
            Assert(toolButtons.Count == 6 && toolIcons.Count == 6 && PinQuickAnnotateDefaults.Tools.Count == 6, "tool dictionaries must hold 6 tools");
            Assert(colorButtons.Count == 6 && PinQuickAnnotateDefaults.QuickColors.Count == 6, "color dictionary must hold 6 colors");
            Assert(thicknessButtons.Count == 3 && thicknessDots.Count == 3 && PinQuickAnnotateDefaults.ThicknessPresets.Count == 3, "thickness dictionaries must hold 3 presets");

            void AssertVisualState(string context)
            {
                SolidColorBrush ResourceBrush(string key) => (SolidColorBrush)bar.FindResource(key);
                Color iconColor = ResourceBrush("IconBrush").Color;
                Color accent = ResourceBrush("AccentBrush").Color;
                Color accentTint = ResourceBrush("AccentTintBrush").Color;
                Color bgExpected = bar.IsDarkTheme ? Color.FromArgb(0xEE, 0x1B, 0x1F, 0x26) : Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF);
                Color iconExpected = bar.IsDarkTheme ? Color.FromRgb(0xF2, 0xF4, 0xF8) : Color.FromRgb(0x1F, 0x23, 0x29);
                Color tintExpected = bar.IsDarkTheme ? Color.FromArgb(0x2E, 0x12, 0xB7, 0xF5) : Color.FromArgb(0x1F, 0x12, 0xB7, 0xF5);
                Assert(ResourceBrush("BarBackgroundBrush").Color == bgExpected, $"{context}: BarBackgroundBrush mismatch theme={bar.IsDarkTheme}");
                Assert(iconColor == iconExpected, $"{context}: IconBrush color expected {iconExpected}, got {iconColor}");
                Assert(accent == Color.FromRgb(0x12, 0xB7, 0xF5) && accentTint == tintExpected, $"{context}: accent/tint resource mismatch actual accent={accent} (A{accent.A} R{accent.R} G{accent.G} B{accent.B}) tint={accentTint} (A{accentTint.A} R{accentTint.R} G{accentTint.G} B{accentTint.B}) expected tint={tintExpected} (A{tintExpected.A} R{tintExpected.R} G{tintExpected.G} B{tintExpected.B})");
                Assert(toolButtons.ContainsKey(bar.ActiveTool), $"{context}: active tool is not a supported preset ({bar.ActiveTool})");
                foreach (var pair in toolButtons)
                {
                    bool active = pair.Key == bar.ActiveTool;
                    string? tag = pair.Value.Tag as string;
                    var bg = pair.Value.Background as SolidColorBrush;
                    var stroke = toolIcons[pair.Key].Stroke as SolidColorBrush;
                    Assert(tag == (active ? "Active" : null), $"{context}: tool {pair.Key} Tag expected {(active ? "Active" : "null")}, got '{tag ?? "null"}'");
                    Assert(bg is not null && (active ? bg.Color == accent : bg.Color.A == 0), $"{context}: tool {pair.Key} background mismatch active={active}");
                    Assert(stroke is not null && stroke.Color == (active ? Colors.White : iconColor), $"{context}: tool {pair.Key} icon stroke mismatch active={active}");
                }
                foreach (var pair in colorButtons)
                {
                    bool active = pair.Key.R == bar.ActiveColor.R && pair.Key.G == bar.ActiveColor.G && pair.Key.B == bar.ActiveColor.B;
                    string? tag = pair.Value.Tag as string;
                    var bg = pair.Value.Background as SolidColorBrush;
                    var border = pair.Value.BorderBrush as SolidColorBrush;
                    Assert(tag == (active ? "Active" : null), $"{context}: color #{pair.Key.R:X2}{pair.Key.G:X2}{pair.Key.B:X2} Tag mismatch active={active}");
                    Assert(bg is not null && (active ? bg.Color == tintExpected : bg.Color.A == 0), $"{context}: color button background mismatch active={active}");
                    Assert(border is not null && (active ? border.Color == accent : border.Color.A == 0), $"{context}: color button border mismatch active={active}");
                }
                foreach (var pair in thicknessButtons)
                {
                    bool active = Math.Abs(pair.Key - bar.StrokeThickness) < 1e-6;
                    string? tag = pair.Value.Tag as string;
                    var bg = pair.Value.Background as SolidColorBrush;
                    var fill = thicknessDots[pair.Key].Fill as SolidColorBrush;
                    Assert(tag == (active ? "Active" : null), $"{context}: thickness {pair.Key} Tag mismatch active={active}");
                    Assert(bg is not null && (active ? bg.Color == accent : bg.Color.A == 0), $"{context}: thickness {pair.Key} background mismatch active={active}");
                    Assert(fill is not null && fill.Color == (active ? Colors.White : iconColor), $"{context}: thickness {pair.Key} dot fill mismatch active={active}");
                }
                Assert(bar.UndoButton.IsEnabled == bar.CanUndo, $"{context}: UndoButton.IsEnabled must equal CanUndo={bar.CanUndo}");
                Assert(Math.Abs(bar.UndoButton.Opacity - (bar.CanUndo ? 1.0 : 0.36)) < 1e-6, $"{context}: UndoButton.Opacity mismatch");
                Assert(bar.RedoButton.IsEnabled == bar.CanRedo, $"{context}: RedoButton.IsEnabled must equal CanRedo={bar.CanRedo}");
                Assert(Math.Abs(bar.RedoButton.Opacity - (bar.CanRedo ? 1.0 : 0.36)) < 1e-6, $"{context}: RedoButton.Opacity mismatch");
            }

            Color darkIcon = Color.FromRgb(0xF2, 0xF4, 0xF8);
            foreach (bool dark in new[] { false, true, false, true, true, false, true })
            {
                bar.ApplyTheme(dark);
                Pump(25);
                Assert(bar.IsDarkTheme == dark, $"ApplyTheme({dark}) must set IsDarkTheme, got {bar.IsDarkTheme}");
                AssertVisualState($"ApplyTheme({dark})");
            }
            Assert(bar.IsDarkTheme, "bar should end in requested dark theme");

            AnnotationToolKind selectedTool = AnnotationToolKind.Highlighter;
            Color selectedColor = PinQuickAnnotateDefaults.QuickColors[3];
            double selectedThickness = 7.0;
            bar.UpdateState(new PinQuickAnnotateToolState(selectedTool, selectedColor, selectedThickness, 24, true, false, 5));
            Pump(40);
            Assert(bar.ActiveTool == selectedTool && bar.ActiveColor == selectedColor && Math.Abs(bar.StrokeThickness - selectedThickness) < 1e-9, "UpdateState must project tool/color/thickness");
            Assert(bar.MosaicBlockSize == 24 && bar.CanUndo && !bar.CanRedo && bar.AnnotationCount == 5, "UpdateState must project mosaic/undo/redo/count");
            AssertVisualState("UpdateState initial");

            AnnotationToolKind? evtTool = null;
            Color? evtColor = null;
            double? evtThickness = null;
            int undoClicks = 0, redoClicks = 0, finishClicks = 0;
            var events = new List<string>();
            bar.ToolSelected += t => { evtTool = t; events.Add("Tool:" + t); };
            bar.ColorSelected += c => { evtColor = c; events.Add("Color:" + c); };
            bar.ThicknessSelected += t => { evtThickness = t; events.Add("Thickness:" + t); };
            bar.UndoRequested += () => { undoClicks++; events.Add("Undo"); };
            bar.RedoRequested += () => { redoClicks++; events.Add("Redo"); };
            bar.FinishRequested += () => { finishClicks++; events.Add("Finish"); };

            foreach (AnnotationToolKind tool in PinQuickAnnotateDefaults.Tools)
            {
                evtTool = null;
                int before = events.Count;
                bar.SimulateClickTool(tool);
                Assert(events.Count == before + 1 && evtTool == tool && bar.ActiveTool == tool, $"SimulateClickTool({tool}) must emit event and update ActiveTool, got event={evtTool}, prop={bar.ActiveTool}");
                AssertVisualState($"ClickTool({tool})");
            }
            foreach (Color color in PinQuickAnnotateDefaults.QuickColors)
            {
                evtColor = null;
                int before = events.Count;
                bar.SimulateClickColor(color);
                Assert(events.Count == before + 1 && evtColor == color && bar.ActiveColor == color, $"SimulateClickColor({color}) must emit event and update ActiveColor");
                AssertVisualState($"ClickColor({color})");
            }
            foreach (double thickness in PinQuickAnnotateDefaults.ThicknessPresets)
            {
                evtThickness = null;
                int before = events.Count;
                bar.SimulateClickThickness(thickness);
                Assert(events.Count == before + 1 && evtThickness.HasValue && Math.Abs(evtThickness.Value - thickness) < 1e-9 && Math.Abs(bar.StrokeThickness - thickness) < 1e-9,
                    $"SimulateClickThickness({thickness}) must emit event and update StrokeThickness");
                AssertVisualState($"ClickThickness({thickness})");
            }
            Assert(evtTool == AnnotationToolKind.Mosaic && evtColor == PinQuickAnnotateDefaults.QuickColors[5] && evtThickness == 7.0, "last simulated selections must persist");
            int beforeInvalid = events.Count;
            bar.SimulateClickTool(AnnotationToolKind.None);
            bar.SimulateClickThickness(double.NaN);
            bar.SimulateClickThickness(0);
            Assert(events.Count == beforeInvalid && bar.ActiveTool == AnnotationToolKind.Mosaic && Math.Abs(bar.StrokeThickness - 7.0) < 1e-9, "unsupported tool/NaN/zero thickness clicks must be ignored");

            bar.UpdateState(new PinQuickAnnotateToolState(bar.ActiveTool, bar.ActiveColor, bar.StrokeThickness, 24, true, false, 3));
            AssertVisualState("Undo enabled / Redo disabled");
            int u0 = undoClicks;
            bar.SimulateClickUndo();
            Assert(undoClicks == u0 + 1 && events[^1] == "Undo", "Undo click must emit UndoRequested when CanUndo=true");
            bar.UpdateState(new PinQuickAnnotateToolState(bar.ActiveTool, bar.ActiveColor, bar.StrokeThickness, 24, false, false, 2));
            AssertVisualState("Undo disabled / Redo disabled");
            int u1 = undoClicks, r1 = redoClicks;
            bar.SimulateClickUndo();
            bar.SimulateClickRedo();
            Assert(undoClicks == u1 && redoClicks == r1, "disabled Undo/Redo clicks must not emit events");
            bar.UpdateState(new PinQuickAnnotateToolState(bar.ActiveTool, bar.ActiveColor, bar.StrokeThickness, 24, false, true, 0));
            AssertVisualState("Undo disabled / Redo enabled");
            bar.SimulateClickRedo();
            Assert(redoClicks == r1 + 1 && events[^1] == "Redo", "Redo click must emit RedoRequested when CanRedo=true");
            int f0 = finishClicks;
            bar.SimulateClickFinish();
            Assert(finishClicks == f0 + 1 && events[^1] == "Finish", "Finish click must always emit FinishRequested");
            bar.UpdateState(null!);
            Console.WriteLine($"  [INFO] Quick bar events: tools=6 colors=6 thicknesses=3 undo/redo gating OK finish=1; totalEvents={events.Count}; UI visual state asserted after each click");

            IntPtr primary = P2MonitorFromPoint(new P2NativePoint { X = 0, Y = 0 }, 1);
            var mi = new P2MonitorInfo { cbSize = Marshal.SizeOf<P2MonitorInfo>() };
            Assert(primary != IntPtr.Zero && P2GetMonitorInfo(primary, ref mi), "must resolve primary monitor work area");
            NATIVE_RECT work = mi.rcWork;
            Assert(work.Right > work.Left && work.Bottom > work.Top, $"primary monitor work area invalid: {work.Left},{work.Top},{work.Right},{work.Bottom}");
            int ww = work.Right - work.Left, wh = work.Bottom - work.Top;
            int pw = Math.Min(360, Math.Max(40, ww / 2));
            int ph = Math.Min(180, Math.Max(40, wh / 2));
            void AssertDocked(string label, PhysicalRect pinRect)
            {
                bar.PositionNearPin(pinRect);
                Pump(140);
                Assert(GetWindowRect(hwnd, out NATIVE_RECT r), $"{label}: GetWindowRect failed");
                int bw = r.Right - r.Left, bh = r.Bottom - r.Top;
                Assert(bw > 0 && bh > 0, $"{label}: bar window rect must be non-empty, got {bw}x{bh}");
                Assert(r.Left >= work.Left && r.Top >= work.Top && r.Right <= work.Right && r.Bottom <= work.Bottom,
                    $"{label}: bar rect ({r.Left},{r.Top})-({r.Right},{r.Bottom}) {bw}x{bh} must be fully inside physical work area ({work.Left},{work.Top})-({work.Right},{work.Bottom})");
                Console.WriteLine($"  [INFO] Dock {label}: pin=({pinRect.X},{pinRect.Y},{pinRect.Width},{pinRect.Height}) -> bar=({r.Left},{r.Top},{bw},{bh}) within work=({work.Left},{work.Top},{ww},{wh})");
            }
            AssertDocked("middle", new PhysicalRect(work.Left + (ww - pw) / 2, work.Top + (wh - ph) / 2, pw, ph));
            AssertDocked("bottom", new PhysicalRect(work.Left + (ww - pw) / 2, work.Bottom - ph, pw, ph));
            AssertDocked("left-edge", new PhysicalRect(work.Left, work.Top + (wh - ph) / 2, pw, ph));
            AssertDocked("right-edge", new PhysicalRect(work.Right - pw, work.Top + (wh - ph) / 2, pw, ph));
            AssertDocked("full-workarea", new PhysicalRect(work.Left, work.Top, ww, wh));
        }
        finally
        {
            try { bar.Close(); } catch { }
        }
        Pump(120);
        Assert(!bar.IsVisible, "quick bar must close cleanly");
    }

    // =====================================================================
    // 4) CaptureOverlayWindow：形状胶囊/多边形/自由套索/真透明导出/OCR 白底/PinEdit
    // =====================================================================
    private static void TestCaptureOverlayP2PolygonSta()
    {
        CapturedDesktop desktop = CreateUiDesktop();
        int W = desktop.VirtualBounds.Width, H = desktop.VirtualBounds.Height;
        var settings = new AppSettings();
        IImageExportService export = new ImageExportService();
        CaptureOverlayWindow? overlay = null, ocrOverlay = null, pinEditOverlay = null;
        try
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            overlay = ShowOverlay(desktop, settings, export);
            Assert(overlay.CurrentShapeMode == SelectionShapeMode.Rectangle, $"normal capture default shape must be Rectangle, got {overlay.CurrentShapeMode}");
            Assert(overlay.IsShapeModeCapsuleVisible, "normal capture must show shape mode capsule");
            foreach (SelectionShapeMode mode in new[] { SelectionShapeMode.Polygon, SelectionShapeMode.Freeform, SelectionShapeMode.Rectangle, SelectionShapeMode.Freeform })
            {
                overlay.SetShapeModeForTest(mode);
                Pump(45);
                Assert(overlay.CurrentShapeMode == mode, $"SetShapeModeForTest({mode}) must update CurrentShapeMode, got {overlay.CurrentShapeMode}");
                Assert(overlay.IsShapeModeCapsuleVisible, $"shape capsule must remain visible before completion (mode={mode})");
            }
            overlay.SetShapeModeForTest(SelectionShapeMode.Rectangle);
            Pump(45);

            Point[] tri = { new(W * 0.15, H * 0.15), new(W * 0.70, H * 0.15), new(W * 0.15, H * 0.70) };
            Assert(overlay.CompletePolygonForTest(tri), "CompletePolygonForTest(triangle) must succeed");
            Pump(90);
            Assert(overlay.CurrentShapeMode == SelectionShapeMode.Polygon, $"closed triangle must be Polygon mode, got {overlay.CurrentShapeMode}");
            var triActive = overlay.ActivePolygonImagePoints;
            Assert(triActive is { Count: 3 } && triActive.SequenceEqual(tri), $"ActivePolygonImagePoints must keep 3 triangle vertices, got {triActive?.Count}");
            Assert(!overlay.IsShapeModeCapsuleVisible, "shape mode capsule must hide after triangle completion");
            Assert(overlay.CompleteButton is not null && overlay.CompleteButton.IsVisible && overlay.CompleteButton.Visibility == Visibility.Visible, "toolbar/Complete button must stay visible in polygon Selected state");
            Point triCentroid = new((tri[0].X + tri[1].X + tri[2].X) / 3.0, (tri[0].Y + tri[1].Y + tri[2].Y) / 3.0);
            WpfContextMenu? triMenu = RightClickSelection(overlay, triCentroid.X, triCentroid.Y);
            Assert(triMenu is not null && triMenu.IsOpen, "triangle selection right-click must open context menu");
            P2AssertMenu18Plus2(triMenu!, "triangle selection");
            CloseContextMenuSafely(overlay);
            Pump(50);
            Console.WriteLine($"  [INFO] Overlay triangle: mode={overlay.CurrentShapeMode}, points={triActive!.Count}, capsuleVisible={overlay.IsShapeModeCapsuleVisible}, CompleteVisible={overlay.CompleteButton!.IsVisible}, menu=18+2");

            Point[] pent = { new(W * 0.15, H * 0.40), new(W * 0.35, H * 0.18), new(W * 0.62, H * 0.22), new(W * 0.70, H * 0.58), new(W * 0.30, H * 0.72) };
            Assert(overlay.CompletePolygonForTest(pent, SelectionShapeMode.Freeform), "CompletePolygonForTest(pentagon, Freeform) must succeed on same overlay");
            Pump(90);
            var pentActive = overlay.ActivePolygonImagePoints;
            Assert(pentActive is { Count: 5 } && pentActive.SequenceEqual(pent), $"ActivePolygonImagePoints must hold 5 pentagon vertices, got {pentActive?.Count}");
            Assert(overlay.CurrentShapeMode == SelectionShapeMode.Freeform, $"closed pentagon must be Freeform mode, got {overlay.CurrentShapeMode}");
            Assert(!overlay.IsShapeModeCapsuleVisible, "shape capsule must stay hidden after lasso completion");
            Assert(overlay.CompleteButton is not null && overlay.CompleteButton.IsVisible, "toolbar must remain visible for lasso selection");
            Point pentCentroid = new(pent.Average(p => p.X), pent.Average(p => p.Y));
            WpfContextMenu? pentMenu = RightClickSelection(overlay, pentCentroid.X, pentCentroid.Y);
            Assert(pentMenu is not null && pentMenu.IsOpen, "freeform selection right-click must open context menu");
            P2AssertMenu18Plus2(pentMenu!, "freeform selection");
            CloseContextMenuSafely(overlay);
            Pump(50);
            Console.WriteLine($"  [INFO] Overlay freeform pentagon: mode={overlay.CurrentShapeMode}, points={pentActive!.Count}, capsuleVisible={overlay.IsShapeModeCapsuleVisible}, menu=18+2");

            var engine = GetField<AnnotationEngine>(overlay, "_engine");
            Assert(engine.Items.Count == 0, "CompletePolygon must start annotation engine clean");
            CaptureOverlayWindow.TestModifiersResolver = () => ModifierKeys.None;
            WpfKey(overlay, Key.D4);
            Pump(80);
            double strokeY = H * 0.40, strokeStartX = W * 0.40, strokeEndX = W * 0.80;
            CanvasDrag(overlay, strokeStartX, strokeY, strokeEndX, strokeY, steps: 24);
            Pump(140);
            Assert(engine.Items.Count == 1 && engine.Items[0] is BrushAnnotation, $"D4 drag must commit exactly one BrushAnnotation, count={engine.Items.Count} type={(engine.Items.Count > 0 ? engine.Items[0].GetType().Name : "none")}");
            var brush = (BrushAnnotation)engine.Items[0];
            Color expectedRed = Color.FromRgb(0xFB, 0x38, 0x38);
            Assert(brush.StrokeColor == expectedRed, $"default brush color expected #FB3838, got #{brush.StrokeColor.R:X2}{brush.StrokeColor.G:X2}{brush.StrokeColor.B:X2}");
            int brushInside = brush.Points.Count(p => PolygonSelectionPolicy.IsPointInPolygon(p, pent));
            int brushOutside = brush.Points.Count - brushInside;
            Assert(brushInside > 2 && brushOutside > 2, $"cross-boundary brush stroke must contain both inside and outside points, inside={brushInside}, outside={brushOutside}");

            ClickButtonViaAutomation(overlay.CompleteButton!);
            PumpUntil(() => overlay.Result.Action == CaptureResultAction.Copied, 5000, "polygon FinishCopy -> Copied");
            Pump(100);
            Assert(overlay.Result.Action == CaptureResultAction.Copied, $"Complete button must produce Copied result, got {overlay.Result.Action}");
            Assert(overlay.Result.FinalImage is not null, "Copied polygon result must carry FinalImage");
            BitmapSource final = overlay.Result.FinalImage!;
            PhysicalRect sel = GetField<PhysicalRect>(overlay, "_selection");
            PhysicalRect expectedSel = PolygonSelectionPolicy.ComputeBoundingBox(pent, W, H);
            Assert(sel == expectedSel, $"selection bbox expected {expectedSel}, got {sel}");
            int fw = final.PixelWidth, fh = final.PixelHeight;
            Assert(fw == sel.Width && fh == sel.Height && final.IsFrozen, $"FinalImage must be frozen selection size {sel.Width}x{sel.Height}, got {fw}x{fh} frozen={final.IsFrozen}");
            byte[] fb = ReadBgra(final);
            int insideChecked = 0, outsideChecked = 0, insideBadAlpha = 0, outsideBadAlpha = 0, redPixels = 0;
            for (int y = 0; y < fh; y++)
            {
                for (int x = 0; x < fw; x++)
                {
                    var center = new Point(sel.X + x + 0.5, sel.Y + y + 0.5);
                    bool inside = PolygonSelectionPolicy.IsPointInPolygon(center, pent);
                    double dist = P2DistanceToPolygonBoundary(center, pent);
                    int i = (y * fw + x) * 4;
                    if (inside && dist > 2.0)
                    {
                        insideChecked++;
                        if (fb[i + 3] != 255) insideBadAlpha++;
                        if (fb[i] == brush.StrokeColor.B && fb[i + 1] == brush.StrokeColor.G && fb[i + 2] == brush.StrokeColor.R && fb[i + 3] == 255) redPixels++;
                    }
                    else if (!inside && dist > 2.0)
                    {
                        outsideChecked++;
                        if (fb[i + 3] != 0) outsideBadAlpha++;
                    }
                }
            }
            Assert(insideChecked > 1000 && outsideChecked > 1000, $"transparent clip audit needs enough inside/outside pixels, inside={insideChecked}, outside={outsideChecked}");
            Assert(insideBadAlpha == 0, $"all polygon interior pixels (>2px from edge) must be opaque Alpha==255, bad={insideBadAlpha}/{insideChecked}");
            Assert(outsideBadAlpha == 0, $"all polygon exterior pixels (>2px from edge) must be exact Alpha==0, bad={outsideBadAlpha}/{outsideChecked}");
            Assert(redPixels > 20, $"interior pixels must contain actual brush annotation color #FB3838 with Alpha==255, redPixels={redPixels}");
            foreach (var (cx, cy) in new[] { (0, 0), (fw - 1, 0), (0, fh - 1), (fw - 1, fh - 1) })
            {
                int i = (cy * fw + cx) * 4;
                Assert(fb[i + 3] == 0, $"FinalImage bbox corner ({cx},{cy}) outside polygon must be exact Alpha==0, got {fb[i + 3]}");
            }
            int outsidePointsInFrame = 0;
            foreach (Point p in brush.Points)
            {
                if (PolygonSelectionPolicy.IsPointInPolygon(p, pent)) continue;
                double lx = p.X - sel.X, ly = p.Y - sel.Y;
                if (lx >= 0 && lx < fw && ly >= 0 && ly < fh) outsidePointsInFrame++;
            }
            Assert(outsidePointsInFrame > 0, "cross-boundary stroke must have outside sample points inside exported bbox frame");
            Console.WriteLine($"  [INFO] Overlay transparent export: bbox={sel} final={fw}x{fh} insideOpaque={insideChecked - insideBadAlpha}/{insideChecked} outsideTransparent={outsideChecked - outsideBadAlpha}/{outsideChecked} redPixels=#FB3838 x{redPixels} bboxCornersAlpha=0 brushPoints(in={brushInside},out={brushOutside},outInFrame={outsidePointsInFrame})");

            // OCR 请求：多边形选区自动白底展平
            ocrOverlay = ShowOverlay(desktop, settings, export);
            Assert(ocrOverlay.CurrentShapeMode == SelectionShapeMode.Rectangle && ocrOverlay.IsShapeModeCapsuleVisible, "fresh overlay defaults Rectangle + visible shape capsule");
            Point[] diamond = { new(W * 0.50, H * 0.10), new(W * 0.82, H * 0.45), new(W * 0.48, H * 0.80), new(W * 0.12, H * 0.40) };
            Assert(ocrOverlay.CompletePolygonForTest(diamond), "CompletePolygonForTest(diamond) for OCR must succeed");
            Pump(90);
            Assert(ocrOverlay.ActivePolygonImagePoints is { Count: 4 } && !ocrOverlay.IsShapeModeCapsuleVisible, "diamond polygon state/capsule must be selected+hidden before OCR");
            ocrOverlay.RequestOcr();
            PumpUntil(() => ocrOverlay.Result.Action == CaptureResultAction.OcrRequested, 5000, "polygon RequestOcr -> OcrRequested");
            Pump(100);
            Assert(ocrOverlay.Result.Action == CaptureResultAction.OcrRequested, $"RequestOcr must produce OcrRequested, got {ocrOverlay.Result.Action}");
            Assert(ocrOverlay.Result.FinalImage is not null, "OcrRequested polygon result must include flattened FinalImage");
            BitmapSource ocrFinal = ocrOverlay.Result.FinalImage!;
            Assert(ocrFinal.IsFrozen && ocrFinal.Format == PixelFormats.Bgra32, $"OCR flattened image must be frozen Bgra32, got frozen={ocrFinal.IsFrozen} format={ocrFinal.Format}");
            byte[] ob = ReadBgra(ocrFinal);
            int ow = ocrFinal.PixelWidth, oh = ocrFinal.PixelHeight;
            int ocrNonOpaque = P2CountPixels(ob, ow, 0, 0, ow - 1, oh - 1, (b, g, r, a) => a != 255);
            Assert(ocrNonOpaque == 0, $"OCR flattened FinalImage must be fully opaque Alpha==255, nonOpaque={ocrNonOpaque}");
            foreach (var (cx, cy) in new[] { (0, 0), (ow - 1, 0), (0, oh - 1), (ow - 1, oh - 1) })
            {
                int i = (cy * ow + cx) * 4;
                Assert(ob[i] == 255 && ob[i + 1] == 255 && ob[i + 2] == 255 && ob[i + 3] == 255,
                    $"OCR flattened bbox corner ({cx},{cy}) must be pure white (255,255,255,255), got ({ob[i]},{ob[i + 1]},{ob[i + 2]},{ob[i + 3]})");
            }
            Console.WriteLine($"  [INFO] Overlay polygon OCR: Action={ocrOverlay.Result.Action}, FinalImage={ow}x{oh} frozen={ocrFinal.IsFrozen} format={ocrFinal.Format}, nonOpaque={ocrNonOpaque}, 4 bbox corners pure white");

            // Pin 二次编辑模式：不显示形状胶囊，且禁止多边形完成入口
            const int PW = 360, PH = 240;
            byte[] pinPx = MakePattern(PW, PH, 7);
            BitmapSource pinBase = BitmapSource.Create(PW, PH, 96, 96, PixelFormats.Bgra32, null, pinPx, PW * 4);
            pinBase.Freeze();
            var pinBounds = new PhysicalRect(60, 60, PW, PH);
            var virtualBounds = new PhysicalRect(0, 0, 1280, 800);
            var monitors = new[] { new MonitorInfo("P2_POLY_PINEDIT", virtualBounds, 1.0, 1.0, true) };
            CapturedDesktop editDesktop = AnnotationRenderer.CreateSyntheticPinEditDesktop(pinBase, virtualBounds, pinBounds, monitors);
            pinEditOverlay = CaptureOverlayWindow.CreateForPinEdit(editDesktop, pinBounds, pinBase, Array.Empty<AnnotationItem>(), new ScreenCaptureService(), new WindowDetectorService(), export, settings);
            ShowAndPump(pinEditOverlay);
            Assert(!pinEditOverlay.IsShapeModeCapsuleVisible, "Pin secondary edit mode must hide shape mode capsule");
            bool polygonAllowedInPinEdit = pinEditOverlay.CompletePolygonForTest(new[] { new Point(80, 80), new Point(200, 80), new Point(80, 170) });
            Pump(70);
            Assert(!polygonAllowedInPinEdit, "Pin secondary edit mode must reject CompletePolygonForTest");
            var pinActive = pinEditOverlay.ActivePolygonImagePoints;
            Assert((pinActive is null || pinActive.Count == 0) && !pinEditOverlay.IsShapeModeCapsuleVisible, "Pin secondary edit mode must keep polygon state empty and shape capsule hidden");
            Console.WriteLine($"  [INFO] Overlay PinEdit: IsShapeModeCapsuleVisible={pinEditOverlay.IsShapeModeCapsuleVisible}, CompletePolygonForTest={polygonAllowedInPinEdit}");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            if (overlay is not null) CloseOverlaySafe(overlay);
            if (ocrOverlay is not null) CloseOverlaySafe(ocrOverlay);
            if (pinEditOverlay is not null) CloseOverlaySafe(pinEditOverlay);
            try { CaptureOverlayWindow.TestMousePositionResolver = null; CaptureOverlayWindow.TestModifiersResolver = null; } catch { }
        }
    }

    // =====================================================================
    // 5) PinWindow：透明多边形显示 + 就地快标 6 工具/缩放逆映射/撤销重做/主题/资源回收
    // =====================================================================
    private static void TestPinWindowP2QuickAnnotateSta()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ZZsnap_P2PinQuick_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settings = new AppSettings { DefaultSaveFormat = SaveImageFormat.Png, DefaultSaveDirectory = tempDir };
        IImageExportService export = new ImageExportService();
        DirectPinWindow? pin = null;
        PinQuickAnnotateBarWindow bar = null!;
        Direct2DPinRenderer? savedRenderer = null;
        try
        {
            const int W = 240, H = 160;
            CapturedDesktop transparentDesktop = CreateSyntheticDesktop(0, 0, W, H);
            var cropRect = new PhysicalRect(0, 0, W, H);
            Point[] clip =
            {
                new(120, 10), new(225, 80), new(120, 150), new(15, 80)
            };
            BitmapSource baseClip = AnnotationRenderer.RenderFinalBitmap(transparentDesktop, cropRect, Array.Empty<AnnotationItem>(), new ScreenCaptureService(), clip);
            byte[] basePx = ReadBgra(baseClip);
            Assert(baseClip.PixelWidth == W && baseClip.PixelHeight == H, $"transparent base clip must be {W}x{H}");
            foreach (var (cx, cy) in new[] { (0, 0), (W - 1, 0), (0, H - 1), (W - 1, H - 1) })
                Assert(basePx[(cy * W + cx) * 4 + 3] == 0, $"fixture: transparent base corner ({cx},{cy}) must have Alpha==0");
            Assert(basePx[(80 * W + 120) * 4 + 3] == 255, "fixture: transparent base interior must be opaque");

            var oldAnnotation = new ShapeAnnotation
            {
                ShapeKind = AnnotationToolKind.Rectangle,
                StartX = 70, StartY = 60, EndX = 130, EndY = 95,
                StrokeColor = Color.FromRgb(0, 220, 0), StrokeThickness = 4
            };
            AnnotationItem[] oldAnnotations = { oldAnnotation };
            BitmapSource initialComposite = AnnotationRenderer.RenderLocalComposite(baseClip, null, oldAnnotations);
            var bounds = new PhysicalRect(180, 160, W, H);
            pin = new DirectPinWindow(initialComposite, bounds, export, settings, baseClip, oldAnnotations, null);
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible, 5000, "P2 transparent PinWindow visible");
            PumpUntil(() => pin.RenderedFrameCount > 0, 5000, "P2 transparent PinWindow first rendered frame");
            Pump(250);
            _inputHwnd = pin.Handle;
            EnsureDirect2DOrSkip(pin.IsDirect2DActive, pin.IsGdiFallbackActive, "TestPinWindowP2QuickAnnotateAndTransparentDisplaySta");
            Assert(pin.IsDirect2DActive, $"PinWindow must use Direct2D hardware path, backend='{pin.RendererBackend}', lastError='{pin.RendererLastError}'");

            Assert(pin.Controls.Count == 0, $"PinWindow must keep Controls.Count==0, got {pin.Controls.Count}");
            var menu = GetField<Forms.ContextMenuStrip>(pin, "_contextMenu");
            var firstItem = menu.Items.Count > 1 ? menu.Items[0] as Forms.ToolStripMenuItem : null;
            Assert(firstItem is not null && firstItem.Text == "编辑标注", "Pin context menu first item must be 「编辑标注」");
            var quickItem = menu.Items.OfType<Forms.ToolStripMenuItem>().FirstOrDefault(i => i.Text == "就地快标");
            Assert(quickItem is not null && quickItem.ShortcutKeyDisplayString == "A", "Pin context menu must contain 「就地快标」 with shortcut display A");
            savedRenderer = GetField<Direct2DPinRenderer>(pin, "_renderer");
            Assert(savedRenderer.SourceHasTransparency, "Direct2DPinRenderer.SourceHasTransparency must be true for transparent polygon base");
            byte[] pinBaseBytes = ReadBgra(pin.BaseImage);
            Assert(pinBaseBytes.SequenceEqual(basePx), "PinWindow.BaseImage must preserve original transparent polygon pixels exactly");
            foreach (var (cx, cy) in new[] { (0, 0), (W - 1, 0), (0, H - 1), (W - 1, H - 1) })
                Assert(pinBaseBytes[(cy * W + cx) * 4 + 3] == 0, $"pin.BaseImage corner ({cx},{cy}) must retain Alpha==0 original transparency");
            Console.WriteLine($"  [INFO] Transparent Pin: Controls={pin.Controls.Count}, menu[0]='{firstItem!.Text}', 就地快标 shortcut='{quickItem!.ShortcutKeyDisplayString}', SourceHasTransparency={savedRenderer.SourceHasTransparency}, BaseImage corners Alpha=0, comRefs={pin.LiveComRefCount}, frames={pin.RenderedFrameCount}");

            pin.EnterQuickAnnotateMode();
            Pump(200);
            Assert(pin.IsQuickAnnotating, "EnterQuickAnnotateMode must set IsQuickAnnotating=true");
            bar = pin.QuickAnnotateBarForTest!;
            Assert(bar is not null, "QuickAnnotateBarForTest must be non-null in quick annotate mode");
            IntPtr barHwnd = new System.Windows.Interop.WindowInteropHelper(bar).Handle;
            Assert(barHwnd != IntPtr.Zero && bar!.IsVisible, "quick annotate bar must be shown with real handle");
            Assert(bar!.AnnotationCount == 1 && bar.CanUndo && !bar.CanRedo, $"quick bar initial state must reflect 1 old annotation undoable, count={bar.AnnotationCount}, undo={bar.CanUndo}, redo={bar.CanRedo}");

            bool originalDark = pin.IsDarkTheme;
            Assert(bar.IsDarkTheme == originalDark, "quick bar initial theme must match pin theme");
            pin.RefreshTheme(!originalDark);
            Pump(90);
            Assert(pin.IsDarkTheme == !originalDark && bar.IsDarkTheme == !originalDark, $"pin.RefreshTheme must sync quick bar theme to {!originalDark}");
            pin.RefreshTheme(originalDark);
            Pump(90);
            Assert(pin.IsDarkTheme == originalDark && bar.IsDarkTheme == originalDark, $"pin.RefreshTheme must sync quick bar theme back to {originalDark}");

            pin.InjectKey((Keys)0xBB);
            PumpUntil(() => pin.TargetZoom > 1.10 && pin.CurrentZoom == pin.TargetZoom, 4000, "quick pin zoom + #1 settle");
            pin.InjectKey((Keys)0xBB);
            PumpUntil(() => pin.TargetZoom > 1.25 && pin.CurrentZoom == pin.TargetZoom, 4000, "quick pin zoom + #2 settle");
            double zoom = pin.CurrentZoom;
            Assert(Math.Abs(zoom - 1.12 * 1.12) < 1e-9, $"two + presses must zoom to 1.2544, got {zoom}");
            Assert(pin.WindowPixelWidth == (int)Math.Round(W * zoom) && pin.WindowPixelHeight == (int)Math.Round(H * zoom),
                $"zoomed window size mismatch: {pin.WindowPixelWidth}x{pin.WindowPixelHeight}");
            Console.WriteLine($"  [INFO] Quick annotate entered: barVisible={bar.IsVisible}, theme sync {originalDark}->{!originalDark}->{originalDark}, zoom={zoom:F4}, window={pin.WindowPixelWidth}x{pin.WindowPixelHeight}");

            Color red = PinQuickAnnotateDefaults.QuickColors[0];
            Color yellow = PinQuickAnnotateDefaults.QuickColors[2];
            Color green = PinQuickAnnotateDefaults.QuickColors[3];
            Color orange = PinQuickAnnotateDefaults.QuickColors[1];
            Color blue = PinQuickAnnotateDefaults.QuickColors[4];
            int expectedCount = 1;
            byte[] previousBytes = ReadBgra(pin.CurrentImage);
            System.Drawing.Point ToClient(double lx, double ly) => new((int)Math.Round(lx * zoom), (int)Math.Round(ly * zoom));
            void Approx(double actual, double expected, string what, double tol = 0.9)
            {
                Assert(Math.Abs(actual - expected) <= tol, $"{what}: expected ~{expected:F3} (tol {tol}), got {actual:F3}");
            }
            void DrawStroke(string label, AnnotationToolKind tool, Color color, double thickness, double sx, double sy, double ex, double ey, Action<AnnotationItem> verify)
            {
                pin!.SetQuickAnnotateToolForTest(tool, color, thickness);
                pin.SimulateQuickStrokeForTest(ToClient(sx, sy), ToClient(ex, ey));
                Pump(70);
                expectedCount++;
                Assert(pin.Annotations.Count == expectedCount, $"{label}: annotation count expected {expectedCount}, got {pin.Annotations.Count}");
                AnnotationItem last = pin.Annotations[pin.Annotations.Count - 1];
                Assert(last.Kind == tool, $"{label}: last annotation kind expected {tool}, got {last.Kind}");
                Assert(bar!.ActiveTool == tool && Math.Abs(bar.StrokeThickness - thickness) < 1e-9, $"{label}: quick bar active tool/thickness not synced");
                Assert(bar.AnnotationCount == expectedCount && bar.CanUndo, $"{label}: quick bar count/undo not synced, count={bar.AnnotationCount}, canUndo={bar.CanUndo}");
                verify(last);
                byte[] current = ReadBgra(pin.CurrentImage);
                Assert(!current.SequenceEqual(previousBytes), $"{label}: rendered composite pixels must change after stroke");
                previousBytes = current;
            }

            DrawStroke("Brush", AnnotationToolKind.Brush, red, 4.0, 100, 60, 150, 80, item =>
            {
                var brush = (BrushAnnotation)item;
                Assert(brush.Points.Count >= 2, $"Brush stroke must have polyline points, got {brush.Points.Count}");
                Approx(brush.Points[0].X, 100, "Brush start X"); Approx(brush.Points[0].Y, 60, "Brush start Y");
                Approx(brush.Points[^1].X, 150, "Brush end X"); Approx(brush.Points[^1].Y, 80, "Brush end Y");
                Assert(brush.Points.All(p => p.X >= 0 && p.X <= W && p.Y >= 0 && p.Y <= H), "Brush inverse-mapped points must stay inside base image bounds");
                Assert(brush.StrokeColor == red && Math.Abs(brush.StrokeThickness - 4.0) < 1e-9, "Brush color/thickness must match selection");
            });
            DrawStroke("Highlighter", AnnotationToolKind.Highlighter, yellow, 7.0, 95, 70, 155, 70, item =>
            {
                var hl = (HighlighterAnnotation)item;
                Assert(hl.Points.Count >= 2, $"Highlighter stroke must have points, got {hl.Points.Count}");
                Approx(hl.Points[0].X, 95, "Highlighter start X"); Approx(hl.Points[0].Y, 70, "Highlighter start Y");
                Approx(hl.Points[^1].X, 155, "Highlighter end X"); Approx(hl.Points[^1].Y, 70, "Highlighter end Y");
                Assert(hl.StrokeColor == yellow && Math.Abs(hl.Opacity - 0.42) < 1e-9, "Highlighter color/opacity mismatch");
            });
            DrawStroke("Arrow", AnnotationToolKind.Arrow, red, 4.0, 90, 50, 160, 70, item =>
            {
                var shape = (ShapeAnnotation)item;
                Assert(shape.ShapeKind == AnnotationToolKind.Arrow, $"Arrow ShapeKind mismatch: {shape.ShapeKind}");
                Approx(shape.StartX, 90, "Arrow start X"); Approx(shape.StartY, 50, "Arrow start Y");
                Approx(shape.EndX, 160, "Arrow end X"); Approx(shape.EndY, 70, "Arrow end Y");
                Assert(shape.StrokeColor == red && Math.Abs(shape.StrokeThickness - 4.0) < 1e-9, "Arrow color/thickness mismatch");
            });
            DrawStroke("Rectangle", AnnotationToolKind.Rectangle, green, 2.0, 80, 95, 150, 110, item =>
            {
                var shape = (ShapeAnnotation)item;
                Assert(shape.ShapeKind == AnnotationToolKind.Rectangle, $"Rectangle ShapeKind mismatch: {shape.ShapeKind}");
                Approx(shape.StartX, 80, "Rectangle start X"); Approx(shape.StartY, 95, "Rectangle start Y");
                Approx(shape.EndX, 150, "Rectangle end X"); Approx(shape.EndY, 110, "Rectangle end Y");
                Assert(shape.StrokeColor == green && Math.Abs(shape.StrokeThickness - 2.0) < 1e-9, "Rectangle color/thickness mismatch");
            });
            DrawStroke("NumberMarker#1", AnnotationToolKind.NumberMarker, orange, 4.0, 110, 85, 110, 85, item =>
            {
                var marker = (NumberMarkerAnnotation)item;
                Assert(marker.Number == 1, $"first quick NumberMarker must auto-number 1, got {marker.Number}");
                Approx(marker.X, 110, "Marker#1 X"); Approx(marker.Y, 85, "Marker#1 Y");
                Assert(marker.StrokeColor == orange && Math.Abs(marker.Radius - 14.0) < 1e-9, "Marker#1 color/radius mismatch");
            });
            DrawStroke("NumberMarker#2", AnnotationToolKind.NumberMarker, blue, 4.0, 125, 95, 125, 95, item =>
            {
                var marker = (NumberMarkerAnnotation)item;
                Assert(marker.Number == 2, $"second quick NumberMarker must auto-increment to 2, got {marker.Number}");
                Approx(marker.X, 125, "Marker#2 X"); Approx(marker.Y, 95, "Marker#2 Y");
                Assert(marker.StrokeColor == blue, "Marker#2 color mismatch");
            });
            DrawStroke("Mosaic", AnnotationToolKind.Mosaic, blue, 4.0, 105, 100, 125, 110, item =>
            {
                var mosaic = (MosaicAnnotation)item;
                Assert(mosaic.Points.Count >= 2, $"Mosaic stroke must collect stamps, got {mosaic.Points.Count}");
                Approx(mosaic.Points[0].X, 105, "Mosaic start X"); Approx(mosaic.Points[0].Y, 100, "Mosaic start Y");
                Approx(mosaic.Points[^1].X, 125, "Mosaic end X"); Approx(mosaic.Points[^1].Y, 110, "Mosaic end Y");
                Assert(mosaic.BlockSize == PinQuickAnnotateDefaults.DefaultMosaicBlockSize, $"Mosaic default block size expected {PinQuickAnnotateDefaults.DefaultMosaicBlockSize}, got {mosaic.BlockSize}");
            });
            Assert(expectedCount == 8 && pin.Annotations.OfType<NumberMarkerAnnotation>().Select(m => m.Number).SequenceEqual(new[] { 1, 2 }),
                $"7 quick strokes + 1 old annotation must yield 8 items with markers [1,2], count={pin.Annotations.Count}");
            Assert(pin.Annotations[0].Kind == AnnotationToolKind.Rectangle && pin.Annotations[0].StrokeColor == Color.FromRgb(0, 220, 0), "old initial annotation must remain first in quick item list");
            byte[] finalBytes = ReadBgra(pin.CurrentImage);
            Assert(bar.CanUndo && !bar.CanRedo, "after drawing, quick bar must be CanUndo=true CanRedo=false");
            Console.WriteLine($"  [INFO] Quick strokes at zoom {zoom:F4}: all 6 tools OK, count={pin.Annotations.Count}, markers=[1,2], mapped local coords within tolerance, composite pixels changed per stroke");

            for (int expected = expectedCount - 1; expected >= 0; expected--)
            {
                pin.QuickAnnotateUndo();
                Pump(45);
                Assert(pin.Annotations.Count == expected, $"Undo must step count from {expected + 1} to {expected}, got {pin.Annotations.Count}");
                Assert(bar.AnnotationCount == expected && bar.CanUndo == (expected > 0) && bar.CanRedo, $"Undo bar state mismatch at count={expected}: ui={bar.AnnotationCount}, undo={bar.CanUndo}, redo={bar.CanRedo}");
            }
            byte[] clearedBytes = ReadBgra(pin.CurrentImage);
            Assert(clearedBytes.SequenceEqual(basePx), "undoing through initial old annotation must restore exact transparent baseClip pixels");
            Assert(!bar.CanUndo && bar.CanRedo, "after undo to empty, bar must be CanUndo=false CanRedo=true");
            for (int n = 1; n <= expectedCount; n++)
            {
                pin.QuickAnnotateRedo();
                Pump(45);
                Assert(pin.Annotations.Count == n, $"Redo must step count to {n}, got {pin.Annotations.Count}");
                Assert(bar.AnnotationCount == n && bar.CanUndo && bar.CanRedo == (n < expectedCount), $"Redo bar state mismatch at count={n}: ui={bar.AnnotationCount}, undo={bar.CanUndo}, redo={bar.CanRedo}");
            }
            byte[] redoneBytes = ReadBgra(pin.CurrentImage);
            Assert(redoneBytes.SequenceEqual(finalBytes), "redoing all 8 snapshots must restore exact final composite pixels");
            Assert(!bar.CanRedo && bar.CanUndo, "after redo all, bar must be CanUndo=true CanRedo=false");
            Console.WriteLine("  [INFO] Undo/Redo: 8->0 includes initial old annotation, empty image == clean transparent baseClip bytes, redo 0->8 == exact final bytes; bar gating synced");

            pin.InjectKey(Keys.Escape);
            Pump(220);
            Assert(!pin.IsQuickAnnotating, "Esc must exit quick annotate mode");
            Assert(pin.QuickAnnotateBarForTest is null, "Esc exit must clear QuickAnnotateBarForTest");
            Assert(pin.IsVisible, "Esc in quick annotate mode must NOT close the pin window");
            Assert(!bar.IsVisible, "Esc exit must close quick annotate bar window");
            Assert(pin.Annotations.Count == expectedCount, $"new annotations must persist on pin.Annotations after quick exit, got {pin.Annotations.Count}");
            Assert(ReadBgra(pin.CurrentImage).SequenceEqual(finalBytes), "pin.CurrentImage must keep exact committed quick composite after exit");
            Assert(pin.Annotations.OfType<NumberMarkerAnnotation>().Select(m => m.Number).SequenceEqual(new[] { 1, 2 }), "persisted annotations must keep auto-increment marker numbers [1,2]");
            Assert(savedRenderer.LiveComRefCount > 0, "pin renderer should still be alive while pin visible after quick exit");
            Console.WriteLine($"  [INFO] Esc exit: IsQuickAnnotating={pin.IsQuickAnnotating}, barVisible={bar.IsVisible}, pinVisible={pin.IsVisible}, persistedAnnotations={pin.Annotations.Count}, imageBytesEqual={ReadBgra(pin.CurrentImage).SequenceEqual(finalBytes)}");

            pin.Close();
            pin.Dispose();
            PumpUntil(() => PinWindow.LiveVsyncThreadCount == 0, 5000, "P2 pin close -> vsync threads zero");
            Pump(180);
            Assert(!bar.IsVisible, "quick annotate bar must remain closed after PinWindow close");
            Assert(pin.LiveComRefCount == 0, $"closed pin must report LiveComRefCount==0, got {pin.LiveComRefCount}");
            Assert(savedRenderer.LiveComRefCount == 0, $"saved Direct2DPinRenderer.LiveComRefCount must be 0 after dispose, got {savedRenderer.LiveComRefCount}");
            Assert(PinWindow.LiveVsyncThreadCount == 0, $"PinWindow.LiveVsyncThreadCount must be 0 after dispose, got {PinWindow.LiveVsyncThreadCount}");
            Console.WriteLine($"  [INFO] Pin closed: barVisible={bar.IsVisible}, pin.LiveComRefCount={pin.LiveComRefCount}, renderer.LiveComRefCount={savedRenderer.LiveComRefCount}, LiveVsyncThreadCount={PinWindow.LiveVsyncThreadCount}");
        }
        finally
        {
            try { if (bar is not null && bar.IsVisible) bar.Close(); } catch { }
            try { if (pin is not null) { pin.Close(); pin.Dispose(); } } catch { }
            try { PumpUntil(() => PinWindow.LiveVsyncThreadCount == 0, 3000, "P2 quick cleanup vsync zero"); } catch { }
            Pump(100);
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    // =====================================================================
    // 6) PinWindow：就地快标 -> 全屏二次编辑 -> UpdateDocument 回写闭环 + 资源回收
    // =====================================================================
    private static void TestPinWindowP2QuickToSecondaryEditRoundtripSta()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ZZsnap_P2Roundtrip_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var settings = new AppSettings { DefaultSaveFormat = SaveImageFormat.Png, DefaultSaveDirectory = tempDir };
        IImageExportService export = new ImageExportService();
        DirectPinWindow? pin = null;
        CaptureOverlayWindow? editOverlay = null;
        Direct2DPinRenderer? oldRenderer = null, newRenderer = null;
        try
        {
            const int W = 360, H = 240;
            byte[] basePx = MakePattern(W, H, 11);
            BitmapSource baseImg = BitmapSource.Create(W, H, 96, 96, PixelFormats.Bgra32, null, basePx, W * 4);
            baseImg.Freeze();
            var initialBounds = new PhysicalRect(60, 60, W, H);
            pin = new DirectPinWindow(baseImg, initialBounds, export, settings, baseImg, null, null);
            pin.Show();
            PumpUntil(() => pin.IsHandleCreated && pin.IsVisible, 5000, "P2 roundtrip PinWindow visible");
            PumpUntil(() => pin.RenderedFrameCount > 0, 5000, "P2 roundtrip PinWindow first frame");
            Pump(250);
            _inputHwnd = pin.Handle;
            oldRenderer = GetField<Direct2DPinRenderer>(pin, "_renderer");

            pin.EnterQuickAnnotateMode();
            Pump(180);
            Assert(pin.IsQuickAnnotating && pin.QuickAnnotateBarForTest is not null, "roundtrip: quick mode must be active with bar");
            Color red = PinQuickAnnotateDefaults.DefaultColor;
            pin.SetQuickAnnotateToolForTest(AnnotationToolKind.Arrow, red, 4.0);
            pin.SimulateQuickStrokeForTest(new System.Drawing.Point(90, 60), new System.Drawing.Point(180, 110));
            Pump(70);
            Assert(pin.Annotations.Count == 1, $"roundtrip: Arrow stroke must yield count=1, got {pin.Annotations.Count}");
            pin.SetQuickAnnotateToolForTest(AnnotationToolKind.NumberMarker, red, 4.0);
            pin.SimulateQuickStrokeForTest(new System.Drawing.Point(140, 160), new System.Drawing.Point(140, 160));
            Pump(80);
            Assert(pin.Annotations.Count == 2, $"roundtrip: NumberMarker must yield count=2, got {pin.Annotations.Count}");
            var quickMarker = pin.Annotations[1] as NumberMarkerAnnotation;
            Assert(quickMarker is not null && quickMarker.Number == 1 && Math.Abs(quickMarker.X - 140) < 1e-9 && Math.Abs(quickMarker.Y - 160) < 1e-9,
                "roundtrip: quick NumberMarker must be number=1 at local (140,160)");
            pin.InjectKey(Keys.Escape);
            Pump(220);
            Assert(!pin.IsQuickAnnotating && pin.IsVisible && pin.Annotations.Count == 2, "roundtrip: Esc exits quick mode keeping pin visible with 2 persisted annotations");
            Assert(pin.BaseImage is not null && ReadBgra(pin.BaseImage).SequenceEqual(basePx), "roundtrip: pin.BaseImage must remain clean original base after quick editing");
            var arrowLocal = pin.Annotations[0] as ShapeAnnotation;
            Assert(arrowLocal is not null && arrowLocal.ShapeKind == AnnotationToolKind.Arrow, "roundtrip: first persisted annotation must be Arrow ShapeAnnotation");
            Assert(Math.Abs(arrowLocal!.StartX - 90) < 1e-9 && Math.Abs(arrowLocal.StartY - 60) < 1e-9 && Math.Abs(arrowLocal.EndX - 180) < 1e-9 && Math.Abs(arrowLocal.EndY - 110) < 1e-9,
                $"roundtrip: persisted arrow local coords mismatch: ({arrowLocal.StartX},{arrowLocal.StartY})->({arrowLocal.EndX},{arrowLocal.EndY})");

            PhysicalRect pinBounds = pin.CurrentVirtualPhysicalBounds;
            Assert(pinBounds.Width == W && pinBounds.Height == H, $"roundtrip: current pin bounds expected {W}x{H}, got {pinBounds}");
            int pinOriginX = pinBounds.X, pinOriginY = pinBounds.Y;
            BitmapSource cleanBase = pin.BaseImage!;
            IReadOnlyList<AnnotationItem> persisted = pin.Annotations;
            var virtualBounds = new PhysicalRect(0, 0, 1280, 800);
            var monitors = new[] { new MonitorInfo("P2_ROUNDTRIP", virtualBounds, 1.0, 1.0, true) };
            CapturedDesktop editDesktop = AnnotationRenderer.CreateSyntheticPinEditDesktop(cleanBase, virtualBounds, pinBounds, monitors);
            editOverlay = CaptureOverlayWindow.CreateForPinEdit(editDesktop, pinBounds, cleanBase, persisted, new ScreenCaptureService(), new WindowDetectorService(), export, settings);
            ShowAndPump(editOverlay);
            CaptureOverlayWindow.TestModifiersResolver = () => ModifierKeys.None;
            var editEngine = GetField<AnnotationEngine>(editOverlay, "_engine");
            Assert(editEngine.Items.Count == 2, $"roundtrip: secondary editor must load both quick annotations, got {editEngine.Items.Count}");
            var editArrow = editEngine.Items[0] as ShapeAnnotation;
            Assert(editArrow is not null && editArrow.ShapeKind == AnnotationToolKind.Arrow, "roundtrip: secondary editor item[0] must be Arrow");
            Assert(Math.Abs(editArrow!.StartX - (pinOriginX + 90)) < 1e-6 && Math.Abs(editArrow.StartY - (pinOriginY + 60)) < 1e-6 &&
                   Math.Abs(editArrow.EndX - (pinOriginX + 180)) < 1e-6 && Math.Abs(editArrow.EndY - (pinOriginY + 110)) < 1e-6,
                $"roundtrip: secondary editor Arrow must be translated +pin origin ({pinOriginX},{pinOriginY}), got ({editArrow.StartX},{editArrow.StartY})->({editArrow.EndX},{editArrow.EndY})");
            var editMarker = editEngine.Items[1] as NumberMarkerAnnotation;
            Assert(editMarker is not null && editMarker.Number == 1 && Math.Abs(editMarker.X - (pinOriginX + 140)) < 1e-6 && Math.Abs(editMarker.Y - (pinOriginY + 160)) < 1e-6,
                "roundtrip: secondary editor must load NumberMarker #1 at pin origin + local (140,160)");
            Console.WriteLine($"  [INFO] Roundtrip load: quick=2 -> secondary engine items={editEngine.Items.Count}, arrow translated by pin origin ({pinOriginX},{pinOriginY}), marker#1 loaded");

            WpfKey(editOverlay, Key.D1);
            Pump(70);
            double rectX0 = pinOriginX + 70, rectY0 = pinOriginY + 70, rectX1 = pinOriginX + 180, rectY1 = pinOriginY + 130;
            CanvasDrag(editOverlay, rectX0, rectY0, rectX1, rectY1, steps: 12);
            Pump(150);
            Assert(editEngine.Items.Count == 3, $"roundtrip: appending Rectangle in secondary editor must yield 3 items, got {editEngine.Items.Count}");
            var editRect = editEngine.Items[2] as ShapeAnnotation;
            Assert(editRect is not null && editRect.ShapeKind == AnnotationToolKind.Rectangle, "roundtrip: appended item must be Rectangle ShapeAnnotation");
            Assert(Math.Abs(editRect!.StartX - rectX0) <= 1.0 && Math.Abs(editRect.StartY - rectY0) <= 1.0 && Math.Abs(editRect.EndX - rectX1) <= 1.0 && Math.Abs(editRect.EndY - rectY1) <= 1.0,
                $"roundtrip: appended rectangle desktop coords expected ({rectX0},{rectY0})->({rectX1},{rectY1}), got ({editRect.StartX},{editRect.StartY})->({editRect.EndX},{editRect.EndY})");
            Assert(editOverlay.CompleteButton is not null && editOverlay.CompleteButton.IsVisible, "roundtrip: secondary editor Complete/Update button must be visible");
            ClickButtonViaAutomation(editOverlay.CompleteButton!);
            PumpUntil(() => editOverlay.Result.Action == CaptureResultAction.PinEditApplied, 5000, "roundtrip secondary editor -> PinEditApplied");
            Pump(120);
            Assert(editOverlay.Result.Action == CaptureResultAction.PinEditApplied, $"roundtrip: secondary editor must produce PinEditApplied, got {editOverlay.Result.Action}");
            Assert(editOverlay.Result.BaseImage is not null && editOverlay.Result.FinalImage is not null && editOverlay.Result.LocalAnnotations is not null,
                "roundtrip: PinEditApplied result must include BaseImage, FinalImage and LocalAnnotations");
            var result = editOverlay.Result;
            Assert(result.LocalAnnotations!.Count == 3, $"roundtrip: result must contain 3 local annotations, got {result.LocalAnnotations.Count}");
            var resRect = result.LocalAnnotations[2] as ShapeAnnotation;
            Assert(resRect is not null && resRect.ShapeKind == AnnotationToolKind.Rectangle &&
                   Math.Abs(resRect.StartX - 70) <= 1.0 && Math.Abs(resRect.StartY - 70) <= 1.0 && Math.Abs(resRect.EndX - 180) <= 1.0 && Math.Abs(resRect.EndY - 130) <= 1.0,
                $"roundtrip: result rectangle must be local (70,70)->(180,130) with 1px tolerance, got ({resRect?.StartX},{resRect?.StartY})->({resRect?.EndX},{resRect?.EndY})");
            byte[] overlayExpectedBytes = ReadBgra(AnnotationRenderer.RenderOnBaseBitmap(result.BaseImage!, result.LocalAnnotations));
            Assert(ReadBgra(result.FinalImage!).SequenceEqual(overlayExpectedBytes), "roundtrip: editor result FinalImage must equal freshly rendered base+3 local annotations");
            Console.WriteLine($"  [INFO] Roundtrip secondary edit: appended Rectangle desktop=({editRect.StartX:F2},{editRect.StartY:F2})->({editRect.EndX:F2},{editRect.EndY:F2}), result local rect=({resRect!.StartX:F2},{resRect.StartY:F2})->({resRect.EndX:F2},{resRect.EndY:F2}), localAnnotations=3, Action={result.Action}");

            pin.UpdateDocument(result.BaseImage!, result.LocalAnnotations, result.FinalImage!);
            Pump(220);
            Assert(pin.Annotations.Count == 3, $"roundtrip: UpdateDocument must apply 3 annotations, got {pin.Annotations.Count}");
            Assert(pin.Annotations[0] is ShapeAnnotation a0 && a0.ShapeKind == AnnotationToolKind.Arrow &&
                   Math.Abs(a0.StartX - 90) <= 1e-6 && Math.Abs(a0.StartY - 60) <= 1e-6 && Math.Abs(a0.EndX - 180) <= 1e-6 && Math.Abs(a0.EndY - 110) <= 1e-6,
                "roundtrip: updated pin must keep original quick Arrow in local coords");
            Assert(pin.Annotations[1] is NumberMarkerAnnotation m1 && m1.Number == 1 && Math.Abs(m1.X - 140) <= 1e-6 && Math.Abs(m1.Y - 160) <= 1e-6,
                "roundtrip: updated pin must keep quick NumberMarker #1 in local coords");
            byte[] pinBytes = ReadBgra(pin.CurrentImage);
            Assert(pinBytes.SequenceEqual(ReadBgra(result.FinalImage!)), "roundtrip: pin.CurrentImage must exactly match secondary editor FinalImage after UpdateDocument");
            byte[] freshBytes = ReadBgra(AnnotationRenderer.RenderOnBaseBitmap(pin.BaseImage!, pin.Annotations));
            Assert(freshBytes.SequenceEqual(pinBytes), "roundtrip: fresh RenderOnBaseBitmap(pin.BaseImage, pin.Annotations) must equal updated pin pixels");
            Assert(ReadBgra(pin.BaseImage!).SequenceEqual(basePx), "roundtrip: BaseImage must stay original clean base after UpdateDocument");
            newRenderer = GetField<Direct2DPinRenderer>(pin, "_renderer");
            Assert(!ReferenceEquals(newRenderer, oldRenderer), "roundtrip: UpdateDocument must build a fresh renderer");
            Assert(oldRenderer.LiveComRefCount == 0, $"roundtrip: old renderer COM refs must be released after UpdateDocument, got {oldRenderer.LiveComRefCount}");
            Assert(newRenderer.LiveComRefCount > 0 && pin.LiveComRefCount > 0, $"roundtrip: new renderer must hold live COM refs, new={newRenderer.LiveComRefCount}, pin={pin.LiveComRefCount}");
            Console.WriteLine($"  [INFO] Roundtrip writeback: pin.Annotations={pin.Annotations.Count} [Arrow,NumberMarker#1,Rectangle], CurrentImage==FinalImage bytes, freshRender==CurrentImage, oldRenderer.ComRefs={oldRenderer.LiveComRefCount}, newRenderer.ComRefs={newRenderer.LiveComRefCount}");

            CloseOverlaySafe(editOverlay);
            editOverlay = null;
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            pin.Close();
            pin.Dispose();
            PumpUntil(() => PinWindow.LiveVsyncThreadCount == 0, 5000, "roundtrip pin close -> vsync zero");
            Pump(180);
            Assert(newRenderer.LiveComRefCount == 0, $"roundtrip: new renderer ComRefs must be 0 after pin close, got {newRenderer.LiveComRefCount}");
            Assert(oldRenderer.LiveComRefCount == 0, $"roundtrip: old renderer ComRefs must remain 0, got {oldRenderer.LiveComRefCount}");
            Assert(pin.LiveComRefCount == 0, $"roundtrip: pin.LiveComRefCount must be 0 after close, got {pin.LiveComRefCount}");
            Assert(PinWindow.LiveVsyncThreadCount == 0, $"roundtrip: PinWindow.LiveVsyncThreadCount must be 0 after all closed, got {PinWindow.LiveVsyncThreadCount}");
            Console.WriteLine($"  [INFO] Roundtrip cleanup: pin.LiveComRefCount={pin.LiveComRefCount}, oldRenderer={oldRenderer.LiveComRefCount}, newRenderer={newRenderer.LiveComRefCount}, PinWindow.LiveVsyncThreadCount={PinWindow.LiveVsyncThreadCount}");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CaptureOverlayWindow.TestModifiersResolver = null;
            if (editOverlay is not null) { try { CloseOverlaySafe(editOverlay); } catch { } }
            try { if (pin is not null) { pin.Close(); pin.Dispose(); } } catch { }
            try { PumpUntil(() => PinWindow.LiveVsyncThreadCount == 0, 3000, "P2 roundtrip cleanup vsync zero"); } catch { }
            Pump(100);
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }
}
