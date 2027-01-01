using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ZZsnap.Models;

namespace ZZsnap.Services;

public interface IOcrService
{
    IReadOnlyList<OcrLanguageOption> GetAvailableLanguages();
    Task<OcrRecognitionResult> RecognizeAsync(BitmapSource image, string? preferredLanguageTag = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// 基于 Windows 原生 WinRT COM ABI（combase.dll）的离线 OCR 服务。
/// 不依赖任何外部 NuGet 包；所有 IID 与 vtable 槽位均依据 Windows SDK 10.0.26100.0 头文件核对。
/// </summary>
public sealed class WindowsOcrService : IOcrService
{
    private const string OcrEngineClassName = "Windows.Media.Ocr.OcrEngine";
    private const string SoftwareBitmapClassName = "Windows.Graphics.Imaging.SoftwareBitmap";
    private const string LanguageClassName = "Windows.Globalization.Language";

    private const int RoInitMultithreaded = 1;
    private const int RpcEChangedMode = unchecked((int)0x80010106);
    private const int DefaultMaxImageDimension = 2600;
    private const int OcrTimeoutMilliseconds = 30000;
    private const long LanguageCacheTtlMilliseconds = 60000;

    // Windows.Graphics.Imaging 枚举值（windows.graphics.imaging.h）。
    private const int BitmapPixelFormatBgra8 = 87;
    private const int BitmapAlphaModePremultiplied = 0;
    private const int BitmapBufferAccessModeWrite = 2;

    // Windows.Foundation.AsyncStatus（asyncinfo.h）。
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;
    private const int AsyncStatusCanceled = 2;
    private const int AsyncStatusError = 3;

    // IUnknown / IInspectable 公共槽位。
    private const int SlotQueryInterface = 0;
    private const int SlotAddRef = 1;
    private const int SlotRelease = 2;

    // 以下槽位均从 IInspectable 之后（槽位 6）开始计数。
    private const int SlotClosableClose = 6;
    private const int SlotStaticsMaxImageDimension = 6;
    private const int SlotStaticsAvailableRecognizerLanguages = 7;
    private const int SlotStaticsTryCreateFromLanguage = 9;
    private const int SlotStaticsTryCreateFromUserProfileLanguages = 10;
    private const int SlotOcrEngineRecognizeAsync = 6;
    private const int SlotOcrEngineRecognizerLanguage = 7;
    private const int SlotOcrResultLines = 6;
    private const int SlotOcrResultTextAngle = 7;
    private const int SlotOcrLineWords = 6;
    private const int SlotOcrWordBoundingRect = 6;
    private const int SlotOcrWordText = 7;
    private const int SlotVectorViewGetAt = 6;
    private const int SlotVectorViewSize = 7;
    private const int SlotAsyncOperationPutCompleted = 6;
    private const int SlotAsyncOperationGetResults = 8;
    private const int SlotAsyncInfoStatus = 7;
    private const int SlotAsyncInfoErrorCode = 8;
    private const int SlotAsyncInfoCancel = 9;
    private const int SlotAsyncInfoClose = 10;
    private const int SlotSoftwareBitmapFactoryCreateWithAlpha = 7;
    private const int SlotSoftwareBitmapLockBuffer = 15;
    private const int SlotBitmapBufferGetPlaneCount = 6;
    private const int SlotBitmapBufferGetPlaneDescription = 7;
    private const int SlotLanguageFactoryCreateLanguage = 6;
    private const int SlotLanguageTag = 6;
    private const int SlotLanguageDisplayName = 7;
    private const int SlotMemoryBufferCreateReference = 6;
    private const int SlotMemoryBufferByteAccessGetBuffer = 3;
    private const int SlotReferenceGetValue = 6;

    private static readonly Guid IidClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid IidMemoryBuffer = new("fbc4dd2a-245b-11e4-af98-689423260cf8");
    private static readonly Guid IidMemoryBufferReference = new("fbc4dd29-245b-11e4-af98-689423260cf8");
    private static readonly Guid IidMemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-c000-000000000046");
    private static readonly Guid IidOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static readonly Guid IidSoftwareBitmapFactory = new("c99feb69-2d62-4d47-a6b3-4fdb6a07fdf8");
    private static readonly Guid IidLanguageFactory = new("9b0252ac-0c27-44f8-b792-9793fb66c63e");
    // Windows.Foundation.IAsyncOperationCompletedHandler<Windows.Media.Ocr.OcrResult>
    // 参数化接口 IID 按 WinRT pinterface 规则由 cppwinrt guid_of 核对。
    private static readonly Guid IidAsyncOperationCompletedHandlerOcrResult = new("989c1371-444a-5e7e-b197-9eaaf9d2829a");
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IidIAgileObject = new("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90");

    private static int _liveComRefCount;
    private static readonly Lazy<int> s_maxImageDimension = new(ReadMaxImageDimensionCore);
    private static readonly object s_languageCacheGate = new();
    private static IReadOnlyList<OcrLanguageOption>? s_languageCache;
    private static long s_languageCacheExpiresAt;
    private static readonly Vector256<byte> s_bgraAlphaMask256 = Vector256.Create(
        (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255,
        0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
    private static readonly Vector256<byte> s_bgraAlphaShuffle256 = Vector256.Create(
        (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15,
        3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
    private static readonly Vector128<byte> s_bgraAlphaMask128 = Vector128.Create(
        (byte)0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 255);
    private static readonly Vector128<byte> s_bgraAlphaShuffle128 = Vector128.Create(
        (byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);

    /// <summary>当前仍存活的 WinRT/COM 接口指针数量；单次枚举或识别完成后必须归零。</summary>
    internal static int LiveComRefCount => Volatile.Read(ref _liveComRefCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapPlaneDescription
    {
        public int StartIndex;
        public int Width;
        public int Height;
        public int Stride;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectF
    {
        public float X;
        public float Y;
        public float Width;
        public float Height;
    }

    private readonly record struct RecognizedLanguage(string Tag, string DisplayName, IntPtr Pointer);

    public IReadOnlyList<OcrLanguageOption> GetAvailableLanguages()
    {
        try
        {
            lock (s_languageCacheGate)
            {
                long now = Environment.TickCount64;
                if (s_languageCache is not null && now < s_languageCacheExpiresAt)
                    return s_languageCache;

                IReadOnlyList<OcrLanguageOption> options = EnumerateAvailableLanguagesCore();
                if (options.Count == 0) return Array.Empty<OcrLanguageOption>();
                s_languageCache = options;
                s_languageCacheExpiresAt = now + LanguageCacheTtlMilliseconds;
                return options;
            }
        }
        catch
        {
            return Array.Empty<OcrLanguageOption>();
        }
    }

    private static IReadOnlyList<OcrLanguageOption> EnumerateAvailableLanguagesCore()
    {
        using var apartment = EnterApartment();
        using var bag = new ComBag();
        IntPtr statics = GetActivationFactory(OcrEngineClassName, IidOcrEngineStatics, bag);
        var languages = EnumerateRecognizerLanguages(statics, bag);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options = new List<OcrLanguageOption>(languages.Count);
        foreach (RecognizedLanguage language in languages)
        {
            if (string.IsNullOrWhiteSpace(language.Tag)) continue;
            if (!seen.Add(language.Tag)) continue;
            options.Add(new OcrLanguageOption(language.Tag, language.DisplayName));
        }
        return options.OrderBy(o => LanguagePriority(o.LanguageTag)).ToArray();
    }

    public async Task<OcrRecognitionResult> RecognizeAsync(BitmapSource image, string? preferredLanguageTag = null, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        if (image is null)
        {
            return CreateFailure("待识别图像为空，无法执行 OCR。", stopwatch);
        }

        int sourceWidth;
        int sourceHeight;
        try
        {
            sourceWidth = image.PixelWidth;
            sourceHeight = image.PixelHeight;
        }
        catch (Exception ex)
        {
            return CreateFailure($"无法读取图像尺寸：{ex.Message}", stopwatch);
        }

        if (sourceWidth <= 0 || sourceHeight <= 0)
        {
            return CreateFailure("待识别图像尺寸无效（宽高必须大于 0）。", stopwatch);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return CreateFailure("OCR 识别已取消。", stopwatch);
        }

        if (image.IsFrozen)
        {
            try
            {
                return await Task.Run(() => RecognizeFrozenImage(
                    image,
                    sourceWidth,
                    sourceHeight,
                    preferredLanguageTag,
                    cancellationToken,
                    stopwatch)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return CreateFailure("OCR 识别已取消。", stopwatch);
            }
            catch (Exception ex)
            {
                return CreateFailure($"OCR 识别失败：{ex.Message}", stopwatch);
            }
        }

        byte[] pixels;
        int ocrWidth;
        int ocrHeight;
        try
        {
            int maxImageDimension = ReadMaxImageDimension();
            (pixels, ocrWidth, ocrHeight) = PreparePixels(image, sourceWidth, sourceHeight, maxImageDimension);
        }
        catch (Exception ex)
        {
            return CreateFailure($"图像预处理失败：{ex.Message}", stopwatch);
        }

        try
        {
            return await Task.Run(() => RecognizeCore(
                null,
                pixels,
                sourceWidth,
                sourceHeight,
                ocrWidth,
                ocrHeight,
                preferredLanguageTag,
                cancellationToken,
                stopwatch)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CreateFailure("OCR 识别已取消。", stopwatch);
        }
        catch (Exception ex)
        {
            return CreateFailure($"OCR 识别失败：{ex.Message}", stopwatch);
        }
    }

    private static OcrRecognitionResult RecognizeFrozenImage(
        BitmapSource image,
        int sourceWidth,
        int sourceHeight,
        string? preferredLanguageTag,
        CancellationToken cancellationToken,
        Stopwatch stopwatch)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return CreateFailure("OCR 识别已取消。", stopwatch);
        }

        BitmapSource prepared;
        int ocrWidth;
        int ocrHeight;
        try
        {
            int maxImageDimension = ReadMaxImageDimension();
            prepared = PrepareBitmapSourceForDirectWrite(
                image,
                sourceWidth,
                sourceHeight,
                maxImageDimension,
                out ocrWidth,
                out ocrHeight);
        }
        catch (OperationCanceledException)
        {
            return CreateFailure("OCR 识别已取消。", stopwatch);
        }
        catch (Exception ex)
        {
            return CreateFailure($"图像预处理失败：{ex.Message}", stopwatch);
        }

        return RecognizeCore(
            prepared,
            null,
            sourceWidth,
            sourceHeight,
            ocrWidth,
            ocrHeight,
            preferredLanguageTag,
            cancellationToken,
            stopwatch);
    }

    private static BitmapSource PrepareBitmapSourceForDirectWrite(
        BitmapSource image,
        int sourceWidth,
        int sourceHeight,
        int maxImageDimension,
        out int ocrWidth,
        out int ocrHeight)
    {
        BitmapSource source = image;
        bool isStandardFormat = image.Format == PixelFormats.Pbgra32
            || image.Format == PixelFormats.Bgra32
            || image.Format == PixelFormats.Bgr32;
        bool needsScale = sourceWidth > maxImageDimension || sourceHeight > maxImageDimension;

        // Bgra32 缩放前先转 Pbgra32，保持与旧预处理路径一致的预乘插值语义。
        if (!isStandardFormat || (needsScale && image.Format == PixelFormats.Bgra32))
        {
            var converted = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0.0);
            if (converted.CanFreeze) converted.Freeze();
            source = converted;
        }

        if (needsScale)
        {
            double scale = maxImageDimension / (double)Math.Max(sourceWidth, sourceHeight);
            if (!(scale > 0.0 && scale < 1.0)) scale = 1.0;
            var transformed = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            if (transformed.CanFreeze) transformed.Freeze();
            source = transformed;
        }

        ocrWidth = source.PixelWidth;
        ocrHeight = source.PixelHeight;
        if (ocrWidth <= 0 || ocrHeight <= 0) throw new InvalidOperationException("缩放后的图像尺寸无效。");
        return source;
    }

    private static OcrRecognitionResult CreateFailure(string message, Stopwatch stopwatch)
    {
        return new OcrRecognitionResult(
            false,
            string.Empty,
            Array.Empty<OcrLineInfo>(),
            string.Empty,
            string.Empty,
            null,
            stopwatch.Elapsed,
            message);
    }

    private static unsafe int ReadMaxImageDimension()
    {
        return s_maxImageDimension.Value;
    }

    private static unsafe int ReadMaxImageDimensionCore()
    {
        try
        {
            using var apartment = EnterApartment();
            using var bag = new ComBag();
            IntPtr statics = GetActivationFactory(OcrEngineClassName, IidOcrEngineStatics, bag);
            uint value = 0;
            var getMaxImageDimension = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Vtbl(statics)[SlotStaticsMaxImageDimension];
            int hr = getMaxImageDimension(statics, &value);
            if (hr >= 0 && value > 0 && value <= int.MaxValue) return (int)value;
        }
        catch
        {
            // 查询失败时退回 Windows OCR 的默认上限。
        }
        return DefaultMaxImageDimension;
    }

    private static (byte[] Pixels, int Width, int Height) PreparePixels(BitmapSource image, int sourceWidth, int sourceHeight, int maxImageDimension)
    {
        BitmapSource source = image;
        if (image.Format != PixelFormats.Pbgra32)
        {
            var converted = new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0.0);
            if (converted.CanFreeze) converted.Freeze();
            source = converted;
        }

        BitmapSource ocrBitmap = source;
        if (sourceWidth > maxImageDimension || sourceHeight > maxImageDimension)
        {
            double scale = maxImageDimension / (double)Math.Max(sourceWidth, sourceHeight);
            if (!(scale > 0.0 && scale < 1.0)) scale = 1.0;
            var transformed = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            if (transformed.CanFreeze) transformed.Freeze();
            ocrBitmap = transformed;
        }

        int ocrWidth = ocrBitmap.PixelWidth;
        int ocrHeight = ocrBitmap.PixelHeight;
        if (ocrWidth <= 0 || ocrHeight <= 0) throw new InvalidOperationException("缩放后的图像尺寸无效。");

        long strideLong = (long)ocrWidth * 4;
        long totalLong = strideLong * ocrHeight;
        if (totalLong > int.MaxValue) throw new InvalidOperationException("图像过大，无法分配 OCR 像素缓冲区。");

        int stride = (int)strideLong;
        var pixels = new byte[(int)totalLong];
        ocrBitmap.CopyPixels(pixels, stride, 0);
        FlattenPremultipliedBgraOnWhite(pixels);
        return (pixels, ocrWidth, ocrHeight);
    }

    /// <summary>供单元测试注入自定义图像后验证 OCR 像素预处理（Pbgra32 展平白底 + 尺寸缩放）。</summary>
    internal static (byte[] Pixels, int Width, int Height) PreparePixelsForOcr(
        BitmapSource image,
        int maxImageDimension = DefaultMaxImageDimension)
    {
        ArgumentNullException.ThrowIfNull(image);
        return PreparePixels(image, image.PixelWidth, image.PixelHeight, maxImageDimension);
    }

    /// <summary>
    /// 将 Pbgra32 预乘像素（B,G,R,A 四字节序）就地展平到纯白底并将 Alpha 置为 255：
    /// 预乘数据满足 premult = src * a / 255，白色合成结果 = premult + (255 - a)。
    /// 全透明 (0,0,0,0) → (255,255,255,255)；不透明像素原样保留；半透明抗锯齿边缘平滑过渡。
    /// </summary>
    internal static void FlattenPremultipliedBgraOnWhite(byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        int pixelCount = pixels.Length / 4;
        if (pixelCount == 0) return;
        unsafe
        {
            fixed (byte* basePtr = pixels)
            {
                FlattenPremultipliedBgraOnWhite(basePtr, pixelCount, 1, pixelCount * 4);
            }
        }
    }

    internal static unsafe void FlattenPremultipliedBgraOnWhite(byte* basePtr, int width, int height, int stride)
    {
        if (basePtr == null) throw new ArgumentNullException(nameof(basePtr));
        int rowBytes = ValidatePixelBuffer(width, height, stride);
        if (rowBytes == 0) return;

        if (Avx2.IsSupported)
        {
            Vector256<byte> allOnes = Vector256.Create((byte)255);
            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + (long)y * stride;
                int i = 0;
                for (; i <= rowBytes - 32; i += 32)
                {
                    Vector256<byte> pixels = Vector256.Load(row + i);
                    // Alpha 掩码保留 8 个像素的 A 通道：相等位全为 1 表示 8 个像素全部不透明，无需写回。
                    Vector256<byte> masked = Avx2.And(pixels, s_bgraAlphaMask256);
                    if (Vector256.Equals(masked, s_bgraAlphaMask256).ExtractMostSignificantBits() == uint.MaxValue)
                        continue;

                    Vector256<byte> alpha = Avx2.Shuffle(pixels, s_bgraAlphaShuffle256);
                    Vector256<byte> inverseAlpha = Avx2.Subtract(allOnes, alpha);
                    Vector256.Store(Avx2.AddSaturate(pixels, inverseAlpha), row + i);
                }
                FlattenPremultipliedBgraTail(row, i, rowBytes);
            }
            return;
        }

        if (Ssse3.IsSupported)
        {
            Vector128<byte> allOnes = Vector128.Create((byte)255);
            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + (long)y * stride;
                int i = 0;
                for (; i <= rowBytes - 16; i += 16)
                {
                    Vector128<byte> pixels = Vector128.Load(row + i);
                    Vector128<byte> masked = Sse2.And(pixels, s_bgraAlphaMask128);
                    if (Vector128.Equals(masked, s_bgraAlphaMask128).ExtractMostSignificantBits() == 0xFFFFu)
                        continue;

                    Vector128<byte> alpha = Ssse3.Shuffle(pixels, s_bgraAlphaShuffle128);
                    Vector128<byte> inverseAlpha = Sse2.Subtract(allOnes, alpha);
                    Vector128.Store(Sse2.AddSaturate(pixels, inverseAlpha), row + i);
                }
                FlattenPremultipliedBgraTail(row, i, rowBytes);
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            FlattenPremultipliedBgraTail(basePtr + (long)y * stride, 0, rowBytes);
        }
    }

    private static unsafe void FlattenPremultipliedBgraTail(byte* row, int start, int rowBytes)
    {
        for (int i = start; i <= rowBytes - 4; i += 4)
        {
            int alpha = row[i + 3];
            if (alpha == 255) continue;
            int inverseAlpha = 255 - alpha;
            int blue = row[i] + inverseAlpha;
            int green = row[i + 1] + inverseAlpha;
            int red = row[i + 2] + inverseAlpha;
            row[i] = (byte)(blue > 255 ? 255 : blue);
            row[i + 1] = (byte)(green > 255 ? 255 : green);
            row[i + 2] = (byte)(red > 255 ? 255 : red);
            row[i + 3] = 255;
        }
    }

    internal static void MakeOpaqueAlpha(byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        int pixelCount = pixels.Length / 4;
        if (pixelCount == 0) return;
        unsafe
        {
            fixed (byte* basePtr = pixels)
            {
                MakeOpaqueAlpha(basePtr, pixelCount, 1, pixelCount * 4);
            }
        }
    }

    internal static unsafe void MakeOpaqueAlpha(byte* basePtr, int width, int height, int stride)
    {
        if (basePtr == null) throw new ArgumentNullException(nameof(basePtr));
        int rowBytes = ValidatePixelBuffer(width, height, stride);
        if (rowBytes == 0) return;

        if (Avx2.IsSupported)
        {
            Vector256<byte> alphaMask = s_bgraAlphaMask256;
            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + (long)y * stride;
                int i = 0;
                for (; i <= rowBytes - 32; i += 32)
                {
                    Vector256<byte> pixels = Vector256.Load(row + i);
                    Vector256.Store(Avx2.Or(pixels, alphaMask), row + i);
                }
                for (; i <= rowBytes - 4; i += 4) row[i + 3] = 255;
            }
            return;
        }

        if (Sse2.IsSupported)
        {
            Vector128<byte> alphaMask = s_bgraAlphaMask128;
            for (int y = 0; y < height; y++)
            {
                byte* row = basePtr + (long)y * stride;
                int i = 0;
                for (; i <= rowBytes - 16; i += 16)
                {
                    Vector128<byte> pixels = Vector128.Load(row + i);
                    Vector128.Store(Sse2.Or(pixels, alphaMask), row + i);
                }
                for (; i <= rowBytes - 4; i += 4) row[i + 3] = 255;
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            byte* row = basePtr + (long)y * stride;
            for (int i = 0; i <= rowBytes - 4; i += 4) row[i + 3] = 255;
        }
    }

    private static unsafe void FlattenStraightBgraOnWhite(byte* basePtr, int width, int height, int stride)
    {
        int rowBytes = ValidatePixelBuffer(width, height, stride);
        if (rowBytes == 0) return;
        for (int y = 0; y < height; y++)
        {
            byte* row = basePtr + (long)y * stride;
            for (int i = 0; i <= rowBytes - 4; i += 4)
            {
                int alpha = row[i + 3];
                if (alpha == 255) continue;
                if (alpha == 0)
                {
                    row[i] = 255;
                    row[i + 1] = 255;
                    row[i + 2] = 255;
                    row[i + 3] = 255;
                    continue;
                }
                int inverseAlpha = 255 - alpha;
                row[i] = (byte)((row[i] * alpha + 255 * inverseAlpha + 127) / 255);
                row[i + 1] = (byte)((row[i + 1] * alpha + 255 * inverseAlpha + 127) / 255);
                row[i + 2] = (byte)((row[i + 2] * alpha + 255 * inverseAlpha + 127) / 255);
                row[i + 3] = 255;
            }
        }
    }

    private static int ValidatePixelBuffer(int width, int height, int stride)
    {
        if (width <= 0 || height <= 0) return 0;
        long rowBytesLong = (long)width * 4;
        if (rowBytesLong > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(width));
        int rowBytes = (int)rowBytesLong;
        if (stride < rowBytes) throw new ArgumentOutOfRangeException(nameof(stride));
        return rowBytes;
    }

    private static unsafe OcrRecognitionResult RecognizeCore(
        BitmapSource? directSource,
        byte[]? pixels,
        int sourceWidth,
        int sourceHeight,
        int ocrWidth,
        int ocrHeight,
        string? preferredLanguageTag,
        CancellationToken cancellationToken,
        Stopwatch stopwatch)
    {
        try
        {
            using var apartment = EnterApartment();
            using var bag = new ComBag();

            IntPtr statics = GetActivationFactory(OcrEngineClassName, IidOcrEngineStatics, bag);
            string requestedTag = preferredLanguageTag?.Trim() ?? string.Empty;
            bool autoLanguage = requestedTag.Length == 0 || requestedTag.Equals("auto", StringComparison.OrdinalIgnoreCase);

            IntPtr engine = IntPtr.Zero;
            if (!autoLanguage) engine = TryCreateEngineForLanguageTag(statics, requestedTag, bag);
            if (engine == IntPtr.Zero) engine = TryCreateAutoEngine(statics, bag);
            if (engine == IntPtr.Zero)
            {
                return CreateFailure("系统未安装可用的 Windows OCR 语言包，请在 Windows 设置 → 时间和语言中添加语言包。", stopwatch);
            }

            (string languageTag, string languageDisplayName) = ReadEngineLanguage(engine, bag);
            if (languageTag.Length == 0 && !autoLanguage) languageTag = requestedTag;

            IntPtr bitmap = directSource is not null
                ? CreateSoftwareBitmapFromSource(ocrWidth, ocrHeight, directSource, bag)
                : CreateSoftwareBitmapWithPixels(ocrWidth, ocrHeight, pixels!, bag);

            IntPtr asyncOperationRaw = IntPtr.Zero;
            var recognizeAsync = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Vtbl(engine)[SlotOcrEngineRecognizeAsync];
            ThrowIfFailed(recognizeAsync(engine, bitmap, &asyncOperationRaw), "启动 OCR 识别");
            if (asyncOperationRaw == IntPtr.Zero) throw new COMException("启动 OCR 识别失败：返回空异步操作。");
            IntPtr asyncOperation = bag.Own(asyncOperationRaw);
            IntPtr asyncInfo = QueryInterfaceRequired(asyncOperation, IidAsyncInfo, bag, "获取 IAsyncInfo");

            IntPtr ocrResult = IntPtr.Zero;
            try
            {
                ocrResult = WaitForOcrResult(asyncOperation, asyncInfo, cancellationToken, bag);
            }
            finally
            {
                CloseAsyncInfo(asyncInfo);
                bag.Release(asyncInfo);
            }

            bag.Release(asyncOperation);
            bag.CloseAndRelease(bitmap);

            (string text, List<OcrLineInfo> lines, double? textAngle) = ExtractResult(
                ocrResult,
                sourceWidth,
                sourceHeight,
                ocrWidth,
                ocrHeight,
                bag);
            return new OcrRecognitionResult(
                true,
                text,
                lines,
                languageTag,
                languageDisplayName,
                textAngle,
                stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            return CreateFailure("OCR 识别已取消。", stopwatch);
        }
        catch (TimeoutException ex)
        {
            return CreateFailure(ex.Message, stopwatch);
        }
        catch (Exception ex)
        {
            return CreateFailure($"OCR 识别失败：{ex.Message}", stopwatch);
        }
    }

    private static unsafe IntPtr CreateSoftwareBitmapWithPixels(int width, int height, byte[] pixels, ComBag bag)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        IntPtr bitmap = CreateSoftwareBitmapAndLock(
            width,
            height,
            bag,
            out IntPtr bitmapBuffer,
            out IntPtr reference,
            out IntPtr byteAccess,
            out byte* destination,
            out uint capacity,
            out BitmapPlaneDescription plane);

        try
        {
            int sourceStride = checked(width * 4);
            int copyStride = Math.Min(sourceStride, plane.Stride);
            if (plane.StartIndex < 0 || copyStride <= 0 || plane.Stride < copyStride)
            {
                throw new InvalidOperationException("SoftwareBitmap 平面布局无效。");
            }

            long requiredBytes = (long)plane.StartIndex + (long)(height - 1) * plane.Stride + copyStride;
            if (requiredBytes > capacity) throw new InvalidOperationException("SoftwareBitmap 像素缓冲区容量不足。");
            if ((long)height * sourceStride > pixels.Length) throw new InvalidOperationException("输入像素缓冲区长度不足。");

            fixed (byte* sourceBase = pixels)
            {
                byte* destinationBase = destination + plane.StartIndex;
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(
                        sourceBase + (long)y * sourceStride,
                        destinationBase + (long)y * plane.Stride,
                        plane.Stride,
                        copyStride);
                }
            }
        }
        finally
        {
            // 先释放字节访问接口并关闭引用，再关闭 BitmapBuffer，确保像素解锁刷回 SoftwareBitmap。
            bag.Release(byteAccess);
            bag.CloseAndRelease(reference);
            bag.CloseAndRelease(bitmapBuffer);
        }

        return bitmap;
    }

    private static unsafe IntPtr CreateSoftwareBitmapFromSource(int width, int height, BitmapSource source, ComBag bag)
    {
        IntPtr bitmap = CreateSoftwareBitmapAndLock(
            width,
            height,
            bag,
            out IntPtr bitmapBuffer,
            out IntPtr reference,
            out IntPtr byteAccess,
            out byte* destination,
            out uint capacity,
            out BitmapPlaneDescription plane);

        try
        {
            int sourceStride = checked(width * 4);
            if (plane.StartIndex < 0 || plane.Stride < sourceStride || plane.Stride <= 0)
            {
                throw new InvalidOperationException("SoftwareBitmap 平面布局无效。");
            }

            long requiredBytes = (long)plane.StartIndex + (long)height * plane.Stride;
            if (requiredBytes > capacity) throw new InvalidOperationException("SoftwareBitmap 像素缓冲区容量不足。");

            uint writableBytes = capacity - (uint)plane.StartIndex;
            int copyBufferSize = (int)Math.Min(writableBytes, int.MaxValue);
            byte* destinationBase = destination + plane.StartIndex;

            // 冻结后的 BitmapSource 可安全地在后台线程把像素直写进 SoftwareBitmap 已锁定缓冲区。
            source.CopyPixels(Int32Rect.Empty, (IntPtr)destinationBase, copyBufferSize, plane.Stride);

            PixelFormat format = source.Format;
            if (format == PixelFormats.Pbgra32)
            {
                FlattenPremultipliedBgraOnWhite(destinationBase, width, height, plane.Stride);
            }
            else if (format == PixelFormats.Bgr32)
            {
                MakeOpaqueAlpha(destinationBase, width, height, plane.Stride);
            }
            else if (format == PixelFormats.Bgra32)
            {
                FlattenStraightBgraOnWhite(destinationBase, width, height, plane.Stride);
            }
            else
            {
                throw new InvalidOperationException($"不支持的 OCR 像素格式：{format}。");
            }
        }
        finally
        {
            bag.Release(byteAccess);
            bag.CloseAndRelease(reference);
            bag.CloseAndRelease(bitmapBuffer);
        }

        return bitmap;
    }

    private static unsafe IntPtr CreateSoftwareBitmapAndLock(
        int width,
        int height,
        ComBag bag,
        out IntPtr bitmapBuffer,
        out IntPtr reference,
        out IntPtr byteAccess,
        out byte* destination,
        out uint capacity,
        out BitmapPlaneDescription plane)
    {
        bitmapBuffer = IntPtr.Zero;
        reference = IntPtr.Zero;
        byteAccess = IntPtr.Zero;
        destination = null;
        capacity = 0;
        plane = default;

        IntPtr factory = GetActivationFactory(SoftwareBitmapClassName, IidSoftwareBitmapFactory, bag);
        IntPtr bitmapRaw = IntPtr.Zero;
        var createWithAlpha = (delegate* unmanaged[Stdcall]<IntPtr, int, int, int, int, IntPtr*, int>)Vtbl(factory)[SlotSoftwareBitmapFactoryCreateWithAlpha];
        ThrowIfFailed(createWithAlpha(factory, BitmapPixelFormatBgra8, width, height, BitmapAlphaModePremultiplied, &bitmapRaw), "创建 SoftwareBitmap");
        if (bitmapRaw == IntPtr.Zero) throw new COMException("创建 SoftwareBitmap 失败：返回空指针。");
        IntPtr bitmap = bag.Own(bitmapRaw);

        IntPtr bitmapBufferRaw = IntPtr.Zero;
        var lockBuffer = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)Vtbl(bitmap)[SlotSoftwareBitmapLockBuffer];
        ThrowIfFailed(lockBuffer(bitmap, BitmapBufferAccessModeWrite, &bitmapBufferRaw), "锁定 SoftwareBitmap 像素缓冲区");
        if (bitmapBufferRaw == IntPtr.Zero) throw new COMException("锁定 SoftwareBitmap 像素缓冲区失败：返回空指针。");
        bitmapBuffer = bag.Own(bitmapBufferRaw);

        IntPtr memoryBuffer = QueryInterfaceRequired(bitmapBuffer, IidMemoryBuffer, bag, "获取 IMemoryBuffer");
        try
        {
            IntPtr referenceRaw = IntPtr.Zero;
            var createReference = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(memoryBuffer)[SlotMemoryBufferCreateReference];
            ThrowIfFailed(createReference(memoryBuffer, &referenceRaw), "创建 IMemoryBufferReference");
            if (referenceRaw == IntPtr.Zero) throw new COMException("创建 IMemoryBufferReference 失败：返回空指针。");
            IntPtr referenceHandle = bag.Own(referenceRaw);
            reference = referenceHandle;
            IntPtr byteAccessHandle = QueryInterfaceRequired(referenceHandle, IidMemoryBufferByteAccess, bag, "获取 IMemoryBufferByteAccess");
            byteAccess = byteAccessHandle;

            byte* destinationPtr = null;
            uint capacityValue = 0;
            var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, byte**, uint*, int>)Vtbl(byteAccessHandle)[SlotMemoryBufferByteAccessGetBuffer];
            ThrowIfFailed(getBuffer(byteAccessHandle, &destinationPtr, &capacityValue), "获取像素缓冲区指针");
            if (destinationPtr == null) throw new InvalidOperationException("像素缓冲区指针为空。");

            int planeCount = 0;
            var getPlaneCount = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Vtbl(bitmapBuffer)[SlotBitmapBufferGetPlaneCount];
            ThrowIfFailed(getPlaneCount(bitmapBuffer, &planeCount), "读取位图平面数量");
            if (planeCount < 1) throw new InvalidOperationException("SoftwareBitmap 没有可写入的像素平面。");

            BitmapPlaneDescription planeDescription = default;
            var getPlaneDescription = (delegate* unmanaged[Stdcall]<IntPtr, int, BitmapPlaneDescription*, int>)Vtbl(bitmapBuffer)[SlotBitmapBufferGetPlaneDescription];
            ThrowIfFailed(getPlaneDescription(bitmapBuffer, 0, &planeDescription), "读取位图平面描述");
            if (planeDescription.Width < width || planeDescription.Height < height) throw new InvalidOperationException("SoftwareBitmap 平面尺寸小于请求尺寸。");

            destination = destinationPtr;
            capacity = capacityValue;
            plane = planeDescription;
        }
        finally
        {
            bag.Release(memoryBuffer);
        }

        return bitmap;
    }

    private sealed class OcrCancelContext
    {
        private readonly IntPtr _asyncInfo;
        private readonly IntPtr _cancelAddress;
        private readonly ManualResetEventSlim _completed;
        private int _canceled;

        public OcrCancelContext(IntPtr asyncInfo, IntPtr cancelAddress, ManualResetEventSlim completed)
        {
            _asyncInfo = asyncInfo;
            _cancelAddress = cancelAddress;
            _completed = completed;
        }

        public bool IsCanceled => Volatile.Read(ref _canceled) != 0;

        public unsafe void CancelOnce()
        {
            if (Interlocked.Exchange(ref _canceled, 1) != 0) return;
            try
            {
                if (_cancelAddress != IntPtr.Zero)
                {
                    var cancel = (delegate* unmanaged[Stdcall]<IntPtr, int>)_cancelAddress;
                    _ = cancel(_asyncInfo);
                }
            }
            catch
            {
                // 取消是尽力而为，等待循环仍会继续观察异步状态或超时。
            }
            finally
            {
                try { _completed.Set(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// 手写 WinRT IAsyncOperationCompletedHandler&lt;OcrResult&gt; 原生 COM 对象：
    /// WinRT 委托在 ABI 层仅继承 IUnknown，vtable 为 QI/AddRef/Release/Invoke 四槽
    /// （见 Windows SDK windows.foundation.collections.h 的 IAsyncOperationCompletedHandler_impl），
    /// Invoke 位于槽位 3；触发时唤醒等待事件。
    /// </summary>
    private static class OcrCompletionHandler
    {
        private const int VtableLength = 4;
        private const int SlotInvoke = 3;
        private static readonly int RefCountOffset = IntPtr.Size * 2;
        private static readonly int NativeSize = IntPtr.Size * 2 + sizeof(int);
        private static readonly IntPtr Vtable = CreateVtable();

        public static IntPtr Create(ManualResetEventSlim completed)
        {
            GCHandle handle = GCHandle.Alloc(completed, GCHandleType.Normal);
            unsafe
            {
                byte* raw = (byte*)NativeMemory.Alloc((nuint)NativeSize);
                *(IntPtr*)raw = Vtable;
                *(IntPtr*)(raw + IntPtr.Size) = GCHandle.ToIntPtr(handle);
                *(int*)(raw + RefCountOffset) = 1;
                return (IntPtr)raw;
            }
        }

        public static void Release(IntPtr handler)
        {
            if (handler == IntPtr.Zero) return;
            _ = ReleaseCore(handler);
        }

        private static unsafe int AddRefCore(IntPtr thisPtr)
        {
            return Interlocked.Increment(ref *(int*)((byte*)thisPtr + RefCountOffset));
        }

        private static unsafe int ReleaseCore(IntPtr thisPtr)
        {
            int remaining = Interlocked.Decrement(ref *(int*)((byte*)thisPtr + RefCountOffset));
            if (remaining == 0)
            {
                IntPtr handlePtr = *(IntPtr*)((byte*)thisPtr + IntPtr.Size);
                if (handlePtr != IntPtr.Zero)
                {
                    try { GCHandle.FromIntPtr(handlePtr).Free(); }
                    catch { }
                }
                NativeMemory.Free((void*)thisPtr);
            }
            return remaining;
        }

        private static unsafe IntPtr CreateVtable()
        {
            IntPtr* table = (IntPtr*)NativeMemory.Alloc((nuint)VtableLength, (nuint)IntPtr.Size);
            table[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&QueryInterfaceCallback;
            table[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&AddRefCallback;
            table[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&ReleaseCallback;
            table[SlotInvoke] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int>)&InvokeCallback;
            return (IntPtr)table;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static unsafe int QueryInterfaceCallback(IntPtr thisPtr, Guid* riid, IntPtr* ppvObject)
        {
            if (ppvObject == null) return unchecked((int)0x80004003);
            *ppvObject = IntPtr.Zero;
            if (riid == null) return unchecked((int)0x80070057);
            Guid iid = *riid;
            if (iid == IidAsyncOperationCompletedHandlerOcrResult
                || iid == IidIUnknown
                || iid == IidIAgileObject)
            {
                *ppvObject = thisPtr;
                _ = AddRefCore(thisPtr);
                return 0;
            }
            return unchecked((int)0x80004002);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static unsafe uint AddRefCallback(IntPtr thisPtr)
        {
            return (uint)AddRefCore(thisPtr);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static unsafe uint ReleaseCallback(IntPtr thisPtr)
        {
            return (uint)ReleaseCore(thisPtr);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static unsafe int InvokeCallback(IntPtr thisPtr, IntPtr asyncInfo, int asyncStatus)
        {
            try
            {
                IntPtr handlePtr = *(IntPtr*)((byte*)thisPtr + IntPtr.Size);
                if (handlePtr != IntPtr.Zero)
                {
                    GCHandle handle = GCHandle.FromIntPtr(handlePtr);
                    if (handle.Target is ManualResetEventSlim completed)
                    {
                        completed.Set();
                    }
                }
                return 0;
            }
            catch
            {
                return unchecked((int)0x80004005);
            }
        }
    }

    private static unsafe IntPtr WaitForOcrResult(IntPtr asyncOperation, IntPtr asyncInfo, CancellationToken cancellationToken, ComBag bag)
    {
        var getStatus = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Vtbl(asyncInfo)[SlotAsyncInfoStatus];
        var getErrorCode = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Vtbl(asyncInfo)[SlotAsyncInfoErrorCode];
        var cancel = (delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(asyncInfo)[SlotAsyncInfoCancel];
        var putCompleted = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Vtbl(asyncOperation)[SlotAsyncOperationPutCompleted];

        using var completed = new ManualResetEventSlim(false);
        var cancelContext = new OcrCancelContext(asyncInfo, (IntPtr)cancel, completed);
        IntPtr handler = IntPtr.Zero;
        bool handlerRegistered = false;
        CancellationTokenRegistration cancellationRegistration = default;

        try
        {
            handler = OcrCompletionHandler.Create(completed);
            int putHr = putCompleted(asyncOperation, handler);
            // put_Completed 仅 S_OK 才视为注册成功；非 S_OK 平滑降级到短自旋 + 短睡眠轮询。
            if (putHr == 0) handlerRegistered = true;

            cancellationRegistration = cancellationToken.Register(
                static state => ((OcrCancelContext)state!).CancelOnce(),
                cancelContext);

            var waitWatch = Stopwatch.StartNew();
            int delayMs = 1;

            while (true)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelContext.CancelOnce();
                }

                int status = 0;
                ThrowIfFailed(getStatus(asyncInfo, &status), "查询 OCR 异步状态");

                if (status == AsyncStatusCompleted)
                {
                    if (cancelContext.IsCanceled || cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                    break;
                }

                if (status == AsyncStatusCanceled)
                {
                    if (cancelContext.IsCanceled || cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                    throw new OperationCanceledException("OCR 识别已被取消。");
                }

                if (status == AsyncStatusError)
                {
                    int errorCode = 0;
                    _ = getErrorCode(asyncInfo, &errorCode);
                    throw new COMException($"Windows OCR 异步操作失败 (HRESULT 0x{errorCode:X8})。", errorCode);
                }

                if (status != AsyncStatusStarted) throw new InvalidOperationException($"未知的 OCR 异步状态：{status}。");

                if (handlerRegistered && cancelContext.IsCanceled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                long remainingMs = OcrTimeoutMilliseconds - waitWatch.ElapsedMilliseconds;
                if (remainingMs <= 0)
                {
                    cancelContext.CancelOnce();
                    throw new TimeoutException("OCR 识别超时（30 秒），已取消本次识别。");
                }

                if (handlerRegistered)
                {
                    int waitMs = (int)Math.Min(remainingMs, int.MaxValue);
                    if (!completed.Wait(waitMs))
                    {
                        cancelContext.CancelOnce();
                        throw new TimeoutException("OCR 识别超时（30 秒），已取消本次识别。");
                    }
                    continue;
                }

                // put_Completed 失败时平滑降级为短自旋 + 短睡眠轮询。
                Thread.SpinWait(16 + delayMs * 8);
                Thread.Sleep(delayMs);
                delayMs = Math.Min(5, delayMs + 1);
            }
        }
        finally
        {
            cancellationRegistration.Dispose();
            if (handler != IntPtr.Zero)
            {
                if (handlerRegistered)
                {
                    _ = putCompleted(asyncOperation, IntPtr.Zero);
                }
                OcrCompletionHandler.Release(handler);
            }
        }

        IntPtr resultRaw = IntPtr.Zero;
        var getResults = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(asyncOperation)[SlotAsyncOperationGetResults];
        ThrowIfFailed(getResults(asyncOperation, &resultRaw), "获取 OCR 识别结果");
        if (resultRaw == IntPtr.Zero) throw new COMException("获取 OCR 识别结果失败：返回空指针。");
        return bag.Own(resultRaw);
    }

    private static unsafe void CloseAsyncInfo(IntPtr asyncInfo)
    {
        if (asyncInfo == IntPtr.Zero) return;
        var close = (delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(asyncInfo)[SlotAsyncInfoClose];
        _ = close(asyncInfo);
    }

    private static unsafe (string Text, List<OcrLineInfo> Lines, double? TextAngle) ExtractResult(
        IntPtr ocrResult,
        int sourceWidth,
        int sourceHeight,
        int ocrWidth,
        int ocrHeight,
        ComBag bag)
    {
        double scaleX = sourceWidth / (double)ocrWidth;
        double scaleY = sourceHeight / (double)ocrHeight;

        double? textAngle = null;
        IntPtr angleRaw = IntPtr.Zero;
        var getTextAngle = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(ocrResult)[SlotOcrResultTextAngle];
        int angleHr = getTextAngle(ocrResult, &angleRaw);
        if (angleRaw != IntPtr.Zero)
        {
            IntPtr angleReference = bag.Own(angleRaw);
            if (angleHr >= 0)
            {
                double value = 0;
                var getValue = (delegate* unmanaged[Stdcall]<IntPtr, double*, int>)Vtbl(angleReference)[SlotReferenceGetValue];
                if (getValue(angleReference, &value) >= 0) textAngle = value;
            }
            bag.Release(angleReference);
        }

        IntPtr linesRaw = IntPtr.Zero;
        var getLines = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(ocrResult)[SlotOcrResultLines];
        ThrowIfFailed(getLines(ocrResult, &linesRaw), "读取 OCR 行集合");
        if (linesRaw == IntPtr.Zero) throw new COMException("读取 OCR 行集合失败：返回空指针。");
        IntPtr linesView = bag.Own(linesRaw);

        uint lineCount = GetVectorViewSize(linesView);
        var lineInfos = new List<OcrLineInfo>((int)Math.Min(lineCount, 256u));
        for (uint i = 0; i < lineCount; i++)
        {
            IntPtr line = GetVectorViewItem(linesView, i, bag);
            IntPtr wordsRaw = IntPtr.Zero;
            var getWords = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(line)[SlotOcrLineWords];
            ThrowIfFailed(getWords(line, &wordsRaw), "读取 OCR 词集合");
            if (wordsRaw == IntPtr.Zero) throw new COMException("读取 OCR 词集合失败：返回空指针。");
            IntPtr wordsView = bag.Own(wordsRaw);

            uint wordCount = GetVectorViewSize(wordsView);
            var words = new List<OcrWordInfo>((int)Math.Min(wordCount, 256u));
            var wordTexts = new List<string>((int)Math.Min(wordCount, 256u));
            bool hasBounds = false;
            double minX = 0;
            double minY = 0;
            double maxX = 0;
            double maxY = 0;

            for (uint j = 0; j < wordCount; j++)
            {
                IntPtr word = GetVectorViewItem(wordsView, j, bag);
                RectF rect = default;
                var getBoundingRect = (delegate* unmanaged[Stdcall]<IntPtr, RectF*, int>)Vtbl(word)[SlotOcrWordBoundingRect];
                ThrowIfFailed(getBoundingRect(word, &rect), "读取 OCR 词外接框");
                string wordText = ReadHStringProperty(word, SlotOcrWordText);
                bag.Release(word);

                if (string.IsNullOrWhiteSpace(wordText)) continue;

                words.Add(new OcrWordInfo(
                    wordText,
                    new OcrRect(rect.X * scaleX, rect.Y * scaleY, rect.Width * scaleX, rect.Height * scaleY)));
                wordTexts.Add(wordText);

                double right = rect.X + rect.Width;
                double bottom = rect.Y + rect.Height;
                if (!hasBounds)
                {
                    hasBounds = true;
                    minX = rect.X;
                    minY = rect.Y;
                    maxX = right;
                    maxY = bottom;
                }
                else
                {
                    minX = Math.Min(minX, rect.X);
                    minY = Math.Min(minY, rect.Y);
                    maxX = Math.Max(maxX, right);
                    maxY = Math.Max(maxY, bottom);
                }
            }

            bag.Release(wordsView);
            bag.Release(line);

            string lineText = OcrTextFormatter.FormatLine(wordTexts);
            if (lineText.Length == 0) continue;

            OcrRect lineBounds = hasBounds
                ? new OcrRect(
                    minX * scaleX,
                    minY * scaleY,
                    Math.Max(0.0, (maxX - minX) * scaleX),
                    Math.Max(0.0, (maxY - minY) * scaleY))
                : new OcrRect(0, 0, 0, 0);
            lineInfos.Add(new OcrLineInfo(lineText, lineBounds, words));
        }

        bag.Release(linesView);
        string fullText = OcrTextFormatter.FormatDocument(lineInfos);
        return (fullText, lineInfos, textAngle);
    }

    private static unsafe List<RecognizedLanguage> EnumerateRecognizerLanguages(IntPtr statics, ComBag bag)
    {
        IntPtr viewRaw = IntPtr.Zero;
        var getAvailableRecognizerLanguages = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(statics)[SlotStaticsAvailableRecognizerLanguages];
        ThrowIfFailed(getAvailableRecognizerLanguages(statics, &viewRaw), "枚举 OCR 语言包");
        if (viewRaw == IntPtr.Zero) throw new COMException("枚举 OCR 语言包失败：返回空指针。");
        IntPtr view = bag.Own(viewRaw);

        uint count = GetVectorViewSize(view);
        var result = new List<RecognizedLanguage>((int)Math.Min(count, 64u));
        for (uint i = 0; i < count; i++)
        {
            IntPtr language = GetVectorViewItem(view, i, bag);
            ReadLanguageStrings(language, out string tag, out string displayName);
            result.Add(new RecognizedLanguage(tag, displayName, language));
        }
        return result;
    }

    private static unsafe void ReadLanguageStrings(IntPtr language, out string tag, out string displayName)
    {
        tag = ReadHStringProperty(language, SlotLanguageTag);
        displayName = ReadHStringProperty(language, SlotLanguageDisplayName);
    }

    private static unsafe (string Tag, string DisplayName) ReadEngineLanguage(IntPtr engine, ComBag bag)
    {
        IntPtr raw = IntPtr.Zero;
        var getRecognizerLanguage = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(engine)[SlotOcrEngineRecognizerLanguage];
        int hr = getRecognizerLanguage(engine, &raw);
        if (hr < 0 || raw == IntPtr.Zero) return (string.Empty, string.Empty);
        IntPtr language = bag.Own(raw);
        ReadLanguageStrings(language, out string tag, out string displayName);
        bag.Release(language);
        return (tag, displayName);
    }

    private static unsafe IntPtr TryCreateEngineForLanguageTag(IntPtr statics, string languageTag, ComBag bag)
    {
        using var tagHString = new HStringScope(languageTag);
        IntPtr languageFactory = GetActivationFactory(LanguageClassName, IidLanguageFactory, bag);
        IntPtr languageRaw = IntPtr.Zero;
        var createLanguage = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Vtbl(languageFactory)[SlotLanguageFactoryCreateLanguage];
        int languageHr = createLanguage(languageFactory, tagHString.Pointer, &languageRaw);
        if (languageRaw == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }
        IntPtr language = bag.Own(languageRaw);
        if (languageHr < 0)
        {
            bag.Release(language);
            return IntPtr.Zero;
        }

        IntPtr engineRaw = IntPtr.Zero;
        var tryCreateFromLanguage = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Vtbl(statics)[SlotStaticsTryCreateFromLanguage];
        int hr = tryCreateFromLanguage(statics, language, &engineRaw);
        bag.Release(language);
        if (engineRaw == IntPtr.Zero) return IntPtr.Zero;
        IntPtr engine = bag.Own(engineRaw);
        if (hr < 0)
        {
            bag.Release(engine);
            return IntPtr.Zero;
        }
        return engine;
    }

    private static unsafe IntPtr TryCreateAutoEngine(IntPtr statics, ComBag bag)
    {
        IntPtr profileEngineRaw = IntPtr.Zero;
        var tryCreateFromUserProfileLanguages = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(statics)[SlotStaticsTryCreateFromUserProfileLanguages];
        int profileHr = tryCreateFromUserProfileLanguages(statics, &profileEngineRaw);
        if (profileEngineRaw != IntPtr.Zero)
        {
            IntPtr profileEngine = bag.Own(profileEngineRaw);
            if (profileHr >= 0) return profileEngine;
            bag.Release(profileEngine);
        }

        var languages = EnumerateRecognizerLanguages(statics, bag)
            .OrderBy(language => LanguagePriority(language.Tag))
            .ToList();
        var tryCreateFromLanguage = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)Vtbl(statics)[SlotStaticsTryCreateFromLanguage];
        foreach (RecognizedLanguage candidate in languages)
        {
            IntPtr engineRaw = IntPtr.Zero;
            int hr = tryCreateFromLanguage(statics, candidate.Pointer, &engineRaw);
            if (engineRaw == IntPtr.Zero) continue;
            IntPtr engine = bag.Own(engineRaw);
            if (hr >= 0) return engine;
            bag.Release(engine);
        }
        return IntPtr.Zero;
    }

    private static int LanguagePriority(string? languageTag)
    {
        if (string.IsNullOrEmpty(languageTag)) return 3;
        if (languageTag.Equals("zh-Hans-CN", StringComparison.OrdinalIgnoreCase)) return 0;
        if (languageTag.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return 1;
        if (languageTag.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return 2;
        return 3;
    }

    private static unsafe uint GetVectorViewSize(IntPtr view)
    {
        uint size = 0;
        var getSize = (delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Vtbl(view)[SlotVectorViewSize];
        ThrowIfFailed(getSize(view, &size), "读取集合大小");
        return size;
    }

    private static unsafe IntPtr GetVectorViewItem(IntPtr view, uint index, ComBag bag)
    {
        IntPtr raw = IntPtr.Zero;
        var getAt = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Vtbl(view)[SlotVectorViewGetAt];
        ThrowIfFailed(getAt(view, index, &raw), "读取集合元素");
        if (raw == IntPtr.Zero) throw new COMException("读取集合元素失败：返回空指针。");
        return bag.Own(raw);
    }

    private static unsafe string ReadHStringProperty(IntPtr obj, int slot)
    {
        IntPtr hstring = IntPtr.Zero;
        var getProperty = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Vtbl(obj)[slot];
        int hr = getProperty(obj, &hstring);
        if (hr < 0)
        {
            if (hstring != IntPtr.Zero) _ = WindowsDeleteString(hstring);
            ThrowIfFailed(hr, "读取 WinRT 字符串属性");
        }
        return ReadAndDeleteHString(hstring);
    }

    private static string ReadAndDeleteHString(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero) return string.Empty;
        try
        {
            IntPtr buffer = WindowsGetStringRawBuffer(hstring, out uint length);
            if (buffer == IntPtr.Zero || length == 0) return string.Empty;
            return Marshal.PtrToStringUni(buffer, checked((int)length)) ?? string.Empty;
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
        }
    }

    private static IntPtr GetActivationFactory(string className, Guid iid, ComBag bag)
    {
        using var hstring = new HStringScope(className);
        Guid factoryIid = iid;
        int hr = RoGetActivationFactory(hstring.Pointer, ref factoryIid, out IntPtr factory);
        ThrowIfFailed(hr, $"RoGetActivationFactory({className})");
        if (factory == IntPtr.Zero) throw new COMException($"RoGetActivationFactory({className}) 返回空指针。");
        return bag.Own(factory);
    }

    private static unsafe int QueryInterface(IntPtr comPtr, Guid iid, out IntPtr result)
    {
        IntPtr local = IntPtr.Zero;
        var queryInterface = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)Vtbl(comPtr)[SlotQueryInterface];
        int hr = queryInterface(comPtr, &iid, &local);
        result = local;
        return hr;
    }

    private static IntPtr QueryInterfaceRequired(IntPtr comPtr, Guid iid, ComBag bag, string operation)
    {
        int hr = QueryInterface(comPtr, iid, out IntPtr result);
        if (hr < 0)
        {
            if (result != IntPtr.Zero) ReleaseComRaw(result);
            ThrowIfFailed(hr, operation);
        }
        if (result == IntPtr.Zero) throw new COMException($"{operation}失败：返回空指针。");
        return bag.Own(result);
    }

    private static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0) throw new COMException($"{operation}失败 (HRESULT 0x{hr:X8})。", hr);
    }

    private static unsafe IntPtr* Vtbl(IntPtr comPtr) => *(IntPtr**)comPtr;

    private static unsafe void ReleaseComRaw(IntPtr comPtr)
    {
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(comPtr)[SlotRelease];
        _ = release(comPtr);
    }

    private static unsafe void CloseComIfClosable(IntPtr comPtr)
    {
        int hr = QueryInterface(comPtr, IidClosable, out IntPtr closable);
        if (hr < 0 || closable == IntPtr.Zero)
        {
            if (closable != IntPtr.Zero) ReleaseComRaw(closable);
            return;
        }

        Interlocked.Increment(ref _liveComRefCount);
        try
        {
            var close = (delegate* unmanaged[Stdcall]<IntPtr, int>)Vtbl(closable)[SlotClosableClose];
            _ = close(closable);
        }
        finally
        {
            ReleaseComRaw(closable);
            Interlocked.Decrement(ref _liveComRefCount);
        }
    }

    private static ApartmentScope EnterApartment()
    {
        int hr = RoInitialize(RoInitMultithreaded);
        if (hr >= 0) return new ApartmentScope(shouldUninitialize: true);
        if (hr == RpcEChangedMode) return new ApartmentScope(shouldUninitialize: false);
        throw new COMException($"初始化 Windows 运行时失败 (HRESULT 0x{hr:X8})。", hr);
    }

    private readonly struct ApartmentScope : IDisposable
    {
        private readonly bool _shouldUninitialize;

        public ApartmentScope(bool shouldUninitialize)
        {
            _shouldUninitialize = shouldUninitialize;
        }

        public void Dispose()
        {
            if (_shouldUninitialize) RoUninitialize();
        }
    }

    private sealed class HStringScope : IDisposable
    {
        private IntPtr _hstring;

        public HStringScope(string value)
        {
            int hr = WindowsCreateString(value, value.Length, out IntPtr hstring);
            if (hr < 0) throw new COMException($"创建 HSTRING 失败 (HRESULT 0x{hr:X8})。", hr);
            _hstring = hstring;
        }

        public IntPtr Pointer => _hstring;

        public void Dispose()
        {
            if (_hstring == IntPtr.Zero) return;
            _ = WindowsDeleteString(_hstring);
            _hstring = IntPtr.Zero;
        }
    }

    private sealed class ComBag : IDisposable
    {
        private readonly List<IntPtr> _pointers = new();
        private bool _disposed;

        public IntPtr Own(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return IntPtr.Zero;
            if (_disposed) throw new ObjectDisposedException(nameof(ComBag));
            Interlocked.Increment(ref _liveComRefCount);
            _pointers.Add(pointer);
            return pointer;
        }

        public void Release(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return;
            if (!_pointers.Remove(pointer)) return;
            ReleaseComRaw(pointer);
            Interlocked.Decrement(ref _liveComRefCount);
        }

        public void CloseAndRelease(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return;
            if (!_pointers.Contains(pointer)) return;
            CloseComIfClosable(pointer);
            Release(pointer);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            for (int i = _pointers.Count - 1; i >= 0; i--)
            {
                IntPtr pointer = _pointers[i];
                CloseComIfClosable(pointer);
                ReleaseComRaw(pointer);
                Interlocked.Decrement(ref _liveComRefCount);
            }
            _pointers.Clear();
        }
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);
}
