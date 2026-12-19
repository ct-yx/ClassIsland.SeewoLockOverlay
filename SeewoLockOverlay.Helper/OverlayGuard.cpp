#include "OverlayGuard.h"

#include <algorithm>
#include <cctype>

namespace
{
    OverlayGuard* g_guard = nullptr;
    constexpr int kPumpIntervalMs = 7;
    constexpr int kRescanIntervalMs = 5000;
    constexpr int kEventThrottleMs = 10;

    const wchar_t* const kTargetNames[] = { L"SeewoServiceAssistant.exe", L"SeewoService.exe" };

    bool IsTargetProcessName(const std::wstring& name)
    {
        for (const wchar_t* target : kTargetNames)
        {
            if (IsSameProcessName(name, target))
            {
                return true;
            }
        }
        return false;
    }

    struct MonitorSearch
    {
        RECT rect;
        bool matched = false;
        int tolerance = 2;
    };

    BOOL CALLBACK MonitorProc(HMONITOR monitor, HDC, LPRECT, LPARAM lParam)
    {
        auto* search = reinterpret_cast<MonitorSearch*>(lParam);
        MONITORINFO info = {};
        info.cbSize = sizeof(info);
        if (GetMonitorInfoW(monitor, &info))
        {
            const RECT& m = info.rcMonitor;
            const RECT& r = search->rect;
            if (abs(r.left - m.left) <= search->tolerance &&
                abs(r.top - m.top) <= search->tolerance &&
                abs((r.right - r.left) - (m.right - m.left)) <= search->tolerance &&
                abs((r.bottom - r.top) - (m.bottom - m.top)) <= search->tolerance)
            {
                search->matched = true;
                return FALSE;
            }
        }
        return TRUE;
    }

    bool IsTargetWindow(HWND hwnd)
    {
        if (hwnd == nullptr || !IsWindow(hwnd) || !IsWindowVisible(hwnd) || IsIconic(hwnd))
        {
            return false;
        }

        if (GetWindow(hwnd, GW_OWNER) != nullptr)
        {
            return false;
        }

        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (pid == 0 || !IsTargetProcessName(GetProcessBaseName(pid)))
        {
            return false;
        }

        wchar_t className[128];
        const int classLength = GetClassNameW(hwnd, className, static_cast<int>(std::size(className)));
        if (classLength <= 0 || wcsncmp(className, L"Chrome_WidgetWin_", 17) != 0)
        {
            return false;
        }

        RECT rect = {};
        if (!GetWindowRect(hwnd, &rect))
        {
            return false;
        }

        if ((rect.right - rect.left) < 800 || (rect.bottom - rect.top) < 600)
        {
            return false;
        }

        MonitorSearch search;
        search.rect = rect;
        EnumDisplayMonitors(nullptr, nullptr, MonitorProc, reinterpret_cast<LPARAM>(&search));
        return search.matched;
    }

    BOOL CALLBACK EnumWindowProc(HWND hwnd, LPARAM lParam)
    {
        auto* windows = reinterpret_cast<std::vector<HWND>*>(lParam);
        if (IsTargetWindow(hwnd))
        {
            windows->push_back(hwnd);
        }
        return TRUE;
    }

    std::vector<HWND> FindTargetWindows()
    {
        std::vector<HWND> windows;
        EnumWindows(EnumWindowProc, reinterpret_cast<LPARAM>(&windows));
        return windows;
    }

    bool Contains(const std::vector<HWND>& list, HWND hwnd)
    {
        return std::find(list.begin(), list.end(), hwnd) != list.end();
    }

    void RemoveDead(std::vector<HWND>& list)
    {
        list.erase(std::remove_if(list.begin(), list.end(), [](HWND hwnd)
        {
            return !IsWindow(hwnd);
        }), list.end());
    }

    void CALLBACK WinEventProc(HWINEVENTHOOK, DWORD eventType, HWND hwnd, LONG idObject, LONG, DWORD, DWORD)
    {
        if (g_guard != nullptr)
        {
            g_guard->OnWinEvent(hwnd, eventType, idObject);
        }
    }
}

OverlayGuard::~OverlayGuard()
{
    Stop();
}

void OverlayGuard::Start()
{
    g_guard = this;
    _controlMap = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0,
                                     sizeof(ControlBlock), kControlMapName);
    if (_controlMap != nullptr)
    {
        _control = static_cast<ControlBlock*>(
            MapViewOfFile(_controlMap, FILE_MAP_ALL_ACCESS, 0, 0, sizeof(ControlBlock)));
        if (_control != nullptr)
        {
            InterlockedExchange(&_control->flags, 0);
            InterlockedExchange(&_control->heartbeat, 0);
        }
    }
    else
    {
        Log("control mapping create failed error=%lu", static_cast<unsigned long>(GetLastError()));
    }

    _loopReady = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    _loopThread = std::thread(&OverlayGuard::MessageLoop, this);
    if (_loopReady != nullptr)
    {
        WaitForSingleObject(_loopReady, 3000);
    }

    _pumpTimer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (_pumpTimer == nullptr)
    {
        _pumpTimer = CreateWaitableTimerW(nullptr, FALSE, nullptr);
    }
    if (_pumpTimer == nullptr)
    {
        _useTimer = false;
    }
    _pumpWake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    _pumpThread = std::thread(&OverlayGuard::PumpLoop, this);
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    Log("worker guard started session=%lu pid=%lu", static_cast<unsigned long>(sessionId),
        static_cast<unsigned long>(GetCurrentProcessId()));
}

void OverlayGuard::Stop()
{
    if (_stop.exchange(true))
    {
        return;
    }

    Disable();
    if (_loopThreadId != 0)
    {
        PostThreadMessageW(_loopThreadId, WM_QUIT, 0, 0);
    }
    if (_loopThread.joinable())
    {
        _loopThread.join();
    }
    if (_pumpThread.joinable())
    {
        _pumpThread.join();
    }
    if (_pumpTimer != nullptr)
    {
        CloseHandle(_pumpTimer);
        _pumpTimer = nullptr;
    }
    if (_pumpWake != nullptr)
    {
        CloseHandle(_pumpWake);
        _pumpWake = nullptr;
    }
    if (_control != nullptr)
    {
        UnmapViewOfFile(_control);
        _control = nullptr;
    }
    if (_controlMap != nullptr)
    {
        CloseHandle(_controlMap);
        _controlMap = nullptr;
    }
    if (_loopReady != nullptr)
    {
        CloseHandle(_loopReady);
        _loopReady = nullptr;
    }
    if (_hook != nullptr)
    {
        UnhookWinEvent(_hook);
        _hook = nullptr;
    }
    if (g_guard == this)
    {
        g_guard = nullptr;
    }
}

void OverlayGuard::MessageLoop()
{
    _loopThreadId = GetCurrentThreadId();
    _hook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_REORDER, nullptr, WinEventProc,
                            0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    if (_loopReady != nullptr)
    {
        SetEvent(_loopReady);
    }

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0)
    {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
}

void OverlayGuard::PumpLoop()
{
    while (!_stop)
    {
        if (!_pumpRunning)
        {
            if (_pumpWake != nullptr)
            {
                WaitForSingleObject(_pumpWake, 500);
            }
            else
            {
                Sleep(20);
            }
            continue;
        }

        if (_pumpTimer != nullptr && _useTimer)
        {
            const DWORD wait = WaitForSingleObject(_pumpTimer, 500);
            if (wait == WAIT_OBJECT_0 && _pumpRunning)
            {
                OnPump();
            }
            continue;
        }

        OnPump();
        if (_pumpWake != nullptr)
        {
            WaitForSingleObject(_pumpWake, kPumpIntervalMs);
        }
        else
        {
            Sleep(kPumpIntervalMs);
        }
    }
}

void OverlayGuard::StartPump()
{
    if (_pumpRunning.exchange(true))
    {
        return;
    }

    if (_pumpWake != nullptr)
    {
        SetEvent(_pumpWake);
    }

    if (_pumpTimer != nullptr && _useTimer)
    {
        LARGE_INTEGER due;
        due.QuadPart = -static_cast<LONGLONG>(kPumpIntervalMs) * 10000LL;
        if (!SetWaitableTimer(_pumpTimer, &due, kPumpIntervalMs, nullptr, nullptr, FALSE))
        {
            _useTimer = false;
            Log("SetWaitableTimer failed error=%lu", static_cast<unsigned long>(GetLastError()));
        }
    }
}

void OverlayGuard::StopPump()
{
    if (!_pumpRunning.exchange(false))
    {
        return;
    }
    if (_pumpTimer != nullptr)
    {
        CancelWaitableTimer(_pumpTimer);
    }
    if (_pumpWake != nullptr)
    {
        SetEvent(_pumpWake);
    }
}

void OverlayGuard::TouchHeartbeatLocked(bool force)
{
    if (_control == nullptr)
    {
        return;
    }

    const ULONGLONG now = GetTickCount64();
    if (force || now - _lastHeartbeatTick >= 100)
    {
        _lastHeartbeatTick = now;
        InterlockedExchange(&_control->heartbeat, static_cast<LONG>(GetTickCount()));
    }
}

void OverlayGuard::ApplyFlagsLocked()
{
    if (_control == nullptr)
    {
        return;
    }

    const LONG flags = _mode == SuppressMode::Hide
        ? (kFlagHide | kFlagDisarm | kFlagNoTopmost)
        : kFlagNoTopmost;
    InterlockedExchange(&_control->flags, flags);
    TouchHeartbeatLocked(true);
}

void OverlayGuard::Enable(SuppressMode mode)
{
    bool changed = false;
    {
        std::lock_guard<std::mutex> lock(_mutex);
        const bool wasHide = _enabled && _mode == SuppressMode::Hide;
        changed = !_enabled || _mode != mode;
        _mode = mode;
        _enabled = true;
        ApplyFlagsLocked();
        if (wasHide && mode != SuppressMode::Hide)
        {
            RestoreHiddenLocked();
        }
        RefreshTrackedLocked(false);
        SuppressLocked();
    }
    StartPump();
    if (changed)
    {
        Log("enabled mode=%s", mode == SuppressMode::Hide ? "Hide" : "Untopmost");
    }
}

void OverlayGuard::SetMode(SuppressMode mode)
{
    std::lock_guard<std::mutex> lock(_mutex);
    const bool wasHide = _mode == SuppressMode::Hide;
    const bool changed = _mode != mode;
    _mode = mode;
    if (!_enabled || !changed)
    {
        return;
    }

    ApplyFlagsLocked();
    if (wasHide && mode != SuppressMode::Hide)
    {
        RestoreHiddenLocked();
    }
    SuppressLocked();
    Log("mode switched mode=%s", mode == SuppressMode::Hide ? "Hide" : "Untopmost");
}

void OverlayGuard::Disable()
{
    bool wasEnabled = false;
    {
        std::lock_guard<std::mutex> lock(_mutex);
        wasEnabled = _enabled;
        _enabled = false;
        if (_control != nullptr)
        {
            InterlockedExchange(&_control->flags, 0);
            InterlockedExchange(&_control->heartbeat, 0);
        }
        RestoreHiddenLocked();
        _tracked.clear();
        _hidden.clear();
    }
    StopPump();
    if (wasEnabled)
    {
        Log("disabled");
    }
}

void OverlayGuard::OnPump()
{
    std::lock_guard<std::mutex> lock(_mutex);
    if (!_enabled)
    {
        return;
    }

    TouchHeartbeatLocked(false);

    if (_needRescan)
    {
        _needRescan = false;
        RefreshTrackedLocked(true);
    }
    else if (++_pumpTicks >= kRescanIntervalMs / kPumpIntervalMs)
    {
        _pumpTicks = 0;
        RefreshTrackedLocked(true);
    }

    SuppressLocked();
}

void OverlayGuard::OnWinEvent(HWND hwnd, DWORD eventType, LONG idObject)
{
    if (!_enabled || idObject != 0)
    {
        return;
    }

    if (eventType == EVENT_OBJECT_SHOW && hwnd != nullptr)
    {
        std::lock_guard<std::mutex> lock(_mutex);
        if (!_enabled)
        {
            return;
        }
        if (Contains(_tracked, hwnd))
        {
            SuppressLocked();
            return;
        }
        if (IsTargetWindow(hwnd))
        {
            _tracked.push_back(hwnd);
            SuppressLocked();
        }
        else
        {
            _needRescan = true;
        }
        return;
    }

    const ULONGLONG now = GetTickCount64();
    if (now - _lastEventTick < kEventThrottleMs)
    {
        return;
    }
    _lastEventTick = now;

    std::lock_guard<std::mutex> lock(_mutex);
    if (!_enabled)
    {
        return;
    }
    if (hwnd != nullptr && !Contains(_tracked, hwnd))
    {
        return;
    }
    SuppressLocked();
}

void OverlayGuard::RefreshTrackedLocked(bool force)
{
    RemoveDead(_tracked);
    RemoveDead(_hidden);
    if (!force && !_tracked.empty())
    {
        return;
    }

    for (HWND hwnd : FindTargetWindows())
    {
        if (!Contains(_tracked, hwnd))
        {
            _tracked.push_back(hwnd);
        }
    }
}

void OverlayGuard::SuppressLocked()
{
    for (HWND hwnd : _tracked)
    {
        if (!IsWindow(hwnd))
        {
            continue;
        }
        if (_mode == SuppressMode::Untopmost)
        {
            ClearTopmostFlag(hwnd);
            continue;
        }
        HideWindowLocked(hwnd);
    }
}

void OverlayGuard::HideWindowLocked(HWND hwnd)
{
    const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
    const LONG_PTR exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    const bool visible = (style & WS_VISIBLE) != 0;
    const bool topmost = (exStyle & WS_EX_TOPMOST) != 0;

    if (!visible && !topmost)
    {
        if (!Contains(_hidden, hwnd))
        {
            _hidden.push_back(hwnd);
        }
        return;
    }

    if (visible)
    {
        ShowWindow(hwnd, SW_HIDE);
        SetWindowLongPtrW(hwnd, GWL_STYLE, style & ~static_cast<LONG_PTR>(WS_VISIBLE));
        SetWindowPos(hwnd, nullptr, 0, 0, 0, 0,
                     SWP_HIDEWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
    if (topmost)
    {
        DropTopmost(hwnd);
    }

    if (!Contains(_hidden, hwnd))
    {
        _hidden.push_back(hwnd);
    }
}

void OverlayGuard::RestoreHiddenLocked()
{
    for (HWND hwnd : _hidden)
    {
        if (!IsWindow(hwnd))
        {
            continue;
        }
        const LONG_PTR style = GetWindowLongPtrW(hwnd, GWL_STYLE);
        if ((style & WS_VISIBLE) == 0)
        {
            SetWindowLongPtrW(hwnd, GWL_STYLE, style | WS_VISIBLE);
        }
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        SetWindowPos(hwnd, nullptr, 0, 0, 0, 0,
                     SWP_SHOWWINDOW | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }
    _hidden.clear();
}

void OverlayGuard::ClearTopmostFlag(HWND hwnd)
{
    const LONG_PTR exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    if ((exStyle & WS_EX_TOPMOST) == 0)
    {
        return;
    }
    SetWindowLongPtrW(hwnd, GWL_EXSTYLE, exStyle & ~static_cast<LONG_PTR>(WS_EX_TOPMOST));
}

void OverlayGuard::DropTopmost(HWND hwnd)
{
    ClearTopmostFlag(hwnd);
    SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0,
                 SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
}

std::string OverlayGuard::Status()
{
    std::lock_guard<std::mutex> lock(_mutex);
    char buffer[512];
    DWORD heartbeatAge = 0;
    if (_control != nullptr && _control->heartbeat != 0)
    {
        heartbeatAge = static_cast<DWORD>(GetTickCount() - static_cast<DWORD>(_control->heartbeat));
    }
    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    snprintf(buffer, sizeof(buffer),
             "STATUS enabled=%d mode=%s tracked=%zu hidden=%zu session=%lu pid=%lu heartbeatAge=%lu",
             _enabled ? 1 : 0,
             _mode == SuppressMode::Hide ? "Hide" : "Untopmost",
             _tracked.size(), _hidden.size(),
             static_cast<unsigned long>(sessionId),
             static_cast<unsigned long>(GetCurrentProcessId()),
             static_cast<unsigned long>(heartbeatAge));
    return buffer;
}

std::string OverlayGuard::HandleCommand(const std::string& command, SeewoKiller& killer)
{
    std::string normalized;
    normalized.reserve(command.size());
    for (char c : command)
    {
        normalized.push_back(static_cast<char>(std::toupper(static_cast<unsigned char>(c))));
    }

    std::vector<std::string> parts;
    size_t start = 0;
    while (start < normalized.size())
    {
        while (start < normalized.size() && std::isspace(static_cast<unsigned char>(normalized[start])))
        {
            ++start;
        }
        size_t end = start;
        while (end < normalized.size() && !std::isspace(static_cast<unsigned char>(normalized[end])))
        {
            ++end;
        }
        if (end > start)
        {
            parts.push_back(normalized.substr(start, end - start));
        }
        start = end;
    }

    if (parts.empty())
    {
        return "ERR EMPTY";
    }

    const std::string& verb = parts[0];
    if (verb == "PING")
    {
        return "PONG";
    }
    if (verb == "ENABLE")
    {
        SuppressMode mode = SuppressMode::Untopmost;
        if (parts.size() > 1)
        {
            if (parts[1] == "HIDE") mode = SuppressMode::Hide;
            else if (parts[1] == "UNTOPMOST") mode = SuppressMode::Untopmost;
            else return "ERR MODE";
        }
        Enable(mode);
        return "OK ENABLED";
    }
    if (verb == "MODE")
    {
        if (parts.size() < 2)
        {
            return "ERR MODE";
        }
        if (parts[1] == "HIDE") SetMode(SuppressMode::Hide);
        else if (parts[1] == "UNTOPMOST") SetMode(SuppressMode::Untopmost);
        else return "ERR MODE";
        return "OK MODE";
    }
    if (verb == "DISABLE")
    {
        Disable();
        return "OK DISABLED";
    }
    if (verb == "STATUS")
    {
        return Status();
    }
    if (verb == "KILL")
    {
        int seconds = 30;
        if (parts.size() > 1)
        {
            seconds = atoi(parts[1].c_str());
        }
        const int killed = killer.Suppress(seconds);
        return "OK KILLED " + std::to_string(killed);
    }
    if (verb == "EXIT")
    {
        Disable();
        return "OK BYE";
    }
    return "ERR UNKNOWN";
}
