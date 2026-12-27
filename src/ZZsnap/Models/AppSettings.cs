using System.IO;
using Microsoft.Win32;

namespace ZZsnap.Models;

[Flags]
public enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008
}

public enum SaveImageFormat
{
    Png,
    Jpeg,
    Bmp
}

public enum ColorCopyFormat
{
    Hex,
    Rgb
}

public enum AppThemeMode
{
    Dark,
    Light,
    System
}

public sealed class AppSettings
{
    public HotkeyModifiers CaptureHotkeyModifiers { get; set; } = HotkeyModifiers.Control | HotkeyModifiers.Alt;
    public int CaptureHotkeyVirtualKey { get; set; } = 0x41; // 'A'
    public HotkeyModifiers PinHotkeyModifiers { get; set; } = HotkeyModifiers.Control | HotkeyModifiers.Alt;
    public int PinHotkeyVirtualKey { get; set; } = 0x50; // 'P'
    public string DefaultSaveDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        "ZZsnap");
    public SaveImageFormat DefaultSaveFormat { get; set; } = SaveImageFormat.Png;
    public ColorCopyFormat ColorCopyFormat { get; set; } = ColorCopyFormat.Hex;
    public bool LaunchAtStartup { get; set; } = false;
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Dark;

    private const int MinScrollCaptureMaxHeight = 2000;
    private const int MaxScrollCaptureMaxHeight = 60000;
    private const int MinScrollCaptureStepDelayMs = 80;
    private const int MaxScrollCaptureStepDelayMs = 1000;
    private string _ocrLanguageTag = "auto";
    private int _scrollCaptureMaxHeight = 30000;
    private int _scrollCaptureStepDelayMs = 240;

    /// <summary>OCR 语言标签（BCP-47，如 zh-CN / en-US）；"auto" 表示自动检测，空白或 null 归一为 "auto"。</summary>
    public string OcrLanguageTag
    {
        get => _ocrLanguageTag;
        set => _ocrLanguageTag = NormalizeOcrLanguageTag(value);
    }

    /// <summary>垂直滚动长截图允许的最大像素高度，合法区间 [2000, 60000]，默认 30000。</summary>
    public int ScrollCaptureMaxHeight
    {
        get => _scrollCaptureMaxHeight;
        set => _scrollCaptureMaxHeight = Math.Clamp(value, MinScrollCaptureMaxHeight, MaxScrollCaptureMaxHeight);
    }

    /// <summary>自动滚动每一步之间的延迟毫秒数，合法区间 [80, 1000]，默认 240。</summary>
    public int ScrollCaptureStepDelayMs
    {
        get => _scrollCaptureStepDelayMs;
        set => _scrollCaptureStepDelayMs = Math.Clamp(value, MinScrollCaptureStepDelayMs, MaxScrollCaptureStepDelayMs);
    }

    /// <summary>把可能来自旧版/手改 JSON 的 OCR 语言标签归一为安全值；空白回退 "auto"。</summary>
    public static string NormalizeOcrLanguageTag(string? languageTag)
    {
        if (string.IsNullOrWhiteSpace(languageTag))
            return "auto";
        string trimmed = languageTag.Trim();
        return trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase) ? "auto" : trimmed;
    }

    /// <summary>规范化全部新增滚动截图/OCR 配置，使绕过 setter 或旧版 JSON 的场景也落回安全区间。</summary>
    public void Normalize()
    {
        _ocrLanguageTag = NormalizeOcrLanguageTag(_ocrLanguageTag);
        _scrollCaptureMaxHeight = Math.Clamp(_scrollCaptureMaxHeight, MinScrollCaptureMaxHeight, MaxScrollCaptureMaxHeight);
        _scrollCaptureStepDelayMs = Math.Clamp(_scrollCaptureStepDelayMs, MinScrollCaptureStepDelayMs, MaxScrollCaptureStepDelayMs);
    }

    public string GetHotkeyDisplayString() =>
        FormatHotkeyDisplayString(CaptureHotkeyModifiers, CaptureHotkeyVirtualKey);

    public string GetPinHotkeyDisplayString() =>
        FormatHotkeyDisplayString(PinHotkeyModifiers, PinHotkeyVirtualKey);

    public static string FormatHotkeyDisplayString(HotkeyModifiers modifiers, int virtualKey)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(FormatVirtualKey(virtualKey));
        return string.Join(" + ", parts);
    }

    public static string FormatVirtualKey(int vk)
    {
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        if (vk >= 0x70 && vk <= 0x87) return $"F{vk - 0x6F}";
        return vk switch
        {
            0x2C => "PrintScreen",
            0x20 => "Space",
            0x09 => "Tab",
            _ => $"VK_{vk:X2}"
        };
    }

    /// <summary>
    /// 解析主题模式对应的明暗状态：Dark 恒为深色，Light 恒为浅色；
    /// System 读取 HKCU 个性化注册表 AppsUseLightTheme（DWORD 0 = 深色，非 0 = 浅色），
    /// 键不存在、值类型异常或读取异常时安全回退为深色。
    /// </summary>
    public static bool ResolveIsDarkTheme(AppThemeMode mode)
    {
        switch (mode)
        {
            case AppThemeMode.Dark:
                return true;
            case AppThemeMode.Light:
                return false;
            case AppThemeMode.System:
                break;
            default:
                return true;
        }

        try
        {
            using RegistryKey? personalizeKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                writable: false);
            object? value = personalizeKey?.GetValue("AppsUseLightTheme");
            return value switch
            {
                int intValue => intValue == 0,
                long longValue => longValue == 0,
                byte[] bytes when bytes.Length >= 4 => BitConverter.ToInt32(bytes, 0) == 0,
                _ => true
            };
        }
        catch (Exception)
        {
            return true;
        }
    }

    public AppSettings Clone() => new()
    {
        CaptureHotkeyModifiers = CaptureHotkeyModifiers,
        CaptureHotkeyVirtualKey = CaptureHotkeyVirtualKey,
        PinHotkeyModifiers = PinHotkeyModifiers,
        PinHotkeyVirtualKey = PinHotkeyVirtualKey,
        DefaultSaveDirectory = DefaultSaveDirectory,
        DefaultSaveFormat = DefaultSaveFormat,
        ColorCopyFormat = ColorCopyFormat,
        LaunchAtStartup = LaunchAtStartup,
        ThemeMode = ThemeMode,
        OcrLanguageTag = OcrLanguageTag,
        ScrollCaptureMaxHeight = ScrollCaptureMaxHeight,
        ScrollCaptureStepDelayMs = ScrollCaptureStepDelayMs
    };
}
