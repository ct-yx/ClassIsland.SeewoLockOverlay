using System.Diagnostics;

namespace SeewoLockOverlay.Helper;

/// <summary>
/// 找出希沃管家的全屏锁屏窗口。
/// 判据：属于希沃进程 + 可见 + 无 owner（不是弹出层）+ 尺寸接近整块显示器。
/// </summary>
internal static class LockWindowFinder
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant", "SeewoService"];

    // 委托必须常驻，否则 GC 回收后 EnumWindows 回调会崩
    private static readonly NativeMethods.EnumWindowsProc EnumProc = OnEnumWindow;

    private static readonly List<IntPtr> Buffer = [];

    public static List<IntPtr> FindAll()
    {
        Buffer.Clear();

        var pids = CollectPids();
        if (pids.Count == 0)
        {
            return [];
        }

        CurrentPids = pids;
        NativeMethods.EnumWindows(EnumProc, IntPtr.Zero);
        CurrentPids = [];

        return [.. Buffer];
    }

    private static HashSet<uint>? CurrentPids;

    private static bool OnEnumWindow(IntPtr hwnd, IntPtr lParam)
    {
        if (!NativeMethods.IsWindowVisible(hwnd))
        {
            return true;
        }

        // 有 owner 的是弹出层，不是锁屏主体
        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
        {
            return true;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (CurrentPids is null || !CurrentPids.Contains(pid))
        {
            return true;
        }

        if (!IsFullscreen(hwnd))
        {
            return true;
        }

        Buffer.Add(hwnd);
        return true;
    }

    private static HashSet<uint> CollectPids()
    {
        var pids = new HashSet<uint>();
        foreach (var name in ProcessNames)
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        pids.Add((uint)process.Id);
                    }
                }
            }
            catch
            {
                // 枚举失败就当没有
            }
        }

        return pids;
    }

    private static bool IsFullscreen(IntPtr hwnd)
    {
        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };

        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        // 留 10% 余量：任务栏、边框、DPI 取整都可能让尺寸略小于显示器
        return rect.Width >= info.rcMonitor.Width * 0.9
               && rect.Height >= info.rcMonitor.Height * 0.9;
    }
}
