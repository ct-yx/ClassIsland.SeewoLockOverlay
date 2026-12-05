using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SeewoLockOverlay.Native;

/// <summary>
/// 通过窗口枚举判断希沃管家的全屏锁屏窗口是否存在。
/// 依据：SeewoServiceAssistant 为每个显示器创建一个全屏 screenLock_N 窗口。
/// </summary>
internal static class SeewoLockDetector
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant"];

    private static readonly Dictionary<uint, bool> ProcessNameCache = [];

    private static DateTime _cacheExpireAt = DateTime.MinValue;

    /// <summary>
    /// 返回找到的锁屏窗口句柄，没有则返回 <see cref="IntPtr.Zero"/>。
    /// </summary>
    public static IntPtr FindLockWindow()
    {
        if (!OperatingSystem.IsWindows())
        {
            return IntPtr.Zero;
        }

        RefreshProcessCache();

        var found = IntPtr.Zero;
        try
        {
            NativeMethods.EnumWindows((hWnd, _) =>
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
                if (pid == 0 || !ProcessNameCache.TryGetValue(pid, out var isSeewo) || !isSeewo)
                {
                    return true;
                }

                if (!IsFullscreen(hWnd))
                {
                    return true;
                }

                found = hWnd;
                return false;
            }, IntPtr.Zero);
        }
        catch
        {
            return IntPtr.Zero;
        }

        return found;
    }

    private static bool IsFullscreen(IntPtr hWnd)
    {
        if (!NativeMethods.GetWindowRect(hWnd, out var rect))
        {
            return false;
        }

        var monitor = NativeMethods.MonitorFromWindow(hWnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            return false;
        }

        // 留 10% 余量：任务栏、边框、DPI 取整都可能让尺寸略小于显示器
        return rect.Width >= info.rcMonitor.Width * 0.9
               && rect.Height >= info.rcMonitor.Height * 0.9;
    }

    /// <summary>
    /// 进程名查询比较贵，缓存 2 秒。检测周期是 1 秒，够用。
    /// </summary>
    private static void RefreshProcessCache()
    {
        if (DateTime.UtcNow < _cacheExpireAt)
        {
            return;
        }

        ProcessNameCache.Clear();
        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        ProcessNameCache[(uint)process.Id] =
                            ProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase);
                    }
                    catch
                    {
                        // 系统进程取不到名字，忽略
                    }
                }
            }
        }
        catch
        {
            // 枚举失败就退化为「本周期内不认为是希沃」
        }

        _cacheExpireAt = DateTime.UtcNow.AddSeconds(2);
    }
}
