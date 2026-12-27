using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QQSnap.Models;
using QQSnap.Rendering;
using QQSnap.Services;
using QQSnap.UI;
using IOPath = System.IO.Path;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;
using WpfMessageBoxButton = System.Windows.MessageBoxButton;
using WpfMessageBoxImage = System.Windows.MessageBoxImage;

namespace QQSnap;

/// <summary>
/// 应用主控：单实例互斥 → 配置加载 → 全局热键注册 → 托盘常驻；统一编排截图、贴图窗、设置与退出清理。
/// 支持 --capture-once（启动后立即发起一次截图）与 --smoke-check（核心初始化完成后静默退出码 0）。
/// </summary>
public partial class App : WpfApplication
{
    private const string GlobalMutexName = @"Global\QQSnap_SingleInstance_Mutex_v1";
    private const string LocalMutexName = @"Local\QQSnap_SingleInstance_Mutex_v1";

    private Mutex? _instanceMutex;
    private bool _ownsMutex;

    private SettingsService? _settingsService;
    private AppSettings _settings = new();
    private ScreenCaptureService? _captureService;
    private WindowDetectorService? _windowDetector;
    private GlobalHotkeyService? _hotkeyService;
    private IGlobalHotkeyService? _pinHotkeyService;
    private ImageExportService? _exportService;
    private TrayService? _trayService;
    private SettingsWindow? _settingsWindow;
    private readonly List<PinWindow> _pinWindows = new();

    private bool _isCapturing;
    private bool _isExiting;
    private bool _cleanedUp;
    private bool _smokeCheck;
    private bool _captureOnce;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _smokeCheck = HasArgument(e.Args, "--smoke-check");
        _captureOnce = HasArgument(e.Args, "--capture-once");

        if (!TryAcquireSingleInstance())
        {
            if (!_smokeCheck)
            {
                try
                {
                    WpfMessageBox.Show(
                        "QQSnap 已在运行，请查看系统托盘图标。\n如需再次截图，直接按全局热键或单击托盘图标即可。",
                        "QQSnap 已在运行",
                        WpfMessageBoxButton.OK,
                        WpfMessageBoxImage.Information);
                }
                catch
                {
                    // 提示框不可用时静默退出，保证单实例语义。
                }
            }
            ShutdownWithCode(_smokeCheck ? 2 : 0);
            return;
        }

        DispatcherUnhandledException += OnDispatcherUnhandledException;

        try
        {
            InitializeCoreServices();
        }
        catch (Exception ex)
        {
            TryLog("启动初始化失败", ex);
            if (!_smokeCheck)
            {
                try
                {
                    WpfMessageBox.Show(
                        "QQSnap 启动失败：\n" + ex.Message,
                        "QQSnap",
                        WpfMessageBoxButton.OK,
                        WpfMessageBoxImage.Error);
                }
                catch
                {
                    // 忽略提示框自身的异常，按失败码退出。
                }
            }
            ShutdownWithCode(1);
            return;
        }

        if (_smokeCheck)
        {
            // 配置、热键、托盘已完成真实初始化；不弹任何阻塞对话框，立即以 0 干净退出。
            ShutdownWithCode(0);
            return;
        }

        if (_captureOnce)
        {
            // 等托盘消息循环启动后再发起截图，应用随后继续托盘常驻（贴图窗保持可用）。
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(StartCapture));
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Cleanup();
        base.OnExit(e);
    }

    // ───────────────────────── 启动初始化 ─────────────────────────

    private void InitializeCoreServices()
    {
        _settingsService = new SettingsService();
        _settings = _settingsService.Load();
        _captureService = new ScreenCaptureService();
        _windowDetector = new WindowDetectorService();
        _exportService = new ImageExportService();

        _hotkeyService = new GlobalHotkeyService();
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;
        _pinHotkeyService = new GlobalHotkeyService();
        _pinHotkeyService.HotkeyPressed += OnPinHotkeyPressed;

        string hotkeyDisplay = _settings.GetHotkeyDisplayString();
        string pinHotkeyDisplay = _settings.GetPinHotkeyDisplayString();
        bool hotkeyRegistered = _hotkeyService.Register(_settings.CaptureHotkeyModifiers, _settings.CaptureHotkeyVirtualKey);
        string? hotkeyError = hotkeyRegistered ? null : (_hotkeyService.LastError ?? "未知原因");
        bool pinHotkeyRegistered = _pinHotkeyService.Register(_settings.PinHotkeyModifiers, _settings.PinHotkeyVirtualKey);
        string? pinHotkeyError = pinHotkeyRegistered ? null : (_pinHotkeyService.LastError ?? "未知原因");

        _trayService = new TrayService(
            StartCapture,
            CloseAllPins,
            OpenSaveFolder,
            OpenSettings,
            ExitApplication);
        _trayService.PinClipboardRequested += OnPinClipboardRequested;
        _trayService.UpdateHotkeyTooltip(hotkeyDisplay, pinHotkeyDisplay);

        if (_smokeCheck) return;

        if (hotkeyRegistered && pinHotkeyRegistered)
        {
            _trayService.ShowNotification(
                "QQSnap",
                $"QQSnap 已就绪，按 {hotkeyDisplay} 开始截图，按 {pinHotkeyDisplay} 贴出剪贴板图像");
        }
        else
        {
            var failures = new List<string>();
            if (!hotkeyRegistered)
                failures.Add($"截图热键 {hotkeyDisplay} 注册失败：{hotkeyError} 可单击托盘图标截图，或打开「设置...」更换热键。");
            if (!pinHotkeyRegistered)
                failures.Add($"贴图热键 {pinHotkeyDisplay} 注册失败：{pinHotkeyError} 仍可通过托盘菜单「剪贴板贴图」贴图，或打开「设置...」更换热键。");
            _trayService.ShowNotification("QQSnap 热键未生效", string.Join(" ", failures), isError: true);
        }
    }

    private bool TryAcquireSingleInstance()
    {
        foreach (string name in new[] { GlobalMutexName, LocalMutexName })
        {
            try
            {
                var mutex = new Mutex(initiallyOwned: true, name, out bool createdNew);
                if (!createdNew)
                {
                    // 同名互斥体已存在：另一实例正在运行。
                    mutex.Dispose();
                    return false;
                }
                _instanceMutex = mutex;
                _ownsMutex = true;
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                // 无权限访问 Global\ 命名空间：退回当前会话 Local\ 继续做单实例保护。
                continue;
            }
            catch (AbandonedMutexException)
            {
                // 上一实例异常终止遗留的已放弃互斥体：系统已将其释放，这里按唯一实例继续。
                return true;
            }
            catch
            {
                // 创建命名互斥体失败不应阻断工具启动。
                return true;
            }
        }
        return true;
    }

    // ───────────────────────── 截图主流程 ─────────────────────────

    private void OnHotkeyPressed(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) StartCapture();
        else Dispatcher.BeginInvoke(new Action(StartCapture));
    }

    private void OnPinHotkeyPressed(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) PinFromClipboard();
        else Dispatcher.BeginInvoke(new Action(PinFromClipboard));
    }

    private void OnPinClipboardRequested(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) PinFromClipboard();
        else Dispatcher.BeginInvoke(new Action(PinFromClipboard));
    }

    // ───────────────────────── 剪贴板一键贴图 ─────────────────────────

    /// <summary>读取剪贴板图像并在鼠标所在屏幕居中贴出；支持无损二次编辑。</summary>
    private void PinFromClipboard()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(PinFromClipboard));
            return;
        }
        if (_isCapturing || _isExiting || _settingsWindow is not null) return;
        if (_exportService is null) return;

        try
        {
            if (!_exportService.TryGetClipboardImage(out BitmapSource? img, out string? error) || img is null)
            {
                string detail = string.IsNullOrWhiteSpace(error) ? "请先复制一张图片到剪贴板。" : error;
                TryNotify("QQSnap 剪贴板贴图", "剪贴板暂无可贴图图像：" + detail, isError: true);
                return;
            }

            CreateAndTrackPinWindow(img, ComputeClipboardPinBounds(img), img, null);
        }
        catch (Exception ex)
        {
            TryLog("剪贴板贴图失败", ex);
            TryNotify("QQSnap 剪贴板贴图", "剪贴板暂无可贴图图像：" + ex.Message, isError: true);
        }
    }

    /// <summary>在鼠标所在屏幕（不可用时退回主屏）工作区居中放置剪贴板贴图；超出屏幕时左上角对齐。</summary>
    private static PhysicalRect ComputeClipboardPinBounds(BitmapSource image)
    {
        int pixelWidth = Math.Max(1, image.PixelWidth);
        int pixelHeight = Math.Max(1, image.PixelHeight);

        System.Drawing.Rectangle area = System.Drawing.Rectangle.Empty;
        try
        {
            System.Drawing.Point cursor = System.Windows.Forms.Cursor.Position;
            System.Windows.Forms.Screen? screen = System.Windows.Forms.Screen.FromPoint(cursor);
            if (screen is not null) area = screen.WorkingArea;
        }
        catch
        {
            // 无鼠标/桌面信息时退回主屏。
        }
        if (area.Width <= 0 || area.Height <= 0)
        {
            try
            {
                area = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? System.Drawing.Rectangle.Empty;
            }
            catch
            {
                area = System.Drawing.Rectangle.Empty;
            }
        }
        if (area.Width <= 0 || area.Height <= 0)
            area = new System.Drawing.Rectangle(0, 0, 1920, 1080);

        int left = pixelWidth <= area.Width ? area.Left + (area.Width - pixelWidth) / 2 : area.Left;
        int top = pixelHeight <= area.Height ? area.Top + (area.Height - pixelHeight) / 2 : area.Top;
        if (pixelWidth <= area.Width) left = Math.Clamp(left, area.Left, area.Right - pixelWidth);
        if (pixelHeight <= area.Height) top = Math.Clamp(top, area.Top, area.Bottom - pixelHeight);
        return new PhysicalRect(left, top, pixelWidth, pixelHeight);
    }

    /// <summary>统一创建并追踪贴图窗口：正常截图贴图与剪贴板贴图均挂载无损二次编辑回调。</summary>
    private void CreateAndTrackPinWindow(
        BitmapSource image,
        PhysicalRect? bounds,
        BitmapSource? baseImage,
        IReadOnlyList<AnnotationItem>? annotations)
    {
        if (image is null || _exportService is null) return;
        PinWindow? pin = null;
        try
        {
            pin = new PinWindow(
                image,
                bounds,
                _exportService,
                _settings,
                CloseAllPins,
                baseImage: baseImage ?? image,
                annotations: annotations,
                onEditRequested: BeginPinSecondaryEdit);
            pin.Closed += PinWindow_Closed;
            _pinWindows.Add(pin);
            pin.Show();
        }
        catch (Exception ex)
        {
            if (pin is not null)
            {
                // Show 失败：撤销登记，避免残留幽灵贴图占用列表或再次被 Hide/Show。
                pin.Closed -= PinWindow_Closed;
                _pinWindows.Remove(pin);
                try { pin.Close(); } catch { /* 窗口可能尚未创建句柄 */ }
            }
            TryLog("创建贴图窗口失败", ex);
            TryNotify("QQSnap 贴图失败", ex.Message, isError: true);
        }
    }

    // ───────────────────────── 贴图无损二次编辑 ─────────────────────────

    /// <summary>
    /// 隐藏全部贴图 → 截取干净桌面并把目标贴图无损底图叠回 → 打开覆盖层二次标注 → 就地回写贴图文档。
    /// </summary>
    private void BeginPinSecondaryEdit(PinWindow targetPin)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => BeginPinSecondaryEdit(targetPin)));
            return;
        }
        if (targetPin is null || targetPin.IsDisposed) return;
        if (_isCapturing || _isExiting || _settingsWindow is not null) return;
        if (_captureService is null || _windowDetector is null || _exportService is null) return;

        _isCapturing = true;
        var hiddenPins = new List<PinWindow>();
        try
        {
            // 先隐藏全部可见贴图（含目标贴图），避免置顶贴图混入背景或遮挡编辑画面。
            foreach (PinWindow pin in _pinWindows.ToArray())
            {
                try
                {
                    if (!pin.IsDisposed && pin.IsVisible)
                    {
                        pin.Hide();
                        hiddenPins.Add(pin);
                    }
                }
                catch
                {
                    // 单个贴图隐藏失败不阻断二次编辑。
                }
            }
            if (!hiddenPins.Contains(targetPin) && !targetPin.IsDisposed)
            {
                try { targetPin.Hide(); hiddenPins.Add(targetPin); } catch { /* 已释放或句柄不可用 */ }
            }

            // 让布局与 DWM 合成一帧，确保 GDI BitBlt 不会抓到刚隐藏的贴图残影。
            Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
            Thread.Sleep(70);

            CapturedDesktop desktop = _captureService.CaptureVirtualDesktop();
            int desktopWidth = desktop.VirtualBounds.Width;
            int desktopHeight = desktop.VirtualBounds.Height;
            BitmapSource pinBase = targetPin.BaseImage;
            int baseW = Math.Max(1, pinBase.PixelWidth);
            int baseH = Math.Max(1, pinBase.PixelHeight);
            PhysicalRect pinBounds = targetPin.CurrentVirtualPhysicalBounds;
            double centerX = pinBounds.X + pinBounds.Width / 2.0;
            double centerY = pinBounds.Y + pinBounds.Height / 2.0;

            CapturedDesktop editDesktop;
            PhysicalRect pinPlacement;
            if (baseW <= desktopWidth && baseH <= desktopHeight)
            {
                // 底图可完整放进桌面：按当前贴图中心定位到桌面局部坐标并夹紧在桌面范围内。
                double localCenterX = centerX - desktop.VirtualBounds.X;
                double localCenterY = centerY - desktop.VirtualBounds.Y;
                int left = (int)Math.Round(localCenterX - baseW / 2.0, MidpointRounding.AwayFromZero);
                int top = (int)Math.Round(localCenterY - baseH / 2.0, MidpointRounding.AwayFromZero);
                left = Math.Clamp(left, 0, desktopWidth - baseW);
                top = Math.Clamp(top, 0, desktopHeight - baseH);
                pinPlacement = new PhysicalRect(left, top, baseW, baseH);
                editDesktop = AnnotationRenderer.CreatePinEditDesktop(desktop, pinBase, pinPlacement);
            }
            else
            {
                // 贴图大于桌面：构造四周留足编辑边距的合成画布，并把底图居中放置。
                const int margin = 80;
                int canvasWidth = Math.Max(desktopWidth, baseW + margin * 2);
                int canvasHeight = Math.Max(desktopHeight, baseH + margin * 2);
                int localLeft = Math.Max(0, (canvasWidth - baseW) / 2);
                int localTop = Math.Max(0, (canvasHeight - baseH) / 2);
                pinPlacement = new PhysicalRect(localLeft, localTop, baseW, baseH);
                var syntheticBounds = new PhysicalRect(desktop.VirtualBounds.X, desktop.VirtualBounds.Y, canvasWidth, canvasHeight);
                editDesktop = AnnotationRenderer.CreateSyntheticPinEditDesktop(pinBase, syntheticBounds, pinPlacement, desktop.Monitors);
            }

            CaptureOverlayWindow overlay = CaptureOverlayWindow.CreateForPinEdit(
                editDesktop,
                pinPlacement,
                pinBase,
                targetPin.Annotations,
                _captureService,
                _windowDetector,
                _exportService,
                _settings);
            overlay.ShowDialog();

            CaptureResult? result = overlay.Result;
            if (result is not null &&
                result.Action != CaptureResultAction.Cancelled &&
                result.FinalImage is not null &&
                !targetPin.IsDisposed)
            {
                targetPin.UpdateDocument(
                    result.BaseImage ?? result.FinalImage,
                    result.LocalAnnotations ?? Array.Empty<AnnotationItem>(),
                    result.FinalImage);
            }
        }
        catch (Exception ex)
        {
            TryLog("贴图二次编辑异常", ex);
            TryNotify("QQSnap 二次编辑失败", ex.Message, isError: true);
        }
        finally
        {
            foreach (PinWindow pin in hiddenPins)
            {
                if (_isExiting || pin.IsDisposed) continue;
                try { pin.Show(); } catch { /* 贴图可能在编辑期间被关闭 */ }
            }
            if (!_isExiting && !targetPin.IsDisposed)
            {
                try { targetPin.Activate(); } catch { /* 激活失败不影响恢复 */ }
            }
            _isCapturing = false;
        }
    }

    private void StartCapture()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(StartCapture));
            return;
        }

        if (_isCapturing || _isExiting) return;
        if (_settingsWindow is not null)
        {
            // 设置对话框打开时禁止截图（热键录制期间不抢焦点），把设置窗口带回前台。
            try { _settingsWindow.Activate(); } catch { }
            return;
        }
        if (_captureService is null || _windowDetector is null || _exportService is null) return;

        _isCapturing = true;
        var hiddenPins = new List<PinWindow>();
        CaptureResult? result = null;
        try
        {
            // 短暂隐藏已有贴图并记录，避免置顶贴图遮挡取景或混入待截画面；遮罩关闭后按原顺序恢复。
            foreach (PinWindow pin in _pinWindows.ToArray())
            {
                try
                {
                    if (pin.IsVisible)
                    {
                        pin.Hide();
                        hiddenPins.Add(pin);
                    }
                }
                catch
                {
                    // 单个贴图隐藏失败不阻断截图。
                }
            }
            if (hiddenPins.Count > 0)
            {
                // 让布局与 DWM 合成一帧，确保 GDI BitBlt 不会抓到刚隐藏的贴图残影。
                Dispatcher.Invoke(DispatcherPriority.Render, new Action(() => { }));
                Thread.Sleep(70);
            }

            CapturedDesktop desktop = _captureService.CaptureVirtualDesktop();
            IReadOnlyList<WindowCandidate> candidates = _windowDetector.EnumerateWindows(Environment.ProcessId);
            var overlay = new CaptureOverlayWindow(desktop, candidates, _captureService, _windowDetector, _exportService, _settings);
            overlay.ShowDialog();
            result = overlay.Result;
        }
        catch (Exception ex)
        {
            TryLog("截图流程异常", ex);
            try { _trayService?.ShowNotification("QQSnap 截图失败", ex.Message, isError: true); } catch { }
        }
        finally
        {
            foreach (PinWindow pin in hiddenPins)
            {
                if (_isExiting) continue;
                try { pin.Show(); } catch { /* 贴图可能在截图期间被关闭 */ }
            }
            _isCapturing = false;
        }

        if (result is not null)
        {
            DispatchCaptureResult(result);
        }
    }

    private void DispatchCaptureResult(CaptureResult result)
    {
        switch (result.Action)
        {
            case CaptureResultAction.Pinned:
                CreatePinWindow(result);
                break;

            case CaptureResultAction.Saved:
                string savedMessage = string.IsNullOrWhiteSpace(result.SavedFilePath)
                    ? "截图已保存。"
                    : $"截图已保存到：{result.SavedFilePath}";
                TryNotify("QQSnap 已保存截图", savedMessage);
                break;

            default:
                break;
        }
    }

    private void CreatePinWindow(CaptureResult result)
    {
        if (result.FinalImage is null || _exportService is null) return;
        CreateAndTrackPinWindow(result.FinalImage, result.VirtualPhysicalBounds, result.BaseImage, result.LocalAnnotations);
    }

    private void PinWindow_Closed(object? sender, EventArgs e)
    {
        if (sender is PinWindow pin)
        {
            pin.Closed -= PinWindow_Closed;
            _pinWindows.Remove(pin);
        }
    }

    private void CloseAllPins()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(CloseAllPins));
            return;
        }
        foreach (PinWindow pin in _pinWindows.ToArray())
        {
            try { pin.Close(); } catch { /* 容忍已关闭的贴图 */ }
        }
        _pinWindows.Clear();
    }

    // ───────────────────────── 托盘动作：目录 / 设置 / 退出 ─────────────────────────

    private void OpenSaveFolder()
    {
        try
        {
            string directory = _settings.DefaultSaveDirectory;
            if (string.IsNullOrWhiteSpace(directory))
                directory = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "QQSnap");
            directory = Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"'));
            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            TryLog("打开保存目录失败", ex);
            TryNotify("QQSnap 无法打开保存目录", ex.Message, isError: true);
        }
    }

    private void OpenSettings()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(OpenSettings));
            return;
        }
        if (_settingsWindow is not null || _isExiting) return;

        // 录制新热键期间必须暂时反注册旧热键：否则与旧热键相同的组合会被系统截走，录制框收不到按键。
        try { _hotkeyService?.Unregister(); } catch (Exception ex) { TryLog("打开设置前反注册热键失败", ex); }
        try { _pinHotkeyService?.Unregister(); } catch (Exception ex) { TryLog("打开设置前反注册贴图热键失败", ex); }

        var window = new SettingsWindow(_settings);
        _settingsWindow = window;
        try
        {
            bool? accepted = window.ShowDialog();
            if (_isExiting) return; // 退出流程中：热键重注册/配置写入交由 OnExit 的 Cleanup 统一收尾。
            if (accepted == true && window.UpdatedSettings is AppSettings updated)
            {
                ApplyUpdatedSettings(updated);
            }
            else
            {
                RestoreCurrentHotkey();
            }
        }
        catch (Exception ex)
        {
            TryLog("设置窗口异常", ex);
            if (!_isExiting)
            {
                RestoreCurrentHotkey();
                TryNotify("QQSnap 设置异常", ex.Message, isError: true);
            }
        }
        finally
        {
            _settingsWindow = null;
        }
    }

    private void RestoreCurrentHotkey()
    {
        if (_isExiting) return;
        if (_hotkeyService is not null)
        {
            try
            {
                bool ok = _hotkeyService.Register(_settings.CaptureHotkeyModifiers, _settings.CaptureHotkeyVirtualKey);
                if (!ok)
                {
                    TryNotify(
                        "QQSnap 热键未生效",
                        $"全局热键 {_settings.GetHotkeyDisplayString()} 恢复失败：{_hotkeyService.LastError ?? "未知原因"} 可打开「设置...」更换热键，或单击托盘图标截图。",
                        isError: true);
                }
            }
            catch (Exception ex)
            {
                TryLog("恢复热键失败", ex);
            }
        }
        if (_pinHotkeyService is not null)
        {
            try
            {
                bool ok = _pinHotkeyService.Register(_settings.PinHotkeyModifiers, _settings.PinHotkeyVirtualKey);
                if (!ok)
                {
                    TryNotify(
                        "QQSnap 贴图热键未生效",
                        $"全局贴图热键 {_settings.GetPinHotkeyDisplayString()} 恢复失败：{_pinHotkeyService.LastError ?? "未知原因"} 仍可通过托盘菜单「剪贴板贴图」贴图，或打开「设置...」更换热键。",
                        isError: true);
                }
            }
            catch (Exception ex)
            {
                TryLog("恢复贴图热键失败", ex);
            }
        }
    }

    /// <summary>注册单个全局热键；失败时回滚并尽力恢复旧组合。返回是否成功，输出实际生效/保留的组合与失败原因。</summary>
    private static bool TryRegisterHotkey(
        IGlobalHotkeyService? service,
        HotkeyModifiers oldModifiers,
        int oldVirtualKey,
        HotkeyModifiers newModifiers,
        int newVirtualKey,
        string label,
        out HotkeyModifiers appliedModifiers,
        out int appliedVirtualKey,
        out string? failure)
    {
        appliedModifiers = newModifiers;
        appliedVirtualKey = newVirtualKey;
        failure = null;
        if (service is null)
        {
            appliedModifiers = oldModifiers;
            appliedVirtualKey = oldVirtualKey;
            failure = $"全局{label}服务不可用";
            return false;
        }

        bool changed = oldModifiers != newModifiers || oldVirtualKey != newVirtualKey;
        bool registered = false;
        string? registerError = null;
        try
        {
            // GlobalHotkeyService.Register 内部先反注册旧组合；新组合失败不会留下半注册状态。
            registered = service.Register(newModifiers, newVirtualKey);
            if (!registered) registerError = service.LastError;
        }
        catch (Exception ex)
        {
            registerError = ex.Message;
        }

        if (registered) return true;

        failure = registerError ?? "未知原因";
        appliedModifiers = oldModifiers;
        appliedVirtualKey = oldVirtualKey;
        if (changed)
        {
            // 新热键不可用：保留旧热键并尽力恢复，其余设置继续生效。
            try
            {
                bool restored = service.Register(oldModifiers, oldVirtualKey);
                if (!restored)
                    failure += $"；旧{label} {AppSettings.FormatHotkeyDisplayString(oldModifiers, oldVirtualKey)} 也未能恢复：{service.LastError ?? "未知原因"}";
            }
            catch (Exception ex)
            {
                failure += $"；恢复旧{label}异常：" + ex.Message;
            }
        }
        else
        {
            // 热键未改动：设置窗口打开期间已反注册，这里恢复同一组合。
            try
            {
                bool restored = service.Register(oldModifiers, oldVirtualKey);
                if (!restored)
                    failure += $"；原{label} {AppSettings.FormatHotkeyDisplayString(oldModifiers, oldVirtualKey)} 也未能恢复：{service.LastError ?? "未知原因"}";
            }
            catch (Exception ex)
            {
                failure += $"；恢复原{label}异常：" + ex.Message;
            }
        }
        return false;
    }

    private void ApplyUpdatedSettings(AppSettings updated)
    {
        ArgumentNullException.ThrowIfNull(updated);

        HotkeyModifiers oldCaptureModifiers = _settings.CaptureHotkeyModifiers;
        int oldCaptureVirtualKey = _settings.CaptureHotkeyVirtualKey;
        HotkeyModifiers oldPinModifiers = _settings.PinHotkeyModifiers;
        int oldPinVirtualKey = _settings.PinHotkeyVirtualKey;
        bool launchChanged = _settings.LaunchAtStartup != updated.LaunchAtStartup;

        _ = TryRegisterHotkey(
            _hotkeyService,
            oldCaptureModifiers,
            oldCaptureVirtualKey,
            updated.CaptureHotkeyModifiers,
            updated.CaptureHotkeyVirtualKey,
            "截图热键",
            out HotkeyModifiers appliedCaptureModifiers,
            out int appliedCaptureVirtualKey,
            out string? hotkeyFailure);
        _ = TryRegisterHotkey(
            _pinHotkeyService,
            oldPinModifiers,
            oldPinVirtualKey,
            updated.PinHotkeyModifiers,
            updated.PinHotkeyVirtualKey,
            "贴图热键",
            out HotkeyModifiers appliedPinModifiers,
            out int appliedPinVirtualKey,
            out string? pinHotkeyFailure);

        // 就地更新启动时加载的共享配置实例，已有贴图窗也会立即读取到新保存目录/格式。
        _settings.CaptureHotkeyModifiers = appliedCaptureModifiers;
        _settings.CaptureHotkeyVirtualKey = appliedCaptureVirtualKey;
        _settings.PinHotkeyModifiers = appliedPinModifiers;
        _settings.PinHotkeyVirtualKey = appliedPinVirtualKey;
        _settings.DefaultSaveDirectory = updated.DefaultSaveDirectory;
        _settings.DefaultSaveFormat = updated.DefaultSaveFormat;
        _settings.ColorCopyFormat = updated.ColorCopyFormat;
        _settings.ThemeMode = Enum.IsDefined(typeof(AppThemeMode), updated.ThemeMode) ? updated.ThemeMode : AppThemeMode.Dark;
        _settings.LaunchAtStartup = updated.LaunchAtStartup;

        // 主题实时同步：所有已打开贴图立即按最新主题重绘悬停浮条；
        // 之后新建的 PinWindow / CaptureOverlayWindow 构造时读取同一 _settings 实例的最新 ThemeMode。
        bool isDarkTheme = AppSettings.ResolveIsDarkTheme(_settings.ThemeMode);
        foreach (PinWindow pin in _pinWindows.ToArray())
        {
            try
            {
                if (!pin.IsDisposed) pin.RefreshTheme(isDarkTheme);
            }
            catch (Exception ex)
            {
                TryLog("刷新贴图主题失败", ex);
            }
        }

        bool saveFailed = false;
        string? saveError = null;
        try
        {
            _settingsService?.Save(_settings);
        }
        catch (Exception ex)
        {
            saveFailed = true;
            saveError = ex.Message;
            TryLog("保存配置失败", ex);
        }

        if (launchChanged || _settings.LaunchAtStartup)
        {
            try { _settingsService?.ApplyLaunchAtStartup(_settings.LaunchAtStartup); }
            catch (Exception ex) { TryLog("同步开机自启动失败", ex); }
        }

        string appliedHotkey = _settings.GetHotkeyDisplayString();
        string appliedPinHotkey = _settings.GetPinHotkeyDisplayString();
        _trayService?.UpdateHotkeyTooltip(appliedHotkey, appliedPinHotkey);

        if (hotkeyFailure is not null)
        {
            string requestedCapture = AppSettings.FormatHotkeyDisplayString(updated.CaptureHotkeyModifiers, updated.CaptureHotkeyVirtualKey);
            TryNotify(
                "QQSnap 新热键未生效",
                $"截图热键 {requestedCapture} 注册失败：{hotkeyFailure} 当前仍使用 {appliedHotkey}。",
                isError: true);
        }
        if (pinHotkeyFailure is not null)
        {
            string requestedPin = AppSettings.FormatHotkeyDisplayString(updated.PinHotkeyModifiers, updated.PinHotkeyVirtualKey);
            TryNotify(
                "QQSnap 新贴图热键未生效",
                $"贴图热键 {requestedPin} 注册失败：{pinHotkeyFailure} 当前仍使用 {appliedPinHotkey}。",
                isError: true);
        }
        if (saveFailed)
        {
            TryNotify(
                "QQSnap 配置未写入磁盘",
                $"配置已在本次运行中生效，但写入配置文件失败：{saveError}",
                isError: true);
        }
    }

    private void ExitApplication()
    {
        if (_isExiting) return;
        _isExiting = true;
        ShutdownWithCode(0);
    }

    // ───────────────────────── 异常与清理 ─────────────────────────

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        TryLog("未处理的 UI 线程异常", e.Exception);
        e.Handled = true;
        if (_smokeCheck || _isExiting) return;

        try
        {
            if (_trayService is not null)
            {
                _trayService.ShowNotification("QQSnap 出现异常", e.Exception.Message, isError: true);
            }
            else
            {
                WpfMessageBox.Show(
                    "QQSnap 出现异常：\n" + e.Exception.Message,
                    "QQSnap",
                    WpfMessageBoxButton.OK,
                    WpfMessageBoxImage.Error);
            }
        }
        catch
        {
            // 异常提示失败时不再抛出，避免二次崩溃。
        }
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        _isExiting = true;
        try { DispatcherUnhandledException -= OnDispatcherUnhandledException; } catch { }

        try
        {
            if (_hotkeyService is not null)
            {
                _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
                _hotkeyService.Unregister();
                _hotkeyService.Dispose();
            }
        }
        catch (Exception ex)
        {
            TryLog("清理全局热键失败", ex);
        }
        _hotkeyService = null;

        try
        {
            if (_pinHotkeyService is not null)
            {
                _pinHotkeyService.HotkeyPressed -= OnPinHotkeyPressed;
                _pinHotkeyService.Unregister();
                _pinHotkeyService.Dispose();
            }
        }
        catch (Exception ex)
        {
            TryLog("清理贴图全局热键失败", ex);
        }
        _pinHotkeyService = null;

        try
        {
            if (_trayService is not null)
            {
                _trayService.PinClipboardRequested -= OnPinClipboardRequested;
                _trayService.Dispose();
            }
        }
        catch (Exception ex) { TryLog("释放托盘失败", ex); }
        _trayService = null;

        try
        {
            foreach (PinWindow pin in _pinWindows.ToArray())
            {
                try { pin.Close(); } catch { /* 已关闭 */ }
            }
            _pinWindows.Clear();
        }
        catch (Exception ex)
        {
            TryLog("关闭贴图窗口失败", ex);
        }

        try
        {
            if (_instanceMutex is not null)
            {
                if (_ownsMutex) _instanceMutex.ReleaseMutex();
                _instanceMutex.Dispose();
            }
        }
        catch (Exception ex)
        {
            TryLog("释放单实例互斥体失败", ex);
        }
        finally
        {
            _instanceMutex = null;
            _ownsMutex = false;
        }
    }

    private void ShutdownWithCode(int exitCode)
    {
        // WPF 生成的 Main 为 void，显式写入 Environment.ExitCode 才能让 --smoke-check 的退出码可靠传给调用方。
        Environment.ExitCode = exitCode;
        Shutdown(exitCode);
    }

    private void TryNotify(string title, string message, bool isError = false)
    {
        try { _trayService?.ShowNotification(title, message, isError); } catch { }
    }

    private static bool HasArgument(string[] args, string expected)
    {
        foreach (string arg in args)
        {
            if (string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static void TryLog(string context, Exception ex)
    {
        try
        {
            string directory = IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QQSnap", "logs");
            Directory.CreateDirectory(directory);
            string file = IOPath.Combine(directory, "error.log");
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {context}: {ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(file, line);
        }
        catch
        {
            // 日志写入失败不得影响主流程。
        }
    }
}