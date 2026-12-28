using System.Windows.Media.Imaging;

namespace ZZsnap.Models;

/// <summary>单帧屏幕像素：top-down、32bpp BGRA，Stride 为字节步长，BgraPixels 至少包含 Height 行。</summary>
public sealed record CapturedFramePixels(int Width, int Height, int Stride, byte[] BgraPixels);

/// <summary>垂直滚动长截图采集参数。</summary>
public sealed record ScrollCaptureOptions(
    int MaxHeight = 30000,
    int MaxFrames = 120,
    int StepDelayMs = 240,
    int WheelNotchesPerStep = 3,
    int ConsecutiveUnchangedThreshold = 3);

public enum StitchFrameStatus
{
    Initialized,
    Appended,
    Unchanged,
    NoMatch,
    MaxHeightReached
}

public sealed record StitchFrameResult(
    StitchFrameStatus Status,
    int DeltaY,
    double MatchError,
    int TotalWidth,
    int TotalHeight,
    int FrameCount,
    int DetectedStickyTop,
    int DetectedStickyBottom,
    bool IsLowTexture = false);

public enum ScrollCaptureState
{
    Idle,
    AutoScrolling,
    Paused,
    ManualMonitoring,
    Completed,
    Cancelled,
    Faulted
}

public sealed record ScrollCaptureProgress(
    ScrollCaptureState State,
    StitchFrameStatus LastFrameStatus,
    int TotalWidth,
    int TotalHeight,
    int FrameCount,
    int UnchangedStreak,
    string StatusText,
    BitmapSource? PreviewThumbnail,
    long Sequence = 0);
