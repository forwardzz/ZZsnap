using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QQSnap.Models;
using QQSnap.Native;

namespace QQSnap.Services;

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
        for (int row = 0; row < clamped.Height; row++)
        {
            long sourceOffset = (long)(clamped.Y + row) * sourceStride + (long)clamped.X * 4;
            Buffer.BlockCopy(sourcePixels, (int)sourceOffset, cropPixels, row * cropStride, rowBytes);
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
            Marshal.Copy(dibBits, buffer, 0, buffer.Length);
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

    /// <summary>把虚拟桌面捕获到调用方提供的 top-down 32bpp BGRA 缓冲区；所有 GDI 句柄在 finally 中释放。</summary>
    private static void CaptureDesktopPixels(int virtualX, int virtualY, int width, int height, int stride, byte[] buffer)
    {
        IntPtr screenDc = IntPtr.Zero;
        IntPtr memoryDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr previousBitmap = IntPtr.Zero;
        try
        {
            screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法获取屏幕设备上下文（GetDC 失败）。");

            memoryDc = NativeMethods.CreateCompatibleDC(screenDc);
            if (memoryDc == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建内存设备上下文（CreateCompatibleDC 失败）。");

            // 必须以 screenDc 创建兼容位图，保证与显示设备同格式。
            hBitmap = NativeMethods.CreateCompatibleBitmap(screenDc, width, height);
            if (hBitmap == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建兼容位图（CreateCompatibleBitmap 失败）。");

            IntPtr selectResult = NativeMethods.SelectObject(memoryDc, hBitmap);
            if (selectResult == IntPtr.Zero || selectResult == new IntPtr(-1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法将位图选入内存设备上下文（SelectObject 失败）。");
            previousBitmap = selectResult;

            // 源坐标可为负（多屏时虚拟桌面原点在主屏左侧/上方）；CAPTUREBLT 确保分层/半透明窗口一并入画。
            bool blitted = NativeMethods.BitBlt(
                memoryDc, 0, 0, width, height, screenDc, virtualX, virtualY, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);
            if (!blitted)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "抓取屏幕像素失败（BitBlt 失败）。");

            // GetDIBits 要求位图未被选入任何 DC：先恢复内存 DC 的原位图，再读取像素。
            IntPtr restoreResult = NativeMethods.SelectObject(memoryDc, previousBitmap);
            if (restoreResult == IntPtr.Zero || restoreResult == new IntPtr(-1))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "恢复内存设备上下文原位图失败（SelectObject 失败）。");
            previousBitmap = IntPtr.Zero;

            var bitmapInfo = new NativeMethods.BITMAPINFO();
            bitmapInfo.bmiHeader.biSize = (uint)Marshal.SizeOf<NativeMethods.BITMAPINFOHEADER>();
            bitmapInfo.bmiHeader.biWidth = width;
            bitmapInfo.bmiHeader.biHeight = -height; // 负高度 = top-down：缓冲区第 0 行即屏幕顶行
            bitmapInfo.bmiHeader.biPlanes = 1;
            bitmapInfo.bmiHeader.biBitCount = 32;
            bitmapInfo.bmiHeader.biCompression = NativeMethods.BI_RGB;
            bitmapInfo.bmiHeader.biSizeImage = (uint)((long)stride * height);
            bitmapInfo.bmiHeader.biClrUsed = 0;
            bitmapInfo.bmiHeader.biClrImportant = 0;

            int scanLines = NativeMethods.GetDIBits(
                memoryDc, hBitmap, 0, (uint)height, buffer, ref bitmapInfo, NativeMethods.DIB_RGB_COLORS);
            if (scanLines != height)
            {
                int errorCode = Marshal.GetLastWin32Error();
                throw scanLines == 0
                    ? new Win32Exception(errorCode, "读取位图像素失败（GetDIBits 失败）。")
                    : new InvalidOperationException($"GetDIBits 仅复制了 {scanLines}/{height} 行像素。");
            }

            // GDI 屏幕位拷贝不写入有效 Alpha（通常为 0）；Bgra32 图像若 Alpha=0 会被 WPF 当作全透明，
            // 统一置为 0xFF，得到语义正确的完全不透明截图（RGB 通道保持原样）。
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

    private static void MakeOpaqueAlpha(byte[] bgraPixels)
    {
        for (int i = 3; i < bgraPixels.Length; i += 4)
            bgraPixels[i] = 0xFF;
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
