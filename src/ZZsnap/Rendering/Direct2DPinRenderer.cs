using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.UI;
using GdiBitmap = System.Drawing.Bitmap;
using GdiBrush = System.Drawing.SolidBrush;
using GdiColor = System.Drawing.Color;
using GdiFont = System.Drawing.Font;
using GdiFontStyle = System.Drawing.FontStyle;
using GdiGraphics = System.Drawing.Graphics;
using GdiPen = System.Drawing.Pen;
using GdiPixelFormat = System.Drawing.Imaging.PixelFormat;
using GdiRectangle = System.Drawing.Rectangle;
using GdiRectangleF = System.Drawing.RectangleF;

namespace ZZsnap.Rendering;

/// <summary>
/// 贴图缩放时的 Mipmap 选择策略（纯函数，便于单元测试与渲染器/几何层共用）。
/// 5 级金字塔：100% / 70% / 50% / 35% / 25%。100% 精确匹配时用原始 Mip + NearestNeighbor 保持像素级锐利；
/// 其余缩放选择满足 mipScale >= zoom 的最小 Mip，使实际采样倍率落在 [1.0, 1.43]，满足奈奎斯特采样并全程 GPU 双线性插值。
/// </summary>
public static class PinMipmapPolicy
{
    public const double ExactOneTolerance = 0.002;
    public const double MaxUpsampleRatio = 1.43;
    public const int NearestNeighborMode = 0;
    public const int LinearMode = 1;

    /// <summary>与构建器共享的 5 级 Mipmap 比例。</summary>
    public static readonly double[] MipScales = { 1.0, 0.70, 0.50, 0.35, 0.25 };

    /// <summary>选择最佳 Mip 索引；放大（zoom > 1）时使用唯一的 100% Mip 做双线性放大。</summary>
    public static int SelectMipIndex(double zoom)
    {
        if (double.IsNaN(zoom) || zoom <= 0) zoom = 1.0;
        if (Math.Abs(zoom - 1.0) < ExactOneTolerance) return 0;
        // 从最小 Mip 向最大方向找第一个 >= zoom 的级别：保证实际倍率 mipScale / zoom 落在 [1.0, 1/0.7≈1.4286]。
        for (int i = MipScales.Length - 1; i >= 1; i--)
        {
            if (MipScales[i] >= zoom - 1e-12) return i;
        }
        return 0;
    }

    /// <summary>100% 精确匹配用 NearestNeighbor，其余一律 Linear（GPU 双线性）。</summary>
    public static int SelectInterpolationMode(double zoom)
        => Math.Abs(zoom - 1.0) < ExactOneTolerance ? NearestNeighborMode : LinearMode;

    /// <summary>当前 Mip 相对目标缩放的实际采样倍率（mipScale / zoom）。</summary>
    public static double GetEffectiveSampleRatio(double zoom, int mipIndex)
    {
        if (double.IsNaN(zoom) || zoom <= 0) zoom = 1.0;
        int index = Math.Clamp(mipIndex, 0, MipScales.Length - 1);
        return MipScales[index] / zoom;
    }
}

/// <summary>单帧叠加层状态：描边、悬停高亮与右上/底部胶囊提示（与窗口控制器解耦）。</summary>
public readonly record struct PinOverlayState
{
    public double RimAlpha { get; init; }
    public double HoverAlpha { get; init; }
    public double ZoomBadgeAlpha { get; init; }
    public string ZoomBadgeText { get; init; }
    public double OpacityBadgeAlpha { get; init; }
    public string OpacityBadgeText { get; init; }
    public double StatusBadgeAlpha { get; init; }
    public string StatusBadgeText { get; init; }
    public bool StatusIsError { get; init; }

    public static PinOverlayState Initial => new()
    {
        RimAlpha = 1.0,
        HoverAlpha = 0.0,
        ZoomBadgeAlpha = 0.0,
        ZoomBadgeText = string.Empty,
        OpacityBadgeAlpha = 0.0,
        OpacityBadgeText = string.Empty,
        StatusBadgeAlpha = 0.0,
        StatusBadgeText = string.Empty,
        StatusIsError = false
    };
}

/// <summary>
/// 贴图悬停工具条单帧渲染状态（与窗口控制器解耦）。
/// 默认 Alpha = 0f / HoveredButtonIndex = -1 / PressedButtonIndex = -1：隐藏态不绘制任何浮条像素，
/// 保证未悬停画面与旧版逐像素 0-diff。
/// </summary>
internal readonly record struct PinHoverBarRenderState(
    float Alpha = 0f,
    int HoveredButtonIndex = -1,
    int PressedButtonIndex = -1,
    bool IsDarkTheme = true)
{
    public static PinHoverBarRenderState Hidden => new(0f, -1, -1, true);
}

/// <summary>
/// 零外部依赖的 Direct2D 1.0 同步渲染器（d2d1.dll COM 虚表直调）。
/// - 构造时一次性用 GDI+ 高质量重采样生成 5 级 Mipmap（100/70/50/35/25%），并上传为 5 张 ID2D1Bitmap。
/// - ID2D1HwndRenderTarget 以 96 DPI + 物理像素 1:1 绘制：主图、1px 白边、1.5px 悬停蓝边、右上/底部胶囊同帧合成。
/// - EndDraw 返回 D2DERR_RECREATE_TARGET 自动重建目标与资源；无法创建 D2D 时无缝降级为同步双缓冲 GDI+（同一套 Mip）。
/// 仅允许在创建 HWND 的 UI 线程上调用（D2D 工厂为 SINGLE_THREADED）。
/// </summary>
public sealed class Direct2DPinRenderer : IDisposable
{
    public const int MipLevelCount = 5;
    public const int DefaultD2D96Dpi = 96;

    private const int D2D1FactorySingleThreaded = 0;
    private const int D2D1RenderTargetTypeDefault = 0;
    private const int D2D1UsageNone = 0;
    private const int D2D1FeatureLevelDefault = 0;
    private const int D2D1PresentOptionsImmediately = 0x00000002;
    private const int DxgiFormatB8G8R8A8Unorm = 87;
    private const int D2D1AlphaModePremultiplied = 1;
    private const int D2D1AlphaModeIgnore = 3;
    private const int D2DErrRecreateTarget = unchecked((int)0x8899000C);
    private const double BadgeAlphaEpsilon = 0.003;
    private const float HoverBarAlphaEpsilon = 0.001f;

    // D2D1_CAP_STYLE / D2D1_LINE_JOIN / D2D1_DASH_STYLE 枚举值（um/d2d1.h）。
    private const int D2dCapRound = 2;
    private const int D2dLineJoinRound = 2;
    private const int D2dDashSolid = 0;

    // Direct2D 1.0 COM 虚表索引（依据 Windows SDK 10.0.26100.0 um/d2d1.h）：
    // Identity + 各接口方法索引（依据 Windows SDK 10.0.26100.0 um/d2d1.h 逐个核对）:
    // IUnknown: 0 QueryInterface / 1 AddRef / 2 Release
    // ID2D1Resource (被所有资源继承): 3 GetFactory
    // ID2D1Factory : IUnknown → 11 CreateStrokeStyle / 14 CreateHwndRenderTarget
    // ID2D1RenderTarget : ID2D1Resource → 4 CreateBitmap / 8 CreateSolidColorBrush /
    //   15 DrawLine / 17 FillRectangle / 18 DrawRoundedRectangle / 19 FillRoundedRectangle /
    //   26 DrawBitmap / 47 Clear / 48 BeginDraw / 49 EndDraw；ID2D1HwndRenderTarget 追加 57 CheckWindowState /
    //   58 Resize / 59 GetHwnd
    // ID2D1SolidColorBrush : ID2D1Brush → 4 SetOpacity / 5 SetTransform / 6 GetOpacity / 7 GetTransform / 8 SetColor
    private const int SlotRelease = 2;
    private const int SlotFactoryCreateStrokeStyle = 11;
    private const int SlotFactoryCreateHwndRenderTarget = 14;
    private const int SlotCreateBitmap = 4;
    private const int SlotCreateSolidColorBrush = 8;
    private const int SlotDrawLine = 15;
    private const int SlotFillRectangle = 17;
    private const int SlotDrawRoundedRectangle = 18;
    private const int SlotFillRoundedRectangle = 19;
    private const int SlotDrawBitmap = 26;
    private const int SlotClear = 47;
    private const int SlotBeginDraw = 48;
    private const int SlotEndDraw = 49;
    private const int SlotHwndResize = 58;
    private const int SlotSolidBrushSetColor = 8;

    private static readonly Guid IidD2D1Factory = new("06152247-6f50-465a-9245-118bfd3b6007");

    private readonly IntPtr _hwnd;
    private readonly double _uiScale;
    private readonly GdiBitmap[] _mips = new GdiBitmap[MipLevelCount];
    private readonly byte[][] _mipPixels = new byte[MipLevelCount][];
    private readonly int[] _mipW = new int[MipLevelCount];
    private readonly int[] _mipH = new int[MipLevelCount];
    private readonly IntPtr[] _gpuMips = new IntPtr[MipLevelCount];
    private readonly BadgeSlot _zoomBadge = new();
    private readonly BadgeSlot _opacityBadge = new();
    private readonly BadgeSlot _statusBadge = new();

    private IntPtr _factory;
    private IntPtr _target;
    private IntPtr _rimBrush;
    private IntPtr _hoverBrush;
    private IntPtr _toolbarBrush;
    private IntPtr _toolbarStrokeStyle;
    private int _targetPixelWidth;
    private int _targetPixelHeight;
    private int _liveComRefs;
    private bool _isDirect2DActive;
    private bool _disposed;
    private bool _needsRecreate;
    private int _recreateCount;
    private int _renderedFrames;
    private readonly List<double> _frameTimesMs = new();
    private readonly List<double> _frameZooms = new();
    private double _lastRenderMs;
    private double _totalRenderMs;
    private double _maxRenderMs;
    private string? _lastError;
    private GdiBitmap? _backBuffer;
    private bool _sourceHasTransparency;

    private const int CheckerTileSize = 8;
    private static readonly byte[] CheckerLightBgr = { 0xF5, 0xF2, 0xF0 }; // #F0F2F5（BGR）
    private static readonly byte[] CheckerDarkBgr = { 0xE6, 0xDF, 0xDC }; // #DCDFE6（BGR）

    public Direct2DPinRenderer(BitmapSource image, IntPtr hwnd, double uiScale = 1.0, bool forceGdiFallback = false)
    {
        ArgumentNullException.ThrowIfNull(image);
        _hwnd = hwnd;
        _uiScale = Math.Clamp(double.IsFinite(uiScale) && uiScale > 0 ? uiScale : 1.0, 0.5, 4.0);

        Debug.Assert(Marshal.SizeOf<D2D1RenderTargetProperties>() == 28, "D2D1_RENDER_TARGET_PROPERTIES x64 size must be 28");
        Debug.Assert(Marshal.SizeOf<D2D1HwndRenderTargetProperties>() == 24, "D2D1_HWND_RENDER_TARGET_PROPERTIES x64 size must be 24");
        Debug.Assert(Marshal.SizeOf<D2D1BitmapProperties>() == 16, "D2D1_BITMAP_PROPERTIES size must be 16");

        BuildMipPyramid(image);
        if (!forceGdiFallback && hwnd != IntPtr.Zero)
        {
            TryInitializeDirect2D(Math.Max(1, _mipW[0]), Math.Max(1, _mipH[0]));
        }
        else
        {
            _lastError = forceGdiFallback ? "已强制启用 GDI+ 回退路径" : "HWND 无效，使用 GDI+ 回退路径";
        }
    }

    // ───────────────────────── 公开诊断属性 ─────────────────────────

    /// <summary>是否真正由 Direct2D 硬件路径渲染（false 表示已降级/已释放）。</summary>
    public bool IsDirect2DActive => _isDirect2DActive;
    public bool IsGdiFallbackActive => !_isDirect2DActive;
    public string BackendName => _isDirect2DActive ? "Direct2D 1.0 ID2D1HwndRenderTarget" : "GDI+ 同步双缓冲回退";
    public int BuiltMipLevelCount => _mips.Length;
    public int GpuMipCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _gpuMips.Length; i++)
                if (_gpuMips[i] != IntPtr.Zero) count++;
            return count;
        }
    }
    public int RenderFrameCount => _renderedFrames;
    public int TargetRecreateCount => _recreateCount;
    /// <summary>当前持有的 Direct2D COM 引用数；Dispose 后必须为 0。</summary>
    public int LiveComRefCount => _liveComRefs;
    public double LastRenderMs => _lastRenderMs;
    public double TotalRenderMs => _totalRenderMs;
    public double MaxRenderMs => _maxRenderMs;
    public double AverageRenderMs => _renderedFrames > 0 ? _totalRenderMs / _renderedFrames : 0.0;
    public string? LastError { get => _lastError; set => _lastError = value; }
    /// <summary>最近一次构建的源图是否含 alpha &lt; 255 的透明像素；为 true 时显示层把源图合成到 8×8 棋盘格上。</summary>
    public bool SourceHasTransparency => _sourceHasTransparency;

    /// <summary>每帧渲染耗时（毫秒）历史，供真机 VSync 压测统计。</summary>
    public double[] GetFrameTimesMsSnapshot() => _frameTimesMs.ToArray();

    /// <summary>每帧渲染时使用的缩放系数历史（按渲染顺序）。</summary>
    public double[] GetFrameZoomsSnapshot() => _frameZooms.ToArray();

    /// <summary>读取某一级 Mip 的像素尺寸（测试与诊断用）。</summary>
    public (int Width, int Height) GetMipPixelSize(int index)
    {
        if (index < 0 || index >= MipLevelCount) throw new ArgumentOutOfRangeException(nameof(index));
        return (_mipW[index], _mipH[index]);
    }

    /// <summary>
    /// 就地快速替换源图并刷新全部托管 Mipmap 与 GPU 纹理：复用现有 HWND RenderTarget，不重建窗口、不闪烁，
    /// COM 引用计数保持平衡；GDI+ 回退路径共用同一套托管 Mip，更新后同样即时生效。
    /// </summary>
    public void UpdateSourceBitmap(BitmapSource newSource)
    {
        ArgumentNullException.ThrowIfNull(newSource);
        if (_disposed) throw new ObjectDisposedException(nameof(Direct2DPinRenderer));

        var mips = new GdiBitmap[MipLevelCount];
        var pixels = new byte[MipLevelCount][];
        var widths = new int[MipLevelCount];
        var heights = new int[MipLevelCount];
        bool hasTransparency;
        try
        {
            BuildMipPyramidCore(newSource, mips, pixels, widths, heights, out hasTransparency);
        }
        catch
        {
            for (int i = 0; i < MipLevelCount; i++) mips[i]?.Dispose();
            throw;
        }

        // 先切换托管 Mip（GDI+ 回退路径立即生效），再逐一替换 GPU 纹理。
        for (int i = 0; i < MipLevelCount; i++)
        {
            _mips[i]?.Dispose();
            _mips[i] = mips[i];
            _mipPixels[i] = pixels[i];
            _mipW[i] = widths[i];
            _mipH[i] = heights[i];
        }
        _sourceHasTransparency = hasTransparency;
        _backBuffer?.Dispose();
        _backBuffer = null;

        if (_isDirect2DActive && _target != IntPtr.Zero)
        {
            bool uploadOk = true;
            for (int i = 0; i < MipLevelCount; i++)
            {
                IntPtr gpu;
                try
                {
                    gpu = CreateGpuBitmap(_mipPixels[i], _mipW[i], _mipH[i], D2D1AlphaModePremultiplied);
                }
                catch (Exception ex)
                {
                    _lastError = "就地更新 GPU 纹理失败: " + ex.Message;
                    uploadOk = false;
                    break;
                }
                ReleaseTracked(ref _gpuMips[i]);
                _gpuMips[i] = gpu;
                _liveComRefs++;
            }
            if (!uploadOk)
            {
                // 设备可能已丢失：重建 RenderTarget 与全部 GPU Mip；失败则无缝降级到已更新的 GDI+ 托管 Mip。
                _ = TryRecreateTarget(_mipW[0], _mipH[0]);
            }
        }
    }

    // ───────────────────────── Mipmap 构建 ─────────────────────────

    private void BuildMipPyramid(BitmapSource source)
    {
        var mips = new GdiBitmap[MipLevelCount];
        var pixels = new byte[MipLevelCount][];
        var widths = new int[MipLevelCount];
        var heights = new int[MipLevelCount];
        try
        {
            BuildMipPyramidCore(source, mips, pixels, widths, heights, out bool hasTransparency);
            for (int i = 0; i < MipLevelCount; i++)
            {
                _mips[i] = mips[i];
                _mipPixels[i] = pixels[i];
                _mipW[i] = widths[i];
                _mipH[i] = heights[i];
            }
            _sourceHasTransparency = hasTransparency;
        }
        catch
        {
            for (int i = 0; i < MipLevelCount; i++) mips[i]?.Dispose();
            throw;
        }
    }

    private static void BuildMipPyramidCore(BitmapSource source, GdiBitmap[] mips, byte[][] pixels, int[] widths, int[] heights, out bool hasTransparency)
    {
        byte[] level0 = ExtractDisplayBgra32(source, out int srcW, out int srcH, out hasTransparency);
        mips[0] = CreateGdiBitmapFromBgra(level0, srcW, srcH);
        pixels[0] = level0;
        widths[0] = srcW;
        heights[0] = srcH;

        for (int i = 1; i < MipLevelCount; i++)
        {
            double scale = PinMipmapPolicy.MipScales[i];
            int mw = Math.Max(1, (int)Math.Round(srcW * scale, MidpointRounding.AwayFromZero));
            int mh = Math.Max(1, (int)Math.Round(srcH * scale, MidpointRounding.AwayFromZero));
            GdiBitmap bmp = ScaleWithGdiPlusHighQuality(mips[0], srcW, srcH, mw, mh);
            mips[i] = bmp;
            widths[i] = mw;
            heights[i] = mh;
            pixels[i] = ReadGdiBitmapRaw(bmp, GdiPixelFormat.Format32bppArgb, forceOpaque: true);
        }
    }

    private static byte[] ExtractDisplayBgra32(BitmapSource source, out int width, out int height, out bool hasTransparency)
    {
        BitmapSource src = source;
        if (source.Format != PixelFormats.Bgra32)
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            converted.Freeze();
            src = converted;
        }
        width = Math.Max(1, src.PixelWidth);
        height = Math.Max(1, src.PixelHeight);
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        src.CopyPixels(pixels, stride, 0);

        hasTransparency = false;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] < 255)
            {
                hasTransparency = true;
                break;
            }
        }

        if (!hasTransparency)
        {
            // 截屏贴图全不透明：100% 沿用原 forceOpaque 快速路径（强制 A=255），与 P0/P1 像素逐字节一致。
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return pixels;
        }

        // 含透明像素（例如多边形裁剪贴图）：把源图按 Alpha 混合到 8×8 中性棋盘格（#F0F2F5 / #DCDFE6）生成显示用不透明像素，
        // 避免 forceOpaque 将透明区域变成纯黑块；真实透明通道仍完整保留在 PinWindow._baseImage / _image 中。
        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            int tileRow = y / CheckerTileSize;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 4;
                byte alpha = pixels[i + 3];
                byte[] checker = ((tileRow + x / CheckerTileSize) & 1) == 0 ? CheckerLightBgr : CheckerDarkBgr;
                if (alpha == 255)
                {
                    pixels[i + 3] = 255;
                    continue;
                }
                if (alpha == 0)
                {
                    pixels[i] = checker[0];
                    pixels[i + 1] = checker[1];
                    pixels[i + 2] = checker[2];
                    pixels[i + 3] = 255;
                    continue;
                }
                int inverse = 255 - alpha;
                pixels[i] = (byte)((pixels[i] * alpha + checker[0] * inverse + 127) / 255);
                pixels[i + 1] = (byte)((pixels[i + 1] * alpha + checker[1] * inverse + 127) / 255);
                pixels[i + 2] = (byte)((pixels[i + 2] * alpha + checker[2] * inverse + 127) / 255);
                pixels[i + 3] = 255;
            }
        }
        return pixels;
    }

    private static GdiBitmap CreateGdiBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmp = new GdiBitmap(width, height, GdiPixelFormat.Format32bppArgb);
        BitmapData data = bmp.LockBits(new GdiRectangle(0, 0, width, height), ImageLockMode.WriteOnly, GdiPixelFormat.Format32bppArgb);
        try
        {
            int rowBytes = width * 4;
            for (int y = 0; y < height; y++)
                Marshal.Copy(bgra, y * rowBytes, IntPtr.Add(data.Scan0, y * data.Stride), rowBytes);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    private static GdiBitmap ScaleWithGdiPlusHighQuality(GdiBitmap source, int srcW, int srcH, int destW, int destH)
    {
        var dest = new GdiBitmap(destW, destH, GdiPixelFormat.Format32bppArgb);
        using var g = GdiGraphics.FromImage(dest);
        g.CompositingMode = CompositingMode.SourceCopy;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        using var attrs = new ImageAttributes();
        attrs.SetWrapMode(WrapMode.TileFlipXY);
        var destRect = new GdiRectangle(0, 0, destW, destH);
        g.DrawImage(source, destRect, 0, 0, srcW, srcH, GraphicsUnit.Pixel, attrs);
        g.Flush(FlushIntention.Sync);
        return dest;
    }

    private static byte[] ReadGdiBitmapRaw(GdiBitmap bmp, GdiPixelFormat lockFormat, bool forceOpaque)
    {
        int width = bmp.Width;
        int height = bmp.Height;
        BitmapData data = bmp.LockBits(new GdiRectangle(0, 0, width, height), ImageLockMode.ReadOnly, lockFormat);
        try
        {
            int rowBytes = width * 4;
            byte[] raw = new byte[rowBytes * height];
            for (int y = 0; y < height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), raw, y * rowBytes, rowBytes);
            if (forceOpaque)
            {
                for (int i = 3; i < raw.Length; i += 4) raw[i] = 255;
            }
            return raw;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    // ───────────────────────── Direct2D 初始化 / 设备丢失恢复 ─────────────────────────

    private void TryInitializeDirect2D(int initialWidth, int initialHeight)
    {
        IntPtr factory = IntPtr.Zero;
        try
        {
            Guid iid = IidD2D1Factory;
            int hr = D2D1CreateFactory(D2D1FactorySingleThreaded, ref iid, IntPtr.Zero, out factory);
            if (hr < 0 || factory == IntPtr.Zero)
                throw new InvalidOperationException($"D2D1CreateFactory 失败 hr=0x{hr:X8}");
            _factory = factory;
            _liveComRefs++;
            if (!CreateRenderTargetAndResources(initialWidth, initialHeight, out string? error))
                throw new InvalidOperationException(error ?? "创建 ID2D1HwndRenderTarget 失败");
            _isDirect2DActive = true;
            _lastError = null;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _isDirect2DActive = false;
            ReleaseTargetResources();
            ReleaseTracked(ref _factory);
        }
    }

    private unsafe bool CreateRenderTargetAndResources(int width, int height, out string? error)
    {
        error = null;
        if (_factory == IntPtr.Zero)
        {
            error = "D2D 工厂未初始化";
            return false;
        }
        try
        {
            var rtProps = new D2D1RenderTargetProperties
            {
                type = D2D1RenderTargetTypeDefault,
                pixelFormat = new D2D1PixelFormat { format = DxgiFormatB8G8R8A8Unorm, alphaMode = D2D1AlphaModeIgnore },
                dpiX = DefaultD2D96Dpi,
                dpiY = DefaultD2D96Dpi,
                usage = D2D1UsageNone,
                minLevel = D2D1FeatureLevelDefault
            };
            var hwndProps = new D2D1HwndRenderTargetProperties
            {
                hwnd = _hwnd,
                pixelSize = new D2D1SizeU { width = (uint)Math.Max(1, width), height = (uint)Math.Max(1, height) },
                presentOptions = D2D1PresentOptionsImmediately
            };
            IntPtr target = IntPtr.Zero;
            var createTarget = (delegate* unmanaged[Stdcall]<IntPtr, D2D1RenderTargetProperties*, D2D1HwndRenderTargetProperties*, IntPtr*, int>)Vtbl(_factory)[SlotFactoryCreateHwndRenderTarget];
            int hr = createTarget(_factory, &rtProps, &hwndProps, &target);
            if (hr < 0 || target == IntPtr.Zero)
            {
                error = $"ID2D1Factory::CreateHwndRenderTarget 失败 hr=0x{hr:X8}";
                return false;
            }
            _target = target;
            _liveComRefs++;
            _targetPixelWidth = Math.Max(1, width);
            _targetPixelHeight = Math.Max(1, height);

            var createBrush = (delegate* unmanaged[Stdcall]<IntPtr, D2D1ColorF*, IntPtr, IntPtr*, int>)Vtbl(_target)[SlotCreateSolidColorBrush];
            IntPtr rimBrush = IntPtr.Zero;
            var rimColor = new D2D1ColorF { r = 1f, g = 1f, b = 1f, a = 0x3D / 255f };
            hr = createBrush(_target, &rimColor, IntPtr.Zero, &rimBrush);
            if (hr < 0 || rimBrush == IntPtr.Zero)
            {
                error = $"CreateSolidColorBrush(rim) 失败 hr=0x{hr:X8}";
                ReleaseTargetResources();
                return false;
            }
            _rimBrush = rimBrush;
            _liveComRefs++;

            IntPtr hoverBrush = IntPtr.Zero;
            // 精密钴蓝悬停描边（方案 A）；每帧按当前主题重新 SetColor，这里只是初始值。
            var hoverColor = new D2D1ColorF { r = 0x2F / 255f, g = 0x6F / 255f, b = 0xED / 255f, a = 0f };
            hr = createBrush(_target, &hoverColor, IntPtr.Zero, &hoverBrush);
            if (hr < 0 || hoverBrush == IntPtr.Zero)
            {
                error = $"CreateSolidColorBrush(hover) 失败 hr=0x{hr:X8}";
                ReleaseTargetResources();
                return false;
            }
            _hoverBrush = hoverBrush;
            _liveComRefs++;

            // 悬停工具条复用同一支可换色实心画刷（每次 SetColor 后绘制），纳入 COM 引用计数。
            IntPtr toolbarBrush = IntPtr.Zero;
            var toolbarColor = new D2D1ColorF { r = 1f, g = 1f, b = 1f, a = 1f };
            hr = createBrush(_target, &toolbarColor, IntPtr.Zero, &toolbarBrush);
            if (hr < 0 || toolbarBrush == IntPtr.Zero)
            {
                error = $"CreateSolidColorBrush(toolbar) 失败 hr=0x{hr:X8}";
                ReleaseTargetResources();
                return false;
            }
            _toolbarBrush = toolbarBrush;
            _liveComRefs++;

            // 圆头圆角描边样式（矢量图标）：创建失败时降级为默认描边继续渲染，不阻断硬件路径。
            if (_toolbarStrokeStyle == IntPtr.Zero)
            {
                try
                {
                    var strokeProps = new D2D1StrokeStyleProperties
                    {
                        startCap = D2dCapRound,
                        endCap = D2dCapRound,
                        dashCap = D2dCapRound,
                        lineJoin = D2dLineJoinRound,
                        miterLimit = 10f,
                        dashStyle = D2dDashSolid,
                        dashOffset = 0f
                    };
                    IntPtr strokeStyle = IntPtr.Zero;
                    var createStrokeStyle = (delegate* unmanaged[Stdcall]<IntPtr, D2D1StrokeStyleProperties*, float*, uint, IntPtr*, int>)Vtbl(_factory)[SlotFactoryCreateStrokeStyle];
                    int styleHr = createStrokeStyle(_factory, &strokeProps, null, 0u, &strokeStyle);
                    if (styleHr >= 0 && strokeStyle != IntPtr.Zero)
                    {
                        _toolbarStrokeStyle = strokeStyle;
                        _liveComRefs++;
                    }
                }
                catch
                {
                    // 描边样式为可选装饰，失败时保持 IntPtr.Zero 使用默认平头描边。
                }
            }

            for (int i = 0; i < MipLevelCount; i++)
            {
                IntPtr gpu = CreateGpuBitmap(_mipPixels[i], _mipW[i], _mipH[i], D2D1AlphaModePremultiplied);
                _gpuMips[i] = gpu;
                _liveComRefs++;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            ReleaseTargetResources();
            return false;
        }
    }

    private unsafe IntPtr CreateGpuBitmap(byte[] raw, int width, int height, int alphaMode)
    {
        if (_target == IntPtr.Zero) throw new InvalidOperationException("RenderTarget 尚未创建");
        if (raw is null || raw.Length < width * height * 4) throw new ArgumentException("像素缓冲区尺寸不足", nameof(raw));
        var props = new D2D1BitmapProperties
        {
            pixelFormat = new D2D1PixelFormat { format = DxgiFormatB8G8R8A8Unorm, alphaMode = alphaMode },
            dpiX = DefaultD2D96Dpi,
            dpiY = DefaultD2D96Dpi
        };
        // x64 ABI：8 字节的 D2D1_SIZE_U（width,height）按值放入单个 64 位寄存器；显式打包避免结构体值传递歧义。
        ulong packedSize = ((ulong)(uint)height << 32) | (uint)width;
        IntPtr bitmap = IntPtr.Zero;
        fixed (byte* p = raw)
        {
            var createBitmap = (delegate* unmanaged[Stdcall]<IntPtr, ulong, byte*, uint, D2D1BitmapProperties*, IntPtr*, int>)Vtbl(_target)[SlotCreateBitmap];
            int hr = createBitmap(_target, packedSize, p, (uint)(width * 4), &props, &bitmap);
            if (hr < 0 || bitmap == IntPtr.Zero)
                throw new InvalidOperationException($"ID2D1RenderTarget::CreateBitmap 失败 ({width}x{height}) hr=0x{hr:X8}");
        }
        return bitmap;
    }

    private bool TryRecreateTarget(int width, int height)
    {
        if (_factory == IntPtr.Zero) return false;
        ReleaseTargetResources();
        if (!CreateRenderTargetAndResources(width, height, out string? error))
        {
            _lastError = error ?? "设备丢失后重建 RenderTarget 失败";
            ReleaseTargetResources();
            ReleaseTracked(ref _factory);
            _isDirect2DActive = false;
            return false;
        }
        _recreateCount++;
        _isDirect2DActive = true;
        return true;
    }

    private void ReleaseTargetResources()
    {
        for (int i = 0; i < _gpuMips.Length; i++) ReleaseTracked(ref _gpuMips[i]);
        ReleaseTracked(ref _rimBrush);
        ReleaseTracked(ref _hoverBrush);
        ReleaseTracked(ref _toolbarBrush);
        ReleaseTracked(ref _toolbarStrokeStyle);
        ReleaseTracked(ref _zoomBadge.GpuBitmap);
        ReleaseTracked(ref _opacityBadge.GpuBitmap);
        ReleaseTracked(ref _statusBadge.GpuBitmap);
        ReleaseTracked(ref _target);
        _targetPixelWidth = 0;
        _targetPixelHeight = 0;
    }

    private void ReleaseTracked(ref IntPtr comPtr)
    {
        if (comPtr == IntPtr.Zero) return;
        ComReleaseRaw(comPtr);
        comPtr = IntPtr.Zero;
        if (_liveComRefs > 0) _liveComRefs--;
    }

    private static unsafe void ComReleaseRaw(IntPtr comPtr)
    {
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(comPtr)[SlotRelease];
        _ = release(comPtr);
    }

    private static unsafe IntPtr* Vtbl(IntPtr com) => *(IntPtr**)com;

    // ───────────────────────── 渲染入口（同步） ─────────────────────────

    /// <summary>
    /// 同步渲染一帧：必要时 Resize 目标；同一 BeginDraw/EndDraw 内完成主图 + 边框 + 胶囊。
    /// 若设备丢失（D2DERR_RECREATE_TARGET）自动重建目标重试；重建失败则本帧立即无缝走 GDI+ 回退。
    /// </summary>
    public bool Render(int width, int height, double zoom, in PinOverlayState overlay, IntPtr paintDc = default)
    {
        // 兼容旧调用面：默认不绘制悬停工具条（Alpha = 0），与原图逐像素一致。
        PinHoverBarRenderState hiddenHoverBar = PinHoverBarRenderState.Hidden;
        return Render(width, height, zoom, overlay, hiddenHoverBar, paintDc);
    }

    internal bool Render(int width, int height, double zoom, in PinOverlayState overlay, in PinHoverBarRenderState hoverBar, IntPtr paintDc = default)
    {
        if (_disposed) return false;
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        long start = Stopwatch.GetTimestamp();
        bool ok;
        if (_isDirect2DActive)
        {
            _needsRecreate = false;
            ok = RenderDirect2D(width, height, zoom, overlay, hoverBar);
            if (!ok && _needsRecreate)
            {
                if (TryRecreateTarget(width, height))
                {
                    _needsRecreate = false;
                    ok = RenderDirect2D(width, height, zoom, overlay, hoverBar);
                }
            }
            if (!ok && !_isDirect2DActive)
                ok = RenderGdiFallback(width, height, zoom, overlay, hoverBar, paintDc);
        }
        else
        {
            ok = RenderGdiFallback(width, height, zoom, overlay, hoverBar, paintDc);
        }
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        _lastRenderMs = elapsedMs;
        _totalRenderMs += elapsedMs;
        if (elapsedMs > _maxRenderMs) _maxRenderMs = elapsedMs;
        _renderedFrames++;
        _frameTimesMs.Add(elapsedMs);
        _frameZooms.Add(zoom);
        return ok;
    }

    private static float ClampAlpha(double value) => (float)Math.Clamp(double.IsFinite(value) ? value : 0.0, 0.0, 1.0);

    private unsafe bool RenderDirect2D(int width, int height, double zoom, in PinOverlayState overlay, in PinHoverBarRenderState hoverBar)
    {
        IntPtr target = _target;
        if (target == IntPtr.Zero) return false;

        if (width != _targetPixelWidth || height != _targetPixelHeight)
        {
            var size = new D2D1SizeU { width = (uint)width, height = (uint)height };
            var resize = (delegate* unmanaged[Stdcall]<IntPtr, D2D1SizeU*, int>)Vtbl(target)[SlotHwndResize];
            int resizeHr = resize(target, &size);
            if (resizeHr < 0)
            {
                _needsRecreate = true;
                _lastError = $"ID2D1HwndRenderTarget::Resize({width}x{height}) 失败 hr=0x{resizeHr:X8}";
                return false;
            }
            _targetPixelWidth = width;
            _targetPixelHeight = height;
        }

        IntPtr* vtbl = Vtbl(target);
        var beginDraw = (delegate* unmanaged[Stdcall]<IntPtr, void>)vtbl[SlotBeginDraw];
        var endDraw = (delegate* unmanaged[Stdcall]<IntPtr, ulong*, ulong*, int>)vtbl[SlotEndDraw];
        var clear = (delegate* unmanaged[Stdcall]<IntPtr, D2D1ColorF*, void>)vtbl[SlotClear];
        var fillRect = (delegate* unmanaged[Stdcall]<IntPtr, D2D1RectF*, IntPtr, void>)vtbl[SlotFillRectangle];
        var drawBitmap = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1RectF*, float, int, D2D1RectF*, void>)vtbl[SlotDrawBitmap];

        beginDraw(target);

        // 1) 主题底色（WindowBackdrop）：仅作为窗口边缘/未覆盖区域的兜底；主图立即铺满。
        ThemeTokens theme = ThemePalette.Get(hoverBar.IsDarkTheme);
        var background = new D2D1ColorF { r = theme.WindowBackdrop.R / 255f, g = theme.WindowBackdrop.G / 255f, b = theme.WindowBackdrop.B / 255f, a = 1f };
        clear(target, &background);

        // 2) 主图：按缩放选择 Mip + 插值模式，整图铺满窗口物理像素矩形。
        int mipIndex = Math.Clamp(PinMipmapPolicy.SelectMipIndex(zoom), 0, MipLevelCount - 1);
        int interpolation = PinMipmapPolicy.SelectInterpolationMode(zoom);
        IntPtr mip = _gpuMips[mipIndex];
        if (mip != IntPtr.Zero)
        {
            var dest = new D2D1RectF { left = 0f, top = 0f, right = width, bottom = height };
            var src = new D2D1RectF { left = 0f, top = 0f, right = _mipW[mipIndex], bottom = _mipH[mipIndex] };
            drawBitmap(target, mip, &dest, 1.0f, interpolation, &src);
        }

        // 3) 1px 主题轮廓 RimBorder（四边用像素对齐的实心条填充，避免描边居中造成 2px 发虚）。
        //    深色：半透明白色微光；浅色：BorderStrong 中性冷灰轮廓。
        float rimAlpha = ClampAlpha(overlay.RimAlpha);
        if (rimAlpha > 0.001f && _rimBrush != IntPtr.Zero)
        {
            var rimColor = theme.IsDark
                ? new D2D1ColorF { r = 1f, g = 1f, b = 1f, a = (0x3D / 255f) * rimAlpha }
                : new D2D1ColorF { r = theme.BorderStrong.R / 255f, g = theme.BorderStrong.G / 255f, b = theme.BorderStrong.B / 255f, a = (0xC0 / 255f) * rimAlpha };
            var setColor = (delegate* unmanaged[Stdcall]<IntPtr, D2D1ColorF*, void>)Vtbl(_rimBrush)[SlotSolidBrushSetColor];
            setColor(_rimBrush, &rimColor);
            var top = new D2D1RectF { left = 0f, top = 0f, right = width, bottom = 1f };
            var bottom = new D2D1RectF { left = 0f, top = height - 1f, right = width, bottom = height };
            var left = new D2D1RectF { left = 0f, top = 0f, right = 1f, bottom = height };
            var right = new D2D1RectF { left = width - 1f, top = 0f, right = width, bottom = height };
            fillRect(target, &top, _rimBrush);
            fillRect(target, &bottom, _rimBrush);
            fillRect(target, &left, _rimBrush);
            fillRect(target, &right, _rimBrush);
        }

        // 4) 1.5px 悬停精密钴蓝 HoverBorder（Accent #2F6FED / #2563EB），Alpha 随悬停状态平滑淡入淡出。
        float hoverAlpha = ClampAlpha(overlay.HoverAlpha);
        if (hoverAlpha > 0.003f && _hoverBrush != IntPtr.Zero)
        {
            const float t = 1.5f;
            var hoverColor = new D2D1ColorF { r = theme.Accent.R / 255f, g = theme.Accent.G / 255f, b = theme.Accent.B / 255f, a = hoverAlpha };
            var setHoverColor = (delegate* unmanaged[Stdcall]<IntPtr, D2D1ColorF*, void>)Vtbl(_hoverBrush)[SlotSolidBrushSetColor];
            setHoverColor(_hoverBrush, &hoverColor);
            var top = new D2D1RectF { left = 0f, top = 0f, right = width, bottom = t };
            var bottom = new D2D1RectF { left = 0f, top = height - t, right = width, bottom = height };
            var left = new D2D1RectF { left = 0f, top = 0f, right = t, bottom = height };
            var right = new D2D1RectF { left = width - t, top = 0f, right = width, bottom = height };
            fillRect(target, &top, _hoverBrush);
            fillRect(target, &bottom, _hoverBrush);
            fillRect(target, &left, _hoverBrush);
            fillRect(target, &right, _hoverBrush);
        }

        // 4.5) 悬停浮条：仅在 Alpha > 0.001 且客户区满足最小尺寸时绘制；隐藏态零像素改动。
        DrawHoverToolbarDirect2D(target, vtbl, width, height, hoverBar);

        // 5) 胶囊提示：右上缩放/透明度、底部状态；文字变化才重绘上传，支持整体透明度淡出。
        float s = (float)_uiScale;
        float rightMargin = MathF.Round(8f * s);
        float firstRowY = MathF.Round(8f * s);
        float secondRowY = MathF.Round(38f * s);
        float bottomMargin = MathF.Round(10f * s);
        IntPtr drawBitmapPtr = (IntPtr)drawBitmap;
        bool dark = hoverBar.IsDarkTheme;
        if (EnsureBadge(_zoomBadge, overlay.ZoomBadgeText, false, dark))
            DrawBadgeD2D(drawBitmapPtr, _zoomBadge, width - rightMargin - _zoomBadge.Width, firstRowY, ClampAlpha(overlay.ZoomBadgeAlpha));
        if (EnsureBadge(_opacityBadge, overlay.OpacityBadgeText, false, dark))
            DrawBadgeD2D(drawBitmapPtr, _opacityBadge, width - rightMargin - _opacityBadge.Width, secondRowY, ClampAlpha(overlay.OpacityBadgeAlpha));
        if (EnsureBadge(_statusBadge, overlay.StatusBadgeText, overlay.StatusIsError, dark))
            DrawBadgeD2D(drawBitmapPtr, _statusBadge, MathF.Round((width - _statusBadge.Width) / 2f), height - bottomMargin - _statusBadge.Height, ClampAlpha(overlay.StatusBadgeAlpha));

        int endHr = endDraw(target, null, null);
        if (endHr == D2DErrRecreateTarget)
        {
            _needsRecreate = true;
            _lastError = "EndDraw 返回 D2DERR_RECREATE_TARGET(0x8899000C)，自动重建目标";
            return false;
        }
        if (endHr < 0)
        {
            _lastError = $"ID2D1RenderTarget::EndDraw 失败 hr=0x{endHr:X8}";
            return false;
        }
        return true;
    }

    private unsafe void DrawBadgeD2D(IntPtr drawBitmapPtr, BadgeSlot slot, float x, float y, float alpha)
    {
        if (alpha <= (float)BadgeAlphaEpsilon || slot.GpuBitmap == IntPtr.Zero) return;
        var drawBitmap = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1RectF*, float, int, D2D1RectF*, void>)drawBitmapPtr;
        var dest = new D2D1RectF { left = x, top = y, right = x + slot.Width, bottom = y + slot.Height };
        drawBitmap(_target, slot.GpuBitmap, &dest, Math.Clamp(alpha, 0f, 1f), PinMipmapPolicy.NearestNeighborMode, null);
    }

    // ───────────────────────── 悬停浮条（Direct2D 1.0 矢量 + GDI+ 回退同构绘制） ─────────────────────────

    private static int NormalizeHoverButtonIndex(int index)
        => index >= 0 && index < PinHoverToolbarLayout.ButtonCount ? index : -1;

    private static (byte R, byte G, byte B, byte A) HoverBaseColor(bool isDark)
    {
        ThemeTokens t = ThemePalette.Get(isDark);
        return (t.OverlaySurface.R, t.OverlaySurface.G, t.OverlaySurface.B, t.OverlaySurface.A);
    }

    private static (byte R, byte G, byte B, byte A) HoverBorderColor(bool isDark)
    {
        ThemeTokens t = ThemePalette.Get(isDark);
        return (t.OverlayBorder.R, t.OverlayBorder.G, t.OverlayBorder.B, t.OverlayBorder.A);
    }

    private static (byte R, byte G, byte B, byte A) HoverShadowColor(bool isDark)
    {
        if (isDark) return (0x00, 0x00, 0x00, 0x66);
        return (0x00, 0x00, 0x00, 0x40);
    }

    private static (byte R, byte G, byte B, byte A) HoverIconColor(bool isDark)
    {
        ThemeTokens t = ThemePalette.Get(isDark);
        return (t.TextPrimary.R, t.TextPrimary.G, t.TextPrimary.B, isDark ? (byte)0xEA : (byte)0xEB);
    }

    private static (byte R, byte G, byte B, byte A) HoverIconActiveColor(bool isDark)
    {
        ThemeTokens t = ThemePalette.Get(isDark);
        return (t.TextPrimary.R, t.TextPrimary.G, t.TextPrimary.B, 0xFF);
    }

    private static (byte R, byte G, byte B, byte A) HoverPillColor(bool isDark, bool pressed)
    {
        ThemeTokens t = ThemePalette.Get(isDark);
        System.Windows.Media.Color c = pressed ? t.SurfacePressed : t.SurfaceHover;
        return (c.R, c.G, c.B, c.A);
    }

    private static (byte R, byte G, byte B, byte A) HoverCloseColor(bool pressed)
    {
        ThemeTokens t = ThemePalette.Get(true);
        if (pressed) return (0xB8, 0x38, 0x38, 0xFF);
        return (t.Danger.R, t.Danger.G, t.Danger.B, 0xFF);
    }

    private static float HoverColorAlpha((byte R, byte G, byte B, byte A) color, float alpha)
        => (color.A / 255f) * Math.Clamp(alpha, 0f, 1f);

    private static GdiColor HoverGdiColor((byte R, byte G, byte B, byte A) color, float alpha)
        => GdiColor.FromArgb((int)MathF.Round(color.A * Math.Clamp(alpha, 0f, 1f)), color.R, color.G, color.B);

    private static D2D1RoundedRect MakeD2DRoundedRect(float x, float y, float width, float height, float radius) => new()
    {
        rect = new D2D1RectF { left = x, top = y, right = x + width, bottom = y + height },
        radiusX = radius,
        radiusY = radius
    };

    private static ulong PackD2DPoint(float x, float y)
        => ((ulong)BitConverter.SingleToUInt32Bits(y) << 32) | BitConverter.SingleToUInt32Bits(x);

    private static unsafe void SetD2DBrushColor(IntPtr brush, (byte R, byte G, byte B, byte A) color, float alpha)
    {
        var d2dColor = new D2D1ColorF
        {
            r = color.R / 255f,
            g = color.G / 255f,
            b = color.B / 255f,
            a = HoverColorAlpha(color, alpha)
        };
        var setColor = (delegate* unmanaged[Stdcall]<IntPtr, D2D1ColorF*, void>)Vtbl(brush)[SlotSolidBrushSetColor];
        setColor(brush, &d2dColor);
    }

    private unsafe void DrawHoverToolbarDirect2D(IntPtr target, IntPtr* vtbl, int width, int height, in PinHoverBarRenderState state)
    {
        float alpha = state.Alpha;
        if (!float.IsFinite(alpha)) alpha = 0f;
        alpha = Math.Clamp(alpha, 0f, 1f);
        // 零差异铁律：隐藏态（Alpha ≤ 0.001）或客户区不足以完整容纳浮条时不触碰任何像素。
        if (alpha <= HoverBarAlphaEpsilon) return;
        if (!PinHoverToolbarLayout.TryCompute(width, height, out PinHoverToolbarGeometry layout)) return;
        IntPtr brush = _toolbarBrush;
        if (brush == IntPtr.Zero) return;

        bool dark = state.IsDarkTheme;
        int hovered = NormalizeHoverButtonIndex(state.HoveredButtonIndex);
        int pressed = NormalizeHoverButtonIndex(state.PressedButtonIndex);
        var fillRounded = (delegate* unmanaged[Stdcall]<IntPtr, D2D1RoundedRect*, IntPtr, void>)vtbl[SlotFillRoundedRectangle];
        var drawRounded = (delegate* unmanaged[Stdcall]<IntPtr, D2D1RoundedRect*, IntPtr, float, IntPtr, void>)vtbl[SlotDrawRoundedRectangle];

        // 1) 柔和投影（胶囊下方 1.5px，仍在 8px 底部留白内）。
        var shadowRect = MakeD2DRoundedRect(layout.X, layout.Y + 1.5f, layout.Width, layout.Height, layout.CornerRadius);
        SetD2DBrushColor(brush, HoverShadowColor(dark), alpha);
        fillRounded(target, &shadowRect, brush);

        // 2) 半透明胶囊底板。
        var baseRect = MakeD2DRoundedRect(layout.X, layout.Y, layout.Width, layout.Height, layout.CornerRadius);
        SetD2DBrushColor(brush, HoverBaseColor(dark), alpha);
        fillRounded(target, &baseRect, brush);

        // 3) 1px 细边框（内缩 0.5px 避免被目标边缘裁切）。
        var borderRect = MakeD2DRoundedRect(layout.X + 0.5f, layout.Y + 0.5f, layout.Width - 1f, layout.Height - 1f, layout.CornerRadius - 0.5f);
        SetD2DBrushColor(brush, HoverBorderColor(dark), alpha);
        drawRounded(target, &borderRect, brush, 1f, IntPtr.Zero);

        // 4) 按钮：悬停/按下高亮药丸 + 矢量图标（Close 悬停/按下使用 #E81123 红底白 X）。
        for (int i = 0; i < PinHoverToolbarLayout.ButtonCount; i++)
        {
            bool isHovered = hovered == i;
            bool isPressed = pressed == i;
            bool active = isHovered || isPressed;
            float bx = layout.GetButtonLeft(i);
            float by = layout.GetButtonTop(i);
            if (active)
            {
                if (i == PinHoverToolbarLayout.CloseButtonIndex)
                    SetD2DBrushColor(brush, HoverCloseColor(isPressed), alpha);
                else
                    SetD2DBrushColor(brush, HoverPillColor(dark, isPressed), alpha);
                var pillRect = MakeD2DRoundedRect(bx, by, layout.ButtonSize, layout.ButtonSize, layout.ButtonCornerRadius);
                fillRounded(target, &pillRect, brush);
            }

            bool closeActive = i == PinHoverToolbarLayout.CloseButtonIndex && active;
            (byte R, byte G, byte B, byte A) iconColor = closeActive
                ? HoverIconActiveColor(true)
                : active ? HoverIconActiveColor(dark) : HoverIconColor(dark);
            SetD2DBrushColor(brush, iconColor, alpha);
            DrawHoverToolbarIconD2D(i, target, vtbl, brush, layout, dark, iconColor, alpha);
        }
    }

    private unsafe void DrawHoverToolbarIconD2D(
        int buttonIndex,
        IntPtr target,
        IntPtr* vtbl,
        IntPtr brush,
        in PinHoverToolbarGeometry layout,
        bool isDark,
        (byte R, byte G, byte B, byte A) iconColor,
        float alpha)
    {
        var drawLine = (delegate* unmanaged[Stdcall]<IntPtr, ulong, ulong, IntPtr, float, IntPtr, void>)vtbl[SlotDrawLine];
        var drawRounded = (delegate* unmanaged[Stdcall]<IntPtr, D2D1RoundedRect*, IntPtr, float, IntPtr, void>)vtbl[SlotDrawRoundedRectangle];
        var fillRounded = (delegate* unmanaged[Stdcall]<IntPtr, D2D1RoundedRect*, IntPtr, void>)vtbl[SlotFillRoundedRectangle];
        IntPtr strokeStyle = _toolbarStrokeStyle;
        float cx = layout.GetButtonCenterX(buttonIndex);
        float cy = layout.GetButtonCenterY(buttonIndex);

        switch (buttonIndex)
        {
            case PinHoverToolbarLayout.EditButtonIndex:
            {
                const float w = 1.6f;
                drawLine(target, PackD2DPoint(cx - 5.8f, cy + 5.8f), PackD2DPoint(cx - 1.9f, cy + 4.9f), brush, w, strokeStyle);
                drawLine(target, PackD2DPoint(cx - 1.9f, cy + 4.9f), PackD2DPoint(cx + 5.0f, cy - 2.0f), brush, w, strokeStyle);
                drawLine(target, PackD2DPoint(cx + 5.0f, cy - 2.0f), PackD2DPoint(cx + 2.0f, cy - 5.0f), brush, w, strokeStyle);
                drawLine(target, PackD2DPoint(cx + 2.0f, cy - 5.0f), PackD2DPoint(cx - 4.9f, cy + 1.9f), brush, w, strokeStyle);
                drawLine(target, PackD2DPoint(cx - 4.9f, cy + 1.9f), PackD2DPoint(cx - 5.8f, cy + 5.8f), brush, w, strokeStyle);
                break;
            }
            case PinHoverToolbarLayout.CopyButtonIndex:
            {
                const float w = 1.5f;
                var back = MakeD2DRoundedRect(cx - 6.5f, cy - 4.0f, 8.5f, 10.0f, 2.2f);
                drawRounded(target, &back, brush, w, IntPtr.Zero);
                var front = MakeD2DRoundedRect(cx - 2.0f, cy - 6.0f, 8.5f, 10.0f, 2.2f);
                // 用胶囊底色遮住前景框内部的后框线条，只保留错位双框轮廓。
                SetD2DBrushColor(brush, HoverBaseColor(isDark), alpha);
                fillRounded(target, &front, brush);
                SetD2DBrushColor(brush, iconColor, alpha);
                drawRounded(target, &front, brush, w, IntPtr.Zero);
                break;
            }
            case PinHoverToolbarLayout.SaveButtonIndex:
            {
                const float w = 1.8f;
                drawLine(target, PackD2DPoint(cx, cy - 6.2f), PackD2DPoint(cx, cy + 1.6f), brush, w, strokeStyle);
                drawLine(target, PackD2DPoint(cx - 3.6f, cy - 1.8f), PackD2DPoint(cx, cy + 1.6f), brush, w, strokeStyle);
                drawLine(target, PackD2DPoint(cx + 3.6f, cy - 1.8f), PackD2DPoint(cx, cy + 1.6f), brush, w, strokeStyle);
                const float trayWidth = 1.6f;
                drawLine(target, PackD2DPoint(cx - 6.0f, cy + 2.2f), PackD2DPoint(cx - 6.0f, cy + 5.4f), brush, trayWidth, strokeStyle);
                drawLine(target, PackD2DPoint(cx - 6.0f, cy + 5.4f), PackD2DPoint(cx + 6.0f, cy + 5.4f), brush, trayWidth, strokeStyle);
                drawLine(target, PackD2DPoint(cx + 6.0f, cy + 5.4f), PackD2DPoint(cx + 6.0f, cy + 2.2f), brush, trayWidth, strokeStyle);
                break;
            }
            case PinHoverToolbarLayout.CloseButtonIndex:
            {
                const float w = 2.0f;
                drawLine(target, PackD2DPoint(cx - 5.0f, cy - 5.0f), PackD2DPoint(cx + 5.0f, cy + 5.0f), brush, w, strokeStyle);
                drawLine(target, PackD2DPoint(cx + 5.0f, cy - 5.0f), PackD2DPoint(cx - 5.0f, cy + 5.0f), brush, w, strokeStyle);
                break;
            }
        }
    }

    private static void DrawHoverToolbarGdi(GdiGraphics g, int width, int height, in PinHoverBarRenderState state)
    {
        float alpha = state.Alpha;
        if (!float.IsFinite(alpha)) alpha = 0f;
        alpha = Math.Clamp(alpha, 0f, 1f);
        if (alpha <= HoverBarAlphaEpsilon) return;
        if (!PinHoverToolbarLayout.TryCompute(width, height, out PinHoverToolbarGeometry layout)) return;

        bool dark = state.IsDarkTheme;
        int hovered = NormalizeHoverButtonIndex(state.HoveredButtonIndex);
        int pressed = NormalizeHoverButtonIndex(state.PressedButtonIndex);
        SmoothingMode previousSmoothing = g.SmoothingMode;
        PixelOffsetMode previousPixelOffset = g.PixelOffsetMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        try
        {
            using (var shadowBrush = new GdiBrush(HoverGdiColor(HoverShadowColor(dark), alpha)))
            using (GraphicsPath shadowPath = CreateRoundedRectPath(new GdiRectangleF(layout.X, layout.Y + 1.5f, layout.Width, layout.Height), layout.CornerRadius))
            {
                g.FillPath(shadowBrush, shadowPath);
            }
            using (var baseBrush = new GdiBrush(HoverGdiColor(HoverBaseColor(dark), alpha)))
            using (GraphicsPath basePath = CreateRoundedRectPath(new GdiRectangleF(layout.X, layout.Y, layout.Width, layout.Height), layout.CornerRadius))
            {
                g.FillPath(baseBrush, basePath);
            }
            using (var borderPen = new GdiPen(HoverGdiColor(HoverBorderColor(dark), alpha), 1f))
            using (GraphicsPath borderPath = CreateRoundedRectPath(new GdiRectangleF(layout.X + 0.5f, layout.Y + 0.5f, layout.Width - 1f, layout.Height - 1f), layout.CornerRadius - 0.5f))
            {
                g.DrawPath(borderPen, borderPath);
            }

            for (int i = 0; i < PinHoverToolbarLayout.ButtonCount; i++)
            {
                bool isHovered = hovered == i;
                bool isPressed = pressed == i;
                bool active = isHovered || isPressed;
                float bx = layout.GetButtonLeft(i);
                float by = layout.GetButtonTop(i);
                if (active)
                {
                    (byte R, byte G, byte B, byte A) pillColor = i == PinHoverToolbarLayout.CloseButtonIndex
                        ? HoverCloseColor(isPressed)
                        : HoverPillColor(dark, isPressed);
                    using var pillBrush = new GdiBrush(HoverGdiColor(pillColor, alpha));
                    using GraphicsPath pillPath = CreateRoundedRectPath(new GdiRectangleF(bx, by, layout.ButtonSize, layout.ButtonSize), layout.ButtonCornerRadius);
                    g.FillPath(pillBrush, pillPath);
                }

                (byte R, byte G, byte B, byte A) iconColor = i == PinHoverToolbarLayout.CloseButtonIndex && active
                    ? HoverIconActiveColor(true)
                    : active ? HoverIconActiveColor(dark) : HoverIconColor(dark);
                DrawHoverToolbarIconGdi(g, i, layout, dark, iconColor, alpha);
            }
        }
        finally
        {
            g.SmoothingMode = previousSmoothing;
            g.PixelOffsetMode = previousPixelOffset;
        }
    }

    private static void DrawHoverToolbarIconGdi(
        GdiGraphics g,
        int buttonIndex,
        in PinHoverToolbarGeometry layout,
        bool isDark,
        (byte R, byte G, byte B, byte A) iconColor,
        float alpha)
    {
        float cx = layout.GetButtonCenterX(buttonIndex);
        float cy = layout.GetButtonCenterY(buttonIndex);
        using var pen = new GdiPen(HoverGdiColor(iconColor, alpha), 1.6f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        switch (buttonIndex)
        {
            case PinHoverToolbarLayout.EditButtonIndex:
            {
                pen.Width = 1.6f;
                g.DrawLine(pen, cx - 5.8f, cy + 5.8f, cx - 1.9f, cy + 4.9f);
                g.DrawLine(pen, cx - 1.9f, cy + 4.9f, cx + 5.0f, cy - 2.0f);
                g.DrawLine(pen, cx + 5.0f, cy - 2.0f, cx + 2.0f, cy - 5.0f);
                g.DrawLine(pen, cx + 2.0f, cy - 5.0f, cx - 4.9f, cy + 1.9f);
                g.DrawLine(pen, cx - 4.9f, cy + 1.9f, cx - 5.8f, cy + 5.8f);
                break;
            }
            case PinHoverToolbarLayout.CopyButtonIndex:
            {
                pen.Width = 1.5f;
                using (GraphicsPath back = CreateRoundedRectPath(new GdiRectangleF(cx - 6.5f, cy - 4.0f, 8.5f, 10.0f), 2.2f))
                {
                    g.DrawPath(pen, back);
                }
                using var fillBrush = new GdiBrush(HoverGdiColor(HoverBaseColor(isDark), alpha));
                using GraphicsPath front = CreateRoundedRectPath(new GdiRectangleF(cx - 2.0f, cy - 6.0f, 8.5f, 10.0f), 2.2f);
                g.FillPath(fillBrush, front);
                g.DrawPath(pen, front);
                break;
            }
            case PinHoverToolbarLayout.SaveButtonIndex:
            {
                pen.Width = 1.8f;
                g.DrawLine(pen, cx, cy - 6.2f, cx, cy + 1.6f);
                g.DrawLine(pen, cx - 3.6f, cy - 1.8f, cx, cy + 1.6f);
                g.DrawLine(pen, cx + 3.6f, cy - 1.8f, cx, cy + 1.6f);
                pen.Width = 1.6f;
                g.DrawLine(pen, cx - 6.0f, cy + 2.2f, cx - 6.0f, cy + 5.4f);
                g.DrawLine(pen, cx - 6.0f, cy + 5.4f, cx + 6.0f, cy + 5.4f);
                g.DrawLine(pen, cx + 6.0f, cy + 5.4f, cx + 6.0f, cy + 2.2f);
                break;
            }
            case PinHoverToolbarLayout.CloseButtonIndex:
            {
                pen.Width = 2.0f;
                g.DrawLine(pen, cx - 5.0f, cy - 5.0f, cx + 5.0f, cy + 5.0f);
                g.DrawLine(pen, cx + 5.0f, cy - 5.0f, cx - 5.0f, cy + 5.0f);
                break;
            }
        }
    }

    // ───────────────────────── 胶囊位图（GDI+ 绘制 → PArgb 原始字节） ─────────────────────────

    private bool EnsureBadge(BadgeSlot slot, string text, bool isError, bool isDark)
    {
        if (string.IsNullOrEmpty(text)) return false;
        string key = (isError ? "E:" : "N:") + (isDark ? "D:" : "L:") + text;
        if (slot.Key != key || slot.Managed is null || slot.Raw is null)
        {
            ReleaseTracked(ref slot.GpuBitmap);
            slot.Managed?.Dispose();
            slot.Managed = null;
            slot.Raw = null;
            try
            {
                (GdiBitmap bmp, byte[] raw, int w, int h) = BuildBadgeArtifacts(text, isError, isDark);
                slot.Key = key;
                slot.Managed = bmp;
                slot.Raw = raw;
                slot.Width = w;
                slot.Height = h;
            }
            catch (Exception ex)
            {
                _lastError = "生成胶囊位图失败: " + ex.Message;
                slot.Key = string.Empty;
                return false;
            }
        }
        if (_isDirect2DActive && _target != IntPtr.Zero && slot.GpuBitmap == IntPtr.Zero && slot.Raw is not null)
        {
            try
            {
                IntPtr gpu = CreateGpuBitmap(slot.Raw, slot.Width, slot.Height, D2D1AlphaModePremultiplied);
                slot.GpuBitmap = gpu;
                _liveComRefs++;
            }
            catch (Exception ex)
            {
                _lastError = "上传胶囊位图失败: " + ex.Message;
            }
        }
        return true;
    }

    private (GdiBitmap Bitmap, byte[] Raw, int Width, int Height) BuildBadgeArtifacts(string text, bool isError, bool isDark)
    {
        ThemeTokens theme = ThemePalette.Get(isDark);
        float s = (float)_uiScale;
        float padX = MathF.Round(10f * s);
        float padY = MathF.Round(3f * s);
        float maxBadgeWidth = MathF.Round(320f * s);
        float maxTextWidth = MathF.Max(8f * s, maxBadgeWidth - 2f * padX);
        float fontPx = 12f * s;

        GdiFont font;
        try
        {
            font = new GdiFont("Microsoft YaHei UI", fontPx, GdiFontStyle.Bold, GraphicsUnit.Pixel);
        }
        catch
        {
            font = new GdiFont(System.Drawing.FontFamily.GenericSansSerif, fontPx, GdiFontStyle.Bold, GraphicsUnit.Pixel);
        }

        using (font)
        {
            SizeF textSize = MeasureBadgeText(text, font);
            if (textSize.Width > maxTextWidth && text.Length > 1)
            {
                string candidate = text;
                while (candidate.Length > 1)
                {
                    candidate = candidate[..^1].TrimEnd() + "…";
                    SizeF candidateSize = MeasureBadgeText(candidate, font);
                    if (candidateSize.Width <= maxTextWidth)
                    {
                        text = candidate;
                        textSize = candidateSize;
                        break;
                    }
                }
            }

            int width = Math.Max(2, (int)Math.Ceiling(textSize.Width) + (int)Math.Ceiling(2f * padX));
            int height = Math.Max(2, (int)Math.Ceiling(textSize.Height) + (int)Math.Ceiling(2f * padY));
            var bmp = new GdiBitmap(width, height, GdiPixelFormat.Format32bppPArgb);
            using (var g = GdiGraphics.FromImage(bmp))
            {
                g.Clear(GdiColor.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                float radius = MathF.Min(width, height) / 2f;
                using (GraphicsPath path = CreateRoundedRectPath(new GdiRectangleF(0f, 0f, width, height), radius))
                {
                    using (var bgBrush = new GdiBrush(GdiColor.FromArgb(0xE6, theme.SurfaceElevated.R, theme.SurfaceElevated.G, theme.SurfaceElevated.B)))
                        g.FillPath(bgBrush, path);
                    System.Windows.Media.Color borderColor = isDark ? theme.OverlayBorder : theme.BorderStrong;
                    using var borderPen = new GdiPen(GdiColor.FromArgb(borderColor.A, borderColor.R, borderColor.G, borderColor.B), 1f);
                    borderPen.Alignment = PenAlignment.Inset;
                    g.DrawPath(borderPen, path);
                }
                GdiColor badgeText = isError
                    ? (isDark ? GdiColor.FromArgb(255, 0xFF, 0x9E, 0x9E) : GdiColor.FromArgb(255, theme.Danger.R, theme.Danger.G, theme.Danger.B))
                    : GdiColor.FromArgb(255, theme.TextPrimary.R, theme.TextPrimary.G, theme.TextPrimary.B);
                using var textBrush = new GdiBrush(badgeText);
                float tx = (width - textSize.Width) / 2f;
                float ty = (height - textSize.Height) / 2f;
                g.DrawString(text, font, textBrush, tx, ty, StringFormat.GenericTypographic);
            }
            byte[] raw = ReadGdiBitmapRaw(bmp, GdiPixelFormat.Format32bppPArgb, forceOpaque: false);
            return (bmp, raw, width, height);
        }
    }

    private static SizeF MeasureBadgeText(string text, GdiFont font)
    {
        using var probe = new GdiBitmap(1, 1, GdiPixelFormat.Format32bppPArgb);
        using var g = GdiGraphics.FromImage(probe);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        return g.MeasureString(text, font, new SizeF(100000f, 100000f), StringFormat.GenericTypographic);
    }

    private static GraphicsPath CreateRoundedRectPath(GdiRectangleF rect, float radius)
    {
        float diameter = MathF.Min(radius * 2f, MathF.Min(rect.Width, rect.Height));
        var path = new GraphicsPath();
        if (diameter <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }
        float r = diameter / 2f;
        path.AddArc(rect.X, rect.Y, diameter, diameter, 180f, 90f);
        path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270f, 90f);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
        path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
        path.CloseFigure();
        _ = r;
        return path;
    }

    // ───────────────────────── GDI+ 同步双缓冲回退（同一套 Mipmap 金字塔） ─────────────────────────

    private bool RenderGdiFallback(int width, int height, double zoom, in PinOverlayState overlay, in PinHoverBarRenderState hoverBar, IntPtr paintDc)
    {
        if (_hwnd == IntPtr.Zero) return false;
        try
        {
            if (_backBuffer is null || _backBuffer.Width != width || _backBuffer.Height != height)
            {
                _backBuffer?.Dispose();
                _backBuffer = new GdiBitmap(width, height, GdiPixelFormat.Format32bppPArgb);
            }

            int mipIndex = Math.Clamp(PinMipmapPolicy.SelectMipIndex(zoom), 0, MipLevelCount - 1);
            bool nearest = PinMipmapPolicy.SelectInterpolationMode(zoom) == PinMipmapPolicy.NearestNeighborMode;
            float s = (float)_uiScale;
            float rightMargin = MathF.Round(8f * s);
            float firstRowY = MathF.Round(8f * s);
            float secondRowY = MathF.Round(38f * s);
            float bottomMargin = MathF.Round(10f * s);

            using (var g = GdiGraphics.FromImage(_backBuffer))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.InterpolationMode = nearest ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBilinear;
                g.SmoothingMode = SmoothingMode.None;
                ThemeTokens gdiTheme = ThemePalette.Get(hoverBar.IsDarkTheme);
                g.Clear(GdiColor.FromArgb(0xFF, gdiTheme.WindowBackdrop.R, gdiTheme.WindowBackdrop.G, gdiTheme.WindowBackdrop.B));
                g.DrawImage(_mips[mipIndex], new GdiRectangle(0, 0, width, height), 0, 0, _mipW[mipIndex], _mipH[mipIndex], GraphicsUnit.Pixel);

                g.CompositingMode = CompositingMode.SourceOver;
                float rimAlpha = ClampAlpha(overlay.RimAlpha);
                if (rimAlpha > 0.001f)
                {
                    using var rimBrush = gdiTheme.IsDark
                        ? new GdiBrush(GdiColor.FromArgb((int)Math.Round(0x3D * rimAlpha), 255, 255, 255))
                        : new GdiBrush(GdiColor.FromArgb((int)Math.Round(0xC0 * rimAlpha), gdiTheme.BorderStrong.R, gdiTheme.BorderStrong.G, gdiTheme.BorderStrong.B));
                    g.FillRectangle(rimBrush, 0f, 0f, width, 1f);
                    g.FillRectangle(rimBrush, 0f, height - 1f, width, 1f);
                    g.FillRectangle(rimBrush, 0f, 0f, 1f, height);
                    g.FillRectangle(rimBrush, width - 1f, 0f, 1f, height);
                }
                float hoverAlpha = ClampAlpha(overlay.HoverAlpha);
                if (hoverAlpha > 0.003f)
                {
                    const float t = 1.5f;
                    using var hoverBrush = new GdiBrush(GdiColor.FromArgb((int)Math.Round(255f * hoverAlpha), gdiTheme.Accent.R, gdiTheme.Accent.G, gdiTheme.Accent.B));
                    g.FillRectangle(hoverBrush, 0f, 0f, width, t);
                    g.FillRectangle(hoverBrush, 0f, height - t, width, t);
                    g.FillRectangle(hoverBrush, 0f, 0f, t, height);
                    g.FillRectangle(hoverBrush, width - t, 0f, t, height);
                }

                DrawHoverToolbarGdi(g, width, height, hoverBar);

                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                DrawBadgeGdi(g, _zoomBadge, overlay.ZoomBadgeText, false, ClampAlpha(overlay.ZoomBadgeAlpha), width - rightMargin - _zoomBadge.Width, firstRowY, hoverBar.IsDarkTheme);
                DrawBadgeGdi(g, _opacityBadge, overlay.OpacityBadgeText, false, ClampAlpha(overlay.OpacityBadgeAlpha), width - rightMargin - _opacityBadge.Width, secondRowY, hoverBar.IsDarkTheme);
                DrawBadgeGdi(g, _statusBadge, overlay.StatusBadgeText, overlay.StatusIsError, ClampAlpha(overlay.StatusBadgeAlpha), MathF.Round((width - _statusBadge.Width) / 2f), height - bottomMargin - _statusBadge.Height, hoverBar.IsDarkTheme);
            }

            IntPtr dc = paintDc != IntPtr.Zero ? paintDc : GetDC(_hwnd);
            if (dc == IntPtr.Zero) return false;
            try
            {
                using var screen = GdiGraphics.FromHdc(dc);
                screen.CompositingMode = CompositingMode.SourceCopy;
                screen.InterpolationMode = InterpolationMode.NearestNeighbor;
                screen.PixelOffsetMode = PixelOffsetMode.Half;
                screen.DrawImageUnscaled(_backBuffer, 0, 0);
            }
            finally
            {
                if (paintDc == IntPtr.Zero) ReleaseDC(_hwnd, dc);
            }
            return true;
        }
        catch (Exception ex)
        {
            _lastError = "GDI+ 回退渲染失败: " + ex.Message;
            return false;
        }
    }

    private void DrawBadgeGdi(GdiGraphics g, BadgeSlot slot, string text, bool isError, float alpha, float x, float y, bool isDark)
    {
        if (alpha <= (float)BadgeAlphaEpsilon) return;
        if (!EnsureBadge(slot, text, isError, isDark) || slot.Managed is null) return;
        using var attrs = new ImageAttributes();
        var matrix = new ColorMatrix { Matrix33 = Math.Clamp(alpha, 0f, 1f) };
        attrs.SetColorMatrix(matrix);
        g.DrawImage(slot.Managed, new GdiRectangle((int)MathF.Round(x), (int)MathF.Round(y), slot.Width, slot.Height), 0, 0, slot.Width, slot.Height, GraphicsUnit.Pixel, attrs);
    }

    // ───────────────────────── 释放 ─────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseTargetResources();
        ReleaseTracked(ref _factory);
        _isDirect2DActive = false;
        foreach (BadgeSlot slot in new[] { _zoomBadge, _opacityBadge, _statusBadge })
        {
            slot.Managed?.Dispose();
            slot.Managed = null;
            slot.Raw = null;
            slot.Key = string.Empty;
        }
        for (int i = 0; i < _mips.Length; i++)
        {
            _mips[i]?.Dispose();
        }
        _backBuffer?.Dispose();
        _backBuffer = null;
    }

    // ───────────────────────── 依赖的 Win32 / COM 结构与导入 ─────────────────────────

    private sealed class BadgeSlot
    {
        public string Key = string.Empty;
        public IntPtr GpuBitmap;
        public GdiBitmap? Managed;
        public byte[]? Raw;
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1RoundedRect
    {
        public D2D1RectF rect;
        public float radiusX;
        public float radiusY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1StrokeStyleProperties
    {
        public int startCap;
        public int endCap;
        public int dashCap;
        public int lineJoin;
        public float miterLimit;
        public int dashStyle;
        public float dashOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1PixelFormat
    {
        public int format;
        public int alphaMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1RenderTargetProperties
    {
        public int type;
        public D2D1PixelFormat pixelFormat;
        public float dpiX;
        public float dpiY;
        public int usage;
        public int minLevel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1SizeU
    {
        public uint width;
        public uint height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1HwndRenderTargetProperties
    {
        public IntPtr hwnd;
        public D2D1SizeU pixelSize;
        public int presentOptions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1BitmapProperties
    {
        public D2D1PixelFormat pixelFormat;
        public float dpiX;
        public float dpiY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1ColorF
    {
        public float r;
        public float g;
        public float b;
        public float a;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1RectF
    {
        public float left;
        public float top;
        public float right;
        public float bottom;
    }

    [DllImport("d2d1.dll", ExactSpelling = true)]
    private static extern int D2D1CreateFactory(int factoryType, ref Guid riid, IntPtr pFactoryOptions, out IntPtr ppIFactory);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
}
