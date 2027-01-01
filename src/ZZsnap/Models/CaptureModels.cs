using System.Windows.Media.Imaging;

namespace ZZsnap.Models;

public readonly record struct PhysicalRect(int X, int Y, int Width, int Height)
{
    public int Left => X;
    public int Top => Y;
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public long Area => IsEmpty ? 0L : (long)Width * Height;

    public bool Contains(int px, int py) =>
        !IsEmpty && px >= Left && px < Right && py >= Top && py < Bottom;

    public PhysicalRect Intersect(PhysicalRect other)
    {
        int left = Math.Max(Left, other.Left);
        int top = Math.Max(Top, other.Top);
        int right = Math.Min(Right, other.Right);
        int bottom = Math.Min(Bottom, other.Bottom);
        return right > left && bottom > top
            ? new PhysicalRect(left, top, right - left, bottom - top)
            : default;
    }

    public PhysicalRect Translate(int dx, int dy) =>
        new(X + dx, Y + dy, Width, Height);

    public static PhysicalRect FromEdges(int left, int top, int right, int bottom) =>
        right > left && bottom > top
            ? new PhysicalRect(left, top, right - left, bottom - top)
            : default;

    public static PhysicalRect Normalize(int x1, int y1, int x2, int y2)
    {
        int left = Math.Min(x1, x2);
        int top = Math.Min(y1, y2);
        int width = Math.Abs(x2 - x1);
        int height = Math.Abs(y2 - y1);
        return new PhysicalRect(left, top, width, height);
    }
}

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";
    public string ToRgbString() => $"{R}, {G}, {B}";
}

public sealed record MonitorInfo(
    string DeviceName,
    PhysicalRect PhysicalBounds,
    double DpiScaleX,
    double DpiScaleY,
    bool IsPrimary);

public sealed record WindowCandidate(
    IntPtr Handle,
    string Title,
    PhysicalRect PhysicalBounds,
    int ZOrder);

public sealed class CapturedDesktop
{
    public required BitmapSource Image { get; init; }
    public required byte[] BgraPixels { get; init; }
    public required int Stride { get; init; }
    public required PhysicalRect VirtualBounds { get; init; }
    public required IReadOnlyList<MonitorInfo> Monitors { get; init; }
    public double PrimaryDpiScaleX { get; init; } = 1.0;
    public double PrimaryDpiScaleY { get; init; } = 1.0;

    public RgbColor GetPixelColorAtImagePos(int imgX, int imgY)
    {
        if (VirtualBounds.Width <= 0 || VirtualBounds.Height <= 0 || BgraPixels.Length < 4)
            return default;

        int clampedX = Math.Clamp(imgX, 0, VirtualBounds.Width - 1);
        int clampedY = Math.Clamp(imgY, 0, VirtualBounds.Height - 1);
        int idx = clampedY * Stride + clampedX * 4;
        if (idx < 0 || idx + 2 >= BgraPixels.Length)
            return default;

        return new RgbColor(BgraPixels[idx + 2], BgraPixels[idx + 1], BgraPixels[idx]);
    }

    public RgbColor GetPixelColorAtVirtualPos(int virtualPhysX, int virtualPhysY) =>
        GetPixelColorAtImagePos(virtualPhysX - VirtualBounds.X, virtualPhysY - VirtualBounds.Y);

    public PhysicalRect VirtualToImageRect(PhysicalRect virtualRect) =>
        virtualRect.Translate(-VirtualBounds.X, -VirtualBounds.Y)
            .Intersect(new PhysicalRect(0, 0, VirtualBounds.Width, VirtualBounds.Height));

    public PhysicalRect ImageToVirtualRect(PhysicalRect imageRect) =>
        imageRect.Translate(VirtualBounds.X, VirtualBounds.Y);
}

/// <summary>层级链中就绪元素的粒度类型，由细到粗排列。</summary>
public enum SnapElementKind
{
    Element,
    Container,
    ChildWindow,
    Window,
    Monitor,
    VirtualDesktop
}

/// <summary>捕捉层级链中的单个候选元素。</summary>
public sealed record SnapElementCandidate(
    PhysicalRect PhysicalBounds,
    IntPtr OwnerWindowHandle,
    SnapElementKind Kind,
    int Depth,
    string Name = "",
    string ControlType = "");
