using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using ZZsnap.Models;
using ZZsnap.Native;

namespace ZZsnap.Services;

/// <summary>
/// 基于隐藏 HwndSource 消息窗口的全局热键服务。
/// Register 与 Dispose 应在带消息泵的线程（WPF UI 线程）上调用；HotkeyPressed 在消息窗口所属线程触发。
/// </summary>
public sealed class GlobalHotkeyService : IGlobalHotkeyService
{
    // RegisterHotKey 的应用级 id 合法范围是 0x0000–0xBFFF；为每个实例分配唯一 id，避免同线程多实例互相顶掉。
    private const int HotkeyIdFirst = 0x5000;
    private const int HotkeyIdRange = 0xBFFF - 0x5000 + 1;
    private const uint ValidModifierMask = 0x000F;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorHotkeyAlreadyRegistered = 1409;

    private static uint s_hotkeyIdCounter;

    private readonly object _gate = new();
    private readonly int _hotkeyId;

    private HwndSource? _messageSource;
    private IntPtr _messageHwnd;
    private volatile bool _isRegistered;
    private volatile bool _disposed;

    public GlobalHotkeyService()
    {
        _hotkeyId = HotkeyIdFirst + (int)(Interlocked.Increment(ref s_hotkeyIdCounter) % (uint)HotkeyIdRange);
    }

    public event EventHandler? HotkeyPressed;

    public bool IsRegistered => _isRegistered;

    public string? LastError { get; private set; }

    public bool Register(HotkeyModifiers modifiers, int virtualKey)
    {
        lock (_gate)
        {
            LastError = null;

            if (_disposed)
            {
                LastError = "GlobalHotkeyService 已释放，无法再注册全局热键。";
                return false;
            }

            // 契约：重复 Register 先自动反注册旧热键；本次即便失败也不会残留旧组合键。
            UnregisterCore();

            if (!EnsureMessageWindowCore())
                return false;

            uint rawModifiers = (uint)modifiers;
            if ((rawModifiers & ~ValidModifierMask) != 0)
            {
                LastError = $"注册全局热键失败：修饰符参数无效（0x{rawModifiers:X8}）。";
                return false;
            }

            if (virtualKey <= 0 || virtualKey > 0xFE)
            {
                LastError = $"注册全局热键失败：虚拟键码无效（0x{virtualKey:X}）。";
                return false;
            }

            uint fsModifiers = rawModifiers | NativeMethods.MOD_NOREPEAT;
            if (!NativeMethods.RegisterHotKey(_messageHwnd, _hotkeyId, fsModifiers, (uint)virtualKey))
            {
                int errorCode = Marshal.GetLastWin32Error();
                _isRegistered = false;
                LastError = DescribeRegistrationFailure(errorCode, modifiers, virtualKey);
                return false;
            }

            _isRegistered = true;
            LastError = null;
            return true;
        }
    }

    public void Unregister()
    {
        lock (_gate)
        {
            UnregisterCore();
        }
    }

    public void Dispose()
    {
        HwndSource? source;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            UnregisterCore();
            HotkeyPressed = null;
            source = _messageSource;
            _messageSource = null;
            _messageHwnd = IntPtr.Zero;
        }

        if (source is null)
            return;

        try
        {
            if (source.CheckAccess())
            {
                try
                {
                    source.RemoveHook(WndProc);
                }
                finally
                {
                    source.Dispose();
                }
            }
            else
            {
                // HwndSource 具有线程亲和性：跨线程 Dispose 时投递回其所属 Dispatcher 执行。
                source.Dispatcher.BeginInvoke(new Action(() =>
                {
                    try
                    {
                        source.RemoveHook(WndProc);
                        source.Dispose();
                    }
                    catch
                    {
                        // 所属 Dispatcher 正在关闭时窗口随线程销毁，无需补救。
                    }
                }));
            }
        }
        catch (Exception ex)
        {
            LastError ??= "释放全局热键消息窗口失败：" + ex.Message;
        }
    }

    private void UnregisterCore()
    {
        if (!_isRegistered)
            return;

        _isRegistered = false;
        IntPtr hwnd = _messageHwnd;
        if (hwnd == IntPtr.Zero)
            return;

        if (!NativeMethods.UnregisterHotKey(hwnd, _hotkeyId))
        {
            int errorCode = Marshal.GetLastWin32Error();
            LastError ??= $"反注册全局热键失败（Win32 错误 {errorCode}：{new Win32Exception(errorCode).Message}）。";
        }
    }

    private bool EnsureMessageWindowCore()
    {
        if (_messageSource is not null && _messageHwnd != IntPtr.Zero)
            return true;

        HwndSource? source = null;
        try
        {
            // 0×0、无 WS_VISIBLE、WS_EX_TOOLWINDOW：只收消息，不占任务栏、不进 Alt+Tab。
            var parameters = new HwndSourceParameters("ZZsnap.GlobalHotkeyMessageWindow")
            {
                Width = 0,
                Height = 0,
                WindowStyle = 0,
                ExtendedWindowStyle = NativeMethods.WS_EX_TOOLWINDOW,
                PositionX = 0,
                PositionY = 0
            };

            source = new HwndSource(parameters);
            IntPtr handle = source.Handle;
            if (handle == IntPtr.Zero)
            {
                source.Dispose();
                LastError = "创建全局热键消息窗口失败：窗口句柄为空。";
                return false;
            }

            source.AddHook(WndProc);
            _messageSource = source;
            _messageHwnd = handle;
            return true;
        }
        catch (Exception ex)
        {
            try
            {
                source?.Dispose();
            }
            catch
            {
                // 清理失败不覆盖原始异常信息。
            }

            _messageSource = null;
            _messageHwnd = IntPtr.Zero;
            LastError = "创建全局热键消息窗口失败：" + ex.Message;
            return false;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && _isRegistered && wParam.ToInt64() == _hotkeyId)
        {
            handled = true;
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
        }

        return IntPtr.Zero;
    }

    private static string DescribeRegistrationFailure(int errorCode, HotkeyModifiers modifiers, int virtualKey)
    {
        string systemMessage;
        try
        {
            systemMessage = new Win32Exception(errorCode).Message;
        }
        catch (Exception)
        {
            systemMessage = "未知系统错误";
        }

        string hint = errorCode switch
        {
            ErrorHotkeyAlreadyRegistered => "该组合键已被其他程序占用，请更换热键。",
            ErrorInvalidParameter => "热键参数无效，请检查修饰符与按键。",
            ErrorAccessDenied => "权限不足，无法注册全局热键。",
            _ => "请检查热键是否被其他程序占用或参数是否有效。"
        };

        return $"注册全局热键 {FormatHotkey(modifiers, virtualKey)} 失败（Win32 错误 {errorCode}：{systemMessage}）。{hint}";
    }

    private static string FormatHotkey(HotkeyModifiers modifiers, int virtualKey)
    {
        var parts = new List<string>(5);
        if (modifiers.HasFlag(HotkeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) parts.Add("Win");
        parts.Add(AppSettings.FormatVirtualKey(virtualKey));
        return string.Join(" + ", parts);
    }
}
