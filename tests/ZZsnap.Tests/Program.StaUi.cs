using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ZZsnap.Models;
using ZZsnap.Rendering;
using ZZsnap.Services;
using ZZsnap.UI;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace ZZsnap.Tests;

internal static partial class Program
{
    // ───────────────────────── STA 真实窗口驱动辅助：输入 / 消息泵 / 截屏 ─────────────────────────

    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION U;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll", SetLastError = true)] private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint MapVirtualKey(uint uCode, uint uMapType);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetKeyboardState(byte[] lpKeyState);
    [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] lpKeyState);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);

    private static void SetKeyState(byte vk, bool down)
    {
        byte[] state = new byte[256];
        GetKeyboardState(state);
        state[vk] = down ? (byte)0x80 : (byte)0;
        SetKeyboardState(state);
    }

    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP = 0x0101;
    private const uint WM_CHAR = 0x0102;
    private static IntPtr _inputHwnd;

    private static IntPtr MakeLParam(int x, int y) => (IntPtr)((y << 16) | (x & 0xFFFF));

    private static IntPtr MakeKeyLParam(byte vk, bool up)
    {
        int scan = (int)(MapVirtualKey(vk, 0) & 0xFF);
        int lp = 1 | (scan << 16);
        if (up) lp |= unchecked((int)0xC0000000);
        return (IntPtr)lp;
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(1, milliseconds))
        };
        EventHandler handler = null!;
        handler = (_, _) =>
        {
            timer.Tick -= handler;
            timer.Stop();
            frame.Continue = false;
        };
        timer.Tick += handler;
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs, string what)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (condition()) return;
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new Exception($"Timeout waiting for {what} ({timeoutMs}ms)");
            Pump(10);
        }
    }

    private static void EnsureForeground(IntPtr hwnd)
    {
        _inputHwnd = hwnd;
        Pump(20);
        if (GetForegroundWindow() == hwnd) return;

        // 独立隐藏桌面中全局前台窗口恒为空（SetForegroundWindow 仅能设桌面内 active window），
        // 不反复空等前台焦点，也不抢主桌面焦点，直接走合成消息路径。
        if (string.Equals(Environment.GetEnvironmentVariable("ZZSNAP_SILENT_DESKTOP"), "1", StringComparison.Ordinal)
            || GetForegroundWindow() == IntPtr.Zero)
        {
            ShowWindow(hwnd, 9);
            Pump(16);
            return;
        }

        // 只用标准激活 API（不注入全局 Alt 键，避免污染其他窗口的菜单栏状态）。
        // 若系统前台锁拒绝激活，打印诊断后继续——合成消息测试不强制依赖系统前台焦点。
        for (int attempt = 0; attempt < 6; attempt++)
        {
            IntPtr fg = GetForegroundWindow();
            uint fgThread = GetWindowThreadProcessId(fg, out _);
            uint cur = GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != cur && AttachThreadInput(cur, fgThread, true);
            try
            {
                ShowWindow(hwnd, 9);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
                SetFocus(hwnd);
            }
            finally
            {
                if (attached) AttachThreadInput(cur, fgThread, false);
            }
            Pump(60);
            if (GetForegroundWindow() == hwnd) return;
        }

        IntPtr curFg = GetForegroundWindow();
        uint curFgThread = GetWindowThreadProcessId(curFg, out uint curFgPid);
        var title = new StringBuilder(256); GetWindowText(curFg, title, 256);
        var cls = new StringBuilder(256); GetClassName(curFg, cls, 256);
        Console.WriteLine($"  [DIAG] EnsureForeground could not acquire foreground (hwnd=0x{hwnd.ToInt64():X}, fg=0x{curFg.ToInt64():X} pid={curFgPid} tid={curFgThread} title='{title}' class='{cls}', selfPid={Environment.ProcessId}); continuing with synthetic messages");
    }

    private static void KeyDown(byte vk, bool extended = false)
    {
        if (!PostMessage(_inputHwnd, WM_KEYDOWN, (IntPtr)vk, MakeKeyLParam(vk, false)))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 1400) throw new Exception($"PostMessage(WM_KEYDOWN 0x{vk:X2}) failed: {err}");
            return; // 1400 = ERROR_INVALID_WINDOW_HANDLE：按键已触发窗口自行关闭（如 F3/Ctrl+T 贴图），后续释放无需投递
        }
        Pump(16);
    }

    private static void KeyUp(byte vk, bool extended = false)
    {
        if (!PostMessage(_inputHwnd, WM_KEYUP, (IntPtr)vk, MakeKeyLParam(vk, true)))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != 1400) throw new Exception($"PostMessage(WM_KEYUP 0x{vk:X2}) failed: {err}");
            return;
        }
        Pump(16);
    }

    private static void WpfKey(CaptureOverlayWindow overlay, Key key, bool ctrl = false, bool shift = false, bool alt = false)
    {
        if (ctrl) { SetKeyState(0x11, true); SetKeyState(0xA2, true); }
        if (shift) { SetKeyState(0x10, true); SetKeyState(0xA0, true); }
        if (alt) { SetKeyState(0x12, true); SetKeyState(0xA4, true); }
        try
        {
            UIElement target = Keyboard.FocusedElement as UIElement ?? overlay.RootGrid;
            if (!target.IsVisible) target = overlay.RootGrid;
            PresentationSource src = PresentationSource.FromVisual(target) ?? PresentationSource.FromVisual(overlay)
                ?? throw new Exception("no PresentationSource for WpfKey");
            var args = new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            target.RaiseEvent(args);
            if (!args.Handled)
            {
                var bubble = new System.Windows.Input.KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent };
                target.RaiseEvent(bubble);
            }
        }
        finally
        {
            if (alt) { SetKeyState(0x12, false); SetKeyState(0xA4, false); }
            if (shift) { SetKeyState(0x10, false); SetKeyState(0xA0, false); }
            if (ctrl) { SetKeyState(0x11, false); SetKeyState(0xA2, false); }
        }
        Pump(25);
    }

    private static void WpfSelectAll()
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox tb) tb.SelectAll();
        Pump(30);
    }

    private static void WpfDeleteFocusedSelection()
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox tb)
        {
            tb.SelectAll();
            tb.SelectedText = string.Empty;
        }
        Pump(30);
    }

    private static void PressKey(byte vk, bool ctrl = false, bool shift = false, bool alt = false, bool extended = false)
    {
        // 同步设置本线程键盘状态表，使 WPF/WinForms 的 Keyboard.Modifiers / ModifierKeys 识别修饰键（仅靠 PostMessage 不会改变 GetKeyState）
        if (ctrl) { SetKeyState(0x11, true); SetKeyState(0xA2, true); KeyDown(0x11); }
        if (shift) { SetKeyState(0x10, true); SetKeyState(0xA0, true); KeyDown(0x10); }
        if (alt) { SetKeyState(0x12, true); SetKeyState(0xA4, true); KeyDown(0x12); }
        KeyDown(vk, extended);
        KeyUp(vk, extended);
        if (alt) { KeyUp(0x12); SetKeyState(0x12, false); SetKeyState(0xA4, false); }
        if (shift) { KeyUp(0x10); SetKeyState(0x10, false); SetKeyState(0xA0, false); }
        if (ctrl) { KeyUp(0x11); SetKeyState(0x11, false); SetKeyState(0xA2, false); }
        Pump(25);
    }

    private static void TypeText(string text)
    {
        foreach (char ch in text)
        {
            if (ch == '\n')
            {
                PressKey(0x0D);
                continue;
            }
            if (!PostMessage(_inputHwnd, WM_CHAR, (IntPtr)ch, (IntPtr)1))
                throw new Exception($"PostMessage(WM_CHAR U+{(int)ch:X4}) failed: {Marshal.GetLastWin32Error()}");
            Pump(14);
        }
        Pump(40);
    }

    private static void SetTestMousePosition(CaptureOverlayWindow overlay, Point dipPoint)
    {
        CaptureOverlayWindow.TestMousePositionResolver = _ => dipPoint;
    }

    private static void SetClickCount(MouseButtonEventArgs args, int clickCount)
    {
        PropertyInfo? p = typeof(MouseButtonEventArgs).GetProperty("ClickCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo? setter = p?.GetSetMethod(nonPublic: true);
        if (setter is null) throw new Exception("MouseButtonEventArgs.ClickCount setter not found");
        setter.Invoke(args, new object[] { clickCount });
    }

    private static Point ImageToDip(CaptureOverlayWindow overlay, double imageX, double imageY) =>
        new(imageX * scaleXProbe(overlay), imageY * scaleYProbe(overlay));

    private static void RaiseMouseMove(CaptureOverlayWindow overlay, UIElement target, Point dip)
    {
        SetTestMousePosition(overlay, dip);
        var args = new System.Windows.Input.MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseMoveEvent };
        target.RaiseEvent(args);
    }

    private static void RaiseMouseDown(CaptureOverlayWindow overlay, UIElement target, Point dip, int clickCount = 1)
    {
        SetTestMousePosition(overlay, dip);
        var preview = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent
        };
        SetClickCount(preview, clickCount);
        target.RaiseEvent(preview);
        if (preview.Handled) return;
        var bubble = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Mouse.MouseDownEvent
        };
        SetClickCount(bubble, clickCount);
        target.RaiseEvent(bubble);
    }

    private static void RaiseMouseUp(CaptureOverlayWindow overlay, UIElement target, Point dip)
    {
        SetTestMousePosition(overlay, dip);
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Mouse.MouseUpEvent
        };
        target.RaiseEvent(args);
    }

    private static void CanvasClick(CaptureOverlayWindow overlay, double imageX, double imageY, int clickCount = 1)
    {
        Point dip = ImageToDip(overlay, imageX, imageY);
        RaiseMouseMove(overlay, overlay.RootGrid, dip);
        RaiseMouseDown(overlay, overlay.RootGrid, dip, clickCount);
        RaiseMouseUp(overlay, overlay.RootGrid, dip);
        Pump(40);
    }

    private static void ElementClick(CaptureOverlayWindow overlay, FrameworkElement element)
    {
        Point dip = element.TranslatePoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2), overlay.RootGrid);
        RaiseMouseMove(overlay, overlay.RootGrid, dip);
        RaiseMouseDown(overlay, element, dip);
        RaiseMouseUp(overlay, element, dip);
        Pump(40);
    }

    private static void CanvasDrag(CaptureOverlayWindow overlay, double x1, double y1, double x2, double y2, int steps = 12, Action<int>? onStep = null)
    {
        Point start = ImageToDip(overlay, x1, y1);
        RaiseMouseMove(overlay, overlay.RootGrid, start);
        RaiseMouseDown(overlay, overlay.RootGrid, start);
        for (int i = 1; i <= steps; i++)
        {
            Point p = ImageToDip(overlay, x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps);
            RaiseMouseMove(overlay, overlay.RootGrid, p);
            onStep?.Invoke(i);
        }
        RaiseMouseUp(overlay, overlay.RootGrid, ImageToDip(overlay, x2, y2));
        Pump(30);
    }

    private static void ElementDrag(CaptureOverlayWindow overlay, FrameworkElement handle, FrameworkElement captureTarget, double deltaXDip, double deltaYDip, int steps = 10, Action<int>? onStep = null)
    {
        Point start = handle.TranslatePoint(new Point(handle.ActualWidth / 2, handle.ActualHeight / 2), overlay.RootGrid);
        RaiseMouseMove(overlay, overlay.RootGrid, start);
        RaiseMouseDown(overlay, handle, start);
        for (int i = 1; i <= steps; i++)
        {
            Point p = new(start.X + deltaXDip * i / steps, start.Y + deltaYDip * i / steps);
            RaiseMouseMove(overlay, captureTarget, p);
            onStep?.Invoke(i);
        }
        RaiseMouseUp(overlay, captureTarget, new Point(start.X + deltaXDip, start.Y + deltaYDip));
        Pump(30);
    }

    private static T GetField<T>(object target, string name)
    {
        Type? t = target.GetType();
        FieldInfo? f = null;
        while (t is not null && f is null)
        {
            f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            t = t.BaseType;
        }
        if (f is null) throw new Exception($"Field '{name}' not found on {target.GetType().Name}");
        return (T)f.GetValue(target)!;
    }

    private static T GetProp<T>(object target, string name)
    {
        PropertyInfo? p = target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (p is null) throw new Exception($"Property '{name}' not found on {target.GetType().Name}");
        return (T)p.GetValue(target)!;
    }

    private static CapturedDesktop CreateUiDesktop()
    {
        var vs = System.Windows.Forms.SystemInformation.VirtualScreen;
        int width = vs.Width, height = vs.Height;
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int i = y * stride + x * 4;
                // 低红色调的确定性桌面：B 40..79, G 50..89, R 60..89，不触发纯红文字像素判定
                pixels[i + 0] = (byte)(40 + (x / 7) % 40);
                pixels[i + 1] = (byte)(50 + (y / 5) % 40);
                pixels[i + 2] = (byte)(60 + ((x + y) / 11) % 30);
                pixels[i + 3] = 255;
            }
        }
        BitmapSource bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bmp.Freeze();
        var bounds = new PhysicalRect(vs.Left, vs.Top, width, height);
        return new CapturedDesktop
        {
            Image = bmp,
            BgraPixels = pixels,
            Stride = stride,
            VirtualBounds = bounds,
            Monitors = new[] { new MonitorInfo("STA_VIRTUAL", bounds, 1.0, 1.0, true) }
        };
    }

    private static CaptureOverlayWindow ShowOverlay(CapturedDesktop desktop, AppSettings settings, IImageExportService? exportService = null)
    {
        var overlay = new CaptureOverlayWindow(
            desktop,
            Array.Empty<WindowCandidate>(),
            new ScreenCaptureService(),
            new WindowDetectorService(),
            exportService ?? new ImageExportService(),
            settings);
        ShowAndPump(overlay);
        return overlay;
    }

    private static void ShowAndPump(CaptureOverlayWindow overlay)
    {
        overlay.Show();
        PumpUntil(() => overlay.IsLoaded && overlay.RootGrid.ActualWidth > 0 && overlay.RootGrid.ActualHeight > 0, 8000, "CaptureOverlayWindow Loaded");
        Pump(300);
        IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
        _inputHwnd = hwnd;
        Console.WriteLine($"  [DIAG] overlay hwnd=0x{hwnd.ToInt64():X} IsActive={overlay.IsActive} fgMatch={GetForegroundWindow() == hwnd} Focused={Keyboard.FocusedElement?.GetType().Name ?? "null"} RootGrid={overlay.RootGrid.ActualWidth:F1}x{overlay.RootGrid.ActualHeight:F1} IsPinEdit={GetField<object>(overlay, "_state")}");
    }

    private static void CloseOverlaySafe(CaptureOverlayWindow? overlay)
    {
        if (overlay is null) return;
        try
        {
            if (overlay.IsLoaded) overlay.Close();
        }
        catch { }
        try { Pump(60); } catch { }
    }

    private static byte[] CaptureScreenRegion(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0) throw new Exception($"invalid capture size {width}x{height}");
        // 隐藏桌面中全局屏 DC 不可用（CopyFromScreen 抛“句柄无效”）：在进程内按窗口渲染结果取像素。
        if (string.Equals(Environment.GetEnvironmentVariable("ZZSNAP_SILENT_DESKTOP"), "1", StringComparison.Ordinal)
            && TryCaptureScreenRegionInProcess(x, y, width, height, out byte[] rendered))
        {
            return rendered;
        }
        using var bmp = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(x, y, 0, 0, new System.Drawing.Size(width, height), System.Drawing.CopyPixelOperation.SourceCopy);
        }
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, width, height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            byte[] buffer = new byte[width * height * 4];
            for (int row = 0; row < height; row++)
                Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), buffer, row * width * 4, width * 4);
            return buffer;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

    private static bool TryCaptureScreenRegionInProcess(int x, int y, int width, int height, out byte[] pixels)
    {
        pixels = Array.Empty<byte>();
        IntPtr target = IntPtr.Zero;
        NATIVE_RECT targetRect = default;
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            if (!GetWindowRect(h, out NATIVE_RECT r)) return true;
            if (r.Left > x || r.Top > y || r.Right < x + width || r.Bottom < y + height) return true;
            int area = (r.Right - r.Left) * (r.Bottom - r.Top);
            int bestArea = (targetRect.Right - targetRect.Left) * (targetRect.Bottom - targetRect.Top);
            if (target == IntPtr.Zero || area < bestArea)
            {
                target = h;
                targetRect = r;
            }
            return true;
        }, IntPtr.Zero);
        if (target == IntPtr.Zero) return false;

        // WPF 窗口（隐藏桌面上无屏幕 DC）：把窗口根视觉树渲染到位图后按屏幕坐标裁剪。
        System.Windows.Interop.HwndSource? source = System.Windows.Interop.HwndSource.FromHwnd(target);
        if (source?.RootVisual is Visual root)
        {
            int winW = targetRect.Right - targetRect.Left;
            int winH = targetRect.Bottom - targetRect.Top;
            int offX = x - targetRect.Left;
            int offY = y - targetRect.Top;
            if (winW <= 0 || winH <= 0 || offX < 0 || offY < 0 || offX + width > winW || offY + height > winH) return false;
            if (root is FrameworkElement fe) fe.UpdateLayout();
            DpiScale dpi = VisualTreeHelper.GetDpi(root);
            var rtb = new RenderTargetBitmap(winW, winH, 96.0 * dpi.DpiScaleX, 96.0 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            rtb.Render(root);
            pixels = new byte[width * height * 4];
            rtb.CopyPixels(new Int32Rect(offX, offY, width, height), pixels, width * 4, 0);
            return true;
        }

        // WinForms PinWindow（Direct2D 窗口目标无法离屏读回）：用同一渲染器的 GDI+ 同构路径生成当前帧再裁剪。
        if (System.Windows.Forms.Control.FromHandle(target) is PinWindow pin)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            object? renderer = typeof(PinWindow).GetField("_renderer", flags)?.GetValue(pin);
            if (renderer is null) return false;
            int winW = targetRect.Right - targetRect.Left;
            int winH = targetRect.Bottom - targetRect.Top;
            int offX = x - targetRect.Left;
            int offY = y - targetRect.Top;
            if (winW <= 0 || winH <= 0 || offX < 0 || offY < 0 || offX + width > winW || offY + height > winH) return false;
            MethodInfo? overlayMethod = typeof(PinWindow).GetMethod("BuildOverlayState", flags);
            MethodInfo? hoverMethod = typeof(PinWindow).GetMethod("BuildHoverBarRenderState", flags);
            MethodInfo? renderMethod = renderer.GetType().GetMethod("RenderGdiFallback", flags);
            if (overlayMethod is null || hoverMethod is null || renderMethod is null) return false;
            object? overlayState = overlayMethod.Invoke(pin, null);
            object? hoverState = hoverMethod.Invoke(pin, null);
            double zoom = Convert.ToDouble(typeof(PinWindow).GetField("_currentZoom", flags)?.GetValue(pin) ?? 1.0);
            object?[] args = { winW, winH, zoom, overlayState!, hoverState!, IntPtr.Zero };
            if (renderMethod.Invoke(renderer, args) is not bool rendered || !rendered) return false;
            if (renderer.GetType().GetField("_backBuffer", flags)?.GetValue(renderer) is not System.Drawing.Bitmap full) return false;
            var data = full.LockBits(new System.Drawing.Rectangle(0, 0, full.Width, full.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                byte[] fullPx = new byte[full.Width * full.Height * 4];
                for (int row = 0; row < full.Height; row++)
                    Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), fullPx, row * full.Width * 4, full.Width * 4);
                pixels = new byte[width * height * 4];
                for (int row = 0; row < height; row++)
                    Buffer.BlockCopy(fullPx, ((offY + row) * full.Width + offX) * 4, pixels, row * width * 4, width * 4);
                return true;
            }
            finally
            {
                full.UnlockBits(data);
            }
        }
        return false;
    }

    private static bool IsStrongRed(byte b, byte g, byte r) => r >= 180 && (int)r - g >= 90 && (int)r - b >= 90;

    private static (int MinX, int MinY, int MaxX, int MaxY, int Count) FindStrongRedBBox(byte[] bgra, int width, int height, int originX = 0, int originY = 0)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1, count = 0;
        for (int y = 0; y < height; y++)
        {
            int row = y * width * 4;
            for (int x = 0; x < width; x++)
            {
                int i = row + x * 4;
                if (!IsStrongRed(bgra[i], bgra[i + 1], bgra[i + 2])) continue;
                count++;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (count == 0) return (int.MaxValue, int.MaxValue, -1, -1, 0);
        return (originX + minX, originY + minY, originX + maxX, originY + maxY, count);
    }

    private static (int MinX, int MinY, int MaxX, int MaxY, int Count) FindEditStateRedBBox(CaptureOverlayWindow overlay, out int captureX, out int captureY, out int captureW, out int captureH)
    {
        var dpi = VisualTreeHelper.GetDpi(overlay);
        overlay.InlineTextBox.CaretBrush = System.Windows.Media.Brushes.Transparent;
        Pump(200);
        Point tl = overlay.InlineTextBox.PointToScreen(new Point(0, 0));
        captureX = (int)Math.Floor(tl.X) - 3;
        captureY = (int)Math.Floor(tl.Y) - 3;
        captureW = (int)Math.Ceiling(overlay.InlineTextBox.ActualWidth * dpi.DpiScaleX) + 6;
        captureH = (int)Math.Ceiling(overlay.InlineTextBox.ActualHeight * dpi.DpiScaleY) + 6;
        byte[] pixels = CaptureScreenRegion(captureX, captureY, captureW, captureH);
        return FindStrongRedBBox(pixels, captureW, captureH, captureX, captureY);
    }

    private static double DpiScaleOf(Visual visual) => VisualTreeHelper.GetDpi(visual).DpiScaleY;

    private static double scaleXProbe(object o) => GetField<double>(o, "_scaleX");
    private static double scaleYProbe(object o) => GetField<double>(o, "_scaleY");

    // ───────────────────────── STA 集成测试 1：自由文字编辑全链路 ─────────────────────────

    private static void TestOverlayFreeTextEditingSta()
    {
        EnsureScreenAtLeast(1700, 1050, "TestOverlayFreeTextEditingSta selection 40,40..1640,990");
        var settings = new AppSettings();
        var export = new ImageExportService();
        CapturedDesktop desktop = CreateUiDesktop();
        var overlay = ShowOverlay(desktop, settings, export);
        try
        {
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            object overlayObj = overlay;
            var sw = Stopwatch.StartNew();

            // 1) 在真实显示的窗口上经 WPF 路由事件拖拽建立选区
            CanvasDrag(overlay, 40, 40, 1640, 990, steps: 14);
            Pump(180);
            string state = GetField<object>(overlayObj, "_state").ToString() ?? "";
            PhysicalRect sel = GetField<PhysicalRect>(overlayObj, "_selection");
            Assert(state == "Selected", $"drag select should enter Selected, got {state}; sel={sel}");
            Assert(Math.Abs(sel.X - 40) <= 2 && Math.Abs(sel.Y - 40) <= 2 && Math.Abs(sel.Width - 1600) <= 3 && Math.Abs(sel.Height - 950) <= 3, $"selection mismatch: {sel}");
            Console.WriteLine($"  [INFO] STA select: {sel} ({sw.ElapsedMilliseconds} ms)");

            // 2) 按 6 选择文字工具，并在图像 (260,180) 处落笔新建文字
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D6); // '6'
            Pump(120);
            Assert(GetField<object>(overlayObj, "_activeTool").ToString() == "Text", "key 6 should activate Text tool");
            CanvasClick(overlay, 260, 180);
            Pump(220);
            Assert(GetField<bool>(overlayObj, "_isEditingText"), "clicking canvas with Text tool should enter text editing");
            EnsureForeground(hwnd);
            TypeText("Hello ZZsnap");
            Pump(120);
            Assert(overlay.InlineTextBox.Text == "Hello ZZsnap", $"typed text mismatch: '{overlay.InlineTextBox.Text}'");
            AnnotationEngine engine = GetField<AnnotationEngine>(overlayObj, "_engine");
            Assert(engine.Items.Count == 0 && GetField<bool>(overlayObj, "_isEditingText"), "typing must not commit text while editing");
            Console.WriteLine($"  [INFO] STA typed: '{overlay.InlineTextBox.Text}', engine.Items={engine.Items.Count}");

            // 3) 点击 FontSizeInputBox，键入 "42" + Enter：不误提交、字号立即生效、焦点回到 InlineTextBox
            double beforeFontDip = overlay.InlineTextBox.FontSize;
            double beforeWidth = overlay.InlineTextBox.Width, beforeHeight = overlay.InlineTextBox.Height;
            double scaleY = GetField<double>(overlayObj, "_scaleY");
            double scaleX = GetField<double>(overlayObj, "_scaleX");
            Point inputPt = overlay.FontSizeInputBox.PointToScreen(new Point(overlay.FontSizeInputBox.ActualWidth / 2, overlay.FontSizeInputBox.ActualHeight / 2));
            Console.WriteLine($"  [INFO] FontSizeInputBox screen=({inputPt.X:F1},{inputPt.Y:F1}) actual={overlay.FontSizeInputBox.ActualWidth:F1}x{overlay.FontSizeInputBox.ActualHeight:F1} scale=({scaleX:F4},{scaleY:F4})");
            ElementClick(overlay, overlay.FontSizeInputBox);
            Pump(80);
            EnsureForeground(hwnd);
            TypeText("42");
            WpfKey(overlay, Key.Enter);
            Pump(200);
            double fontSize = GetProp<double>(overlayObj, "CurrentFontSize");
            Assert(GetField<bool>(overlayObj, "_isEditingText"), "Enter in FontSizeInputBox must not commit InlineTextBox");
            Assert(engine.Items.Count == 0, "engine.Items must stay 0 after confirming font size");
            Assert(fontSize == 42, $"CurrentFontSize should become 42, got {fontSize}");
            Assert(overlay.FontSizeInputBox.Text == "42", $"FontSizeInputBox should normalize to '42', got '{overlay.FontSizeInputBox.Text}'");
            Assert(overlay.InlineTextBox.Text == "Hello ZZsnap", "text content must be preserved after font size commit");
            Assert(ReferenceEquals(Keyboard.FocusedElement, overlay.InlineTextBox), $"focus should return to InlineTextBox, actual={Keyboard.FocusedElement?.GetType().Name ?? "null"}");
            double fontDip42 = overlay.InlineTextBox.FontSize;
            Assert(Math.Abs(fontDip42 - 42 * scaleY) < 0.01, $"InlineTextBox.FontSize should be 42*scaleY={42 * scaleY}, got {fontDip42}");
            Assert(fontDip42 > beforeFontDip && overlay.InlineTextBox.Width > beforeWidth && overlay.InlineTextBox.Height > beforeHeight, "font size 42 should visibly enlarge InlineTextBox layout");
            var bbox42 = FindEditStateRedBBox(overlay, out _, out _, out _, out _);
            Assert(bbox42.Count > 80, $"font 42 should render visible red glyph pixels, count={bbox42.Count}");

            // 4) 自定义 "135px"：后缀解析、字号 135、视觉像素明显增长
            inputPt = overlay.FontSizeInputBox.PointToScreen(new Point(overlay.FontSizeInputBox.ActualWidth / 2, overlay.FontSizeInputBox.ActualHeight / 2));
            ElementClick(overlay, overlay.FontSizeInputBox);
            Pump(80);
            EnsureForeground(hwnd);
            TypeText("135px");
            WpfKey(overlay, Key.Enter);
            Pump(220);
            fontSize = GetProp<double>(overlayObj, "CurrentFontSize");
            Assert(GetField<bool>(overlayObj, "_isEditingText") && engine.Items.Count == 0, "135px commit must not submit InlineTextBox");
            Assert(fontSize == 135, $"CurrentFontSize should become 135, got {fontSize}");
            Assert(overlay.FontSizeInputBox.Text == "135", $"FontSizeInputBox should normalize to '135', got '{overlay.FontSizeInputBox.Text}'");
            Assert(ReferenceEquals(Keyboard.FocusedElement, overlay.InlineTextBox), "focus should return to InlineTextBox after 135px");
            double fontDip135 = overlay.InlineTextBox.FontSize;
            Assert(Math.Abs(fontDip135 - 135 * scaleY) < 0.01, $"InlineTextBox.FontSize should be 135*scaleY={135 * scaleY}, got {fontDip135}");
            Assert(overlay.InlineTextBox.Width > beforeWidth && overlay.InlineTextBox.Height > beforeHeight, "InlineTextBox should grow at 135px");
            var bbox135 = FindEditStateRedBBox(overlay, out _, out _, out _, out _);
            int bbox42W = bbox42.MaxX - bbox42.MinX + 1, bbox42H = bbox42.MaxY - bbox42.MinY + 1;
            int bbox135W = bbox135.MaxX - bbox135.MinX + 1, bbox135H = bbox135.MaxY - bbox135.MinY + 1;
            Assert(bbox135.Count > bbox42.Count * 2, $"135px should paint far more glyph pixels than 42px: {bbox135.Count} vs {bbox42.Count}");
            Assert(bbox135W > bbox42W * 2 && bbox135H > bbox42H * 2, $"135px glyph bbox should be >2x 42px: {bbox135W}x{bbox135H} vs {bbox42W}x{bbox42H}");
            Console.WriteLine($"  [INFO] font 42: {bbox42W}x{bbox42H}px, red={bbox42.Count}; font 135: {bbox135W}x{bbox135H}px, red={bbox135.Count}; InlineFontSize 42->{fontDip42:F2}, 135->{fontDip135:F2} DIP");

            // 5) 真实拖动 TextEditMoveHandle：坐标平移且绝不误提交
            double originX0 = GetField<double>(overlayObj, "_textEditImgX");
            double originY0 = GetField<double>(overlayObj, "_textEditImgY");
            Console.WriteLine($"  [INFO] MoveHandle actual={overlay.TextEditMoveHandle.ActualWidth:F1}x{overlay.TextEditMoveHandle.ActualHeight:F1}");
            ElementDrag(overlay, overlay.TextEditMoveHandle, overlay.TextEditFrame, 100 * scaleX, 60 * scaleY, steps: 8);
            Pump(220);
            double originX1 = GetField<double>(overlayObj, "_textEditImgX");
            double originY1 = GetField<double>(overlayObj, "_textEditImgY");
            if (!GetField<bool>(overlayObj, "_isEditingText"))
            {
                object focused = (object?)Keyboard.FocusedElement ?? "(null)";
                string diag = $"_isEditingText={GetField<bool>(overlayObj, "_isEditingText")}, _editingExistingTextId={GetField<object>(overlayObj, "_editingExistingTextId") ?? "(null)"}, _closed={GetField<bool>(overlayObj, "_closed")}, _textEditDrag={GetField<object>(overlayObj, "_textEditDrag") ?? "(null)"}, Keyboard.FocusedElement={focused}, IsActive={overlay.IsActive}";
                throw new Exception($"dragging move handle must keep editing state; {diag}");
            }
            Assert(engine.Items.Count == 0, "dragging move handle must not commit text");
            Assert(Math.Abs((originX1 - originX0) - 100) <= 2.0 && Math.Abs((originY1 - originY0) - 60) <= 2.0, $"move drag should shift origin by ~(100,60), actual=({originX1 - originX0:F2},{originY1 - originY0:F2})");
            Assert(Math.Abs(Canvas.GetLeft(overlay.InlineTextBox) - originX1 * scaleX) < 1.0 && Math.Abs(Canvas.GetTop(overlay.InlineTextBox) - originY1 * scaleY) < 1.0, "InlineTextBox Canvas position should follow dragged origin");
            Assert(ReferenceEquals(Keyboard.FocusedElement, overlay.InlineTextBox), "focus should return to InlineTextBox after move drag");
            Console.WriteLine($"  [INFO] move drag: origin ({originX0:F2},{originY0:F2}) -> ({originX1:F2},{originY1:F2})");

            // 6) 真实拖动 TextEditCornerSE：拖拽期间字号连续变化、胶囊可见；松手后隐藏并保持编辑态
            double startFont = GetProp<double>(overlayObj, "CurrentFontSize");
            double startBoxHeight = overlay.InlineTextBox.Height;
            var fontDuringDrag = new List<double>();
            bool capsuleAlwaysVisible = true;
            bool capsuleTextMatches = true;
            bool editingDuringDrag = true;
            bool enginePristine = true;
            ElementDrag(overlay, overlay.TextEditCornerSE, overlay.TextEditFrame, 0, 80 * scaleY, steps: 10, onStep: _ =>
            {
                double f = GetProp<double>(overlayObj, "CurrentFontSize");
                if (fontDuringDrag.Count == 0 || fontDuringDrag[^1] != f) fontDuringDrag.Add(f);
                if (overlay.TextEditSizeCapsule.Visibility != Visibility.Visible) capsuleAlwaysVisible = false;
                string expectedLabel = f.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " px";
                if (overlay.TextEditSizeCapsuleText.Text != expectedLabel) capsuleTextMatches = false;
                if (!GetField<bool>(overlayObj, "_isEditingText")) editingDuringDrag = false;
                if (engine.Items.Count != 0) enginePristine = false;
            });
            Pump(240);
            double resizedFont = GetProp<double>(overlayObj, "CurrentFontSize");
            Assert(fontDuringDrag.Count >= 3, $"resize drag should change font continuously in >=3 distinct steps, got [{string.Join(", ", fontDuringDrag)}]");
            for (int i = 1; i < fontDuringDrag.Count; i++)
                Assert(fontDuringDrag[i] > fontDuringDrag[i - 1], $"font size must be monotonically increasing during SE drag: [{string.Join(", ", fontDuringDrag)}]");
            Assert(capsuleAlwaysVisible && capsuleTextMatches, $"size capsule must stay visible with '<size> px' text during drag: visible={capsuleAlwaysVisible}, textMatch={capsuleTextMatches}");
            Assert(editingDuringDrag && enginePristine, "resize drag must keep editing state and not commit");
            Assert(fontDuringDrag[0] > startFont && resizedFont == fontDuringDrag[^1] && resizedFont > 160 && resizedFont <= 240, $"resized font should grow from {startFont} toward ~185, got {resizedFont}; steps=[{string.Join(", ", fontDuringDrag)}]");
            Assert(overlay.TextEditSizeCapsule.Visibility == Visibility.Collapsed, "size capsule must hide after mouse up");
            Assert(GetField<bool>(overlayObj, "_isEditingText") && overlay.TextEditFrame.Visibility == Visibility.Visible, "editing state and frame must remain after resize drag");
            Assert(engine.Items.Count == 0, "resize drag must not commit text");
            Pump(80);
            Assert(ReferenceEquals(Keyboard.FocusedElement, overlay.InlineTextBox), $"focus should return to InlineTextBox after resize drag, actual={Keyboard.FocusedElement?.GetType().Name ?? "null"}");
            double expectedFont = TextFontSizePolicy.ScaleFontSizeFromDrag(startFont, startBoxHeight, 80 / DpiScaleOf(overlay));
            Assert(Math.Abs(resizedFont - expectedFont) <= 2, $"resized font {resizedFont} should match drag formula {expectedFont} (startBoxHeightDIP={startBoxHeight:F2})");
            double finalDip = overlay.InlineTextBox.FontSize;
            Assert(Math.Abs(finalDip - resizedFont * scaleY) < 0.01, $"InlineTextBox.FontSize should track resized font {resizedFont}: {finalDip}");
            Console.WriteLine($"  [INFO] resize SE: {startFont} -> steps [{string.Join(", ", fontDuringDrag)}], capsule OK, final={resizedFont}");

            // 7) 编辑态 vs 提交后最终渲染像素零漂移
            var editBox = FindEditStateRedBBox(overlay, out int capX, out int capY, out int capW, out int capH);
            Assert(editBox.Count > 200, $"edit-state capture should contain red glyph pixels, count={editBox.Count}");
            CanvasClick(overlay, 90, 90); // 点击画布左上空白区域提交
            Pump(280);
            Assert(!GetField<bool>(overlayObj, "_isEditingText"), "clicking outside should commit text");
            Assert(overlay.InlineTextBox.Visibility == Visibility.Collapsed && overlay.TextEditFrame.Visibility == Visibility.Collapsed, "commit should hide InlineTextBox and TextEditFrame");
            Assert(engine.Items.Count == 1 && engine.Items[0] is TextAnnotation, $"commit should produce exactly one TextAnnotation, got {engine.Items.Count}");
            var committed = (TextAnnotation)engine.Items[0];
            Assert(committed.Text == "Hello ZZsnap" && committed.FontSize == resizedFont, $"committed text/font mismatch: '{committed.Text}', {committed.FontSize} vs {resizedFont}");
            BitmapSource finalImg = AnnotationRenderer.RenderFinalBitmap(desktop, sel, engine.Items, new ScreenCaptureService());
            byte[] finalPixels = ReadBgra(finalImg);
            var finalRed = FindStrongRedBBox(finalPixels, finalImg.PixelWidth, finalImg.PixelHeight, sel.X, sel.Y);
            Assert(finalRed.Count > 200, $"final render should contain red glyph pixels, count={finalRed.Count}");
            int driftX = editBox.MinX - finalRed.MinX, driftY = editBox.MinY - finalRed.MinY;
            int editW = editBox.MaxX - editBox.MinX + 1, editH = editBox.MaxY - editBox.MinY + 1;
            int finalW = finalRed.MaxX - finalRed.MinX + 1, finalH = finalRed.MaxY - finalRed.MinY + 1;
            Console.WriteLine($"  [INFO] drift edit vs final: origin edit=({editBox.MinX},{editBox.MinY}) final=({finalRed.MinX},{finalRed.MinY}) drift=({driftX},{driftY}); size edit={editW}x{editH} final={finalW}x{finalH}");
            Assert(Math.Abs(driftX) <= 1 && Math.Abs(driftY) <= 1, $"edit-to-commit pixel drift exceeds 1px: drift=({driftX},{driftY}); edit=({editBox.MinX},{editBox.MinY}) final=({finalRed.MinX},{finalRed.MinY})");
            Assert(committed.X >= sel.X && committed.Y >= sel.Y && committed.X <= sel.Right && committed.Y <= sel.Bottom, $"committed coords outside selection: ({committed.X},{committed.Y})");

            // 8) 单击已提交文字重新进入编辑（Text 工具），修改字号+内容后提交更新原条目，Ctrl+Z 精准撤销
            double oldFont = committed.FontSize, oldX = committed.X, oldY = committed.Y;
            string oldText = committed.Text;
            Guid originalId = committed.Id;
            Rect cbox = AnnotationRenderer.MeasureTextBounds(committed);
            int hitX = (int)Math.Round(cbox.X + cbox.Width / 2), hitY = (int)Math.Round(cbox.Y + cbox.Height / 2);
            CanvasClick(overlay, hitX, hitY);
            Pump(300);
            Assert(GetField<bool>(overlayObj, "_isEditingText"), $"single click with Text tool should re-enter editing at ({hitX},{hitY})");
            Guid? editingId = GetField<Guid?>(overlayObj, "_editingExistingTextId");
            Assert(editingId == originalId, $"re-edit should target original Id: {editingId} vs {originalId}");
            Assert(overlay.InlineTextBox.Text == oldText, $"re-edit should load original text, got '{overlay.InlineTextBox.Text}'");
            Assert(engine.Items.Count == 1, "re-edit must not duplicate committed item");
            var reEditBox = FindEditStateRedBBox(overlay, out _, out _, out _, out _);
            int reDriftX = reEditBox.MinX - finalRed.MinX, reDriftY = reEditBox.MinY - finalRed.MinY;
            Console.WriteLine($"  [INFO] re-edit zero-ghost: edit origin=({reEditBox.MinX},{reEditBox.MinY}) committed render origin=({finalRed.MinX},{finalRed.MinY}) drift=({reDriftX},{reDriftY})");
            Assert(Math.Abs(reDriftX) <= 1 && Math.Abs(reDriftY) <= 1, $"re-entering existing text drifted from committed render: ({reDriftX},{reDriftY})");
            EnsureForeground(hwnd);
            WpfSelectAll(); // Ctrl+A
            Pump(80);
            TypeText("Edited ZZ v2");
            Pump(100);
            Assert(overlay.InlineTextBox.Text == "Edited ZZ v2", $"new content typing mismatch: '{overlay.InlineTextBox.Text}'");
            inputPt = overlay.FontSizeInputBox.PointToScreen(new Point(overlay.FontSizeInputBox.ActualWidth / 2, overlay.FontSizeInputBox.ActualHeight / 2));
            ElementClick(overlay, overlay.FontSizeInputBox);
            Pump(80);
            EnsureForeground(hwnd);
            WpfSelectAll();
            TypeText("88");
            WpfKey(overlay, Key.Enter);
            Pump(220);
            Assert(GetField<bool>(overlayObj, "_isEditingText") && engine.Items.Count == 1, "font change during re-edit must not commit");
            Assert(GetProp<double>(overlayObj, "CurrentFontSize") == 88 && overlay.FontSizeInputBox.Text == "88", $"re-edit font should be 88, got {GetProp<double>(overlayObj, "CurrentFontSize")} / '{overlay.FontSizeInputBox.Text}'");
            CanvasClick(overlay, 90, 90);
            Pump(300);
            Assert(!GetField<bool>(overlayObj, "_isEditingText"), "re-edit commit should exit editing");
            Assert(engine.Items.Count == 1, $"re-edit commit must update in place, count={engine.Items.Count}");
            var updated = (TextAnnotation)engine.Items[0];
            Assert(updated.Id == originalId, "update must preserve original Id / z-order");
            Assert(updated.Text == "Edited ZZ v2" && updated.FontSize == 88, $"updated annotation mismatch: '{updated.Text}', {updated.FontSize}");
            Assert(Math.Abs(updated.X - oldX) < 1.0 && Math.Abs(updated.Y - oldY) < 1.0, $"re-edit without moving should preserve position: ({updated.X:F2},{updated.Y:F2}) vs ({oldX:F2},{oldY:F2})");

            // Ctrl+Z 撤销回旧文字 + 旧字号
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true); // Ctrl+Z
            Pump(280);
            Assert(engine.Items.Count == 1, $"Ctrl+Z after edit should keep 1 item, got {engine.Items.Count}");
            var undone = (TextAnnotation)engine.Items[0];
            Assert(undone.Id == originalId, "undo must preserve Id");
            Assert(undone.Text == oldText && Math.Abs(undone.FontSize - oldFont) < 1e-9, $"Ctrl+Z should restore old text/font: got '{undone.Text}', {undone.FontSize}; expected '{oldText}', {oldFont}");
            Assert(Math.Abs(undone.X - oldX) < 1e-6 && Math.Abs(undone.Y - oldY) < 1e-6, "Ctrl+Z should restore old position");
            Console.WriteLine($"  [INFO] Ctrl+Z edit undo: '{updated.Text}'/font {updated.FontSize} -> '{undone.Text}'/font {undone.FontSize}");

            // 9) 清空内容提交 = 删除文字；Ctrl+Z 恢复
            cbox = AnnotationRenderer.MeasureTextBounds(undone);
            hitX = (int)Math.Round(cbox.X + cbox.Width / 2); hitY = (int)Math.Round(cbox.Y + cbox.Height / 2);
            CanvasClick(overlay, hitX, hitY);
            Pump(280);
            Assert(GetField<bool>(overlayObj, "_isEditingText") && overlay.InlineTextBox.Text == oldText, "should re-enter editing before clearing");
            EnsureForeground(hwnd);
            WpfSelectAll();
            Pump(60);
            WpfDeleteFocusedSelection(); // Backspace clears selection
            Pump(80);
            Assert(overlay.InlineTextBox.Text == "", $"Ctrl+A + Backspace should clear InlineTextBox, got '{overlay.InlineTextBox.Text}'");
            CanvasClick(overlay, 90, 90);
            Pump(300);
            Assert(!GetField<bool>(overlayObj, "_isEditingText"), "blank commit should exit editing");
            Assert(engine.Items.Count == 0, $"clearing content and committing should delete text, count={engine.Items.Count}");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(300);
            Assert(engine.Items.Count == 1 && engine.Items[0] is TextAnnotation, $"Ctrl+Z should restore deleted text, count={engine.Items.Count}");
            var restored = (TextAnnotation)engine.Items[0];
            Assert(restored.Id == originalId && restored.Text == oldText && Math.Abs(restored.FontSize - oldFont) < 1e-9, $"restored annotation mismatch: Id={restored.Id}, '{restored.Text}', {restored.FontSize}");
            Console.WriteLine($"  [INFO] blank-delete + Ctrl+Z restore: '{restored.Text}' font {restored.FontSize}");

            // 10) None 工具下双击已提交文字，重新进入 BeginTextEditingExisting
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D6); // '6' toggles Text -> None
            Pump(160);
            Assert(GetField<object>(overlayObj, "_activeTool").ToString() == "None", "pressing 6 again should switch to None tool");
            cbox = AnnotationRenderer.MeasureTextBounds(restored);
            hitX = (int)Math.Round(cbox.X + cbox.Width / 2); hitY = (int)Math.Round(cbox.Y + cbox.Height / 2);
            CanvasClick(overlay, hitX, hitY, 2);
            Pump(300);
            Assert(GetField<bool>(overlayObj, "_isEditingText"), "double-click on committed text under None tool should re-enter editing");
            Assert(GetField<object>(overlayObj, "_activeTool").ToString() == "Text", "double-click re-edit should switch active tool to Text");
            Assert(GetField<Guid?>(overlayObj, "_editingExistingTextId") == originalId, "double-click re-edit should target original Id");
            Assert(overlay.InlineTextBox.Text == oldText && engine.Items.Count == 1, "double-click re-edit content mismatch");
            EnsureForeground(hwnd);
            TypeText("!");
            Pump(80);
            CanvasClick(overlay, 90, 90);
            Pump(300);
            Assert(!GetField<bool>(overlayObj, "_isEditingText") && engine.Items.Count == 1, "double-click edit commit mismatch");
            var afterBang = (TextAnnotation)engine.Items[0];
            Assert(afterBang.Text == oldText + "!" && afterBang.Id == originalId, $"double-click edit should append '!', got '{afterBang.Text}'");
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(280);
            Assert(engine.Items.Count == 1 && ((TextAnnotation)engine.Items[0]).Text == oldText, "Ctrl+Z after double-click edit should restore original text");
            var finalItem = (TextAnnotation)engine.Items[0];
            Console.WriteLine($"  [INFO] double-click re-edit + commit + undo OK: '{afterBang.Text}' -> '{finalItem.Text}'");

            // 11) F3 触发贴图：Pinned + 非空 BaseImage + 正确局部坐标 LocalAnnotations
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.F3); // F3
            PumpUntil(() => !overlay.IsVisible, 4000, "overlay closed after F3 pin");
            Pump(100);
            CaptureResult result = overlay.Result;
            Assert(result.Action == CaptureResultAction.Pinned, $"F3 should yield Pinned, got {result.Action}");
            Assert(result.BaseImage is not null && result.FinalImage is not null && result.LocalAnnotations is not null, "Pinned result must include FinalImage, BaseImage and LocalAnnotations");
            Assert(result.BaseImage!.PixelWidth == sel.Width && result.BaseImage.PixelHeight == sel.Height, $"BaseImage size should equal selection: {result.BaseImage.PixelWidth}x{result.BaseImage.PixelHeight} vs {sel.Width}x{sel.Height}");
            Assert(result.FinalImage!.PixelWidth == sel.Width && result.FinalImage.PixelHeight == sel.Height, "FinalImage size should equal selection");
            byte[] expectedBase = new byte[sel.Width * sel.Height * 4];
            int fullStride = desktop.Stride;
            for (int y = 0; y < sel.Height; y++)
                Buffer.BlockCopy(desktop.BgraPixels, (sel.Y + y) * fullStride + sel.X * 4, expectedBase, y * sel.Width * 4, sel.Width * 4);
            Assert(ReadBgra(result.BaseImage).SequenceEqual(expectedBase), "BaseImage must be the clean cropped desktop without annotations");
            Assert(result.LocalAnnotations!.Count == 1 && result.LocalAnnotations[0] is TextAnnotation, "Pinned LocalAnnotations should contain the committed text");
            var localText = (TextAnnotation)result.LocalAnnotations[0];
            Assert(localText.Id == finalItem.Id && localText.Text == finalItem.Text && localText.FontSize == finalItem.FontSize, "LocalAnnotations content mismatch");
            Assert(Math.Abs(localText.X - (finalItem.X - sel.X)) < 1e-9 && Math.Abs(localText.Y - (finalItem.Y - sel.Y)) < 1e-9, $"local text coordinates wrong: ({localText.X},{localText.Y}) expected ({finalItem.X - sel.X},{finalItem.Y - sel.Y})");
            Assert(result.VirtualPhysicalBounds == desktop.ImageToVirtualRect(sel), "Pinned VirtualPhysicalBounds mismatch");
            Assert(!overlay.IsVisible, "overlay must be closed after pinning");
            Console.WriteLine($"  [INFO] F3 pin: Pinned, BaseImage={result.BaseImage.PixelWidth}x{result.BaseImage.PixelHeight}, localText=({localText.X:F2},{localText.Y:F2}) font={localText.FontSize}, total {sw.ElapsedMilliseconds} ms");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CloseOverlaySafe(overlay);
        }

        // 12) Ctrl+T 第二窗口验证：同样产出 Pinned + BaseImage + LocalAnnotations
        var overlay2 = ShowOverlay(desktop, settings, export);
        try
        {
            IntPtr hwnd2 = new System.Windows.Interop.WindowInteropHelper(overlay2).Handle;
            object o2 = overlay2;
            CanvasDrag(overlay2, 120, 120, 1020, 720, steps: 10);
            Pump(260);
            PhysicalRect sel2 = GetField<PhysicalRect>(o2, "_selection");
            Assert(GetField<object>(o2, "_state").ToString() == "Selected", "second overlay drag select failed");
            EnsureForeground(hwnd2);
            WpfKey(overlay2, Key.D6);
            Pump(120);
            CanvasClick(overlay2, 240, 240);
            Pump(220);
            EnsureForeground(hwnd2);
            TypeText("CtrlT Pin");
            Pump(100);
            CanvasClick(overlay2, 160, 160);
            Pump(280);
            AnnotationEngine eng2 = GetField<AnnotationEngine>(o2, "_engine");
            Assert(!GetField<bool>(o2, "_isEditingText") && eng2.Items.Count == 1, "Ctrl+T scenario should commit one text before pinning");
            var preItem = (TextAnnotation)eng2.Items[0];
            EnsureForeground(hwnd2);
            WpfKey(overlay2, Key.T, ctrl: true); // Ctrl+T
            PumpUntil(() => !overlay2.IsVisible, 4000, "overlay closed after Ctrl+T pin");
            Pump(100);
            CaptureResult r2 = overlay2.Result;
            Assert(r2.Action == CaptureResultAction.Pinned, $"Ctrl+T should yield Pinned, got {r2.Action}");
            Assert(r2.BaseImage is not null && r2.FinalImage is not null && r2.LocalAnnotations is not null, "Ctrl+T Pinned result missing BaseImage/LocalAnnotations");
            Assert(r2.BaseImage!.PixelWidth == sel2.Width && r2.BaseImage.PixelHeight == sel2.Height, "Ctrl+T BaseImage dimensions mismatch");
            Assert(r2.LocalAnnotations!.Count == 1 && r2.LocalAnnotations[0] is TextAnnotation, "Ctrl+T LocalAnnotations missing text");
            var lt2 = (TextAnnotation)r2.LocalAnnotations[0];
            Assert(lt2.Text == "CtrlT Pin" && Math.Abs(lt2.X - (preItem.X - sel2.X)) < 1e-9 && Math.Abs(lt2.Y - (preItem.Y - sel2.Y)) < 1e-9, "Ctrl+T local annotation coords/text mismatch");
            Console.WriteLine($"  [INFO] Ctrl+T pin: Pinned, BaseImage={r2.BaseImage.PixelWidth}x{r2.BaseImage.PixelHeight}, localText=({lt2.X:F2},{lt2.Y:F2})");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CloseOverlaySafe(overlay2);
        }
    }

    // ───────────────────────── STA 集成测试 2：贴图二次编辑（CreateForPinEdit） ─────────────────────────

    private static void TestOverlayPinSecondaryEditSta()
    {
        var settings = new AppSettings();
        var export = new ImageExportService();
        const int PW = 360, PH = 240;
        // 贴图干净底图：低红色调的确定性图案，便于识别文字/标注像素
        byte[] pinBasePx = new byte[PW * PH * 4];
        for (int y = 0; y < PH; y++)
        {
            for (int x = 0; x < PW; x++)
            {
                int i = (y * PW + x) * 4;
                pinBasePx[i] = (byte)(60 + (x / 9) % 40);      // B
                pinBasePx[i + 1] = (byte)(50 + (y / 7) % 40);  // G
                pinBasePx[i + 2] = (byte)(55 + ((x + y) / 13) % 30); // R
                pinBasePx[i + 3] = 255;
            }
        }
        BitmapSource cleanBase = BitmapSource.Create(PW, PH, 96, 96, PixelFormats.Bgra32, null, pinBasePx, PW * 4);
        cleanBase.Freeze();
        var pinBounds = new PhysicalRect(60, 60, PW, PH);
        var virtualBounds = new PhysicalRect(0, 0, 1280, 800);
        var monitors = new[] { new MonitorInfo("PIN_EDIT", virtualBounds, 1.0, 1.0, true) };

        Guid shapeId = Guid.NewGuid(), textId = Guid.NewGuid();
        var originalShape = new ShapeAnnotation
        {
            Id = shapeId, ShapeKind = AnnotationToolKind.Rectangle, StartX = 20, StartY = 20, EndX = 180, EndY = 100,
            StrokeColor = Color.FromRgb(0, 220, 60), StrokeThickness = 4
        };
        var originalText = new TextAnnotation
        {
            Id = textId, X = 40, Y = 130, Text = "PinOldText", FontSize = 28,
            StrokeColor = Color.FromRgb(255, 220, 0), StrokeThickness = 3
        };
        var originalLocal = new List<AnnotationItem> { originalShape, originalText };
        // Pin 文档的初始合成图：形状 + 旧文字（描述中要求 1 形状 + 1 文字标注）
        BitmapSource originalComposited = AnnotationRenderer.RenderOnBaseBitmap(cleanBase, originalLocal);
        byte[] originalCompositePx = ReadBgra(originalComposited);
        byte[] cleanBasePx = ReadBgra(cleanBase);
        Assert(!originalCompositePx.SequenceEqual(cleanBasePx), "fixture: original composited pin must contain baked annotations");
        int CountYellow(byte[] px)
        {
            int n = 0;
            for (int i = 0; i < px.Length; i += 4)
                if (px[i + 2] >= 170 && px[i + 1] >= 140 && px[i] <= 80) n++;
            return n;
        }
        int CountShapeGreen(byte[] px)
        {
            int n = 0;
            for (int i = 0; i < px.Length; i += 4)
                if (px[i + 1] >= 170 && px[i + 2] <= 80 && px[i] <= 80) n++;
            return n;
        }
        int originalYellow = CountYellow(originalCompositePx);
        int originalGreen = CountShapeGreen(originalCompositePx);
        Assert(originalYellow > 40 && originalGreen > 200, $"fixture colors missing: yellow={originalYellow}, green={originalGreen}");

        CapturedDesktop editDesktop = AnnotationRenderer.CreateSyntheticPinEditDesktop(cleanBase, virtualBounds, pinBounds, monitors);
        byte[] desktopBefore = (byte[])editDesktop.BgraPixels.Clone();
        var overlay = CaptureOverlayWindow.CreateForPinEdit(
            editDesktop, pinBounds, cleanBase, originalLocal,
            new ScreenCaptureService(), new WindowDetectorService(), export, settings);
        try
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            ShowAndPump(overlay);
            object o = overlay;
            AnnotationEngine engine = GetField<AnnotationEngine>(o, "_engine");
            // 1) 打开即 Selected 且载入 2 条原标注（平移至桌面坐标、Id 保留、源对象深拷贝隔离）
            Assert(GetField<object>(o, "_state").ToString() == "Selected", $"pin edit should start in Selected, got {GetField<object>(o, "_state")}");
            Assert(GetField<bool>(o, "_hasSelection"), "pin edit should have selection");
            Assert(GetField<PhysicalRect>(o, "_selection") == pinBounds, $"pin edit selection should equal pin bounds, got {GetField<PhysicalRect>(o, "_selection")}");
            Assert(GetField<PhysicalRect?>(o, "_pinEditBounds") == pinBounds, "pin edit bounds field mismatch");
            Assert(GetField<object>(o, "_activeTool").ToString() == "None", "pin edit should start with no active tool");
            Assert(engine.Items.Count == 2, $"pin edit should load 2 original annotations, got {engine.Items.Count}");
            Assert(engine.Items[0] is ShapeAnnotation && engine.Items[0].Id == shapeId, "first loaded annotation should be original shape with preserved Id");
            Assert(engine.Items[1] is TextAnnotation && engine.Items[1].Id == textId, "second loaded annotation should be original text with preserved Id");
            var loadedShape = (ShapeAnnotation)engine.Items[0];
            var loadedText = (TextAnnotation)engine.Items[1];
            Assert(Math.Abs(loadedShape.StartX - 80) < 1e-9 && Math.Abs(loadedShape.StartY - 80) < 1e-9 && Math.Abs(loadedShape.EndX - 240) < 1e-9 && Math.Abs(loadedShape.EndY - 160) < 1e-9, $"loaded shape should be translated to desktop coords, got ({loadedShape.StartX},{loadedShape.StartY})-({loadedShape.EndX},{loadedShape.EndY})");
            Assert(Math.Abs(loadedText.X - 100) < 1e-9 && Math.Abs(loadedText.Y - 190) < 1e-9 && loadedText.Text == "PinOldText" && loadedText.FontSize == 28, $"loaded text should be translated to desktop coords, got ({loadedText.X},{loadedText.Y}) '{loadedText.Text}' {loadedText.FontSize}");
            // 源标注被修改不得影响已载入引擎（深拷贝）
            originalShape.StartX = 999;
            originalText.Text = "源对象被改";
            Assert(((ShapeAnnotation)engine.Items[0]).StartX == 80 && ((TextAnnotation)engine.Items[1]).Text == "PinOldText", "pin edit must deep-clone existing annotations");
            originalShape.StartX = 20;
            originalText.Text = "PinOldText";
            Console.WriteLine($"  [INFO] PinEdit opened: Selected, annotations={engine.Items.Count}, shape=({loadedShape.StartX},{loadedShape.StartY})-({loadedShape.EndX},{loadedShape.EndY}), text=({loadedText.X},{loadedText.Y})");

            // 2) 载入的原标注可 Ctrl+Z 撤销、Ctrl+Y 重做
            IntPtr hwnd = new System.Windows.Interop.WindowInteropHelper(overlay).Handle;
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Z, ctrl: true); // Ctrl+Z: 撤销最后载入的原始文字标注
            Pump(160);
            Assert(engine.Items.Count == 1 && engine.Items[0].Id == shapeId, $"Ctrl+Z should undo the last preloaded original annotation, count={engine.Items.Count}");
            Assert(GetField<object>(o, "_state").ToString() == "Selected", "undo of preloaded item must keep Selected state in pin edit");
            WpfKey(overlay, Key.Y, ctrl: true); // Ctrl+Y: 重做恢复
            Pump(160);
            Assert(engine.Items.Count == 2 && engine.Items[1].Id == textId && ((TextAnnotation)engine.Items[1]).Text == "PinOldText", "Ctrl+Y should restore the undone original annotation");
            Console.WriteLine("  [INFO] preloaded original annotation Ctrl+Z undo / Ctrl+Y redo OK");

            // 3) 进入文字工具，单击原文字进入重编
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D6); // '6' -> Text tool
            Pump(160);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Text", "key 6 should activate Text tool in pin edit");
            var hitOriginal = (TextAnnotation)engine.Items[1];
            Rect hitBox = AnnotationRenderer.MeasureTextBounds(hitOriginal);
            double hitX = hitBox.X + hitBox.Width / 2, hitY = hitBox.Y + hitBox.Height / 2;
            CanvasClick(overlay, hitX, hitY);
            Pump(220);
            Assert(GetField<bool>(o, "_isEditingText"), $"clicking original text should enter editing in pin edit at ({hitX:F1},{hitY:F1})");
            Assert(GetField<Guid?>(o, "_editingExistingTextId") == textId, "pin edit re-edit should target original text Id");
            Assert(overlay.InlineTextBox.Text == "PinOldText" && engine.Items.Count == 2, "pin edit re-edit must load original text without duplicating");
            // 输入新内容 + 加大字号 64
            EnsureForeground(hwnd);
            WpfSelectAll();
            Pump(60);
            TypeText("PinNewText v2");
            Pump(100);
            Assert(overlay.InlineTextBox.Text == "PinNewText v2", $"pin edit content typing mismatch: '{overlay.InlineTextBox.Text}'");
            ElementClick(overlay, overlay.FontSizeInputBox);
            Pump(80);
            EnsureForeground(hwnd);
            WpfSelectAll();
            TypeText("64");
            WpfKey(overlay, Key.Enter);
            Pump(200);
            Assert(GetField<bool>(o, "_isEditingText") && engine.Items.Count == 2, "pin edit font change must not commit");
            Assert(GetProp<double>(o, "CurrentFontSize") == 64 && overlay.FontSizeInputBox.Text == "64", $"pin edit font should be 64, got {GetProp<double>(o, "CurrentFontSize")} / '{overlay.FontSizeInputBox.Text}'");
            // Ctrl+Enter 提交文字修改（编辑态真实键盘提交路径）
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Enter, ctrl: true);
            Pump(240);
            Assert(!GetField<bool>(o, "_isEditingText"), "Ctrl+Enter should commit pin edit text");
            Assert(engine.Items.Count == 2, $"pin edit text commit must update in place, count={engine.Items.Count}");
            var edited = (TextAnnotation)engine.Items[1];
            Assert(edited.Id == textId && edited.Text == "PinNewText v2" && edited.FontSize == 64, $"edited text mismatch: Id={edited.Id}, '{edited.Text}', {edited.FontSize}");
            Assert(Math.Abs(edited.X - loadedText.X) < 1e-6 && Math.Abs(edited.Y - loadedText.Y) < 1e-6, $"pin edit text should keep position: ({edited.X},{edited.Y}) vs ({loadedText.X},{loadedText.Y})");
            // Ctrl+Z 撤销这次修改（回到旧文字/旧字号），Ctrl+Y 重做
            WpfKey(overlay, Key.Z, ctrl: true);
            Pump(200);
            var reverted = (TextAnnotation)engine.Items[1];
            Assert(reverted.Id == textId && reverted.Text == "PinOldText" && reverted.FontSize == 28, $"Ctrl+Z should revert pin text edit to original, got '{reverted.Text}' {reverted.FontSize}");
            WpfKey(overlay, Key.Y, ctrl: true);
            Pump(200);
            var redone = (TextAnnotation)engine.Items[1];
            Assert(redone.Id == textId && redone.Text == "PinNewText v2" && redone.FontSize == 64, $"Ctrl+Y should reapply pin text edit, got '{redone.Text}' {redone.FontSize}");
            Console.WriteLine($"  [INFO] pin text re-edit: 'PinOldText'/28 -> 'PinNewText v2'/64 (undo/redo verified)");

            // 4) 新增一条矩形标注（真实拖拽）
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.D1); // '1' -> Rectangle tool
            Pump(160);
            Assert(GetField<object>(o, "_activeTool").ToString() == "Rectangle", "key 1 should activate Rectangle tool");
            CanvasDrag(overlay, 230, 90, 390, 170, steps: 8);
            Pump(200);
            Assert(engine.Items.Count == 3, $"drawing a new rectangle in pin edit should add a 3rd annotation, count={engine.Items.Count}");
            Assert(engine.Items[2] is ShapeAnnotation addedShape && addedShape.ShapeKind == AnnotationToolKind.Rectangle, "new annotation should be a rectangle");
            var added = (ShapeAnnotation)engine.Items[2];
            Assert(added.StartX >= 229 && added.StartX <= 231 && added.StartY >= 89 && added.StartY <= 91 && added.EndX >= 389 && added.EndX <= 391 && added.EndY >= 169 && added.EndY <= 171, $"new rectangle coords mismatch: ({added.StartX},{added.StartY})-({added.EndX},{added.EndY})");
            Assert(engine.Items[0].Id == shapeId && engine.Items[1].Id == textId, "adding must preserve original item order");
            Console.WriteLine($"  [INFO] pin edit added rectangle: ({added.StartX:F1},{added.StartY:F1})-({added.EndX:F1},{added.EndY:F1}), total items={engine.Items.Count}");

            // 5) Enter 完成 → PinEditApplied，FinalImage / BaseImage / LocalAnnotations 全部更新且像素真实生效
            EnsureForeground(hwnd);
            WpfKey(overlay, Key.Enter); // Enter
            PumpUntil(() => !overlay.IsVisible, 4000, "pin edit overlay closed after Enter");
            Pump(120);
            CaptureResult result = overlay.Result;
            Assert(result.Action == CaptureResultAction.PinEditApplied, $"Enter in pin edit should yield PinEditApplied, got {result.Action}");
            Assert(result.FinalImage is not null && result.BaseImage is not null && result.LocalAnnotations is not null, "PinEditApplied must carry FinalImage/BaseImage/LocalAnnotations");
            Assert(result.BaseImage!.PixelWidth == PW && result.BaseImage.PixelHeight == PH, "uncropped pin edit BaseImage should keep original pin dimensions");
            Assert(ReadBgra(result.BaseImage).SequenceEqual(cleanBasePx), "uncropped pin edit BaseImage must equal the clean pin base pixels");
            Assert(result.FinalImage!.PixelWidth == PW && result.FinalImage.PixelHeight == PH, "FinalImage dimensions should match pin");
            Assert(result.VirtualPhysicalBounds == editDesktop.ImageToVirtualRect(pinBounds), $"PinEditApplied bounds mismatch: {result.VirtualPhysicalBounds}");
            var local = result.LocalAnnotations!;
            Assert(local.Count == 3, $"LocalAnnotations should contain 3 items, got {local.Count}");
            Assert(local[0] is ShapeAnnotation, "LocalAnnotations[0] should be the original shape");
            var ls = (ShapeAnnotation)local[0];
            Assert(ls.Id == shapeId && Math.Abs(ls.StartX - 20) < 1e-9 && Math.Abs(ls.StartY - 20) < 1e-9 && Math.Abs(ls.EndX - 180) < 1e-9 && Math.Abs(ls.EndY - 100) < 1, $"LocalAnnotations[0] shape mismatch: ({ls.StartX},{ls.StartY})-({ls.EndX},{ls.EndY})");
            Assert(local[1] is TextAnnotation, "LocalAnnotations[1] should be the edited text");
            var lt = (TextAnnotation)local[1];
            Assert(lt.Id == textId && lt.Text == "PinNewText v2" && lt.FontSize == 64 && Math.Abs(lt.X - 40) < 1e-6 && Math.Abs(lt.Y - 130) < 1e-6, $"LocalAnnotations[1] text mismatch: Id={lt.Id}, '{lt.Text}', font={lt.FontSize}, pos=({lt.X},{lt.Y})");
            Assert(local[2] is ShapeAnnotation, "LocalAnnotations[2] should be the added rectangle");
            var la = (ShapeAnnotation)local[2];
            Assert(la.Id == added.Id && Math.Abs(la.StartX - 170) < 2 && Math.Abs(la.StartY - 30) < 2 && Math.Abs(la.EndX - 330) < 2 && Math.Abs(la.EndY - 110) < 2, $"LocalAnnotations[2] rect mismatch: ({la.StartX},{la.StartY})-({la.EndX},{la.EndY})");
            byte[] finalPx = ReadBgra(result.FinalImage);
            int finalYellow = CountYellow(finalPx);
            int finalGreen = CountShapeGreen(finalPx);
            int diffFromOriginal = 0, diffFromBase = 0;
            for (int i = 0; i < finalPx.Length; i += 4)
            {
                if (finalPx[i] != originalCompositePx[i] || finalPx[i + 1] != originalCompositePx[i + 1] || finalPx[i + 2] != originalCompositePx[i + 2] || finalPx[i + 3] != originalCompositePx[i + 3]) diffFromOriginal++;
                if (finalPx[i] != cleanBasePx[i] || finalPx[i + 1] != cleanBasePx[i + 1] || finalPx[i + 2] != cleanBasePx[i + 2] || finalPx[i + 3] != cleanBasePx[i + 3]) diffFromBase++;
            }
            Assert(finalYellow > originalYellow * 2, $"enlarged text (28->64) should paint far more yellow pixels: {originalYellow} -> {finalYellow}");
            Assert(finalGreen >= originalGreen - 80 && finalGreen > originalGreen / 2, $"original green shape should remain visible (new rect border may overlap a few edge pixels): {originalGreen} -> {finalGreen}");
            Assert(diffFromOriginal > 2000, $"FinalImage must visibly differ from original composited pin, diffPixels={diffFromOriginal}");
            Assert(diffFromBase > 5000, $"FinalImage must differ broadly from clean base, diffPixels={diffFromBase}");
            // 独立再渲染一次对照像素级一致
            byte[] expectedFinal = ReadBgra(AnnotationRenderer.RenderOnBaseBitmap(result.BaseImage, local));
            Assert(finalPx.SequenceEqual(expectedFinal), "PinEditApplied FinalImage must equal RenderOnBaseBitmap(BaseImage, LocalAnnotations) pixel-for-pixel");
            // 新矩形边框（图像局部坐标 170..330 x 30..110）在 FinalImage 上真实可见：取上边框附近任一变化像素
            int probeX = 170 + 10, probeY = 30; // 新增矩形上边框
            bool borderChanged = false;
            for (int dy = -3; dy <= 3 && !borderChanged; dy++)
                for (int dx = 0; dx < 20 && !borderChanged; dx++)
                {
                    int px = probeX + dx, py = probeY + dy;
                    if (px < 0 || py < 0 || px >= PW || py >= PH) continue;
                    int i = (py * PW + px) * 4;
                    if (finalPx[i] != originalCompositePx[i] || finalPx[i + 1] != originalCompositePx[i + 1] || finalPx[i + 2] != originalCompositePx[i + 2]) borderChanged = true;
                }
            Assert(borderChanged, "new rectangle border pixels should be baked into FinalImage");
            Console.WriteLine($"  [INFO] PinEditApplied: 3 local annotations, FinalImage={PW}x{PH}, yellow {originalYellow}->{finalYellow}, green {originalGreen}->{finalGreen}, diffFromOriginal={diffFromOriginal}, diffFromBase={diffFromBase}");
        }
        finally
        {
            CaptureOverlayWindow.TestMousePositionResolver = null;
            CloseOverlaySafe(overlay);
        }

        // 6) Esc 取消二次编辑 → Cancelled，不产生 PinEditApplied
        var cancelOverlay = CaptureOverlayWindow.CreateForPinEdit(
            editDesktop, pinBounds, cleanBase, originalLocal,
            new ScreenCaptureService(), new WindowDetectorService(), export, settings);
        try
        {
            ShowAndPump(cancelOverlay);
            object co = cancelOverlay;
            Assert(GetField<object>(co, "_state").ToString() == "Selected" && GetField<AnnotationEngine>(co, "_engine").Items.Count == 2, "cancel scenario failed to initialize pin edit");
            IntPtr hwnd2 = new System.Windows.Interop.WindowInteropHelper(cancelOverlay).Handle;
            EnsureForeground(hwnd2);
            WpfKey(cancelOverlay, Key.Escape); // Esc
            PumpUntil(() => !cancelOverlay.IsVisible, 4000, "pin edit overlay closed after Esc");
            Pump(100);
            Assert(cancelOverlay.Result.Action == CaptureResultAction.Cancelled, $"Esc in pin edit should yield Cancelled, got {cancelOverlay.Result.Action}");
            Assert(cancelOverlay.Result.FinalImage is null && cancelOverlay.Result.BaseImage is null && cancelOverlay.Result.LocalAnnotations is null, "Cancelled result must not carry updated images/annotations");
            Assert(editDesktop.BgraPixels.SequenceEqual(desktopBefore), "pin edit cancel/apply must not mutate source edit desktop pixels");
            Console.WriteLine("  [INFO] PinEdit Esc -> Cancelled verified");
        }
        finally
        {
            CloseOverlaySafe(cancelOverlay);
        }
    }

}
