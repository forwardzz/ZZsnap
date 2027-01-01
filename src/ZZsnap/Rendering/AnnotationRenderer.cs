using System.Globalization;
using System.Runtime.CompilerServices;
using ZZsnap.Models;
using ZZsnap.Services;

using BitmapSource = System.Windows.Media.Imaging.BitmapSource;
using Brush = System.Windows.Media.Brush;
using BrushMappingMode = System.Windows.Media.BrushMappingMode;
using Color = System.Windows.Media.Color;
using Colors = System.Windows.Media.Colors;
using DrawingContext = System.Windows.Media.DrawingContext;
using DrawingVisual = System.Windows.Media.DrawingVisual;
using FlowDirection = System.Windows.FlowDirection;
using FontFamily = System.Windows.Media.FontFamily;
using FontStretches = System.Windows.FontStretches;
using FontStyles = System.Windows.FontStyles;
using FontWeights = System.Windows.FontWeights;
using FormatConvertedBitmap = System.Windows.Media.Imaging.FormatConvertedBitmap;
using FormattedText = System.Windows.Media.FormattedText;
using GradientSpreadMethod = System.Windows.Media.GradientSpreadMethod;
using GradientStop = System.Windows.Media.GradientStop;
using GradientStopCollection = System.Windows.Media.GradientStopCollection;
using LinearGradientBrush = System.Windows.Media.LinearGradientBrush;
using Pen = System.Windows.Media.Pen;
using PenLineCap = System.Windows.Media.PenLineCap;
using PenLineJoin = System.Windows.Media.PenLineJoin;
using PixelFormats = System.Windows.Media.PixelFormats;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using RectangleGeometry = System.Windows.Media.RectangleGeometry;
using RenderTargetBitmap = System.Windows.Media.Imaging.RenderTargetBitmap;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using StreamGeometry = System.Windows.Media.StreamGeometry;
using StreamGeometryContext = System.Windows.Media.StreamGeometryContext;
using Typeface = System.Windows.Media.Typeface;

namespace ZZsnap.Rendering;

/// <summary>
/// 标注渲染器。所有公开坐标均为 Image Pixel Space（虚拟桌面物理像素空间）；
/// 绘制时映射到目标坐标：x' = (x - offsetX) * scaleX，y' = (y - offsetY) * scaleY，
/// 线宽与字号乘以平均缩放 (scaleX + scaleY) / 2。
/// </summary>
public static class AnnotationRenderer
{
    private const string FallbackFontFamily = "Microsoft YaHei UI";

    // 马赛克格位右/下各多画半个 DIP，消除相邻实心格之间的抗锯齿发丝缝。
    private const double MosaicSeamOverlap = 0.5;

    private static readonly SolidColorBrush MosaicFallbackBrush =
        CreateFrozenSolidBrush(Color.FromArgb(0x9A, 0x80, 0x80, 0x80));

    /// <summary>
    /// 在给定 DrawingContext 上依次绘制已提交标注，最后绘制活动草稿（位于最上层）。
    /// 马赛克从 desktop.BgraPixels 按网格块取块内平均色；desktop 为空时回退为半透明灰格。
    /// </summary>
    public static void RenderAnnotations(
        DrawingContext dc,
        IReadOnlyList<AnnotationItem> items,
        AnnotationItem? activeDraft,
        CapturedDesktop? desktop,
        double scaleX,
        double scaleY,
        double offsetX = 0,
        double offsetY = 0)
    {
        ArgumentNullException.ThrowIfNull(dc);

        if (!double.IsFinite(scaleX) || scaleX <= 0)
            scaleX = 1.0;
        if (!double.IsFinite(scaleY) || scaleY <= 0)
            scaleY = 1.0;
        if (!double.IsFinite(offsetX))
            offsetX = 0;
        if (!double.IsFinite(offsetY))
            offsetY = 0;

        var context = new RenderContext(dc, desktop, scaleX, scaleY, offsetX, offsetY);

        if (items is not null)
        {
            for (int i = 0; i < items.Count; i++)
            {
                AnnotationItem? item = items[i];
                if (item is not null)
                    context.Draw(item);
            }
        }

        if (activeDraft is not null)
            context.Draw(activeDraft);
    }

    /// <summary>
    /// 从原始桌面捕获裁剪出选区，并把标注以 1:1 物理像素烘焙进最终位图。
    /// 无标注时直接返回冻结后的无损裁剪图；有标注时合成到 Pbgra32 的 RenderTargetBitmap 并冻结返回。
    /// </summary>
    public static BitmapSource RenderFinalBitmap(
        CapturedDesktop desktop,
        PhysicalRect selectionImageRect,
        IReadOnlyList<AnnotationItem> annotations,
        IScreenCaptureService captureService)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(captureService);
        if (selectionImageRect.Width <= 0 || selectionImageRect.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(selectionImageRect), "选区宽高必须大于 0。");

        BitmapSource cropped = captureService.CropImagePixels(desktop, selectionImageRect);
        ArgumentNullException.ThrowIfNull(cropped, nameof(cropped));

        if (annotations is null || annotations.Count == 0)
        {
            if (cropped.CanFreeze && !cropped.IsFrozen)
                cropped.Freeze();
            return cropped;
        }

        int width = selectionImageRect.Width;
        int height = selectionImageRect.Height;

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(cropped, new Rect(0, 0, width, height));
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, width, height)));
            try
            {
                RenderAnnotations(
                    dc,
                    annotations,
                    null,
                    desktop,
                    1.0,
                    1.0,
                    selectionImageRect.X,
                    selectionImageRect.Y);
            }
            finally
            {
                dc.Pop();
            }
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    /// <summary>
    /// 从原始桌面捕获裁剪出选区，并把标注以 1:1 物理像素烘焙进最终位图。
    /// polygonClipImagePoints 为空或少于 3 点时直接委托原 4 参重载；否则在局部坐标系内 PushClip 多边形，
    /// 只保留多边形内部像素与全部标注，外部所有像素 Alpha 精确为 0（Pbgra32 真透明冻结位图）。
    /// </summary>
    public static BitmapSource RenderFinalBitmap(
        CapturedDesktop desktop,
        PhysicalRect selectionImageRect,
        IReadOnlyList<AnnotationItem> annotations,
        IScreenCaptureService captureService,
        IReadOnlyList<Point>? polygonClipImagePoints)
    {
        if (polygonClipImagePoints is null || polygonClipImagePoints.Count < 3)
            return RenderFinalBitmap(desktop, selectionImageRect, annotations, captureService);

        ArgumentNullException.ThrowIfNull(desktop);
        ArgumentNullException.ThrowIfNull(captureService);
        if (selectionImageRect.Width <= 0 || selectionImageRect.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(selectionImageRect), "选区宽高必须大于 0。");

        BitmapSource cropped = captureService.CropImagePixels(desktop, selectionImageRect);
        ArgumentNullException.ThrowIfNull(cropped, nameof(cropped));

        int width = selectionImageRect.Width;
        int height = selectionImageRect.Height;
        StreamGeometry polygonClip = PolygonSelectionPolicy.BuildPolygonGeometry(
            polygonClipImagePoints,
            1.0,
            1.0,
            selectionImageRect.X,
            selectionImageRect.Y);

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.PushClip(polygonClip);
            try
            {
                dc.DrawImage(cropped, new Rect(0, 0, width, height));
                if (annotations is not null && annotations.Count > 0)
                {
                    RenderAnnotations(
                        dc,
                        annotations,
                        null,
                        desktop,
                        1.0,
                        1.0,
                        selectionImageRect.X,
                        selectionImageRect.Y);
                }
            }
            finally
            {
                dc.Pop();
            }
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    /// <summary>
    /// 最终选区渲染便捷入口：等价于 RenderFinalBitmap(desktop, selectionImageRect, annotations, new ScreenCaptureService(), polygonClipImagePoints)。
    /// polygonClipImagePoints 缺省/为空或少于 3 点时保持原有矩形选区行为；≥3 点时按多边形裁剪输出真透明 Pbgra32。
    /// </summary>
    public static BitmapSource RenderFinalSelection(
        CapturedDesktop desktop,
        PhysicalRect selectionImageRect,
        IReadOnlyList<AnnotationItem> annotations,
        IReadOnlyList<Point>? polygonClipImagePoints = null)
    {
        return RenderFinalBitmap(desktop, selectionImageRect, annotations, new ScreenCaptureService(), polygonClipImagePoints);
    }


    /// <summary>
    /// 计算文字以图像像素坐标 (text.X, text.Y) 为左上角排版时的精确外接矩形。
    /// 字体解析、SemiBold 字重、CultureInfo、换行与 lineHeight 规则与 <see cref="DrawTextCore"/> 完全一致。
    /// </summary>
    public static Rect MeasureTextBounds(TextAnnotation text)
    {
        if (text is null || string.IsNullOrWhiteSpace(text.Text))
            return Rect.Empty;
        if (!IsFinite(text.X) || !IsFinite(text.Y))
            return Rect.Empty;

        double fontSize = ResolveFontSize(text.FontSize);
        Typeface typeface = CreateTextTypeface(text);
        SolidColorBrush measureBrush = CreateFrozenSolidBrush(text.StrokeColor);
        CultureInfo culture = CultureInfo.CurrentUICulture;
        string normalized = text.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        var probe = new FormattedText("Ag国", culture, FlowDirection.LeftToRight, typeface, fontSize, measureBrush, 1.0);
        double lineHeight = Math.Max(probe.Height, fontSize * 1.15);

        double maxWidth = 0;
        double bottom = 0;
        bool hasMeasuredLine = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var formatted = new FormattedText(line, culture, FlowDirection.LeftToRight, typeface, fontSize, measureBrush, 1.0);
            if (formatted.Width > maxWidth)
                maxWidth = formatted.Width;
            bottom = i * lineHeight + formatted.Height;
            hasMeasuredLine = true;
        }

        if (!hasMeasuredLine || !IsFinite(maxWidth) || maxWidth <= 0 || !IsFinite(bottom) || bottom <= 0)
            return Rect.Empty;

        return new Rect(text.X, text.Y, maxWidth, bottom);
    }

    /// <summary>
    /// 按绘制顺序逆序（后画在上层优先）命中文字标注：外接矩形向外扩展 padding 后包含 imagePoint 即命中。
    /// </summary>
    public static TextAnnotation? HitTestText(IReadOnlyList<AnnotationItem> items, Point imagePoint, double padding = 6.0)
    {
        if (items is null || !IsFinite(imagePoint.X) || !IsFinite(imagePoint.Y))
            return null;

        double safePadding = IsFinite(padding) && padding > 0 ? padding : 0;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is not TextAnnotation text)
                continue;

            Rect bounds = MeasureTextBounds(text);
            if (bounds.IsEmpty)
                continue;

            double left = bounds.X - safePadding;
            double top = bounds.Y - safePadding;
            double width = bounds.Width + safePadding * 2;
            double height = bounds.Height + safePadding * 2;
            if (!IsFinite(left) || !IsFinite(top) || !IsFinite(width) || !IsFinite(height))
                continue;

            Rect hitRect = new(left, top, width, height);
            if (hitRect.Contains(imagePoint))
                return text;
        }

        return null;
    }

    // =====================================================================
    // 几何标注（矩形 / 椭圆 / 箭头）二次编辑：命中测试、控制手柄与几何变换
    // 所有坐标均为 Image Pixel Space，与 HitTestText 保持一致。
    // =====================================================================

    private const double ShapeMinimumExtentPx = 2.0;
    private const double ArrowMinimumLengthPx = 4.0;

    private static bool IsEditableShape(ShapeAnnotation shape) =>
        shape.ShapeKind is AnnotationToolKind.Rectangle or AnnotationToolKind.Ellipse or AnnotationToolKind.Arrow;

    private static (double Left, double Top, double Right, double Bottom) GetNormalizedShapeBounds(ShapeAnnotation shape) =>
        (Math.Min(shape.StartX, shape.EndX), Math.Min(shape.StartY, shape.EndY),
         Math.Max(shape.StartX, shape.EndX), Math.Max(shape.StartY, shape.EndY));

    private static double DistancePointToSegment(Point p, Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double lenSq = dx * dx + dy * dy;
        if (!IsFinite(lenSq) || lenSq <= 1e-12)
            return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0.0, 1.0);
        double cx = a.X + dx * t;
        double cy = a.Y + dy * t;
        return Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy));
    }

    private static double EffectiveShapeTolerance(ShapeAnnotation shape, double hitTolerancePx)
    {
        double baseTol = IsFinite(hitTolerancePx) && hitTolerancePx > 0 ? hitTolerancePx : 0.0;
        double thickness = IsFinite(shape.StrokeThickness) ? Math.Max(0.0, shape.StrokeThickness) : 0.0;
        return Math.Max(baseTol, thickness * 0.5 + 5.0);
    }

    /// <summary>
    /// 按绘制顺序逆序命中几何标注：仅命中边框线条 / 轮廓附近（内部空白不吞点击）；箭头额外覆盖尖端翼片区。
    /// </summary>
    public static ShapeAnnotation? HitTestShape(IReadOnlyList<AnnotationItem> items, Point imagePoint, double hitTolerancePx = 8.0)
    {
        if (items is null || !IsFinite(imagePoint.X) || !IsFinite(imagePoint.Y))
            return null;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is not ShapeAnnotation shape || !IsEditableShape(shape))
                continue;
            if (HitTestShapeGeometry(shape, imagePoint, hitTolerancePx))
                return shape;
        }
        return null;
    }

    private static bool HitTestShapeGeometry(ShapeAnnotation shape, Point p, double hitTolerancePx)
    {
        double tol = EffectiveShapeTolerance(shape, hitTolerancePx);
        if (!IsFinite(tol))
            return false;
        switch (shape.ShapeKind)
        {
            case AnnotationToolKind.Rectangle:
            {
                var (left, top, right, bottom) = GetNormalizedShapeBounds(shape);
                bool insideOuter = p.X >= left - tol && p.X <= right + tol && p.Y >= top - tol && p.Y <= bottom + tol;
                if (!insideOuter)
                    return false;
                if (right - left <= tol * 2.0 || bottom - top <= tol * 2.0)
                    return true;
                bool insideInner = p.X > left + tol && p.X < right - tol && p.Y > top + tol && p.Y < bottom - tol;
                return !insideInner;
            }
            case AnnotationToolKind.Ellipse:
            {
                var (left, top, right, bottom) = GetNormalizedShapeBounds(shape);
                double rx = (right - left) / 2.0;
                double ry = (bottom - top) / 2.0;
                double cx = (left + right) / 2.0;
                double cy = (top + bottom) / 2.0;
                double dx = p.X - cx;
                double dy = p.Y - cy;
                double outerX = rx + tol;
                double outerY = ry + tol;
                if (outerX <= 0 || outerY <= 0)
                    return false;
                double outer = (dx * dx) / (outerX * outerX) + (dy * dy) / (outerY * outerY);
                if (rx <= tol || ry <= tol)
                    return outer <= 1.0;
                double innerX = rx - tol;
                double innerY = ry - tol;
                double inner = (dx * dx) / (innerX * innerX) + (dy * dy) / (innerY * innerY);
                return outer <= 1.0 && inner >= 1.0;
            }
            case AnnotationToolKind.Arrow:
            {
                Point a = new(shape.StartX, shape.StartY);
                Point b = new(shape.EndX, shape.EndY);
                double dist = DistancePointToSegment(p, a, b);
                if (dist <= tol)
                    return true;
                double thickness = IsFinite(shape.StrokeThickness) ? Math.Max(0.0, shape.StrokeThickness) : 0.0;
                double headZone = Math.Max(12.0, thickness * 8.2) + tol;
                double endDx = p.X - b.X;
                double endDy = p.Y - b.Y;
                double endDist = Math.Sqrt(endDx * endDx + endDy * endDy);
                return endDist <= headZone && dist <= tol + Math.Max(4.0, thickness);
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// 返回几何标注的控制手柄图像像素坐标：矩形/椭圆为顺时针 8 个手柄（NW,N,NE,E,SE,S,SW,W）；箭头为起点/终点 2 个端点。
    /// </summary>
    public static Point[] GetShapeHandleImagePoints(ShapeAnnotation shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        switch (shape.ShapeKind)
        {
            case AnnotationToolKind.Rectangle:
            case AnnotationToolKind.Ellipse:
            {
                var (left, top, right, bottom) = GetNormalizedShapeBounds(shape);
                double midX = (left + right) / 2.0;
                double midY = (top + bottom) / 2.0;
                return new[]
                {
                    new Point(left, top),
                    new Point(midX, top),
                    new Point(right, top),
                    new Point(right, midY),
                    new Point(right, bottom),
                    new Point(midX, bottom),
                    new Point(left, bottom),
                    new Point(left, midY)
                };
            }
            case AnnotationToolKind.Arrow:
                return new[] { new Point(shape.StartX, shape.StartY), new Point(shape.EndX, shape.EndY) };
            default:
                return Array.Empty<Point>();
        }
    }

    /// <summary>在手柄命中半径内返回距离最近的手柄索引；未命中返回 -1。</summary>
    public static int HitTestShapeHandle(ShapeAnnotation shape, Point imagePoint, double handleHitRadiusPx = 9.0)
    {
        if (shape is null || !IsFinite(imagePoint.X) || !IsFinite(imagePoint.Y))
            return -1;
        Point[] handles = GetShapeHandleImagePoints(shape);
        if (handles.Length == 0)
            return -1;
        double radius = IsFinite(handleHitRadiusPx) && handleHitRadiusPx > 0 ? handleHitRadiusPx : 0.0;
        double radiusSq = radius * radius;
        double bestDistSq = double.PositiveInfinity;
        int best = -1;
        for (int i = 0; i < handles.Length; i++)
        {
            double dx = imagePoint.X - handles[i].X;
            double dy = imagePoint.Y - handles[i].Y;
            double distSq = dx * dx + dy * dy;
            if (distSq <= radiusSq && distSq < bestDistSq)
            {
                bestDistSq = distSq;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// 按手柄索引调整几何标注尺寸，返回保留原 Id / 类型 / 样式的克隆，不修改 original。
    /// 矩形/椭圆四角在 constrainShift 下以对角为锚点保持正方形/正圆；箭头端点吸附 45° 倍数角。
    /// </summary>
    public static ShapeAnnotation ResizeShapeByHandle(ShapeAnnotation original, int handleIndex, Point currentImagePoint, bool constrainShift, PhysicalRect? clampBounds = null)
    {
        ArgumentNullException.ThrowIfNull(original);
        ShapeAnnotation result = original.Clone();
        if (!IsEditableShape(original) || !IsFinite(currentImagePoint.X) || !IsFinite(currentImagePoint.Y))
            return result;

        double x = currentImagePoint.X;
        double y = currentImagePoint.Y;
        if (clampBounds is PhysicalRect bounds)
        {
            x = Math.Clamp(x, bounds.Left, bounds.Right);
            y = Math.Clamp(y, bounds.Top, bounds.Bottom);
        }

        if (original.ShapeKind == AnnotationToolKind.Arrow)
        {
            if (handleIndex != 0 && handleIndex != 1)
                return result;
            Point anchor = handleIndex == 0 ? new Point(original.EndX, original.EndY) : new Point(original.StartX, original.StartY);
            Point target = new(x, y);
            if (constrainShift)
                target = AnnotationGeometryPolicy.ApplyConstraint(AnnotationToolKind.Arrow, anchor, target, true);
            target = ClampArrowEndpoint(anchor, target, original, handleIndex, clampBounds);
            if (handleIndex == 0)
            {
                result.StartX = target.X;
                result.StartY = target.Y;
            }
            else
            {
                result.EndX = target.X;
                result.EndY = target.Y;
            }
            return result;
        }

        var (left, top, right, bottom) = GetNormalizedShapeBounds(original);
        bool moveLeft = handleIndex is 0 or 6 or 7;
        bool moveRight = handleIndex is 2 or 3 or 4;
        bool moveTop = handleIndex is 0 or 1 or 2;
        bool moveBottom = handleIndex is 4 or 5 or 6;
        if (!moveLeft && !moveRight && !moveTop && !moveBottom)
            return result;
        bool isCorner = handleIndex is 0 or 2 or 4 or 6;

        double anchorX = moveLeft ? right : left;
        double anchorY = moveTop ? bottom : top;
        double targetX = x;
        double targetY = y;
        if (constrainShift && isCorner)
        {
            Point anchor = new(anchorX, anchorY);
            Point constrained = AnnotationGeometryPolicy.ApplyConstraint(original.ShapeKind, anchor, new Point(x, y), true);
            targetX = constrained.X;
            targetY = constrained.Y;
            if (clampBounds is PhysicalRect constrainedBounds)
            {
                targetX = Math.Clamp(targetX, constrainedBounds.Left, constrainedBounds.Right);
                targetY = Math.Clamp(targetY, constrainedBounds.Top, constrainedBounds.Bottom);
            }
        }

        double newLeft = left, newTop = top, newRight = right, newBottom = bottom;
        if (moveLeft || moveRight)
        {
            var (lo, hi) = FinalizeAxisExtent(anchorX, targetX, ShapeMinimumExtentPx, clampBounds?.Left, clampBounds?.Right);
            newLeft = lo;
            newRight = hi;
        }
        if (moveTop || moveBottom)
        {
            var (lo, hi) = FinalizeAxisExtent(anchorY, targetY, ShapeMinimumExtentPx, clampBounds?.Top, clampBounds?.Bottom);
            newTop = lo;
            newBottom = hi;
        }
        result.StartX = newLeft;
        result.StartY = newTop;
        result.EndX = newRight;
        result.EndY = newBottom;
        return result;
    }

    private static (double Low, double High) FinalizeAxisExtent(double anchor, double dragged, double minExtent, double? lowBound, double? highBound)
    {
        if (highBound.HasValue)
        {
            anchor = Math.Min(anchor, highBound.Value);
            dragged = Math.Min(dragged, highBound.Value);
        }
        if (lowBound.HasValue)
        {
            anchor = Math.Max(anchor, lowBound.Value);
            dragged = Math.Max(dragged, lowBound.Value);
        }
        double lo = Math.Min(anchor, dragged);
        double hi = Math.Max(anchor, dragged);
        if (hi - lo < minExtent)
        {
            if (dragged >= anchor)
                hi = lo + minExtent;
            else
                lo = hi - minExtent;
            if (highBound.HasValue && hi > highBound.Value)
            {
                double shift = hi - highBound.Value;
                hi -= shift;
                lo -= shift;
            }
            if (lowBound.HasValue && lo < lowBound.Value)
            {
                double shift = lowBound.Value - lo;
                lo += shift;
                hi += shift;
            }
        }
        return (lo, hi);
    }

    private static Point ClampArrowEndpoint(Point anchor, Point target, ShapeAnnotation original, int handleIndex, PhysicalRect? clampBounds)
    {
        double tx = target.X;
        double ty = target.Y;
        if (clampBounds is PhysicalRect bounds)
        {
            tx = Math.Clamp(tx, bounds.Left, bounds.Right);
            ty = Math.Clamp(ty, bounds.Top, bounds.Bottom);
        }
        double dx = tx - anchor.X;
        double dy = ty - anchor.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len >= ArrowMinimumLengthPx)
            return new Point(tx, ty);
        double ux, uy;
        if (len > 1e-9)
        {
            ux = dx / len;
            uy = dy / len;
        }
        else
        {
            double ox = (handleIndex == 0 ? original.StartX : original.EndX) - anchor.X;
            double oy = (handleIndex == 0 ? original.StartY : original.EndY) - anchor.Y;
            double olen = Math.Sqrt(ox * ox + oy * oy);
            if (olen > 1e-9)
            {
                ux = ox / olen;
                uy = oy / olen;
            }
            else
            {
                ux = 1.0;
                uy = 0.0;
            }
        }
        double px = anchor.X + ux * ArrowMinimumLengthPx;
        double py = anchor.Y + uy * ArrowMinimumLengthPx;
        if (clampBounds is PhysicalRect arrowBounds)
        {
            px = Math.Clamp(px, arrowBounds.Left, arrowBounds.Right);
            py = Math.Clamp(py, arrowBounds.Top, arrowBounds.Bottom);
            double rdx = px - anchor.X;
            double rdy = py - anchor.Y;
            if (Math.Sqrt(rdx * rdx + rdy * rdy) < ArrowMinimumLengthPx)
            {
                double fx = anchor.X - ux * ArrowMinimumLengthPx;
                double fy = anchor.Y - uy * ArrowMinimumLengthPx;
                if (fx >= arrowBounds.Left && fx <= arrowBounds.Right && fy >= arrowBounds.Top && fy <= arrowBounds.Bottom)
                {
                    px = fx;
                    py = fy;
                }
            }
        }
        return new Point(px, py);
    }

    /// <summary>
    /// 整体平移几何标注：保持宽高 / 长度完全不变；提供 clampBounds 时整体钳制在选区内，不挤压变形。
    /// </summary>
    public static ShapeAnnotation MoveShapeByDelta(ShapeAnnotation original, double dx, double dy, PhysicalRect? clampBounds = null)
    {
        ArgumentNullException.ThrowIfNull(original);
        ShapeAnnotation result = original.Clone();
        if (!IsEditableShape(original) || !IsFinite(dx) || !IsFinite(dy))
            return result;
        if (clampBounds is PhysicalRect bounds)
        {
            var (left, top, right, bottom) = GetNormalizedShapeBounds(original);
            if (right - left <= bounds.Width)
                dx = Math.Clamp(dx, bounds.Left - left, bounds.Right - right);
            else
                dx = bounds.Left - left;
            if (bottom - top <= bounds.Height)
                dy = Math.Clamp(dy, bounds.Top - top, bounds.Bottom - bottom);
            else
                dy = bounds.Top - top;
        }
        result.StartX = original.StartX + dx;
        result.StartY = original.StartY + dy;
        result.EndX = original.EndX + dx;
        result.EndY = original.EndY + dy;
        return result;
    }

    /// <summary>
    /// 将 baseImage 视为单图桌面 (0,0,W,H)，复用 <see cref="RenderFinalBitmap"/> 以 1:1 物理像素合成标注。
    /// 马赛克会直接采样 baseImage 自身像素；无标注时返回独立的冻结 Bgra32 拷贝。
    /// </summary>
    public static BitmapSource RenderOnBaseBitmap(BitmapSource baseImage, IReadOnlyList<AnnotationItem> items)
    {
        ArgumentNullException.ThrowIfNull(baseImage);
        int width = baseImage.PixelWidth;
        int height = baseImage.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new ArgumentException("底图尺寸必须大于 0。", nameof(baseImage));

        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        BitmapSource bgraSource = EnsureBgra32Source(baseImage);
        bgraSource.CopyPixels(pixels, stride, 0);

        BitmapSource frozenBase = BitmapSource.Create(
            width, height, baseImage.DpiX, baseImage.DpiY, PixelFormats.Bgra32, null, pixels, stride);
        frozenBase.Freeze();

        if (items is null || items.Count == 0)
            return frozenBase;

        var bounds = new PhysicalRect(0, 0, width, height);
        var desktop = new CapturedDesktop
        {
            Image = frozenBase,
            BgraPixels = pixels,
            Stride = stride,
            VirtualBounds = bounds,
            Monitors = new[] { new MonitorInfo("ZZsnap.PinBaseImage", bounds, 1.0, 1.0, true) }
        };
        return RenderFinalBitmap(desktop, bounds, items, new ScreenCaptureService());
    }

    /// <summary>
    /// 本地高速合成（贴图轻量化就地标注）：在 baseImage.PixelWidth × baseImage.PixelHeight 像素空间内先画底图，
    /// 若存在已提交标注或活动草稿则按 1:1 物理像素调用 RenderAnnotations；mosaicDesktop 由
    /// <see cref="CreateLocalMosaicContext"/> 预先构造时马赛克直接采样真实贴图像素，为空时回退半透明灰格。
    /// 返回 Frozen BitmapSource；无任何标注时返回与输入像素一致的独立冻结 Bgra32 拷贝。
    /// </summary>
    public static BitmapSource RenderLocalComposite(
        BitmapSource baseImage,
        CapturedDesktop? mosaicDesktop,
        IReadOnlyList<AnnotationItem> items,
        AnnotationItem? activeDraft = null)
    {
        ArgumentNullException.ThrowIfNull(baseImage);
        int width = baseImage.PixelWidth;
        int height = baseImage.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new ArgumentException("底图尺寸必须大于 0。", nameof(baseImage));

        bool hasItems = items is not null && items.Count > 0;
        if (!hasItems && activeDraft is null)
        {
            int copyStride = checked(width * 4);
            byte[] copyPixels = new byte[checked(copyStride * height)];
            BitmapSource bgraSource = EnsureBgra32Source(baseImage);
            bgraSource.CopyPixels(copyPixels, copyStride, 0);
            double dpiX = IsFinite(baseImage.DpiX) && baseImage.DpiX > 0 ? baseImage.DpiX : 96.0;
            double dpiY = IsFinite(baseImage.DpiY) && baseImage.DpiY > 0 ? baseImage.DpiY : 96.0;
            BitmapSource frozenCopy = BitmapSource.Create(
                width, height, dpiX, dpiY, PixelFormats.Bgra32, null, copyPixels, copyStride);
            frozenCopy.Freeze();
            return frozenCopy;
        }

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(baseImage, new Rect(0, 0, width, height));
            RenderAnnotations(
                dc,
                items ?? Array.Empty<AnnotationItem>(),
                activeDraft,
                mosaicDesktop,
                1.0,
                1.0,
                0.0,
                0.0);
        }

        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    /// <summary>
    /// 为本地高速合成构造马赛克取样上下文：把 baseImage 一次性抽取为 Bgra32 字节数组并构造轻量 CapturedDesktop，
    /// 后续就地标注重绘时马赛克可直接采样真实贴图底图像素而无需每次重新拷贝/转换。
    /// </summary>
    public static CapturedDesktop CreateLocalMosaicContext(BitmapSource baseImage)
    {
        ArgumentNullException.ThrowIfNull(baseImage);
        int width = baseImage.PixelWidth;
        int height = baseImage.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new ArgumentException("底图尺寸必须大于 0。", nameof(baseImage));

        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        BitmapSource bgraSource = EnsureBgra32Source(baseImage);
        bgraSource.CopyPixels(pixels, stride, 0);

        double dpiX = IsFinite(baseImage.DpiX) && baseImage.DpiX > 0 ? baseImage.DpiX : 96.0;
        double dpiY = IsFinite(baseImage.DpiY) && baseImage.DpiY > 0 ? baseImage.DpiY : 96.0;
        BitmapSource frozenImage = BitmapSource.Create(
            width, height, dpiX, dpiY, PixelFormats.Bgra32, null, pixels, stride);
        frozenImage.Freeze();
        var bounds = new PhysicalRect(0, 0, width, height);
        return new CapturedDesktop
        {
            Image = frozenImage,
            BgraPixels = pixels,
            Stride = stride,
            VirtualBounds = bounds,
            Monitors = new[] { new MonitorInfo("ZZsnap.LocalMosaicBase", bounds, 1.0, 1.0, true) }
        };
    }


    /// <summary>
    /// 为贴图二次编辑构造新的背景桌面：复制 backgroundDesktop 的像素，再把 pinBaseImage 1:1 叠加到
    /// image-local 坐标 pinImageLocalPlacement 处。新桌面为独立冻结 Bgra32 位图，不改动原桌面。
    /// </summary>
    public static CapturedDesktop CreatePinEditDesktop(
        CapturedDesktop backgroundDesktop,
        BitmapSource pinBaseImage,
        PhysicalRect pinImageLocalPlacement)
    {
        ArgumentNullException.ThrowIfNull(backgroundDesktop);
        ArgumentNullException.ThrowIfNull(pinBaseImage);

        PhysicalRect virtualBounds = backgroundDesktop.VirtualBounds;
        int width = virtualBounds.Width;
        int height = virtualBounds.Height;
        if (width <= 0 || height <= 0)
            throw new ArgumentException("背景桌面边界无效（宽高必须大于 0）。", nameof(backgroundDesktop));

        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        CopyBackgroundPixels(backgroundDesktop, pixels, width, height, stride);
        OverlayPinBasePixels(pixels, width, height, stride, pinBaseImage, pinImageLocalPlacement);

        double dpiX = 96.0;
        double dpiY = 96.0;
        BitmapSource? backgroundImage = backgroundDesktop.Image;
        if (backgroundImage is not null)
        {
            if (IsFinite(backgroundImage.DpiX) && backgroundImage.DpiX > 0)
                dpiX = backgroundImage.DpiX;
            if (IsFinite(backgroundImage.DpiY) && backgroundImage.DpiY > 0)
                dpiY = backgroundImage.DpiY;
        }

        BitmapSource image = BitmapSource.Create(
            width, height, dpiX, dpiY, PixelFormats.Bgra32, null, pixels, stride);
        image.Freeze();

        return new CapturedDesktop
        {
            Image = image,
            BgraPixels = pixels,
            Stride = stride,
            VirtualBounds = virtualBounds,
            Monitors = backgroundDesktop.Monitors,
            PrimaryDpiScaleX = backgroundDesktop.PrimaryDpiScaleX,
            PrimaryDpiScaleY = backgroundDesktop.PrimaryDpiScaleY
        };
    }

    /// <summary>
    /// 构造纯深色画布（#FF14171C）的贴图编辑桌面，并在 image-local 坐标 pinImageLocalPlacement 处叠加 pinBaseImage。
    /// 适用于贴图尺寸大于桌面或无需真实桌面背景的场景。
    /// </summary>
    public static CapturedDesktop CreateSyntheticPinEditDesktop(
        BitmapSource pinBaseImage,
        PhysicalRect virtualBounds,
        PhysicalRect pinImageLocalPlacement,
        IReadOnlyList<MonitorInfo> monitors)
    {
        ArgumentNullException.ThrowIfNull(pinBaseImage);
        int width = virtualBounds.Width;
        int height = virtualBounds.Height;
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(virtualBounds), "画布宽高必须大于 0。");

        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0x1C;
            pixels[i + 1] = 0x17;
            pixels[i + 2] = 0x14;
            pixels[i + 3] = 0xFF;
        }

        OverlayPinBasePixels(pixels, width, height, stride, pinBaseImage, pinImageLocalPlacement);
        BitmapSource image = BitmapSource.Create(
            width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        image.Freeze();

        return new CapturedDesktop
        {
            Image = image,
            BgraPixels = pixels,
            Stride = stride,
            VirtualBounds = virtualBounds,
            Monitors = monitors ?? Array.Empty<MonitorInfo>()
        };
    }

    private static Typeface CreateTextTypeface(TextAnnotation text)
    {
        string familyName = string.IsNullOrWhiteSpace(text.FontFamily) ? FallbackFontFamily : text.FontFamily.Trim();
        try
        {
            return new Typeface(new FontFamily(familyName), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        }
        catch (ArgumentException)
        {
            return new Typeface(new FontFamily(FallbackFontFamily), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        }
    }

    /// <summary>编号标记专用粗体字型：优先 Microsoft YaHei UI，回退 Segoe UI。</summary>
    private static Typeface CreateMarkerTypeface()
    {
        try
        {
            return new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        }
        catch (ArgumentException)
        {
            return new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        }
    }

    private static BitmapSource EnsureBgra32Source(BitmapSource source)
    {
        if (source.Format == PixelFormats.Bgra32)
            return source;
        BitmapSource converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0.0);
        if (converted.CanFreeze && !converted.IsFrozen)
            converted.Freeze();
        return converted;
    }

    private static void CopyBackgroundPixels(CapturedDesktop background, byte[] destination, int width, int height, int destinationStride)
    {
        byte[]? sourcePixels = background.BgraPixels;
        int sourceStride = background.Stride;
        int rowBytes = checked(width * 4);
        bool sourceUsable = sourcePixels is not null &&
            sourceStride >= rowBytes &&
            (long)sourceStride * (height - 1) + rowBytes <= sourcePixels.LongLength;
        if (sourceUsable)
        {
            for (int y = 0; y < height; y++)
                Buffer.BlockCopy(sourcePixels!, y * sourceStride, destination, y * destinationStride, rowBytes);
            return;
        }

        BitmapSource? backgroundImage = background.Image;
        if (backgroundImage is null || backgroundImage.PixelWidth != width || backgroundImage.PixelHeight != height)
            return;
        BitmapSource bgraImage = EnsureBgra32Source(backgroundImage);
        bgraImage.CopyPixels(new System.Windows.Int32Rect(0, 0, width, height), destination, destinationStride, 0);
    }

    private static void OverlayPinBasePixels(
        byte[] destination,
        int destinationWidth,
        int destinationHeight,
        int destinationStride,
        BitmapSource pinBaseImage,
        PhysicalRect placement)
    {
        if (placement.IsEmpty || pinBaseImage.PixelWidth <= 0 || pinBaseImage.PixelHeight <= 0)
            return;

        BitmapSource bgraSource = EnsureBgra32Source(pinBaseImage);
        int sourceWidth = bgraSource.PixelWidth;
        int sourceHeight = bgraSource.PixelHeight;
        int sourceStride = checked(sourceWidth * 4);
        byte[] sourcePixels = new byte[checked(sourceStride * sourceHeight)];
        bgraSource.CopyPixels(sourcePixels, sourceStride, 0);

        long left = placement.X;
        long top = placement.Y;
        long right = left + placement.Width;
        long bottom = top + placement.Height;
        int clipLeft = (int)Math.Max(0L, left);
        int clipTop = (int)Math.Max(0L, top);
        int clipRight = (int)Math.Min((long)destinationWidth, right);
        int clipBottom = (int)Math.Min((long)destinationHeight, bottom);
        if (clipRight <= clipLeft || clipBottom <= clipTop)
            return;

        bool identitySize = placement.Width == sourceWidth && placement.Height == sourceHeight;
        for (int dstY = clipTop; dstY < clipBottom; dstY++)
        {
            long relativeY = (long)dstY - placement.Y;
            int srcY = identitySize
                ? (int)relativeY
                : (int)(relativeY * sourceHeight / placement.Height);
            if (srcY < 0 || srcY >= sourceHeight)
                continue;

            int dstRow = dstY * destinationStride;
            int srcRow = srcY * sourceStride;
            for (int dstX = clipLeft; dstX < clipRight; dstX++)
            {
                long relativeX = (long)dstX - placement.X;
                int srcX = identitySize
                    ? (int)relativeX
                    : (int)(relativeX * sourceWidth / placement.Width);
                if (srcX < 0 || srcX >= sourceWidth)
                    continue;

                int sourceIndex = srcRow + srcX * 4;
                int destinationIndex = dstRow + dstX * 4;
                byte sourceAlpha = sourcePixels[sourceIndex + 3];
                if (sourceAlpha == 255)
                {
                    destination[destinationIndex] = sourcePixels[sourceIndex];
                    destination[destinationIndex + 1] = sourcePixels[sourceIndex + 1];
                    destination[destinationIndex + 2] = sourcePixels[sourceIndex + 2];
                    destination[destinationIndex + 3] = 0xFF;
                }
                else if (sourceAlpha != 0)
                {
                    BlendStraightAlphaOver(sourcePixels, sourceIndex, destination, destinationIndex, sourceAlpha);
                }
            }
        }
    }

    private static void BlendStraightAlphaOver(byte[] source, int sourceIndex, byte[] destination, int destinationIndex, byte sourceAlpha)
    {
        int destinationAlpha = destination[destinationIndex + 3];
        int inverseSource = 255 - sourceAlpha;
        int outputAlpha = sourceAlpha + (destinationAlpha * inverseSource + 127) / 255;
        if (outputAlpha <= 0)
        {
            destination[destinationIndex] = 0;
            destination[destinationIndex + 1] = 0;
            destination[destinationIndex + 2] = 0;
            destination[destinationIndex + 3] = 0;
            return;
        }

        double sourceWeight = sourceAlpha / 255.0;
        double destinationWeight = (destinationAlpha / 255.0) * (inverseSource / 255.0);
        double outputAlphaNormalized = outputAlpha / 255.0;
        for (int channel = 0; channel < 3; channel++)
        {
            double value = (source[sourceIndex + channel] * sourceWeight + destination[destinationIndex + channel] * destinationWeight) / outputAlphaNormalized;
            destination[destinationIndex + channel] = (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);
        }
        destination[destinationIndex + 3] = (byte)Math.Min(255, outputAlpha);
    }

    private static SolidColorBrush CreateFrozenSolidBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateStrokePen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenSolidBrush(color), Math.Max(0.05, thickness))
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            DashCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();
        return pen;
    }

    private static double ResolveStrokeThickness(double thickness) =>
        double.IsFinite(thickness) && thickness > 0 ? thickness : 1.0;

    private const double MinimumFontSize = 8.0;
    private const double MaximumFontSize = 240.0;
    private const double DefaultFontSize = 22.0;

    private static double ResolveFontSize(double fontSize)
    {
        if (!double.IsFinite(fontSize) || fontSize <= 0)
            return DefaultFontSize;
        return Math.Clamp(fontSize, MinimumFontSize, MaximumFontSize);
    }

    private static bool IsFinite(double value) => double.IsFinite(value);

    private static Color MixColor(Color from, Color to, double amount)
    {
        byte Mix(byte a, byte b) => (byte)Math.Clamp(a + (b - a) * amount, 0, 255);
        return Color.FromArgb(from.A, Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
    }

    private static Rect CreateBounds(double x1, double y1, double x2, double y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));

    /// <summary>
    /// 实心渐变箭头：尾部细、向箭颈逐渐加宽，经内收的圆润肩部展开为饱满箭头。
    /// 短拖动时横向尺寸随长度整体收缩，保持头部长宽比，避免出现矮胖三角形。
    /// </summary>
    private static void DrawArrow(DrawingContext dc, Point start, Point end, double thickness, Color color)
    {
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (!double.IsFinite(length) || length < 0.05)
            return;

        double ux = dx / length;
        double uy = dy / length;
        double nx = -uy;
        double ny = ux;
        double t = Math.Max(0.05, thickness);

        double girth = Math.Clamp(length / (14.0 * t), 0.18, 1.0);
        double naturalHeadLength = 8.2 * t * girth;
        double headLength = Math.Min(naturalHeadLength, length * 0.64);
        if (headLength < naturalHeadLength)
            girth *= headLength / naturalHeadLength;

        double tailHalf = Math.Max(0.6 * t * girth, 0.25);
        double neckHalf = Math.Max(1.35 * t * girth, tailHalf * 1.25);
        double headHalf = Math.Max(4.0 * t * girth, neckHalf * 1.6);
        double headBaseS = length - headLength;
        double inset = Math.Min(headLength * 0.16, headBaseS * 0.4);
        double neckS = headBaseS - inset;

        Point Local(double s, double w) =>
            new(start.X + ux * s + nx * w, start.Y + uy * s + ny * w);

        double hh = headHalf;
        Point[] corners =
        {
            Local(0, -tailHalf),
            Local(neckS, -neckHalf),
            Local(headBaseS, -hh),
            Local(length, 0),
            Local(headBaseS, hh),
            Local(neckS, neckHalf),
            Local(0, tailHalf)
        };

        StreamGeometry geometry = BuildRoundedPolygon(corners, Math.Max(0.5, 0.95 * t * girth));

        var stops = new GradientStopCollection
        {
            new GradientStop(MixColor(color, Colors.White, 0.30), 0.0),
            new GradientStop(color, 0.55),
            new GradientStop(MixColor(color, Colors.Black, 0.08), 1.0)
        };
        var fill = new LinearGradientBrush(stops)
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = start,
            EndPoint = end,
            SpreadMethod = GradientSpreadMethod.Pad
        };
        fill.Freeze();

        dc.DrawGeometry(fill, null, geometry);
    }

    /// <summary>以二次贝塞尔圆角把闭合多边形加工为圆润轮廓。</summary>
    private static StreamGeometry BuildRoundedPolygon(Point[] corners, double radius)
    {
        int count = corners.Length;
        var entry = new Point[count];
        var exit = new Point[count];

        for (int i = 0; i < count; i++)
        {
            Point current = corners[i];
            Point previous = corners[(i - 1 + count) % count];
            Point next = corners[(i + 1) % count];
            double toPrevious = Distance(current, previous);
            double toNext = Distance(current, next);
            entry[i] = MoveToward(current, previous, Math.Min(radius, toPrevious * 0.45));
            exit[i] = MoveToward(current, next, Math.Min(radius, toNext * 0.45));
        }

        var geometry = new StreamGeometry();
        using (StreamGeometryContext ctx = geometry.Open())
        {
            ctx.BeginFigure(entry[0], true, true);
            ctx.QuadraticBezierTo(corners[0], exit[0], true, true);
            for (int i = 1; i < count; i++)
            {
                ctx.LineTo(entry[i], true, true);
                ctx.QuadraticBezierTo(corners[i], exit[i], true, true);
            }
        }
        geometry.Freeze();
        return geometry;
    }

    private static double Distance(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static Point MoveToward(Point from, Point toward, double distance)
    {
        if (distance <= 0)
            return from;
        double dx = toward.X - from.X;
        double dy = toward.Y - from.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (length <= 1e-9 || !double.IsFinite(length))
            return from;
        return new Point(from.X + dx / length * distance, from.Y + dy / length * distance);
    }

    private static bool TryGetDesktopPixels(
        CapturedDesktop? desktop,
        out int width,
        out int height,
        out int stride,
        out byte[] pixels)
    {
        width = 0;
        height = 0;
        stride = 0;
        pixels = Array.Empty<byte>();

        if (desktop is null)
            return false;

        byte[]? buffer = desktop.BgraPixels;
        int w = desktop.VirtualBounds.Width;
        int h = desktop.VirtualBounds.Height;
        int st = desktop.Stride;
        if (buffer is null || w <= 0 || h <= 0 || st <= 0)
            return false;
        if ((long)st < (long)w * 4)
            return false;

        long requiredLength = (long)st * (h - 1) + (long)w * 4;
        if (buffer.LongLength < requiredLength)
            return false;

        width = w;
        height = h;
        stride = st;
        pixels = buffer;
        return true;
    }

    /// <summary>
    /// 真正像素化马赛克：沿笔刷轨迹按步长插值，收集与笔刷圆盘（半径 BrushRadius）相交的网格格位，
    /// 每个格位对原始 BGRA 像素求块内平均 RGB，再以实心画刷填充映射后的块矩形。
    /// </summary>
    private static void DrawMosaicCore(
        DrawingContext dc,
        MosaicAnnotation mosaic,
        CapturedDesktop? desktop,
        double scaleX,
        double scaleY,
        double offsetX,
        double offsetY)
    {
        List<Point> points = mosaic.Points;
        if (points.Count == 0)
            return;

        int block = Math.Max(1, mosaic.BlockSize);
        double radius = mosaic.BrushRadius;
        if (!double.IsFinite(radius) || radius <= 0)
            radius = Math.Max(1.0, block * 0.75);
        radius = Math.Min(radius, 100000.0);

        bool hasPixels = TryGetDesktopPixels(desktop, out int imageWidth, out int imageHeight, out int stride, out byte[] pixels);
        double fallbackWidth = block * scaleX;
        double fallbackHeight = block * scaleY;
        double step = Math.Clamp(radius * 0.25, 0.5, Math.Max(0.5, block * 0.5));

        // 几何缓存只结算“新追加的点”，逐帧渲染只遍历已发现格位；像素均值与冻结画刷另按桌面像素数组缓存。
        MosaicGeometrySnapshot geometry = GetMosaicGeometry(mosaic, points, block, radius, step);
        MosaicCell[] cells = geometry.Cells;
        int cellCount = geometry.Count;
        for (int ci = 0; ci < cellCount; ci++)
        {
            MosaicCell cell = cells[ci];
            if (hasPixels)
            {
                MosaicCellSample sample = GetMosaicCellSample(
                    pixels, imageWidth, imageHeight, stride, block, cell.Gx, cell.Gy);
                if (!sample.Valid)
                    continue;

                double rx = (sample.Sx0 - offsetX) * scaleX;
                double ry = (sample.Sy0 - offsetY) * scaleY;
                double rw = (sample.Sx1 - sample.Sx0) * scaleX;
                double rh = (sample.Sy1 - sample.Sy0) * scaleY;
                if (!(rw > 0) || !(rh > 0) || !IsFinite(rx) || !IsFinite(ry))
                    continue;

                dc.DrawRectangle(
                    sample.Brush,
                    null,
                    new Rect(rx, ry, rw + MosaicSeamOverlap, rh + MosaicSeamOverlap));
            }
            else
            {
                double rx = ((double)cell.Gx * block - offsetX) * scaleX;
                double ry = ((double)cell.Gy * block - offsetY) * scaleY;
                double rw = fallbackWidth;
                double rh = fallbackHeight;
                if (!(rw > 0) || !(rh > 0) || !IsFinite(rx) || !IsFinite(ry))
                    continue;

                dc.DrawRectangle(
                    MosaicFallbackBrush,
                    null,
                    new Rect(rx, ry, rw + MosaicSeamOverlap, rh + MosaicSeamOverlap));
            }
        }
    }

    private readonly struct MosaicCell
    {
        public readonly int Gx;
        public readonly int Gy;

        public MosaicCell(int gx, int gy)
        {
            Gx = gx;
            Gy = gy;
        }
    }

    private readonly struct MosaicCellSample
    {
        public static readonly MosaicCellSample Invalid = default;

        public readonly bool Valid;
        public readonly int Sx0;
        public readonly int Sy0;
        public readonly int Sx1;
        public readonly int Sy1;
        public readonly SolidColorBrush? Brush;

        public MosaicCellSample(bool valid, int sx0, int sy0, int sx1, int sy1, SolidColorBrush? brush)
        {
            Valid = valid;
            Sx0 = sx0;
            Sy0 = sy0;
            Sx1 = sx1;
            Sy1 = sy1;
            Brush = brush;
        }
    }

    private sealed class MosaicDesktopCache
    {
        public readonly object Gate = new();
        public readonly Dictionary<(int Block, int Gx, int Gy), MosaicCellSample> Samples = new();
        public readonly Dictionary<int, SolidColorBrush> Brushes = new();
        public int Width;
        public int Height;
        public int Stride;
        public bool HasGeometry;
    }

    private sealed class MosaicGeometrySnapshot
    {
        public readonly MosaicCell[] Cells;
        public readonly int Count;

        public MosaicGeometrySnapshot(MosaicCell[] cells, int count)
        {
            Cells = cells;
            Count = count;
        }
    }

    private sealed class MosaicGeometryBuilder
    {
        public readonly int Block;
        public readonly double Radius;
        public readonly double Step;
        public readonly HashSet<long> Visited = new();
        public MosaicCell[] Cells = Array.Empty<MosaicCell>();
        public int CellCount;
        public Point[] Prefix = Array.Empty<Point>();
        public int ProcessedCount;
        public bool HasPrevious;
        public Point Previous;
        public MosaicGeometrySnapshot? Snapshot;

        public MosaicGeometryBuilder(int block, double radius, double step)
        {
            Block = block;
            Radius = radius;
            Step = step;
        }
    }

    private sealed class MosaicGeometryCache
    {
        public readonly object Gate = new();
        public MosaicGeometryBuilder? Builder;
    }

    private static readonly ConditionalWeakTable<byte[], MosaicDesktopCache> MosaicDesktopCaches = new();
    private static readonly ConditionalWeakTable<MosaicAnnotation, MosaicGeometryCache> MosaicGeometryCaches = new();

    private static MosaicCellSample GetMosaicCellSample(
        byte[] pixels,
        int width,
        int height,
        int stride,
        int block,
        int gx,
        int gy)
    {
        MosaicDesktopCache cache = MosaicDesktopCaches.GetValue(pixels, static _ => new MosaicDesktopCache());
        lock (cache.Gate)
        {
            // 同一像素数组若被以不同宽高/行距重新解释，旧采样坐标不再成立，整体作废。
            if (!cache.HasGeometry || cache.Width != width || cache.Height != height || cache.Stride != stride)
            {
                cache.Width = width;
                cache.Height = height;
                cache.Stride = stride;
                cache.HasGeometry = true;
                cache.Samples.Clear();
                cache.Brushes.Clear();
            }

            var key = (block, gx, gy);
            if (cache.Samples.TryGetValue(key, out MosaicCellSample cached))
                return cached;

            MosaicCellSample sample = ComputeMosaicCellSample(pixels, width, height, stride, block, gx, gy, cache.Brushes);
            cache.Samples[key] = sample;
            return sample;
        }
    }

    private static MosaicCellSample ComputeMosaicCellSample(
        byte[] pixels,
        int imageWidth,
        int imageHeight,
        int stride,
        int block,
        int gx,
        int gy,
        Dictionary<int, SolidColorBrush> pixelBrushCache)
    {
        long cellLeft = (long)gx * block;
        long cellTop = (long)gy * block;
        long cellRight = cellLeft + block;
        long cellBottom = cellTop + block;
        if (cellRight <= 0 || cellBottom <= 0 || cellLeft >= imageWidth || cellTop >= imageHeight)
            return MosaicCellSample.Invalid;

        int sx0 = (int)Math.Max(0L, cellLeft);
        int sy0 = (int)Math.Max(0L, cellTop);
        int sx1 = (int)Math.Min(imageWidth, cellRight);
        int sy1 = (int)Math.Min(imageHeight, cellBottom);
        if (sx1 <= sx0 || sy1 <= sy0)
            return MosaicCellSample.Invalid;

        long sumR = 0;
        long sumG = 0;
        long sumB = 0;
        long count = 0;
        for (int y = sy0; y < sy1; y++)
        {
            int index = y * stride + sx0 * 4;
            for (int x = sx0; x < sx1; x++, index += 4)
            {
                sumB += pixels[index];
                sumG += pixels[index + 1];
                sumR += pixels[index + 2];
                count++;
            }
        }

        if (count == 0)
            return MosaicCellSample.Invalid;

        var color = Color.FromRgb(
            (byte)(sumR / count),
            (byte)(sumG / count),
            (byte)(sumB / count));
        int colorKey = (color.R << 16) | (color.G << 8) | color.B;
        if (!pixelBrushCache.TryGetValue(colorKey, out SolidColorBrush? pixelBrush))
        {
            pixelBrush = CreateFrozenSolidBrush(color);
            pixelBrushCache[colorKey] = pixelBrush;
        }

        return new MosaicCellSample(true, sx0, sy0, sx1, sy1, pixelBrush);
    }

    private static MosaicGeometrySnapshot GetMosaicGeometry(
        MosaicAnnotation mosaic,
        List<Point> points,
        int block,
        double radius,
        double step)
    {
        MosaicGeometryCache cache = MosaicGeometryCaches.GetValue(mosaic, static _ => new MosaicGeometryCache());
        lock (cache.Gate)
        {
            MosaicGeometryBuilder? builder = cache.Builder;
            bool reusable = builder is not null
                && builder.Block == block
                && BitEquals(builder.Radius, radius)
                && BitEquals(builder.Step, step)
                && builder.ProcessedCount <= points.Count
                && PrefixMatches(builder.Prefix, builder.ProcessedCount, points);

            if (!reusable)
            {
                builder = new MosaicGeometryBuilder(block, radius, step);
                cache.Builder = builder;
            }
            else if (builder!.ProcessedCount == points.Count)
            {
                return builder.Snapshot!;
            }

            AppendMosaicPoints(builder!, points);
            var snapshot = new MosaicGeometrySnapshot(builder!.Cells, builder.CellCount);
            builder.Snapshot = snapshot;
            return snapshot;
        }
    }

    private static bool BitEquals(double a, double b) =>
        BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    private static bool PrefixMatches(Point[] prefix, int count, List<Point> points)
    {
        for (int i = 0; i < count; i++)
        {
            Point cached = prefix[i];
            Point current = points[i];
            if (!BitEquals(cached.X, current.X) || !BitEquals(cached.Y, current.Y))
                return false;
        }
        return true;
    }

    private static void AppendMosaicPoints(MosaicGeometryBuilder builder, List<Point> points)
    {
        int total = points.Count;
        if (builder.Prefix.Length < total)
        {
            int capacity = Math.Max(16, builder.Prefix.Length);
            while (capacity < total)
                capacity = capacity <= int.MaxValue / 2 ? capacity * 2 : total;
            Array.Resize(ref builder.Prefix, capacity);
        }

        for (int i = builder.ProcessedCount; i < total; i++)
        {
            Point raw = points[i];
            builder.Prefix[i] = raw;
            if (!IsFinite(raw.X) || !IsFinite(raw.Y))
            {
                builder.HasPrevious = false;
                builder.ProcessedCount = i + 1;
                continue;
            }

            if (!builder.HasPrevious)
            {
                StampMosaicCell(builder, raw.X, raw.Y);
                builder.Previous = raw;
                builder.HasPrevious = true;
                builder.ProcessedCount = i + 1;
                continue;
            }

            double dx = raw.X - builder.Previous.X;
            double dy = raw.Y - builder.Previous.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (double.IsFinite(distance) && distance > 0)
            {
                double segmentCount = Math.Ceiling(distance / builder.Step);
                int steps = (int)Math.Min(2_000_000.0, Math.Max(1.0, segmentCount));
                for (int s = 1; s <= steps; s++)
                {
                    double t = (double)s / steps;
                    StampMosaicCell(builder, builder.Previous.X + dx * t, builder.Previous.Y + dy * t);
                }
            }

            builder.Previous = raw;
            builder.ProcessedCount = i + 1;
        }
    }

    private static void StampMosaicCell(MosaicGeometryBuilder builder, double px, double py)
    {
        double radius = builder.Radius;
        double radiusSquared = radius * radius;
        int block = builder.Block;
        double minX = px - radius;
        double maxX = px + radius;
        double minY = py - radius;
        double maxY = py + radius;

        double gx0d = Math.Floor(minX / block);
        double gx1d = Math.Floor(maxX / block);
        double gy0d = Math.Floor(minY / block);
        double gy1d = Math.Floor(maxY / block);
        if (!double.IsFinite(gx0d) || !double.IsFinite(gx1d) || !double.IsFinite(gy0d) || !double.IsFinite(gy1d) ||
            gx0d < int.MinValue || gx1d > int.MaxValue || gy0d < int.MinValue || gy1d > int.MaxValue)
            return;

        int gx0 = (int)gx0d;
        int gx1 = (int)gx1d;
        int gy0 = (int)gy0d;
        int gy1 = (int)gy1d;

        for (int gy = gy0; gy <= gy1; gy++)
        {
            double top = (double)gy * block;
            double bottom = top + block;
            double nearestY = Math.Clamp(py, top, bottom);
            double deltaY = py - nearestY;
            for (int gx = gx0; gx <= gx1; gx++)
            {
                double left = (double)gx * block;
                double right = left + block;
                double nearestX = Math.Clamp(px, left, right);
                double deltaX = px - nearestX;
                if (deltaX * deltaX + deltaY * deltaY > radiusSquared)
                    continue;

                long key = ((long)gx << 32) | (uint)gy;
                if (!builder.Visited.Add(key))
                    continue;

                if (builder.CellCount == builder.Cells.Length)
                {
                    int capacity = builder.Cells.Length == 0 ? 64 : builder.Cells.Length * 2;
                    if (capacity < 0)
                        capacity = builder.CellCount + 1;
                    Array.Resize(ref builder.Cells, capacity);
                }
                builder.Cells[builder.CellCount++] = new MosaicCell(gx, gy);
            }
        }
    }

    /// <summary>逐行绘制文字：先画淡暗色投影，再画主色文字；支持多行与字体回退。</summary>
    private static void DrawTextCore(DrawingContext dc, TextAnnotation text, double x, double y, double avgScale)
    {
        if (string.IsNullOrWhiteSpace(text.Text))
            return;

        double fontSize = ResolveFontSize(text.FontSize) * avgScale;
        if (!double.IsFinite(fontSize) || fontSize <= 0.01)
            return;

        Typeface typeface = CreateTextTypeface(text);

        SolidColorBrush mainBrush = CreateFrozenSolidBrush(text.StrokeColor);
        SolidColorBrush shadowBrush = CreateFrozenSolidBrush(Color.FromArgb(0x50, 0x00, 0x00, 0x00));
        CultureInfo culture = CultureInfo.CurrentUICulture;

        string normalized = text.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        var probe = new FormattedText("Ag国", culture, FlowDirection.LeftToRight, typeface, fontSize, mainBrush, 1.0);
        double lineHeight = Math.Max(probe.Height, fontSize * 1.15);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
                continue;

            double lineY = y + i * lineHeight;
            var shadow = new FormattedText(line, culture, FlowDirection.LeftToRight, typeface, fontSize, shadowBrush, 1.0);
            dc.DrawText(shadow, new Point(x + 1.0, lineY + 1.0));

            var main = new FormattedText(line, culture, FlowDirection.LeftToRight, typeface, fontSize, mainBrush, 1.0);
            dc.DrawText(main, new Point(x, lineY));
        }
    }

    private readonly struct RenderContext
    {
        private readonly DrawingContext _dc;
        private readonly CapturedDesktop? _desktop;
        private readonly double _scaleX;
        private readonly double _scaleY;
        private readonly double _offsetX;
        private readonly double _offsetY;
        private readonly double _avgScale;

        public RenderContext(
            DrawingContext dc,
            CapturedDesktop? desktop,
            double scaleX,
            double scaleY,
            double offsetX,
            double offsetY)
        {
            _dc = dc;
            _desktop = desktop;
            _scaleX = scaleX;
            _scaleY = scaleY;
            _offsetX = offsetX;
            _offsetY = offsetY;
            _avgScale = (scaleX + scaleY) * 0.5;
        }

        public void Draw(AnnotationItem item)
        {
            switch (item)
            {
                case ShapeAnnotation shape:
                    DrawShape(shape);
                    break;
                case BrushAnnotation brush:
                    DrawBrushPath(brush);
                    break;
                case MosaicAnnotation mosaic:
                    DrawMosaic(mosaic);
                    break;
                case TextAnnotation text:
                    DrawText(text);
                    break;
                case NumberMarkerAnnotation marker:
                    DrawNumberMarker(marker);
                    break;
                case HighlighterAnnotation highlighter:
                    DrawHighlighter(highlighter);
                    break;
            }
        }

        private double MapX(double imageX) => (imageX - _offsetX) * _scaleX;

        private double MapY(double imageY) => (imageY - _offsetY) * _scaleY;

        private void DrawShape(ShapeAnnotation shape)
        {
            if (!IsFinite(shape.StartX) || !IsFinite(shape.StartY) ||
                !IsFinite(shape.EndX) || !IsFinite(shape.EndY))
                return;

            double x1 = MapX(shape.StartX);
            double y1 = MapY(shape.StartY);
            double x2 = MapX(shape.EndX);
            double y2 = MapY(shape.EndY);
            if (!IsFinite(x1) || !IsFinite(y1) || !IsFinite(x2) || !IsFinite(y2))
                return;

            double thickness = ResolveStrokeThickness(shape.StrokeThickness) * _avgScale;
            Color color = shape.StrokeColor;

            switch (shape.ShapeKind)
            {
                case AnnotationToolKind.Rectangle:
                {
                    Rect bounds = CreateBounds(x1, y1, x2, y2);
                    Pen pen = CreateStrokePen(color, thickness);
                    _dc.DrawRectangle(null, pen, bounds);
                    break;
                }
                case AnnotationToolKind.Ellipse:
                {
                    Rect bounds = CreateBounds(x1, y1, x2, y2);
                    Pen pen = CreateStrokePen(color, thickness);
                    _dc.DrawEllipse(
                        null,
                        pen,
                        new Point(bounds.X + bounds.Width * 0.5, bounds.Y + bounds.Height * 0.5),
                        bounds.Width * 0.5,
                        bounds.Height * 0.5);
                    break;
                }
                case AnnotationToolKind.Arrow:
                    DrawArrow(_dc, new Point(x1, y1), new Point(x2, y2), thickness, color);
                    break;
            }
        }

        private void DrawBrushPath(BrushAnnotation brush)
        {
            List<Point> source = brush.Points;
            if (source.Count == 0)
                return;

            double thickness = Math.Max(0.05, ResolveStrokeThickness(brush.StrokeThickness) * _avgScale);
            var mapped = new List<Point>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                Point point = source[i];
                if (!IsFinite(point.X) || !IsFinite(point.Y))
                    continue;
                double mx = MapX(point.X);
                double my = MapY(point.Y);
                if (!IsFinite(mx) || !IsFinite(my))
                    continue;
                mapped.Add(new Point(mx, my));
            }

            if (mapped.Count == 0)
                return;

            if (mapped.Count == 1)
            {
                _dc.DrawEllipse(
                    CreateFrozenSolidBrush(brush.StrokeColor),
                    null,
                    mapped[0],
                    thickness * 0.5,
                    thickness * 0.5);
                return;
            }

            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(mapped[0], false, false);
                for (int i = 1; i < mapped.Count - 1; i++)
                {
                    Point control = mapped[i];
                    Point next = mapped[i + 1];
                    Point midpoint = new((control.X + next.X) * 0.5, (control.Y + next.Y) * 0.5);
                    ctx.QuadraticBezierTo(control, midpoint, true, true);
                }
                ctx.LineTo(mapped[mapped.Count - 1], true, true);
            }
            geometry.Freeze();

            _dc.DrawGeometry(null, CreateStrokePen(brush.StrokeColor, thickness), geometry);
        }

        private void DrawMosaic(MosaicAnnotation mosaic) =>
            DrawMosaicCore(_dc, mosaic, _desktop, _scaleX, _scaleY, _offsetX, _offsetY);

        private void DrawText(TextAnnotation text)
        {
            double x = MapX(text.X);
            double y = MapY(text.Y);
            if (!IsFinite(x) || !IsFinite(y))
                return;
            DrawTextCore(_dc, text, x, y, _avgScale);
        }

        /// <summary>
        /// 编号标记：暗色柔和投影 (+1, +1.5) → 主色实心圆 → 白色外描边 → 居中白色粗体数字。
        /// 半径随平均缩放自适应且不小于 8 DIP；1 位数与 2 位数分别使用 r*1.15 / r*0.96 字号。
        /// </summary>
        private void DrawNumberMarker(NumberMarkerAnnotation marker)
        {
            if (!IsFinite(marker.X) || !IsFinite(marker.Y))
                return;

            double cx = MapX(marker.X);
            double cy = MapY(marker.Y);
            if (!IsFinite(cx) || !IsFinite(cy))
                return;

            double sourceRadius = IsFinite(marker.Radius) && marker.Radius > 0 ? marker.Radius : 14.0;
            double r = Math.Max(8.0, sourceRadius * _avgScale);
            if (!IsFinite(r))
                return;

            // 1) 轻柔和暗色阴影圆：向右下偏移 (+1, +1.5)，让编号圆点从任意底图上浮起。
            SolidColorBrush shadowBrush = CreateFrozenSolidBrush(Color.FromArgb(0x55, 0x00, 0x00, 0x00));
            _dc.DrawEllipse(shadowBrush, null, new Point(cx + 1.0, cy + 1.5), r, r);

            // 2) 主色实心圆 + 清晰白色外描边。
            SolidColorBrush fillBrush = CreateFrozenSolidBrush(marker.StrokeColor);
            _dc.DrawEllipse(fillBrush, null, new Point(cx, cy), r, r);
            Pen outlinePen = CreateStrokePen(Colors.White, Math.Max(1.5, r * 0.11));
            _dc.DrawEllipse(null, outlinePen, new Point(cx, cy), r, r);

            // 3) 白色粗体数字：按位数自适应字号，按 FormattedText 的 Width/Height 精确居中于圆心。
            int number = Math.Clamp(marker.Number, 1, 99);
            string label = number.ToString(CultureInfo.InvariantCulture);
            double fontSize = r * (label.Length <= 1 ? 1.15 : 0.96);
            if (!IsFinite(fontSize) || fontSize <= 0.01)
                return;

            Typeface typeface = CreateMarkerTypeface();
            SolidColorBrush textBrush = CreateFrozenSolidBrush(Colors.White);
            var formatted = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                fontSize,
                textBrush,
                1.0);
            _dc.DrawText(formatted, new Point(cx - formatted.Width * 0.5, cy - formatted.Height * 0.5));
        }

        /// <summary>
        /// 荧光笔：整笔只做一次 PushOpacity，作用域内用 100% 不透明墨水绘制单条完整 StreamGeometry
        /// （单点则画实心圆），由合成层统一施加透明度——拐点、相邻线段与自交处都不会叠加变黑。
        /// </summary>
        private void DrawHighlighter(HighlighterAnnotation highlighter)
        {
            List<Point> source = highlighter.Points;
            if (source.Count == 0)
                return;

            var mapped = new List<Point>(source.Count);
            for (int i = 0; i < source.Count; i++)
            {
                Point point = source[i];
                if (!IsFinite(point.X) || !IsFinite(point.Y))
                    continue;
                double mx = MapX(point.X);
                double my = MapY(point.Y);
                if (!IsFinite(mx) || !IsFinite(my))
                    continue;
                mapped.Add(new Point(mx, my));
            }

            if (mapped.Count == 0)
                return;

            double thickness = IsFinite(highlighter.StrokeThickness)
                ? Math.Max(4.0, highlighter.StrokeThickness * _avgScale)
                : 4.0;
            if (!IsFinite(thickness))
                return;

            double opacity = IsFinite(highlighter.Opacity)
                ? Math.Clamp(highlighter.Opacity, 0.08, 0.90)
                : 0.42;

            // 完全不透明的 RGB 墨水：透明度只由外层 PushOpacity 统一施加。
            Color inkColor = Color.FromRgb(highlighter.StrokeColor.R, highlighter.StrokeColor.G, highlighter.StrokeColor.B);
            SolidColorBrush inkBrush = CreateFrozenSolidBrush(inkColor);
            Pen inkPen = CreateStrokePen(inkColor, thickness);

            _dc.PushOpacity(opacity);
            try
            {
                if (mapped.Count == 1)
                {
                    _dc.DrawEllipse(inkBrush, null, mapped[0], thickness * 0.5, thickness * 0.5);
                    return;
                }

                var geometry = new StreamGeometry();
                using (StreamGeometryContext ctx = geometry.Open())
                {
                    ctx.BeginFigure(mapped[0], false, false);
                    for (int i = 1; i < mapped.Count - 1; i++)
                    {
                        Point control = mapped[i];
                        Point next = mapped[i + 1];
                        Point midpoint = new((control.X + next.X) * 0.5, (control.Y + next.Y) * 0.5);
                        ctx.QuadraticBezierTo(control, midpoint, true, true);
                    }
                    ctx.LineTo(mapped[mapped.Count - 1], true, true);
                }
                geometry.Freeze();

                _dc.DrawGeometry(null, inkPen, geometry);
            }
            finally
            {
                _dc.Pop();
            }
        }
    }
}
