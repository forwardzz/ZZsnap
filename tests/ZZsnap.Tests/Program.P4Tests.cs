using System.Globalization;
using System.IO;
using System.Windows.Input;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;
using ZZsnap.UI;
using Color = System.Windows.Media.Color;
using FlowDirection = System.Windows.FlowDirection;
using FontFamily = System.Windows.Media.FontFamily;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace ZZsnap.Tests;

internal static partial class Program
{
    // =====================================================================
    // P4: 几何标注（矩形 / 椭圆 / 箭头）点击选中、二次编辑 + Icon-A 图标替换
    // =====================================================================

    private static bool P4Near(double a, double b, double eps = 1e-6) => Math.Abs(a - b) <= eps;

    private static ShapeAnnotation P4Shape(AnnotationToolKind kind, double x1, double y1, double x2, double y2, Color? color = null, double thickness = 3.0)
    {
        return new ShapeAnnotation
        {
            ShapeKind = kind,
            StartX = x1,
            StartY = y1,
            EndX = x2,
            EndY = y2,
            StrokeColor = color ?? Color.FromRgb(0xFB, 0x38, 0x38),
            StrokeThickness = thickness
        };
    }

    private static void P4AssertBounds(ShapeAnnotation s, double l, double t, double r, double b, string what, double eps = 1e-6)
    {
        double minX = Math.Min(s.StartX, s.EndX), maxX = Math.Max(s.StartX, s.EndX);
        double minY = Math.Min(s.StartY, s.EndY), maxY = Math.Max(s.StartY, s.EndY);
        Assert(P4Near(minX, l, eps) && P4Near(minY, t, eps) && P4Near(maxX, r, eps) && P4Near(maxY, b, eps),
            $"{what}: expected bounds ({l:F3},{t:F3})-({r:F3},{b:F3}), got ({minX:F3},{minY:F3})-({maxX:F3},{maxY:F3})");
    }

    private static ShapeAnnotation? P4HitPoint(AnnotationItem[] items, double x, double y, double tol = 8.0) =>
        AnnotationRenderer.HitTestShape(items, new Point(x, y), tol);

    private static void TestP4ShapeHitTestBorderVsHollow()
    {
        const double tol = 8.0;

        // ---------- 1) 矩形：边框 / 容差带命中，内部空白不吞点 ----------
        var rect = P4Shape(AnnotationToolKind.Rectangle, 100, 100, 300, 200);
        var rectItems = new AnnotationItem[] { rect };
        Assert(P4HitPoint(rectItems, 200, 100, tol)?.Id == rect.Id, "矩形上边框线应命中");
        Assert(P4HitPoint(rectItems, 300, 150, tol)?.Id == rect.Id, "矩形右边框线应命中");
        Assert(P4HitPoint(rectItems, 200, 200, tol)?.Id == rect.Id, "矩形下边框线应命中");
        Assert(P4HitPoint(rectItems, 100, 150, tol)?.Id == rect.Id, "矩形左边框线应命中");
        Assert(P4HitPoint(rectItems, 200, 104, tol)?.Id == rect.Id, "矩形上边框容差带内(4px)应命中");
        Assert(P4HitPoint(rectItems, 200, 108, tol)?.Id == rect.Id, "矩形上边框容差带边界(8px)应命中");
        Assert(P4HitPoint(rectItems, 200, 92, tol)?.Id == rect.Id, "矩形外侧容差带边界(8px)应命中");
        Assert(P4HitPoint(rectItems, 200, 91, tol) is null, "矩形外侧超出容差带(9px)不应命中");
        Assert(P4HitPoint(rectItems, 200, 109, tol) is null, "矩形内部空白区(距上边 9px)不应命中");
        Assert(P4HitPoint(rectItems, 200, 150, tol) is null, "矩形正中心空白区不应吞点");
        Assert(P4HitPoint(rectItems, 116, 116, tol) is null, "矩形内部大面积空白区域不应命中");
        // 极细矩形（宽 <= 2*tol）：外扩矩形内可命中（含正中心）
        var thinRect = P4Shape(AnnotationToolKind.Rectangle, 100, 100, 112, 200);
        var thinItems = new AnnotationItem[] { thinRect };
        Assert(P4HitPoint(thinItems, 106, 150, tol)?.Id == thinRect.Id, "极细矩形(宽12<=2*tol)中心应可命中");
        Assert(P4HitPoint(thinItems, 95, 150, tol)?.Id == thinRect.Id, "极细矩形(宽12)外扩矩形内应命中");
        Assert(P4HitPoint(thinItems, 90, 150, tol) is null, "极细矩形(宽12)外扩矩形外(10px)不应命中");
        var flatRect = P4Shape(AnnotationToolKind.Rectangle, 100, 100, 300, 108);
        var flatItems = new AnnotationItem[] { flatRect };
        Assert(P4HitPoint(flatItems, 200, 104, tol)?.Id == flatRect.Id, "极扁矩形(高8<=2*tol)中心应可命中");
        Assert(P4HitPoint(flatItems, 200, 95, tol)?.Id == flatRect.Id, "极扁矩形(高8)外扩矩形内应命中");
        Assert(P4HitPoint(flatItems, 200, 90, tol) is null, "极扁矩形(高8)外扩矩形外不应命中");
        Console.WriteLine("  [INFO] Rect hit-test: 4 borders + tolerance band hit; hollow center null; thin/flat rects hit inside expanded bounds");

        // ---------- 2) 椭圆：轮廓线命中，正中心空白返回 null，极扁椭圆外扩命中 ----------
        var ellipse = P4Shape(AnnotationToolKind.Ellipse, 200, 140, 400, 260); // cx=300, cy=200, rx=100, ry=60
        var ellipseItems = new AnnotationItem[] { ellipse };
        Assert(P4HitPoint(ellipseItems, 400, 200, tol)?.Id == ellipse.Id, "椭圆右周线应命中");
        Assert(P4HitPoint(ellipseItems, 300, 140, tol)?.Id == ellipse.Id, "椭圆上周线应命中");
        Assert(P4HitPoint(ellipseItems, 300, 260, tol)?.Id == ellipse.Id, "椭圆下周线应命中");
        Assert(P4HitPoint(ellipseItems, 405, 200, tol)?.Id == ellipse.Id, "椭圆外侧容差带内(5px)应命中");
        Assert(P4HitPoint(ellipseItems, 409, 200, tol) is null, "椭圆外侧超出容差带(9px)不应命中");
        Assert(P4HitPoint(ellipseItems, 300, 200, tol) is null, "椭圆正中心空白区不应命中");
        Assert(P4HitPoint(ellipseItems, 300, 150, tol) is null, "椭圆内部(上侧 50px)空白区不应命中");
        var flatEllipse = P4Shape(AnnotationToolKind.Ellipse, 160, 160, 400, 172); // rx=120, ry=6 <= tol
        var flatEllipseItems = new AnnotationItem[] { flatEllipse };
        Assert(P4HitPoint(flatEllipseItems, 280, 166, tol)?.Id == flatEllipse.Id, "极扁椭圆(ry6<=tol)正中心应可命中");
        Assert(P4HitPoint(flatEllipseItems, 280, 177, tol)?.Id == flatEllipse.Id, "极扁椭圆外扩椭圆内(11px)应命中");
        Assert(P4HitPoint(flatEllipseItems, 280, 181, tol) is null, "极扁椭圆外扩椭圆外(15px)不应命中");
        Console.WriteLine("  [INFO] Ellipse hit-test: contour + tolerance hit; hollow center null; flat ellipse hit inside expanded ellipse");

        // ---------- 3) 箭头：箭身 / 尖端翼片区 / 远离 ----------
        var arrow = P4Shape(AnnotationToolKind.Arrow, 100, 100, 300, 100);
        var arrowItems = new AnnotationItem[] { arrow };
        Assert(P4HitPoint(arrowItems, 200, 100, tol)?.Id == arrow.Id, "箭身线段中心应命中");
        Assert(P4HitPoint(arrowItems, 200, 105, tol)?.Id == arrow.Id, "箭身容差带内(5px)应命中");
        Assert(P4HitPoint(arrowItems, 200, 110, tol) is null, "箭身外(10px)不应命中");
        Assert(P4HitPoint(arrowItems, 312, 100, tol)?.Id == arrow.Id, "箭头尖端延长线放宽区(12px)应命中");
        Assert(P4HitPoint(arrowItems, 306, 110, tol)?.Id == arrow.Id, "箭头尖端翼片区(距尖端约11.7px/距箭身约11.7px>tol 8，靠翼片放宽区 tol+max(4,thickness)=12 命中)应命中");
        Assert(P4HitPoint(arrowItems, 315, 100, tol) is null, "箭头尖端放宽区外(15px)不应命中");
        Assert(P4HitPoint(arrowItems, 310, 120, tol) is null, "远离箭身与翼片区不应命中");
        Assert(P4HitPoint(arrowItems, 200, 130, tol) is null, "远离箭身(30px)不应命中");
        Console.WriteLine("  [INFO] Arrow hit-test: shaft hit; tip wing zone relaxed hit; far body null");

        // ---------- 4) 逆序 z-order：后绘制者在重叠边框处优先命中 ----------
        var rectA = P4Shape(AnnotationToolKind.Rectangle, 100, 100, 300, 200);
        var rectB = P4Shape(AnnotationToolKind.Rectangle, 300, 120, 450, 300);
        ShapeAnnotation? top = AnnotationRenderer.HitTestShape(new AnnotationItem[] { rectA, rectB }, new Point(300, 150), 4.0);
        Assert(top?.Id == rectB.Id, $"重叠边框处后绘制的 rectB 应优先命中，got {top?.Id}");
        ShapeAnnotation? reversed = AnnotationRenderer.HitTestShape(new AnnotationItem[] { rectB, rectA }, new Point(300, 150), 4.0);
        Assert(reversed?.Id == rectA.Id, $"逆序时后绘制的 rectA 应优先命中，got {reversed?.Id}");
        // 非几何标注与无效点安全跳过
        var marker = new NumberMarkerAnnotation { X = 300, Y = 150, Number = 1 };
        ShapeAnnotation? skipped = AnnotationRenderer.HitTestShape(new AnnotationItem[] { rectA, marker }, new Point(300, 150), 4.0);
        Assert(skipped?.Id == rectA.Id, "非 ShapeAnnotation 应被跳过，仍命中下方 rectA");
        Assert(AnnotationRenderer.HitTestShape(new AnnotationItem[] { rectA }, new Point(double.NaN, 150), 4.0) is null, "NaN 命中点应安全返回 null");
        Console.WriteLine("  [INFO] Z-order: later-drawn rect wins on overlapping borders; reversed order flips winner; non-shape items skipped");
    }

    private static void TestP4ShapeHandlesAndResizeGeometry()
    {
        // ---------- 1) 手柄点：矩形 / 椭圆 8 个顺时针 NW..W；箭头 2 个端点 ----------
        Point[] expectedBox =
        {
            new(100, 120), new(200, 120), new(300, 120), new(300, 160),
            new(300, 200), new(200, 200), new(100, 200), new(100, 160)
        };
        var rect = P4Shape(AnnotationToolKind.Rectangle, 100, 120, 300, 200);
        var ellipse = P4Shape(AnnotationToolKind.Ellipse, 300, 200, 100, 120); // 反向拖拽建立，需归一化
        foreach ((ShapeAnnotation boxShape, string label) in new[] { (rect, "矩形"), (ellipse, "椭圆") })
        {
            Point[] handles = AnnotationRenderer.GetShapeHandleImagePoints(boxShape);
            Assert(handles.Length == 8, $"{label}应返回 8 个手柄，got {handles.Length}");
            for (int i = 0; i < 8; i++)
                Assert(P4Near(handles[i].X, expectedBox[i].X) && P4Near(handles[i].Y, expectedBox[i].Y),
                    $"{label}手柄[{i}] 期望 ({expectedBox[i].X},{expectedBox[i].Y})，got ({handles[i].X},{handles[i].Y})");
        }
        // 顺时针检查：NW→N→NE→E→SE→S→SW→W
        Point[] boxHandles = AnnotationRenderer.GetShapeHandleImagePoints(rect);
        Assert(boxHandles[0].X == 100 && boxHandles[0].Y == 120 && boxHandles[2].X == 300 && boxHandles[2].Y == 120 && boxHandles[4].X == 300 && boxHandles[4].Y == 200 && boxHandles[6].X == 100 && boxHandles[6].Y == 200, "矩形四角手柄必须为 NW(0)/NE(2)/SE(4)/SW(6)");
        var arrow = P4Shape(AnnotationToolKind.Arrow, 50, 60, 250, 180);
        Point[] arrowHandles = AnnotationRenderer.GetShapeHandleImagePoints(arrow);
        Assert(arrowHandles.Length == 2 && P4Near(arrowHandles[0].X, 50) && P4Near(arrowHandles[0].Y, 60) && P4Near(arrowHandles[1].X, 250) && P4Near(arrowHandles[1].Y, 180),
            $"箭头应返回 2 个端点 (Start, End)，got {arrowHandles.Length} 个");

        // ---------- 2) HitTestShapeHandle：最近手柄命中 / 超出半径返回 -1 ----------
        Assert(AnnotationRenderer.HitTestShapeHandle(rect, new Point(302, 121), 9.0) == 2, "靠近 NE 手柄应命中索引 2");
        Assert(AnnotationRenderer.HitTestShapeHandle(rect, new Point(298, 202), 9.0) == 4, "靠近 SE 手柄应命中索引 4");
        Assert(AnnotationRenderer.HitTestShapeHandle(rect, new Point(200, 160), 9.0) == -1, "矩形中心距所有手柄超半径应返回 -1");
        Assert(AnnotationRenderer.HitTestShapeHandle(rect, new Point(106, 126), 9.0) == 0, "NW 附近最近手柄应为索引 0");
        Assert(AnnotationRenderer.HitTestShapeHandle(rect, new Point(330, 200), 9.0) == -1, "超出命中半径(30px)应返回 -1");
        Assert(AnnotationRenderer.HitTestShapeHandle(arrow, new Point(252, 181), 9.0) == 1, "靠近箭头终点应命中索引 1");
        Assert(AnnotationRenderer.HitTestShapeHandle(arrow, new Point(51, 61), 9.0) == 0, "靠近箭头起点应命中索引 0");
        Assert(AnnotationRenderer.HitTestShapeHandle(arrow, new Point(150, 120), 9.0) == -1, "箭头中点无手柄应返回 -1");
        // 自定义半径：两点都在半径内时取最近
        Assert(AnnotationRenderer.HitTestShapeHandle(rect, new Point(104, 124), 12.0) == 0, "自定义半径 12 最近仍为索引 0");
        Assert(AnnotationRenderer.HitTestShapeHandle(rect, new Point(100, 120), 0.5) == 0, "与手柄完全重合的点在半径 0.5 内应命中索引 0");

        // ---------- 3) ResizeShapeByHandle：矩形 ----------
        Color custom = Color.FromRgb(0x38, 0x94, 0xE4);
        var rectOrig = P4Shape(AnnotationToolKind.Rectangle, 100, 120, 300, 200, custom, 5.5);
        Guid rectId = rectOrig.Id;
        ShapeAnnotation rSE = AnnotationRenderer.ResizeShapeByHandle(rectOrig, 4, new Point(360, 260), false);
        Assert(!ReferenceEquals(rSE, rectOrig), "Resize 应返回新实例而不是修改 original");
        P4AssertBounds(rectOrig, 100, 120, 300, 200, "Resize 不得修改 original");
        Assert(rectOrig.EndX == 300 && rectOrig.EndY == 200 && rectOrig.StartX == 100 && rectOrig.StartY == 120, "original 坐标必须保持原值");
        P4AssertBounds(rSE, 100, 120, 360, 260, "拖 SE(4)");
        Assert(rSE.Id == rectId && rSE.ShapeKind == AnnotationToolKind.Rectangle && rSE.StrokeColor == custom && P4Near(rSE.StrokeThickness, 5.5), "Resize 结果必须保留 Id/ShapeKind/StrokeColor/StrokeThickness");
        P4AssertBounds(AnnotationRenderer.ResizeShapeByHandle(rectOrig, 0, new Point(60, 80), false), 60, 80, 300, 200, "拖 NW(0)");
        P4AssertBounds(AnnotationRenderer.ResizeShapeByHandle(rectOrig, 3, new Point(340, 170), false), 100, 120, 340, 200, "拖 E(3)");
        P4AssertBounds(AnnotationRenderer.ResizeShapeByHandle(rectOrig, 5, new Point(200, 250), false), 100, 120, 300, 250, "拖 S(5)");
        P4AssertBounds(AnnotationRenderer.ResizeShapeByHandle(rectOrig, 1, new Point(200, 90), false), 100, 90, 300, 200, "拖 N(1)");
        P4AssertBounds(AnnotationRenderer.ResizeShapeByHandle(rectOrig, 7, new Point(40, 160), false), 40, 120, 300, 200, "拖 W(7)");
        P4AssertBounds(AnnotationRenderer.ResizeShapeByHandle(rectOrig, 2, new Point(330, 90), false), 100, 90, 330, 200, "拖 NE(2)");
        P4AssertBounds(AnnotationRenderer.ResizeShapeByHandle(rectOrig, 6, new Point(40, 230), false), 40, 120, 300, 230, "拖 SW(6)");
        // 跨过对边：自然翻转并归一化
        ShapeAnnotation rFlip = AnnotationRenderer.ResizeShapeByHandle(rectOrig, 4, new Point(50, 60), false);
        P4AssertBounds(rFlip, 50, 60, 100, 120, "SE 跨过对边翻转归一化");
        ShapeAnnotation rFlipW = AnnotationRenderer.ResizeShapeByHandle(rectOrig, 7, new Point(420, 160), false);
        P4AssertBounds(rFlipW, 300, 120, 420, 200, "W 跨过右边翻转归一化（以右边为锚，新左=300、新右=420）");
        // constrainShift=true 拖四角：正方形
        var squareBase = P4Shape(AnnotationToolKind.Rectangle, 100, 100, 300, 200); // 200x100
        ShapeAnnotation sqSE = AnnotationRenderer.ResizeShapeByHandle(squareBase, 4, new Point(320, 340), true);
        P4AssertBounds(sqSE, 100, 100, 340, 340, "矩形 Shift 拖 SE 变正方");
        Assert(P4Near(Math.Abs(sqSE.EndX - sqSE.StartX), Math.Abs(sqSE.EndY - sqSE.StartY)), $"矩形 Shift 拖角必须为严格正方形，got {Math.Abs(sqSE.EndX - sqSE.StartX)}x{Math.Abs(sqSE.EndY - sqSE.StartY)}");
        ShapeAnnotation sqNW = AnnotationRenderer.ResizeShapeByHandle(squareBase, 0, new Point(40, 150), true);
        Assert(P4Near(Math.Abs(sqNW.EndX - sqNW.StartX), Math.Abs(sqNW.EndY - sqNW.StartY)), "矩形 Shift 拖 NW 必须为严格正方形");
        P4AssertBounds(sqNW, 40, -60, 300, 200, "矩形 Shift 拖 NW 以 SE 为锚取最大边 260");
        // constrainShift=true 拖边中点：只改单向尺寸（不强制正方）
        ShapeAnnotation sqE = AnnotationRenderer.ResizeShapeByHandle(squareBase, 3, new Point(360, 150), true);
        P4AssertBounds(sqE, 100, 100, 360, 200, "矩形 Shift 拖边中点 E 仅改宽度");
        // 椭圆：Shift 拖四角：正圆
        var ellipseBase = P4Shape(AnnotationToolKind.Ellipse, 100, 100, 300, 200);
        ShapeAnnotation circleSE = AnnotationRenderer.ResizeShapeByHandle(ellipseBase, 4, new Point(350, 220), true);
        P4AssertBounds(circleSE, 100, 100, 350, 350, "椭圆 Shift 拖 SE 变正圆");
        Assert(P4Near(circleSE.EndX - circleSE.StartX, circleSE.EndY - circleSE.StartY), "椭圆 Shift 拖角必须为严格正圆（等宽高）");
        ShapeAnnotation circleNW = AnnotationRenderer.ResizeShapeByHandle(ellipseBase, 0, new Point(30, 60), true);
        Assert(P4Near(circleNW.EndX - circleNW.StartX, circleNW.EndY - circleNW.StartY), "椭圆 Shift 拖 NW 必须为严格正圆");

        // ---------- 4) ResizeShapeByHandle：箭头 ----------
        var arrowOrig = P4Shape(AnnotationToolKind.Arrow, 100, 200, 300, 200, custom, 3.0);
        ShapeAnnotation aStart = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 0, new Point(60, 150), false);
        Assert(P4Near(aStart.StartX, 60) && P4Near(aStart.StartY, 150) && P4Near(aStart.EndX, 300) && P4Near(aStart.EndY, 200), $"拖 Start(0) 只改起点，got ({aStart.StartX},{aStart.StartY})->({aStart.EndX},{aStart.EndY})");
        Assert(aStart.Id == arrowOrig.Id && aStart.StrokeColor == custom, "箭头 Resize 必须保留 Id 与样式");
        Assert(P4Near(arrowOrig.StartX, 100) && P4Near(arrowOrig.StartY, 200), "箭头 Resize 不得修改 original");
        ShapeAnnotation aEnd = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(420, 260), false);
        Assert(P4Near(aEnd.StartX, 100) && P4Near(aEnd.StartY, 200) && P4Near(aEnd.EndX, 420) && P4Near(aEnd.EndY, 260), "拖 End(1) 只改终点");
        // Shift 吸附 45° 整数倍并保持长度：水平(0°)
        ShapeAnnotation aSnap0 = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(300, 160), true);
        double lenRaw0 = Math.Sqrt(200.0 * 200.0 + 40.0 * 40.0);
        Assert(P4Near(aSnap0.EndY, 200, 1e-6) && P4Near(aSnap0.EndX - aSnap0.StartX, lenRaw0, 1e-6), $"Shift 拖箭头 End 应吸附至水平 0° 并保持长度 {lenRaw0:F4}，got end=({aSnap0.EndX:F4},{aSnap0.EndY:F4})");
        // Shift 吸附 -45°（dx>0, dy<0）
        ShapeAnnotation aSnap45 = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(250, 90), true);
        double lenRaw45 = Math.Sqrt(150.0 * 150.0 + 110.0 * 110.0);
        double adx = aSnap45.EndX - aSnap45.StartX, ady = aSnap45.EndY - aSnap45.StartY;
        Assert(P4Near(adx, -ady, 1e-6) && adx > 0 && ady < 0, $"Shift 拖箭头 End 应吸附至 -45° (dx=-dy>0)，got dx={adx:F4}, dy={ady:F4}");
        Assert(P4Near(Math.Sqrt(adx * adx + ady * ady), lenRaw45, 1e-6), $"Shift 吸附必须保持长度 {lenRaw45:F4}，got {Math.Sqrt(adx * adx + ady * ady):F4}");
        // Shift 吸附垂直（-90°）
        ShapeAnnotation aSnap90 = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(90, 0), true);
        double lenRaw90 = Math.Sqrt(10.0 * 10.0 + 200.0 * 200.0);
        Assert(P4Near(aSnap90.EndX, 100, 1e-6) && P4Near(aSnap90.EndY, 200 - lenRaw90, 1e-6), $"Shift 拖箭头 End 应吸附至垂直 -90° 并保持长度 {lenRaw90:F4}，got end=({aSnap90.EndX:F4},{aSnap90.EndY:F4})");
        // Shift 拖起点吸附：Start -> (150, 300)? anchor=End(300,200); dx=-150, dy=100 => angle ~146° → 135° (dx<0, dy>0) 且保持长度
        ShapeAnnotation aSnapStart = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 0, new Point(150, 300), true);
        double sdx = aSnapStart.StartX - aSnapStart.EndX, sdy = aSnapStart.StartY - aSnapStart.EndY;
        Assert(sdx < 0 && sdy > 0 && P4Near(sdx, -sdy, 1e-6), $"Shift 拖箭头 Start 应吸附至 135° 方向 (dx=-dy<0)，got dx={sdx:F4}, dy={sdy:F4}");
        Assert(P4Near(Math.Sqrt(sdx * sdx + sdy * sdy), Math.Sqrt(150.0 * 150.0 + 100.0 * 100.0), 1e-6), "Shift 拖 Start 必须保持原拖动长度");
        // 最小长度 4px：短于最小长度沿拖动方向延长；零长度沿用原方向
        ShapeAnnotation aMin = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(101, 200), false);
        Assert(P4Near(aMin.EndX, 104) && P4Near(aMin.EndY, 200), $"箭头长度低于最小 4px 应沿原方向延长到 4px，got ({aMin.EndX},{aMin.EndY})");
        ShapeAnnotation aMinZero = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(100, 200), false);
        Assert(P4Near(aMinZero.EndX, 104) && P4Near(aMinZero.EndY, 200), $"箭头拖到与起点重合时沿用原方向保持最小长度 4px，got ({aMinZero.EndX},{aMinZero.EndY})");
        ShapeAnnotation aMinStart = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 0, new Point(299, 200), false);
        Assert(P4Near(aMinStart.StartX, 296) && P4Near(aMinStart.StartY, 200), $"拖箭头 Start 低于最小长度应沿反向延长，got ({aMinStart.StartX},{aMinStart.StartY})");

        // ---------- 5) clampBounds：严格不越界且维持最小有效尺寸 ----------
        var bounds = new PhysicalRect(50, 50, 300, 200); // Left=50, Top=50, Right=350, Bottom=250
        ShapeAnnotation clampedSE = AnnotationRenderer.ResizeShapeByHandle(rectOrig, 4, new Point(500, 400), false, bounds);
        P4AssertBounds(clampedSE, 100, 120, 350, 250, "SE 拖出 clampBounds 应钳制到边界");
        ShapeAnnotation clampedNW = AnnotationRenderer.ResizeShapeByHandle(rectOrig, 0, new Point(0, 0), false, bounds);
        P4AssertBounds(clampedNW, 50, 50, 300, 200, "NW 拖出 clampBounds 应钳制到边界");
        // 压到最小尺寸 2px：不越界且宽度/高度 >= 2
        ShapeAnnotation minClamped = AnnotationRenderer.ResizeShapeByHandle(rectOrig, 4, new Point(99, 99), false, bounds);
        P4AssertBounds(minClamped, 98, 99, 100, 120, "SE 压到最小尺寸应维持宽 2px 有效尺寸且高不变");
        // 锚点本身在 clampBounds 外时也不越界
        var rectLow = P4Shape(AnnotationToolKind.Rectangle, 10, 10, 60, 60);
        var highBounds = new PhysicalRect(20, 20, 200, 200); // Left=20, Top=20, Right=220, Bottom=220
        ShapeAnnotation clampedLow = AnnotationRenderer.ResizeShapeByHandle(rectLow, 4, new Point(10, 10), false, highBounds);
        P4AssertBounds(clampedLow, 20, 20, 22, 22, "锚点在 bounds 外时应钳入并维持最小 2px");
        ShapeAnnotation clampedEllipse = AnnotationRenderer.ResizeShapeByHandle(ellipseBase, 4, new Point(999, 999), false, bounds);
        P4AssertBounds(clampedEllipse, 100, 100, 350, 250, "椭圆 SE 拖出 clampBounds 应钳制");
        ShapeAnnotation clampedEllipseFlip = AnnotationRenderer.ResizeShapeByHandle(ellipseBase, 4, new Point(50, 50), false, bounds);
        P4AssertBounds(clampedEllipseFlip, 50, 50, 100, 100, "椭圆 SE 跨过 NW 翻转并钳制在 bounds 内");
        // 箭头 clampBounds：终点钳入边界；低于最小长度时沿方向补足且不越界
        var arrowClampBounds = new PhysicalRect(0, 0, 300, 200);
        ShapeAnnotation aClamp = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(500, 300), false, arrowClampBounds);
        Assert(P4Near(aClamp.EndX, 300) && P4Near(aClamp.EndY, 200) && P4Near(aClamp.StartX, 100) && P4Near(aClamp.StartY, 200), $"箭头 End 拖出 bounds 应钳制到 (300,200)，got ({aClamp.EndX},{aClamp.EndY})");
        ShapeAnnotation aClampMin = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(101, 200), false, arrowClampBounds);
        Assert(P4Near(aClampMin.EndX, 104) && P4Near(aClampMin.EndY, 200), "箭头在 bounds 内仍维持最小长度 4px");
        ShapeAnnotation aClampShift = AnnotationRenderer.ResizeShapeByHandle(arrowOrig, 1, new Point(500, 160), true, arrowClampBounds);
        Assert(aClampShift.EndX >= 0 && aClampShift.EndX <= 300 && aClampShift.EndY >= 0 && aClampShift.EndY <= 200, $"箭头 Shift+clamp 不得越界，got ({aClampShift.EndX},{aClampShift.EndY})");
        Assert(P4Near(aClampShift.EndY, 200, 1e-6) && P4Near(aClampShift.EndX, 300, 1e-6), $"箭头 Shift 吸附水平后钳制到右边界 (300,200)，got ({aClampShift.EndX},{aClampShift.EndY})");
        // 矩形/椭圆 Shift + clamp：最终宽高不越界且为正方形/正圆（锚点在内部足够空间）
        var interiorBounds = new PhysicalRect(0, 0, 500, 500);
        ShapeAnnotation sqClamped = AnnotationRenderer.ResizeShapeByHandle(squareBase, 4, new Point(320, 340), true, interiorBounds);
        P4AssertBounds(sqClamped, 100, 100, 340, 340, "矩形 Shift+clamp（内部）保持正方形且在 bounds 内");

        // ---------- 6) MoveShapeByDelta：宽高不变；贴边只限位不挤压 ----------
        ShapeAnnotation moved = AnnotationRenderer.MoveShapeByDelta(rectOrig, 50, -20);
        P4AssertBounds(moved, 150, 100, 350, 180, "平移 (50,-20)");
        Assert(P4Near(moved.EndX - moved.StartX, rectOrig.EndX - rectOrig.StartX) && P4Near(moved.EndY - moved.StartY, rectOrig.EndY - rectOrig.StartY), "平移后宽高必须完全不变");
        Assert(moved.Id == rectId && moved.StrokeColor == custom && P4Near(moved.StrokeThickness, 5.5), "平移必须保留 Id 与样式");
        P4AssertBounds(rectOrig, 100, 120, 300, 200, "Move 不得修改 original");
        var moveBounds = new PhysicalRect(0, 0, 500, 300); // Right=500, Bottom=300
        ShapeAnnotation movedClampR = AnnotationRenderer.MoveShapeByDelta(rectOrig, 1000, 1000, moveBounds);
        P4AssertBounds(movedClampR, 300, 220, 500, 300, "平移贴右/下边只限位");
        Assert(P4Near(movedClampR.EndX - movedClampR.StartX, 200) && P4Near(movedClampR.EndY - movedClampR.StartY, 80), "贴边限位不得挤压宽高");
        ShapeAnnotation movedClampL = AnnotationRenderer.MoveShapeByDelta(rectOrig, -1000, -1000, moveBounds);
        P4AssertBounds(movedClampL, 0, 0, 200, 80, "平移贴左/上边只限位");
        Assert(P4Near(movedClampL.EndX - movedClampL.StartX, 200) && P4Near(movedClampL.EndY - movedClampL.StartY, 80), "贴左/上边限位不得挤压宽高");
        ShapeAnnotation arrowMoved = AnnotationRenderer.MoveShapeByDelta(arrowOrig, 30, 40);
        Assert(P4Near(arrowMoved.StartX, 130) && P4Near(arrowMoved.StartY, 240) && P4Near(arrowMoved.EndX, 330) && P4Near(arrowMoved.EndY, 240), $"箭头整体平移后两点同移：got ({arrowMoved.StartX},{arrowMoved.StartY})->({arrowMoved.EndX},{arrowMoved.EndY})");
        P4AssertBounds(arrowOrig, 100, 200, 300, 200, "箭头 Move 不得修改 original");
        var arrowMoveBounds = new PhysicalRect(0, 0, 300, 220);
        ShapeAnnotation arrowMovedClamp = AnnotationRenderer.MoveShapeByDelta(arrowOrig, 80, 80, arrowMoveBounds);
        Assert(P4Near(arrowMovedClamp.StartX, 100) && P4Near(arrowMovedClamp.StartY, 220) && P4Near(arrowMovedClamp.EndX, 300) && P4Near(arrowMovedClamp.EndY, 220), $"箭头平移贴边只限位保持长度：got ({arrowMovedClamp.StartX},{arrowMovedClamp.StartY})->({arrowMovedClamp.EndX},{arrowMovedClamp.EndY})");
        // 用于后续无关断言的保留项：大小比较半径 0.5 对完全重合点应命中
        Console.WriteLine("  [INFO] Handles: 8 clockwise NW..W for rect/ellipse, 2 endpoints for arrow; HitTestShapeHandle nearest/-1; resize/flip/shift-square-circle/arrow-45°/min-length/clamp/move all verified");
    }
    private static void TestP4OverlayShapeEditingWorkflowSta()
    {
        CapturedDesktop desktop = P3CreateDesktop(1280, 720);
        var settings = new AppSettings { ThemeMode = AppThemeMode.Dark };
        CaptureOverlayWindow? overlay = null;
        try
        {
            overlay = ShowOverlay(desktop, settings);
            object o = overlay;
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            EnsureForeground(hwnd);
            AnnotationEngine engine = GetField<AnnotationEngine>(o, "_engine");
            Color sky = Color.FromRgb(0x38, 0x94, 0xE4);
            Color defaultRed = Color.FromRgb(0xFB, 0x38, 0x38);

            // 选区建立（与既有 STA 测试相同的真实拖拽路径）
            CanvasDrag(overlay, 40, 40, 1240, 500, steps: 12);
            Pump(180);
            Assert(GetField<object>(o, "_state").ToString() == "Selected", "workflow: drag select should enter Selected");

            // ---------- 1) 画矩形：行为 A 画完自动选中，并带默认样式 ----------
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D1);
            Pump(100);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Rectangle", "key 1 should activate Rectangle tool");
            CanvasDrag(overlay, 160, 120, 420, 300, steps: 10);
            Pump(150);
            Assert(engine.Items.Count == 1 && engine.Items[0] is ShapeAnnotation, $"draw rect should commit 1 ShapeAnnotation, count={engine.Items.Count}");
            var rect0 = (ShapeAnnotation)engine.Items[0];
            Guid rectId = rect0.Id;
            Assert(rect0.ShapeKind == AnnotationToolKind.Rectangle, $"committed shape kind should be Rectangle, got {rect0.ShapeKind}");
            P4AssertBounds(rect0, 160, 120, 420, 300, "真实拖拽矩形几何", 0.05);
            Assert(overlay.SelectedShapeIdForTest == rectId, $"行为 A：画完矩形应自动选中，Selected={overlay.SelectedShapeIdForTest}, expect={rectId}");
            Assert(rect0.StrokeColor == defaultRed && Math.Abs(rect0.StrokeThickness - 3.0) < 1e-9, $"新矩形应使用默认样式红/#FB3838+3.0，got {rect0.StrokeColor} / {rect0.StrokeThickness}");
            Assert(overlay.ToolbarCard.Visibility == Visibility.Visible && overlay.OptionsCard.Visibility == Visibility.Visible, "绘制状态应显示底部工具栏与选项栏");
            Console.WriteLine($"  [INFO] Draw rect auto-selected: id={rectId}, bounds=({rect0.StartX:F2},{rect0.StartY:F2})-({rect0.EndX:F2},{rect0.EndY:F2}), color={rect0.StrokeColor}, thickness={rect0.StrokeThickness}");

            // ---------- 2) 缩放手柄 SE(4)：独立撤销 / 重做步 ----------
            Assert(overlay.ResizeSelectedShapeHandleForTest(4, new Point(500, 360)), "ResizeSelectedShapeHandleForTest(SE) 应返回 true");
            Pump(80);
            var rect1 = (ShapeAnnotation)engine.Items[0];
            Assert(engine.Items.Count == 1 && rect1.Id == rectId, "缩放后图形 Id 与数量不变");
            P4AssertBounds(rect1, 160, 120, 500, 360, "Resize SE→(500,360)", 1e-6);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 160, 120, 420, 300, "Ctrl+Z 撤销缩放", 0.05);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 160, 120, 500, 360, "Ctrl+Y 重做缩放", 1e-6);
            Assert(overlay.SelectedShapeIdForTest == rectId, "缩放撤销/重做后选中仍指向同一矩形");
            Console.WriteLine("  [INFO] Resize SE step: (160,120)-(420,300) -> (160,120)-(500,360); Ctrl+Z / Ctrl+Y round-trip ok");

            // ---------- 3) 平移：独立撤销 / 重做步 ----------
            Assert(overlay.MoveSelectedShapeByDeltaForTest(30, 20), "MoveSelectedShapeByDeltaForTest 应返回 true");
            Pump(80);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 190, 140, 530, 380, "Move (30,20)", 1e-6);
            var movedShape = (ShapeAnnotation)engine.Items[0];
            Assert(P4Near(movedShape.EndX - movedShape.StartX, 340) && P4Near(movedShape.EndY - movedShape.StartY, 240), "平移后宽高保持不变 340x240");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 160, 120, 500, 360, "Ctrl+Z 撤销平移", 1e-6);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 190, 140, 530, 380, "Ctrl+Y 重做平移", 1e-6);
            Console.WriteLine("  [INFO] Move (30,20) step: (160,120)-(500,360) -> (190,140)-(530,380), size unchanged 340x240; Ctrl+Z / Ctrl+Y round-trip ok");

            // ---------- 4) 样式实时修改：颜色 + 线宽同步选项栏，独立撤销步且同值 no-op 不推历史 ----------
            Assert(overlay.ApplyStyleToSelectedShapeForTest(sky, 5.5), "ApplyStyleToSelectedShapeForTest 应返回 true");
            Pump(100);
            var styledShape = (ShapeAnnotation)engine.Items[0];
            Assert(styledShape.Id == rectId && styledShape.StrokeColor == sky && Math.Abs(styledShape.StrokeThickness - 5.5) < 1e-9, $"样式应实时更新为 #3894E4/5.5，got {styledShape.StrokeColor}/{styledShape.StrokeThickness}");
            P4AssertBounds(styledShape, 190, 140, 530, 380, "样式修改不得改变几何", 1e-6);
            Assert(GetField<int>(o, "_colorIndex") == 13, $"颜色索引应同步到 13(天蓝 #3894E4)，got {GetField<int>(o, "_colorIndex")}");
            Assert(GetField<int>(o, "_sizeIndex") == 2, $"线宽索引应同步到 2(5.5)，got {GetField<int>(o, "_sizeIndex")}");
            Assert(overlay.CurrentColorPreview.Background is SolidColorBrush previewBrush && previewBrush.Color == sky, $"CurrentColorPreview 应同步为 #3894E4，got {(overlay.CurrentColorPreview.Background as SolidColorBrush)?.Color}");
            var colorButtons = GetField<List<System.Windows.Controls.Button>>(o, "_colorButtons");
            var sizeButtons = GetField<List<System.Windows.Controls.Button>>(o, "_sizeButtons");
            Assert(colorButtons.Count == 16 && colorButtons[13].Tag as string == "Active" && colorButtons[10].Tag as string == "Normal", "色块选中标签应切到索引 13");
            Assert(sizeButtons.Count == 3 && sizeButtons[2].Tag as string == "Active" && sizeButtons[1].Tag as string == "Normal", "线宽选中标签应切到索引 2");
            // 相同样式重复应用应为 no-op（不产生额外撤销步）
            Assert(overlay.ApplyStyleToSelectedShapeForTest(sky, 5.5), "同值样式应用应安全返回 true");
            Pump(60);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            var styleUndo = (ShapeAnnotation)engine.Items[0];
            Assert(styleUndo.StrokeColor == defaultRed && Math.Abs(styleUndo.StrokeThickness - 3.0) < 1e-9, $"Ctrl+Z 应一步撤销样式回默认红 3.0（同值 no-op 不额外推历史），got {styleUndo.StrokeColor}/{styleUndo.StrokeThickness}");
            P4AssertBounds(styleUndo, 190, 140, 530, 380, "撤销样式后保留平移几何", 1e-6);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            var styleRedo = (ShapeAnnotation)engine.Items[0];
            Assert(styleRedo.StrokeColor == sky && Math.Abs(styleRedo.StrokeThickness - 5.5) < 1e-9, "Ctrl+Y 重做样式回到 #3894E4/5.5");
            Console.WriteLine("  [INFO] Style step: #FB3838/3.0 -> #3894E4/5.5, colorIndex=13 sizeIndex=2, preview+swatch tags synced; Ctrl+Z reverts one step, Ctrl+Y redoes");

            // ---------- 5) 删除：清空选中；撤销恢复最新几何/样式且选择保持空；重做/撤销往返 ----------
            Assert(overlay.DeleteSelectedShapeForTest(), "DeleteSelectedShapeForTest 应返回 true");
            Pump(100);
            Assert(engine.Items.Count == 0, $"删除后 items 应清空，count={engine.Items.Count}");
            Assert(overlay.SelectedShapeIdForTest is null, $"删除后 SelectedShapeIdForTest 应自动清空，got {overlay.SelectedShapeIdForTest}");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            Assert(engine.Items.Count == 1, $"Ctrl+Z 撤销删除应恢复 1 个图形，count={engine.Items.Count}");
            var restored = (ShapeAnnotation)engine.Items[0];
            Assert(restored.Id == rectId && restored.StrokeColor == sky && Math.Abs(restored.StrokeThickness - 5.5) < 1e-9, "撤销删除应恢复最新样式 #3894E4/5.5 与原 Id");
            P4AssertBounds(restored, 190, 140, 530, 380, "撤销删除应恢复最新平移几何", 1e-6);
            Assert(overlay.SelectedShapeIdForTest is null, "撤销删除后选择保持为空（不悬空也不自动重选）");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            Assert(engine.Items.Count == 0, "Ctrl+Y 重做删除应再次清空 items");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            Assert(engine.Items.Count == 1, "再次 Ctrl+Z 撤销删除应恢复图形");
            Console.WriteLine("  [INFO] Delete step: cleared selection; Ctrl+Z restored latest geometry/style with same Id; redo/undo cycle stable");

            // ---------- 6) 关闭工具后点击选中 + 逐级撤销（样式→平移→缩放→创建） ----------
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D1);
            Pump(120);
            Assert(GetField<object>(o, "_activeTool").ToString() == "None" && GetField<object>(o, "_state").ToString() == "Selected", $"再次按 1 应关闭工具回到 Selected/None，got tool={GetField<object>(o, "_activeTool")}, state={GetField<object>(o, "_state")}");
            Assert(overlay.SelectedShapeIdForTest is null, "关闭工具应重置编辑选中态");
            overlay.SelectShapeForTest(rectId);
            Pump(100);
            Assert(overlay.SelectedShapeIdForTest == rectId, $"SelectShapeForTest(rectId) 应选中矩形，got {overlay.SelectedShapeIdForTest}");
            Assert(overlay.OptionsCard.Visibility == Visibility.Visible, "无工具选中图形时应显示二次编辑选项栏");
            Assert(GetField<int>(o, "_colorIndex") == 13 && GetField<int>(o, "_sizeIndex") == 2, "选中图形后选项栏索引应同步为该图形当前样式");
            // 逐级撤销：1) 样式 → 平移 → 缩放 → 创建（自动清空选中）
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            var u1 = (ShapeAnnotation)engine.Items[0];
            Assert(u1.StrokeColor == defaultRed && Math.Abs(u1.StrokeThickness - 3.0) < 1e-9, $"撤销#1 应回退样式，got {u1.StrokeColor}/{u1.StrokeThickness}");
            P4AssertBounds(u1, 190, 140, 530, 380, "撤销#1 保留平移几何", 1e-6);
            Assert(overlay.SelectedShapeIdForTest == rectId, "撤销样式后图形仍存在，选中保持");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 160, 120, 500, 360, "撤销#2 应回退平移", 1e-6);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 160, 120, 420, 300, "撤销#3 应回退缩放到初始几何", 0.05);
            Assert(overlay.SelectedShapeIdForTest == rectId, "撤销缩放后图形仍存在，选中保持");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(130);
            Assert(engine.Items.Count == 0, $"撤销#4 应把刚创建的图形撤掉，count={engine.Items.Count}");
            Assert(overlay.SelectedShapeIdForTest is null, $"OnEngineChanged：撤销掉创建图形后 SelectedShapeIdForTest 必须自动清空，got {overlay.SelectedShapeIdForTest}");
            Assert(overlay.OptionsCard.Visibility == Visibility.Collapsed, "图形被撤销后二次编辑选项栏应收起");
            Console.WriteLine("  [INFO] Ctrl+Z x4: style -> move -> resize -> creation removed; OnEngineChanged cleared SelectedShapeIdForTest");
            // 逐步重做：恢复创建(原始几何红) → 平移 → 样式 → 平移+样式
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            Assert(engine.Items.Count == 1 && overlay.SelectedShapeIdForTest is null, "Ctrl+Y#1 恢复创建后 count=1 且不自动选中");
            var r1 = (ShapeAnnotation)engine.Items[0];
            Assert(r1.Id == rectId && r1.StrokeColor == defaultRed, "Ctrl+Y#1 恢复的矩形应保留原 Id 与默认红色");
            P4AssertBounds(r1, 160, 120, 420, 300, "Ctrl+Y#1 恢复创建时的初始几何", 0.05);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            P4AssertBounds((ShapeAnnotation)engine.Items[0], 160, 120, 500, 360, "Ctrl+Y#2 重做缩放", 1e-6);
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            var r3 = (ShapeAnnotation)engine.Items[0];
            P4AssertBounds(r3, 190, 140, 530, 380, "Ctrl+Y#3 重做平移", 1e-6);
            Assert(r3.StrokeColor == defaultRed && Math.Abs(r3.StrokeThickness - 3.0) < 1e-9, "Ctrl+Y#3 时样式尚未重做（红色 3.0）");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(130);
            var r4 = (ShapeAnnotation)engine.Items[0];
            Assert(r4.StrokeColor == sky && Math.Abs(r4.StrokeThickness - 5.5) < 1e-9, "Ctrl+Y#4 重做样式回到 #3894E4/5.5");
            P4AssertBounds(r4, 190, 140, 530, 380, "Ctrl+Y#4 保留平移几何", 1e-6);
            Assert(overlay.SelectedShapeIdForTest is null, "重做恢复图形时选择保持为空");
            Console.WriteLine("  [INFO] Ctrl+Y x4: creation -> resize -> move -> style all restored step-by-step");

            // ---------- 7) 椭圆：行为 A 自动选中 + 缩放手柄 + 平移 ----------
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D2);
            Pump(100);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Ellipse", "key 2 should activate Ellipse tool");
            CanvasDrag(overlay, 700, 120, 1000, 300, steps: 10);
            Pump(150);
            Assert(engine.Items.Count == 2 && engine.Items[1] is ShapeAnnotation, $"draw ellipse should leave 2 shapes, count={engine.Items.Count}");
            var ellipse0 = (ShapeAnnotation)engine.Items[1];
            Guid ellipseId = ellipse0.Id;
            Assert(ellipse0.ShapeKind == AnnotationToolKind.Ellipse, $"new shape should be Ellipse, got {ellipse0.ShapeKind}");
            P4AssertBounds(ellipse0, 700, 120, 1000, 300, "真实拖拽椭圆几何", 0.05);
            Assert(overlay.SelectedShapeIdForTest == ellipseId, $"行为 A：画完椭圆应自动选中，got {overlay.SelectedShapeIdForTest}");
            Assert(overlay.ResizeSelectedShapeHandleForTest(4, new Point(1040, 340)), "椭圆 SE(4) 缩放应返回 true");
            Pump(80);
            P4AssertBounds((ShapeAnnotation)engine.Items[1], 700, 120, 1040, 340, "椭圆 Resize SE→(1040,340)", 1e-6);
            Assert(overlay.MoveSelectedShapeByDeltaForTest(-20, 15), "椭圆平移应返回 true");
            Pump(80);
            var ellipse2 = (ShapeAnnotation)engine.Items[1];
            Assert(ellipse2.Id == ellipseId && ellipse2.ShapeKind == AnnotationToolKind.Ellipse, "椭圆缩放/平移保留 Id 与类型");
            P4AssertBounds(ellipse2, 680, 135, 1020, 355, "椭圆 Move(-20,15)", 1e-6);
            Assert(P4Near(ellipse2.EndX - ellipse2.StartX, 340) && P4Near(ellipse2.EndY - ellipse2.StartY, 220), "椭圆平移后宽高不变 340x220");
            Console.WriteLine($"  [INFO] Ellipse workflow: auto-selected id={ellipseId}; resize SE→(1040,340); move(-20,15) → (680,135)-(1020,355)");

            // ---------- 8) 箭头：行为 A 自动选中 + 端点手柄(End=1) + 平移 ----------
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D3);
            Pump(100);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Arrow", "key 3 should activate Arrow tool");
            CanvasDrag(overlay, 620, 360, 900, 440, steps: 10);
            Pump(150);
            Assert(engine.Items.Count == 3 && engine.Items[2] is ShapeAnnotation, $"draw arrow should leave 3 shapes, count={engine.Items.Count}");
            var arrow0 = (ShapeAnnotation)engine.Items[2];
            Guid arrowId = arrow0.Id;
            Assert(arrow0.ShapeKind == AnnotationToolKind.Arrow, $"new shape should be Arrow, got {arrow0.ShapeKind}");
            Assert(P4Near(arrow0.StartX, 620, 0.05) && P4Near(arrow0.StartY, 360, 0.05) && P4Near(arrow0.EndX, 900, 0.05) && P4Near(arrow0.EndY, 440, 0.05), $"真实拖拽箭头端点应为 (620,360)→(900,440)，got ({arrow0.StartX:F2},{arrow0.StartY:F2})→({arrow0.EndX:F2},{arrow0.EndY:F2})");
            Assert(overlay.SelectedShapeIdForTest == arrowId, $"行为 A：画完箭头应自动选中，got {overlay.SelectedShapeIdForTest}");
            Assert(overlay.ResizeSelectedShapeHandleForTest(1, new Point(980, 460)), "箭头 End(1) 手柄缩放应返回 true");
            Pump(80);
            var arrow1 = (ShapeAnnotation)engine.Items[2];
            Assert(P4Near(arrow1.StartX, 620, 0.05) && P4Near(arrow1.StartY, 360, 0.05) && P4Near(arrow1.EndX, 980, 0.05) && P4Near(arrow1.EndY, 460, 0.05), $"拖箭头 End 应只改终点，got ({arrow1.StartX:F2},{arrow1.StartY:F2})→({arrow1.EndX:F2},{arrow1.EndY:F2})");
            Assert(overlay.MoveSelectedShapeByDeltaForTest(10, -20), "箭头平移应返回 true");
            Pump(80);
            var arrow2 = (ShapeAnnotation)engine.Items[2];
            Assert(arrow2.Id == arrowId && arrow2.ShapeKind == AnnotationToolKind.Arrow, "箭头缩放/平移保留 Id 与类型");
            Assert(P4Near(arrow2.StartX, 630) && P4Near(arrow2.StartY, 340) && P4Near(arrow2.EndX, 990) && P4Near(arrow2.EndY, 440), $"箭头 Move(10,-20) 后端点应为 (630,340)→(990,440)，got ({arrow2.StartX},{arrow2.StartY})→({arrow2.EndX},{arrow2.EndY})");
            Console.WriteLine($"  [INFO] Arrow workflow: auto-selected id={arrowId}; resize End→(980,460); move(10,-20) → (630,340)→(990,440)");

            // ---------- 9) SelectShapeForTest 切换 / 不存在 Id / null 均行为正确 ----------
            overlay.SelectShapeForTest(ellipseId);
            Pump(60);
            Assert(overlay.SelectedShapeIdForTest == ellipseId, "SelectShapeForTest(ellipseId) 应切换选中到椭圆");
            overlay.SelectShapeForTest(arrowId);
            Pump(60);
            Assert(overlay.SelectedShapeIdForTest == arrowId, "SelectShapeForTest(arrowId) 应切换选中到箭头");
            overlay.SelectShapeForTest(Guid.NewGuid());
            Pump(60);
            Assert(overlay.SelectedShapeIdForTest is null, "SelectShapeForTest(不存在 id) 应安全清空选中");
            overlay.SelectShapeForTest(arrowId);
            Pump(60);
            Assert(overlay.SelectedShapeIdForTest == arrowId, "再次选中箭头应成功");
            overlay.SelectShapeForTest(null);
            Pump(60);
            Assert(overlay.SelectedShapeIdForTest is null, "SelectShapeForTest(null) 应清空选中");
            Console.WriteLine("  [INFO] SelectShapeForTest: switch ellipse↔arrow, nonexistent id clears, null clears");

            // ---------- 10) Esc：先取消选中，再按一次才取消截屏关窗（不触发真实系统退出） ----------
            overlay.SelectShapeForTest(ellipseId);
            Pump(60);
            Assert(overlay.SelectedShapeIdForTest == ellipseId, "Esc 前应已选中椭圆");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Escape);
            Pump(120);
            Assert(overlay.SelectedShapeIdForTest is null, $"第一次 Esc 应只取消选中，got {overlay.SelectedShapeIdForTest}");
            Assert(!GetField<bool>(o, "_finalized"), "第一次 Esc 不应结束截屏 (_finalized 保持 false)");
            Assert(!GetField<bool>(o, "_closed") && overlay.IsLoaded, "第一次 Esc 不应关闭窗口");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Escape);
            Pump(180);
            Assert(GetField<bool>(o, "_finalized") && GetField<bool>(o, "_closed"), "第二次 Esc 应走 ExitCancelled：_finalized=true 且 _closed=true");
            Assert(overlay.Result.Action == CaptureResultAction.Cancelled, $"第二次 Esc 的 Result.Action 应为 Cancelled，got {overlay.Result.Action}");
            Assert(!overlay.IsLoaded, "第二次 Esc 后窗口应已关闭（IsLoaded=false，未触发真实系统退出）");
            Console.WriteLine("  [INFO] Esc: first clears selection only (still open); second cancels capture and closes window with Result=Cancelled");
        }
        finally
        {
            CaptureOverlayWindow.TestModifiersResolver = null;
            CloseOverlaySafe(overlay);
        }
    }

    private static ushort P4U16(byte[] b, int off) => (ushort)(b[off] | (b[off + 1] << 8));
    private static uint P4U32(byte[] b, int off) => (uint)(b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24));
    private static int P4I32(byte[] b, int off) => b[off] | (b[off + 1] << 8) | (b[off + 2] << 16) | (b[off + 3] << 24);

    private static void TestP4IconAAssetVerification()
    {
        // ---------- 1) 读取嵌入资源原始 ICO 字节 ----------
        byte[] ico;
        using (Stream? stream = typeof(AppIconProvider).Assembly.GetManifestResourceStream(AppIconProvider.IconResourceName))
        {
            Assert(stream is not null, $"嵌入资源 {AppIconProvider.IconResourceName} 必须存在");
            using var ms = new MemoryStream();
            stream!.CopyTo(ms);
            ico = ms.ToArray();
        }
        Assert(ico.Length > 6 && ico[0] == 0 && ico[1] == 0 && ico[2] == 1 && ico[3] == 0, "ICO 必须以合法 ICONDIR 头 (00 00 01 00) 开头");
        int count = P4U16(ico, 4);
        Assert(count == 7, $"Icon-A 应恰好包含 7 帧，got {count}");

        var frames = new List<(int W, int H, int Bpp, int Size, int Offset)>();
        for (int i = 0; i < count; i++)
        {
            int e = 6 + i * 16;
            int w = ico[e] == 0 ? 256 : ico[e];
            int h = ico[e + 1] == 0 ? 256 : ico[e + 1];
            int bpp = P4U16(ico, e + 6);
            int size = (int)P4U32(ico, e + 8);
            int offset = (int)P4U32(ico, e + 12);
            Assert(w == h, $"第 {i} 帧应正方形，got {w}x{h}");
            Assert(bpp == 32, $"第 {i} 帧 ({w}px) 应为 32bpp，got {bpp}");
            Assert(size > 0 && offset >= 6 + count * 16 && offset + size <= ico.Length, $"第 {i} 帧数据区间非法: off={offset}, size={size}, total={ico.Length}");
            frames.Add((w, h, bpp, size, offset));
        }
        int[] expectedSizes = { 16, 24, 32, 48, 64, 128, 256 };
        int[] actualSizes = frames.Select(f => f.W).OrderBy(v => v).ToArray();
        Assert(actualSizes.SequenceEqual(expectedSizes), $"Icon-A 帧尺寸集合应为 16,24,32,48,64,128,256，got {string.Join(",", actualSizes)}");
        Assert(frames.All(f => f.W == 256 || f.W <= 128), "帧尺寸集合应含 256 且其余 <=128");

        // ---------- 2) DIB 帧（16..128）：BITMAPINFOHEADER 校验 + 四角 alpha==0 ----------
        int dibChecked = 0;
        foreach (var f in frames.Where(f => f.W != 256))
        {
            int o = f.Offset;
            int biSize = P4I32(ico, o);
            int biWidth = P4I32(ico, o + 4);
            int biHeight = P4I32(ico, o + 8);
            int biPlanes = P4U16(ico, o + 12);
            int biBitCount = P4U16(ico, o + 14);
            Assert(biSize == 40, $"DIB 帧 {f.W}px biSize 应为 40，got {biSize}");
            Assert(biWidth == f.W && biHeight == f.H * 2, $"DIB 帧 {f.W}px 头应为 biWidth={f.W}, biHeight={f.H * 2}（含 AND mask），got {biWidth}x{biHeight}");
            Assert(biPlanes == 1 && biBitCount == 32, $"DIB 帧 {f.W}px 应为 planes=1, 32bpp，got {biPlanes}/{biBitCount}");
            int pixelBase = o + 40;
            int stride = f.W * 4;
            Assert(pixelBase + stride * f.H <= ico.Length, "DIB 像素数据不得越界");
            (int X, int Y, string Name)[] corners = { (0, 0, "左下"), (f.W - 1, 0, "右下"), (0, f.H - 1, "左上"), (f.W - 1, f.H - 1, "右上") };
            foreach (var c in corners)
            {
                int alpha = ico[pixelBase + c.Y * stride + c.X * 4 + 3];
                Assert(alpha == 0, $"DIB 帧 {f.W}px {c.Name}角 alpha 必须为 0（完全透明），got {alpha}");
            }
            int centerAlpha = ico[pixelBase + (f.H / 2) * stride + (f.W / 2) * 4 + 3];
            Assert(centerAlpha > 0, $"DIB 帧 {f.W}px 中心像素应不透明，alpha={centerAlpha}");
            dibChecked++;
        }
        Assert(dibChecked == 6, $"应有 6 个 DIB 帧（16..128），got {dibChecked}");

        // ---------- 3) 256px PNG 帧：解码校验尺寸与四角 alpha==0 ----------
        var pngFrame = frames.First(f => f.W == 256);
        byte[] pngBytes = new byte[pngFrame.Size];
        Buffer.BlockCopy(ico, pngFrame.Offset, pngBytes, 0, pngFrame.Size);
        Assert(pngBytes.Length > 8 && pngBytes[0] == 0x89 && pngBytes[1] == 0x50 && pngBytes[2] == 0x4E && pngBytes[3] == 0x47, "256px 帧必须是内嵌 PNG（以 89 50 4E 47 开头）");
        using (var pngStream = new MemoryStream(pngBytes))
        {
            var decoder = new PngBitmapDecoder(pngStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            Assert(decoder.Frames.Count == 1, $"256px PNG 应解码为 1 帧，got {decoder.Frames.Count}");
            BitmapSource decoded = decoder.Frames[0];
            Assert(decoded.PixelWidth == 256 && decoded.PixelHeight == 256, $"256px PNG 帧解码尺寸应为 256x256，got {decoded.PixelWidth}x{decoded.PixelHeight}");
            var bgra = new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
            int stride = 256 * 4;
            byte[] px = new byte[stride * 256];
            bgra.CopyPixels(px, stride, 0);
            (int X, int Y, string Name)[] corners = { (0, 0, "左上"), (255, 0, "右上"), (0, 255, "左下"), (255, 255, "右下") };
            foreach (var c in corners)
            {
                int alpha = px[c.Y * stride + c.X * 4 + 3];
                Assert(alpha == 0, $"256px PNG {c.Name}角 alpha 必须为 0（完全透明），got {alpha}");
            }
            int centerAlpha = px[128 * stride + 128 * 4 + 3];
            Assert(centerAlpha > 0, $"256px PNG 中心像素应不透明，alpha={centerAlpha}");
        }
        Console.WriteLine($"  [INFO] ICO raw verified: {ico.Length} bytes, 7 frames = {string.Join(",", actualSizes)} all 32bpp; 6 DIB frames headers + corners alpha==0; 256px PNG frame 256x256 + corners alpha==0");

        // ---------- 4) 托管资源存在 + 托盘图标 16/32/48 + 窗口图标 ----------
        string[] resourceNames = typeof(AppIconProvider).Assembly.GetManifestResourceNames();
        Assert(resourceNames.Contains(AppIconProvider.IconResourceName), $"托管资源清单必须包含 {AppIconProvider.IconResourceName}，got [{string.Join(",", resourceNames)}]");
        foreach (int size in new[] { 16, 32, 48 })
        {
            System.Drawing.Icon? tray = AppIconProvider.CreateTrayIcon(size);
            Assert(tray is not null, $"CreateTrayIcon({size}) 不得返回 null");
            try
            {
                Assert(tray!.Width == size && tray.Height == size, $"CreateTrayIcon({size}) 尺寸应为 {size}x{size}，got {tray.Width}x{tray.Height}");
                using var bmp = tray.ToBitmap();
                Assert(bmp.Width == size && bmp.Height == size, $"托盘 {size} 位图应为 {size}x{size}，got {bmp.Width}x{bmp.Height}");
                System.Drawing.Color center = bmp.GetPixel(size / 2, size / 2);
                Assert(center.A > 0, $"托盘 {size} 图标中心应不透明，alpha={center.A}");
            }
            finally
            {
                tray?.Dispose();
            }
        }
        var win = new Window();
        Assert(AppIconProvider.TryApplyWindowIcon(win), "TryApplyWindowIcon(new Window()) 应返回 true");
        Assert(win.Icon is { IsFrozen: true }, "窗口 Icon 必须已设置且冻结");
        Assert(Math.Abs(win.Icon.Width - 256) < 1e-6 && Math.Abs(win.Icon.Height - 256) < 1e-6, $"窗口 Icon 应取最大 256px 帧，got {win.Icon.Width}x{win.Icon.Height}");
        Console.WriteLine("  [INFO] Managed resource present; tray icons 16/32/48 exact size & opaque center; window icon applied 256x256 and frozen");
    }

    // =====================================================================
    // P4 视觉验收：真实 WPF CaptureOverlayWindow 渲染（环境变量 ZZSNAP_P4_VISUAL_DIR 触发）
    // =====================================================================
    private static BitmapSource P4RenderRoot(CaptureOverlayWindow overlay)
    {
        overlay.UpdateLayout();
        Pump(100);
        FrameworkElement root = overlay.RootGrid;
        DpiScale dpi = VisualTreeHelper.GetDpi(root);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        int pw = Math.Max(1, (int)Math.Round(root.ActualWidth * scaleX));
        int ph = Math.Max(1, (int)Math.Round(root.ActualHeight * scaleY));
        var rtb = new RenderTargetBitmap(pw, ph, 96.0 * scaleX, 96.0 * scaleY, PixelFormats.Pbgra32);
        rtb.Render(root);
        rtb.Freeze();
        return rtb;
    }

    private static BitmapSource P4CaptureEditPanel(AppThemeMode mode, int panel)
    {
        CapturedDesktop desktop = P3CreateDesktop(1280, 720);
        var settings = new AppSettings { ThemeMode = mode };
        CaptureOverlayWindow? overlay = null;
        try
        {
            overlay = ShowOverlay(desktop, settings);
            object o = overlay;
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            EnsureForeground(hwnd);
            CanvasDrag(overlay, 40, 40, 1240, 500, steps: 12);
            Pump(160);
            Assert(GetField<object>(o, "_state").ToString() == "Selected", $"P4 visual panel {panel}: 选区应进入 Selected");
            AnnotationEngine engine = GetField<AnnotationEngine>(o, "_engine");
            string expectKind;
            if (panel == 1)
            {
                // 未选中椭圆 → 未选中箭头 → 最后画矩形（自动选中，8 向手柄，右缘手柄贴近选区右边界验证不裁剪）
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D2);
                Pump(100);
                CanvasDrag(overlay, 120, 110, 420, 290, steps: 10);
                Pump(110);
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D3);
                Pump(100);
                CanvasDrag(overlay, 120, 360, 480, 430, steps: 10);
                Pump(110);
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D1);
                Pump(100);
                CanvasDrag(overlay, 700, 110, 1238, 470, steps: 12);
                Pump(140);
                Assert(engine.Items.Count == 3, $"面板 1 应有 3 个图形，count={engine.Items.Count}");
                var rect = (ShapeAnnotation)engine.Items[2];
                Assert(rect.ShapeKind == AnnotationToolKind.Rectangle && overlay.SelectedShapeIdForTest == rect.Id, $"面板 1 应自动选中矩形，selected={overlay.SelectedShapeIdForTest}, id={rect.Id}");
                Point[] handles = AnnotationRenderer.GetShapeHandleImagePoints(rect);
                Assert(handles.Length == 8, $"面板 1 矩形应有 8 个手柄，got {handles.Length}");
                Assert(handles.Any(h => h.X > 1241 - 8), $"面板 1 应有手柄贴近选区右缘（<=8px）以验证不被裁剪，maxX={handles.Max(h => h.X):F2}");
                expectKind = "Rectangle";
            }
            else if (panel == 2)
            {
                // 未选中箭头 → 未选中矩形 → 最后画椭圆（自动选中）+ 实时改色 #3894E4 / 线宽 5.5
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D3);
                Pump(100);
                CanvasDrag(overlay, 110, 360, 470, 430, steps: 10);
                Pump(110);
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D1);
                Pump(100);
                CanvasDrag(overlay, 140, 120, 430, 310, steps: 10);
                Pump(110);
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D2);
                Pump(100);
                CanvasDrag(overlay, 720, 120, 1220, 460, steps: 12);
                Pump(140);
                Assert(engine.Items.Count == 3, $"面板 2 应有 3 个图形，count={engine.Items.Count}");
                var ellipse = (ShapeAnnotation)engine.Items[2];
                Assert(ellipse.ShapeKind == AnnotationToolKind.Ellipse && overlay.SelectedShapeIdForTest == ellipse.Id, $"面板 2 应自动选中椭圆，selected={overlay.SelectedShapeIdForTest}, id={ellipse.Id}");
                Color sky = Color.FromRgb(0x38, 0x94, 0xE4);
                Assert(overlay.ApplyStyleToSelectedShapeForTest(sky, 5.5), "面板 2 样式同步应返回 true");
                Pump(100);
                var styled = (ShapeAnnotation)engine.Items[2];
                Assert(styled.StrokeColor == sky && Math.Abs(styled.StrokeThickness - 5.5) < 1e-9, $"面板 2 椭圆样式应为 #3894E4/5.5，got {styled.StrokeColor}/{styled.StrokeThickness}");
                Assert(GetField<int>(o, "_colorIndex") == 13 && GetField<int>(o, "_sizeIndex") == 2, "面板 2 选项栏索引应同步 13/2");
                Assert(overlay.CurrentColorPreview.Background is SolidColorBrush pb && pb.Color == sky, "面板 2 色块预览应同步为 #3894E4");
                Assert(AnnotationRenderer.GetShapeHandleImagePoints(styled).Length == 8, "面板 2 椭圆应有 8 个手柄");
                expectKind = "Ellipse";
            }
            else
            {
                // 未选中椭圆 → 未选中矩形 → 最后画箭头（自动选中，仅 2 端点手柄）
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D2);
                Pump(100);
                CanvasDrag(overlay, 140, 110, 420, 280, steps: 10);
                Pump(110);
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D1);
                Pump(100);
                CanvasDrag(overlay, 140, 330, 460, 470, steps: 10);
                Pump(110);
                EnsureForeground(hwnd);
                WpfKey(overlay, Key.D3);
                Pump(100);
                CanvasDrag(overlay, 650, 140, 1230, 440, steps: 12);
                Pump(140);
                Assert(engine.Items.Count == 3, $"面板 3 应有 3 个图形，count={engine.Items.Count}");
                var arrow = (ShapeAnnotation)engine.Items[2];
                Assert(arrow.ShapeKind == AnnotationToolKind.Arrow && overlay.SelectedShapeIdForTest == arrow.Id, $"面板 3 应自动选中箭头，selected={overlay.SelectedShapeIdForTest}, id={arrow.Id}");
                Point[] handles = AnnotationRenderer.GetShapeHandleImagePoints(arrow);
                Assert(handles.Length == 2, $"面板 3 箭头应只有 2 个端点手柄，got {handles.Length}");
                Assert(P4Near(handles[0].X, 650) && P4Near(handles[0].Y, 140) && P4Near(handles[1].X, 1230) && P4Near(handles[1].Y, 440), $"面板 3 箭头手柄应位于起终点 (650,140)/(1230,440)，got ({handles[0].X:F1},{handles[0].Y:F1})/({handles[1].X:F1},{handles[1].Y:F1})");
                expectKind = "Arrow";
            }
            Assert(overlay.ToolbarCard.Visibility == Visibility.Visible, $"P4 visual panel {panel}: 底部工具栏应可见");
            Assert(overlay.OptionsCard.Visibility == Visibility.Visible, $"P4 visual panel {panel}: 二级选项栏应可见");
            Assert(overlay.ToolbarCard.ActualWidth > 20 && overlay.OptionsCard.ActualWidth > 20, $"P4 visual panel {panel}: 工具栏/选项栏应有实际尺寸");
            BitmapSource image = P4RenderRoot(overlay);
            Assert(image.PixelWidth >= 640 && image.PixelHeight >= 360, $"P4 visual panel {panel}: 渲染尺寸过小 {image.PixelWidth}x{image.PixelHeight}");
            Console.WriteLine($"  [INFO] [P4 visual] {mode} panel {panel}: rendered {image.PixelWidth}x{image.PixelHeight}, kind={expectKind}, items={engine.Items.Count}, selected={overlay.SelectedShapeIdForTest}");
            return image;
        }
        finally
        {
            CaptureOverlayWindow.TestModifiersResolver = null;
            CloseOverlaySafe(overlay);
        }
    }

    private static BitmapSource P4ComposeSheet(string caption, bool dark, IReadOnlyList<(string Title, BitmapSource Image)> panels)
    {
        const int margin = 28;
        const int titleH = 44;
        const int gap = 22;
        const int headerH = 76;
        int contentW = 0;
        foreach (var p in panels) contentW = Math.Max(contentW, p.Image.PixelWidth);
        int totalW = contentW + margin * 2;
        int totalH = headerH + margin;
        foreach (var p in panels) totalH += titleH + p.Image.PixelHeight + gap;

        Color bg = dark ? Color.FromRgb(0x16, 0x1B, 0x22) : Color.FromRgb(0xEE, 0xF2, 0xF7);
        Color titleBg = dark ? Color.FromRgb(0x1F, 0x26, 0x30) : Colors.White;
        Color borderC = dark ? Color.FromRgb(0x30, 0x36, 0x3D) : Color.FromRgb(0xD5, 0xDE, 0xE8);
        Color fg = dark ? Color.FromRgb(0xF2, 0xF5, 0xF8) : Color.FromRgb(0x1B, 0x22, 0x2C);
        Color subFg = dark ? Color.FromRgb(0x9A, 0xA8, 0xBA) : Color.FromRgb(0x4A, 0x57, 0x68);
        Color titleFg = dark ? Color.FromRgb(0xE6, 0xED, 0xF3) : Color.FromRgb(0x1F, 0x29, 0x37);
        Color accent = Color.FromRgb(0x38, 0x94, 0xE4);
        var captionTypeface = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var titleTypeface = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
        var metaTypeface = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        CultureInfo zh = CultureInfo.GetCultureInfo("zh-CN");

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(0, 0, totalW, totalH));
            dc.DrawRoundedRectangle(new SolidColorBrush(accent), null, new Rect(margin, 24, 8, 38), 4, 4);
            var cap = new FormattedText(caption, zh, FlowDirection.LeftToRight, captionTypeface, 26, new SolidColorBrush(fg), 1.0);
            dc.DrawText(cap, new Point(margin + 22, 24));
            var meta = new FormattedText("真实 WPF CaptureOverlayWindow 渲染 · 1280×720 合成桌面", zh, FlowDirection.LeftToRight, metaTypeface, 14, new SolidColorBrush(subFg), 1.0);
            dc.DrawText(meta, new Point(totalW - margin - meta.Width, 36));
            double y = headerH;
            var titleBrush = new SolidColorBrush(titleBg);
            var titleFgBrush = new SolidColorBrush(titleFg);
            var borderPen = new Pen(new SolidColorBrush(borderC), 1.0);
            foreach (var p in panels)
            {
                dc.DrawRoundedRectangle(titleBrush, null, new Rect(margin, y, contentW, titleH - 8), 10, 10);
                var tt = new FormattedText(p.Title, zh, FlowDirection.LeftToRight, titleTypeface, 17, titleFgBrush, 1.0);
                dc.DrawText(tt, new Point(margin + 16, y + ((titleH - 8) - tt.Height) / 2));
                y += titleH;
                dc.DrawImage(p.Image, new Rect(margin, y, p.Image.PixelWidth, p.Image.PixelHeight));
                dc.DrawRectangle(null, borderPen, new Rect(margin - 1, y - 1, p.Image.PixelWidth + 2, p.Image.PixelHeight + 2));
                y += p.Image.PixelHeight + gap;
            }
        }
        var rtb = new RenderTargetBitmap(totalW, totalH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();
        return rtb;
    }

    private static void P4SavePng(BitmapSource image, string path)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (FileStream fs = File.Create(path))
        {
            encoder.Save(fs);
        }
    }

    private static void TestP4VisualScreenshotsSta()
    {
        string? outDir = Environment.GetEnvironmentVariable("ZZSNAP_P4_VISUAL_DIR");
        if (string.IsNullOrWhiteSpace(outDir))
        {
            Console.WriteLine("  [INFO] ZZSNAP_P4_VISUAL_DIR 未设置：跳过真实视觉验收截图导出（默认跑测试不写盘）");
            return;
        }
        outDir = Path.GetFullPath(outDir);
        Directory.CreateDirectory(outDir);
        string[] panelTitles =
        {
            "面板 1 · 矩形选中态：8 向手柄 + 虚线外框（一个手柄贴近选区右缘验证不裁剪）+ 未选中椭圆 / 箭头",
            "面板 2 · 椭圆选中态：8 向手柄 + 虚线框 + 样式同步后的色块 / 线宽选项栏",
            "面板 3 · 箭头选中态：仅 2 个端点手柄（起点 / 终点）"
        };
        foreach (bool dark in new[] { true, false })
        {
            AppThemeMode mode = dark ? AppThemeMode.Dark : AppThemeMode.Light;
            string fileName = dark ? "p4_shape_edit_dark.png" : "p4_shape_edit_light.png";
            string caption = dark ? "ZZsnap P4 · 标注图形二次编辑（Dark 深色主题）" : "ZZsnap P4 · 标注图形二次编辑（Light 浅色主题）";
            var panels = new List<(string Title, BitmapSource Image)>();
            for (int p = 1; p <= 3; p++)
            {
                panels.Add((panelTitles[p - 1], P4CaptureEditPanel(mode, p)));
            }
            BitmapSource sheet = P4ComposeSheet(caption, dark, panels);
            string path = Path.Combine(outDir, fileName);
            P4SavePng(sheet, path);
            Assert(File.Exists(path) && new FileInfo(path).Length > 10_000, $"视觉验收图应已写入且非空：{path}");
            Console.WriteLine($"  [INFO] [P4 visual] {fileName}: {sheet.PixelWidth}x{sheet.PixelHeight}, panels=3, {new FileInfo(path).Length} bytes -> {path}");
        }
    }
}
