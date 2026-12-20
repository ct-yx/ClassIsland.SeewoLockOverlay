using Avalonia.Threading;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 插件进程内部的最终兜底（1.0 思路）：每 7ms 把 ClassIsland 自己的主窗口重新提回 topmost。
/// 只操作自身窗口，不依赖 helper、不依赖注入，也不受跨进程 UIPI 影响。
/// 仅在 helper / 注入 / DLL Hook 全部不可用时启用。
/// </summary>
internal sealed class MainWindowKeeper : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly Func<IntPtr> _getHandle;

    public MainWindowKeeper(Func<IntPtr> getHandle)
    {
        _getHandle = getHandle;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(7) };
        _timer.Tick += (_, _) => NativeMethods.RaiseToTopmost(_getHandle());
    }

    public void Start() => _timer.Start();

    public void Stop() => _timer.Stop();

    public void Dispose() => Stop();
}
