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
/// 进程识别不做定时刷新，改成按 PID 惰性查询：
/// 某个 PID 第一次出现时查一次进程名并记住，之后都是字典命中。
/// 新进程的第一个窗口事件就能被认出来，不存在等待窗口；
/// 每个 PID 只付一次查询成本，非目标进程也不会反复查。
/// PID 复用由 FindAll 周期重建缓存来校正。
/// </summary>
internal static class LockWindowFinder
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant", "SeewoService"];

    private const string ElectronClassPrefix = "Chrome_WidgetWin_";

    private const int Tolerance = 2;

    private const int MinWidth = 800;

    private const int MinHeight = 600;

    private static readonly NativeMethods.EnumWindowsProc EnumProc = OnEnumWindow;

    private static readonly List<IntPtr> Buffer = [];

    /// <summary>PID → 是否属于目标进程。首次见到某个 PID 时查一次。</summary>
    private static readonly Dictionary<uint, bool> PidCache = [];

    private static readonly object PidLock = new();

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
        if (!IsTargetPid(pid))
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

        // 用真实进程表重建一次缓存，顺带校正可能被复用的 PID
        var live = CollectPids();

        lock (PidLock)
        {
            PidCache.Clear();
            foreach (var pid in live)
            {
                PidCache[pid] = true;
            }
        }

        if (live.Count == 0)
        {
            return [];
        }

        NativeMethods.EnumWindows(EnumProc, IntPtr.Zero);

        return [.. Buffer];
    }

    /// <summary>
    /// PID 是否属于目标进程。首次遇到某个 PID 才查一次进程名，之后走字典。
    /// </summary>
    private static bool IsTargetPid(uint pid)
    {
        if (pid == 0)
        {
            return false;
        }

        lock (PidLock)
        {
            if (PidCache.TryGetValue(pid, out var known))
            {
                return known;
            }
        }

        var isTarget = LookupProcessName(pid);

        lock (PidLock)
        {
            PidCache[pid] = isTarget;
        }

        return isTarget;
    }

    private static bool LookupProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return ProcessNames.Contains(process.ProcessName, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // 进程刚好退出
            return false;
        }
    }

    private static bool OnEnumWindow(IntPtr hwnd, IntPtr lParam)
    {
        if (IsTarget(hwnd))
        {
            Buffer.Add(hwnd);
        }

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
                // 进程刚好退出，忽略
            }
        }

        return pids;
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
