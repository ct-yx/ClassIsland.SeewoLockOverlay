using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SeewoLockOverlay.Native;

/// <summary>
/// 判断希沃管家的全屏锁屏窗口是否存在。
/// 依据：SeewoServiceAssistant 为每个显示器创建一个全屏、无 owner 的顶层窗口。
/// </summary>
internal static class SeewoLockDetector
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant", "SeewoService"];

    // 委托必须常驻，否则 EnumWindows 回调期间被 GC 回收会直接崩进程
    private static readonly NativeMethods.EnumWindowsProc EnumProc = OnEnumWindow;

    private static HashSet<uint>? _targetPids;

    private static IntPtr _found;

    public static IntPtr FindLockWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        _targetPids = CollectPids();
        if (_targetPids.Count == 0)
        {
            return IntPtr.Zero;
        }

        _found = IntPtr.Zero;

        try
        {
            NativeMethods.EnumWindows(EnumProc, IntPtr.Zero);
        }
        catch
        {
            return IntPtr.Zero;
        }
        finally
        {
            _targetPids = null;
        }

        return _found;
    }

    private static bool OnEnumWindow(IntPtr hWnd, IntPtr lParam)
    {
        // 刻意不检查可见性：隐藏模式会把目标窗口藏起来，
        // 如果这里要求可见，检测就会在"藏起来 → 检测不到 → 退出 → 放出来 → 又检测到"
        // 之间每秒来回抖。窗口存在即算命中。

        // 有 owner 的是弹出层，不是锁屏主体
        if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
        {
            return true;
        }

        NativeMethods.GetWindowThreadProcessId(hWnd, out var pid);
        if (_targetPids is null || !_targetPids.Contains(pid))
        {
            return true;
        }

        if (!IsFullscreen(hWnd))
        {
            return true;
        }

        _found = hWnd;
        return false;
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
                // 进程刚好退出，忽略
            }
        }

        return pids;
    }

    /// <summary>
    /// 窗口必须精确铺满它所在的那台显示器。
    /// 容差 4px：DPI 取整和边框可能带来 1~2px 误差。
    /// </summary>
    private static bool IsFullscreen(IntPtr hWnd)
    {
        if (!NativeMethods.GetWindowRect(hWnd, out var rect))
        {
            return false;
        }

        var monitor = NativeMethods.MonitorFromWindow(hWnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };

        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        const int tolerance = 4;

        return Math.Abs(rect.Left - info.rcMonitor.Left) <= tolerance
               && Math.Abs(rect.Top - info.rcMonitor.Top) <= tolerance
               && Math.Abs(rect.Width - info.rcMonitor.Width) <= tolerance
               && Math.Abs(rect.Height - info.rcMonitor.Height) <= tolerance;
    }
}
