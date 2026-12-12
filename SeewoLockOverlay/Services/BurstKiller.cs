using Avalonia.Threading;
using SeewoLockOverlay.Input;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 隐藏手势，两种触发方式：
///   1. 2 秒内连续点击主界面 5 次；
///   2. 在主界面上按住 2 秒不放。
///
/// 触发后让 SYSTEM helper 终结希沃锁屏进程，补杀逻辑在 helper 里，
/// 插件关掉也能继续跑完。正常路径是注入层压制，用不到它。
///
/// 触屏注意：手指按住约 500ms 后系统会把这次按压转成右键，
/// 因此"按住"的判定必须跨 LBUTTONDOWN → LBUTTONUP → RBUTTONDOWN → RBUTTONUP
/// 整条链计时，不能只等 LBUTTONUP。
/// </summary>
internal sealed class BurstKiller : IDisposable
{
    private const int RequiredClicks = 5;
    private const int SuppressSeconds = 30;

    /// <summary>按住多久算长按。</summary>
    private const int LongPressMs = 2000;

    /// <summary>按住期间允许的累计位移，超过就当拖拽。</summary>
    private const int MoveTolerance = 12;

    /// <summary>短于这个时长的抬起，明确是点击而不是触屏长按转换。</summary>
    private const int ShortTapMs = 300;

    private static readonly TimeSpan ClickWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);

    private readonly GlobalMouseHook _hook = new();
    private readonly DispatcherTimer _pump;
    private readonly Queue<DateTime> _hits = new();

    private DateTime _lastTriggeredAt = DateTime.MinValue;
    private DateTime? _pressStart;
    private int _pressX;
    private int _pressY;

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
            switch (e.Message)
            {
                case NativeMethods.WM_LBUTTONDOWN:
                    _pressStart = e.Time;
                    _pressX = e.X;
                    _pressY = e.Y;
                    RecordClick(e);
                    break;

                case NativeMethods.WM_LBUTTONUP:
                    HandleRelease(e);
                    break;

                case NativeMethods.WM_RBUTTONUP:
                    // 触屏长按的终点
                    HandleRelease(e);
                    break;

                // WM_RBUTTONDOWN 只是触屏转换的确认信号，保持计时即可
            }
        }
    }

    private void HandleRelease(GlobalMouseHook.MouseEvent e)
    {
        if (_pressStart is not { } start)
        {
            return;
        }

        var held = e.Time - start;

        // 明显短促的抬起：这是一次普通点击，清掉计时
        if (held < TimeSpan.FromMilliseconds(ShortTapMs))
        {
            _pressStart = null;
            return;
        }

        if (held < TimeSpan.FromMilliseconds(LongPressMs))
        {
            // 中等时长：可能是触屏长按被转成右键的中途，保留计时等 RBUTTONUP
            return;
        }

        _pressStart = null;

        var moved = Math.Abs(e.X - _pressX) + Math.Abs(e.Y - _pressY);
        if (moved > MoveTolerance || !IsInsideMainWindow(e.X, e.Y))
        {
            return;
        }

        Fire();
    }

    private void RecordClick(GlobalMouseHook.MouseEvent e)
    {
        if (!IsInsideMainWindow(e.X, e.Y))
        {
            _hits.Clear();
            return;
        }

        var now = e.Time;
        _hits.Enqueue(now);

        while (_hits.Count > 0 && now - _hits.Peek() > ClickWindow)
        {
            _hits.Dequeue();
        }

        if (_hits.Count < RequiredClicks)
        {
            return;
        }

        _hits.Clear();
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
        HelperClient.Kill(SuppressSeconds);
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
