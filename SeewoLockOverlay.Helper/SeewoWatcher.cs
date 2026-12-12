using System.Diagnostics;
using System.Management;

namespace SeewoLockOverlay.Helper;

/// <summary>
/// 保证目标进程在任何时刻都带着原生模块。
///
/// 双通道：
///   1. WMI 进程创建事件 —— 进程一起来就注入，不等下一轮；
///   2. 500ms 轮询 —— WMI 不可用或事件丢失时兜底。
///
/// 注入过就不再重复，只按 PID 记账；进程退出后账本里那条会在下一轮清掉。
/// </summary>
internal static class SeewoWatcher
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant", "SeewoService"];

    private static readonly HashSet<int> Injected = [];

    private static readonly object Sync = new();

    private static string _dllPath = string.Empty;

    private static Timer? _poll;

    public static void Start(string dllPath)
    {
        _dllPath = dllPath;

        Sweep();
        StartWmi();

        _poll ??= new Timer(_ => Sweep(), null, 500, 500);
    }

    private static void StartWmi()
    {
        try
        {
            var watcher = new ManagementEventWatcher(new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));

            watcher.EventArrived += (_, e) =>
            {
                try
                {
                    var name = e.NewEvent["ProcessName"] as string;
                    var processId = Convert.ToInt32(e.NewEvent["ProcessID"]);

                    if (IsTargetName(name))
                    {
                        Inject(processId);
                    }
                }
                catch
                {
                    // 事件结构异常，交给轮询兜底
                }
            };

            watcher.Start();
        }
        catch
        {
            // WMI 不可用就只靠轮询
        }
    }

    private static void Sweep()
    {
        // 清掉已经退出的 PID，避免 PID 复用后误判为"已注入"
        lock (Sync)
        {
            Injected.RemoveWhere(pid => !IsAlive(pid));
        }

        foreach (var name in ProcessNames)
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        Inject(process.Id);
                    }
                }
            }
            catch
            {
                // 进程刚好退出
            }
        }
    }

    private static void Inject(int processId)
    {
        lock (Sync)
        {
            if (!Injected.Add(processId))
            {
                return;
            }
        }

        if (!Injector.TryInject(processId, _dllPath))
        {
            lock (Sync)
            {
                Injected.Remove(processId);
            }
        }
    }

    private static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTargetName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return ProcessNames.Any(n => name.Equals(n + ".exe", StringComparison.OrdinalIgnoreCase));
    }
}
