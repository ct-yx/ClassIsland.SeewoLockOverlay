using System.IO.MemoryMappedFiles;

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
    /// <summary>强制重扫周期。枚举进程比较贵，只在兜底时做。</summary>
    private const int RescanIntervalMs = 5000;

    /// <summary>
    /// 幂等重试周期。
    /// 隐藏模式下窗口已不可见，这一步没有视觉效果；
    /// 清置顶模式下窗口仍然可见，必须足够快，才能把每秒重刷的窗口期压到感知阈值以下。
    /// </summary>
    private const int PumpIntervalMs = 7;

    private readonly object _sync = new();
    private readonly HashSet<IntPtr> _tracked = [];
    private readonly HashSet<IntPtr> _hidden = [];
    private readonly ManualResetEventSlim _loopReady = new(false);

    /// <summary>
    /// 控制位。注入模块通过共享内存读它，目标进程被重新拉起时
    /// 不需要重新下发，新进程一注入就沿用当前状态。
    /// </summary>
    private const string ControlMapName = @"Local\ClassIslandSeewoControl";

    private const int FlagHide = 0x01;

    private const int FlagDisarm = 0x02;

    private const int FlagNoTopmost = 0x04;

    private MemoryMappedFile? _controlMap;

    private MemoryMappedViewAccessor? _controlView;

    private NativeMethods.WinEventDelegate? _callback;
    private IntPtr _hook;
    private uint _loopThreadId;
    private IntPtr _pumpTimer;
    private Thread? _pumpThread;
    private Timer? _fallbackPump;
    private volatile bool _pumpRunning;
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

            case "MODE":
                // 运行中切换策略，不用重连
                if (parts.Length > 1 && Enum.TryParse<SuppressMode>(parts[1], true, out var next))
                {
                    lock (_sync)
                    {
                        _mode = next;
                        ApplyHideSwitch();
                    }

                    return "OK MODE";
                }

                return "ERR MODE";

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
            ApplyHideSwitch();
            RefreshTracked();
            Suppress();
        }

        _pumpTicks = 0;
        StartPump();
    }

    /// <summary>
    /// 启动压制循环。
    ///
    /// 普通 Timer 在 Windows 上的实际分辨率约 15.6ms，设 7ms 也只会跑到 15~31ms。
    /// 这里用 CREATE_WAITABLE_TIMER_HIGH_RESOLUTION 拿到真正的毫秒级节拍，
    /// 且只影响这一个定时器，不需要 timeBeginPeriod 那种全局副作用。
    /// 老系统上创建失败就退回普通 Timer。
    /// </summary>
    private void StartPump()
    {
        if (_pumpRunning || _fallbackPump is not null)
        {
            return;
        }

        _pumpTimer = NativeMethods.CreateWaitableTimerExW(
            IntPtr.Zero,
            null,
            NativeMethods.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            NativeMethods.TIMER_ALL_ACCESS);

        if (_pumpTimer == IntPtr.Zero)
        {
            _fallbackPump = new Timer(OnPump, null, PumpIntervalMs, PumpIntervalMs);
            return;
        }

        _pumpRunning = true;
        _pumpThread = new Thread(PumpLoop)
        {
            IsBackground = true,
            Name = "overlay-pump"
        };
        _pumpThread.Start();
    }

    private void PumpLoop()
    {
        // 负值表示相对时间，单位 100ns
        var due = -(long)PumpIntervalMs * 10_000;

        if (!NativeMethods.SetWaitableTimer(
                _pumpTimer, ref due, PumpIntervalMs, IntPtr.Zero, IntPtr.Zero, false))
        {
            _pumpRunning = false;
            return;
        }

        while (_pumpRunning)
        {
            // 超时只是让我们有机会复查 _pumpRunning，不是错误
            if (NativeMethods.WaitForSingleObject(_pumpTimer, 500) != 0)
            {
                continue;
            }

            OnPump(null);
        }
    }

    private void StopPump()
    {
        _pumpRunning = false;

        _fallbackPump?.Change(Timeout.Infinite, Timeout.Infinite);

        if (_pumpTimer != IntPtr.Zero)
        {
            NativeMethods.CancelWaitableTimer(_pumpTimer);
        }
    }

    /// <summary>
    /// 把策略同步给注入模块。
    ///
    /// 显示课表：只禁止置顶，界面照常可见。
    /// 隐藏界面：禁止置顶 + 隐藏窗口 + 解除输入拦截，三件事一起做。
    /// </summary>
    private void ApplyHideSwitch()
    {
        if (_controlView is null)
        {
            _controlMap = MemoryMappedFile.CreateOrOpen(ControlMapName, sizeof(int));
            _controlView = _controlMap.CreateViewAccessor(0, sizeof(int));
        }

        var flags = _mode == SuppressMode.Hide
            ? FlagHide | FlagDisarm | FlagNoTopmost
            : FlagNoTopmost;

        _controlView.Write(0, flags);
    }

    private void Disable()
    {
        lock (_sync)
        {
            _enabled = false;

            // 交还控制权：注入模块读到全 0 就不再干预
            _controlView?.Write(0, 0);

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

        StopPump();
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
            if (_needRescan)
            {
                _needRescan = false;
                RefreshTracked(force: true);
            }
            else if (++_pumpTicks >= RescanIntervalMs / PumpIntervalMs)
            {
                _pumpTicks = 0;
                RefreshTracked(force: true);
            }

            Suppress();
        }
    }

    /// <summary>
    /// EVENT_OBJECT_REORDER 是系统里最吵的事件之一，任何窗口移动都会触发。
    /// 这里做 10ms 节流：目标窗口每秒才重刷一次，10ms 的响应延迟远低于感知阈值，
    /// 但能把回调频率从每秒数百次压到 100 次以内。
    /// </summary>
    private const int EventThrottleMs = 10;

    private long _lastEventTick;

    private bool _needRescan;

    private void OnWinEvent(
        IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // idObject == 0 才是窗口本身，其余是光标、菜单等子对象
        if (!_enabled || idObject != 0)
        {
            return;
        }

        // 窗口显示事件不节流：目标窗口被销毁重建后，这里是唯一能立刻接管的时机，
        // 漏一次就是一段可见的空窗。
        if (eventType == NativeMethods.EVENT_OBJECT_SHOW && hwnd != IntPtr.Zero)
        {
            lock (_sync)
            {
                if (_tracked.Contains(hwnd))
                {
                    Suppress();
                    return;
                }

                if (LockWindowFinder.IsTarget(hwnd))
                {
                    _tracked.Add(hwnd);
                    Suppress();
                }
                else
                {
                    // 尺寸还没设好、或者根本不是目标，交给下一轮兜底扫描复核
                    _needRescan = true;
                }
            }

            return;
        }

        var now = Environment.TickCount64;
        if (now - _lastEventTick < EventThrottleMs)
        {
            return;
        }

        _lastEventTick = now;

        lock (_sync)
        {
            if (hwnd != IntPtr.Zero && !_tracked.Contains(hwnd))
            {
                return;
            }

            Suppress();
        }
    }

    /// <summary>
    /// 重新确定要处理哪些窗口。
    ///
    /// 开销控制：FindAll 要枚举进程和全部顶层窗口，是这里最贵的一步。
    /// 只要手上还有有效句柄就不重扫，靠 RescanIdleTicks 做低频兜底，
    /// 避免锁屏整段时间里每秒都去枚举进程。
    /// </summary>
    private void RefreshTracked(bool force = false)
    {
        _tracked.RemoveWhere(hwnd => !NativeMethods.IsWindow(hwnd));

        if (!force && _tracked.Count > 0)
        {
            return;
        }

        foreach (var hwnd in LockWindowFinder.FindAll())
        {
            _tracked.Add(hwnd);
        }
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
        var style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();

        var visible = (style & NativeMethods.WS_VISIBLE) != 0;
        var topmost = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;

        // 已经藏干净了就只补一次置顶检查，避免 50Hz 反复做无谓的系统调用
        if (!visible && !topmost)
        {
            _hidden.Add(hwnd);
            return;
        }

        if (visible)
        {
            // 通道 1：标准隐藏
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);

            // 通道 2：直接清 WS_VISIBLE，不经过 ShowWindow
            NativeMethods.SetWindowLongPtr(
                hwnd, NativeMethods.GWL_STYLE, new IntPtr(style & ~NativeMethods.WS_VISIBLE));

            // 通道 3：SetWindowPos 的隐藏标志，和 ShowWindow 走不同分支
            NativeMethods.SetWindowPos(
                hwnd, IntPtr.Zero, 0, 0, 0, 0,
                NativeMethods.SWP_HIDEWINDOW | NativeMethods.SWP_NOMOVE
                | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
        }

        if (topmost)
        {
            DropTopmost(hwnd);
        }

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
