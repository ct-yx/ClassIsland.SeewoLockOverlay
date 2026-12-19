#include "Common.h"
#include "OverlayGuard.h"
#include "SeewoKiller.h"
#include "SeewoWatcher.h"

#include <shellapi.h>
#include <sddl.h>

#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "shell32.lib")

namespace
{
    bool EnablePrivilege(const wchar_t* name)
    {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token))
        {
            return false;
        }

        LUID luid = {};
        if (!LookupPrivilegeValueW(nullptr, name, &luid))
        {
            CloseHandle(token);
            return false;
        }

        TOKEN_PRIVILEGES privileges = {};
        privileges.PrivilegeCount = 1;
        privileges.Privileges[0].Luid = luid;
        privileges.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
        const BOOL adjusted = AdjustTokenPrivileges(token, FALSE, &privileges, sizeof(privileges), nullptr, nullptr);
        const DWORD error = GetLastError();
        CloseHandle(token);
        return adjusted != FALSE && error == ERROR_SUCCESS;
    }

    DWORD CurrentSessionId()
    {
        DWORD sessionId = 0xFFFFFFFF;
        ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
        return sessionId;
    }

    DWORD ActiveConsoleSessionId()
    {
        using Fn = DWORD(WINAPI*)();
        auto fn = reinterpret_cast<Fn>(
            GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "WTSGetActiveConsoleSessionId"));
        return fn != nullptr ? fn() : 0xFFFFFFFF;
    }

    bool SpawnWorkerInSession(DWORD sessionId, HANDLE& processHandle)
    {
        processHandle = nullptr;
        EnablePrivilege(L"SeAssignPrimaryTokenPrivilege");
        EnablePrivilege(L"SeIncreaseQuotaPrivilege");
        EnablePrivilege(L"SeTcbPrivilege");

        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(),
                              TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY |
                              TOKEN_ADJUST_SESSIONID | TOKEN_ADJUST_PRIVILEGES,
                              &token))
        {
            Log("supervisor OpenProcessToken failed error=%lu", static_cast<unsigned long>(GetLastError()));
            return false;
        }

        HANDLE duplicated = nullptr;
        if (!DuplicateTokenEx(token, MAXIMUM_ALLOWED, nullptr, SecurityImpersonation, TokenPrimary, &duplicated))
        {
            Log("supervisor DuplicateTokenEx failed error=%lu", static_cast<unsigned long>(GetLastError()));
            CloseHandle(token);
            return false;
        }
        CloseHandle(token);

        if (!SetTokenInformation(duplicated, TokenSessionId, &sessionId, sizeof(sessionId)))
        {
            Log("supervisor SetTokenInformation failed error=%lu", static_cast<unsigned long>(GetLastError()));
            CloseHandle(duplicated);
            return false;
        }

        const std::wstring exePath = GetExePath();
        const std::wstring directory = GetExeDirectory();
        std::wstring commandLine = L"\"" + exePath + L"\" --worker " + std::to_wstring(sessionId);
        std::vector<wchar_t> commandBuffer(commandLine.begin(), commandLine.end());
        commandBuffer.push_back(L'\0');

        STARTUPINFOW startup = {};
        startup.cb = sizeof(startup);
        // 令牌切到用户会话后还必须显式挂到交互桌面，否则窗口 API 看不到桌面窗口。
        startup.lpDesktop = const_cast<LPWSTR>(L"winsta0\\default");
        PROCESS_INFORMATION info = {};

        BOOL created = CreateProcessAsUserW(
            duplicated, exePath.c_str(), commandBuffer.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW, nullptr, directory.c_str(), &startup, &info);
        DWORD error = created ? ERROR_SUCCESS : GetLastError();
        if (!created)
        {
            commandBuffer.assign(commandLine.begin(), commandLine.end());
            commandBuffer.push_back(L'\0');
            startup = {};
            startup.cb = sizeof(startup);
            startup.lpDesktop = const_cast<LPWSTR>(L"winsta0\\default");
            info = {};
            created = CreateProcessWithTokenW(
                duplicated, 0, exePath.c_str(), commandBuffer.data(), CREATE_NO_WINDOW,
                nullptr, directory.c_str(), &startup, &info);
            if (created)
            {
                error = ERROR_SUCCESS;
            }
        }

        CloseHandle(duplicated);
        if (!created)
        {
            Log("supervisor CreateProcessAsUser failed session=%lu error=%lu",
                static_cast<unsigned long>(sessionId), static_cast<unsigned long>(error));
            return false;
        }

        CloseHandle(info.hThread);
        processHandle = info.hProcess;
        return true;
    }

    void TerminateOrphanWorkers()
    {
        const DWORD self = GetCurrentProcessId();
        HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == INVALID_HANDLE_VALUE)
        {
            return;
        }

        PROCESSENTRY32W entry = {};
        entry.dwSize = sizeof(entry);
        if (Process32FirstW(snapshot, &entry))
        {
            do
            {
                if (entry.th32ProcessID == self ||
                    _wcsicmp(entry.szExeFile, L"SeewoLockOverlay.Helper.exe") != 0)
                {
                    continue;
                }

                HANDLE process = OpenProcess(PROCESS_TERMINATE | SYNCHRONIZE, FALSE, entry.th32ProcessID);
                if (process == nullptr)
                {
                    continue;
                }

                if (TerminateProcess(process, 0))
                {
                    WaitForSingleObject(process, 1000);
                    Log("supervisor terminated orphan pid=%lu",
                        static_cast<unsigned long>(entry.th32ProcessID));
                }
                CloseHandle(process);
            } while (Process32NextW(snapshot, &entry));
        }
        CloseHandle(snapshot);
    }

    int RunSupervisor()
    {
        HANDLE supervisorMutex = CreateMutexW(nullptr, TRUE, L"Global\\ClassIslandSeewoOverlaySupervisor");
        if (supervisorMutex == nullptr)
        {
            Log("supervisor mutex failed error=%lu", static_cast<unsigned long>(GetLastError()));
            return 1;
        }
        if (GetLastError() == ERROR_ALREADY_EXISTS)
        {
            CloseHandle(supervisorMutex);
            return 0;
        }

        EnablePrivilege(L"SeDebugPrivilege");
        TerminateOrphanWorkers();
        Log("supervisor started session=%lu", static_cast<unsigned long>(CurrentSessionId()));

        HANDLE child = nullptr;
        DWORD childSession = 0;

        while (true)
        {
            const DWORD activeSession = ActiveConsoleSessionId();
            if (activeSession == 0xFFFFFFFF || activeSession == 0)
            {
                Sleep(1000);
                continue;
            }

            if (child != nullptr)
            {
                const DWORD wait = WaitForSingleObject(child, 1000);
                if (wait == WAIT_TIMEOUT)
                {
                    if (activeSession == childSession)
                    {
                        continue;
                    }

                    Log("supervisor switching worker session %lu -> %lu",
                        static_cast<unsigned long>(childSession), static_cast<unsigned long>(activeSession));
                    TerminateProcess(child, 0);
                    WaitForSingleObject(child, 2000);
                }
                else
                {
                    DWORD exitCode = 0;
                    GetExitCodeProcess(child, &exitCode);
                    Log("supervisor worker exited pid=%lu code=%lu",
                        static_cast<unsigned long>(GetProcessId(child)), static_cast<unsigned long>(exitCode));
                    CloseHandle(child);
                    child = nullptr;
                    if (exitCode == 42)
                    {
                        Log("supervisor stopping after worker EXIT");
                        return 0;
                    }
                    Sleep(exitCode == 3 ? 1000 : 500);
                    continue;
                }
                CloseHandle(child);
                child = nullptr;
            }

            HANDLE worker = nullptr;
            if (SpawnWorkerInSession(activeSession, worker))
            {
                child = worker;
                childSession = activeSession;
                Log("supervisor spawned worker session=%lu pid=%lu",
                    static_cast<unsigned long>(activeSession), static_cast<unsigned long>(GetProcessId(child)));
            }
            else
            {
                Sleep(1000);
            }
        }
    }

    bool WritePipeLine(HANDLE pipe, const std::string& text)
    {
        DWORD written = 0;
        return WriteFile(pipe, text.data(), static_cast<DWORD>(text.size()), &written, nullptr) != FALSE;
    }

    bool ServePipe(OverlayGuard& guard, SeewoWatcher& watcher, SeewoKiller& killer)
    {
        PSECURITY_DESCRIPTOR descriptor = nullptr;
        SECURITY_ATTRIBUTES attributes = {};
        attributes.nLength = sizeof(attributes);
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
                L"D:(A;;GRGW;;;AU)(A;;GA;;;SY)(A;;GA;;;BA)", SDDL_REVISION_1, &descriptor, nullptr))
        {
            attributes.lpSecurityDescriptor = descriptor;
        }

        bool shouldExit = false;
        while (!shouldExit)
        {
            HANDLE pipe = CreateNamedPipeW(
                kPipeName,
                PIPE_ACCESS_DUPLEX,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                PIPE_UNLIMITED_INSTANCES,
                4096, 4096, 0,
                descriptor != nullptr ? &attributes : nullptr);
            if (pipe == INVALID_HANDLE_VALUE)
            {
                Log("CreateNamedPipe failed error=%lu", static_cast<unsigned long>(GetLastError()));
                Sleep(200);
                continue;
            }

            const BOOL connected = ConnectNamedPipe(pipe, nullptr)
                ? TRUE
                : GetLastError() == ERROR_PIPE_CONNECTED;
            if (!connected)
            {
                CloseHandle(pipe);
                continue;
            }

            std::string pending;
            bool connectionExit = false;
            while (true)
            {
                size_t newline = pending.find('\n');
                while (newline == std::string::npos)
                {
                    char buffer[1024];
                    DWORD read = 0;
                    if (!ReadFile(pipe, buffer, sizeof(buffer), &read, nullptr) || read == 0)
                    {
                        break;
                    }
                    pending.append(buffer, read);
                    if (pending.size() > 4096)
                    {
                        break;
                    }
                    newline = pending.find('\n');
                }

                if (newline == std::string::npos)
                {
                    break;
                }

                std::string line = pending.substr(0, newline);
                pending.erase(0, newline + 1);
                if (!line.empty() && line.back() == '\r')
                {
                    line.pop_back();
                }

                std::string reply = guard.HandleCommand(line, killer);
                if (reply.rfind("STATUS ", 0) == 0)
                {
                    reply += " " + watcher.Status();
                }
                reply += "\r\n";

                if (!WritePipeLine(pipe, reply))
                {
                    break;
                }

                if (reply == "OK BYE\r\n")
                {
                    connectionExit = true;
                    break;
                }
            }

            DisconnectNamedPipe(pipe);
            CloseHandle(pipe);

            if (connectionExit)
            {
                shouldExit = true;
                break;
            }
        }

        if (descriptor != nullptr)
        {
            LocalFree(descriptor);
        }
        return shouldExit;
    }

    int RunWorker(DWORD expectedSession)
    {
        const DWORD sessionId = CurrentSessionId();
        if (sessionId != expectedSession)
        {
            Log("worker session mismatch expected=%lu actual=%lu",
                static_cast<unsigned long>(expectedSession), static_cast<unsigned long>(sessionId));
            return 2;
        }

        HANDLE workerMutex = CreateMutexW(nullptr, TRUE, L"Global\\ClassIslandSeewoOverlayWorker");
        if (workerMutex == nullptr)
        {
            Log("worker mutex failed error=%lu", static_cast<unsigned long>(GetLastError()));
            return 1;
        }
        if (GetLastError() == ERROR_ALREADY_EXISTS)
        {
            Log("worker already running session=%lu", static_cast<unsigned long>(sessionId));
            CloseHandle(workerMutex);
            return 3;
        }

        EnablePrivilege(L"SeDebugPrivilege");
        Log("worker starting session=%lu pid=%lu", static_cast<unsigned long>(sessionId),
            static_cast<unsigned long>(GetCurrentProcessId()));

        SeewoKiller killer;
        killer.Start();

        OverlayGuard guard;
        guard.Start();

        SeewoWatcher watcher;
        watcher.Start(GetExeDirectory() + L"\\SeewoLockOverlay.Injector.dll");

        const bool exitRequested = ServePipe(guard, watcher, killer);

        watcher.Stop();
        guard.Stop();
        killer.Stop();
        CloseHandle(workerMutex);
        Log("worker exited session=%lu exitRequested=%d", static_cast<unsigned long>(sessionId),
            exitRequested ? 1 : 0);
        return exitRequested ? 42 : 0;
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    bool isWorker = false;
    DWORD expectedSession = 0;
    if (argv != nullptr)
    {
        if (argc >= 2 && _wcsicmp(argv[1], L"--worker") == 0)
        {
            isWorker = true;
            expectedSession = argc >= 3 ? static_cast<DWORD>(wcstoul(argv[2], nullptr, 10)) : 0;
        }
        LocalFree(argv);
    }

    if (isWorker)
    {
        return RunWorker(expectedSession);
    }

    const DWORD currentSession = CurrentSessionId();
    if (currentSession != 0)
    {
        return RunWorker(currentSession);
    }
    return RunSupervisor();
}
