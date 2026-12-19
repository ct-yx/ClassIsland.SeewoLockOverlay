#include "SeewoWatcher.h"
#include "Injector.h"

#include <set>
#include <map>
#include <algorithm>

namespace
{
    bool IsTargetProcessName(const std::wstring& name)
    {
        return IsSameProcessName(name, L"SeewoServiceAssistant.exe") ||
               IsSameProcessName(name, L"SeewoService.exe");
    }

    struct WindowSearch
    {
        DWORD pid;
        bool found;
    };

    BOOL CALLBACK FindElectronWindowProc(HWND hwnd, LPARAM lParam)
    {
        auto* search = reinterpret_cast<WindowSearch*>(lParam);
        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (pid != search->pid)
        {
            return TRUE;
        }

        if ((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) != 0)
        {
            return TRUE;
        }

        wchar_t className[128];
        const int length = GetClassNameW(hwnd, className, static_cast<int>(std::size(className)));
        if (length > 0 && wcsncmp(className, L"Chrome_WidgetWin_", 17) == 0)
        {
            search->found = true;
            return FALSE;
        }

        return TRUE;
    }
}

void SeewoWatcher::Start(const std::wstring& dllPath)
{
    _dllPath = dllPath;
    _stop = false;
    _thread = std::thread(&SeewoWatcher::Loop, this);
}

void SeewoWatcher::Stop()
{
    _stop = true;
    if (_thread.joinable())
    {
        _thread.join();
    }
}

bool SeewoWatcher::OwnsElectronWindow(DWORD pid)
{
    WindowSearch search{ pid, false };
    EnumWindows(FindElectronWindowProc, reinterpret_cast<LPARAM>(&search));
    return search.found;
}

void SeewoWatcher::Loop()
{
    while (!_stop)
    {
        Sweep();
        for (int i = 0; i < 30 && !_stop; ++i)
        {
            Sleep(10);
        }
    }
}

void SeewoWatcher::Sweep()
{
    std::vector<DWORD> liveTargets;
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot != INVALID_HANDLE_VALUE)
    {
        PROCESSENTRY32W entry = {};
        entry.dwSize = sizeof(entry);
        if (Process32FirstW(snapshot, &entry))
        {
            do
            {
                if (IsTargetProcessName(entry.szExeFile))
                {
                    liveTargets.push_back(entry.th32ProcessID);
                }
            } while (Process32NextW(snapshot, &entry));
        }
        CloseHandle(snapshot);
    }

    {
        std::lock_guard<std::mutex> lock(_stateMutex);
        auto prune = [&liveTargets](std::vector<DWORD>& list)
        {
            list.erase(std::remove_if(list.begin(), list.end(), [&liveTargets](DWORD pid)
            {
                return std::find(liveTargets.begin(), liveTargets.end(), pid) == liveTargets.end() ||
                       !IsProcessAlive(pid);
            }), list.end());
        };
        prune(_injected);
        prune(_failed);
    }

    const ULONGLONG now = GetTickCount64();
    for (auto it = _retryAfter.begin(); it != _retryAfter.end();)
    {
        if (!IsProcessAlive(it->first))
        {
            it = _retryAfter.erase(it);
        }
        else
        {
            ++it;
        }
    }

    DWORD currentSession = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &currentSession);

    for (DWORD pid : liveTargets)
    {
        DWORD targetSession = 0;
        if (!ProcessIdToSessionId(pid, &targetSession) || targetSession != currentSession)
        {
            continue;
        }

        {
            std::lock_guard<std::mutex> lock(_stateMutex);
            if (std::find(_injected.begin(), _injected.end(), pid) != _injected.end())
            {
                continue;
            }
        }

        auto retry = _retryAfter.find(pid);
        if (retry != _retryAfter.end() && now < retry->second)
        {
            continue;
        }

        // 只注入拥有 Electron 顶层窗口的主进程，跳过 GPU/renderer 子进程。
        if (!OwnsElectronWindow(pid))
        {
            continue;
        }

        std::wstring error;
        if (InjectDll(pid, _dllPath, error))
        {
            _retryAfter.erase(pid);
            {
                std::lock_guard<std::mutex> lock(_stateMutex);
                if (std::find(_injected.begin(), _injected.end(), pid) == _injected.end())
                {
                    _injected.push_back(pid);
                }
                _failed.erase(std::remove(_failed.begin(), _failed.end(), pid), _failed.end());
                _lastError.clear();
            }
            Log("injected pid=%lu dll=x86", static_cast<unsigned long>(pid));
        }
        else
        {
            _retryAfter[pid] = now + 2000;
            {
                std::lock_guard<std::mutex> lock(_stateMutex);
                if (std::find(_failed.begin(), _failed.end(), pid) == _failed.end())
                {
                    _failed.push_back(pid);
                }
                _lastError = error;
            }
            Log("inject failed pid=%lu: %ls", static_cast<unsigned long>(pid), error.c_str());
        }
    }
}

std::string SeewoWatcher::Status()
{
    std::lock_guard<std::mutex> lock(_stateMutex);
    std::string text = "injected=";
    for (size_t i = 0; i < _injected.size(); ++i)
    {
        if (i > 0) text += ",";
        text += std::to_string(_injected[i]);
    }
    text += " failed=";
    for (size_t i = 0; i < _failed.size(); ++i)
    {
        if (i > 0) text += ",";
        text += std::to_string(_failed[i]);
    }
    if (!_lastError.empty())
    {
        char buffer[512];
        const int length = WideCharToMultiByte(CP_UTF8, 0, _lastError.c_str(), -1, buffer,
                                               static_cast<int>(sizeof(buffer)), nullptr, nullptr);
        if (length > 1)
        {
            text += " lastError=";
            text.append(buffer, static_cast<size_t>(length - 1));
        }
    }
    return text;
}
