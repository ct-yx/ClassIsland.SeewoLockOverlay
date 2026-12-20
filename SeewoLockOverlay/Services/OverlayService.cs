using Avalonia.Threading;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 覆盖模式控制器。
/// 主界面只在进入时提一次 topmost；helper 指令由单一后台线程串行同步。
/// 退出时即使有迟到的 ENABLE，也会按最新目标状态补发 DISABLE 直到 helper 确认。
/// </summary>
internal sealed class OverlayService : IDisposable
{
    private readonly DispatcherTimer _detectTimer;
    private readonly DispatcherTimer _fallbackTimer;
    private readonly object _lockKey = new();
    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _syncThread;

    private bool _active;
    private bool _hideMode;
    private long _stateVersion;
    private bool _needDisable = true;
    private bool _everEnabled;
    private bool _stop;
    private volatile bool _helperConnected;
    private volatile bool _nativeHealthy;
    private bool _fallbackActive;
    private long _activeSince;
    private bool _wasTopmostBefore;
    private bool? _previousMouseFading;
    private bool _disposed;

    public bool IsActive => _active;

    public bool LockScreenPresent { get; private set; }

    public bool HelperConnected => _helperConnected;

    public bool FallbackActive => _fallbackActive;

    public event EventHandler? StateChanged;

    public OverlayService()
    {
        _detectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _detectTimer.Tick += (_, _) => Poll();

        // 所有原生链路都不可用时的最后兜底：1.0 式插件内部主窗口置顶。
        _fallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(7) };
        _fallbackTimer.Tick += (_, _) => FallbackTick();
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        lock (_gate)
        {
            _stop = false;
            _needDisable = true;
        }

        _syncThread = new Thread(SyncLoop)
        {
            IsBackground = true,
            Name = "seewo-helper-sync"
        };
        _syncThread.Start();
        _detectTimer.Start();
    }

    public void Stop()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _detectTimer.Stop();
        StopFallback();
        Exit();

        // 给退出时的 DISABLE 留出确认时间；DLL 心跳同时兜底。
        var waitMs = _everEnabled ? 1800 : 300;
        var deadline = Environment.TickCount64 + waitMs;
        while (Environment.TickCount64 < deadline)
        {
            lock (_gate)
            {
                if (!_needDisable)
                {
                    break;
                }
            }
            Thread.Sleep(20);
        }

        lock (_gate)
        {
            _stop = true;
        }
        _wake.Set();
        _syncThread?.Join(500);
    }

    private void Poll()
    {
        var present = SeewoLockDetector.FindLockWindow() != IntPtr.Zero;
        LockScreenPresent = present;

        if (present != _active)
        {
            if (present)
            {
                Enter();
            }
            else
            {
                Exit();
            }
        }
        else if (_active)
        {
            if (!_nativeHealthy && !_fallbackActive &&
                Environment.TickCount64 - _activeSince >= 1500)
            {
                _fallbackActive = true;
                _fallbackTimer.Start();
            }
            else if (_nativeHealthy && _fallbackActive)
            {
                StopFallback();
            }

            if (!_fallbackActive)
            {
                // 原生链路正常时只在主界面真的掉了 topmost 时才补一次。
                var handle = MainWindowBridge.GetHandle();
                if (!NativeMethods.IsTopmost(handle))
                {
                    NativeMethods.RaiseToTopmost(handle);
                }
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Enter()
    {
        _active = true;
        _activeSince = Environment.TickCount64;
        _nativeHealthy = false;
        StopFallback();

        var handle = MainWindowBridge.GetHandle();
        _wasTopmostBefore = NativeMethods.IsTopmost(handle);

        // 鼠标淡出默认开启，覆盖时必须关掉，否则鼠标一停主界面就淡没
        _previousMouseFading = MainWindowBridge.GetMouseFadingEnabled();
        MainWindowBridge.SetMouseFadingEnabled(false);

        // 打上 ExplicitShowed，跳过 HideOnFullscreen 等隐藏规则
        MainWindowBridge.AcquireTopmostLock(_lockKey);
        NativeMethods.RaiseToTopmost(handle);

        lock (_gate)
        {
            _active = true;
            _hideMode = Plugin.Settings.HideLockScreen;
            _needDisable = true;
            _everEnabled = true;
            _stateVersion++;
        }
        _wake.Set();

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Exit()
    {
        StopFallback();
        _nativeHealthy = false;
        if (!_active)
        {
            return;
        }

        _active = false;
        lock (_gate)
        {
            _active = false;
            _stateVersion++;
        }
        _wake.Set();

        try
        {
            MainWindowBridge.ReleaseTopmostLock(_lockKey);

            if (!_wasTopmostBefore)
            {
                NativeMethods.DropTopmost(MainWindowBridge.GetHandle());
            }
        }
        finally
        {
            if (_previousMouseFading is { } previous)
            {
                MainWindowBridge.SetMouseFadingEnabled(previous);
            }
            _previousMouseFading = null;
            _wasTopmostBefore = false;
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 设置页切换显示策略时调用。正在覆盖时立即通过串行队列下发新模式。
    /// </summary>
    public void UpdateMode(bool hideLockScreen)
    {
        bool active;
        lock (_gate)
        {
            _hideMode = hideLockScreen;
            active = _active;
            if (active)
            {
                _stateVersion++;
            }
        }

        if (active)
        {
            _wake.Set();
        }
    }

    private void FallbackTick()
    {
        if (!_active || _nativeHealthy)
        {
            StopFallback();
            return;
        }

        NativeMethods.RaiseToTopmost(MainWindowBridge.GetHandle());
    }

    private void StopFallback()
    {
        _fallbackTimer.Stop();
        _fallbackActive = false;
    }

    private static bool QueryNativeHealthy()
    {
        if (!HelperClient.TryGetStatus(out var status))
        {
            return false;
        }

        if (!status.Contains("enabled=1", StringComparison.Ordinal) ||
            !(status.Contains("hookOk=1", StringComparison.Ordinal) ||
              status.Contains("fallback=1", StringComparison.Ordinal)))
        {
            return false;
        }

        // dllStatus 可能残留自已经退出的目标进程；必须确认 watcher 仍有存活注入目标。
        const string marker = "injected=";
        var index = status.IndexOf(marker, StringComparison.Ordinal);
        if (index < 0)
        {
            return false;
        }
        var start = index + marker.Length;
        var end = status.IndexOf(' ', start);
        return end > start || (end < 0 && start < status.Length);
    }

    private void SyncLoop()
    {
        var retryDelay = 400;

        while (true)
        {
            bool active;
            bool hide;
            long version;
            bool needDisable;
            bool stop;

            lock (_gate)
            {
                active = _active;
                hide = _hideMode;
                version = _stateVersion;
                needDisable = _needDisable;
                stop = _stop;
            }

            if (stop)
            {
                break;
            }

            if (!active && !needDisable)
            {
                _wake.WaitOne();
                continue;
            }

            var command = active
                ? (hide ? "ENABLE Hide" : "ENABLE Untopmost")
                : "DISABLE";

            var sent = HelperClient.TrySend(command, out var reply, 500);
            var ok = sent && ((active && reply == "OK ENABLED") || (!active && reply == "OK DISABLED"));

            bool stateChanged;
            lock (_gate)
            {
                stateChanged = _stateVersion != version;
                if (ok)
                {
                    _helperConnected = true;
                    retryDelay = 400;
                    if (!active && !stateChanged)
                    {
                        _needDisable = false;
                    }
                }
                else
                {
                    _helperConnected = false;
                    _nativeHealthy = false;
                }
            }

            if (ok && !stateChanged)
            {
                if (active)
                {
                    // helper 被守护进程重启后需要重新下发；ENABLE 本身幂等。
                    // 原生链路尚未就绪时缩短轮询间隔，让内部兜底尽快退出。
                    _nativeHealthy = QueryNativeHealthy();
                    _wake.WaitOne(_nativeHealthy ? 2000 : 500);
                }
                else
                {
                    _nativeHealthy = false;
                    _wake.WaitOne();
                }
                continue;
            }

            if (ok && stateChanged)
            {
                retryDelay = 400;
                continue;
            }

            if (stateChanged)
            {
                retryDelay = 400;
                continue;
            }

            var wait = retryDelay;
            retryDelay = Math.Min(retryDelay * 2, 5000);
            _wake.WaitOne(wait);
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
