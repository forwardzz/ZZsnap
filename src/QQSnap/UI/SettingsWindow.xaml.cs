using System.Globalization;
using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QQSnap.Models;
using IOPath = System.IO.Path;
using WpfColor = System.Windows.Media.Color;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;
using WpfMouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace QQSnap.UI;

/// <summary>
/// 设置对话框：实时录制全局截图热键与全局贴图热键、保存目录/格式、取色格式与开机自启动。
/// 仅在用户点击「保存」并通过校验后写入 UpdatedSettings；取消/关闭时 UpdatedSettings 保持为 null。
/// </summary>
public partial class SettingsWindow : Window
{
    private static readonly SolidColorBrush HintInfoBrush = new(WpfColor.FromRgb(0x6B, 0x72, 0x80));
    private static readonly SolidColorBrush HintSuccessBrush = new(WpfColor.FromRgb(0x0B, 0x8F, 0xC5));
    private static readonly SolidColorBrush HintErrorBrush = new(WpfColor.FromRgb(0xE5, 0x48, 0x4D));

    private readonly AppSettings _original;
    private HotkeyModifiers _hotkeyModifiers;
    private int _hotkeyVirtualKey;
    private HotkeyModifiers _pinHotkeyModifiers;
    private int _pinHotkeyVirtualKey;

    /// <summary>点击「保存」后的新配置；取消或直接关闭窗口时为 null。</summary>
    public AppSettings? UpdatedSettings { get; private set; }

    public SettingsWindow(AppSettings currentSettings)
    {
        ArgumentNullException.ThrowIfNull(currentSettings);
        _original = currentSettings.Clone();
        _hotkeyModifiers = _original.CaptureHotkeyModifiers;
        _hotkeyVirtualKey = _original.CaptureHotkeyVirtualKey;
        _pinHotkeyModifiers = _original.PinHotkeyModifiers;
        _pinHotkeyVirtualKey = _original.PinHotkeyVirtualKey;
        InitializeComponent();
        LoadFromSettings(_original);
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
            LaunchAtStartup = LaunchAtStartupCheckBox.IsChecked == true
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
        target.Foreground = kind switch
        {
            HintKind.Success => HintSuccessBrush,
            HintKind.Error => HintErrorBrush,
            _ => HintInfoBrush
        };
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}