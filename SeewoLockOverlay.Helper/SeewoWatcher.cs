using System.Diagnostics;

namespace SeewoLockOverlay.Helper;

/// <summary>
/// 保证目标进程在任何时刻都带着原生模块。
///
/// 只用轮询，不依赖 WMI：目标进程启动到真正创建窗口之间有几秒，
/// 300ms 的轮询间隔足够在窗口出现前完成注入，而开销只有一次
/// GetProcessesByName（几百微秒），比 WMI 的 COM 开销低得多，
/// 也让整个 helper 能走 NativeAOT。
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

        _poll ??= new Timer(_ => Sweep(), null, 300, 300);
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
}
