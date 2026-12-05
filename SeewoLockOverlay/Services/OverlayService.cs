using Avalonia.Threading;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 覆盖模式控制器：检测到希沃全屏锁屏就把主界面钉在最上层，锁屏消失后完整还原。
/// </summary>
internal sealed class OverlayService : IDisposable
{
    private readonly DispatcherTimer _detectTimer;
    private readonly TopmostKeeper _keeper;
    private readonly object _lockKey = new();

    private bool _active;
    private bool? _previousMouseFading;

    public bool IsActive => _active;

    public event EventHandler<bool>? ActiveChanged;

    public OverlayService(TimeSpan keepInterval)
    {
        _keeper = new TopmostKeeper(keepInterval);
        _detectTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _detectTimer.Tick += (_, _) => Poll();
    }

    public void Start() => _detectTimer.Start();

    public void Stop()
    {
        _detectTimer.Stop();
        Exit();
    }

    private void Poll()
    {
        var present = SeewoLockDetector.FindLockWindow() != IntPtr.Zero;
        if (present == _active)
        {
            return;
        }

        if (present)
        {
            Enter();
        }
        else
        {
            Exit();
        }
    }

    private void Enter()
    {
        _active = true;

        // 鼠标淡出默认开启，覆盖时必须关掉，否则鼠标一停主界面就淡没
        _previousMouseFading = MainWindowBridge.GetMouseFadingEnabled();
        MainWindowBridge.SetMouseFadingEnabled(false);

        // 这一步同时解决两件事：强制置顶 + 打上 ExplicitShowed，跳过 HideOnFullscreen 等隐藏规则
        MainWindowBridge.AcquireTopmostLock(_lockKey);

        _keeper.Start();
        ActiveChanged?.Invoke(this, true);
    }

    private void Exit()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        _keeper.Stop();
        MainWindowBridge.ReleaseTopmostLock(_lockKey);

        if (_previousMouseFading is { } previous)
        {
            MainWindowBridge.SetMouseFadingEnabled(previous);
        }

        _previousMouseFading = null;
        ActiveChanged?.Invoke(this, false);
    }

    public void Dispose()
    {
        Stop();
        _keeper.Dispose();
    }
}
