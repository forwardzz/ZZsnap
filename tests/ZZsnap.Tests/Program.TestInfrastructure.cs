using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;
using ZZsnap.Services;
using Clipboard = System.Windows.Clipboard;

namespace ZZsnap.Tests;

internal static partial class Program
{
    private sealed class SkipTestException : Exception
    {
        public SkipTestException(string reason) : base(reason) { }
    }

    private static bool HasInteractiveDesktop()
    {
        try
        {
            if (!Environment.UserInteractive) return false;
            System.Drawing.Rectangle vs = System.Windows.Forms.SystemInformation.VirtualScreen;
            return vs.Width > 0 && vs.Height > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureScreenAtLeast(int minWidth, int minHeight, string context)
    {
        System.Drawing.Rectangle vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        if (vs.Width < minWidth || vs.Height < minHeight)
            throw new SkipTestException($"screen {vs.Width}x{vs.Height} is smaller than required {minWidth}x{minHeight} for {context}");
    }

    private static void EnsureOcrLanguagePack(string? requiredTag = null)
    {
        var languages = new WindowsOcrService().GetAvailableLanguages();
        if (languages.Count == 0)
            throw new SkipTestException("no Windows OCR language pack installed");
        if (!string.IsNullOrWhiteSpace(requiredTag)
            && !languages.Any(l => string.Equals(l.LanguageTag, requiredTag, StringComparison.OrdinalIgnoreCase)))
            throw new SkipTestException($"Windows OCR language pack '{requiredTag}' not installed (available: {string.Join(",", languages.Select(l => l.LanguageTag))})");
    }

    private static void EnsureWdaSupported()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            throw new SkipTestException("SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) requires Windows 10 2004 (build 19041) or newer");
    }

    /// <summary>
    /// Direct2D 硬件路径不可用时允许走已实现的 GDI+ 回退路径：在 D2D 专属断言前调用，
    /// 若两者都未激活则显式 Skip；若仅 GDI 回退激活则打印诊断并跳过硬件断言由调用方选择合适断言。
    /// 本机 Direct2D 可用时直接返回 true。
    /// </summary>
    private static bool TryRequireDirect2D(ZZsnap.UI.PinWindow pin, string context)
    {
        if (pin.IsDirect2DActive) return true;
        if (!pin.IsGdiFallbackActive)
            throw new SkipTestException($"neither Direct2D nor GDI+ fallback active for {context}");
        Console.WriteLine($"  [DIAG] Direct2D unavailable for {context}; GDI+ fallback active, skipping hardware-Direct2D assertions");
        return false;
    }

    private static void EnsureDirect2DOrSkip(bool isDirect2DActive, bool isGdiFallbackActive, string context)
    {
        if (isDirect2DActive) return;
        if (!isGdiFallbackActive)
            throw new SkipTestException($"neither Direct2D nor GDI+ fallback active for {context}");
        throw new SkipTestException($"Direct2D hardware path unavailable for {context}; GDI+ fallback is active");
    }

    /// <summary>
    /// STA 安全的剪贴板事务作用域：构造时深拷贝当前剪贴板（文本/图片/文件列表/流/字节等常见格式），
    /// Dispose 在 finally 中恢复原内容；原剪贴板为空时清空。用于隔离测试对用户剪贴板的副作用。
    /// </summary>
    private sealed class ClipboardScope : IDisposable
    {
        private readonly bool _captured;
        private readonly bool _hadAnyData;
        private readonly System.Windows.DataObject? _snapshot;
        private readonly System.Windows.IDataObject? _fallbackOriginal;
        private bool _disposed;

        public ClipboardScope()
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                throw new InvalidOperationException("ClipboardScope can only be used on an STA thread");

            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    System.Windows.IDataObject? original = Clipboard.GetDataObject();
                    if (original is null)
                    {
                        _captured = true;
                        _hadAnyData = false;
                        _snapshot = null;
                        return;
                    }

                    string[] formats = original.GetFormats(false);
                    System.Windows.DataObject snapshot = new();
                    bool any = false;
                    foreach (string format in formats)
                    {
                        try
                        {
                            object? data = original.GetData(format, false);
                            if (data is null) continue;
                            object? copy = CloneClipboardData(format, data);
                            if (copy is null) continue;
                            snapshot.SetData(format, copy);
                            any = true;
                        }
                        catch
                        {
                            // 无法深拷贝的第三方剪贴板格式不阻塞其余格式保存
                        }
                    }

                    if (!any)
                    {
                        try
                        {
                            if (Clipboard.ContainsText())
                            {
                                snapshot.SetText(Clipboard.GetText());
                                any = true;
                            }
                            else if (Clipboard.ContainsImage())
                            {
                                BitmapSource? image = Clipboard.GetImage();
                                if (image is not null)
                                {
                                    if (!image.IsFrozen) { image = image.Clone(); image.Freeze(); }
                                    snapshot.SetImage(image);
                                    any = true;
                                }
                            }
                            else if (Clipboard.ContainsFileDropList())
                            {
                                var files = Clipboard.GetFileDropList();
                                var sc = new System.Collections.Specialized.StringCollection();
                                foreach (string? f in files) if (f is not null) sc.Add(f);
                                snapshot.SetFileDropList(sc);
                                any = true;
                            }
                        }
                        catch
                        {
                        }
                    }

                    _captured = true;
                    _hadAnyData = formats.Length > 0 || any;
                    _snapshot = any ? snapshot : null;
                    _fallbackOriginal = _snapshot is null ? original : null;
                    return;
                }
                catch (COMException) when (attempt < 7)
                {
                    Thread.Sleep(40);
                }
                catch (ExternalException) when (attempt < 7)
                {
                    Thread.Sleep(40);
                }
            }
        }

        private static object? CloneClipboardData(string format, object data)
        {
            switch (data)
            {
                case string text:
                    return text;
                case BitmapSource bitmap:
                {
                    BitmapSource copy = bitmap.Clone();
                    copy.Freeze();
                    return copy;
                }
                case string[] files:
                    return files.ToArray();
                case System.Collections.Specialized.StringCollection collection:
                {
                    var copy = new System.Collections.Specialized.StringCollection();
                    foreach (string? item in collection) if (item is not null) copy.Add(item);
                    return copy;
                }
                case MemoryStream memory:
                    return new MemoryStream(memory.ToArray(), false);
                case byte[] bytes:
                    return bytes.ToArray();
                case Stream stream:
                {
                    var ms = new MemoryStream();
                    long pos = stream.CanSeek ? stream.Position : 0;
                    stream.CopyTo(ms);
                    if (stream.CanSeek) stream.Position = pos;
                    return new MemoryStream(ms.ToArray(), false);
                }
                default:
                    return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_captured) return;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    if (_snapshot is not null && _snapshot.GetFormats(false).Length > 0)
                    {
                        Clipboard.SetDataObject(_snapshot, true);
                    }
                    else if (_hadAnyData && _fallbackOriginal is not null)
                    {
                        Clipboard.SetDataObject(_fallbackOriginal, true);
                    }
                    else
                    {
                        Clipboard.Clear();
                    }
                    return;
                }
                catch (COMException) when (attempt < 7)
                {
                    Thread.Sleep(40);
                }
                catch (ExternalException) when (attempt < 7)
                {
                    Thread.Sleep(40);
                }
            }
        }
    }
}
