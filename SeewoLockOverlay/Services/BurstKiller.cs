using Avalonia.Threading;
using SeewoLockOverlay.Input;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 隐藏手势：2 秒内连续点击主界面 5 次，让 SYSTEM helper 终结希沃锁屏进程。
/// 这只是应急开关，正常路径是 helper 压制锁屏窗口，用不到它。
/// 补杀逻辑在 helper 里，插件关掉也能继续跑完。
/// </summary>
internal sealed class BurstKiller : IDisposable
{
    private const int RequiredClicks = 5;
    private const int SuppressSeconds = 30;

    private static readonly TimeSpan ClickWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);

    private readonly GlobalMouseHook _hook = new();
    private readonly DispatcherTimer _pump;
    private readonly Queue<DateTime> _hits = new();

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
        while (_hook.TryDequeue(out var click))
        {
            if (!IsInsideMainWindow(click.X, click.Y))
            {
                _hits.Clear();
                continue;
            }

            var now = DateTime.UtcNow;
            _hits.Enqueue(now);

            while (_hits.Count > 0 && now - _hits.Peek() > ClickWindow)
            {
                _hits.Dequeue();
            }

            if (_hits.Count < RequiredClicks || now - _lastTriggeredAt < Cooldown)
            {
                continue;
            }

            _hits.Clear();
            _lastTriggeredAt = now;
            HelperClient.Kill(SuppressSeconds);
            Triggered?.Invoke(this, EventArgs.Empty);
        }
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
