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
/// </summary>
internal static class LockWindowFinder
{
    private static readonly string[] ProcessNames = ["SeewoServiceAssistant", "SeewoService"];

    private const string ElectronClassPrefix = "Chrome_WidgetWin_";

    private const int Tolerance = 2;

    private const int MinWidth = 800;

    private const int MinHeight = 600;

    // 委托必须常驻，否则 GC 回收后 EnumWindows 回调会崩进程
    private static readonly NativeMethods.EnumWindowsProc EnumProc = OnEnumWindow;

    private static readonly List<IntPtr> Buffer = [];

    private static HashSet<uint>? _pids;

    private static List<NativeMethods.RECT>? _monitors;

    public static List<IntPtr> FindAll()
    {
        Buffer.Clear();

        _pids = CollectPids();
        if (_pids.Count == 0)
        {
            return [];
        }

        _monitors = CollectMonitors();

        try
        {
            NativeMethods.EnumWindows(EnumProc, IntPtr.Zero);
        }
        finally
        {
            _pids = null;
            _monitors = null;
        }

        return [.. Buffer];
    }

    private static bool OnEnumWindow(IntPtr hwnd, IntPtr lParam)
    {
        if (_pids is null || _monitors is null)
        {
            return true;
        }

        // 2. 可见且未最小化
        if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd))
        {
            return true;
        }

        // 3. 有 owner 的是弹出层
        if (NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
        {
            return true;
        }

        // 1. 属于目标进程
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (!_pids.Contains(pid))
        {
            return true;
        }

        // 5. Electron 顶层窗口类名
        var className = NativeMethods.GetClassNameOf(hwnd);
        if (!className.StartsWith(ElectronClassPrefix, StringComparison.Ordinal))
        {
            return true;
        }

        // 6. 排除小工具条
        if (!NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return true;
        }

        if (rect.Width < MinWidth || rect.Height < MinHeight)
        {
            return true;
        }

        // 4. 必须精确铺满某一台显示器
        if (!MatchesAnyMonitor(rect, _monitors))
        {
            return true;
        }

        Buffer.Add(hwnd);
        return true;
    }

    private static bool MatchesAnyMonitor(NativeMethods.RECT rect, List<NativeMethods.RECT> monitors)
    {
        foreach (var monitor in monitors)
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
}
