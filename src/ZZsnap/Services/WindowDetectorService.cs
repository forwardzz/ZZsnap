using System.Runtime.InteropServices;
using System.Text;
using ZZsnap.Models;
using ZZsnap.Native;

namespace ZZsnap.Services;

/// <summary>
/// 顶层窗口探测器：按 Z-order 枚举可吸附窗口（过滤不可见/最小化/被 DWM Cloak/过小/全透明浮层），
/// 并基于屏幕点命中测试给出吸附矩形（窗口 → 显示器 → 整张虚拟桌面逐级回退）。
/// </summary>
public sealed class WindowDetectorService : IWindowDetectorService
{
    private const int MinimumWindowDimension = 16;
    private const int MaximumTitleLength = 4096;

    public IReadOnlyList<WindowCandidate> EnumerateWindows(int excludeProcessId)
    {
        IntPtr shellWindow = NativeMethods.GetShellWindow();
        IntPtr desktopWindow = NativeMethods.GetDesktopWindow();
        var candidates = new List<WindowCandidate>();

        NativeMethods.EnumWindowsProc callback = (IntPtr hWnd, IntPtr lParam) =>
        {
            try
            {
                if (hWnd == IntPtr.Zero || hWnd == shellWindow || hWnd == desktopWindow)
                    return true;
                if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.IsIconic(hWnd))
                    return true;

                if (excludeProcessId > 0)
                {
                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                    if (processId == (uint)excludeProcessId)
                        return true;
                }

                if (IsCloakedByDwm(hWnd))
                    return true;

                // 优先 DWM 扩展边框（去阴影、无 Win10/11 不可见缩放边框）；失败再回退 GetWindowRect。
                if (!TryGetExtendedFrameBounds(hWnd, out PhysicalRect bounds) &&
                    !TryGetWindowRect(hWnd, out bounds))
                {
                    return true;
                }

                if (bounds.Width < MinimumWindowDimension || bounds.Height < MinimumWindowDimension)
                    return true;

                int exStyle = NativeMethods.GetWindowLong(hWnd, NativeMethods.GWL_EXSTYLE);
                if (IsInvisibleOverlay(hWnd, exStyle))
                    return true;

                string title = ReadWindowTitle(hWnd);
                // EnumWindows 按 Z-order 从上到下回调：连续编号即为 0 起始的 ZOrder。
                candidates.Add(new WindowCandidate(hWnd, title, bounds, candidates.Count));
            }
            catch
            {
                // 枚举期间窗口可能被销毁或属性读取失败：跳过该窗口，绝不中断整条 Z-order 链。
            }

            return true;
        };

        try
        {
            NativeMethods.EnumWindows(callback, IntPtr.Zero);
        }
        finally
        {
            // 显式保活委托，确保原生枚举期间不会被 GC 回收。
            GC.KeepAlive(callback);
        }

        return candidates;
    }

    public PhysicalRect FindSnapRectAtVirtualPoint(
        int virtualPhysX,
        int virtualPhysY,
        IReadOnlyList<WindowCandidate> candidates,
        CapturedDesktop desktop)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(desktop);

        PhysicalRect virtualBounds = desktop.VirtualBounds;
        if (!virtualBounds.IsEmpty)
        {
            // 不假设调用方已按 ZOrder 排序：升序稳定遍历（同 ZOrder 保持入参顺序），且不修改入参。
            foreach (WindowCandidate candidate in candidates.OrderBy(static c => c is null ? int.MaxValue : c.ZOrder))
            {
                if (candidate is null)
                    continue;

                PhysicalRect windowBounds = candidate.PhysicalBounds;
                if (!windowBounds.Contains(virtualPhysX, virtualPhysY))
                    continue;

                PhysicalRect snapped = windowBounds.Intersect(virtualBounds);
                if (!snapped.IsEmpty)
                    return snapped;
            }
        }

        // 无可用窗口命中：回退到包含该点的显示器，再不行回退整张虚拟桌面。
        IReadOnlyList<MonitorInfo>? monitors = desktop.Monitors;
        if (monitors is { Count: > 0 })
        {
            foreach (MonitorInfo monitor in monitors)
            {
                if (monitor is not null && monitor.PhysicalBounds.Contains(virtualPhysX, virtualPhysY))
                    return monitor.PhysicalBounds;
            }
        }

        return virtualBounds;
    }

    private static bool IsCloakedByDwm(IntPtr hWnd)
    {
        try
        {
            int hr = NativeMethods.DwmGetWindowAttribute(
                hWnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int));
            return hr == 0 && cloaked != 0;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool TryGetExtendedFrameBounds(IntPtr hWnd, out PhysicalRect bounds)
    {
        bounds = default;
        try
        {
            int hr = NativeMethods.DwmGetWindowAttribute(
                hWnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeMethods.RECT rect,
                Marshal.SizeOf<NativeMethods.RECT>());
            if (hr != 0)
                return false;

            bounds = PhysicalRect.FromEdges(rect.Left, rect.Top, rect.Right, rect.Bottom);
            return !bounds.IsEmpty;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static bool TryGetWindowRect(IntPtr hWnd, out PhysicalRect bounds)
    {
        bounds = default;
        if (!NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT rect))
            return false;

        bounds = PhysicalRect.FromEdges(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return !bounds.IsEmpty;
    }

    /// <summary>
    /// 过滤“全透明工具窗”：
    /// 1) 任意 WS_EX_LAYERED 窗口若通过 SetLayeredWindowAttributes 设为 LWA_ALPHA 且 Alpha=0（完全不可见）；
    /// 2) 同时带 WS_EX_TOOLWINDOW 与 WS_EX_TRANSPARENT 的点击穿透浮层。
    /// 正常的半透明工具窗（Alpha&gt;0）与可交互工具窗仍作为吸附候选保留。
    /// </summary>
    private static bool IsInvisibleOverlay(IntPtr hWnd, int exStyle)
    {
        if ((exStyle & NativeMethods.WS_EX_LAYERED) != 0)
        {
            if (NativeMethods.GetLayeredWindowAttributes(hWnd, out _, out byte alpha, out uint flags) &&
                (flags & NativeMethods.LWA_ALPHA) != 0 &&
                alpha == 0)
            {
                return true;
            }
        }

        const int overlayMask = NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_TRANSPARENT;
        return (exStyle & overlayMask) == overlayMask;
    }

    private static string ReadWindowTitle(IntPtr hWnd)
    {
        int length = NativeMethods.GetWindowTextLength(hWnd);
        if (length <= 0)
            return string.Empty;

        int capacity = Math.Min(length, MaximumTitleLength) + 1;
        var buffer = new StringBuilder(capacity);
        int copied = NativeMethods.GetWindowText(hWnd, buffer, buffer.Capacity);
        return copied > 0 ? buffer.ToString() : string.Empty;
    }
}
