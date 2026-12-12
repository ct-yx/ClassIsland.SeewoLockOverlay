using Avalonia.Threading;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 覆盖模式控制器。
/// 主界面只在进入时提一次 topmost；锁屏窗口交给 SYSTEM helper 按事件压制。
/// 插件侧不再有任何高频 SetWindowPos，闪烁源就此消失。
/// </summary>
internal sealed class OverlayService : IDisposable
{
    private readonly DispatcherTimer _detectTimer;
    private readonly object _lockKey = new();

    private bool _active;
    private bool _wasTopmostBefore;
    private bool? _previousMouseFading;

    public bool IsActive => _active;

    public bool LockScreenPresent { get; private set; }

    public bool HelperConnected { get; private set; }

    public event EventHandler? StateChanged;

    public OverlayService()
    {
        _detectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _detectTimer.Tick += (_, _) => Poll();
    }

    public void Start()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        _detectTimer.Start();
    }

    public void Stop()
    {
        _detectTimer.Stop();
        Exit();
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
            // 1Hz 兜底：只在主界面真的掉了 topmost 时才补一次，幂等调用不产生重排
            var handle = MainWindowBridge.GetHandle();
            if (!NativeMethods.IsTopmost(handle))
            {
                NativeMethods.RaiseToTopmost(handle);
            }

            // helper 可能是刚被 schtasks 拉起来的，还没就绪就下一轮再试
            if (!HelperConnected)
            {
                HelperConnected = HelperClient.Enable(Plugin.Settings.HideLockScreen);
            }
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Enter()
    {
        _active = true;

        var handle = MainWindowBridge.GetHandle();
        _wasTopmostBefore = NativeMethods.IsTopmost(handle);

        // 鼠标淡出默认开启，覆盖时必须关掉，否则鼠标一停主界面就淡没
        _previousMouseFading = MainWindowBridge.GetMouseFadingEnabled();
        MainWindowBridge.SetMouseFadingEnabled(false);

        // 打上 ExplicitShowed，跳过 HideOnFullscreen 等隐藏规则
        MainWindowBridge.AcquireTopmostLock(_lockKey);
        NativeMethods.RaiseToTopmost(handle);

        HelperConnected = HelperClient.Enable(Plugin.Settings.HideLockScreen);

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Exit()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        HelperClient.Disable();

        MainWindowBridge.ReleaseTopmostLock(_lockKey);

        if (!_wasTopmostBefore)
        {
            NativeMethods.DropTopmost(MainWindowBridge.GetHandle());
        }

        if (_previousMouseFading is { } previous)
        {
            MainWindowBridge.SetMouseFadingEnabled(previous);
        }

        _previousMouseFading = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        Stop();
    }
}
