using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;
using ZZsnap.Models;
using MediaColor = System.Windows.Media.Color;

namespace ZZsnap.UI;

/// <summary>
/// 方案 A · 精密仪器 / 光学工具风 的只读调色板快照（Dark 冷炭灰分层，Light 清冷工程纸感）。
/// 所有窗口、贴图悬停条与 Direct2D 渲染器都从这里取色，禁止再散落硬编码色值。
/// </summary>
public readonly struct ThemeTokens
{
    public bool IsDark { get; init; }
    public MediaColor WindowBackdrop { get; init; }
    public MediaColor SurfacePrimary { get; init; }
    public MediaColor OverlaySurface { get; init; }
    public MediaColor SurfaceSecondary { get; init; }
    public MediaColor SurfaceElevated { get; init; }
    public MediaColor SurfaceHover { get; init; }
    public MediaColor SurfacePressed { get; init; }
    public MediaColor BorderSubtle { get; init; }
    public MediaColor OverlayBorder { get; init; }
    public MediaColor BorderStrong { get; init; }
    public MediaColor Divider { get; init; }
    public MediaColor TextPrimary { get; init; }
    public MediaColor TextSecondary { get; init; }
    public MediaColor TextMuted { get; init; }
    public MediaColor Accent { get; init; }
    public MediaColor AccentHover { get; init; }
    public MediaColor AccentPressed { get; init; }
    public MediaColor AccentSubtle { get; init; }
    public MediaColor AccentBorder { get; init; }
    public MediaColor AccentOnFill { get; init; }
    public MediaColor Success { get; init; }
    public MediaColor Warning { get; init; }
    public MediaColor Danger { get; init; }
    public MediaColor DangerHoverBg { get; init; }
    public MediaColor SelectionBorder { get; init; }
    public MediaColor MaskDim { get; init; }
}

/// <summary>
/// 全局 Design Token 中心：解析主题、生成冻结画刷写入资源字典、统一下发 Win32 窗口外观（暗色标题栏 / 圆角 / 边框色）。
/// </summary>
public static class ThemePalette
{
    public const int DwmwaUseImmersiveDarkMode = 20;
    public const int DwmwaWindowCornerPreference = 33;
    public const int DwmwaBorderColor = 34;
    private const int DwmwcpRound = 2;

    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private static readonly ThemeTokens Dark = new()
    {
        IsDark = true,
        WindowBackdrop = C(0xFF, 0x13, 0x15, 0x19),
        SurfacePrimary = C(0xFF, 0x1A, 0x1D, 0x23),
        OverlaySurface = C(0xF5, 0x1A, 0x1D, 0x23),
        SurfaceSecondary = C(0xFF, 0x22, 0x26, 0x2E),
        SurfaceElevated = C(0xFF, 0x28, 0x2D, 0x37),
        SurfaceHover = C(0xFF, 0x2F, 0x35, 0x42),
        SurfacePressed = C(0xFF, 0x38, 0x40, 0x50),
        BorderSubtle = C(0xFF, 0x2E, 0x34, 0x40),
        OverlayBorder = C(0x4D, 0xA8, 0xB5, 0xCC),
        BorderStrong = C(0xFF, 0x3E, 0x46, 0x56),
        Divider = C(0xFF, 0x2D, 0x33, 0x3E),
        TextPrimary = C(0xFF, 0xF0, 0xF2, 0xF6),
        TextSecondary = C(0xFF, 0x98, 0xA2, 0xB3),
        TextMuted = C(0xFF, 0x6B, 0x74, 0x85),
        Accent = C(0xFF, 0x2F, 0x6F, 0xED),
        AccentHover = C(0xFF, 0x41, 0x7D, 0xF2),
        AccentPressed = C(0xFF, 0x24, 0x5C, 0xD4),
        AccentSubtle = C(0x26, 0x2F, 0x6F, 0xED),
        AccentBorder = C(0xFF, 0x52, 0x88, 0xF5),
        AccentOnFill = C(0xFF, 0xFF, 0xFF, 0xFF),
        Success = C(0xFF, 0x27, 0xA8, 0x6A),
        Warning = C(0xFF, 0xD4, 0x8A, 0x28),
        Danger = C(0xFF, 0xE0, 0x4B, 0x4B),
        DangerHoverBg = C(0x2E, 0xE0, 0x4B, 0x4B),
        SelectionBorder = C(0xFF, 0x3B, 0x82, 0xF6),
        MaskDim = C(0x78, 0x0C, 0x0F, 0x14),
    };

    private static readonly ThemeTokens Light = new()
    {
        IsDark = false,
        WindowBackdrop = C(0xFF, 0xF4, 0xF5, 0xF7),
        SurfacePrimary = C(0xFF, 0xFF, 0xFF, 0xFF),
        OverlaySurface = C(0xF7, 0xFF, 0xFF, 0xFF),
        SurfaceSecondary = C(0xFF, 0xF0, 0xF2, 0xF5),
        SurfaceElevated = C(0xFF, 0xE9, 0xEC, 0xF1),
        SurfaceHover = C(0xFF, 0xE4, 0xE8, 0xEF),
        SurfacePressed = C(0xFF, 0xD8, 0xDE, 0xE8),
        BorderSubtle = C(0xFF, 0xD5, 0xDC, 0xE6),
        OverlayBorder = C(0xFF, 0xD0, 0xD7, 0xE2),
        BorderStrong = C(0xFF, 0xBE, 0xC7, 0xD5),
        Divider = C(0xFF, 0xE2, 0xE6, 0xEE),
        TextPrimary = C(0xFF, 0x17, 0x1A, 0x21),
        TextSecondary = C(0xFF, 0x5C, 0x66, 0x78),
        TextMuted = C(0xFF, 0x87, 0x92, 0xA4),
        Accent = C(0xFF, 0x25, 0x63, 0xEB),
        AccentHover = C(0xFF, 0x1D, 0x4E, 0xD8),
        AccentPressed = C(0xFF, 0x1E, 0x40, 0xAF),
        AccentSubtle = C(0x1A, 0x25, 0x63, 0xEB),
        AccentBorder = C(0xFF, 0x3B, 0x82, 0xF6),
        AccentOnFill = C(0xFF, 0xFF, 0xFF, 0xFF),
        Success = C(0xFF, 0x1D, 0x8F, 0x5A),
        Warning = C(0xFF, 0xC2, 0x78, 0x1A),
        Danger = C(0xFF, 0xD6, 0x3B, 0x3B),
        DangerHoverBg = C(0x1E, 0xD6, 0x3B, 0x3B),
        SelectionBorder = C(0xFF, 0x25, 0x63, 0xEB),
        MaskDim = C(0x66, 0x0E, 0x12, 0x18),
    };

    private static MediaColor C(byte a, byte r, byte g, byte b) => MediaColor.FromArgb(a, r, g, b);

    /// <summary>返回指定主题的只读调色板快照。</summary>
    public static ThemeTokens Get(bool isDark) => isDark ? Dark : Light;

    /// <summary>
    /// 解析 AppThemeMode：Dark→深色、Light→浅色、System→读取注册表 AppsUseLightTheme（0=深色）；读取失败默认深色。
    /// </summary>
    public static bool ResolveIsDark(AppThemeMode mode)
    {
        if (mode == AppThemeMode.Dark) return true;
        if (mode == AppThemeMode.Light) return false;
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath, writable: false);
            if (key is not null && key.GetValue(AppsUseLightThemeValue) is int light)
                return light == 0;
        }
        catch
        {
            // 注册表不可读时回落默认深色主题。
        }
        return true;
    }

    /// <summary>
    /// 把当前主题的全部 Token 画刷（冻结）写入资源字典：标准 Token 名 + "Brush" 后缀，以及各窗口历史别名键。
    /// 资源字典可以是 Application.Current.Resources（全局热切换）或窗口级 Resources。
    /// </summary>
    public static void ApplyToResources(ResourceDictionary resources, bool isDark)
    {
        if (resources is null) return;
        ThemeTokens t = Get(isDark);

        // 1) 标准 Token：颜色键与 <Name>Brush 键。
        SetColor(resources, nameof(ThemeTokens.WindowBackdrop), t.WindowBackdrop);
        SetColor(resources, nameof(ThemeTokens.SurfacePrimary), t.SurfacePrimary);
        SetColor(resources, nameof(ThemeTokens.OverlaySurface), t.OverlaySurface);
        SetColor(resources, nameof(ThemeTokens.SurfaceSecondary), t.SurfaceSecondary);
        SetColor(resources, nameof(ThemeTokens.SurfaceElevated), t.SurfaceElevated);
        SetColor(resources, nameof(ThemeTokens.SurfaceHover), t.SurfaceHover);
        SetColor(resources, nameof(ThemeTokens.SurfacePressed), t.SurfacePressed);
        SetColor(resources, nameof(ThemeTokens.BorderSubtle), t.BorderSubtle);
        SetColor(resources, nameof(ThemeTokens.OverlayBorder), t.OverlayBorder);
        SetColor(resources, nameof(ThemeTokens.BorderStrong), t.BorderStrong);
        SetColor(resources, nameof(ThemeTokens.Divider), t.Divider);
        SetColor(resources, nameof(ThemeTokens.TextPrimary), t.TextPrimary);
        SetColor(resources, nameof(ThemeTokens.TextSecondary), t.TextSecondary);
        SetColor(resources, nameof(ThemeTokens.TextMuted), t.TextMuted);
        SetColor(resources, nameof(ThemeTokens.Accent), t.Accent);
        SetColor(resources, nameof(ThemeTokens.AccentHover), t.AccentHover);
        SetColor(resources, nameof(ThemeTokens.AccentPressed), t.AccentPressed);
        SetColor(resources, nameof(ThemeTokens.AccentSubtle), t.AccentSubtle);
        SetColor(resources, nameof(ThemeTokens.AccentBorder), t.AccentBorder);
        SetColor(resources, nameof(ThemeTokens.AccentOnFill), t.AccentOnFill);
        SetColor(resources, nameof(ThemeTokens.Success), t.Success);
        SetColor(resources, nameof(ThemeTokens.Warning), t.Warning);
        SetColor(resources, nameof(ThemeTokens.Danger), t.Danger);
        SetColor(resources, nameof(ThemeTokens.DangerHoverBg), t.DangerHoverBg);
        SetColor(resources, nameof(ThemeTokens.SelectionBorder), t.SelectionBorder);
        SetColor(resources, nameof(ThemeTokens.MaskDim), t.MaskDim);

        // 2) 历史别名键（窗口模板与测试挂钩等宽绑定，保持兼容）。
        SetBrush(resources, "WindowBackgroundBrush", t.WindowBackdrop);
        SetBrush(resources, "SurfaceBrush", t.SurfacePrimary);
        SetBrush(resources, "BorderBrush", t.BorderSubtle);
        SetBrush(resources, "InputBackgroundBrush", t.SurfacePrimary);
        SetBrush(resources, "ButtonHoverBrush", t.SurfaceHover);
        SetBrush(resources, "FieldBorderBrush", t.BorderSubtle);
        SetBrush(resources, "SeparatorBrush", t.Divider);
        SetBrush(resources, "BadgeBackgroundBrush", t.SurfaceElevated);
        SetBrush(resources, "ImageBackdropBrush", t.WindowBackdrop);
        SetBrush(resources, "PreviewBackdropBrush", t.SurfaceSecondary);
        SetBrush(resources, "OverlayBoxStrokeBrush", t.AccentBorder);
        SetBrush(resources, "OverlayBoxFillBrush", t.AccentSubtle);
        SetBrush(resources, "OverlayBoxActiveFillBrush", MediaColor.FromArgb(0x59, t.Accent.R, t.Accent.G, t.Accent.B));
        SetBrush(resources, "ManualBrush", t.Warning);
        SetBrush(resources, "BarBackgroundBrush", t.OverlaySurface);
        SetBrush(resources, "BarBorderBrush", t.OverlayBorder);
        SetBrush(resources, "IconBrush", t.TextPrimary);
        SetBrush(resources, "DividerBrush", t.Divider);
        SetBrush(resources, "HoverPillBrush", t.SurfaceHover);
        SetBrush(resources, "PressedPillBrush", t.SurfacePressed);
        SetBrush(resources, "AccentTintBrush", t.AccentSubtle);
        SetBrush(resources, "ColorDotStrokeBrush", isDark ? C(0x4D, 0xFF, 0xFF, 0xFF) : C(0x33, 0x17, 0x1A, 0x21));
    }

    private static void SetColor(ResourceDictionary resources, string name, MediaColor color)
    {
        SetBrush(resources, name + "Brush", color);
    }

    private static void SetBrush(ResourceDictionary resources, string key, MediaColor color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    /// <summary>
    /// 统一下发 Win32 窗口外观：DWMWA_USE_IMMERSIVE_DARK_MODE(20) / DWMWA_WINDOW_CORNER_PREFERENCE(33) / DWMWA_BORDER_COLOR(34)。
    /// 任何失败（旧系统、无效句柄）都静默忽略，不影响窗口正常显示。
    /// </summary>
    public static void ApplyWindowChromeTheme(IntPtr hwnd, bool isDark)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            int corner = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));
            ThemeTokens t = Get(isDark);
            MediaColor border = t.BorderStrong;
            // COLORREF = 0x00BBGGRR
            int colorRef = (border.R) | (border.G << 8) | (border.B << 16);
            _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref colorRef, sizeof(int));
        }
        catch
        {
            // 静默忽略：窗口外观增强失败不影响功能。
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
