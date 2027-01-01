using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using ZZsnap.UI;
using DrawingBitmap = System.Drawing.Bitmap;
using DrawingColor = System.Drawing.Color;
using DrawingGraphics = System.Drawing.Graphics;
using DrawingGraphicsPath = System.Drawing.Drawing2D.GraphicsPath;
using DrawingIcon = System.Drawing.Icon;
using DrawingPen = System.Drawing.Pen;
using DrawingPointF = System.Drawing.PointF;
using DrawingRectangleF = System.Drawing.RectangleF;
using DrawingSolidBrush = System.Drawing.SolidBrush;
using FormsContextMenuStrip = System.Windows.Forms.ContextMenuStrip;
using FormsMouseButtons = System.Windows.Forms.MouseButtons;
using FormsNotifyIcon = System.Windows.Forms.NotifyIcon;
using FormsTimer = System.Windows.Forms.Timer;
using FormsToolStripItem = System.Windows.Forms.ToolStripItem;
using FormsToolStripMenuItem = System.Windows.Forms.ToolStripMenuItem;
using FormsToolStripSeparator = System.Windows.Forms.ToolStripSeparator;
using FormsToolTipIcon = System.Windows.Forms.ToolTipIcon;

namespace ZZsnap.Services;

/// <summary>
/// 系统托盘常驻服务：优先使用嵌入式 ZZsnap.ico 的 32×32 帧，加载失败时回退纯代码绘制的图标；左键单击/双击唤起截图，右键提供完整菜单。
/// 所有公开成员应在 WPF/WinForms 共用的 UI 线程调用。
/// </summary>
public sealed class TrayService : IDisposable
{
    private const int IconSize = 32;
    private const string DefaultTooltip = "ZZsnap 截图";
    private const int SingleClickDelayMs = 250;
    private const int MenuCloseDelayMs = 45;

    private readonly Action _onCaptureRequested;
    private readonly Action _onCloseAllPinsRequested;
    private readonly Action _onOpenSaveFolderRequested;
    private readonly Action _onSettingsRequested;
    private readonly Action _onExitRequested;

    private readonly DrawingIcon _trayIcon;
    private readonly FormsContextMenuStrip _contextMenu;
    private readonly FormsNotifyIcon _notifyIcon;
    private readonly FormsToolStripMenuItem _captureMenuItem;
    private readonly FormsTimer _clickTimer;
    private FormsTimer? _menuDelayTimer;
    private bool _disposed;

    /// <summary>托盘菜单「剪贴板贴图」被点击：由 App 读取剪贴板图像并创建贴图窗口。</summary>
    public event EventHandler? PinClipboardRequested;

    public TrayService(
        Action onCaptureRequested,
        Action onCloseAllPinsRequested,
        Action onOpenSaveFolderRequested,
        Action onSettingsRequested,
        Action onExitRequested)
    {
        ArgumentNullException.ThrowIfNull(onCaptureRequested);
        ArgumentNullException.ThrowIfNull(onCloseAllPinsRequested);
        ArgumentNullException.ThrowIfNull(onOpenSaveFolderRequested);
        ArgumentNullException.ThrowIfNull(onSettingsRequested);
        ArgumentNullException.ThrowIfNull(onExitRequested);

        _onCaptureRequested = onCaptureRequested;
        _onCloseAllPinsRequested = onCloseAllPinsRequested;
        _onOpenSaveFolderRequested = onOpenSaveFolderRequested;
        _onSettingsRequested = onSettingsRequested;
        _onExitRequested = onExitRequested;

        _trayIcon = AppIconProvider.CreateTrayIcon(IconSize) ?? CreateTrayIcon();
        _contextMenu = new FormsContextMenuStrip { ShowImageMargin = false };

        _captureMenuItem = new FormsToolStripMenuItem("立即截图");
        _captureMenuItem.Click += (_, _) => InvokeCaptureFromMenu();

        var pinClipboardItem = new FormsToolStripMenuItem("剪贴板贴图");
        pinClipboardItem.Click += (_, _) =>
        {
            if (_disposed) return;
            try { _contextMenu.Close(); } catch { }
            PinClipboardRequested?.Invoke(this, EventArgs.Empty);
        };

        var closeAllItem = new FormsToolStripMenuItem("关闭全部贴图");
        closeAllItem.Click += (_, _) => InvokeFromMenu(_onCloseAllPinsRequested);

        var openFolderItem = new FormsToolStripMenuItem("打开保存目录");
        openFolderItem.Click += (_, _) => InvokeFromMenu(_onOpenSaveFolderRequested);

        var settingsItem = new FormsToolStripMenuItem("设置...");
        settingsItem.Click += (_, _) => InvokeFromMenu(_onSettingsRequested);

        var exitItem = new FormsToolStripMenuItem("退出");
        exitItem.Click += (_, _) => InvokeFromMenu(_onExitRequested);

        _contextMenu.Items.AddRange(new FormsToolStripItem[]
        {
            _captureMenuItem,
            pinClipboardItem,
            new FormsToolStripSeparator(),
            closeAllItem,
            openFolderItem,
            settingsItem,
            new FormsToolStripSeparator(),
            exitItem
        });

        _clickTimer = new FormsTimer { Interval = SingleClickDelayMs };
        _clickTimer.Tick += ClickTimer_Tick;

        _notifyIcon = new FormsNotifyIcon
        {
            Icon = _trayIcon,
            Text = DefaultTooltip,
            ContextMenuStrip = _contextMenu,
            Visible = true
        };
        _notifyIcon.MouseClick += NotifyIcon_MouseClick;
    }

    /// <summary>
    /// 同步托盘提示与菜单中的当前热键文本。单参调用保持旧行为；同时传入截图与贴图热键时展示双热键提示。
    /// </summary>
    public void UpdateHotkeyTooltip(string captureHotkey, string? pinHotkey = null)
    {
        if (_disposed) return;
        string capture = string.IsNullOrWhiteSpace(captureHotkey) ? string.Empty : captureHotkey.Trim();
        string pin = string.IsNullOrWhiteSpace(pinHotkey) ? string.Empty : pinHotkey.Trim();
        _captureMenuItem.Text = capture.Length > 0 ? $"立即截图（{capture}）" : "立即截图";

        string tip;
        if (capture.Length > 0 && pin.Length > 0)
            tip = $"ZZsnap 截图:{capture} 贴图:{pin}";
        else if (capture.Length > 0)
            tip = $"{DefaultTooltip} · {capture}";
        else if (pin.Length > 0)
            tip = $"ZZsnap 贴图:{pin}";
        else
            tip = DefaultTooltip;

        try
        {
            _notifyIcon.Text = tip.Length > 63 ? tip[..63] : tip;
        }
        catch (ArgumentOutOfRangeException)
        {
            _notifyIcon.Text = DefaultTooltip;
        }
    }

    /// <summary>弹出托盘气泡通知；出错用 Error 图标以区分普通就绪提示。</summary>
    public void ShowNotification(string title, string message, bool isError = false)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.BalloonTipTitle = Truncate(string.IsNullOrWhiteSpace(title) ? "ZZsnap" : title, 63);
            _notifyIcon.BalloonTipText = Truncate(message ?? string.Empty, 250);
            _notifyIcon.BalloonTipIcon = isError ? FormsToolTipIcon.Error : FormsToolTipIcon.Info;
            _notifyIcon.ShowBalloonTip(3000);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 托盘句柄尚未就绪或已释放时忽略气泡，不影响截图主流程。
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PinClipboardRequested = null;

        try { _clickTimer.Stop(); } catch { }
        try { _clickTimer.Tick -= ClickTimer_Tick; _clickTimer.Dispose(); } catch { }
        try { _menuDelayTimer?.Stop(); _menuDelayTimer?.Dispose(); } catch { }
        _menuDelayTimer = null;

        try { _notifyIcon.MouseClick -= NotifyIcon_MouseClick; } catch { }
        try { _notifyIcon.Visible = false; } catch { }
        try { _notifyIcon.Dispose(); } catch { }
        try { _contextMenu.Dispose(); } catch { }
        try { _trayIcon.Dispose(); } catch { }
    }

    // ───────────────────────── 托盘点击与菜单触发 ─────────────────────────

    private void NotifyIcon_MouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (_disposed || e.Button != FormsMouseButtons.Left) return;

        // 单击延迟极短窗口再触发；若双击的第二击在窗口内到达，则立即只触发一次，
        // 避免首个点击弹出全屏遮罩后第二击误落到遮罩上。
        if (_clickTimer.Enabled)
        {
            _clickTimer.Stop();
            TriggerCapture();
            return;
        }
        _clickTimer.Start();
    }

    private void ClickTimer_Tick(object? sender, EventArgs e)
    {
        _clickTimer.Stop();
        TriggerCapture();
    }

    private void TriggerCapture()
    {
        if (_disposed) return;
        _onCaptureRequested();
    }

    private void InvokeCaptureFromMenu()
    {
        if (_disposed) return;
        try { _contextMenu.Close(); } catch { }

        // 给 DWM 一帧时间收起托盘菜单，避免菜单本身被截进画面；不阻塞 UI 线程。
        _menuDelayTimer?.Stop();
        _menuDelayTimer?.Dispose();
        var timer = new FormsTimer { Interval = MenuCloseDelayMs };
        _menuDelayTimer = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            if (ReferenceEquals(_menuDelayTimer, timer)) _menuDelayTimer = null;
            if (!_disposed) _onCaptureRequested();
        };
        timer.Start();
    }

    private void InvokeFromMenu(Action callback)
    {
        if (_disposed) return;
        try { _contextMenu.Close(); } catch { }
        callback();
    }

    // ───────────────────────── 程序化图标绘制 ─────────────────────────

    private static DrawingIcon CreateTrayIcon()
    {
        using var bitmap = new DrawingBitmap(IconSize, IconSize, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (DrawingGraphics graphics = DrawingGraphics.FromImage(bitmap))
        {
            graphics.Clear(DrawingColor.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.CompositingQuality = CompositingQuality.HighQuality;

            // 亮蓝 #12B7F5 圆角矩形底
            using (DrawingGraphicsPath backgroundPath = CreateRoundedRectPath(new DrawingRectangleF(1f, 1f, 30f, 30f), 8f))
            using (var backgroundBrush = new DrawingSolidBrush(DrawingColor.FromArgb(0xFF, 0x12, 0xB7, 0xF5)))
            {
                graphics.FillPath(backgroundBrush, backgroundPath);
            }

            // 顶部细高光，提升小尺寸下的质感而不改变主色
            using (var highlightPen = new DrawingPen(DrawingColor.FromArgb(46, 0xFF, 0xFF, 0xFF), 1.0f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            })
            {
                graphics.DrawLine(highlightPen, 7.5f, 3.2f, 24.5f, 3.2f);
            }

            // 白色四角取景框 + 中心对焦圆点
            using (var framePen = new DrawingPen(DrawingColor.White, 2.3f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            })
            {
                graphics.DrawLines(framePen, new[] { new DrawingPointF(13f, 8.5f), new DrawingPointF(8.5f, 8.5f), new DrawingPointF(8.5f, 13f) });
                graphics.DrawLines(framePen, new[] { new DrawingPointF(19f, 8.5f), new DrawingPointF(23.5f, 8.5f), new DrawingPointF(23.5f, 13f) });
                graphics.DrawLines(framePen, new[] { new DrawingPointF(8.5f, 19f), new DrawingPointF(8.5f, 23.5f), new DrawingPointF(13f, 23.5f) });
                graphics.DrawLines(framePen, new[] { new DrawingPointF(19f, 23.5f), new DrawingPointF(23.5f, 23.5f), new DrawingPointF(23.5f, 19f) });
            }

            using (var dotBrush = new DrawingSolidBrush(DrawingColor.White))
            {
                graphics.FillEllipse(dotBrush, 16f - 2.1f, 16f - 2.1f, 4.2f, 4.2f);
            }
        }

        // GetHicon 返回的 HICON 由调用方负责 DestroyIcon；Clone 出独立图标后再销毁临时句柄。
        IntPtr hIcon = bitmap.GetHicon();
        try
        {
            using DrawingIcon temporary = DrawingIcon.FromHandle(hIcon);
            return (DrawingIcon)temporary.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static DrawingGraphicsPath CreateRoundedRectPath(DrawingRectangleF rect, float radius)
    {
        float diameter = radius * 2f;
        var path = new DrawingGraphicsPath();
        try
        {
            path.AddArc(rect.X, rect.Y, diameter, diameter, 180f, 90f);
            path.AddArc(rect.Right - diameter, rect.Y, diameter, diameter, 270f, 90f);
            path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
            path.AddArc(rect.X, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
            path.CloseFigure();
            return path;
        }
        catch
        {
            path.Dispose();
            throw;
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        return value[..(maxLength - 1)] + "…";
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}