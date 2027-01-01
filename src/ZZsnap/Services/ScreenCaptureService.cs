using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;
using ZZsnap.Native;

namespace ZZsnap.Services;

/// <summary>
/// 屏幕捕获服务：整张虚拟桌面以 GDI BitBlt 抓取到物理像素 BGRA 缓冲区；裁剪完全在托管内存中完成。
/// 坐标契约：整张虚拟桌面左上角为虚拟坐标原点偏移（VirtualBounds.X / Y 可为负），
/// 图像局部坐标 = 虚拟物理坐标 - VirtualBounds 原点。
/// </summary>
public sealed class ScreenCaptureService : IScreenCaptureService
{
    private const double DefaultDpi = 96.0;
    private static readonly PixelFormat CaptureFormat = PixelFormats.Bgra32;

    public CapturedDesktop CaptureVirtualDesktop()
    {
        int virtualX = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
        int virtualY = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
        int width = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
        int height = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0)
            throw new InvalidOperationException($"无法获取有效的虚拟桌面尺寸（width={width}, height={height}）。");

        long strideLong = (long)width * 4;
        long bufferLengthLong = strideLong * height;
        if (strideLong > int.MaxValue || bufferLengthLong > int.MaxValue)
            throw new InvalidOperationException($"虚拟桌面尺寸过大，无法分配像素缓冲区（{width}×{height}）。");

        int stride = (int)strideLong;
        byte[] bgraPixels = new byte[(int)bufferLengthLong];
        CaptureDesktopPixels(virtualX, virtualY, width, height, stride, bgraPixels);

        BitmapSource image = BitmapSource.Create(
            width, height, DefaultDpi, DefaultDpi, CaptureFormat, null, bgraPixels, stride);
        image.Freeze();

        IReadOnlyList<MonitorInfo> monitors = EnumerateMonitors(virtualX, virtualY, width, height);
        MonitorInfo? primary = monitors.FirstOrDefault(static m => m.IsPrimary) ?? monitors.FirstOrDefault();

        return new CapturedDesktop
        {
            Image = image,
            BgraPixels = bgraPixels,
            Stride = stride,
            VirtualBounds = new PhysicalRect(virtualX, virtualY, width, height),
            Monitors = monitors,
            PrimaryDpiScaleX = primary?.DpiScaleX ?? 1.0,
            PrimaryDpiScaleY = primary?.DpiScaleY ?? 1.0
        };
    }

    public BitmapSource CropImagePixels(CapturedDesktop desktop, PhysicalRect imageLocalRect)
    {
        ArgumentNullException.ThrowIfNull(desktop);

        byte[] sourcePixels = desktop.BgraPixels
            ?? throw new ArgumentException("桌面像素缓冲区为空。", nameof(desktop));
        int sourceWidth = desktop.VirtualBounds.Width;
        int sourceHeight = desktop.VirtualBounds.Height;
        if (sourceWidth <= 0 || sourceHeight <= 0)
            throw new ArgumentException("桌面虚拟边界无效（宽高必须大于 0）。", nameof(desktop));

        int sourceStride = desktop.Stride;
        if (sourceStride <= 0 || sourceStride < (long)sourceWidth * 4)
            throw new ArgumentException("桌面像素缓冲区的 Stride 无效。", nameof(desktop));

        PhysicalRect clamped = imageLocalRect.Intersect(new PhysicalRect(0, 0, sourceWidth, sourceHeight));
        if (clamped.IsEmpty)
            throw new ArgumentException("裁剪区域为空或完全位于桌面图像之外。", nameof(imageLocalRect));

        int rowBytes = checked(clamped.Width * 4);
        int cropStride = rowBytes;
        long cropBytesLong = (long)cropStride * clamped.Height;
        if (cropBytesLong > int.MaxValue)
            throw new ArgumentException("裁剪区域过大，无法分配像素缓冲区。", nameof(imageLocalRect));

        long lastRowOffset = (long)(clamped.Y + clamped.Height - 1) * sourceStride + (long)clamped.X * 4;
        long requiredBytes = lastRowOffset + rowBytes;
        if (requiredBytes > sourcePixels.LongLength)
            throw new ArgumentException("桌面像素缓冲区长度不足以覆盖请求的裁剪区域。", nameof(desktop));

        byte[] cropPixels = new byte[(int)cropBytesLong];
        // 直接用指针批量拷贝：整块连续时一次 MemoryCopy，否则逐行拷贝目标宽度字节（跳过源行尾填充）。
        unsafe
        {
            fixed (byte* sourceBase = sourcePixels)
            fixed (byte* destinationBase = cropPixels)
            {
                byte* firstSourceRow = sourceBase + (long)clamped.Y * sourceStride + (long)clamped.X * 4;
                if (sourceStride == cropStride && clamped.X == 0)
                {
                    Buffer.MemoryCopy(firstSourceRow, destinationBase, cropBytesLong, cropBytesLong);
                }
                else
                {
                    byte* sourceRow = firstSourceRow;
                    byte* destinationRow = destinationBase;
                    for (int row = 0; row < clamped.Height; row++)
                    {
                        Buffer.MemoryCopy(sourceRow, destinationRow, rowBytes, rowBytes);
                        sourceRow += sourceStride;
                        destinationRow += cropStride;
                    }
                }
            }
        }

        BitmapSource result = BitmapSource.Create(
            clamped.Width, clamped.Height, DefaultDpi, DefaultDpi, CaptureFormat, null, cropPixels, cropStride);
        result.Freeze();
        return result;
    }

    public CapturedFramePixels CaptureRegionPixels(PhysicalRect virtualRegion)
    {
        int width = virtualRegion.Width;
        int height = virtualRegion.Height;
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(virtualRegion), "抓取区域的宽高必须大于 0。");

        long strideLong = (long)width * 4;
        long bufferLengthLong = strideLong * height;
        if (strideLong > int.MaxValue || bufferLengthLong > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(virtualRegion), "抓取区域过大，无法分配像素缓冲区。");

        int stride = (int)strideLong;
        byte[] bgraPixels = new byte[(int)bufferLengthLong];
        CaptureRegionPixelsCore(virtualRegion.X, virtualRegion.Y, width, height, stride, bgraPixels);
        return new CapturedFramePixels(width, height, stride, bgraPixels);
    }

    /// <summary>
    /// 直接把虚拟桌面指定物理矩形 BitBlt 到 top-down 32bpp BGRA DIB Section，只拷贝目标区域像素。
    /// DIB 内存由 CreateDIBSection 的 ppvBits 提供，无需 GetDIBits 二次转换；所有 GDI 句柄在 finally 中释放。
    /// </summary>
    private static void CaptureRegionPixelsCore(int virtualX, int virtualY, int width, int height, int stride, byte[] buffer)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memoryDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr previousBitmap = IntPtr.Zero;
        IntPtr dibBits = IntPtr.Zero;
        try
        {
            screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法获取屏幕设备上下文（GetDC 失败）。");

            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建内存设备上下文（CreateCompatibleDC 失败）。");

            var bitmapInfo = new NativeMethods.BITMAPINFO();
            bitmapInfo.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bitmapInfo.bmiHeader.biWidth = width;
            bitmapInfo.bmiHeader.biHeight = -height; // 负高度 = top-down，ppvBits 第 0 行即选区顶行
            bitmapInfo.bmiHeader.biPlanes = 1;
            bitmapInfo.bmiHeader.biBitCount = 32;
            bitmapInfo.bmiHeader.biCompression = NativeMethods.BI_RGB;
            bitmapInfo.bmiHeader.biSizeImage = (uint)((long)stride * height);
            bitmapInfo.bmiHeader.biClrUsed = 0;
            bitmapInfo.bmiHeader.biClrImportant = 0;

            hBitmap = CreateDIBSection(screenDc, ref bitmapInfo, NativeMethods.DIB_RGB_COLORS, out dibBits, IntPtr.Zero, 0);
            if (hBitmap == IntPtr.Zero || dibBits == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建 DIBSection（CreateDIBSection 失败）。");

            IntPtr selectResult = NativeMethods.SelectObject(memoryDc, hBitmap);
            if (selectResult == IntPtr.Zero || selectResult == new IntPtr(-1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法将位图选入内存设备上下文（SelectObject 失败）。");
            previousBitmap = selectResult;

            // 源坐标可为负（多屏虚拟桌面原点不在主屏左上角）；CAPTUREBLT 将分层/半透明窗口一并入画。
            bool blitted = NativeMethods.BitBlt(
                memoryDc, 0, 0, width, height, screenDc, virtualX, virtualY, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
            if (!blitted)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "抓取选区像素失败（BitBlt 失败）。");

            IntPtr restoreResult = NativeMethods.SelectObject(memoryDc, previousBitmap);
            if (restoreResult == IntPtr.Zero || restoreResult == new IntPtr(-1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "恢复内存设备上下文原位图失败（SelectObject 失败）。");
            previousBitmap = IntPtr.Zero;

            // 确保 GDI 批处理已提交后再读取 DIB 内存；BitmapSource 不直接引用该非托管内存。
            _ = GdiFlush();

            int requiredBytes = checked(stride * height);
            if (buffer.Length < requiredBytes)
                throw new ArgumentException("目标像素缓冲区长度不足。", nameof(buffer));

            // DIB 内存就是最终 top-down 32bpp BGRA 布局：直接整块拷入托管数组，省去 GetDIBits 的二次转换拷贝。
            unsafe
            {
                fixed (byte* destination = buffer)
                {
                    Buffer.MemoryCopy(dibBits.ToPointer(), destination, requiredBytes, requiredBytes);
                }
            }
            MakeOpaqueAlpha(buffer);
        }
        finally
        {
            if (previousBitmap != IntPtr.Zero && memoryDc != IntPtr.Zero)
                NativeMethods.SelectObject(memoryDc, previousBitmap);
            if (hBitmap != IntPtr.Zero)
                NativeMethods.DeleteObject(hBitmap);
            if (memoryDc != IntPtr.Zero)
                NativeMethods.DeleteDC(memoryDc);
            if (screenDc != IntPtr.Zero)
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    [DllImport("gdi32.dll", EntryPoint = "CreateDIBSection", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc,
        ref NativeMethods.BITMAPINFO pbmi,
        uint usage,
        out IntPtr ppvBits,
        IntPtr hSection,
        uint offset);

    [DllImport("gdi32.dll", EntryPoint = "GdiFlush", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

    /// <summary>把虚拟桌面捕获到调用方提供的 top-down 32bpp BGRA 缓冲区；复用 DIB Section 零转换直拷路径。</summary>
    private static void CaptureDesktopPixels(int virtualX, int virtualY, int width, int height, int stride, byte[] buffer)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "抓取区域的宽高必须大于 0。");
        if (stride != checked(width * 4))
            throw new ArgumentException("桌面捕获缓冲区必须为紧凑的 32bpp top-down 布局。", nameof(stride));

        CaptureRegionPixelsCore(virtualX, virtualY, width, height, stride, buffer);
    }

    private static void MakeOpaqueAlpha(byte[] bgraPixels)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);

        int length = bgraPixels.Length;
        int i = 0;
        ref byte start = ref MemoryMarshal.GetArrayDataReference(bgraPixels);

        if (Avx2.IsSupported)
        {
            // 每 4 字节仅把 A 通道（偏移 3）或 0xFF，其余字节保持不变。
            Vector256<byte> alphaMask256 = Vector256.Create(
                (byte)0, (byte)0, (byte)0, (byte)0xFF, (byte)0, (byte)0, (byte)0, (byte)0xFF,
                (byte)0, (byte)0, (byte)0, (byte)0xFF, (byte)0, (byte)0, (byte)0, (byte)0xFF,
                (byte)0, (byte)0, (byte)0, (byte)0xFF, (byte)0, (byte)0, (byte)0, (byte)0xFF,
                (byte)0, (byte)0, (byte)0, (byte)0xFF, (byte)0, (byte)0, (byte)0, (byte)0xFF);
            for (; i <= length - 32; i += 32)
            {
                ref byte current = ref Unsafe.Add(ref start, i);
                Vector256<byte> value = Vector256.LoadUnsafe(ref current);
                Vector256.StoreUnsafe(Vector256.BitwiseOr(value, alphaMask256), ref current);
            }
        }

        if (Sse2.IsSupported)
        {
            Vector128<byte> alphaMask128 = Vector128.Create(
                (byte)0, (byte)0, (byte)0, (byte)0xFF, (byte)0, (byte)0, (byte)0, (byte)0xFF,
                (byte)0, (byte)0, (byte)0, (byte)0xFF, (byte)0, (byte)0, (byte)0, (byte)0xFF);
            for (; i <= length - 16; i += 16)
            {
                ref byte current = ref Unsafe.Add(ref start, i);
                Vector128<byte> value = Vector128.LoadUnsafe(ref current);
                Vector128.StoreUnsafe(Vector128.BitwiseOr(value, alphaMask128), ref current);
            }
        }

        // 标量尾部：按全局字节位置 4k+3 写入 Alpha（与原始循环完全一致）。
        for (int tail = i; tail < length; tail++)
        {
            if ((tail & 3) == 3)
                bgraPixels[tail] = 0xFF;
        }
    }

    private static IReadOnlyList<MonitorInfo> EnumerateMonitors(int virtualX, int virtualY, int virtualWidth, int virtualHeight)
    {
        var monitors = new List<MonitorInfo>();

        NativeMethods.MonitorEnumProc callback = (
            IntPtr hMonitor, IntPtr hdcMonitor, ref NativeMethods.RECT lprcMonitor, IntPtr dwData) =>
        {
            try
            {
                var info = new NativeMethods.MONITORINFOEX
                {
                    cbSize = Marshal.SizeOf<NativeMethods.MONITORINFOEX>()
                };
                if (!NativeMethods.GetMonitorInfo(hMonitor, ref info))
                    return true;

                PhysicalRect bounds = PhysicalRect.FromEdges(
                    info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
                if (bounds.IsEmpty)
                    return true;

                double scaleX = 1.0;
                double scaleY = 1.0;
                try
                {
                    if (NativeMethods.GetDpiForMonitor(hMonitor, NativeMethods.MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0 &&
                        dpiX > 0 && dpiY > 0)
                    {
                        scaleX = dpiX / DefaultDpi;
                        scaleY = dpiY / DefaultDpi;
                    }
                }
                catch (DllNotFoundException)
                {
                    // Shcore 不可用（极旧系统）时保持 1.0 比例，不阻断截屏。
                }
                catch (EntryPointNotFoundException)
                {
                    // 同上。
                }

                string deviceName = string.IsNullOrWhiteSpace(info.szDevice)
                    ? $"DISPLAY{monitors.Count + 1}"
                    : info.szDevice;
                bool isPrimary = (info.dwFlags & NativeMethods.MONITORINFOF_PRIMARY) != 0;
                monitors.Add(new MonitorInfo(deviceName, bounds, scaleX, scaleY, isPrimary));
            }
            catch
            {
                // 单个监视器属性异常不应中断整张桌面的枚举。
            }

            return true;
        };

        try
        {
            NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        }
        catch (DllNotFoundException)
        {
            // 回退到下方单监视器分支。
        }
        catch (EntryPointNotFoundException)
        {
            // 回退到下方单监视器分支。
        }

        // 显式保活委托，确保原生回调期间不会被 GC 回收。
        GC.KeepAlive(callback);

        if (monitors.Count == 0)
        {
            monitors.Add(new MonitorInfo(
                "PRIMARY", new PhysicalRect(virtualX, virtualY, virtualWidth, virtualHeight), 1.0, 1.0, true));
        }

        return monitors;
    }
}
