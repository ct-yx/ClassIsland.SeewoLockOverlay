using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Input;

/// <summary>
/// 低级鼠标钩子，只负责把左键按下坐标丢进队列。
/// 回调必须立刻返回（系统有 LowLevelHooksTimeout），所以判定全部放到 UI 定时器里做。
/// </summary>
internal sealed class GlobalMouseHook : IDisposable
{
    private readonly ConcurrentQueue<ClickPoint> _clicks = new();

    private NativeMethods.LowLevelMouseProc? _proc;
    private IntPtr _hook;

    public readonly record struct ClickPoint(DateTime Time, int X, int Y);

    public bool IsInstalled => _hook != IntPtr.Zero;

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _hook != IntPtr.Zero)
        {
            return;
        }

        _proc = HookCallback;
        _hook = NativeMethods.SetWindowsHookEx(
            NativeMethods.WH_MOUSE_LL,
            _proc,
            NativeMethods.GetModuleHandle(null),
            0);
    }

    public bool TryDequeue(out ClickPoint point) => _clicks.TryDequeue(out point);

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && wParam == (IntPtr)NativeMethods.WM_LBUTTONDOWN)
        {
            try
            {
                var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                _clicks.Enqueue(new ClickPoint(DateTime.UtcNow, data.pt.X, data.pt.Y));
            }
            catch
            {
                // 结构体读取失败就丢掉这一次
            }
        }

        return NativeMethods.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _proc = null;
    }
}
