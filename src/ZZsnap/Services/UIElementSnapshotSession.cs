using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using ZZsnap.Models;
using ZZsnap.Native;

namespace ZZsnap.Services;

/// <summary>
/// 细粒度窗口子元素快照会话：在后台 MTA 线程按 Z-Order 采集顶层窗口的 Win32 子窗口与 UIA 控件树，
/// 并支持在任意虚拟屏幕坐标上按面积/层级由细到粗返回有序层级链。
/// </summary>
public sealed class UIElementSnapshotSession : IDisposable
{
    private const int MaxDepth = 10;
    private const int MaxTraversalDepth = 32;
    private const int MaxVisitedNodes = 1200;
    private const int MaxCandidatesPerWindow = 450;
    private const int PriorityBudgetMs = 220;
    private const int BackgroundBudgetMs = 120;
    private const int MinCandidateWidth = 20;
    private const int MinCandidateHeight = 16;
    private const long MinCandidateArea = 400;
    private const int EdgeTolerance = 3;
    private const int ResponsivenessTimeoutMs = 40;
    private const int NotifyThrottleMs = 60;
    private const double CoordLimit = 1_000_000_000.0;

    private sealed class ProbeBudget
    {
        public int Milliseconds = BackgroundBudgetMs;
    }

    private readonly record struct ChildReadResult(
        List<AutomationElement> Children,
        bool ChildrenCached,
        bool GrandchildrenPreCached);

    private struct ManagedNode
    {
        public AutomationElement Element;
        public int Depth;
        public int RawDepth;
        public bool ChildrenPreCached;
        public PhysicalRect Bounds;
        public bool HasBounds;
    }

    private struct NativeNode
    {
        public UiaElement Element;
        public int Depth;
        public int RawDepth;
        public bool ChildrenPreCached;
        public PhysicalRect Bounds;
        public bool HasBounds;
    }

    private readonly CapturedDesktop _desktop;
    private readonly Func<WindowCandidate, CancellationToken, IReadOnlyList<SnapElementCandidate>> _elementProbe;
    private readonly ProbeBudget _probeBudget;
    private readonly ConcurrentDictionary<IntPtr, IReadOnlyList<SnapElementCandidate>> _elementsByWindow = new();
    private readonly object _gate = new();
    private readonly object _notifyGate = new();
    private readonly object _raiseGate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly List<WindowCandidate> _pending = new();
    private readonly HashSet<WindowCandidate> _priorityWindows = new(ReferenceEqualityComparer.Instance);

    // 光标坐标引导：采集线程据此把包含当前光标的容器优先展开。
    private volatile int _hintVx;
    private volatile int _hintVy;
    private volatile bool _hasHint;
    private int _hintGeneration;

    // 仅由后台采集线程访问/释放的原生 COM UIA3 通道。
    private NativeUiaChannel? _nativeUia;
    private bool _nativeUiaUnavailable;

    private WindowCandidate[] _topWindows = Array.Empty<WindowCandidate>();
    private Thread? _worker;
    private bool _completed;
    private volatile bool _disposed;
    private bool _firstNotificationSent;
    private bool _notifyPending;
    private System.Threading.Timer? _notifyTimer;
    private bool _notifyTimerScheduled;

    /// <summary>任一窗口采集完成（或合并节流后）触发；事件可能来自后台采集线程。</summary>
    public event EventHandler? ElementsUpdated;

    public UIElementSnapshotSession(
        IReadOnlyList<WindowCandidate> topWindows,
        CapturedDesktop desktop,
        int excludeProcessId,
        int initialVirtualX,
        int initialVirtualY,
        bool startBackgroundScan = true)
        : this(FilterOwnProcessWindows(topWindows, excludeProcessId), desktop, initialVirtualX, initialVirtualY, startBackgroundScan)
    {
    }

    private UIElementSnapshotSession(
        IReadOnlyList<WindowCandidate> topWindows,
        CapturedDesktop desktop,
        int initialVirtualX,
        int initialVirtualY,
        bool startBackgroundScan)
    {
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _probeBudget = new ProbeBudget();
        _elementProbe = (window, ct) => ProbeWindowElements(window, _desktop, _probeBudget, ct);
        Initialize(topWindows, initialVirtualX, initialVirtualY, startBackgroundScan);
    }

    internal UIElementSnapshotSession(
        IReadOnlyList<WindowCandidate> topWindows,
        CapturedDesktop desktop,
        Func<WindowCandidate, CancellationToken, IReadOnlyList<SnapElementCandidate>> elementProbe,
        int initialVirtualX,
        int initialVirtualY,
        bool startBackgroundScan = true)
    {
        _desktop = desktop ?? throw new ArgumentNullException(nameof(desktop));
        _elementProbe = elementProbe ?? throw new ArgumentNullException(nameof(elementProbe));
        _probeBudget = new ProbeBudget();
        Initialize(topWindows, initialVirtualX, initialVirtualY, startBackgroundScan);
    }

    private void Initialize(
        IReadOnlyList<WindowCandidate>? topWindows,
        int initialVirtualX,
        int initialVirtualY,
        bool startBackgroundScan)
    {
        _hintVx = initialVirtualX;
        _hintVy = initialVirtualY;
        _hasHint = true;

        var sorted = new List<WindowCandidate>();
        if (topWindows is not null)
        {
            foreach (WindowCandidate window in topWindows)
            {
                if (window is not null) sorted.Add(window);
            }
        }
        sorted.Sort(static (a, b) => a.ZOrder.CompareTo(b.ZOrder));
        _topWindows = sorted.ToArray();

        PhysicalRect virtualBounds = _desktop.VirtualBounds;
        var pending = new List<WindowCandidate>(_topWindows.Length);
        var higherRects = new List<PhysicalRect>(_topWindows.Length);
        WindowCandidate? priority = null;

        foreach (WindowCandidate window in _topWindows)
        {
            PhysicalRect clipped = window.PhysicalBounds.IsEmpty
                ? default
                : window.PhysicalBounds.Intersect(virtualBounds);
            if (clipped.IsEmpty) continue;

            if (priority is null && clipped.Contains(initialVirtualX, initialVirtualY))
                priority = window;

            bool occluded = IsFullyOccluded(clipped, higherRects);
            higherRects.Add(clipped);
            if (!occluded) pending.Add(window);
        }

        if (priority is not null)
        {
            int index = IndexOfWindow(pending, priority);
            if (index != 0)
            {
                if (index > 0) pending.RemoveAt(index);
                pending.Insert(0, priority);
            }
            _priorityWindows.Add(priority);
        }

        _pending.Clear();
        _pending.AddRange(pending);

        if (!startBackgroundScan || _pending.Count == 0)
        {
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
            return;
        }

        CancellationToken token = _cts.Token;
        var worker = new Thread(() => RunScanLoop(token))
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "ZZsnap.UIElementSnapshot"
        };
        try
        {
            worker.SetApartmentState(ApartmentState.MTA);
        }
        catch (Exception)
        {
            // 某些平台不支持设置套间状态时退化为普通后台线程。
        }

        _worker = worker;
        try
        {
            worker.Start();
        }
        catch (Exception)
        {
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// 在虚拟屏幕物理坐标 (virtualPhysX, virtualPhysY) 处查询由细到粗的层级链。
    /// 永远至少返回 1 项，任何情况下都不抛异常。
    /// </summary>
    public IReadOnlyList<SnapElementCandidate> QueryHierarchyAtVirtualPoint(int virtualPhysX, int virtualPhysY)
    {
        var results = new List<SnapElementCandidate>(8);
        PhysicalRect virtualBounds = _desktop.VirtualBounds;

        try
        {
            WindowCandidate? topWindow = null;
            PhysicalRect windowClip = default;
            foreach (WindowCandidate window in _topWindows)
            {
                if (window is null) continue;
                if (!window.PhysicalBounds.Contains(virtualPhysX, virtualPhysY)) continue;
                PhysicalRect clipped = window.PhysicalBounds.Intersect(virtualBounds);
                if (clipped.IsEmpty) continue;
                topWindow = window;
                windowClip = clipped;
                break;
            }

            if (topWindow is not null)
            {
                if (_elementsByWindow.TryGetValue(topWindow.Handle, out IReadOnlyList<SnapElementCandidate>? elements) &&
                    elements is not null)
                {
                    // 元素在入库前已按 CompareHitsByArea 预排好序：这里直接线性扫描，
                    // 不再分配临时 hits 列表，也不再每帧排序。
                    SnapElementCandidate? previous = null;
                    for (int i = 0; i < elements.Count; i++)
                    {
                        SnapElementCandidate candidate = elements[i];
                        if (candidate is null) continue;
                        if (!candidate.PhysicalBounds.Contains(virtualPhysX, virtualPhysY)) continue;
                        if (previous is not null && AreNearCoincident(candidate.PhysicalBounds, previous.PhysicalBounds))
                            continue;
                        results.Add(candidate);
                        previous = candidate;
                    }
                }

                results.Add(new SnapElementCandidate(
                    windowClip,
                    topWindow.Handle,
                    SnapElementKind.Window,
                    0,
                    topWindow.Title ?? string.Empty,
                    "Window"));
            }
        }
        catch (Exception)
        {
            // 查询路径永不抛异常，继续走显示器/桌面兜底。
        }

        try
        {
            MonitorInfo? monitorHit = null;
            if (_desktop.Monitors is not null)
            {
                foreach (MonitorInfo monitor in _desktop.Monitors)
                {
                    if (monitor is null) continue;
                    if (monitor.PhysicalBounds.Contains(virtualPhysX, virtualPhysY))
                    {
                        monitorHit = monitor;
                        break;
                    }
                }
            }

            if (monitorHit is not null && !monitorHit.PhysicalBounds.IsEmpty)
            {
                if (results.Count == 0 || !AreNearCoincident(monitorHit.PhysicalBounds, results[^1].PhysicalBounds))
                {
                    results.Add(new SnapElementCandidate(
                        monitorHit.PhysicalBounds,
                        IntPtr.Zero,
                        SnapElementKind.Monitor,
                        0,
                        monitorHit.DeviceName ?? string.Empty,
                        "Monitor"));
                }
            }

            if (results.Count == 0 || !AreNearCoincident(virtualBounds, results[^1].PhysicalBounds))
            {
                results.Add(new SnapElementCandidate(
                    virtualBounds,
                    IntPtr.Zero,
                    SnapElementKind.VirtualDesktop,
                    0,
                    string.Empty,
                    "VirtualDesktop"));
            }
        }
        catch (Exception)
        {
            // 兜底继续
        }

        if (results.Count == 0)
        {
            results.Add(new SnapElementCandidate(
                virtualBounds,
                IntPtr.Zero,
                SnapElementKind.VirtualDesktop,
                0,
                string.Empty,
                "VirtualDesktop"));
        }

        return results;
    }

    /// <summary>
    /// 将命中 (virtualPhysX, virtualPhysY) 的最顶层窗口动态插队到采集队首并赋予优先时间预算。
    /// </summary>
    public void PrioritizeWindowAtVirtualPoint(int virtualPhysX, int virtualPhysY)
    {
        _hintVx = virtualPhysX;
        _hintVy = virtualPhysY;
        _hasHint = true;
        Interlocked.Increment(ref _hintGeneration);

        if (_disposed) return;
        try
        {
            lock (_gate)
            {
                if (_disposed) return;
                WindowCandidate? target = null;
                foreach (WindowCandidate window in _topWindows)
                {
                    if (window is null) continue;
                    if (!window.PhysicalBounds.Contains(virtualPhysX, virtualPhysY)) continue;
                    if (window.PhysicalBounds.Intersect(_desktop.VirtualBounds).IsEmpty) continue;
                    target = window;
                    break;
                }
                if (target is null) return;

                int index = IndexOfWindow(_pending, target);
                if (index < 0) return; // 已完成或正在采集中，无需重排。
                if (index > 0)
                {
                    _pending.RemoveAt(index);
                    _pending.Insert(0, target);
                }
                _priorityWindows.Add(target);
            }
        }
        catch (Exception)
        {
            // 忽略插队失败，不影响核心流程。
        }
    }

    internal bool WaitForCompletion(int timeoutMs)
    {
        long deadline = timeoutMs == Timeout.Infinite
            ? long.MaxValue
            : Environment.TickCount64 + Math.Max(0, timeoutMs);

        lock (_gate)
        {
            while (!_completed)
            {
                if (deadline == long.MaxValue)
                {
                    Monitor.Wait(_gate);
                    continue;
                }
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) return _completed;
                Monitor.Wait(_gate, (int)Math.Min(int.MaxValue, remaining));
            }
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _completed = true;
            Monitor.PulseAll(_gate);
        }

        try
        {
            _cts.Cancel();
        }
        catch (Exception)
        {
        }

        lock (_notifyGate)
        {
            _notifyPending = false;
            _notifyTimerScheduled = false;
            if (_notifyTimer is not null)
            {
                try { _notifyTimer.Dispose(); } catch (Exception) { }
                _notifyTimer = null;
            }
        }

        Thread? worker = _worker;
        if (worker is not null && worker != Thread.CurrentThread)
        {
            try
            {
                worker.Join(200);
            }
            catch (Exception)
            {
            }
        }

        if (worker is null || !worker.IsAlive)
        {
            try
            {
                _cts.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    // ── 后台采集循环与通知 ──────────────────────────────────────────────────

    private void RunScanLoop(CancellationToken token)
    {
        try
        {
            while (true)
            {
                WindowCandidate next;
                bool isPriority;
                lock (_gate)
                {
                    if (_disposed || token.IsCancellationRequested || _pending.Count == 0)
                        break;
                    next = _pending[0];
                    _pending.RemoveAt(0);
                    isPriority = _priorityWindows.Remove(next);
                }

                _probeBudget.Milliseconds = isPriority ? PriorityBudgetMs : BackgroundBudgetMs;

                IReadOnlyList<SnapElementCandidate> elements;
                try
                {
                    elements = _elementProbe(next, token) ?? Array.Empty<SnapElementCandidate>();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception)
                {
                    elements = Array.Empty<SnapElementCandidate>();
                }

                if (token.IsCancellationRequested || _disposed)
                    break;

                _elementsByWindow[next.Handle] = NormalizeProbeResult(elements);
                ScheduleNotification(isPriority);
            }
        }
        catch (Exception)
        {
            // 后台线程绝不向进程抛未捕获异常。
        }
        finally
        {
            DisposeNativeChannel();
            FlushNotifications();
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    private static IReadOnlyList<SnapElementCandidate> NormalizeProbeResult(IReadOnlyList<SnapElementCandidate> elements)
    {
        if (elements is null || elements.Count == 0) return Array.Empty<SnapElementCandidate>();
        var list = new List<SnapElementCandidate>(elements.Count);
        for (int i = 0; i < elements.Count; i++)
        {
            SnapElementCandidate candidate = elements[i];
            if (candidate is not null) list.Add(candidate);
        }
        if (list.Count == 0) return Array.Empty<SnapElementCandidate>();
        SortHitsInPlace(list);
        return list;
    }

    /// <summary>按查询热路径的比较器预排序；已有序时跳过排序（真实探针结果在去重阶段已排好）。</summary>
    private static void SortHitsInPlace(List<SnapElementCandidate> list)
    {
        bool sorted = true;
        for (int i = 1; i < list.Count; i++)
        {
            if (CompareHitsByArea(list[i - 1], list[i]) > 0)
            {
                sorted = false;
                break;
            }
        }
        if (!sorted) list.Sort(CompareHitsByArea);
    }

    private void ScheduleNotification(bool immediate)
    {
        bool raiseNow = false;
        lock (_notifyGate)
        {
            if (_disposed) return;
            _notifyPending = true;

            if (immediate || !_firstNotificationSent)
            {
                _firstNotificationSent = true;
                raiseNow = true;
                if (_notifyTimer is not null && _notifyTimerScheduled)
                {
                    _notifyTimerScheduled = false;
                    try { _notifyTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (Exception) { }
                }
            }
            else if (!_notifyTimerScheduled)
            {
                try
                {
                    _notifyTimer ??= new System.Threading.Timer(
                        static state => ((UIElementSnapshotSession)state!).OnNotifyTimer(),
                        this,
                        Timeout.Infinite,
                        Timeout.Infinite);
                    _notifyTimerScheduled = true;
                    _notifyTimer.Change(NotifyThrottleMs, Timeout.Infinite);
                }
                catch (Exception)
                {
                    _notifyTimerScheduled = false;
                    raiseNow = true;
                }
            }
        }

        if (raiseNow) RaiseElementsUpdated();
    }

    private void OnNotifyTimer()
    {
        lock (_notifyGate)
        {
            _notifyTimerScheduled = false;
            if (_disposed) return;
        }
        RaiseElementsUpdated();
    }

    private void FlushNotifications()
    {
        lock (_notifyGate)
        {
            if (_disposed)
            {
                _notifyPending = false;
                return;
            }
            if (_notifyTimer is not null && _notifyTimerScheduled)
            {
                _notifyTimerScheduled = false;
                try { _notifyTimer.Change(Timeout.Infinite, Timeout.Infinite); } catch (Exception) { }
            }
        }
        RaiseElementsUpdated();
    }

    private void RaiseElementsUpdated()
    {
        lock (_raiseGate)
        {
            bool shouldRaise;
            lock (_notifyGate)
            {
                if (_disposed) return;
                shouldRaise = _notifyPending;
                _notifyPending = false;
            }
            if (!shouldRaise) return;
            try
            {
                ElementsUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception)
            {
                // 订阅方异常不得影响采集线程。
            }
        }
    }

    // ── 顶层窗口队列辅助 ────────────────────────────────────────────────────

    private static int IndexOfWindow(List<WindowCandidate> list, WindowCandidate target)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], target)) return i;
        }
        return -1;
    }

    private static IReadOnlyList<WindowCandidate> FilterOwnProcessWindows(
        IReadOnlyList<WindowCandidate>? topWindows,
        int excludeProcessId)
    {
        if (topWindows is null || topWindows.Count == 0) return Array.Empty<WindowCandidate>();
        if (excludeProcessId <= 0)
        {
            var all = new List<WindowCandidate>(topWindows.Count);
            foreach (WindowCandidate window in topWindows)
            {
                if (window is not null) all.Add(window);
            }
            return all;
        }

        var filtered = new List<WindowCandidate>(topWindows.Count);
        uint excluded = unchecked((uint)excludeProcessId);
        foreach (WindowCandidate window in topWindows)
        {
            if (window is null) continue;
            bool own = false;
            if (window.Handle != IntPtr.Zero)
            {
                try
                {
                    NativeMethods.GetWindowThreadProcessId(window.Handle, out uint pid);
                    own = pid == excluded;
                }
                catch (Exception)
                {
                }
            }
            if (!own) filtered.Add(window);
        }
        return filtered;
    }

    private static bool IsFullyOccluded(PhysicalRect target, List<PhysicalRect> higherRects)
    {
        if (target.IsEmpty || higherRects.Count == 0) return false;

        var pieces = new List<PhysicalRect>(higherRects.Count);
        long areaSum = 0;
        for (int i = 0; i < higherRects.Count; i++)
        {
            PhysicalRect intersection = higherRects[i].Intersect(target);
            if (intersection.IsEmpty) continue;
            pieces.Add(intersection);
            areaSum += intersection.Area;
        }
        if (pieces.Count == 0 || areaSum < target.Area) return false;

        var xs = new List<int>(pieces.Count * 2 + 2) { target.Left, target.Right };
        for (int i = 0; i < pieces.Count; i++)
        {
            xs.Add(pieces[i].Left);
            xs.Add(pieces[i].Right);
        }
        xs.Sort();

        long covered = 0;
        var intervals = new List<(int Top, int Bottom)>(pieces.Count);
        for (int i = 0; i + 1 < xs.Count; i++)
        {
            int x0 = xs[i];
            int x1 = xs[i + 1];
            if (x1 <= x0) continue;

            intervals.Clear();
            for (int p = 0; p < pieces.Count; p++)
            {
                PhysicalRect piece = pieces[p];
                if (piece.Left <= x0 && piece.Right >= x1)
                    intervals.Add((piece.Top, piece.Bottom));
            }
            if (intervals.Count == 0) continue;

            intervals.Sort(static (a, b) => a.Top.CompareTo(b.Top));
            int curTop = intervals[0].Top;
            int curBottom = intervals[0].Bottom;
            long coveredY = 0;
            for (int k = 1; k < intervals.Count; k++)
            {
                (int top, int bottom) = intervals[k];
                if (top <= curBottom)
                {
                    if (bottom > curBottom) curBottom = bottom;
                }
                else
                {
                    coveredY += curBottom - curTop;
                    curTop = top;
                    curBottom = bottom;
                }
            }
            coveredY += curBottom - curTop;
            covered += (long)(x1 - x0) * coveredY;
            if (covered >= target.Area) return true;
        }
        return covered >= target.Area;
    }

    // ── 真实双路采集：Win32 子窗口 + UIA 批量缓存 ──────────────────────────

    private IReadOnlyList<SnapElementCandidate> ProbeWindowElements(
        WindowCandidate window,
        CapturedDesktop desktop,
        ProbeBudget budget,
        CancellationToken ct)
    {
        try
        {
            if (window is null || desktop is null || ct.IsCancellationRequested)
                return Array.Empty<SnapElementCandidate>();

            PhysicalRect windowBounds = window.PhysicalBounds;
            if (windowBounds.IsEmpty) return Array.Empty<SnapElementCandidate>();
            PhysicalRect windowClip = windowBounds.Intersect(desktop.VirtualBounds);
            if (windowClip.IsEmpty) return Array.Empty<SnapElementCandidate>();

            int budgetMs = budget.Milliseconds > 0 ? budget.Milliseconds : BackgroundBudgetMs;
            var stopwatch = Stopwatch.StartNew();
            var candidates = new List<SnapElementCandidate>(64);

            bool responsive = IsWindowResponsive(window.Handle);
            try
            {
                CollectWin32ChildWindows(window, windowClip, stopwatch, budgetMs, ct, candidates);
            }
            catch (Exception)
            {
            }

            if (responsive && !ct.IsCancellationRequested && stopwatch.ElapsedMilliseconds < budgetMs)
            {
                bool nativeCollected = false;
                try
                {
                    nativeCollected = CollectAutomationElementsNative(
                        window, windowClip, stopwatch, budgetMs, ct, candidates);
                }
                catch (Exception)
                {
                    nativeCollected = false;
                }

                // 原生 COM UIA3 通道不可用或失败时，自动回退到托管批量查询。
                if (!nativeCollected && !ct.IsCancellationRequested && stopwatch.ElapsedMilliseconds < budgetMs)
                {
                    try
                    {
                        CollectAutomationElementsManaged(window, windowClip, stopwatch, budgetMs, ct, candidates);
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            return DeduplicateWindowCandidates(candidates, windowClip);
        }
        catch (Exception)
        {
            return Array.Empty<SnapElementCandidate>();
        }
    }

    private static bool IsWindowResponsive(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return false;
        try
        {
            IntPtr result = NativeMethods.SendMessageTimeout(
                hWnd,
                NativeMethods.WM_NULL,
                IntPtr.Zero,
                IntPtr.Zero,
                NativeMethods.SMTO_ABORTIFHUNG,
                (uint)ResponsivenessTimeoutMs,
                out _);
            return result != IntPtr.Zero;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void CollectWin32ChildWindows(
        WindowCandidate window,
        PhysicalRect windowClip,
        Stopwatch stopwatch,
        int budgetMs,
        CancellationToken ct,
        List<SnapElementCandidate> output)
    {
        IntPtr rootHandle = window.Handle;
        if (rootHandle == IntPtr.Zero) return;

        NativeMethods.EnumWindowsProc callback = (child, _) =>
        {
            try
            {
                if (ct.IsCancellationRequested || stopwatch.ElapsedMilliseconds >= budgetMs) return false;
                if (child == IntPtr.Zero || child == rootHandle) return true;
                if (!NativeMethods.IsWindowVisible(child)) return true;
                if (!NativeMethods.GetWindowRect(child, out NativeMethods.RECT rect)) return true;

                PhysicalRect raw = PhysicalRect.FromEdges(rect.Left, rect.Top, rect.Right, rect.Bottom);
                if (raw.IsEmpty) return true;
                PhysicalRect clipped = raw.Intersect(windowClip);
                if (clipped.IsEmpty || !PassesSizeGate(clipped)) return true;
                if (AreNearCoincident(clipped, windowClip)) return true;

                string className = ReadWindowClassName(child);
                output.Add(new SnapElementCandidate(
                    clipped,
                    rootHandle,
                    SnapElementKind.ChildWindow,
                    1,
                    string.Empty,
                    className));
            }
            catch (Exception)
            {
            }
            return true;
        };

        try
        {
            NativeMethods.EnumChildWindows(rootHandle, callback, IntPtr.Zero);
        }
        finally
        {
            GC.KeepAlive(callback);
        }
    }

    private static string ReadWindowClassName(IntPtr hWnd)
    {
        try
        {
            var buffer = new StringBuilder(256);
            int length = NativeMethods.GetClassName(hWnd, buffer, buffer.Capacity);
            return length > 0 ? buffer.ToString() : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private void CollectAutomationElementsManaged(
        WindowCandidate window,
        PhysicalRect windowClip,
        Stopwatch stopwatch,
        int budgetMs,
        CancellationToken ct,
        List<SnapElementCandidate> output)
    {
        if (window.Handle == IntPtr.Zero) return;

        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(window.Handle);
        }
        catch (Exception)
        {
            return;
        }
        if (root is null) return;

        var cache = new CacheRequest();
        try
        {
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.IsOffscreenProperty);
            cache.TreeScope = TreeScope.Element | TreeScope.Children;
            cache.AutomationElementMode = AutomationElementMode.Full;
            cache.TreeFilter = Automation.ControlViewCondition;
        }
        catch (Exception)
        {
            return;
        }

        var priorityQueue = new Queue<ManagedNode>();
        var normalQueue = new Queue<ManagedNode>();
        var rootNode = new ManagedNode
        {
            Element = root,
            Depth = 0,
            RawDepth = 0,
            ChildrenPreCached = false
        };
        if (HasHintAt(windowClip))
            priorityQueue.Enqueue(rootNode);
        else
            normalQueue.Enqueue(rootNode);

        int visited = 0;
        int seenHintGeneration = Volatile.Read(ref _hintGeneration);
        int totalQueued = 1;

        while (TryDequeueManaged(priorityQueue, normalQueue, ref seenHintGeneration, out ManagedNode node))
        {
            if (ct.IsCancellationRequested) return;
            if (output.Count >= MaxCandidatesPerWindow) return;
            if (visited >= MaxVisitedNodes) return;
            if (stopwatch.ElapsedMilliseconds >= budgetMs) return;

            AutomationElement parent = node.Element;
            int depth = node.Depth;
            int rawDepth = node.RawDepth;
            visited++;
            totalQueued--;
            if (depth >= MaxDepth) continue;

            ChildReadResult childResult = ReadChildren(
                parent,
                node.ChildrenPreCached,
                cache,
                stopwatch,
                budgetMs,
                ct);

            int childDepth = depth + 1;
            for (int i = 0; i < childResult.Children.Count; i++)
            {
                if (ct.IsCancellationRequested) return;
                if (output.Count >= MaxCandidatesPerWindow) return;
                if (stopwatch.ElapsedMilliseconds >= budgetMs) return;

                AutomationElement child = childResult.Children[i];
                if (child is null) continue;

                if (!TryReadAutomationProperties(
                        child,
                        childResult.ChildrenCached,
                        out System.Windows.Rect rawRect,
                        out string controlTypeName,
                        out bool isOffscreen))
                {
                    continue;
                }

                bool validRect = TryToPhysicalRect(rawRect, out PhysicalRect bounds);
                bool intersectsWindow = validRect && !bounds.Intersect(windowClip).IsEmpty;

                // 剪枝：已有有效矩形但完全落在窗口外（不可能是全窗壳层）的容器不再展开。
                if (validRect && !intersectsWindow) continue;

                PhysicalRect clipped = intersectsWindow ? bounds.Intersect(windowClip) : default;
                bool isWindowShell = intersectsWindow && AreNearCoincident(clipped, windowClip);

                bool skippedControlType = IsSkippedControlType(controlTypeName);
                if (!isOffscreen && !skippedControlType && validRect && !isWindowShell)
                {
                    if (!clipped.IsEmpty && PassesSizeGate(clipped))
                    {
                        SnapElementKind kind = IsContainerControlType(controlTypeName)
                            ? SnapElementKind.Container
                            : SnapElementKind.Element;
                        output.Add(new SnapElementCandidate(
                            clipped,
                            window.Handle,
                            kind,
                            childDepth,
                            string.Empty,
                            controlTypeName));
                        if (output.Count >= MaxCandidatesPerWindow) return;
                    }
                }

                int nextDepth = isWindowShell ? depth : childDepth;
                if (nextDepth < MaxDepth &&
                    rawDepth + 1 < MaxTraversalDepth &&
                    visited + totalQueued < MaxVisitedNodes)
                {
                    var childNode = new ManagedNode
                    {
                        Element = child,
                        Depth = nextDepth,
                        RawDepth = rawDepth + 1,
                        ChildrenPreCached = childResult.GrandchildrenPreCached,
                        Bounds = bounds,
                        HasBounds = validRect
                    };
                    if (validRect && HasHintAt(bounds))
                        priorityQueue.Enqueue(childNode);
                    else
                        normalQueue.Enqueue(childNode);
                    totalQueued++;
                }
            }
        }
    }

    private bool HasHintAt(PhysicalRect bounds)
    {
        if (!_hasHint) return false;
        int hintX = _hintVx;
        int hintY = _hintVy;
        return bounds.Contains(hintX, hintY);
    }

    private bool TryDequeueManaged(
        Queue<ManagedNode> priorityQueue,
        Queue<ManagedNode> normalQueue,
        ref int seenHintGeneration,
        out ManagedNode node)
    {
        if (priorityQueue.Count > 0)
        {
            node = priorityQueue.Dequeue();
            return true;
        }

        if (normalQueue.Count > 0 && _hasHint)
        {
            int generation = Volatile.Read(ref _hintGeneration);
            if (generation != seenHintGeneration)
            {
                seenHintGeneration = generation;
                int hintX = _hintVx;
                int hintY = _hintVy;
                int count = normalQueue.Count;
                ManagedNode found = default;
                bool hasFound = false;
                for (int i = 0; i < count; i++)
                {
                    ManagedNode candidate = normalQueue.Dequeue();
                    if (!hasFound && candidate.HasBounds && candidate.Bounds.Contains(hintX, hintY))
                    {
                        found = candidate;
                        hasFound = true;
                    }
                    else
                    {
                        normalQueue.Enqueue(candidate);
                    }
                }
                if (hasFound)
                {
                    node = found;
                    return true;
                }
            }
        }

        if (normalQueue.Count > 0)
        {
            node = normalQueue.Dequeue();
            return true;
        }

        node = default;
        return false;
    }

    private static ChildReadResult ReadChildren(
        AutomationElement parent,
        bool parentChildrenPreCached,
        CacheRequest cache,
        Stopwatch stopwatch,
        int budgetMs,
        CancellationToken ct)
    {
        var children = new List<AutomationElement>(8);

        if (parentChildrenPreCached)
        {
            try
            {
                AutomationElementCollection? cachedChildren = parent.CachedChildren;
                if (cachedChildren is not null)
                {
                    int count = cachedChildren.Count;
                    for (int i = 0; i < count; i++)
                    {
                        if (ct.IsCancellationRequested || stopwatch.ElapsedMilliseconds >= budgetMs) break;
                        try
                        {
                            AutomationElement? child = cachedChildren[i];
                            if (child is not null) children.Add(child);
                        }
                        catch (Exception)
                        {
                        }
                    }
                    return new ChildReadResult(children, true, false);
                }
            }
            catch (Exception)
            {
                children.Clear();
            }
        }

        // 缓存激活作用域下用 FindAll 一次性批量取回本层全部子元素，
        // 不再对每个兄弟节点单独发起跨进程 GetFirstChild/GetNextSibling RPC。
        try
        {
            using (cache.Activate())
            {
                AutomationElementCollection all = parent.FindAll(TreeScope.Children, Automation.ControlViewCondition);
                int count = all.Count;
                for (int i = 0; i < count; i++)
                {
                    if (ct.IsCancellationRequested || stopwatch.ElapsedMilliseconds >= budgetMs) break;
                    try
                    {
                        AutomationElement? child = all[i];
                        if (child is not null) children.Add(child);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            return new ChildReadResult(children, true, true);
        }
        catch (Exception)
        {
            children.Clear();
        }

        // 缓存批取不可用时的无缓存批量回退。
        try
        {
            AutomationElementCollection all = parent.FindAll(TreeScope.Children, Automation.ControlViewCondition);
            int count = all.Count;
            for (int i = 0; i < count; i++)
            {
                if (ct.IsCancellationRequested || stopwatch.ElapsedMilliseconds >= budgetMs) break;
                try
                {
                    AutomationElement? child = all[i];
                    if (child is not null) children.Add(child);
                }
                catch (Exception)
                {
                }
            }
            return new ChildReadResult(children, false, false);
        }
        catch (Exception)
        {
        }

        return new ChildReadResult(new List<AutomationElement>(0), false, false);
    }

    private static bool TryReadAutomationProperties(
        AutomationElement element,
        bool fromCache,
        out System.Windows.Rect rect,
        out string controlTypeName,
        out bool isOffscreen)
    {
        rect = default;
        controlTypeName = string.Empty;
        isOffscreen = false;
        try
        {
            AutomationElement.AutomationElementInformation info = fromCache ? element.Cached : element.Current;
            rect = info.BoundingRectangle;
            ControlType? controlType = info.ControlType;
            controlTypeName = StripControlTypePrefix(controlType?.ProgrammaticName ?? string.Empty);
            isOffscreen = info.IsOffscreen;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ── 原生 COM UIA3 批量查询通道（零外部依赖） ─────────────────────────

    private const int TreeScopeElement = 1;
    private const int TreeScopeChildren = 2;
    private const int AutomationElementModeFull = 1;
    private const int BoundingRectanglePropertyId = 30001;
    private const int ControlTypePropertyId = 30003;
    private const int IsOffscreenPropertyId = 30022;

    private static readonly Guid ClsidUia8 = new("e22ad333-b25f-460c-83d0-0581107395c9");
    private static readonly Guid ClsidUia = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    private static readonly Guid IidUiaAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface UiaCondition
    {
    }

    [ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface UiaCacheRequest
    {
        [PreserveSig] int AddProperty(int propertyId);
        [PreserveSig] int AddPattern(int patternId);
        [PreserveSig] int Clone([MarshalAs(UnmanagedType.Interface)] out UiaCacheRequest? cloned);
        [PreserveSig] int get_TreeScope(out int scope);
        [PreserveSig] int put_TreeScope(int scope);
        [PreserveSig] int get_TreeFilter([MarshalAs(UnmanagedType.Interface)] out UiaCondition? filter);
        [PreserveSig] int put_TreeFilter([MarshalAs(UnmanagedType.Interface)] UiaCondition? filter);
        [PreserveSig] int get_AutomationElementMode(out int mode);
        [PreserveSig] int put_AutomationElementMode(int mode);
    }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface UiaElementArray
    {
        [PreserveSig] int get_Length(out int length);
        [PreserveSig] int GetElement(int index, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface UiaElement
    {
        [PreserveSig] int SetFocus();
        [PreserveSig] int GetRuntimeId(out IntPtr runtimeId);
        [PreserveSig] int FindFirst(int scope, [MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, [MarshalAs(UnmanagedType.Interface)] out UiaElement? found);
        [PreserveSig] int FindAll(int scope, [MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, [MarshalAs(UnmanagedType.Interface)] out UiaElementArray? found);
        [PreserveSig] int FindFirstBuildCache(int scope, [MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? found);
        [PreserveSig] int FindAllBuildCache(int scope, [MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElementArray? found);
        [PreserveSig] int BuildUpdatedCache([MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? updatedElement);
        [PreserveSig] int GetCurrentPropertyValue(int propertyId, out IntPtr retVal);
        [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, out IntPtr retVal);
        [PreserveSig] int GetCachedPropertyValue(int propertyId, out IntPtr retVal);
        [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, out IntPtr retVal);
        [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);
        [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out IntPtr patternObject);
        [PreserveSig] int GetCurrentPattern(int patternId, out IntPtr patternObject);
        [PreserveSig] int GetCachedPattern(int patternId, out IntPtr patternObject);
        [PreserveSig] int GetCachedParent([MarshalAs(UnmanagedType.Interface)] out UiaElement? parent);
        [PreserveSig] int GetCachedChildren([MarshalAs(UnmanagedType.Interface)] out UiaElementArray? children);
        [PreserveSig] int get_CurrentProcessId(out int retVal);
        [PreserveSig] int get_CurrentControlType(out int retVal);
        [PreserveSig] int get_CurrentLocalizedControlType(out IntPtr retVal);
        [PreserveSig] int get_CurrentName(out IntPtr retVal);
        [PreserveSig] int get_CurrentAcceleratorKey(out IntPtr retVal);
        [PreserveSig] int get_CurrentAccessKey(out IntPtr retVal);
        [PreserveSig] int get_CurrentHasKeyboardFocus(out int retVal);
        [PreserveSig] int get_CurrentIsKeyboardFocusable(out int retVal);
        [PreserveSig] int get_CurrentIsEnabled(out int retVal);
        [PreserveSig] int get_CurrentAutomationId(out IntPtr retVal);
        [PreserveSig] int get_CurrentClassName(out IntPtr retVal);
        [PreserveSig] int get_CurrentHelpText(out IntPtr retVal);
        [PreserveSig] int get_CurrentCulture(out int retVal);
        [PreserveSig] int get_CurrentIsControlElement(out int retVal);
        [PreserveSig] int get_CurrentIsContentElement(out int retVal);
        [PreserveSig] int get_CurrentIsPassword(out int retVal);
        [PreserveSig] int get_CurrentNativeWindowHandle(out int retVal);
        [PreserveSig] int get_CurrentItemType(out IntPtr retVal);
        [PreserveSig] int get_CurrentIsOffscreen(out int retVal);
        [PreserveSig] int get_CurrentOrientation(out int retVal);
        [PreserveSig] int get_CurrentFrameworkId(out IntPtr retVal);
        [PreserveSig] int get_CurrentIsRequiredForForm(out int retVal);
        [PreserveSig] int get_CurrentItemStatus(out IntPtr retVal);
        [PreserveSig] int get_CurrentBoundingRectangle(out NativeRect retVal);
        [PreserveSig] int get_CurrentLabeledBy([MarshalAs(UnmanagedType.Interface)] out UiaElement? retVal);
        [PreserveSig] int get_CurrentAriaRole(out IntPtr retVal);
        [PreserveSig] int get_CurrentAriaProperties(out IntPtr retVal);
        [PreserveSig] int get_CurrentIsDataValidForForm(out int retVal);
        [PreserveSig] int get_CurrentControllerFor([MarshalAs(UnmanagedType.Interface)] out UiaElementArray? retVal);
        [PreserveSig] int get_CurrentDescribedBy([MarshalAs(UnmanagedType.Interface)] out UiaElementArray? retVal);
        [PreserveSig] int get_CurrentFlowsTo([MarshalAs(UnmanagedType.Interface)] out UiaElementArray? retVal);
        [PreserveSig] int get_CurrentProviderDescription(out IntPtr retVal);
        [PreserveSig] int get_CachedProcessId(out int retVal);
        [PreserveSig] int get_CachedControlType(out int retVal);
        [PreserveSig] int get_CachedLocalizedControlType(out IntPtr retVal);
        [PreserveSig] int get_CachedName(out IntPtr retVal);
        [PreserveSig] int get_CachedAcceleratorKey(out IntPtr retVal);
        [PreserveSig] int get_CachedAccessKey(out IntPtr retVal);
        [PreserveSig] int get_CachedHasKeyboardFocus(out int retVal);
        [PreserveSig] int get_CachedIsKeyboardFocusable(out int retVal);
        [PreserveSig] int get_CachedIsEnabled(out int retVal);
        [PreserveSig] int get_CachedAutomationId(out IntPtr retVal);
        [PreserveSig] int get_CachedClassName(out IntPtr retVal);
        [PreserveSig] int get_CachedHelpText(out IntPtr retVal);
        [PreserveSig] int get_CachedCulture(out int retVal);
        [PreserveSig] int get_CachedIsControlElement(out int retVal);
        [PreserveSig] int get_CachedIsContentElement(out int retVal);
        [PreserveSig] int get_CachedIsPassword(out int retVal);
        [PreserveSig] int get_CachedNativeWindowHandle(out int retVal);
        [PreserveSig] int get_CachedItemType(out IntPtr retVal);
        [PreserveSig] int get_CachedIsOffscreen(out int retVal);
        [PreserveSig] int get_CachedOrientation(out int retVal);
        [PreserveSig] int get_CachedFrameworkId(out IntPtr retVal);
        [PreserveSig] int get_CachedIsRequiredForForm(out int retVal);
        [PreserveSig] int get_CachedItemStatus(out IntPtr retVal);
        [PreserveSig] int get_CachedBoundingRectangle(out NativeRect retVal);
        [PreserveSig] int get_CachedLabeledBy([MarshalAs(UnmanagedType.Interface)] out UiaElement? retVal);
        [PreserveSig] int get_CachedAriaRole(out IntPtr retVal);
        [PreserveSig] int get_CachedAriaProperties(out IntPtr retVal);
        [PreserveSig] int get_CachedIsDataValidForForm(out int retVal);
        [PreserveSig] int get_CachedControllerFor([MarshalAs(UnmanagedType.Interface)] out UiaElementArray? retVal);
        [PreserveSig] int get_CachedDescribedBy([MarshalAs(UnmanagedType.Interface)] out UiaElementArray? retVal);
        [PreserveSig] int get_CachedFlowsTo([MarshalAs(UnmanagedType.Interface)] out UiaElementArray? retVal);
        [PreserveSig] int get_CachedProviderDescription(out IntPtr retVal);
        [PreserveSig] int GetClickablePoint(out IntPtr clickablePoint);
    }

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface UiaAutomation
    {
        [PreserveSig] int CompareElements(IntPtr el1, IntPtr el2, out int areSame);
        [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);
        [PreserveSig] int GetRootElement([MarshalAs(UnmanagedType.Interface)] out UiaElement? root);
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int ElementFromPoint(IntPtr pt, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int GetFocusedElement([MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int GetRootElementBuildCache([MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? root);
        [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int ElementFromPointBuildCache(IntPtr pt, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int GetFocusedElementBuildCache([MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int CreateTreeWalker([MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, out IntPtr walker);
        [PreserveSig] int get_ControlViewWalker(out IntPtr walker);
        [PreserveSig] int get_ContentViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int get_ControlViewCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int get_ContentViewCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateCacheRequest([MarshalAs(UnmanagedType.Interface)] out UiaCacheRequest? cacheRequest);
        [PreserveSig] int CreateTrueCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateFalseCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreatePropertyCondition(int propertyId, IntPtr value, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreatePropertyConditionEx(int propertyId, IntPtr value, int flags, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateAndCondition([MarshalAs(UnmanagedType.Interface)] UiaCondition? first, [MarshalAs(UnmanagedType.Interface)] UiaCondition? second, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateAndConditionFromArray(IntPtr conditions, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateAndConditionFromNativeArray(IntPtr conditions, int count, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateOrCondition([MarshalAs(UnmanagedType.Interface)] UiaCondition? first, [MarshalAs(UnmanagedType.Interface)] UiaCondition? second, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateOrConditionFromArray(IntPtr conditions, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateOrConditionFromNativeArray(IntPtr conditions, int count, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateNotCondition([MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? result);
        [PreserveSig] int AddAutomationEventHandler(int eventId, [MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveAutomationEventHandler(int eventId, [MarshalAs(UnmanagedType.Interface)] UiaElement? element, IntPtr handler);
        [PreserveSig] int AddPropertyChangedEventHandlerNativeArray([MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler, IntPtr propertyArray, int propertyCount);
        [PreserveSig] int AddPropertyChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler, IntPtr propertyArray);
        [PreserveSig] int RemovePropertyChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, IntPtr handler);
        [PreserveSig] int AddStructureChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveStructureChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, IntPtr handler);
        [PreserveSig] int AddFocusChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveFocusChangedEventHandler(IntPtr handler);
        [PreserveSig] int RemoveAllEventHandlers();
        [PreserveSig] int IntNativeArrayToSafeArray(IntPtr array, int arrayCount, out IntPtr safeArray);
        [PreserveSig] int IntSafeArrayToNativeArray(IntPtr safeArray, out IntPtr array, out int arrayCount);
        [PreserveSig] int RectToVariant(NativeRect rect, out IntPtr variant);
        [PreserveSig] int VariantToRect(IntPtr variant, out NativeRect rect);
        [PreserveSig] int SafeArrayToRectNativeArray(IntPtr safeArray, out IntPtr rects, out int rectCount);
        [PreserveSig] int CreateProxyFactoryEntry(IntPtr factory, out IntPtr proxyFactoryEntry);
        [PreserveSig] int get_ProxyFactoryMapping(out IntPtr mapping);
        [PreserveSig] int GetPropertyProgrammaticName(int propertyId, out IntPtr name);
        [PreserveSig] int GetPatternProgrammaticName(int patternId, out IntPtr name);
        [PreserveSig] int PollForPotentialSupportedPatterns([MarshalAs(UnmanagedType.Interface)] UiaElement? element, out IntPtr patternIds, out IntPtr names);
        [PreserveSig] int PollForPotentialSupportedProperties([MarshalAs(UnmanagedType.Interface)] UiaElement? element, out IntPtr propertyIds, out IntPtr names);
        [PreserveSig] int CheckNotSupported(IntPtr value, out int isNotSupported);
        [PreserveSig] int get_ReservedNotSupportedValue(out IntPtr value);
        [PreserveSig] int get_ReservedMixedAttributeValue(out IntPtr value);
        [PreserveSig] int ElementFromIAccessible(IntPtr accessible, int childId, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int ElementFromIAccessibleBuildCache(IntPtr accessible, int childId, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
    }

    [ComImport, Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface UiaAutomation2
    {
        [PreserveSig] int CompareElements(IntPtr el1, IntPtr el2, out int areSame);
        [PreserveSig] int CompareRuntimeIds(IntPtr runtimeId1, IntPtr runtimeId2, out int areSame);
        [PreserveSig] int GetRootElement([MarshalAs(UnmanagedType.Interface)] out UiaElement? root);
        [PreserveSig] int ElementFromHandle(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int ElementFromPoint(IntPtr pt, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int GetFocusedElement([MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int GetRootElementBuildCache([MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? root);
        [PreserveSig] int ElementFromHandleBuildCache(IntPtr hwnd, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int ElementFromPointBuildCache(IntPtr pt, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int GetFocusedElementBuildCache([MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int CreateTreeWalker([MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, out IntPtr walker);
        [PreserveSig] int get_ControlViewWalker(out IntPtr walker);
        [PreserveSig] int get_ContentViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewWalker(out IntPtr walker);
        [PreserveSig] int get_RawViewCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int get_ControlViewCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int get_ContentViewCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateCacheRequest([MarshalAs(UnmanagedType.Interface)] out UiaCacheRequest? cacheRequest);
        [PreserveSig] int CreateTrueCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateFalseCondition([MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreatePropertyCondition(int propertyId, IntPtr value, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreatePropertyConditionEx(int propertyId, IntPtr value, int flags, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateAndCondition([MarshalAs(UnmanagedType.Interface)] UiaCondition? first, [MarshalAs(UnmanagedType.Interface)] UiaCondition? second, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateAndConditionFromArray(IntPtr conditions, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateAndConditionFromNativeArray(IntPtr conditions, int count, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateOrCondition([MarshalAs(UnmanagedType.Interface)] UiaCondition? first, [MarshalAs(UnmanagedType.Interface)] UiaCondition? second, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateOrConditionFromArray(IntPtr conditions, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateOrConditionFromNativeArray(IntPtr conditions, int count, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? condition);
        [PreserveSig] int CreateNotCondition([MarshalAs(UnmanagedType.Interface)] UiaCondition? condition, [MarshalAs(UnmanagedType.Interface)] out UiaCondition? result);
        [PreserveSig] int AddAutomationEventHandler(int eventId, [MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveAutomationEventHandler(int eventId, [MarshalAs(UnmanagedType.Interface)] UiaElement? element, IntPtr handler);
        [PreserveSig] int AddPropertyChangedEventHandlerNativeArray([MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler, IntPtr propertyArray, int propertyCount);
        [PreserveSig] int AddPropertyChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler, IntPtr propertyArray);
        [PreserveSig] int RemovePropertyChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, IntPtr handler);
        [PreserveSig] int AddStructureChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, int scope, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveStructureChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaElement? element, IntPtr handler);
        [PreserveSig] int AddFocusChangedEventHandler([MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, IntPtr handler);
        [PreserveSig] int RemoveFocusChangedEventHandler(IntPtr handler);
        [PreserveSig] int RemoveAllEventHandlers();
        [PreserveSig] int IntNativeArrayToSafeArray(IntPtr array, int arrayCount, out IntPtr safeArray);
        [PreserveSig] int IntSafeArrayToNativeArray(IntPtr safeArray, out IntPtr array, out int arrayCount);
        [PreserveSig] int RectToVariant(NativeRect rect, out IntPtr variant);
        [PreserveSig] int VariantToRect(IntPtr variant, out NativeRect rect);
        [PreserveSig] int SafeArrayToRectNativeArray(IntPtr safeArray, out IntPtr rects, out int rectCount);
        [PreserveSig] int CreateProxyFactoryEntry(IntPtr factory, out IntPtr proxyFactoryEntry);
        [PreserveSig] int get_ProxyFactoryMapping(out IntPtr mapping);
        [PreserveSig] int GetPropertyProgrammaticName(int propertyId, out IntPtr name);
        [PreserveSig] int GetPatternProgrammaticName(int patternId, out IntPtr name);
        [PreserveSig] int PollForPotentialSupportedPatterns([MarshalAs(UnmanagedType.Interface)] UiaElement? element, out IntPtr patternIds, out IntPtr names);
        [PreserveSig] int PollForPotentialSupportedProperties([MarshalAs(UnmanagedType.Interface)] UiaElement? element, out IntPtr propertyIds, out IntPtr names);
        [PreserveSig] int CheckNotSupported(IntPtr value, out int isNotSupported);
        [PreserveSig] int get_ReservedNotSupportedValue(out IntPtr value);
        [PreserveSig] int get_ReservedMixedAttributeValue(out IntPtr value);
        [PreserveSig] int ElementFromIAccessible(IntPtr accessible, int childId, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int ElementFromIAccessibleBuildCache(IntPtr accessible, int childId, [MarshalAs(UnmanagedType.Interface)] UiaCacheRequest? cacheRequest, [MarshalAs(UnmanagedType.Interface)] out UiaElement? element);
        [PreserveSig] int get_AutoSetFocus(out int value);
        [PreserveSig] int put_AutoSetFocus(int value);
        [PreserveSig] int get_ConnectionTimeout(out int value);
        [PreserveSig] int put_ConnectionTimeout(int value);
        [PreserveSig] int get_TransactionTimeout(out int value);
        [PreserveSig] int put_TransactionTimeout(int value);
    }

    private sealed class NativeUiaChannel : IDisposable
    {
        private const uint ClsctxInprocServer = 1;

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoCreateInstance(
            ref Guid rclsid,
            IntPtr pUnkOuter,
            uint dwClsContext,
            ref Guid riid,
            out IntPtr ppv);

        public UiaAutomation Automation = null!;
        public UiaCondition Condition = null!;
        public UiaCacheRequest RootRequest = null!;
        public UiaCacheRequest ChildrenRequest = null!;
        private bool _disposed;

        public static NativeUiaChannel? TryCreate()
        {
            UiaAutomation? automation = null;
            UiaCondition? condition = null;
            UiaCacheRequest? rootRequest = null;
            UiaCacheRequest? childrenRequest = null;
            try
            {
                automation = TryCreateAutomation(ClsidUia8) ?? TryCreateAutomation(ClsidUia);
                if (automation is null) return null;

                try
                {
                    if (automation is UiaAutomation2 automation2)
                    {
                        automation2.put_ConnectionTimeout(120);
                        automation2.put_TransactionTimeout(150);
                    }
                }
                catch (Exception)
                {
                }

                if (automation.get_ControlViewCondition(out condition) != 0 || condition is null)
                {
                    ReleaseComQuietly(condition);
                    ReleaseComQuietly(automation);
                    return null;
                }

                if (automation.CreateCacheRequest(out rootRequest) != 0 ||
                    rootRequest is null ||
                    !ConfigureRequest(rootRequest, condition, TreeScopeElement))
                {
                    ReleaseComQuietly(rootRequest);
                    ReleaseComQuietly(condition);
                    ReleaseComQuietly(automation);
                    return null;
                }

                if (automation.CreateCacheRequest(out childrenRequest) != 0 ||
                    childrenRequest is null ||
                    !ConfigureRequest(childrenRequest, condition, TreeScopeElement))
                {
                    ReleaseComQuietly(childrenRequest);
                    ReleaseComQuietly(rootRequest);
                    ReleaseComQuietly(condition);
                    ReleaseComQuietly(automation);
                    return null;
                }

                return new NativeUiaChannel
                {
                    Automation = automation,
                    Condition = condition,
                    RootRequest = rootRequest,
                    ChildrenRequest = childrenRequest
                };
            }
            catch (Exception)
            {
                ReleaseComQuietly(childrenRequest);
                ReleaseComQuietly(rootRequest);
                ReleaseComQuietly(condition);
                ReleaseComQuietly(automation);
                return null;
            }
        }

        private static bool ConfigureRequest(UiaCacheRequest request, UiaCondition condition, int treeScope)
        {
            if (request.AddProperty(BoundingRectanglePropertyId) != 0) return false;
            if (request.AddProperty(ControlTypePropertyId) != 0) return false;
            if (request.AddProperty(IsOffscreenPropertyId) != 0) return false;
            if (request.put_TreeFilter(condition) != 0) return false;
            if (request.put_TreeScope(treeScope) != 0) return false;
            if (request.put_AutomationElementMode(AutomationElementModeFull) != 0) return false;
            return true;
        }

        private static UiaAutomation? TryCreateAutomation(Guid clsid)
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                Guid iid = IidUiaAutomation;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxInprocServer, ref iid, out ptr);
                if (hr != 0 || ptr == IntPtr.Zero) return null;
                object comObject = Marshal.GetObjectForIUnknown(ptr);
                if (comObject is UiaAutomation automation) return automation;
                ReleaseComQuietly(comObject);
                return null;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (ptr != IntPtr.Zero) Marshal.Release(ptr);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseComQuietly(ChildrenRequest);
            ReleaseComQuietly(RootRequest);
            ReleaseComQuietly(Condition);
            ReleaseComQuietly(Automation);
            ChildrenRequest = null!;
            RootRequest = null!;
            Condition = null!;
            Automation = null!;
        }
    }

    private static void ReleaseComQuietly(object? comObject)
    {
        if (comObject is null) return;
        try
        {
            if (Marshal.IsComObject(comObject))
                Marshal.ReleaseComObject(comObject);
        }
        catch (Exception)
        {
        }
    }

    private void DisposeNativeChannel()
    {
        NativeUiaChannel? channel = _nativeUia;
        _nativeUia = null;
        if (channel is null) return;
        try
        {
            channel.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private void DrainNativeQueue(Queue<NativeNode> queue)
    {
        while (queue.Count > 0)
        {
            NativeNode node = queue.Dequeue();
            ReleaseComQuietly(node.Element);
        }
    }

    private bool TryDequeueNative(
        Queue<NativeNode> priorityQueue,
        Queue<NativeNode> normalQueue,
        ref int seenHintGeneration,
        out NativeNode node)
    {
        if (priorityQueue.Count > 0)
        {
            node = priorityQueue.Dequeue();
            return true;
        }

        if (normalQueue.Count > 0 && _hasHint)
        {
            int generation = Volatile.Read(ref _hintGeneration);
            if (generation != seenHintGeneration)
            {
                seenHintGeneration = generation;
                int hintX = _hintVx;
                int hintY = _hintVy;
                int count = normalQueue.Count;
                NativeNode found = default;
                bool hasFound = false;
                for (int i = 0; i < count; i++)
                {
                    NativeNode candidate = normalQueue.Dequeue();
                    if (!hasFound && candidate.HasBounds && candidate.Bounds.Contains(hintX, hintY))
                    {
                        found = candidate;
                        hasFound = true;
                    }
                    else
                    {
                        normalQueue.Enqueue(candidate);
                    }
                }
                if (hasFound)
                {
                    node = found;
                    return true;
                }
            }
        }

        if (normalQueue.Count > 0)
        {
            node = normalQueue.Dequeue();
            return true;
        }

        node = default;
        return false;
    }

    private bool CollectAutomationElementsNative(
        WindowCandidate window,
        PhysicalRect windowClip,
        Stopwatch stopwatch,
        int budgetMs,
        CancellationToken ct,
        List<SnapElementCandidate> output)
    {
        if (window.Handle == IntPtr.Zero || _nativeUiaUnavailable) return false;

        NativeUiaChannel? channel = _nativeUia;
        if (channel is null)
        {
            channel = NativeUiaChannel.TryCreate();
            if (channel is null)
            {
                _nativeUiaUnavailable = true;
                return false;
            }
            _nativeUia = channel;
        }

        UiaElement? root = null;
        try
        {
            int hr = channel.Automation.ElementFromHandleBuildCache(
                window.Handle,
                channel.RootRequest,
                out root);
            if (hr != 0 || root is null) return false;
        }
        catch (Exception)
        {
            root = null;
            return false;
        }

        var priorityQueue = new Queue<NativeNode>();
        var normalQueue = new Queue<NativeNode>();
        var rootNode = new NativeNode
        {
            Element = root,
            Depth = 0,
            RawDepth = 0,
            ChildrenPreCached = false
        };
        root = null; // 所有权移交遍历队列
        if (HasHintAt(windowClip))
            priorityQueue.Enqueue(rootNode);
        else
            normalQueue.Enqueue(rootNode);

        int visited = 0;
        int seenHintGeneration = Volatile.Read(ref _hintGeneration);
        try
        {
            while (TryDequeueNative(priorityQueue, normalQueue, ref seenHintGeneration, out NativeNode node))
            {
                UiaElement parent = node.Element;
                try
                {
                    if (ct.IsCancellationRequested) return true;
                    if (output.Count >= MaxCandidatesPerWindow) return true;
                    if (visited >= MaxVisitedNodes) return true;
                    if (stopwatch.ElapsedMilliseconds >= budgetMs) return true;

                    int depth = node.Depth;
                    int rawDepth = node.RawDepth;
                    visited++;
                    if (depth >= MaxDepth) continue;

                    UiaElementArray? childrenArray = null;
                    try
                    {
                        int hr = parent.FindAllBuildCache(
                            TreeScopeChildren,
                            channel.Condition,
                            channel.ChildrenRequest,
                            out childrenArray);
                        if (hr != 0 || childrenArray is null)
                        {
                            childrenArray = null;
                        }
                    }
                    catch (Exception)
                    {
                        childrenArray = null;
                    }

                    if (childrenArray is null) continue;

                    try
                    {
                        int count = 0;
                        if (childrenArray.get_Length(out count) != 0) count = 0;

                        for (int i = 0; i < count; i++)
                        {
                            if (ct.IsCancellationRequested) return true;
                            if (output.Count >= MaxCandidatesPerWindow) return true;
                            if (stopwatch.ElapsedMilliseconds >= budgetMs) return true;

                            UiaElement? child = null;
                            try
                            {
                                if (childrenArray.GetElement(i, out child) != 0 || child is null) continue;
                            }
                            catch (Exception)
                            {
                                continue;
                            }

                            bool enqueued = false;
                            try
                            {
                                int controlTypeId;
                                int offscreenValue;
                                NativeRect nativeRect;
                                int h1 = child.get_CachedControlType(out controlTypeId);
                                if (h1 != 0) continue;
                                int h2 = child.get_CachedIsOffscreen(out offscreenValue);
                                if (h2 != 0) continue;
                                int h3 = child.get_CachedBoundingRectangle(out nativeRect);
                                if (h3 != 0) continue;

                                string controlTypeName = MapControlTypeName(controlTypeId);
                                bool validRect = TryToPhysicalRect(nativeRect, out PhysicalRect bounds);
                                bool intersectsWindow = validRect && !bounds.Intersect(windowClip).IsEmpty;

                                // 剪枝：有效矩形与窗口裁剪区完全不相交，不可能是窗口壳层，也不再展开。
                                if (validRect && !intersectsWindow) continue;

                                bool isOffscreen = offscreenValue != 0;
                                PhysicalRect clipped = intersectsWindow ? bounds.Intersect(windowClip) : default;
                                bool isWindowShell = intersectsWindow && AreNearCoincident(clipped, windowClip);
                                bool skippedControlType = IsSkippedControlType(controlTypeName);
                                int childDepth = depth + 1;

                                if (!isOffscreen && !skippedControlType && validRect && !isWindowShell)
                                {
                                    if (!clipped.IsEmpty && PassesSizeGate(clipped))
                                    {
                                        SnapElementKind kind = IsContainerControlType(controlTypeName)
                                            ? SnapElementKind.Container
                                            : SnapElementKind.Element;
                                        output.Add(new SnapElementCandidate(
                                            clipped,
                                            window.Handle,
                                            kind,
                                            childDepth,
                                            string.Empty,
                                            controlTypeName));
                                        if (output.Count >= MaxCandidatesPerWindow) return true;
                                    }
                                }

                                int nextDepth = isWindowShell ? depth : childDepth;
                                if (nextDepth < MaxDepth &&
                                    rawDepth + 1 < MaxTraversalDepth &&
                                    visited + priorityQueue.Count + normalQueue.Count < MaxVisitedNodes)
                                {
                                    var childNode = new NativeNode
                                    {
                                        Element = child,
                                        Depth = nextDepth,
                                        RawDepth = rawDepth + 1,
                                        ChildrenPreCached = false,
                                        Bounds = bounds,
                                        HasBounds = validRect
                                    };
                                    if (validRect && HasHintAt(bounds))
                                        priorityQueue.Enqueue(childNode);
                                    else
                                        normalQueue.Enqueue(childNode);
                                    enqueued = true;
                                }
                            }
                            catch (Exception)
                            {
                                enqueued = false;
                            }
                            finally
                            {
                                if (!enqueued) ReleaseComQuietly(child);
                            }
                        }
                    }
                    finally
                    {
                        ReleaseComQuietly(childrenArray);
                    }
                }
                finally
                {
                    ReleaseComQuietly(parent);
                }
            }
        }
        finally
        {
            DrainNativeQueue(priorityQueue);
            DrainNativeQueue(normalQueue);
            ReleaseComQuietly(root);
        }

        return true;
    }

    private static bool TryToPhysicalRect(NativeRect rect, out PhysicalRect bounds)
    {
        bounds = default;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return false;

        double left = Math.Clamp((double)rect.Left, -CoordLimit, CoordLimit);
        double top = Math.Clamp((double)rect.Top, -CoordLimit, CoordLimit);
        double right = Math.Clamp((double)rect.Right, -CoordLimit, CoordLimit);
        double bottom = Math.Clamp((double)rect.Bottom, -CoordLimit, CoordLimit);

        int il = (int)Math.Round(left, MidpointRounding.AwayFromZero);
        int it = (int)Math.Round(top, MidpointRounding.AwayFromZero);
        int ir = (int)Math.Round(right, MidpointRounding.AwayFromZero);
        int ib = (int)Math.Round(bottom, MidpointRounding.AwayFromZero);
        if (ir <= il || ib <= it) return false;

        bounds = PhysicalRect.FromEdges(il, it, ir, ib);
        return !bounds.IsEmpty;
    }

    private static string MapControlTypeName(int controlTypeId) => controlTypeId switch
    {
        50000 => "Button",
        50001 => "Calendar",
        50002 => "CheckBox",
        50003 => "ComboBox",
        50004 => "Edit",
        50005 => "Hyperlink",
        50006 => "Image",
        50007 => "ListItem",
        50008 => "List",
        50009 => "Menu",
        50010 => "MenuBar",
        50011 => "MenuItem",
        50012 => "ProgressBar",
        50013 => "RadioButton",
        50014 => "ScrollBar",
        50015 => "Slider",
        50016 => "Spinner",
        50017 => "StatusBar",
        50018 => "Tab",
        50019 => "TabItem",
        50020 => "Text",
        50021 => "ToolBar",
        50022 => "ToolTip",
        50023 => "Tree",
        50024 => "TreeItem",
        50025 => "Custom",
        50026 => "Group",
        50027 => "Thumb",
        50028 => "DataGrid",
        50029 => "DataItem",
        50030 => "Document",
        50031 => "SplitButton",
        50032 => "Window",
        50033 => "Pane",
        50034 => "Header",
        50035 => "HeaderItem",
        50036 => "Table",
        50037 => "TitleBar",
        50038 => "Separator",
        50039 => "SemanticZoom",
        50040 => "AppBar",
        _ => string.Empty
    };

    private static bool TryToPhysicalRect(System.Windows.Rect rect, out PhysicalRect physical)
    {
        physical = default;
        double left = rect.Left;
        double top = rect.Top;
        double right = rect.Right;
        double bottom = rect.Bottom;

        if (double.IsNaN(left) || double.IsNaN(top) || double.IsNaN(right) || double.IsNaN(bottom)) return false;
        if (double.IsInfinity(left) || double.IsInfinity(top) || double.IsInfinity(right) || double.IsInfinity(bottom)) return false;
        if (right <= left || bottom <= top) return false;

        left = Math.Clamp(left, -CoordLimit, CoordLimit);
        top = Math.Clamp(top, -CoordLimit, CoordLimit);
        right = Math.Clamp(right, -CoordLimit, CoordLimit);
        bottom = Math.Clamp(bottom, -CoordLimit, CoordLimit);

        int il = (int)Math.Round(left, MidpointRounding.AwayFromZero);
        int it = (int)Math.Round(top, MidpointRounding.AwayFromZero);
        int ir = (int)Math.Round(right, MidpointRounding.AwayFromZero);
        int ib = (int)Math.Round(bottom, MidpointRounding.AwayFromZero);
        if (ir <= il || ib <= it) return false;

        physical = PhysicalRect.FromEdges(il, it, ir, ib);
        return !physical.IsEmpty;
    }

    // ── 过滤 / 分类 / 去重 ──────────────────────────────────────────────────

    private static bool PassesSizeGate(PhysicalRect rect) =>
        !rect.IsEmpty &&
        rect.Width >= MinCandidateWidth &&
        rect.Height >= MinCandidateHeight &&
        rect.Area >= MinCandidateArea;

    private static string StripControlTypePrefix(string controlTypeName)
    {
        const string prefix = "ControlType.";
        return controlTypeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? controlTypeName.Substring(prefix.Length)
            : controlTypeName;
    }

    private static bool IsSkippedControlType(string controlTypeName)
    {
        if (string.IsNullOrEmpty(controlTypeName)) return false;
        string shortName = StripControlTypePrefix(controlTypeName);
        return string.Equals(shortName, "Text", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "ScrollBar", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Thumb", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Separator", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContainerControlType(string controlTypeName)
    {
        if (string.IsNullOrEmpty(controlTypeName)) return false;
        string shortName = StripControlTypePrefix(controlTypeName);
        return string.Equals(shortName, "Pane", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Group", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Custom", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "ToolBar", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "TitleBar", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "MenuBar", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Tab", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "List", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Tree", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "DataGrid", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Table", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Header", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "StatusBar", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Document", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(shortName, "Menu", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreNearCoincident(PhysicalRect a, PhysicalRect b) =>
        Math.Abs((long)a.Left - b.Left) <= EdgeTolerance &&
        Math.Abs((long)a.Top - b.Top) <= EdgeTolerance &&
        Math.Abs((long)a.Right - b.Right) <= EdgeTolerance &&
        Math.Abs((long)a.Bottom - b.Bottom) <= EdgeTolerance;

    private static IReadOnlyList<SnapElementCandidate> DeduplicateWindowCandidates(
        List<SnapElementCandidate> candidates,
        PhysicalRect windowClip)
    {
        if (candidates.Count == 0) return Array.Empty<SnapElementCandidate>();

        var ordered = new List<SnapElementCandidate>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            SnapElementCandidate candidate = candidates[i];
            if (candidate is null || candidate.PhysicalBounds.IsEmpty) continue;
            if (AreNearCoincident(candidate.PhysicalBounds, windowClip)) continue;
            ordered.Add(candidate);
        }
        if (ordered.Count == 0) return Array.Empty<SnapElementCandidate>();

        // 语义更明确者排在前面，后续近重合项被吸收。
        ordered.Sort(CompareCandidateSpecificity);

        // 空间网格桶：近重合判定阈值 EdgeTolerance（每边），cell 边长取 EdgeTolerance + 1，
        // 只需检查自身及相邻 8 个桶即可覆盖所有可能近重合的候选，O(N) 取代 O(N²)。
        const int shift = 2; // 2^2 == 4 == EdgeTolerance + 1
        var buckets = new Dictionary<long, List<SnapElementCandidate>>(Math.Max(16, ordered.Count / 2));
        var result = new List<SnapElementCandidate>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            SnapElementCandidate candidate = ordered[i];
            PhysicalRect bounds = candidate.PhysicalBounds;
            long bx = bounds.Left >> shift;
            long by = bounds.Top >> shift;

            bool merged = false;
            for (long dx = -1; dx <= 1 && !merged; dx++)
            {
                for (long dy = -1; dy <= 1 && !merged; dy++)
                {
                    if (!buckets.TryGetValue((((bx + dx) << 32)) | (uint)(by + dy), out List<SnapElementCandidate>? bucket))
                        continue;
                    for (int k = 0; k < bucket.Count; k++)
                    {
                        if (AreNearCoincident(bounds, bucket[k].PhysicalBounds))
                        {
                            merged = true;
                            break;
                        }
                    }
                }
            }
            if (merged) continue;

            result.Add(candidate);
            long ownKey = (bx << 32) | (uint)by;
            if (!buckets.TryGetValue(ownKey, out List<SnapElementCandidate>? ownBucket))
            {
                ownBucket = new List<SnapElementCandidate>(4);
                buckets[ownKey] = ownBucket;
            }
            ownBucket.Add(candidate);
        }

        if (result.Count == 0) return Array.Empty<SnapElementCandidate>();

        // 入库前预排序：查询热路径直接线性扫描，不再每帧分配列表与排序。
        result.Sort(CompareHitsByArea);
        return result;
    }

    private static int CompareCandidateSpecificity(SnapElementCandidate a, SnapElementCandidate b)
    {
        int kind = KindSpecificity(a.Kind).CompareTo(KindSpecificity(b.Kind));
        if (kind != 0) return kind;

        int name = (string.IsNullOrWhiteSpace(b.Name) ? 0 : 1)
            .CompareTo(string.IsNullOrWhiteSpace(a.Name) ? 0 : 1);
        if (name != 0) return name;

        int depth = a.Depth.CompareTo(b.Depth);
        if (depth != 0) return depth;

        int area = b.PhysicalBounds.Area.CompareTo(a.PhysicalBounds.Area);
        if (area != 0) return area;

        int byName = string.CompareOrdinal(a.Name, b.Name);
        if (byName != 0) return byName;

        return string.CompareOrdinal(a.ControlType, b.ControlType);
    }

    private static int KindSpecificity(SnapElementKind kind) => kind switch
    {
        SnapElementKind.Element => 0,
        SnapElementKind.Container => 1,
        SnapElementKind.ChildWindow => 2,
        _ => 3
    };

    private static int CompareHitsByArea(SnapElementCandidate a, SnapElementCandidate b)
    {
        long areaA = a.PhysicalBounds.Area;
        long areaB = b.PhysicalBounds.Area;
        long maxArea = Math.Max(areaA, areaB);
        bool nearEqualArea = areaA == areaB ||
                             (maxArea > 0 && Math.Abs(areaA - areaB) * 100 <= maxArea * 5);

        if (nearEqualArea)
        {
            int depth = b.Depth.CompareTo(a.Depth);
            if (depth != 0) return depth;
            int kind = KindSpecificity(a.Kind).CompareTo(KindSpecificity(b.Kind));
            if (kind != 0) return kind;
        }

        int byArea = areaA.CompareTo(areaB);
        if (byArea != 0) return byArea;

        int depthFallback = b.Depth.CompareTo(a.Depth);
        if (depthFallback != 0) return depthFallback;

        int kindFallback = KindSpecificity(a.Kind).CompareTo(KindSpecificity(b.Kind));
        if (kindFallback != 0) return kindFallback;

        int byName = string.CompareOrdinal(a.Name, b.Name);
        if (byName != 0) return byName;
        return string.CompareOrdinal(a.ControlType, b.ControlType);
    }
}
