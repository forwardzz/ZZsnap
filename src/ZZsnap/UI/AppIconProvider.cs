using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ZZsnap.UI;

/// <summary>
/// 应用图标统一入口：从嵌入资源 ZZsnap.Assets.ZZsnap.ico 加载托盘图标与窗口图标。
/// 不依赖 Application.Current 或 pack://，在无应用上下文的单元测试 / STA 线程下也能稳定工作；
/// 所有失败均静默回退（托盘图标由调用方回退到 GDI+ 绘制，窗口图标保持系统默认）。
/// </summary>
public static class AppIconProvider
{
    /// <summary>嵌入资源逻辑名，与 ZZsnap.csproj 中的 LogicalName 保持一致。</summary>
    public const string IconResourceName = "ZZsnap.Assets.ZZsnap.ico";

    private static readonly Lazy<ImageSource?> SharedWindowIcon = new(LoadWindowIcon, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// 从嵌入式多尺寸 ICO 加载指定尺寸的托盘图标（优先使用同尺寸帧，缺失时重采样到精确尺寸）。
    /// 资源缺失、格式异常或 GDI+ 失败时返回 null，由调用方决定回退策略。
    /// </summary>
    public static System.Drawing.Icon? CreateTrayIcon(int size = 32)
    {
        if (size <= 0) return null;
        try
        {
            using Stream? resource = OpenIconStream();
            if (resource is null) return null;

            // Icon 构造函数要求可定位的流；复制到独立 MemoryStream，避免与清单资源生命周期耦合。
            using var buffer = new MemoryStream();
            resource.CopyTo(buffer);
            buffer.Position = 0;

            var icon = new System.Drawing.Icon(buffer, new System.Drawing.Size(size, size));
            if (icon.Width == size && icon.Height == size) return icon;

            // 框架未按请求尺寸缩放时，从图标位图重采样得到精确尺寸。
            using (icon)
            {
                return ResizeIcon(icon, size);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 尝试为窗口设置应用图标：取嵌入 ICO 中分辨率最高的一帧（256×256）并冻结后共享。
    /// 任何异常都被吞掉，仅返回是否设置成功，绝不向外抛出。
    /// </summary>
    public static bool TryApplyWindowIcon(Window? window)
    {
        if (window is null) return false;
        try
        {
            ImageSource? icon = SharedWindowIcon.Value;
            if (icon is null) return false;
            window.Icon = icon;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Stream? OpenIconStream()
    {
        try
        {
            return typeof(AppIconProvider).Assembly.GetManifestResourceStream(IconResourceName);
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? LoadWindowIcon()
    {
        try
        {
            using Stream? stream = OpenIconStream();
            if (stream is null) return null;

            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            BitmapFrame? largest = null;
            foreach (BitmapFrame frame in decoder.Frames)
            {
                if (largest is null || frame.PixelWidth * frame.PixelHeight > largest.PixelWidth * largest.PixelHeight)
                {
                    largest = frame;
                }
            }
            if (largest is null) return null;

            if (!largest.IsFrozen)
            {
                if (largest.CanFreeze) largest.Freeze();
                else
                {
                    var writable = new WriteableBitmap(largest);
                    writable.Freeze();
                    return writable;
                }
            }
            return largest;
        }
        catch
        {
            return null;
        }
    }

    private static System.Drawing.Icon ResizeIcon(System.Drawing.Icon source, int size)
    {
        using var bitmap = new System.Drawing.Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.Clear(System.Drawing.Color.Transparent);
            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            graphics.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
            using var frame = new System.Drawing.Bitmap(source.ToBitmap());
            graphics.DrawImage(frame, new System.Drawing.Rectangle(0, 0, size, size));
        }

        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using System.Drawing.Icon temporary = System.Drawing.Icon.FromHandle(hIcon);
            return (System.Drawing.Icon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
