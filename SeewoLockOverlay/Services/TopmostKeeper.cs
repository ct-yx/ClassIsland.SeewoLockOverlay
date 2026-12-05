using Avalonia.Threading;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 定时把主界面重新提回 topmost 组顶部。
/// 希沃每秒抢一次置顶，这里 50ms 一次，稳定压在上面。
/// </summary>
internal sealed class TopmostKeeper : IDisposable
{
    private readonly DispatcherTimer _timer;

    public TopmostKeeper(TimeSpan interval)
    {
        _timer = new DispatcherTimer { Interval = interval };
        // 每 tick 重新取句柄：主界面切换可见性时会重建窗口
        _timer.Tick += (_, _) => NativeMethods.RaiseToTopmost(MainWindowBridge.GetHandle());
    }

    public void Start() => _timer.Start();

    public void Stop() => _timer.Stop();

    public void Dispose() => Stop();
}
