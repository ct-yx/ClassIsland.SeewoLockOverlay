using System.Diagnostics;

namespace SeewoLockOverlay.Helper;

/// <summary>
/// 应急手段：以 SYSTEM 身份终结希沃管家的锁屏进程。
/// 服务会把它拉回来，所以在给定时间窗内持续补杀，窗口结束就停手。
/// 正常路径用不到它 —— 压制生效时锁屏根本抢不上来。
/// </summary>
internal static class SeewoKiller
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant", "SeewoService"];

    private const int IntervalMs = 500;

    private static readonly object Sync = new();

    private static Timer? _watchdog;

    private static DateTime _until = DateTime.MinValue;

    public static int KillOnce()
    {
        var killed = 0;

        foreach (var name in ProcessNames)
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        try
                        {
                            process.Kill();
                            killed++;
                        }
                        catch
                        {
                            // 进程刚好退出，或者受保护
                        }
                    }
                }
            }
            catch
            {
                // 枚举失败就跳过
            }
        }

        return killed;
    }

    /// <summary>
    /// 在 <paramref name="seconds"/> 秒内持续压制：每 500ms 杀一次，结束即停。
    /// </summary>
    public static int Suppress(int seconds)
    {
        var killed = KillOnce();

        lock (Sync)
        {
            _until = DateTime.UtcNow.AddSeconds(Math.Clamp(seconds, 1, 300));

            _watchdog ??= new Timer(_ =>
            {
                lock (Sync)
                {
                    if (DateTime.UtcNow < _until)
                    {
                        KillOnce();
                        return;
                    }

                    _watchdog?.Change(Timeout.Infinite, Timeout.Infinite);
                }
            }, null, IntervalMs, IntervalMs);

            _watchdog.Change(IntervalMs, IntervalMs);
        }

        return killed;
    }
}
