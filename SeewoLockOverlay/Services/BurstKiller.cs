using Avalonia.Threading;
using SeewoLockOverlay.Input;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 隐藏手势，两种触发方式（都在主界面范围内）：
///   1. 2 秒内连续左键点击 5 次；
///   2. 2 秒内右键点击 2 次。
///
/// 第二种是给触摸屏准备的：手指按住约 500ms 后系统会把这次按压转成右键，
/// 所以触屏上"右键两次"就是"长按两次"，比跨 LBUTTONUP → RBUTTONDOWN 计时可靠得多。
///
/// 触发后让 SYSTEM helper 终结希沃锁屏进程，补杀逻辑在 helper 里，
/// 插件关掉也能继续跑完。正常路径是注入层压制，用不到它。
/// </summary>
internal sealed class BurstKiller : IDisposable
{
    private const int RequiredLeftClicks = 5;
    private const int RequiredRightClicks = 2;
    private const int SuppressSeconds = 30;

    private static readonly TimeSpan ClickWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);

    private readonly GlobalMouseHook _hook = new();
    private readonly DispatcherTimer _pump;
    private readonly Queue<DateTime> _leftHits = new();
    private readonly Queue<DateTime> _rightHits = new();

    private DateTime _lastTriggeredAt = DateTime.MinValue;

    public event EventHandler? Triggered;

    public BurstKiller()
    {
        _pump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _pump.Tick += (_, _) => Pump();
    }

    public void Start()
    {
        _hook.Start();
        _pump.Start();
    }

    public void Stop()
    {
        _pump.Stop();
        _hook.Dispose();
    }

    private void Pump()
    {
        while (_hook.TryDequeue(out var e))
        {
            // 只认按下的那一下，抬起事件不参与计数
            if (e.Message is not (NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN))
            {
                continue;
            }

            Record(e);
        }
    }

    private void Record(GlobalMouseHook.MouseEvent e)
    {
        if (!IsInsideMainWindow(e.X, e.Y))
        {
            _leftHits.Clear();
            _rightHits.Clear();
            return;
        }

        var isRight = e.Message == NativeMethods.WM_RBUTTONDOWN;
        var hits = isRight ? _rightHits : _leftHits;
        var required = isRight ? RequiredRightClicks : RequiredLeftClicks;

        hits.Enqueue(e.Time);

        while (hits.Count > 0 && e.Time - hits.Peek() > ClickWindow)
        {
            hits.Dequeue();
        }

        if (hits.Count < required)
        {
            return;
        }

        _leftHits.Clear();
        _rightHits.Clear();
        Fire();
    }

    private void Fire()
    {
        var now = DateTime.UtcNow;
        if (now - _lastTriggeredAt < Cooldown)
        {
            return;
        }

        _lastTriggeredAt = now;

        // 管道调用放到后台，别卡住 UI 线程
        _ = Task.Run(() => HelperClient.Kill(SuppressSeconds));
        Triggered?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsInsideMainWindow(int x, int y)
    {
        var rect = MainWindowBridge.GetContentScreenRect();

        // 拿不到内容矩形时退化为整块主界面窗口（它就是全屏的）
        if (rect is not { } r)
        {
            return true;
        }

        return x >= r.X && x <= r.Right && y >= r.Y && y <= r.Bottom;
    }

    public void Dispose() => Stop();
}
