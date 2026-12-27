using System.Windows.Media.Imaging;
using QQSnap.Models;

namespace QQSnap.Services;

public interface IScreenCaptureService
{
    CapturedDesktop CaptureVirtualDesktop();
    BitmapSource CropImagePixels(CapturedDesktop desktop, PhysicalRect imageLocalRect);

    /// <summary>
    /// 直接抓取虚拟桌面物理矩形区域（X/Y 可为负的虚拟坐标）的 top-down 32bpp BGRA 像素，
    /// 仅 BitBlt 目标选区而非整个桌面，供滚动长截图等高频局部采集使用。宽高必须大于 0。
    /// </summary>
    CapturedFramePixels CaptureRegionPixels(PhysicalRect virtualRegion);
}

public interface IWindowDetectorService
{
    IReadOnlyList<WindowCandidate> EnumerateWindows(int excludeProcessId);
    PhysicalRect FindSnapRectAtVirtualPoint(
        int virtualPhysX,
        int virtualPhysY,
        IReadOnlyList<WindowCandidate> candidates,
        CapturedDesktop desktop);
}

public interface IGlobalHotkeyService : IDisposable
{
    event EventHandler? HotkeyPressed;
    bool IsRegistered { get; }
    string? LastError { get; }
    bool Register(HotkeyModifiers modifiers, int virtualKey);
    void Unregister();
}

public interface IImageExportService
{
    bool CopyToClipboard(BitmapSource image, out string? error);
    bool CopyTextToClipboard(string text, out string? error);
    bool TryGetClipboardImage(out BitmapSource? image, out string? error);
    string GenerateDefaultFilePath(string directory, SaveImageFormat format);
    void SaveToFile(BitmapSource image, string filePath, SaveImageFormat? overrideFormat = null);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    AppSettings Load();
    void Save(AppSettings settings);
    void ApplyLaunchAtStartup(bool enable);
}

public enum CaptureResultAction
{
    Cancelled,
    Copied,
    Saved,
    Pinned,
    PinEditApplied,
    OcrRequested,
    ScrollCaptureRequested
}

public sealed record CaptureResult(
    CaptureResultAction Action,
    BitmapSource? FinalImage,
    PhysicalRect? VirtualPhysicalBounds,
    string? SavedFilePath = null,
    BitmapSource? BaseImage = null,
    IReadOnlyList<AnnotationItem>? LocalAnnotations = null);
