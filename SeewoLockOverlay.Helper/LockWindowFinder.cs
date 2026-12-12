using System.Diagnostics;

namespace SeewoLockOverlay.Helper;

/// <summary>
/// 目标窗口判定。
///
/// 判定条件（全部满足才命中）：
///   1. 所属进程是 SeewoServiceAssistant / SeewoService；
///   2. IsWindowVisible 为真，且不是最小化状态；
///   3. 没有 owner —— 有 owner 的是弹出层，不是主体；
///   4. 窗口矩形精确等于某台显示器的 rcMonitor（容差 2px，容忍 DPI 取整）；
///   5. 类名以 Chrome_WidgetWin_ 开头 —— 目标窗口都是 Electron 顶层窗口；
///   6. 宽度 ≥ 800 且高度 ≥ 600 —— 排除希沃自己的小工具条。
///
/// 不用的判据：
///   - 窗口标题：目标页面 &lt;title&gt; 是空的，拿不到任何信息；
///   - WS_EX_TOPMOST：目标窗口不一定一直是 topmost，不能作为必要条件；
///   - 进程内窗口序号：窗口会被销毁重建，序号不稳定。
///
/// 进程表缓存 300ms：窗口重建时 PID 不变，走缓存就够；
/// 进程整个重启时最多 300ms 后就能认出新 PID，不会留下空窗。
/// </summary>
internal static class LockWindowFinder
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant", "SeewoService"];

    private const string ElectronClassPrefix = "Chrome_WidgetWin_";

    private const int Tolerance = 2;

    private const int MinWidth = 800;

    private const int MinHeight = 600;

    private const int PidCacheMs = 300;

    private static readonly NativeMethods.EnumWindowsProc EnumProc = OnEnumWindow;

    private static readonly List<IntPtr> Buffer = [];

    private static readonly HashSet<uint> Pids = [];

    private static long _pidsExpireAt;

    private const int MonitorCacheMs = 5000;

    private static List<NativeMethods.RECT>? _monitors;

    private static long _monitorsExpireAt;

    /// <summary>
    /// 单窗口判定。窗口出现事件里直接用它，避免为了一个窗口枚举全系统。
    /// </summary>
    public static bool IsTarget(IntPtr hwnd)
    {
        if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return false;
        }

        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (!GetPids().Contains(pid))
        {
            return false;
        }

        var className = NativeMethods.GetClassNameOf(hwnd);
        if (!className.StartsWith(ElectronClassPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        if (rect.Width < MinWidth || rect.Height < MinHeight)
        {
            return false;
        }

        return MatchesAnyMonitor(rect);
    }

    public static List<IntPtr> FindAll()
    {
        Buffer.Clear();

        if (GetPids().Count == 0)
        {
            return [];
        }

        NativeMethods.EnumWindows(EnumProc, IntPtr.Zero);

        return [.. Buffer];
    }

    /// <summary>进程重启后立刻刷新，不等缓存过期。</summary>
    public static void InvalidateProcessCache() => _pidsExpireAt = 0;

    private static bool OnEnumWindow(IntPtr hwnd, IntPtr lParam)
    {
        if (IsTarget(hwnd))
        {
            Buffer.Add(hwnd);
        }

        return true;
    }

    private static HashSet<uint> GetPids()
    {
        var now = Environment.TickCount64;
        if (now < _pidsExpireAt)
        {
            return Pids;
        }

        Pids.Clear();

        foreach (var name in ProcessNames)
        {
            try
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        Pids.Add((uint)process.Id);
                    }
                }
            }
            catch
            {
                // 进程刚好退出，忽略
            }
        }

        _pidsExpireAt = now + PidCacheMs;
        return Pids;
    }

    private static bool MatchesAnyMonitor(NativeMethods.RECT rect)
    {
        foreach (var monitor in Monitors())
        {
            if (Math.Abs(rect.Left - monitor.Left) <= Tolerance
                && Math.Abs(rect.Top - monitor.Top) <= Tolerance
                && Math.Abs(rect.Width - monitor.Width) <= Tolerance
                && Math.Abs(rect.Height - monitor.Height) <= Tolerance)
            {
                return true;
            }
        }

        return false;
    }

    private static List<NativeMethods.RECT> Monitors()
    {
        var now = Environment.TickCount64;
        if (_monitors is not null && now < _monitorsExpireAt)
        {
            return _monitors;
        }

        _monitors = CollectMonitors();
        _monitorsExpireAt = now + MonitorCacheMs;
        return _monitors;
    }

    private static List<NativeMethods.RECT> CollectMonitors()
    {
        var monitors = new List<NativeMethods.RECT>();

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
        {
            var info = new NativeMethods.MONITORINFO
            {
                cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>()
            };

            if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
            {
                monitors.Add(info.rcMonitor);
            }

            return true;
        }, IntPtr.Zero);

        return monitors;
    }
}
