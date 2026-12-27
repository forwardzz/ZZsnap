using System.Windows;
using System.Windows.Media;

namespace ZZsnap.Models;

public enum AnnotationToolKind
{
    None,
    Rectangle,
    Ellipse,
    Arrow,
    Brush,
    Mosaic,
    Text,
    NumberMarker,
    Highlighter
}

public abstract class AnnotationItem
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public abstract AnnotationToolKind Kind { get; }
    public System.Windows.Media.Color StrokeColor { get; set; } = System.Windows.Media.Color.FromRgb(0xFF, 0x3B, 0x30);
    public double StrokeThickness { get; set; } = 3.0;

    /// <summary>深拷贝当前标注（含 Id、样式与全部专有字段，集合字段独立复制）。</summary>
    public abstract AnnotationItem Clone();

    /// <summary>深拷贝并把图像像素坐标整体平移 (dx, dy)，不修改当前实例。</summary>
    public abstract AnnotationItem CreateTranslated(double dx, double dy);
}

public sealed class ShapeAnnotation : AnnotationItem
{
    public required AnnotationToolKind ShapeKind { get; init; }
    public override AnnotationToolKind Kind => ShapeKind;
    public double StartX { get; set; }
    public double StartY { get; set; }
    public double EndX { get; set; }
    public double EndY { get; set; }

    public override ShapeAnnotation Clone() => new()
    {
        Id = Id,
        ShapeKind = ShapeKind,
        StrokeColor = StrokeColor,
        StrokeThickness = StrokeThickness,
        StartX = StartX,
        StartY = StartY,
        EndX = EndX,
        EndY = EndY
    };

    public override ShapeAnnotation CreateTranslated(double dx, double dy)
    {
        ShapeAnnotation clone = Clone();
        clone.StartX += dx;
        clone.StartY += dy;
        clone.EndX += dx;
        clone.EndY += dy;
        return clone;
    }
}

public sealed class BrushAnnotation : AnnotationItem
{
    public override AnnotationToolKind Kind => AnnotationToolKind.Brush;
    public List<System.Windows.Point> Points { get; } = new();

    public override BrushAnnotation Clone()
    {
        var clone = new BrushAnnotation
        {
            Id = Id,
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness
        };
        clone.Points.AddRange(Points);
        return clone;
    }

    public override BrushAnnotation CreateTranslated(double dx, double dy)
    {
        var clone = new BrushAnnotation
        {
            Id = Id,
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness
        };
        for (int i = 0; i < Points.Count; i++)
        {
            System.Windows.Point point = Points[i];
            clone.Points.Add(new System.Windows.Point(point.X + dx, point.Y + dy));
        }
        return clone;
    }
}

public sealed class MosaicAnnotation : AnnotationItem
{
    public override AnnotationToolKind Kind => AnnotationToolKind.Mosaic;
    public List<System.Windows.Point> Points { get; } = new();
    public int BlockSize { get; set; } = 12;
    public double BrushRadius { get; set; } = 16.0;

    public override MosaicAnnotation Clone()
    {
        var clone = new MosaicAnnotation
        {
            Id = Id,
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness,
            BlockSize = BlockSize,
            BrushRadius = BrushRadius
        };
        clone.Points.AddRange(Points);
        return clone;
    }

    public override MosaicAnnotation CreateTranslated(double dx, double dy)
    {
        var clone = new MosaicAnnotation
        {
            Id = Id,
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness,
            BlockSize = BlockSize,
            BrushRadius = BrushRadius
        };
        for (int i = 0; i < Points.Count; i++)
        {
            System.Windows.Point point = Points[i];
            clone.Points.Add(new System.Windows.Point(point.X + dx, point.Y + dy));
        }
        return clone;
    }
}

public sealed class TextAnnotation : AnnotationItem
{
    public override AnnotationToolKind Kind => AnnotationToolKind.Text;
    public double X { get; set; }
    public double Y { get; set; }
    public string Text { get; set; } = string.Empty;
    public double FontSize { get; set; } = 22.0;
    public string FontFamily { get; set; } = "Microsoft YaHei UI";

    public override TextAnnotation Clone() => new()
    {
        Id = Id,
        StrokeColor = StrokeColor,
        StrokeThickness = StrokeThickness,
        X = X,
        Y = Y,
        Text = Text,
        FontSize = FontSize,
        FontFamily = FontFamily
    };

    public override TextAnnotation CreateTranslated(double dx, double dy)
    {
        TextAnnotation clone = Clone();
        clone.X += dx;
        clone.Y += dy;
        return clone;
    }
}

/// <summary>编号标记：在截图上绘制带白色描边的实心圆与居中白色粗体序号（1..99）。</summary>
public sealed class NumberMarkerAnnotation : AnnotationItem
{
    public override AnnotationToolKind Kind => AnnotationToolKind.NumberMarker;
    public double X { get; set; }
    public double Y { get; set; }
    public int Number { get; set; } = 1; // 1..99
    public double Radius { get; set; } = 14.0;

    public override NumberMarkerAnnotation Clone() => new()
    {
        Id = Id,
        StrokeColor = StrokeColor,
        StrokeThickness = StrokeThickness,
        X = X,
        Y = Y,
        Number = Number,
        Radius = Radius
    };

    public override NumberMarkerAnnotation CreateTranslated(double dx, double dy)
    {
        NumberMarkerAnnotation clone = Clone();
        clone.X += dx;
        clone.Y += dy;
        return clone;
    }
}

/// <summary>荧光笔：整笔以统一透明度渲染的连续高亮轨迹，Points 为图像像素坐标。</summary>
public sealed class HighlighterAnnotation : AnnotationItem
{
    public override AnnotationToolKind Kind => AnnotationToolKind.Highlighter;
    public List<System.Windows.Point> Points { get; } = new();
    public double Opacity { get; set; } = 0.42;

    public override HighlighterAnnotation Clone()
    {
        var clone = new HighlighterAnnotation
        {
            Id = Id,
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness,
            Opacity = Opacity
        };
        clone.Points.AddRange(Points);
        return clone;
    }

    public override HighlighterAnnotation CreateTranslated(double dx, double dy)
    {
        var clone = new HighlighterAnnotation
        {
            Id = Id,
            StrokeColor = StrokeColor,
            StrokeThickness = StrokeThickness,
            Opacity = Opacity
        };
        for (int i = 0; i < Points.Count; i++)
        {
            System.Windows.Point point = Points[i];
            clone.Points.Add(new System.Windows.Point(point.X + dx, point.Y + dy));
        }
        return clone;
    }
}

/// <summary>
/// 标注几何约束策略（纯静态、无状态）：
/// 矩形/椭圆吸附为严格正方形/正圆；箭头/画笔/荧光笔吸附到最近的 45° 整数倍方向并保持长度。
/// </summary>
public static class AnnotationGeometryPolicy
{
    private static readonly double DiagonalUnit = Math.Sqrt(0.5);

    public static System.Windows.Point ApplyConstraint(
        AnnotationToolKind kind,
        System.Windows.Point start,
        System.Windows.Point rawEnd,
        bool constrain)
    {
        if (!constrain ||
            !double.IsFinite(start.X) || !double.IsFinite(start.Y) ||
            !double.IsFinite(rawEnd.X) || !double.IsFinite(rawEnd.Y))
            return rawEnd;

        double dx = rawEnd.X - start.X;
        double dy = rawEnd.Y - start.Y;
        if (!double.IsFinite(dx) || !double.IsFinite(dy))
            return rawEnd;

        if (kind == AnnotationToolKind.Rectangle || kind == AnnotationToolKind.Ellipse)
        {
            double side = Math.Max(Math.Abs(dx), Math.Abs(dy));
            double signX = dx < 0 ? -1.0 : 1.0;
            double signY = dy < 0 ? -1.0 : 1.0;
            return new System.Windows.Point(start.X + signX * side, start.Y + signY * side);
        }

        if (kind == AnnotationToolKind.Arrow || kind == AnnotationToolKind.Brush || kind == AnnotationToolKind.Highlighter)
        {
            double length = Hypot(dx, dy);
            if (!double.IsFinite(length) || length < 1e-6)
                return start;

            double angle = Math.Atan2(dy, dx);
            double step = Math.PI / 4.0;
            int octant = (int)Math.Round(angle / step, MidpointRounding.AwayFromZero);
            octant = ((octant % 8) + 8) % 8;

            double ux;
            double uy;
            switch (octant)
            {
                case 0: ux = 1.0; uy = 0.0; break;
                case 1: ux = DiagonalUnit; uy = DiagonalUnit; break;
                case 2: ux = 0.0; uy = 1.0; break;
                case 3: ux = -DiagonalUnit; uy = DiagonalUnit; break;
                case 4: ux = -1.0; uy = 0.0; break;
                case 5: ux = -DiagonalUnit; uy = -DiagonalUnit; break;
                case 6: ux = 0.0; uy = -1.0; break;
                default: ux = DiagonalUnit; uy = -DiagonalUnit; break;
            }

            return new System.Windows.Point(start.X + ux * length, start.Y + uy * length);
        }

        return rawEnd;
    }

    /// <summary>数值稳定的向量长度（等价 Math.Hypot，避免大分量平方溢出）。</summary>
    private static double Hypot(double dx, double dy)
    {
        double ax = Math.Abs(dx);
        double ay = Math.Abs(dy);
        double max = Math.Max(ax, ay);
        double min = Math.Min(ax, ay);
        if (max == 0)
            return 0;
        double ratio = min / max;
        return max * Math.Sqrt(1.0 + ratio * ratio);
    }
}
