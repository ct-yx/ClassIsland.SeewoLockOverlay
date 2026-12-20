using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 插件进程内部的最终兜底：仅在 helper / 注入 / DLL Hook 全部不可用时启用。
/// 高精度定时器每 7ms 枚举希沃全屏锁屏窗口并直接压制：
///   - Untopmost：清除 WS_EX_TOPMOST；
///   - Hide：清除置顶并隐藏窗口，退出兜底或切回 Untopmost 时恢复。
/// 不依赖 helper、不依赖注入。
/// </summary>
internal sealed class DirectSuppressor : IDisposable
{
    private const int IntervalMs = 7;
    private const int PidRefreshMs = 500;

    private readonly object _gate = new();
    private readonly HashSet<IntPtr> _hidden = new();
    private Thread? _thread;
    private volatile bool _running;
    private volatile bool _hide;

    public void Start(bool hide)
    {
        lock (_gate)
        {
            _hide = hide;
            if (_running)
            {
                return;
            }

            _running = true;
            _thread = new Thread(Loop)
            {
                IsBackground = true,
                Name = "seewo-direct-fallback"
            };
            _thread.Start();
        }
    }

    public void SetMode(bool hide)
    {
        _hide = hide;
    }

    public void Stop()
    {
        Thread? thread;
        lock (_gate)
        {
            if (!_running && _thread is null)
            {
                return;
            }
            _running = false;
            thread = _thread;
            _thread = null;
        }

        thread?.Join(1000);
        RestoreHidden();
    }

    private void Loop()
    {
        var timer = NativeMethods.CreateWaitableTimerExW(
            IntPtr.Zero,
            IntPtr.Zero,
            NativeMethods.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            NativeMethods.TIMER_ALL_ACCESS);
        if (timer != IntPtr.Zero)
        {
            long due = -IntervalMs * 10000L;
            if (!NativeMethods.SetWaitableTimer(timer, ref due, IntervalMs, IntPtr.Zero, IntPtr.Zero, false))
            {
                NativeMethods.CloseHandle(timer);
                timer = IntPtr.Zero;
            }
        }

        var pids = new HashSet<uint>();
        var lastPidRefresh = long.MinValue / 2;
        var wasHide = false;
        try
        {
            while (_running)
            {
                var now = Environment.TickCount64;
                if (now - lastPidRefresh >= PidRefreshMs)
                {
                    pids = SeewoLockDetector.CollectTargetPids();
                    lastPidRefresh = now;
                }

                var hide = _hide;
                if (hide != wasHide)
                {
                    wasHide = hide;
                    if (!hide)
                    {
                        RestoreHidden();
                    }
                }

                var windows = SeewoLockDetector.GetFullscreenTargetWindows(pids);
                if (hide)
                {
                    HideWindows(windows);
                }
                else
                {
                    ClearTopmost(windows);
                }

                if (timer != IntPtr.Zero)
                {
                    NativeMethods.WaitForSingleObject(timer, uint.MaxValue);
                }
                else
                {
                    Thread.Sleep(IntervalMs);
                }
            }
        }
        finally
        {
            if (timer != IntPtr.Zero)
            {
                NativeMethods.CloseHandle(timer);
            }
            RestoreHidden();
        }
    }

    private void HideWindows(List<IntPtr> windows)
    {
        foreach (var hwnd in windows)
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                continue;
            }

            NativeMethods.DropTopmost(hwnd);
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
            lock (_hidden)
            {
                _hidden.Add(hwnd);
            }
        }
    }

    private static void ClearTopmost(List<IntPtr> windows)
    {
        foreach (var hwnd in windows)
        {
            if (NativeMethods.IsTopmost(hwnd))
            {
                NativeMethods.DropTopmost(hwnd);
            }
        }
    }

    private void RestoreHidden()
    {
        lock (_hidden)
        {
            if (_hidden.Count == 0)
            {
                return;
            }

            foreach (var hwnd in _hidden)
            {
                if (NativeMethods.IsWindow(hwnd))
                {
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
                }
            }
            _hidden.Clear();
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
