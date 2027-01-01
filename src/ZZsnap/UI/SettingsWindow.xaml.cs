using System.Globalization;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ZZsnap.Models;
using ZZsnap.Services;
using IOPath = System.IO.Path;
using WpfColor = System.Windows.Media.Color;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfComboBox = System.Windows.Controls.ComboBox;

namespace ZZsnap.UI;

/// <summary>
/// 设置对话框：实时录制全局截图热键与全局贴图热键、保存目录/格式、取色格式与开机自启动。
/// 仅在用户点击「保存」并通过校验后写入 UpdatedSettings；取消/关闭时 UpdatedSettings 保持为 null。
/// </summary>
public partial class SettingsWindow : Window
{
    private const string AutoOcrLanguageTag = "auto";
    private static readonly int[] DefaultScrollMaxHeightPresets = { 15000, 30000, 45000, 60000 };
    private static readonly string[] ScrollMaxHeightLabels = { "15000 px", "30000 px", "45000 px", "60000 px" };
    private static readonly int[] DefaultScrollStepDelayPresets = { 160, 240, 360, 500 };
    private static readonly string[] ScrollStepDelayLabels = { "160 ms（快速）", "240 ms（均衡）", "360 ms（稳定）", "500 ms（慢速）" };

    private readonly AppSettings _original;
    private HotkeyModifiers _hotkeyModifiers;
    private int _hotkeyVirtualKey;
    private HotkeyModifiers _pinHotkeyModifiers;
    private int _pinHotkeyVirtualKey;
    private bool _isDarkTheme = true;

    /// <summary>点击「保存」后的新配置；取消或直接关闭窗口时为 null。</summary>
    public AppSettings? UpdatedSettings { get; private set; }

    /// <summary>当前设置窗口是否处于深色主题（切换外观下拉框时实时更新）。</summary>
    public bool IsDarkTheme => _isDarkTheme;

    public SettingsWindow(AppSettings currentSettings, IReadOnlyList<OcrLanguageOption>? availableOcrLanguages = null)
    {
        ArgumentNullException.ThrowIfNull(currentSettings);
        _original = currentSettings.Clone();
        _hotkeyModifiers = _original.CaptureHotkeyModifiers;
        _hotkeyVirtualKey = _original.CaptureHotkeyVirtualKey;
        _pinHotkeyModifiers = _original.PinHotkeyModifiers;
        _pinHotkeyVirtualKey = _original.PinHotkeyVirtualKey;
        InitializeComponent();
        AppIconProvider.TryApplyWindowIcon(this);
        ApplyTheme(ThemePalette.ResolveIsDark(_original.ThemeMode));
        ThemeModeComboBox.SelectionChanged += ThemeModeComboBox_SelectionChanged;
        // 窗口内容区以外的固定高度（自绘标题栏、外边距与底部操作栏）共 136 DIP；
        // 按工作区高度扣除固定开销，1080p 100% 可一屏完整展示，更小/高缩放工作区自动出现滚动条且窗口不越界。
        ContentScrollViewer.MaxHeight = Math.Max(220, SystemParameters.WorkArea.Height - 136);
        PopulateOcrLanguages(availableOcrLanguages);
        PopulateScrollOptionCombos();
        LoadFromSettings(_original);
    }

    /// <summary>
    /// 实时切换设置窗口自身的深 / 浅主题：把当前主题的全部 Token 冻结画刷写入窗口级资源，
    /// XAML 中所有 DynamicResource 绑定立即重绘，实现外观下拉框的所见即所得预览。
    /// </summary>
    public void ApplyTheme(bool isDarkTheme)
    {
        _isDarkTheme = isDarkTheme;
        ThemePalette.ApplyToResources(Resources, isDarkTheme);
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            ThemePalette.ApplyWindowChromeTheme(hwnd, isDarkTheme);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ThemePalette.ApplyWindowChromeTheme(new System.Windows.Interop.WindowInteropHelper(this).Handle, _isDarkTheme);
    }

    private void ThemeModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ThemeModeComboBox is null || !IsInitialized) return;
        AppThemeMode mode = ThemeModeComboBox.SelectedIndex switch
        {
            1 => AppThemeMode.Light,
            2 => AppThemeMode.System,
            _ => AppThemeMode.Dark
        };
        ApplyTheme(ThemePalette.ResolveIsDark(mode));
    }

    private void LoadFromSettings(AppSettings settings)
    {
        HotkeyBox.Text = FormatHotkey(_hotkeyModifiers, _hotkeyVirtualKey);
        HotkeyBox.CaretIndex = HotkeyBox.Text.Length;
        PinHotkeyBox.Text = FormatHotkey(_pinHotkeyModifiers, _pinHotkeyVirtualKey);
        PinHotkeyBox.CaretIndex = PinHotkeyBox.Text.Length;
        DirectoryTextBox.Text = settings.DefaultSaveDirectory ?? string.Empty;
        SaveFormatComboBox.SelectedIndex = settings.DefaultSaveFormat switch
        {
            SaveImageFormat.Jpeg => 1,
            SaveImageFormat.Bmp => 2,
            _ => 0
        };
        ColorFormatComboBox.SelectedIndex = settings.ColorCopyFormat == ColorCopyFormat.Rgb ? 1 : 0;
        ThemeModeComboBox.SelectedIndex = settings.ThemeMode switch
        {
            AppThemeMode.Light => 1,
            AppThemeMode.System => 2,
            _ => 0
        };
        LaunchAtStartupCheckBox.IsChecked = settings.LaunchAtStartup;
        SelectOcrLanguage(settings.OcrLanguageTag);
        SetScrollMaxHeightValue(settings.ScrollCaptureMaxHeight);
        SetScrollStepDelayValue(settings.ScrollCaptureStepDelayMs);
    }

    // ───────────────────────── OCR 与长截图选项 ─────────────────────────

    private void PopulateOcrLanguages(IReadOnlyList<OcrLanguageOption>? availableOcrLanguages)
    {
        IReadOnlyList<OcrLanguageOption> options;
        if (availableOcrLanguages is not null)
        {
            options = availableOcrLanguages;
        }
        else
        {
            try
            {
                options = new WindowsOcrService().GetAvailableLanguages() ?? Array.Empty<OcrLanguageOption>();
            }
            catch (Exception)
            {
                // 系统 OCR 语言列表不可用时仍保留「自动」，不阻断设置窗口打开。
                options = Array.Empty<OcrLanguageOption>();
            }
        }

        OcrLanguageComboBox.Items.Clear();
        OcrLanguageComboBox.Items.Add(new ComboBoxItem
        {
            Content = "自动（跟随系统语言）",
            Tag = AutoOcrLanguageTag,
            ToolTip = "自动判断图片语言；识别不准时可手动指定语言"
        });

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { AutoOcrLanguageTag };
        foreach (OcrLanguageOption option in options)
        {
            if (option is null)
            {
                continue;
            }
            string tag = option.LanguageTag?.Trim() ?? string.Empty;
            if (tag.Length == 0 || !seen.Add(tag))
            {
                continue;
            }
            string displayName = string.IsNullOrWhiteSpace(option.DisplayName) ? tag : option.DisplayName.Trim();
            OcrLanguageComboBox.Items.Add(new ComboBoxItem
            {
                Content = displayName,
                Tag = tag,
                ToolTip = tag
            });
        }
    }

    private void SelectOcrLanguage(string? languageTag)
    {
        string tag = AppSettings.NormalizeOcrLanguageTag(languageTag);
        int selectedIndex = -1;
        for (int i = 0; i < OcrLanguageComboBox.Items.Count; i++)
        {
            if (OcrLanguageComboBox.Items[i] is ComboBoxItem { Tag: string itemTag } &&
                string.Equals(itemTag, tag, StringComparison.OrdinalIgnoreCase))
            {
                selectedIndex = i;
                break;
            }
        }
        if (selectedIndex < 0)
        {
            // 当前配置的语言不在系统列表里：补一条显示项，保证保存时不丢失原配置。
            OcrLanguageComboBox.Items.Add(new ComboBoxItem
            {
                Content = tag,
                Tag = tag,
                ToolTip = tag
            });
            selectedIndex = OcrLanguageComboBox.Items.Count - 1;
        }
        OcrLanguageComboBox.SelectedIndex = selectedIndex;
    }

    private void PopulateScrollOptionCombos()
    {
        ScrollMaxHeightComboBox.Items.Clear();
        foreach (string label in ScrollMaxHeightLabels)
        {
            ScrollMaxHeightComboBox.Items.Add(label);
        }
        ScrollStepDelayComboBox.Items.Clear();
        foreach (string label in ScrollStepDelayLabels)
        {
            ScrollStepDelayComboBox.Items.Add(label);
        }
    }

    private void SetScrollMaxHeightValue(int value)
    {
        SetEditableComboValue(ScrollMaxHeightComboBox, FormatMaxHeightDisplay(value), FindPresetIndex(DefaultScrollMaxHeightPresets, value));
    }

    private void SetScrollStepDelayValue(int value)
    {
        SetEditableComboValue(ScrollStepDelayComboBox, FormatStepDelayDisplay(value), FindPresetIndex(DefaultScrollStepDelayPresets, value));
    }

    private static void SetEditableComboValue(WpfComboBox comboBox, string text, int presetIndex)
    {
        comboBox.SelectedIndex = presetIndex;
        comboBox.Text = text;
    }

    private static int FindPresetIndex(int[] presets, int value)
    {
        for (int i = 0; i < presets.Length; i++)
        {
            if (presets[i] == value)
            {
                return i;
            }
        }
        return -1;
    }

    private static string FormatMaxHeightDisplay(int value)
    {
        int index = FindPresetIndex(DefaultScrollMaxHeightPresets, value);
        return index >= 0 ? ScrollMaxHeightLabels[index] : value.ToString(CultureInfo.InvariantCulture) + " px";
    }

    private static string FormatStepDelayDisplay(int value)
    {
        int index = FindPresetIndex(DefaultScrollStepDelayPresets, value);
        return index >= 0 ? ScrollStepDelayLabels[index] : value.ToString(CultureInfo.InvariantCulture) + " ms";
    }

    private void ScrollOptionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // 选中预设项时同步可编辑文本，保证程序化选择与用户下拉选择行为一致。
        if (ReferenceEquals(sender, ScrollMaxHeightComboBox))
        {
            int index = ScrollMaxHeightComboBox.SelectedIndex;
            if (index >= 0 && index < ScrollMaxHeightLabels.Length)
            {
                ScrollMaxHeightComboBox.Text = ScrollMaxHeightLabels[index];
            }
        }
        else if (ReferenceEquals(sender, ScrollStepDelayComboBox))
        {
            int index = ScrollStepDelayComboBox.SelectedIndex;
            if (index >= 0 && index < ScrollStepDelayLabels.Length)
            {
                ScrollStepDelayComboBox.Text = ScrollStepDelayLabels[index];
            }
        }
    }

    /// <summary>
    /// 解析可编辑下拉框里的整数：支持千分位逗号、正负号、可选 px / ms 单位及「240 ms（均衡）」式备注。
    /// 超大值饱和到 int 范围，随后由调用方按业务上下限 clamp。
    /// </summary>
    private static bool TryParseSettingInteger(string? text, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        string trimmed = text.Trim().Replace(",", string.Empty);
        int index = 0;
        int sign = 1;
        if (trimmed[0] == '-' || trimmed[0] == '+')
        {
            sign = trimmed[0] == '-' ? -1 : 1;
            index = 1;
        }
        int digitStart = index;
        while (index < trimmed.Length && trimmed[index] is >= '0' and <= '9')
        {
            index++;
        }
        if (index == digitStart)
        {
            return false;
        }

        string numberPart = trimmed.Substring(digitStart, index - digitStart);
        long magnitude = long.MaxValue;
        if (long.TryParse(numberPart, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed))
        {
            magnitude = parsed;
        }
        long signedValue = sign < 0 ? -magnitude : magnitude;
        value = signedValue > int.MaxValue ? int.MaxValue : signedValue < int.MinValue ? int.MinValue : (int)signedValue;

        string suffix = trimmed.Substring(index).Trim();
        if (suffix.Length == 0)
        {
            return true;
        }
        if (!suffix.StartsWith("px", StringComparison.OrdinalIgnoreCase) &&
            !suffix.StartsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (suffix.Length > 2)
        {
            char next = suffix[2];
            if (!char.IsWhiteSpace(next) && next != '（' && next != '(')
            {
                return false;
            }
        }
        return true;
    }

    // ───────────────────────── 热键录制 ─────────────────────────

    private void HotkeyBox_PreviewKeyDown(object sender, WpfKeyEventArgs e)
        => RecordHotkeyFromKeyEvent(e, HotkeyBox, HotkeyHintText, isPinHotkey: false);

    private void PinHotkeyBox_PreviewKeyDown(object sender, WpfKeyEventArgs e)
        => RecordHotkeyFromKeyEvent(e, PinHotkeyBox, PinHotkeyHintText, isPinHotkey: true);

    /// <summary>截图/贴图共用的热键录制校验：修饰键组合，或 F1–F24 / PrintScreen 单键。</summary>
    private void RecordHotkeyFromKeyEvent(WpfKeyEventArgs e, WpfTextBox box, TextBlock hint, bool isPinHotkey)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        ModifierKeys modifiers = Keyboard.Modifiers;

        // 单独按下修饰键或系统占位键不构成热键，继续等待组合键。
        if (IsModifierKey(key) || key == Key.None || key == Key.System)
            return;

        // 保留对话框基础键：Tab 切换焦点、Enter 触发默认保存、Esc 取消。
        if (modifiers == ModifierKeys.None && (key == Key.Tab || key == Key.Enter || key == Key.Escape))
            return;

        e.Handled = true;

        HotkeyModifiers hotkeyModifiers = ToHotkeyModifiers(modifiers);
        int virtualKey = KeyInterop.VirtualKeyFromKey(key);
        if (virtualKey <= 0 || virtualKey > 0xFE)
        {
            SetHint(hint, "不支持的按键，请换一个组合键。", HintKind.Error);
            return;
        }

        if (hotkeyModifiers == HotkeyModifiers.None)
        {
            if (RequiresModifier(virtualKey))
            {
                SetHint(hint, $"「{AppSettings.FormatVirtualKey(virtualKey)}」不能单独作为全局热键，请搭配 Ctrl / Alt / Shift / Win。", HintKind.Error);
                return;
            }
            if (!IsStandaloneAllowed(virtualKey))
            {
                SetHint(hint, "该按键不适合单独注册为全局热键，请搭配修饰键或改用 F1–F24 / PrintScreen。", HintKind.Error);
                return;
            }
        }

        if (isPinHotkey)
        {
            _pinHotkeyModifiers = hotkeyModifiers;
            _pinHotkeyVirtualKey = virtualKey;
        }
        else
        {
            _hotkeyModifiers = hotkeyModifiers;
            _hotkeyVirtualKey = virtualKey;
        }
        box.Text = FormatHotkey(hotkeyModifiers, virtualKey);
        box.CaretIndex = box.Text.Length;
        ErrorText.Visibility = Visibility.Collapsed;
        SetHint(hint, $"已录制：{box.Text}（点击「保存」后生效）", HintKind.Success);
    }

    private void HotkeyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        HotkeyBox.CaretIndex = HotkeyBox.Text.Length;
        SetHint(HotkeyHintText, "正在录制：请直接按下组合键，例如 Ctrl + Alt + A、Alt + Q 或 F1…", HintKind.Info);
    }

    private void PinHotkeyBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        PinHotkeyBox.CaretIndex = PinHotkeyBox.Text.Length;
        SetHint(PinHotkeyHintText, "正在录制：请直接按下组合键，例如 Ctrl + Alt + P、Alt + Q 或 F1…", HintKind.Info);
    }

    private void HotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SetHint(HotkeyHintText, $"当前热键：{FormatHotkey(_hotkeyModifiers, _hotkeyVirtualKey)}", HintKind.Info);
    }

    private void PinHotkeyBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        SetHint(PinHotkeyHintText, $"当前贴图热键：{FormatHotkey(_pinHotkeyModifiers, _pinHotkeyVirtualKey)}", HintKind.Info);
    }

    private void ResetHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        _hotkeyModifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt;
        _hotkeyVirtualKey = 0x41;
        HotkeyBox.Text = FormatHotkey(_hotkeyModifiers, _hotkeyVirtualKey);
        HotkeyBox.CaretIndex = HotkeyBox.Text.Length;
        ErrorText.Visibility = Visibility.Collapsed;
        HotkeyBox.Focus();
        SetHint(HotkeyHintText, "已恢复默认热键：Ctrl + Alt + A（点击「保存」后生效）", HintKind.Success);
    }

    private void ResetPinHotkeyButton_Click(object sender, RoutedEventArgs e)
    {
        _pinHotkeyModifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt;
        _pinHotkeyVirtualKey = 0x50;
        PinHotkeyBox.Text = FormatHotkey(_pinHotkeyModifiers, _pinHotkeyVirtualKey);
        PinHotkeyBox.CaretIndex = PinHotkeyBox.Text.Length;
        ErrorText.Visibility = Visibility.Collapsed;
        PinHotkeyBox.Focus();
        SetHint(PinHotkeyHintText, "已恢复默认贴图热键：Ctrl + Alt + P（点击「保存」后生效）", HintKind.Success);
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LeftShift or Key.RightShift or
        Key.LWin or Key.RWin;

    private static HotkeyModifiers ToHotkeyModifiers(ModifierKeys modifiers)
    {
        HotkeyModifiers result = HotkeyModifiers.None;
        if ((modifiers & ModifierKeys.Control) != 0) result |= HotkeyModifiers.Control;
        if ((modifiers & ModifierKeys.Alt) != 0) result |= HotkeyModifiers.Alt;
        if ((modifiers & ModifierKeys.Shift) != 0) result |= HotkeyModifiers.Shift;
        if ((modifiers & ModifierKeys.Windows) != 0) result |= HotkeyModifiers.Win;
        return result;
    }

    private static bool RequiresModifier(int virtualKey) =>
        (virtualKey >= 0x30 && virtualKey <= 0x5A) ||
        (virtualKey >= 0x60 && virtualKey <= 0x6F) ||
        virtualKey == 0x20;

    private static bool IsStandaloneAllowed(int virtualKey) =>
        (virtualKey >= 0x70 && virtualKey <= 0x87) || // F1–F24
        virtualKey == 0x2C;                            // PrintScreen

    private static string FormatHotkey(HotkeyModifiers modifiers, int virtualKey)
        => AppSettings.FormatHotkeyDisplayString(modifiers, virtualKey);

    // ───────────────────────── 保存目录 ─────────────────────────

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择默认保存目录",
                Multiselect = false
            };
            string current = (DirectoryTextBox.Text ?? string.Empty).Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
                dialog.InitialDirectory = current;

            if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                DirectoryTextBox.Text = dialog.FolderName;
                ErrorText.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            ShowError("打开目录选择器失败：" + ex.Message);
        }
    }

    // ───────────────────────── 窗口拖动 / 取消 / 保存 ─────────────────────────

    private void TitleBar_MouseLeftButtonDown(object sender, WpfMouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ClickCount == 2) return;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标按键提前释放时忽略。
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        UpdatedSettings = null;
        CloseWithDialogResult(false);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        string rawDirectory = (DirectoryTextBox.Text ?? string.Empty).Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(rawDirectory))
        {
            ShowError("请填写默认保存目录。");
            DirectoryTextBox.Focus();
            return;
        }

        string directory;
        try
        {
            rawDirectory = Environment.ExpandEnvironmentVariables(rawDirectory);
            directory = IOPath.GetFullPath(rawDirectory);
            if (File.Exists(directory))
            {
                ShowError("默认保存目录指向了一个已存在的文件，请选择文件夹。");
                DirectoryTextBox.Focus();
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            ShowError("默认保存目录无效：" + ex.Message);
            DirectoryTextBox.Focus();
            return;
        }

        if (_hotkeyVirtualKey <= 0 || _hotkeyVirtualKey > 0xFE)
        {
            ShowError("请先录制一个有效的全局截图热键。");
            HotkeyBox.Focus();
            return;
        }

        if (_hotkeyModifiers == HotkeyModifiers.None && !IsStandaloneAllowed(_hotkeyVirtualKey))
        {
            ShowError("全局热键过于简单：请搭配 Ctrl / Alt / Shift / Win，或使用 F1–F24 / PrintScreen。");
            HotkeyBox.Focus();
            return;
        }

        if (_pinHotkeyVirtualKey <= 0 || _pinHotkeyVirtualKey > 0xFE)
        {
            ShowError("请先录制一个有效的全局贴图热键。");
            PinHotkeyBox.Focus();
            return;
        }

        if (_pinHotkeyModifiers == HotkeyModifiers.None && !IsStandaloneAllowed(_pinHotkeyVirtualKey))
        {
            ShowError("全局贴图热键过于简单：请搭配 Ctrl / Alt / Shift / Win，或使用 F1–F24 / PrintScreen。");
            PinHotkeyBox.Focus();
            return;
        }

        if (_hotkeyModifiers == _pinHotkeyModifiers && _hotkeyVirtualKey == _pinHotkeyVirtualKey)
        {
            string conflictMessage = $"截图热键与贴图热键不能相同（都是 {FormatHotkey(_hotkeyModifiers, _hotkeyVirtualKey)}），请修改其中一个。";
            ShowError(conflictMessage);
            PinHotkeyBox.Focus();
            SetHint(PinHotkeyHintText, conflictMessage, HintKind.Error);
            return;
        }

        string maxHeightText = ScrollMaxHeightComboBox.Text;
        if (string.IsNullOrWhiteSpace(maxHeightText) &&
            ScrollMaxHeightComboBox.SelectedIndex >= 0 &&
            ScrollMaxHeightComboBox.SelectedIndex < ScrollMaxHeightLabels.Length)
        {
            maxHeightText = ScrollMaxHeightLabels[ScrollMaxHeightComboBox.SelectedIndex];
        }
        if (!TryParseSettingInteger(maxHeightText, out int rawMaxHeight))
        {
            ShowError("长截图最大高度请输入合法整数（范围 2000–60000 px）。");
            ScrollMaxHeightComboBox.Focus();
            return;
        }
        int scrollCaptureMaxHeight = Math.Clamp(rawMaxHeight, 2000, 60000);

        string stepDelayText = ScrollStepDelayComboBox.Text;
        if (string.IsNullOrWhiteSpace(stepDelayText) &&
            ScrollStepDelayComboBox.SelectedIndex >= 0 &&
            ScrollStepDelayComboBox.SelectedIndex < ScrollStepDelayLabels.Length)
        {
            stepDelayText = ScrollStepDelayLabels[ScrollStepDelayComboBox.SelectedIndex];
        }
        if (!TryParseSettingInteger(stepDelayText, out int rawStepDelay))
        {
            ShowError("滚动步进间隔请输入合法整数（范围 80–1000 ms）。");
            ScrollStepDelayComboBox.Focus();
            return;
        }
        int scrollCaptureStepDelayMs = Math.Clamp(rawStepDelay, 80, 1000);

        string ocrLanguageTag = AutoOcrLanguageTag;
        if (OcrLanguageComboBox.SelectedItem is ComboBoxItem { Tag: string selectedLanguageTag } &&
            !string.IsNullOrWhiteSpace(selectedLanguageTag))
        {
            ocrLanguageTag = selectedLanguageTag.Trim();
        }

        SaveImageFormat saveFormat = SaveFormatComboBox.SelectedIndex switch
        {
            1 => SaveImageFormat.Jpeg,
            2 => SaveImageFormat.Bmp,
            _ => SaveImageFormat.Png
        };
        ColorCopyFormat colorFormat = ColorFormatComboBox.SelectedIndex == 1 ? ColorCopyFormat.Rgb : ColorCopyFormat.Hex;
        AppThemeMode themeMode = ThemeModeComboBox.SelectedIndex switch
        {
            1 => AppThemeMode.Light,
            2 => AppThemeMode.System,
            _ => AppThemeMode.Dark
        };

        UpdatedSettings = new AppSettings
        {
            CaptureHotkeyModifiers = _hotkeyModifiers,
            CaptureHotkeyVirtualKey = _hotkeyVirtualKey,
            PinHotkeyModifiers = _pinHotkeyModifiers,
            PinHotkeyVirtualKey = _pinHotkeyVirtualKey,
            DefaultSaveDirectory = directory,
            DefaultSaveFormat = saveFormat,
            ColorCopyFormat = colorFormat,
            ThemeMode = themeMode,
            LaunchAtStartup = LaunchAtStartupCheckBox.IsChecked == true,
            OcrLanguageTag = ocrLanguageTag,
            ScrollCaptureMaxHeight = scrollCaptureMaxHeight,
            ScrollCaptureStepDelayMs = scrollCaptureStepDelayMs
        };
        CloseWithDialogResult(true);
    }

    private void CloseWithDialogResult(bool result)
    {
        try
        {
            DialogResult = result;
        }
        catch (InvalidOperationException)
        {
            // 非模态显示（Show 而非 ShowDialog）时 DialogResult 不可写，直接关闭。
            Close();
        }
    }

    // ───────────────────────── 提示辅助 ─────────────────────────

    private enum HintKind
    {
        Info,
        Success,
        Error
    }

    private static void SetHint(TextBlock target, string message, HintKind kind)
    {
        target.Text = message;
        string resourceKey = kind switch
        {
            HintKind.Success => "SuccessBrush",
            HintKind.Error => "DangerBrush",
            _ => "TextSecondaryBrush"
        };
        target.SetResourceReference(TextBlock.ForegroundProperty, resourceKey);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
