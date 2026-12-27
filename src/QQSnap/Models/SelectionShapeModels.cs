using Point = System.Windows.Point;

namespace QQSnap.Models;

/// <summary>选区形状来源：矩形、逐点点击闭合的多边形、或自由拖拽套索。</summary>
public enum SelectionShapeMode
{
    Rectangle,
    Polygon,
    Freeform
}

/// <summary>
/// 多边形选区：ImagePoints 为虚拟桌面图像局部坐标系下的顶点序列（可包含闭合重复末点），
/// BoundingBox 为裁剪后的整数物理像素外接框，SourceMode 记录形状来源。
/// </summary>
public sealed record PolygonSelectionRegion(
    IReadOnlyList<Point> ImagePoints,
    PhysicalRect BoundingBox,
    SelectionShapeMode SourceMode)
{
    public bool IsValid => ImagePoints is not null && ImagePoints.Count >= 3 && !BoundingBox.IsEmpty;

    /// <summary>把 ImagePoints 平整到选区外接框局部像素坐标：x' = x - BoundingBox.X，y' = y - BoundingBox.Y。</summary>
    public IReadOnlyList<Point> ToLocalPoints()
    {
        if (ImagePoints is null || ImagePoints.Count == 0)
            return Array.Empty<Point>();

        int offsetX = BoundingBox.X;
        int offsetY = BoundingBox.Y;
        var local = new Point[ImagePoints.Count];
        for (int i = 0; i < ImagePoints.Count; i++)
        {
            Point point = ImagePoints[i];
            local[i] = new Point(point.X - offsetX, point.Y - offsetY);
        }

        return local;
    }
}
