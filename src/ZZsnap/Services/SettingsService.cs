using System.IO;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using ZZsnap.Models;
using IOPath = System.IO.Path;

namespace ZZsnap.Services;

/// <summary>
/// 基于 %AppData%\ZZsnap\settings.json 的配置持久化服务。
/// 读取永不因缺失/损坏文件抛异常；写入采用临时文件替换，避免半截 JSON。
/// </summary>
public sealed class SettingsService : ISettingsService
{
    private const string RunRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "ZZsnap";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();
    private readonly string _settingsPath;

    public SettingsService(string? customSettingsPath = null)
    {
        _settingsPath = string.IsNullOrWhiteSpace(customSettingsPath)
            ? GetDefaultSettingsPath()
            : customSettingsPath;
    }

    public AppSettings Current { get; private set; } = new();

    /// <summary>当前实例使用的配置文件完整路径（便于诊断与测试）。</summary>
    public string SettingsFilePath => _settingsPath;

    public static string GetDefaultSettingsPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
            appData = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return IOPath.Combine(appData, "ZZsnap", "settings.json");
    }

    public AppSettings Load()
    {
        AppSettings fallback = new();
        try
        {
            if (!File.Exists(_settingsPath))
            {
                Current = fallback;
                return Current.Clone();
            }

            string json = File.ReadAllText(_settingsPath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                Current = fallback;
                return Current.Clone();
            }

            AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            Current = parsed is null ? fallback : Normalize(parsed);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 文件损坏、无权限、路径非法或字段类型不匹配：安全回退默认值，不覆盖用户文件。
            Current = fallback;
        }

        return Current.Clone();
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        AppSettings normalized = Normalize(settings.Clone());
        string? directory = IOPath.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string json = JsonSerializer.Serialize(normalized, SerializerOptions);
        string tempPath = _settingsPath + ".tmp";
        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
            File.Move(tempPath, _settingsPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // 清理临时文件失败不覆盖原始写入结果。
            }
        }

        Current = normalized;
    }

    public void ApplyLaunchAtStartup(bool enable)
    {
        try
        {
            using RegistryKey? runKey = Registry.CurrentUser.CreateSubKey(RunRegistrySubKey, writable: true);
            if (runKey is null) return;

            if (enable)
            {
                string? processPath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(processPath)) return;
                runKey.SetValue(RunValueName, $"\"{processPath}\"", RegistryValueKind.String);
            }
            else
            {
                runKey.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException or IOException or InvalidOperationException or ObjectDisposedException)
        {
            // 受控终端/组策略禁止写 HKCU Run 时静默忽略，配置保存本身不受影响。
        }
        catch (Exception)
        {
            // 注册表异常不得导致截图工具崩溃。
        }
    }

    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    /// <summary>对反序列化或外部传入的配置做边界收口，杜绝裸字母/空格等危险全局热键。</summary>
    private static AppSettings Normalize(AppSettings source)
    {
        var defaults = new AppSettings();

        const HotkeyModifiers validModifiers = HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift | HotkeyModifiers.Win;
        source.CaptureHotkeyModifiers &= validModifiers;
        if (source.CaptureHotkeyVirtualKey <= 0 || source.CaptureHotkeyVirtualKey > 0xFE)
        {
            source.CaptureHotkeyVirtualKey = defaults.CaptureHotkeyVirtualKey;
            source.CaptureHotkeyModifiers = defaults.CaptureHotkeyModifiers;
        }
        else if (source.CaptureHotkeyModifiers == HotkeyModifiers.None && RequiresModifier(source.CaptureHotkeyVirtualKey))
        {
            source.CaptureHotkeyModifiers = defaults.CaptureHotkeyModifiers;
            source.CaptureHotkeyVirtualKey = defaults.CaptureHotkeyVirtualKey;
        }

        // 全局贴图热键：旧版 settings.json 无此字段时由属性初始值平滑回退到 Ctrl + Alt + P。
        source.PinHotkeyModifiers &= validModifiers;
        if (source.PinHotkeyVirtualKey <= 0 || source.PinHotkeyVirtualKey > 0xFE)
        {
            source.PinHotkeyModifiers = defaults.PinHotkeyModifiers;
            source.PinHotkeyVirtualKey = defaults.PinHotkeyVirtualKey;
        }
        else if (source.PinHotkeyModifiers == HotkeyModifiers.None && RequiresModifier(source.PinHotkeyVirtualKey))
        {
            source.PinHotkeyModifiers = defaults.PinHotkeyModifiers;
            source.PinHotkeyVirtualKey = defaults.PinHotkeyVirtualKey;
        }

        if (string.IsNullOrWhiteSpace(source.DefaultSaveDirectory))
            source.DefaultSaveDirectory = defaults.DefaultSaveDirectory;
        else
            source.DefaultSaveDirectory = source.DefaultSaveDirectory.Trim();

        if (!Enum.IsDefined(source.DefaultSaveFormat))
            source.DefaultSaveFormat = defaults.DefaultSaveFormat;
        if (!Enum.IsDefined(source.ColorCopyFormat))
            source.ColorCopyFormat = defaults.ColorCopyFormat;
        // 旧版 settings.json 缺失 ThemeMode 时由属性初始值平滑回退到 Dark；非法枚举值同样收口到 Dark。
        if (!Enum.IsDefined(typeof(AppThemeMode), source.ThemeMode))
            source.ThemeMode = defaults.ThemeMode;

        return source;
    }

    private static bool RequiresModifier(int virtualKey)
    {
        // 字母/数字/小键盘/空格作为全局热键必须带修饰键，否则会劫持正常输入。F1–F24 与 PrintScreen 可单键注册。
        return (virtualKey >= 0x30 && virtualKey <= 0x5A) ||
               (virtualKey >= 0x60 && virtualKey <= 0x6F) ||
               virtualKey == 0x20;
    }
}