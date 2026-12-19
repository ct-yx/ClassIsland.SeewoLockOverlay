#include "Injector.h"

namespace
{
    constexpr DWORD kProcessNeededAccess =
        PROCESS_CREATE_THREAD |
        PROCESS_VM_OPERATION |
        PROCESS_VM_READ |
        PROCESS_VM_WRITE |
        PROCESS_QUERY_INFORMATION;

    constexpr DWORD kMemCommitReserve = MEM_COMMIT | MEM_RESERVE;
    constexpr DWORD kPageReadWrite = PAGE_READWRITE;

    std::wstring ErrorText(const wchar_t* stage, DWORD code)
    {
        wchar_t buffer[256];
        swprintf(buffer, std::size(buffer), L"%ls failed (GetLastError=%lu)", stage,
                 static_cast<unsigned long>(code));
        return buffer;
    }

    std::wstring BaseName(const std::wstring& path)
    {
        const size_t slash = path.find_last_of(L"\\/");
        return slash == std::wstring::npos ? path : path.substr(slash + 1);
    }

    bool FindRemoteModuleBase(DWORD pid, const wchar_t* moduleName, DWORD& baseAddress)
    {
        baseAddress = 0;
        HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, pid);
        if (snapshot == INVALID_HANDLE_VALUE)
        {
            return false;
        }

        MODULEENTRY32W entry = {};
        entry.dwSize = sizeof(entry);
        bool found = false;
        if (Module32FirstW(snapshot, &entry))
        {
            do
            {
                if (_wcsicmp(entry.szModule, moduleName) == 0)
                {
                    baseAddress = static_cast<DWORD>(reinterpret_cast<ULONG_PTR>(entry.modBaseAddr));
                    found = true;
                    break;
                }
            } while (Module32NextW(snapshot, &entry));
        }

        CloseHandle(snapshot);
        return found;
    }

    bool IsX86Target(DWORD pid)
    {
        HANDLE process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid);
        if (process == nullptr)
        {
            return false;
        }

        bool result = false;
        using IsWow64Process2Fn = BOOL(WINAPI*)(HANDLE, USHORT*, USHORT*);
        auto isWow64Process2 = reinterpret_cast<IsWow64Process2Fn>(
            GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "IsWow64Process2"));
        if (isWow64Process2 != nullptr)
        {
            USHORT processMachine = 0;
            USHORT nativeMachine = 0;
            if (isWow64Process2(process, &processMachine, &nativeMachine))
            {
                result = processMachine == IMAGE_FILE_MACHINE_I386 ||
                         (processMachine == IMAGE_FILE_MACHINE_UNKNOWN &&
                          nativeMachine == IMAGE_FILE_MACHINE_I386);
            }
        }
        else
        {
            BOOL wow64 = FALSE;
            if (IsWow64Process(process, &wow64))
            {
                result = wow64 != FALSE;
            }
        }

        CloseHandle(process);
        return result;
    }
}

bool InjectDll(DWORD pid, const std::wstring& dllPath, std::wstring& error)
{
    if (pid == 0 || GetFileAttributesW(dllPath.c_str()) == INVALID_FILE_ATTRIBUTES)
    {
        error = L"invalid pid or missing injector dll";
        return false;
    }

    HANDLE process = OpenProcess(kProcessNeededAccess, FALSE, pid);
    if (process == nullptr)
    {
        error = ErrorText(L"OpenProcess", GetLastError());
        return false;
    }

    if (!IsX86Target(pid))
    {
        CloseHandle(process);
        error = L"target is not x86";
        return false;
    }

    DWORD remoteKernel32 = 0;
    if (!FindRemoteModuleBase(pid, L"kernel32.dll", remoteKernel32))
    {
        const DWORD code = GetLastError();
        CloseHandle(process);
        error = ErrorText(L"find remote kernel32", code);
        return false;
    }

    const auto localKernel32 = reinterpret_cast<BYTE*>(GetModuleHandleW(L"kernel32.dll"));
    const auto localLoadLibrary = reinterpret_cast<BYTE*>(
        GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW"));
    if (localKernel32 == nullptr || localLoadLibrary == nullptr)
    {
        CloseHandle(process);
        error = L"resolve local LoadLibraryW failed";
        return false;
    }

    // x86 helper 与 x86 目标加载的是同一份 32 位 kernel32，只是 ASLR 基址可能不同。
    const auto remoteLoadLibrary = reinterpret_cast<LPTHREAD_START_ROUTINE>(
        localLoadLibrary + (reinterpret_cast<BYTE*>(remoteKernel32) - localKernel32));

    const size_t pathBytes = (dllPath.size() + 1) * sizeof(wchar_t);
    void* remoteMemory = VirtualAllocEx(process, nullptr, pathBytes, kMemCommitReserve, kPageReadWrite);
    if (remoteMemory == nullptr)
    {
        const DWORD code = GetLastError();
        CloseHandle(process);
        error = ErrorText(L"VirtualAllocEx", code);
        return false;
    }

    SIZE_T written = 0;
    if (!WriteProcessMemory(process, remoteMemory, dllPath.c_str(), pathBytes, &written))
    {
        const DWORD code = GetLastError();
        VirtualFreeEx(process, remoteMemory, 0, MEM_RELEASE);
        CloseHandle(process);
        error = ErrorText(L"WriteProcessMemory", code);
        return false;
    }

    HANDLE thread = CreateRemoteThread(process, nullptr, 0, remoteLoadLibrary, remoteMemory, 0, nullptr);
    if (thread == nullptr)
    {
        const DWORD code = GetLastError();
        VirtualFreeEx(process, remoteMemory, 0, MEM_RELEASE);
        CloseHandle(process);
        error = ErrorText(L"CreateRemoteThread", code);
        return false;
    }

    const DWORD wait = WaitForSingleObject(thread, 5000);
    if (wait != WAIT_OBJECT_0)
    {
        // 线程尚未结束时不释放远端路径缓冲区，避免目标进程访问已释放内存。
        CloseHandle(thread);
        CloseHandle(process);
        error = wait == WAIT_TIMEOUT ? L"remote thread timeout" : ErrorText(L"WaitForSingleObject", GetLastError());
        return false;
    }

    DWORD exitCode = 0;
    const bool gotExitCode = GetExitCodeThread(thread, &exitCode) != FALSE;
    CloseHandle(thread);
    VirtualFreeEx(process, remoteMemory, 0, MEM_RELEASE);

    if (!gotExitCode || exitCode == 0)
    {
        CloseHandle(process);
        error = gotExitCode ? L"LoadLibraryW returned null (remote thread exit code 0)"
                            : ErrorText(L"GetExitCodeThread", GetLastError());
        return false;
    }

    // 远程线程返回非零句柄后，再核对目标模块快照，避免假成功。
    const std::wstring moduleName = BaseName(dllPath);
    DWORD loadedBase = 0;
    if (!FindRemoteModuleBase(pid, moduleName.c_str(), loadedBase) || loadedBase == 0)
    {
        CloseHandle(process);
        error = L"remote thread returned non-zero but module is absent";
        return false;
    }

    CloseHandle(process);
    return true;
}
