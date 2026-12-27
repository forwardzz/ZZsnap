using System.Windows.Media.Imaging;
using QQSnap.Models;

namespace QQSnap.Services;

public interface IScreenCaptureService
{
    CapturedDesktop CaptureVirtualDesktop();
    BitmapSource CropImagePixels(CapturedDesktop desktop, PhysicalRect imageLocalRect);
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
    PinEditApplied
}

public sealed record CaptureResult(
    CaptureResultAction Action,
    BitmapSource? FinalImage,
    PhysicalRect? VirtualPhysicalBounds,
    string? SavedFilePath = null,
    BitmapSource? BaseImage = null,
    IReadOnlyList<AnnotationItem>? LocalAnnotations = null);
