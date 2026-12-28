using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using ZZsnap.Models;

using BitmapCacheOption = System.Windows.Media.Imaging.BitmapCacheOption;
using BitmapCreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions;
using BitmapEncoder = System.Windows.Media.Imaging.BitmapEncoder;
using BitmapFrame = System.Windows.Media.Imaging.BitmapFrame;
using BitmapImage = System.Windows.Media.Imaging.BitmapImage;
using BitmapSource = System.Windows.Media.Imaging.BitmapSource;
using BmpBitmapEncoder = System.Windows.Media.Imaging.BmpBitmapEncoder;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using DataObject = System.Windows.DataObject;
using FormatConvertedBitmap = System.Windows.Media.Imaging.FormatConvertedBitmap;
using JpegBitmapEncoder = System.Windows.Media.Imaging.JpegBitmapEncoder;
using PixelFormats = System.Windows.Media.PixelFormats;
using PngBitmapDecoder = System.Windows.Media.Imaging.PngBitmapDecoder;
using PngBitmapEncoder = System.Windows.Media.Imaging.PngBitmapEncoder;

namespace ZZsnap.Services;

/// <summary>
/// 图像导出服务：剪贴板（标准位图 + PNG 流双格式、瞬时占用重试）、默认文件名生成与 PNG/JPG/BMP 落盘。
/// </summary>
public sealed class ImageExportService : IImageExportService
{
    private const int ClipboardMaxAttempts = 6;
    private const int ClipboardRetryDelayMs = 25;
    private const int JpegQualityLevel = 95;
    private const string ClipboardEmptyImageMessage = "剪贴板中没有图片。请先复制一张图片或图片文件后再试。";
    private static readonly HashSet<string> CommonClipboardImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp"
    };

    public bool CopyToClipboard(BitmapSource image, out string? error)
    {
        if (image is null)
        {
            error = "要复制的图像为空。";
            return false;
        }

        byte[] pngBytes;
        BitmapSource clipboardBitmap = image;
        try
        {
            pngBytes = EncodeToPng(image);
            if (clipboardBitmap.CanFreeze && !clipboardBitmap.IsFrozen)
                clipboardBitmap.Freeze();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = $"图像编码为 PNG 失败：{ex.Message}";
            return false;
        }

        Exception? lastError = null;
        for (int attempt = 0; attempt < ClipboardMaxAttempts; attempt++)
        {
            try
            {
                // 每次重试都使用全新的 DataObject 与独立的 PNG 只读流，避免上一次失败污染数据对象。
                var data = new DataObject();
                data.SetData(DataFormats.Bitmap, clipboardBitmap, false);
                data.SetData("PNG", new MemoryStream(pngBytes, writable: false), false);
                // WPF 的 2 参重载内部自带短暂重试（约 10 次 × 100ms），外层再兜底 6 次 × 25ms。
                Clipboard.SetDataObject(data, true);
                error = null;
                return true;
            }
            catch (ExternalException ex)
            {
                lastError = ex;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = $"写入剪贴板失败：{ex.Message}";
                return false;
            }

            if (attempt < ClipboardMaxAttempts - 1)
                Thread.Sleep(ClipboardRetryDelayMs);
        }

        error = $"剪贴板被其他程序占用，重试 {ClipboardMaxAttempts} 次后仍失败：{lastError?.Message ?? "未知错误"}";
        return false;
    }

    public bool CopyTextToClipboard(string text, out string? error)
    {
        if (string.IsNullOrEmpty(text))
        {
            error = "要复制的文本为空。";
            return false;
        }

        Exception? lastError = null;
        for (int attempt = 0; attempt < ClipboardMaxAttempts; attempt++)
        {
            try
            {
                var data = new DataObject();
                data.SetData(DataFormats.UnicodeText, text, false);
                Clipboard.SetDataObject(data, true);
                error = null;
                return true;
            }
            catch (ExternalException ex)
            {
                lastError = ex;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = $"写入剪贴板失败：{ex.Message}";
                return false;
            }

            if (attempt < ClipboardMaxAttempts - 1)
                Thread.Sleep(ClipboardRetryDelayMs);
        }

        error = $"剪贴板被其他程序占用，重试 {ClipboardMaxAttempts} 次后仍失败：{lastError?.Message ?? "未知错误"}";
        return false;
    }

    public bool TryGetClipboardImage(out BitmapSource? image, out string? error)
    {
        image = null;
        Exception? lastError = null;

        for (int attempt = 0; attempt < ClipboardMaxAttempts; attempt++)
        {
            try
            {
                if (TryReadClipboardImageCore(out BitmapSource? rawImage, out string? failureMessage))
                {
                    if (rawImage is null)
                    {
                        error = failureMessage ?? ClipboardEmptyImageMessage;
                        return false;
                    }

                    try
                    {
                        image = ToFrozenBgra32(rawImage);
                        error = null;
                        return true;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        error = $"转换剪贴板图像像素格式失败：{ex.Message}";
                        return false;
                    }
                }

                error = failureMessage ?? ClipboardEmptyImageMessage;
                return false;
            }
            catch (ExternalException ex)
            {
                // 剪贴板被其他程序瞬时占用：与 CopyToClipboard 一致做短间隔重试。
                lastError = ex;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                error = $"读取剪贴板失败：{ex.Message}";
                return false;
            }

            if (attempt < ClipboardMaxAttempts - 1)
                Thread.Sleep(ClipboardRetryDelayMs);
        }

        error = $"剪贴板被其他程序占用，重试 {ClipboardMaxAttempts} 次后仍失败：{lastError?.Message ?? "未知错误"}";
        return false;
    }

    private static bool TryReadClipboardImageCore(out BitmapSource? rawImage, out string? failureMessage)
    {
        rawImage = null;
        failureMessage = null;
        string? pngError = null;

        // 1. 剪贴板 PNG 流优先：保留透明通道与无损像素。
        if (Clipboard.ContainsData("PNG"))
        {
            object? pngData = Clipboard.GetData("PNG");
            if (pngData is not null)
            {
                BitmapSource? pngImage = DecodeClipboardPng(pngData);
                if (pngImage is not null)
                {
                    rawImage = pngImage;
                    return true;
                }
                pngError = "剪贴板中的 PNG 图像数据无法解析";
            }
        }

        // 2. 标准位图。
        if (Clipboard.ContainsImage())
        {
            BitmapSource? bitmap = Clipboard.GetImage();
            if (bitmap is not null)
            {
                rawImage = bitmap;
                return true;
            }
        }

        // 3. 文件拖放列表：按剪贴板顺序取首个存在的常见图片文件，解码失败则继续尝试下一个。
        if (Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList();
            if (files is not null)
            {
                bool foundImageFile = false;
                for (int i = 0; i < files.Count; i++)
                {
                    string? candidate = files[i];
                    if (string.IsNullOrWhiteSpace(candidate))
                        continue;

                    string candidatePath = candidate.Trim();
                    if (!CommonClipboardImageExtensions.Contains(Path.GetExtension(candidatePath)))
                        continue;
                    if (!File.Exists(candidatePath))
                        continue;

                    foundImageFile = true;
                    BitmapSource? loaded = TryLoadBitmapImageOnLoad(candidatePath);
                    if (loaded is not null)
                    {
                        rawImage = loaded;
                        return true;
                    }
                }

                if (foundImageFile)
                {
                    failureMessage = "剪贴板中的图片文件无法解码或格式不受支持。请换一张图片或重新复制后再试。";
                    return false;
                }
            }
        }

        failureMessage = pngError is not null
            ? $"{pngError}，且剪贴板中没有其他可用图片。请重新复制图片后再试。"
            : ClipboardEmptyImageMessage;
        return false;
    }

    private static BitmapSource? DecodeClipboardPng(object pngData)
    {
        if (pngData is BitmapSource bitmapSource)
            return bitmapSource;

        byte[]? pngBytes = null;
        try
        {
            switch (pngData)
            {
                case byte[] array:
                    pngBytes = array;
                    break;
                case Stream stream:
                    if (stream.CanSeek)
                        stream.Position = 0;
                    using (var buffer = new MemoryStream())
                    {
                        stream.CopyTo(buffer);
                        pngBytes = buffer.ToArray();
                    }
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }

        if (pngBytes is null || pngBytes.Length == 0)
            return null;

        try
        {
            using var pngStream = new MemoryStream(pngBytes, writable: false);
            var decoder = new PngBitmapDecoder(pngStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return decoder.Frames.Count > 0 ? decoder.Frames[0] : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static BitmapSource? TryLoadBitmapImageOnLoad(string path)
    {
        try
        {
            using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.PreservePixelFormat;
            bitmap.StreamSource = fileStream;
            bitmap.EndInit();
            if (bitmap.CanFreeze && !bitmap.IsFrozen)
                bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static BitmapSource ToFrozenBgra32(BitmapSource source)
    {
        if (source.Format == PixelFormats.Bgra32 && source.IsFrozen)
            return source;

        BitmapSource candidate = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0.0);

        if (candidate.CanFreeze)
        {
            if (!candidate.IsFrozen)
                candidate.Freeze();
            return candidate;
        }

        // 极端情况（不可冻结的源）：显式拷贝为独立且冻结的 Bgra32 位图，确保跨线程/D2D 安全。
        int width = candidate.PixelWidth;
        int height = candidate.PixelHeight;
        int stride = checked(width * 4);
        byte[] pixels = new byte[checked(stride * height)];
        candidate.CopyPixels(pixels, stride, 0);
        BitmapSource copy = BitmapSource.Create(
            width, height, candidate.DpiX, candidate.DpiY, PixelFormats.Bgra32, null, pixels, stride);
        copy.Freeze();
        return copy;
    }

    public string GenerateDefaultFilePath(string directory, SaveImageFormat format)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("保存目录不能为空。", nameof(directory));

        Directory.CreateDirectory(directory);
        string extension = format switch
        {
            SaveImageFormat.Jpeg => "jpg",
            SaveImageFormat.Bmp => "bmp",
            _ => "png"
        };
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
        return Path.Combine(directory, $"ZZsnap_{timestamp}.{extension}");
    }

    public void SaveToFile(BitmapSource image, string filePath, SaveImageFormat? overrideFormat = null)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("保存路径不能为空。", nameof(filePath));

        SaveImageFormat format = ResolveFormat(filePath, overrideFormat);
        string fullPath = Path.GetFullPath(filePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        BitmapEncoder encoder = format switch
        {
            SaveImageFormat.Jpeg => new JpegBitmapEncoder { QualityLevel = JpegQualityLevel },
            SaveImageFormat.Bmp => new BmpBitmapEncoder(),
            _ => new PngBitmapEncoder()
        };
        encoder.Frames.Add(BitmapFrame.Create(image));

        // 同目录临时文件 + 原子替换：编码/写入失败时不截断已有目标文件，成功后再覆盖。
        string tempPath = fullPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                encoder.Save(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // 临时文件清理失败不得覆盖原始编码异常。
            }
        }
    }

    private static byte[] EncodeToPng(BitmapSource image)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static SaveImageFormat ResolveFormat(string filePath, SaveImageFormat? overrideFormat)
    {
        if (overrideFormat is SaveImageFormat.Png or SaveImageFormat.Jpeg or SaveImageFormat.Bmp)
            return overrideFormat.Value;

        string extension = Path.GetExtension(filePath);
        if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            return SaveImageFormat.Jpeg;
        if (extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            return SaveImageFormat.Bmp;
        return SaveImageFormat.Png;
    }
}
