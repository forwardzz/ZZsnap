using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using ZZsnap.Models;
using Color = System.Windows.Media.Color;
using FillRule = System.Windows.Media.FillRule;
using FormatConvertedBitmap = System.Windows.Media.Imaging.FormatConvertedBitmap;
using Point = System.Windows.Point;
using PixelFormats = System.Windows.Media.PixelFormats;
using StreamGeometry = System.Windows.Media.StreamGeometry;
using StreamGeometryContext = System.Windows.Media.StreamGeometryContext;

namespace ZZsnap.Services;

/// <summary>
/// 多边形/自由套索选区的纯几何与像素合成策略：无 UI 状态依赖，100% 可确定性单测。
/// 坐标约定：输入输出均为 Image Pixel Space（虚拟桌面物理像素坐标）；
/// 几何映射 x' = (x - offsetX) * scaleX，y' = (y - offsetY) * scaleY。
/// </summary>
public static class PolygonSelectionPolicy
{
    public const double DefaultFreeformSimplifyEpsilon = 2.0;
    public const double DefaultCloseSnapRadiusPx = 12.0;
    public const double MinValidPolygonArea = 16.0;

    // 相邻点去重阈值：距离严格小于 0.5 px 视为重复/近距抖动。
    private const double DuplicatePointMinDistance = 0.5;
    private const double DuplicatePointMinDistanceSquared = DuplicatePointMinDistance * DuplicatePointMinDistance;

    // 边上判定容差：以像素为量纲的极小值，避免浮点交叉积把严格落边点误判到边外。
    private const double BoundaryTolerance = 1e-9;

    // 几何构建时丢弃相邻重合顶点的阈值（1e-6 px），防止零长度边污染裁剪几何。
    private const double GeometryDuplicateEpsilonSquared = 1e-12;

    /// <summary>
    /// Ramer-Douglas-Peucker 折线抽稀：先剔除相邻重复/近距点（&lt; 0.5 px）并保留首尾，再以点线距离递归分割（显式栈，无爆栈风险）。
    /// 输入点序保持不变；仅保留有限坐标点；epsilon 为最大允许偏差（px），负值/NaN 按 0 处理。
    /// </summary>
    public static IReadOnlyList<Point> SimplifyFreeformPoints(
        IReadOnlyList<Point> rawPoints,
        double epsilon = DefaultFreeformSimplifyEpsilon)
    {
        if (rawPoints is null || rawPoints.Count == 0)
            return Array.Empty<Point>();
        if (double.IsNaN(epsilon) || epsilon < 0)
            epsilon = 0.0;

        // 第一步：剔除无效坐标与相邻重复/近距点（始终与最后一个已保留点比较，避免缓慢漂移点全部被吞）。
        var deduped = new List<Point>(rawPoints.Count);
        Point lastFinite = default;
        bool hasFinite = false;
        for (int i = 0; i < rawPoints.Count; i++)
        {
            Point point = rawPoints[i];
            if (!IsFinite(point))
                continue;
            lastFinite = point;
            hasFinite = true;
            if (deduped.Count == 0)
            {
                deduped.Add(point);
                continue;
            }
            if (DistanceSquared(deduped[deduped.Count - 1], point) < DuplicatePointMinDistanceSquared)
                continue;
            deduped.Add(point);
        }
        if (!hasFinite || deduped.Count == 0)
            return Array.Empty<Point>();

        // 显式保留原始末点：若它仅因与前一保留点距离 < 0.5 px 被去重，用原末点替换该尾点（或作为第二点补回）。
        if (!SamePoint(deduped[deduped.Count - 1], lastFinite))
        {
            if (deduped.Count == 1)
            {
                if (!SamePoint(deduped[0], lastFinite))
                    deduped.Add(lastFinite);
            }
            else
            {
                deduped[deduped.Count - 1] = lastFinite;
            }
        }

        int count = deduped.Count;
        if (count <= 2)
            return deduped.ToArray();

        // 第二步：显式栈 RDP。keep 标记保留顶点，最终按原始下标升序收集，点序严格不变。
        var keep = new bool[count];
        keep[0] = true;
        keep[count - 1] = true;
        double epsilonSquared = epsilon * epsilon;
        // 直接对 List 底层数组做 Span 遍历，消除热循环中的边界检查（deduped 在本轮不再增删）。
        var points = CollectionsMarshal.AsSpan(deduped);
        var pending = new Stack<(int Start, int End)>();
        pending.Push((0, count - 1));
        while (pending.Count > 0)
        {
            (int start, int end) = pending.Pop();
            if (end - start < 2)
                continue;

            Point first = points[start];
            Point last = points[end];
            double dx = last.X - first.X;
            double dy = last.Y - first.Y;
            double lenSq = dx * dx + dy * dy;
            bool degenerateSegment = !(lenSq > 1e-18) || !double.IsFinite(lenSq);
            double maxDistanceSquared = -1.0;
            int farthestIndex = -1;
            int mid = start + ((end - start) >> 1);
            for (int i = start + 1; i < end; i++)
            {
                double px = points[i].X - first.X;
                double py = points[i].Y - first.Y;
                double distanceSquared;
                if (degenerateSegment)
                {
                    distanceSquared = px * px + py * py;
                }
                else
                {
                    double t = (px * dx + py * dy) / lenSq;
                    if (t < 0.0)
                        t = 0.0;
                    else if (t > 1.0)
                        t = 1.0;
                    double offsetX = px - dx * t;
                    double offsetY = py - dy * t;
                    distanceSquared = offsetX * offsetX + offsetY * offsetY;
                }

                if (distanceSquared > maxDistanceSquared)
                {
                    maxDistanceSquared = distanceSquared;
                    farthestIndex = i;
                }
                else if (farthestIndex >= 0)
                {
                    // 等距/对称点采用中点平局打破：优先靠近区间中点者，避免锯齿折线退化为 O(n²)。
                    double tolerance = 1e-12 * Math.Max(1.0, maxDistanceSquared);
                    if (Math.Abs(distanceSquared - maxDistanceSquared) <= tolerance &&
                        Math.Abs(i - mid) < Math.Abs(farthestIndex - mid))
                    {
                        farthestIndex = i;
                    }
                }
            }

            if (farthestIndex < 0 || !(maxDistanceSquared > epsilonSquared))
                continue;

            keep[farthestIndex] = true;
            pending.Push((start, farthestIndex));
            pending.Push((farthestIndex, end));
        }

        // 第三步：中点平局打破可能保留共线/近共线的边上冗余顶点（典型如 L 形拐角链的边上中点）。
        // 按保留顺序对相邻保留点做栈式折叠：若中间保留点到前后保留点连线的距离 ≤ epsilon，则折叠掉它；
        // 折叠后复核所有被丢弃点到相邻保留点连线的偏差仍 ≤ epsilon，若破坏 RDP 误差保证则回退到折叠前保留集。
        var keptIndices = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            if (keep[i])
                keptIndices.Add(i);
        }
        if (keptIndices.Count > 3)
        {
            var collapsed = new List<int>(keptIndices.Count) { keptIndices[0] };
            for (int k = 1; k < keptIndices.Count; k++)
            {
                int idx = keptIndices[k];
                while (collapsed.Count >= 2)
                {
                    int previous = collapsed[collapsed.Count - 2];
                    int middle = collapsed[collapsed.Count - 1];
                    if (DistanceToSegmentSquared(points[middle], points[previous], points[idx]) > epsilonSquared)
                        break;
                    collapsed.RemoveAt(collapsed.Count - 1);
                }
                collapsed.Add(idx);
            }
            if (collapsed.Count < keptIndices.Count)
            {
                bool preservesTolerance = true;
                for (int k = 0; k + 1 < collapsed.Count && preservesTolerance; k++)
                {
                    int a = collapsed[k];
                    int b = collapsed[k + 1];
                    for (int i = a + 1; i < b; i++)
                    {
                        if (DistanceToSegmentSquared(points[i], points[a], points[b]) > epsilonSquared + 1e-9)
                        {
                            preservesTolerance = false;
                            break;
                        }
                    }
                }
                if (preservesTolerance)
                {
                    Array.Clear(keep, 0, keep.Length);
                    for (int k = 0; k < collapsed.Count; k++)
                        keep[collapsed[k]] = true;
                }
            }
        }

        var simplified = new List<Point>(count);
        for (int i = 0; i < count; i++)
        {
            if (keep[i])
                simplified.Add(points[i]);
        }
        return simplified;
    }

    /// <summary>鞋带公式返回非负面积；点数 &lt; 3 或含非有限坐标时返回 0。</summary>
    public static double ComputePolygonArea(IReadOnlyList<Point> points)
    {
        if (points is null || points.Count < 3)
            return 0.0;
        for (int i = 0; i < points.Count; i++)
        {
            if (!IsFinite(points[i]))
                return 0.0;
        }

        // 以首顶点为原点做平移，降低大坐标下交叉积的有效数字抵消误差。
        double originX = points[0].X;
        double originY = points[0].Y;
        double doubleArea = 0.0;
        for (int i = 0; i < points.Count; i++)
        {
            Point a = points[i];
            Point b = points[(i + 1) % points.Count];
            double ax = a.X - originX;
            double ay = a.Y - originY;
            double bx = b.X - originX;
            double by = b.Y - originY;
            doubleArea += ax * by - bx * ay;
        }

        double area = Math.Abs(doubleArea) * 0.5;
        return double.IsFinite(area) ? area : 0.0;
    }

    /// <summary>
    /// 计算所有有限顶点的外接像素矩形（左/上取 floor，右/下取 ceil），并严格裁剪到 [0..maxWidth] × [0..maxHeight]。
    /// 空输入、非法尺寸或无有效重叠（裁剪后宽高任一 ≤ 0）返回 default。
    /// </summary>
    public static PhysicalRect ComputeBoundingBox(IReadOnlyList<Point> points, int maxWidth, int maxHeight)
    {
        if (points is null || points.Count == 0 || maxWidth <= 0 || maxHeight <= 0)
            return default;

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        bool any = false;
        for (int i = 0; i < points.Count; i++)
        {
            Point point = points[i];
            if (!IsFinite(point))
                continue;
            any = true;
            if (point.X < minX) minX = point.X;
            if (point.X > maxX) maxX = point.X;
            if (point.Y < minY) minY = point.Y;
            if (point.Y > maxY) maxY = point.Y;
        }
        if (!any)
            return default;

        double left = Math.Clamp(Math.Floor(minX), 0.0, maxWidth);
        double top = Math.Clamp(Math.Floor(minY), 0.0, maxHeight);
        double right = Math.Clamp(Math.Ceiling(maxX), 0.0, maxWidth);
        double bottom = Math.Clamp(Math.Ceiling(maxY), 0.0, maxHeight);
        if (!(right > left) || !(bottom > top))
            return default;

        int x = (int)left;
        int y = (int)top;
        int r = (int)right;
        int b = (int)bottom;
        if (r <= x || b <= y)
            return default;
        return new PhysicalRect(x, y, r - x, b - y);
    }

    /// <summary>闭合多边形有效条件：点数 ≥ 3、面积 ≥ MinValidPolygonArea 且裁剪后的外接框非空。</summary>
    public static bool IsValidClosedPolygon(IReadOnlyList<Point> points, int maxWidth, int maxHeight)
    {
        if (points is null || points.Count < 3 || maxWidth <= 0 || maxHeight <= 0)
            return false;
        double area = ComputePolygonArea(points);
        if (!double.IsFinite(area) || area < MinValidPolygonArea)
            return false;
        return !ComputeBoundingBox(points, maxWidth, maxHeight).IsEmpty;
    }

    /// <summary>
    /// 射线法点在多边形内判定：先用外接框快拒，再对每条边做边界判定（边/顶点上返回 true），
    /// 其余点按半开 y 区间统计右侧交点奇偶性。空/非法输入返回 false。
    /// </summary>
    public static bool IsPointInPolygon(Point pt, IReadOnlyList<Point> polygon)
    {
        if (polygon is null || polygon.Count < 3 || !IsFinite(pt))
            return false;

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        for (int i = 0; i < polygon.Count; i++)
        {
            Point vertex = polygon[i];
            if (!IsFinite(vertex))
                return false;
            if (vertex.X < minX) minX = vertex.X;
            if (vertex.X > maxX) maxX = vertex.X;
            if (vertex.Y < minY) minY = vertex.Y;
            if (vertex.Y > maxY) maxY = vertex.Y;
        }
        if (pt.X < minX || pt.X > maxX || pt.Y < minY || pt.Y > maxY)
            return false;

        bool inside = false;
        int count = polygon.Count;
        for (int i = 0, j = count - 1; i < count; j = i++)
        {
            Point a = polygon[j];
            Point b = polygon[i];
            if (IsPointOnSegment(pt, a, b))
                return true;
            if ((a.Y > pt.Y) != (b.Y > pt.Y))
            {
                double intersectionX = a.X + (b.X - a.X) * (pt.Y - a.Y) / (b.Y - a.Y);
                if (pt.X < intersectionX)
                    inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>套索闭合吸附：当前点与首顶点欧氏距离 ≤ snapRadiusPx（负半径/非有限值返回 false）。</summary>
    public static bool ShouldSnapCloseToFirstVertex(
        Point current,
        Point firstVertex,
        double snapRadiusPx = DefaultCloseSnapRadiusPx)
    {
        if (!IsFinite(current) || !IsFinite(firstVertex) || !double.IsFinite(snapRadiusPx) || snapRadiusPx < 0)
            return false;
        double dx = current.X - firstVertex.X;
        double dy = current.Y - firstVertex.Y;
        return Math.Sqrt(dx * dx + dy * dy) <= snapRadiusPx;
    }

    /// <summary>
    /// 构建闭合的 StreamGeometry 并 Freeze：FillRule 为 EvenOdd（自交多边形按奇偶填充，可直接参与
    /// CombinedGeometry(Exclude) 挖空与 DrawingContext.PushClip 裁剪）。坐标按 (x - offsetX) * scaleX 映射。
    /// 无效输入（null、&lt; 3 个可用顶点、非法缩放）返回冻结的空 EvenOdd 几何。
    /// </summary>
    public static StreamGeometry BuildPolygonGeometry(
        IReadOnlyList<Point> points,
        double scaleX = 1.0,
        double scaleY = 1.0,
        double offsetX = 0.0,
        double offsetY = 0.0)
    {
        if (!double.IsFinite(scaleX) || scaleX <= 0)
            scaleX = 1.0;
        if (!double.IsFinite(scaleY) || scaleY <= 0)
            scaleY = 1.0;
        if (!double.IsFinite(offsetX))
            offsetX = 0.0;
        if (!double.IsFinite(offsetY))
            offsetY = 0.0;

        var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
        if (points is null || points.Count < 3)
        {
            geometry.Freeze();
            return geometry;
        }

        var mapped = new List<Point>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            Point point = points[i];
            if (!IsFinite(point))
                continue;
            double x = (point.X - offsetX) * scaleX;
            double y = (point.Y - offsetY) * scaleY;
            if (!double.IsFinite(x) || !double.IsFinite(y))
                continue;
            var mappedPoint = new Point(x, y);
            if (mapped.Count > 0 && DistanceSquared(mapped[mapped.Count - 1], mappedPoint) < GeometryDuplicateEpsilonSquared)
                continue;
            mapped.Add(mappedPoint);
        }
        while (mapped.Count > 1 && DistanceSquared(mapped[0], mapped[mapped.Count - 1]) < GeometryDuplicateEpsilonSquared)
            mapped.RemoveAt(mapped.Count - 1);

        if (mapped.Count < 3)
        {
            geometry.Freeze();
            return geometry;
        }

        using (StreamGeometryContext ctx = geometry.Open())
        {
            ctx.BeginFigure(mapped[0], true, true);
            for (int i = 1; i < mapped.Count; i++)
                ctx.LineTo(mapped[i], true, false);
        }
        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// 把带透明 Alpha 的位图安全合成为不透明底色（忽略 backgroundColor 自身 Alpha，输出恒为不透明），
    /// 返回 Frozen Bgra32：先统一为 Pbgra32 预乘像素，再按 out = srcPremult + bg * (255 - alpha) / 255 合成。
    /// 适用于多边形透明导出图送入 Windows OCR 前铺白底，避免透明区黑化干扰识别。
    /// </summary>
    public static BitmapSource FlattenMaskOnOpaqueBackground(BitmapSource image, Color backgroundColor)
    {
        ArgumentNullException.ThrowIfNull(image);
        int width = image.PixelWidth;
        int height = image.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new ArgumentException("图像尺寸必须大于 0。", nameof(image));

        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        BitmapSource premultiplied = image.Format == PixelFormats.Pbgra32
            ? image
            : new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0.0);
        if (premultiplied.CanFreeze && !premultiplied.IsFrozen)
            premultiplied.Freeze();
        premultiplied.CopyPixels(pixels, stride, 0);

        int backgroundB = backgroundColor.B;
        int backgroundG = backgroundColor.G;
        int backgroundR = backgroundColor.R;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int alpha = pixels[i + 3];
            if (alpha == 255)
            {
                pixels[i + 3] = 0xFF;
                continue;
            }
            if (alpha == 0)
            {
                pixels[i] = (byte)backgroundB;
                pixels[i + 1] = (byte)backgroundG;
                pixels[i + 2] = (byte)backgroundR;
                pixels[i + 3] = 0xFF;
                continue;
            }

            int inverseAlpha = 255 - alpha;
            int blue = pixels[i] + (backgroundB * inverseAlpha + 127) / 255;
            int green = pixels[i + 1] + (backgroundG * inverseAlpha + 127) / 255;
            int red = pixels[i + 2] + (backgroundR * inverseAlpha + 127) / 255;
            pixels[i] = (byte)Math.Min(255, blue);
            pixels[i + 1] = (byte)Math.Min(255, green);
            pixels[i + 2] = (byte)Math.Min(255, red);
            pixels[i + 3] = 0xFF;
        }

        double dpiX = double.IsFinite(image.DpiX) && image.DpiX > 0 ? image.DpiX : 96.0;
        double dpiY = double.IsFinite(image.DpiY) && image.DpiY > 0 ? image.DpiY : 96.0;
        BitmapSource result = BitmapSource.Create(
            width, height, dpiX, dpiY, PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    private static bool IsFinite(Point point) => double.IsFinite(point.X) && double.IsFinite(point.Y);

    private static bool SamePoint(Point a, Point b) => a.X == b.X && a.Y == b.Y;

    private static double DistanceSquared(Point a, Point b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    /// <summary>点到线段的最短距离平方；端点重合时退化为到该端点的欧氏距离（保证闭合套索首尾相同仍可抽稀）。</summary>
    private static double DistanceToSegmentSquared(Point point, Point segmentStart, Point segmentEnd)
    {
        double dx = segmentEnd.X - segmentStart.X;
        double dy = segmentEnd.Y - segmentStart.Y;
        double lengthSquared = dx * dx + dy * dy;
        if (!(lengthSquared > 0.0) || !double.IsFinite(lengthSquared))
            return DistanceSquared(point, segmentStart);

        double t = ((point.X - segmentStart.X) * dx + (point.Y - segmentStart.Y) * dy) / lengthSquared;
        if (t < 0.0)
            t = 0.0;
        else if (t > 1.0)
            t = 1.0;
        double projectionX = segmentStart.X + dx * t;
        double projectionY = segmentStart.Y + dy * t;
        double offsetX = point.X - projectionX;
        double offsetY = point.Y - projectionY;
        return offsetX * offsetX + offsetY * offsetY;
    }

    private static bool IsPointOnSegment(Point point, Point segmentStart, Point segmentEnd)
    {
        double dx = segmentEnd.X - segmentStart.X;
        double dy = segmentEnd.Y - segmentStart.Y;
        double lengthSquared = dx * dx + dy * dy;
        double cross = dx * (point.Y - segmentStart.Y) - dy * (point.X - segmentStart.X);
        double crossTolerance = BoundaryTolerance * Math.Max(1.0, Math.Sqrt(lengthSquared));
        if (Math.Abs(cross) > crossTolerance)
            return false;

        double dot = (point.X - segmentStart.X) * dx + (point.Y - segmentStart.Y) * dy;
        double dotTolerance = BoundaryTolerance * Math.Max(1.0, lengthSquared);
        if (dot < -dotTolerance || dot > lengthSquared + dotTolerance)
            return false;

        return point.X >= Math.Min(segmentStart.X, segmentEnd.X) - BoundaryTolerance &&
               point.X <= Math.Max(segmentStart.X, segmentEnd.X) + BoundaryTolerance &&
               point.Y >= Math.Min(segmentStart.Y, segmentEnd.Y) - BoundaryTolerance &&
               point.Y <= Math.Max(segmentStart.Y, segmentEnd.Y) + BoundaryTolerance;
    }
}
