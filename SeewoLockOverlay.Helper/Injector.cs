using System.Runtime.InteropServices;
using System.Text;

namespace SeewoLockOverlay.Helper;

/// <summary>
/// 远程线程注入：把原生模块 LoadLibrary 进目标进程。
/// helper 是 SYSTEM，目标进程只要不是 PPL 就能拿到句柄。
/// </summary>
internal static class Injector
{
    // 最小权限集：ALL_ACCESS 会带上一些目标进程可能拒绝的位
    private const uint ProcessNeededAccess =
        0x0002   // PROCESS_CREATE_THREAD
        | 0x0008 // PROCESS_VM_OPERATION
        | 0x0010 // PROCESS_VM_READ
        | 0x0020 // PROCESS_VM_WRITE
        | 0x0400; // PROCESS_QUERY_INFORMATION

    private const uint MemCommitReserve = 0x3000;

    private const uint PageReadWrite = 0x04;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAllocEx(
        IntPtr process, IntPtr address, IntPtr size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteProcessMemory(
        IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr written);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateRemoteThread(
        IntPtr process, IntPtr attributes, IntPtr stackSize,
        IntPtr startAddress, IntPtr parameter, uint flags, IntPtr threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, IntPtr size, uint freeType);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    public static bool TryInject(int processId, string dllPath)
    {
        if (processId <= 0 || !File.Exists(dllPath))
        {
            return false;
        }

        var process = OpenProcess(ProcessNeededAccess, false, processId);
        if (process == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            var payload = Encoding.Unicode.GetBytes(dllPath + "\0");
            var size = (IntPtr)payload.Length;

            var remote = VirtualAllocEx(process, IntPtr.Zero, size, MemCommitReserve, PageReadWrite);
            if (remote == IntPtr.Zero)
            {
                return false;
            }

            if (!WriteProcessMemory(process, remote, payload, size, out _))
            {
                return false;
            }

            var loadLibrary = GetProcAddress(GetModuleHandleW("kernel32.dll"), "LoadLibraryW");
            if (loadLibrary == IntPtr.Zero)
            {
                return false;
            }

            var thread = CreateRemoteThread(
                process, IntPtr.Zero, IntPtr.Zero, loadLibrary, remote, 0, IntPtr.Zero);

            if (thread == IntPtr.Zero)
            {
                VirtualFreeEx(process, remote, IntPtr.Zero, 0x8000);
                return false;
            }

            WaitForSingleObject(thread, 5000);
            CloseHandle(thread);

            // 路径字符串已经用完，释放掉远端分配
            VirtualFreeEx(process, remote, IntPtr.Zero, 0x8000);
            return true;
        }
        finally
        {
            CloseHandle(process);
        }
    }
}
