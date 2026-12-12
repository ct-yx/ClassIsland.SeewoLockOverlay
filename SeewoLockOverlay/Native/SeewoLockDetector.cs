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
        if (!NativeMethods.IsWindowVisible(hWnd))
        {
            return true;
        }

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

        // 留 10% 余量：任务栏、边框、DPI 取整都可能让尺寸略小于显示器
        return rect.Width >= info.rcMonitor.Width * 0.9
               && rect.Height >= info.rcMonitor.Height * 0.9;
    }
}
