using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Cursors = System.Windows.Input.Cursors;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Rectangle = System.Windows.Shapes.Rectangle;
using Panel = System.Windows.Controls.Panel;
using Path = System.IO.Path;
using ZZsnap.Models;
using ZZsnap.Services;

namespace ZZsnap.UI;

/// <summary>
/// 离线 OCR 识别结果窗：左侧原图 + 识别框叠加预览，右侧可编辑 / 可框选文本，
/// 支持语言切换重识别、复制 / 导出 TXT、Dark / Light 双主题与高 DPI 清晰渲染。
/// </summary>
public partial class OcrResultWindow : Window
{
    private enum BadgeMood { Idle, Working, Success, Error }

    private readonly BitmapSource _sourceImage;
    private readonly IOcrService _ocrService;
    private readonly IImageExportService _exportService;
    private readonly string? _defaultSaveDirectory;
    private readonly object _stateGate = new();
    private CancellationTokenSource? _cts;
    private Task _recognitionTask = Task.CompletedTask;
    private int _generation;
    private volatile bool _isClosed;
    private volatile OcrRecognitionResult? _lastResult;
    private bool _isDarkTheme;
    private bool _showOverlayBoxes = true;
    private bool _suppressOverlaySync;
    private bool _suppressLanguageChange;
    private bool _languageListReady;
    private double _overlayStrokePx = 2.0;
    private int _selectedLineIndex = -1;
    private readonly List<Rectangle> _overlayBoxes = new();

    public OcrResultWindow(
        BitmapSource sourceImage,
        IOcrService ocrService,
        IImageExportService exportService,
        string? initialLanguageTag = null,
        bool isDarkTheme = true,
        string? defaultSaveDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(sourceImage);
        ArgumentNullException.ThrowIfNull(ocrService);
        ArgumentNullException.ThrowIfNull(exportService);

        _sourceImage = sourceImage;
        _ocrService = ocrService;
        _exportService = exportService;
        _defaultSaveDirectory = string.IsNullOrWhiteSpace(defaultSaveDirectory) ? null : defaultSaveDirectory.Trim();

        InitializeComponent();
        AppIconProvider.TryApplyWindowIcon(this);
        ApplyTheme(isDarkTheme);
        ConfigurePreview();
        BuildLanguageOptions(initialLanguageTag);
        _languageListReady = true;
        StartRecognition(NormalizeLanguageTag(initialLanguageTag));
    }

    /// <summary>当前是否使用暗色主题。</summary>
    public bool IsDarkTheme => _isDarkTheme;

    /// <summary>当前识别文本（最近一次 OCR 结果原文）。</summary>
    public string CurrentRecognizedText => _lastResult?.Text ?? string.Empty;

    /// <summary>最近一次识别结果（失败时 Success=false 且带 ErrorMessage）。</summary>
    public OcrRecognitionResult? LastResult => _lastResult;

    /// <summary>始终指向当前最新一次识别任务，便于集成测试 await。</summary>
    public Task RecognitionTask
    {
        get
        {
            lock (_stateGate)
            {
                return _recognitionTask;
            }
        }
    }

    /// <summary>是否在原图预览上绘制每行识别框。</summary>
    public bool ShowOverlayBoxes
    {
        get => _showOverlayBoxes;
        set
        {
            if (_showOverlayBoxes == value)
            {
                SyncOverlayCheckBox();
                return;
            }
            _showOverlayBoxes = value;
            SyncOverlayCheckBox();
            UpdateOverlayBoxes();
        }
    }

    /// <summary>动态切换 Dark / Light 主题：更新窗口资源字典中的全部主题画刷并同步标题栏。</summary>
    public void ApplyTheme(bool isDarkTheme)
    {
        _isDarkTheme = isDarkTheme;

        ThemePalette.ApplyToResources(Resources, isDarkTheme);

        ApplyWindowChromeTheme();
    }

    /// <summary>复制当前编辑区全部文本到剪贴板（不做选区判断）。</summary>
internal void CopyAllText()
    {
        CopyTextToClipboard(EditorTextBox.Text ?? string.Empty);
    }

    /// <summary>把当前编辑区文本导出为 UTF-8（无 BOM）TXT；成功返回 true。</summary>
internal bool ExportTextToFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            SetFeedback("导出失败：保存路径为空", isError: true);
            return false;
        }

        string text = EditorTextBox.Text ?? string.Empty;
        if (text.Length == 0)
        {
            SetFeedback("暂无可导出的文本", isError: false);
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(path);
            string? directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
            File.WriteAllText(fullPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            SetFeedback($"已导出到 {fullPath}", isError: false);
            return true;
        }
        catch (Exception ex)
        {
            SetFeedback("导出失败：" + ex.Message, isError: true);
            return false;
        }
    }

    /// <summary>取消当前识别并用指定语言立即重识别；返回最新识别任务。</summary>
internal Task SwitchLanguageAsync(string languageTag)
    {
        if (_isClosed)
        {
            return Task.CompletedTask;
        }

        string? normalized = NormalizeLanguageTag(languageTag);
        SelectLanguageInCombo(normalized);
        return StartRecognition(normalized);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowChromeTheme();
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosed = true;
        CancellationTokenSource? cts;
        lock (_stateGate)
        {
            cts = _cts;
            _cts = null;
        }
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // CTS 已被识别任务自行释放。
        }
        cts?.Dispose();
        base.OnClosed(e);
    }

    // ───────────────────────── 初始化与主题 ─────────────────────────

    private void ConfigurePreview()
    {
        int width = 1;
        int height = 1;
        try
        {
            width = Math.Max(1, _sourceImage.PixelWidth);
            height = Math.Max(1, _sourceImage.PixelHeight);
            SourceImageView.Source = _sourceImage;
        }
        catch (Exception)
        {
            SourceImageView.Source = null;
        }
        PreviewCanvasHost.Width = width;
        PreviewCanvasHost.Height = height;
        _overlayStrokePx = Math.Clamp(Math.Min(width, height) / 400.0, 1.5, 5.0);
        _suppressOverlaySync = true;
        try
        {
            OverlayCheckBox.IsChecked = _showOverlayBoxes;
        }
        finally
        {
            _suppressOverlaySync = false;
        }
    }

    private void BuildLanguageOptions(string? initialLanguageTag)
    {
        _suppressLanguageChange = true;
        try
        {
            LanguageComboBox.Items.Clear();
            LanguageComboBox.Items.Add(new ComboBoxItem { Content = "自动（自动检测语言）", Tag = "auto" });

            IReadOnlyList<OcrLanguageOption> languages = Array.Empty<OcrLanguageOption>();
            try
            {
                languages = _ocrService.GetAvailableLanguages() ?? Array.Empty<OcrLanguageOption>();
            }
            catch (Exception)
            {
                languages = Array.Empty<OcrLanguageOption>();
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto" };
            foreach (OcrLanguageOption option in languages)
            {
                if (option is null || string.IsNullOrWhiteSpace(option.LanguageTag))
                {
                    continue;
                }
                string tag = option.LanguageTag.Trim();
                if (!seen.Add(tag))
                {
                    continue;
                }
                string display = string.IsNullOrWhiteSpace(option.DisplayName) ? tag : option.DisplayName.Trim();
                LanguageComboBox.Items.Add(new ComboBoxItem { Content = display, Tag = tag, ToolTip = tag });
            }

            string? wanted = NormalizeLanguageTag(initialLanguageTag);
            if (wanted is not null && !seen.Contains(wanted))
            {
                LanguageComboBox.Items.Add(new ComboBoxItem { Content = wanted, Tag = wanted, ToolTip = wanted });
            }
            SelectLanguageInCombo(wanted);
        }
        finally
        {
            _suppressLanguageChange = false;
        }
    }

    private void SelectLanguageInCombo(string? normalizedTag)
    {
        int targetIndex = 0;
        if (normalizedTag is not null)
        {
            targetIndex = -1;
            for (int i = 0; i < LanguageComboBox.Items.Count; i++)
            {
                if (LanguageComboBox.Items[i] is ComboBoxItem { Tag: string tag } &&
                    string.Equals(tag, normalizedTag, StringComparison.OrdinalIgnoreCase))
                {
                    targetIndex = i;
                    break;
                }
            }
            if (targetIndex < 0)
            {
                LanguageComboBox.Items.Add(new ComboBoxItem { Content = normalizedTag, Tag = normalizedTag, ToolTip = normalizedTag });
                targetIndex = LanguageComboBox.Items.Count - 1;
            }
        }

        bool previous = _suppressLanguageChange;
        _suppressLanguageChange = true;
        try
        {
            LanguageComboBox.SelectedIndex = targetIndex;
        }
        finally
        {
            _suppressLanguageChange = previous;
        }
    }

    private static string? NormalizeLanguageTag(string? languageTag)
    {
        if (string.IsNullOrWhiteSpace(languageTag))
        {
            return null;
        }
        string trimmed = languageTag.Trim();
        return string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase) ? null : trimmed;
    }

    private void ApplyWindowChromeTheme()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        ThemePalette.ApplyWindowChromeTheme(hwnd, _isDarkTheme);
    }

    // ───────────────────────── 识别流程 ─────────────────────────

    private Task StartRecognition(string? languageTag)
    {
        CancellationTokenSource cts;
        CancellationTokenSource? previous;
        int generation;
        lock (_stateGate)
        {
            if (_isClosed)
            {
                return Task.CompletedTask;
            }
            previous = _cts;
            cts = new CancellationTokenSource();
            _cts = cts;
            generation = ++_generation;
        }
        try
        {
            previous?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 上一轮识别已自然结束并释放 CTS。
        }

        _selectedLineIndex = -1;
        _overlayBoxes.Clear();
        OverlayCanvas.Children.Clear();
        SetBadge(BadgeMood.Working, "识别中…");
        LoadingOverlay.Visibility = Visibility.Visible;
        SetFeedback("正在识别，请稍候…", isError: false);

        Task task = RunRecognitionAsync(generation, cts, languageTag);
        lock (_stateGate)
        {
            _recognitionTask = task;
        }
        return task;
    }

    private async Task RunRecognitionAsync(int generation, CancellationTokenSource cts, string? languageTag)
    {
        try
        {
            OcrRecognitionResult result = await _ocrService.RecognizeAsync(_sourceImage, languageTag, cts.Token);
            if (result is null)
            {
                result = CreateFailure(languageTag, "OCR 服务未返回识别结果");
            }
            // 构造阶段（Show/PushFrame 之前）调用时 SynchronizationContext 可能为 null，
            // await 续体会落到线程池；统一通过 Dispatcher 切回窗口线程再更新 UI。
            await RunOnUiThreadAsync(() =>
            {
                if (_isClosed || generation != Volatile.Read(ref _generation))
                {
                    return;
                }
                _lastResult = result;
                if (result.Success)
                {
                    ApplySuccessUi(result);
                }
                else
                {
                    ApplyFailureUi(result);
                }
            });
        }
        catch (OperationCanceledException) when (_isClosed)
        {
            // 关闭窗口导致的取消安全吞掉，避免跨线程更新已关闭 UI 或产生未观察异常。
        }
        catch (OperationCanceledException)
        {
            // 用户切换语言导致的取消：继续向上传播，使旧识别任务以 Canceled 状态完成，便于调用方/测试识别。
            throw;
        }
        catch (Exception ex)
        {
            OcrRecognitionResult failure = CreateFailure(languageTag, ex.Message);
            await RunOnUiThreadAsync(() =>
            {
                if (_isClosed || generation != Volatile.Read(ref _generation))
                {
                    return;
                }
                _lastResult = failure;
                ApplyFailureUi(failure);
            });
        }
        finally
        {
            lock (_stateGate)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                }
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// 若当前不在窗口 Dispatcher 线程（例如无 SynchronizationContext 时 await 续体落到线程池），
    /// 则通过 Dispatcher.InvokeAsync 切回窗口线程执行 <paramref name="action"/>；Dispatcher 已关闭时静默忽略。
    /// </summary>
    private async Task RunOnUiThreadAsync(Action action)
    {
        if (_isClosed)
        {
            return;
        }
        Dispatcher dispatcher = Dispatcher;
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }
        try
        {
            await dispatcher.InvokeAsync(action);
        }
        catch (TaskCanceledException)
        {
            // Dispatcher 正在关闭，排队中的更新被取消：静默丢弃。
        }
        catch (OperationCanceledException)
        {
            // 同上（部分运行时以 OperationCanceledException 结束已取消的 DispatcherOperation）。
        }
        catch (InvalidOperationException)
        {
            // Dispatcher 已关闭或队列已禁用：安全降级，不再触碰已销毁的窗口。
        }
    }

    private OcrRecognitionResult CreateFailure(string? languageTag, string message)
    {
        return new OcrRecognitionResult(
            Success: false,
            Text: string.Empty,
            Lines: Array.Empty<OcrLineInfo>(),
            LanguageTag: languageTag ?? "auto",
            LanguageDisplayName: string.Empty,
            TextAngle: null,
            Elapsed: TimeSpan.Zero,
            ErrorMessage: message);
    }

    private void ApplySuccessUi(OcrRecognitionResult result)
    {
        LoadingOverlay.Visibility = Visibility.Collapsed;
        EditorTextBox.Text = result.Text ?? string.Empty;
        EditorTextBox.CaretIndex = 0;
        EditorTextBox.ScrollToHome();
        int lineCount = result.Lines?.Count ?? 0;
        int charCount = CountVisibleChars(result.Text);
        double elapsedMs = Math.Max(0, result.Elapsed.TotalMilliseconds);
        string ms = Math.Round(elapsedMs).ToString("0", CultureInfo.InvariantCulture);
        string summary = $"识别完成 · {ms} ms · {lineCount} 行 · {charCount} 字";
        SetBadge(BadgeMood.Success, summary, summary);
        SetFeedback(lineCount > 0 ? $"识别完成：{lineCount} 行 / {charCount} 字，可直接校对、复制或导出。" : "识别完成：未检测到文字。", isError: false);
        UpdateOverlayBoxes();
    }

    private void ApplyFailureUi(OcrRecognitionResult result)
    {
        LoadingOverlay.Visibility = Visibility.Collapsed;
        EditorTextBox.Text = result.Text ?? string.Empty;
        UpdateOverlayBoxes();
        string raw = string.IsNullOrWhiteSpace(result.ErrorMessage) ? "未能识别出文字" : result.ErrorMessage.Trim();
        string summary = raw.Contains("失败", StringComparison.Ordinal) ? raw : "识别失败：" + raw;
        SetBadge(BadgeMood.Error, summary, summary);
        SetFeedback(summary, isError: true);
    }

    private static int CountVisibleChars(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }
        int count = 0;
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c))
            {
                count++;
            }
        }
        return count;
    }

    // ───────────────────────── 预览与识别框 ─────────────────────────

    private void SyncOverlayCheckBox()
    {
        _suppressOverlaySync = true;
        try
        {
            bool wanted = _showOverlayBoxes;
            if (OverlayCheckBox.IsChecked != wanted)
            {
                OverlayCheckBox.IsChecked = wanted;
            }
        }
        finally
        {
            _suppressOverlaySync = false;
        }
    }

    private void OverlayCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressOverlaySync)
        {
            return;
        }
        bool wanted = OverlayCheckBox.IsChecked == true;
        if (_showOverlayBoxes == wanted)
        {
            return;
        }
        _showOverlayBoxes = wanted;
        UpdateOverlayBoxes();
    }

    private void UpdateOverlayBoxes()
    {
        OverlayCanvas.Children.Clear();
        _overlayBoxes.Clear();
        _selectedLineIndex = -1;

        OcrRecognitionResult? result = _lastResult;
        if (!_showOverlayBoxes || result is null || !result.Success || result.Lines is null)
        {
            return;
        }

        double canvasWidth = PreviewCanvasHost.Width;
        double canvasHeight = PreviewCanvasHost.Height;
        if (!(canvasWidth > 0) || !(canvasHeight > 0))
        {
            return;
        }

        Brush stroke = (Brush)FindResource("OverlayBoxStrokeBrush");
        Brush fill = (Brush)FindResource("OverlayBoxFillBrush");
        for (int i = 0; i < result.Lines.Count; i++)
        {
            OcrLineInfo? line = result.Lines[i];
            if (line is null || line.BoundingRect is null)
            {
                continue;
            }
            OcrRect box = line.BoundingRect;
            if (!double.IsFinite(box.X) || !double.IsFinite(box.Y) ||
                !double.IsFinite(box.Width) || !double.IsFinite(box.Height) ||
                box.Width <= 0 || box.Height <= 0)
            {
                continue;
            }
            double width = Math.Min(box.Width, canvasWidth);
            double height = Math.Min(box.Height, canvasHeight);
            double left = Math.Clamp(box.X, 0, Math.Max(0, canvasWidth - width));
            double top = Math.Clamp(box.Y, 0, Math.Max(0, canvasHeight - height));
            var rect = new Rectangle
            {
                Width = Math.Max(1, width),
                Height = Math.Max(1, height),
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = _overlayStrokePx,
                StrokeLineJoin = PenLineJoin.Round,
                RadiusX = 2,
                RadiusY = 2,
                Tag = i,
                Cursor = Cursors.Hand,
                ToolTip = string.IsNullOrWhiteSpace(line.Text) ? null : line.Text.Trim(),
            };
            rect.MouseLeftButtonDown += OverlayBox_MouseLeftButtonDown;
            Canvas.SetLeft(rect, left);
            Canvas.SetTop(rect, top);
            OverlayCanvas.Children.Add(rect);
            _overlayBoxes.Add(rect);
        }
    }

    private void OverlayBox_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Rectangle { Tag: int index } || _lastResult?.Lines is not { } lines ||
            index < 0 || index >= lines.Count)
        {
            return;
        }
        _selectedLineIndex = index;
        UpdateOverlaySelectionStyle();
        HighlightLineInEditor(index);
        e.Handled = true;
    }

    private void UpdateOverlaySelectionStyle()
    {
        Brush normalFill = (Brush)FindResource("OverlayBoxFillBrush");
        Brush activeFill = (Brush)FindResource("OverlayBoxActiveFillBrush");
        foreach (Rectangle rect in _overlayBoxes)
        {
            bool active = rect.Tag is int index && index == _selectedLineIndex;
            rect.Fill = active ? activeFill : normalFill;
            rect.StrokeThickness = active ? _overlayStrokePx * 1.7 : _overlayStrokePx;
            Panel.SetZIndex(rect, active ? 1 : 0);
        }
    }

    private void HighlightLineInEditor(int index)
    {
        IReadOnlyList<OcrLineInfo>? lines = _lastResult?.Lines;
        if (lines is null || index < 0 || index >= lines.Count)
        {
            return;
        }
        string target = lines[index]?.Text?.Trim() ?? string.Empty;
        if (target.Length == 0)
        {
            EditorTextBox.Focus();
            return;
        }

        string full = EditorTextBox.Text ?? string.Empty;
        (string normalizedText, int[] map) = BuildNormalizedText(full);
        if (normalizedText.Length == 0)
        {
            EditorTextBox.Focus();
            return;
        }

        int cursor = 0;
        for (int j = 0; j <= index; j++)
        {
            string needle = NormalizeForSearch(lines[j]?.Text ?? string.Empty);
            if (needle.Length == 0)
            {
                continue;
            }
            int found = normalizedText.IndexOf(needle, Math.Min(cursor, normalizedText.Length), StringComparison.Ordinal);
            if (found < 0 && j == index)
            {
                found = normalizedText.IndexOf(needle, StringComparison.Ordinal);
            }
            if (found < 0)
            {
                if (j == index)
                {
                    EditorTextBox.Focus();
                    return;
                }
                continue;
            }
            if (j == index)
            {
                int start = map[found];
                int end = map[found + needle.Length - 1];
                EditorTextBox.Select(start, Math.Max(1, end - start + 1));
                EditorTextBox.Focus();
                try
                {
                    int lineIndex = EditorTextBox.GetLineIndexFromCharacterIndex(start);
                    if (lineIndex >= 0)
                    {
                        EditorTextBox.ScrollToLine(lineIndex);
                    }
                }
                catch (ArgumentOutOfRangeException)
                {
                    // 文本与原文不完全一致时忽略滚动定位。
                }
                return;
            }
            cursor = found + needle.Length;
        }
        EditorTextBox.Focus();
    }

    private static (string Text, int[] Map) BuildNormalizedText(string source)
    {
        var builder = new StringBuilder(source.Length);
        var map = new List<int>(source.Length);
        for (int i = 0; i < source.Length; i++)
        {
            char c = source[i];
            if (char.IsWhiteSpace(c))
            {
                continue;
            }
            builder.Append(char.ToLowerInvariant(c));
            map.Add(i);
        }
        return (builder.ToString(), map.ToArray());
    }

    private static string NormalizeForSearch(string source)
    {
        if (string.IsNullOrEmpty(source))
        {
            return string.Empty;
        }
        var builder = new StringBuilder(source.Length);
        foreach (char c in source)
        {
            if (!char.IsWhiteSpace(c))
            {
                builder.Append(char.ToLowerInvariant(c));
            }
        }
        return builder.ToString();
    }

    // ───────────────────────── 复制 / 导出 / 状态 ─────────────────────────

    private void CopyTextToClipboard(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            SetFeedback("暂无可复制的文本", isError: false);
            return;
        }
        try
        {
            _exportService.CopyTextToClipboard(text, out string? error);
            if (!string.IsNullOrEmpty(error))
            {
                SetFeedback("复制失败：" + error, isError: true);
                return;
            }
            SetFeedback($"已复制 {text.Length} 字到剪贴板", isError: false);
        }
        catch (Exception ex)
        {
            SetFeedback("复制失败：" + ex.Message, isError: true);
        }
    }

    private void ExportWithDialog()
    {
        string? initialDirectory = ResolveInitialDirectory();
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出识别文本",
                Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*",
                DefaultExt = ".txt",
                AddExtension = true,
                OverwritePrompt = true,
                FileName = $"识别结果_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            };
            if (initialDirectory is not null)
            {
                dialog.InitialDirectory = initialDirectory;
            }
            bool? accepted = IsVisible ? dialog.ShowDialog(this) : dialog.ShowDialog();
            if (accepted == true)
            {
                _ = ExportTextToFile(dialog.FileName);
            }
        }
        catch (Exception ex)
        {
            SetFeedback("导出失败：" + ex.Message, isError: true);
        }
    }

    private string? ResolveInitialDirectory()
    {
        if (!string.IsNullOrEmpty(_defaultSaveDirectory))
        {
            try
            {
                if (Directory.Exists(_defaultSaveDirectory))
                {
                    return _defaultSaveDirectory;
                }
            }
            catch (Exception)
            {
                // 非法路径忽略，回退到“文档”目录。
            }
        }
        try
        {
            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return string.IsNullOrWhiteSpace(documents) ? null : documents;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void SetFeedback(string message, bool isError)
    {
        FeedbackText.Text = message;
        FeedbackText.ToolTip = string.IsNullOrEmpty(message) ? null : message;
        FeedbackText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "DangerBrush" : "TextSecondaryBrush");
    }

    private void SetBadge(BadgeMood mood, string text, string? toolTip = null)
    {
        StatusText.Text = text;
        StatusText.ToolTip = toolTip ?? text;
        string dotKey = mood switch
        {
            BadgeMood.Working => "AccentBrush",
            BadgeMood.Success => "SuccessBrush",
            BadgeMood.Error => "DangerBrush",
            _ => "TextSecondaryBrush",
        };
        StatusDot.SetResourceReference(Shape.FillProperty, dotKey);
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, mood == BadgeMood.Error ? "DangerBrush" : "TextSecondaryBrush");
    }

    // ───────────────────────── 事件处理 ─────────────────────────

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_languageListReady || _suppressLanguageChange)
        {
            return;
        }
        if (LanguageComboBox.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            _ = StartRecognition(NormalizeLanguageTag(tag));
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (modifiers == ModifierKeys.Control && e.Key == Key.S)
        {
            e.Handled = true;
            ExportWithDialog();
            return;
        }
        if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.C)
        {
            e.Handled = true;
            CopyAllText();
            return;
        }
        if (modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            e.Handled = true;
            string selected = EditorTextBox.SelectionLength > 0 ? EditorTextBox.SelectedText : string.Empty;
            if (!string.IsNullOrEmpty(selected))
            {
                CopyTextToClipboard(selected);
            }
            else
            {
                CopyAllText();
            }
        }
    }

    private void CopyButton_Click(object sender, RoutedEventArgs e) => CopyAllText();

    private void ExportButton_Click(object sender, RoutedEventArgs e) => ExportWithDialog();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
