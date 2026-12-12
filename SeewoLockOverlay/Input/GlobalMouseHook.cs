using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using SeewoLockOverlay.Native;

namespace SeewoLockOverlay.Input;

/// <summary>
/// 低级鼠标钩子，只负责把按键事件丢进队列。
/// 回调必须立刻返回（系统有 LowLevelHooksTimeout），判定全部放到 UI 定时器里做。
///
/// 触摸屏的输入会被系统合成为鼠标消息，所以同一个钩子也能收到触屏操作。
/// </summary>
internal sealed class GlobalMouseHook : IDisposable
{
    private readonly ConcurrentQueue<MouseEvent> _events = new();

    private NativeMethods.LowLevelMouseProc? _proc;
    private IntPtr _hook;

    public readonly record struct MouseEvent(DateTime Time, int X, int Y, int Message);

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

    public bool TryDequeue(out MouseEvent e) => _events.TryDequeue(out e);

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var message = (int)wParam;

            if (message is NativeMethods.WM_LBUTTONDOWN
                or NativeMethods.WM_LBUTTONUP
                or NativeMethods.WM_RBUTTONDOWN
                or NativeMethods.WM_RBUTTONUP)
            {
                try
                {
                    var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                    _events.Enqueue(new MouseEvent(DateTime.UtcNow, data.pt.X, data.pt.Y, message));
                }
                catch
                {
                    // 结构体读取失败就丢掉这一次
                }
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
