using System.IO;
using Microsoft.Win32;

namespace QQSnap.Models;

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
        "QQSnap");
    public SaveImageFormat DefaultSaveFormat { get; set; } = SaveImageFormat.Png;
    public ColorCopyFormat ColorCopyFormat { get; set; } = ColorCopyFormat.Hex;
    public bool LaunchAtStartup { get; set; } = false;
    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.Dark;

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
        ThemeMode = ThemeMode
    };
}
