namespace QQSnap.Models;

/// <summary>本机可用的 Windows OCR 语言选项。</summary>
public sealed record OcrLanguageOption(string LanguageTag, string DisplayName);

/// <summary>OCR 坐标系下的矩形（坐标为图像物理像素）。</summary>
public sealed record OcrRect(double X, double Y, double Width, double Height);

/// <summary>单个 OCR 词的文本与外接框。</summary>
public sealed record OcrWordInfo(string Text, OcrRect BoundingRect);

/// <summary>单行 OCR 结果：整理后的行文本、行外接框与词级明细。</summary>
public sealed record OcrLineInfo(string Text, OcrRect BoundingRect, IReadOnlyList<OcrWordInfo> Words);

/// <summary>一次离线 OCR 识别的完整结果。</summary>
public sealed record OcrRecognitionResult(
    bool Success,
    string Text,
    IReadOnlyList<OcrLineInfo> Lines,
    string LanguageTag,
    string LanguageDisplayName,
    double? TextAngle,
    TimeSpan Elapsed,
    string? ErrorMessage = null);
