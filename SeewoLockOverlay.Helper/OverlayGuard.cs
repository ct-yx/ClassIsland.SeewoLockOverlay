namespace SeewoLockOverlay.Helper;

internal enum SuppressMode
{
    /// <summary>把锁屏窗口踢出 topmost 组：锁屏还在，只是压不住主界面。</summary>
    Untopmost = 0,

    /// <summary>直接把锁屏窗口隐藏：最彻底，但锁屏背景也看不到了。</summary>
    Hide = 1
}

/// <summary>
/// 压制逻辑本体。
/// 关键点：不轮询、不抢置顶，只订阅 z 序事件，在锁屏窗口试图置顶的瞬间把它按下去。
/// 这样 ClassIsland 主界面全程不需要动，闪烁从根上消失。
/// </summary>
internal sealed class OverlayGuard
{
    private const int ScanIntervalMs = 1000;

    private readonly object _sync = new();
    private readonly HashSet<IntPtr> _tracked = [];
    private readonly HashSet<IntPtr> _untopmosted = [];
    private readonly HashSet<IntPtr> _hidden = [];
    private readonly ManualResetEventSlim _loopReady = new(false);

    private NativeMethods.WinEventDelegate? _callback;
    private IntPtr _hook;
    private uint _loopThreadId;
    private Timer? _scanTimer;
    private volatile bool _enabled;
    private SuppressMode _mode = SuppressMode.Untopmost;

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

        _scanTimer ??= new Timer(_ =>
        {
            lock (_sync)
            {
                if (!_enabled)
                {
                    return;
                }

                RefreshTracked();
                Suppress();
            }
        }, null, ScanIntervalMs, ScanIntervalMs);
    }

    private void Disable()
    {
        lock (_sync)
        {
            _enabled = false;

            foreach (var hwnd in _untopmosted)
            {
                if (NativeMethods.IsWindow(hwnd))
                {
                    NativeMethods.SetWindowPos(
                        hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }
            }

            foreach (var hwnd in _hidden)
            {
                if (NativeMethods.IsWindow(hwnd))
                {
                    NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWNOACTIVATE);
                }
            }

            _untopmosted.Clear();
            _hidden.Clear();
            _tracked.Clear();
        }

        _scanTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }

    private void OnWinEvent(
        IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        // idObject == 0 才是窗口本身，其余是光标/菜单等子对象
        if (!_enabled || idObject != 0)
        {
            return;
        }

        lock (_sync)
        {
            // 只处理我们盯着的窗口，避免全局 z 序变化带来的开销
            if (hwnd != IntPtr.Zero && !_tracked.Contains(hwnd))
            {
                return;
            }

            Suppress();
        }
    }

    private void RefreshTracked()
    {
        var current = LockWindowFinder.FindAll();

        foreach (var hwnd in current)
        {
            _tracked.Add(hwnd);
        }

        // 清掉已经销毁的句柄，避免集合无限增长
        _tracked.RemoveWhere(hwnd => !NativeMethods.IsWindow(hwnd));
        _untopmosted.RemoveWhere(hwnd => !NativeMethods.IsWindow(hwnd));
        _hidden.RemoveWhere(hwnd => !NativeMethods.IsWindow(hwnd));
    }

    private void Suppress()
    {
        // 集合由定时器和 Enable 维护，这里只做廉价遍历：
        // z 序事件每秒能来几十次，绝不能在这里枚举进程。
        foreach (var hwnd in _tracked)
        {
            if (!NativeMethods.IsWindow(hwnd))
            {
                continue;
            }

            switch (_mode)
            {
                case SuppressMode.Hide:
                    if (NativeMethods.IsWindowVisible(hwnd))
                    {
                        NativeMethods.ShowWindow(hwnd, NativeMethods.SW_HIDE);
                        _hidden.Add(hwnd);
                    }

                    break;

                case SuppressMode.Untopmost:
                default:
                    if (!NativeMethods.IsTopmost(hwnd))
                    {
                        continue;
                    }

                    NativeMethods.SetWindowPos(
                        hwnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                        NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                    _untopmosted.Add(hwnd);
                    break;
            }
        }
    }

    private string Status()
    {
        lock (_sync)
        {
            return $"STATUS enabled={(_enabled ? 1 : 0)} mode={_mode} tracked={_tracked.Count} " +
                   $"untopmosted={_untopmosted.Count} hidden={_hidden.Count}";
        }
    }
}
