namespace SeewoLockOverlay.Helper;

internal enum SuppressMode
{
    /// <summary>隐藏窗口。实测唯一有效的路径。</summary>
    Hide = 0,

    /// <summary>只清掉置顶标志。对方每秒重新置顶并子类化窗口过程，仅作对照。</summary>
    Untopmost = 1
}

/// <summary>
/// 压制逻辑本体。
///
/// 设计要点：
///   1. 幂等：同一组操作反复执行不产生副作用，隐藏后再调用不会有视觉变化，
///      所以可以高频重试而不会闪。
///   2. 多路径：隐藏走三条互不依赖的通道，任何一条被拦截，另外两条仍然生效；
///      置顶走两条通道。
///   3. 事件 + 定时双驱动：WinEventHook 负责即时响应，50ms 定时负责兜底重试。
/// </summary>
internal sealed class OverlayGuard
{
    /// <summary>重新枚举目标窗口的周期。枚举进程比较贵，不能跟压制同频。</summary>
    private const int RescanIntervalMs = 1000;

    /// <summary>
    /// 幂等重试周期。
    /// 隐藏模式下窗口已不可见，这一步没有视觉效果；
    /// 清置顶模式下窗口仍然可见，必须足够快，才能把每秒重刷的窗口期压到感知阈值以下。
    /// </summary>
    private const int PumpIntervalMs = 20;

    private readonly object _sync = new();
    private readonly HashSet<IntPtr> _tracked = [];
    private readonly HashSet<IntPtr> _hidden = [];
    private readonly ManualResetEventSlim _loopReady = new(false);

    private NativeMethods.WinEventDelegate? _callback;
    private IntPtr _hook;
    private uint _loopThreadId;
    private Timer? _pump;
    private int _pumpTicks;
    private volatile bool _enabled;
    private SuppressMode _mode = SuppressMode.Hide;

    public void RunMessageLoop()
    {
        _loopThreadId = NativeMethods.GetCurrentThreadId();
        _callback = OnWinEvent;
        _hook = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_SHOW,
            NativeMethods.EVENT_OBJECT_REORDER,
            IntPtr.Zero,
            _callback,
            0,
            0,
            NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);

        _loopReady.Set();

        while (NativeMethods.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            NativeMethods.TranslateMessage(ref msg);
            NativeMethods.DispatchMessage(ref msg);
        }
    }

    public string HandleCommand(string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return "ERR EMPTY";
        }

        switch (parts[0].ToUpperInvariant())
        {
            case "PING":
                return "PONG";

            case "ENABLE":
                if (parts.Length > 1 && Enum.TryParse<SuppressMode>(parts[1], true, out var mode))
                {
                    _mode = mode;
                }

                Enable();
                return "OK ENABLED";

            case "DISABLE":
                Disable();
                return "OK DISABLED";

            case "STATUS":
                return Status();

            case "KILL":
            {
                var seconds = parts.Length > 1 && int.TryParse(parts[1], out var s) ? s : 30;
                var killed = SeewoKiller.Suppress(seconds);
                return $"OK KILLED {killed}";
            }

            case "EXIT":
                Disable();
                NativeMethods.PostThreadMessage(_loopThreadId, NativeMethods.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                return "OK BYE";

            default:
                return "ERR UNKNOWN";
        }
    }

    private void Enable()
    {
        _loopReady.Wait(2000);

        lock (_sync)
        {
            _enabled = true;
            RefreshTracked();
            Suppress();
        }

        _pumpTicks = 0;
        _pump ??= new Timer(OnPump, null, PumpIntervalMs, PumpIntervalMs);
        _pump.Change(PumpIntervalMs, PumpIntervalMs);
    }

    private void Disable()
    {
        lock (_sync)
        {
            _enabled = false;

            // 只还原可见性。置顶标志对方每秒会自己加回去，不需要我们插手。
            foreach (var hwnd in _hidden)
            {
                if (!NativeMethods.IsWindow(hwnd))
                {
                    continue;
                }

                var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
                NativeMethods.SetWindowLongPtr(
                    hwnd, NativeMethods.GWL_STYLE, new IntPtr(style | NativeMethods.WS_VISIBLE));
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
            }

            _hidden.Clear();
            _tracked.Clear();
        }

        _pump?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void OnPump(object? state)
    {
        lock (_sync)
        {
            if (!_enabled)
            {
                return;
            }

            // 每 RescanIntervalMs / PumpIntervalMs 次重扫一遍目标窗口
            if (++_pumpTicks >= RescanIntervalMs / PumpIntervalMs)
            {
                _pumpTicks = 0;
                RefreshTracked();
            }

            Suppress();
        }
    }

    private void OnWinEvent(
        IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // idObject == 0 才是窗口本身，其余是光标、菜单等子对象
        if (!_enabled || idObject != 0)
        {
            return;
        }

        lock (_sync)
        {
            if (hwnd != IntPtr.Zero && !_tracked.Contains(hwnd))
            {
                return;
            }

            Suppress();
        }
    }

    private void RefreshTracked()
    {
        // 可见的窗口一定在候选里
        foreach (var hwnd in LockWindowFinder.FindAll())
        {
            _tracked.Add(hwnd);
        }

        // 已经被我们隐藏的窗口不会再被 FindAll 命中（它要求可见），
        // 只要句柄还有效就继续留着，否则压制会在下一轮断掉。
        _tracked.RemoveWhere(hwnd => !NativeMethods.IsWindow(hwnd));
    }

    private void Suppress()
    {
        foreach (var hwnd in _tracked)
        {
            if (!NativeMethods.IsWindow(hwnd))
            {
                continue;
            }

            if (_mode == SuppressMode.Untopmost)
            {
                ClearTopmostFlag(hwnd);
                continue;
            }

            HideWindow(hwnd);
        }
    }

    /// <summary>
    /// 隐藏窗口的三条独立通道。任何一条被拦，另外两条仍然把窗口藏住。
    /// </summary>
    private void HideWindow(IntPtr hwnd)
    {
        // 通道 1：标准隐藏
        if (NativeMethods.IsWindowVisible(hwnd))
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
        }

        // 通道 2：直接清 WS_VISIBLE，不经过 ShowWindow
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
        if ((style & NativeMethods.WS_VISIBLE) != 0)
        {
            NativeMethods.SetWindowLongPtr(
                hwnd, NativeMethods.GWL_STYLE, new IntPtr(style & ~NativeMethods.WS_VISIBLE));
        }

        // 通道 3：SetWindowPos 的隐藏标志，和 ShowWindow 走不同分支
        NativeMethods.SetWindowPos(
            hwnd, IntPtr.Zero, 0, 0, 0, 0,
            NativeMethods.SWP_HIDEWINDOW | NativeMethods.SWP_NOMOVE
            | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);

        DropTopmost(hwnd);

        _hidden.Add(hwnd);
    }

    /// <summary>
    /// 只清 WS_EX_TOPMOST，不调用任何 z 序接口。
    ///
    /// 这是刻意绕开目标窗口的 WM_WINDOWPOSCHANGING：
    /// 它的窗口过程会把这个消息里的 hwndInsertAfter 改回 HWND_TOPMOST，
    /// 所以 SetWindowPos(HWND_NOTOPMOST) 是白做的；
    /// 而 SetWindowLongPtr 直接改窗口对象的扩展样式，不经过窗口过程。
    ///
    /// 清掉之后窗口变成普通窗口，不再参与 topmost 组，
    /// 主界面只要自己是 topmost 就能稳定盖住它，而它本身仍然可见。
    /// </summary>
    private static void ClearTopmostFlag(IntPtr hwnd)
    {
        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        if ((exStyle & NativeMethods.WS_EX_TOPMOST) == 0)
        {
            return;
        }

        NativeMethods.SetWindowLongPtr(
            hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle & ~NativeMethods.WS_EX_TOPMOST));
    }

    /// <summary>
    /// 隐藏模式下顺带清一次置顶，避免隐藏失败的瞬间窗口还压在最上面。
    /// </summary>
    private static void DropTopmost(IntPtr hwnd)
    {
        ClearTopmostFlag(hwnd);

        NativeMethods.SetWindowPos(
            hwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private string Status()
    {
        lock (_sync)
        {
            return $"STATUS enabled={(_enabled ? 1 : 0)} mode={_mode} tracked={_tracked.Count} " +
                   $"hidden={_hidden.Count}";
        }
    }
}
