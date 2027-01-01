using System.Collections.Concurrent;
using System.Diagnostics;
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
                    var hits = new List<SnapElementCandidate>(elements.Count);
                    for (int i = 0; i < elements.Count; i++)
                    {
                        SnapElementCandidate candidate = elements[i];
                        if (candidate is null) continue;
                        if (!candidate.PhysicalBounds.Contains(virtualPhysX, virtualPhysY)) continue;
                        hits.Add(candidate);
                    }

                    hits.Sort(CompareHitsByArea);

                    SnapElementCandidate? previous = null;
                    for (int i = 0; i < hits.Count; i++)
                    {
                        SnapElementCandidate hit = hits[i];
                        if (previous is not null && AreNearCoincident(hit.PhysicalBounds, previous.PhysicalBounds))
                            continue;
                        results.Add(hit);
                        previous = hit;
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
        return list.Count == 0 ? Array.Empty<SnapElementCandidate>() : list;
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

    private static IReadOnlyList<SnapElementCandidate> ProbeWindowElements(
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
                try
                {
                    CollectAutomationElements(window, windowClip, stopwatch, budgetMs, ct, candidates);
                }
                catch (Exception)
                {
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

    private static void CollectAutomationElements(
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
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.ClassNameProperty);
            cache.TreeScope = TreeScope.Element | TreeScope.Children;
            cache.AutomationElementMode = AutomationElementMode.Full;
            cache.TreeFilter = Automation.ControlViewCondition;
        }
        catch (Exception)
        {
            return;
        }

        var queue = new Queue<(AutomationElement Element, int Depth, int RawDepth, bool ChildrenPreCached)>();
        queue.Enqueue((root, 0, 0, false));
        int visited = 0;
        bool cacheTraversalAvailable = true;

        while (queue.Count > 0)
        {
            if (ct.IsCancellationRequested) return;
            if (output.Count >= MaxCandidatesPerWindow) return;
            if (visited >= MaxVisitedNodes) return;
            if (stopwatch.ElapsedMilliseconds >= budgetMs) return;

            (AutomationElement parent, int depth, int rawDepth, bool parentChildrenPreCached) = queue.Dequeue();
            visited++;
            if (depth >= MaxDepth) continue;

            ChildReadResult childResult = ReadChildren(
                parent,
                parentChildrenPreCached,
                cache,
                ref cacheTraversalAvailable,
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
                        out bool isOffscreen,
                        out string name))
                {
                    continue;
                }

                bool validRect = TryToPhysicalRect(rawRect, out PhysicalRect bounds);
                bool intersectsWindow = validRect && !bounds.Intersect(windowClip).IsEmpty;

                // 只对确定 IsOffscreen 且完全在窗口外的分支剪枝；其余（含尺寸壳层、Text 等）继续展开。
                if (isOffscreen && !intersectsWindow) continue;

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
                            name,
                            controlTypeName));
                        if (output.Count >= MaxCandidatesPerWindow) return;
                    }
                }

                // 与顶层窗口近重合的全窗壳层不占语义深度（否则浏览器/Electron 的 UIA 外壳链
                // 会在 MaxDepth 内吞掉所有真实内容）；仍受原始遍历深度与访问节点硬上限约束。
                int nextDepth = isWindowShell ? depth : childDepth;
                if (nextDepth < MaxDepth &&
                    rawDepth + 1 < MaxTraversalDepth &&
                    visited + queue.Count < MaxVisitedNodes)
                    queue.Enqueue((child, nextDepth, rawDepth + 1, childResult.GrandchildrenPreCached));
            }
        }
    }

    private static ChildReadResult ReadChildren(
        AutomationElement parent,
        bool parentChildrenPreCached,
        CacheRequest cache,
        ref bool cacheTraversalAvailable,
        Stopwatch stopwatch,
        int budgetMs,
        CancellationToken ct)
    {
        var children = new List<AutomationElement>();

        if (parentChildrenPreCached)
        {
            try
            {
                AutomationElementCollection cachedChildren = parent.CachedChildren;
                if (cachedChildren is not null)
                {
                    for (int i = 0; i < cachedChildren.Count; i++)
                    {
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

        if (cacheTraversalAvailable)
        {
            try
            {
                TreeWalker walker = TreeWalker.ControlViewWalker;
                AutomationElement? child = walker.GetFirstChild(parent, cache);
                while (child is not null)
                {
                    children.Add(child);
                    if (ct.IsCancellationRequested || stopwatch.ElapsedMilliseconds >= budgetMs) break;
                    child = walker.GetNextSibling(child, cache);
                }
                return new ChildReadResult(children, true, true);
            }
            catch (Exception)
            {
                cacheTraversalAvailable = false;
                children.Clear();
            }
        }

        // 缓存遍历完全不可用时的无缓存回退。
        try
        {
            AutomationElementCollection all = parent.FindAll(TreeScope.Children, Automation.ControlViewCondition);
            for (int i = 0; i < all.Count; i++)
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
        catch (Exception)
        {
        }

        return new ChildReadResult(children, false, false);
    }

    private static bool TryReadAutomationProperties(
        AutomationElement element,
        bool fromCache,
        out System.Windows.Rect rect,
        out string controlTypeName,
        out bool isOffscreen,
        out string name)
    {
        rect = default;
        controlTypeName = string.Empty;
        isOffscreen = false;
        name = string.Empty;
        try
        {
            AutomationElement.AutomationElementInformation info = fromCache ? element.Cached : element.Current;
            rect = info.BoundingRectangle;
            ControlType? controlType = info.ControlType;
            controlTypeName = controlType?.ProgrammaticName ?? string.Empty;
            isOffscreen = info.IsOffscreen;
            name = info.Name ?? string.Empty;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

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

        var result = new List<SnapElementCandidate>(ordered.Count);
        for (int i = 0; i < ordered.Count; i++)
        {
            SnapElementCandidate candidate = ordered[i];
            bool merged = false;
            for (int j = 0; j < result.Count; j++)
            {
                if (AreNearCoincident(candidate.PhysicalBounds, result[j].PhysicalBounds))
                {
                    merged = true;
                    break;
                }
            }
            if (!merged) result.Add(candidate);
        }

        return result.Count == 0 ? Array.Empty<SnapElementCandidate>() : result;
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
