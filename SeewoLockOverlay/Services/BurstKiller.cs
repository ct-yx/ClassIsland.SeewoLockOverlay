using System.Diagnostics;
using Avalonia.Threading;
using SeewoLockOverlay.Input;

namespace SeewoLockOverlay.Services;

/// <summary>
/// 隐藏手势：在 2 秒内连续点击主界面 5 次，直接终结希沃管家的锁屏进程。
/// 键盘钩子挂在 SeewoServiceAssistant 进程内，进程一死钩子自然失效。
/// 服务会把进程拉回来，所以带一个看门狗持续补杀。
/// </summary>
internal sealed class BurstKiller : IDisposable
{
    private const int RequiredClicks = 5;
    private static readonly TimeSpan ClickWindow = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan WatchdogDuration = TimeSpan.FromSeconds(30);

    private static readonly string[] TargetProcesses = ["SeewoServiceAssistant"];

    private readonly GlobalMouseHook _hook = new();
    private readonly DispatcherTimer _pump;
    private readonly Queue<DateTime> _hits = new();
    private readonly Action<int> _onTriggered;

    private DateTime _lastTriggeredAt = DateTime.MinValue;
    private DispatcherTimer? _watchdog;
    private DateTime _watchdogUntil;

    public BurstKiller(Action<int> onTriggered)
    {
        _onTriggered = onTriggered;
        _pump = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _pump.Tick += (_, _) => Pump();
    }

    public void Start()
    {
        _hook.Start();
        _pump.Start();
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
            _onTriggered(KillOnce());
            StartWatchdog();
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

    private static int KillOnce()
    {
        var killed = 0;
        foreach (var name in TargetProcesses)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    process.Kill();
                    killed++;
                }
                catch
                {
                    // 权限不足或已退出，忽略
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        return killed;
    }

    private void StartWatchdog()
    {
        _watchdogUntil = DateTime.UtcNow + WatchdogDuration;

        if (_watchdog != null)
        {
            return;
        }

        _watchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _watchdog.Tick += (_, _) =>
        {
            KillOnce();
            if (DateTime.UtcNow < _watchdogUntil)
            {
                return;
            }

            _watchdog?.Stop();
            _watchdog = null;
        };
        _watchdog.Start();
    }

    public void Dispose()
    {
        _pump.Stop();
        _watchdog?.Stop();
        _hook.Dispose();
    }
}
