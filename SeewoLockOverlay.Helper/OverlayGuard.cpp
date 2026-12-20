#include "OverlayGuard.h"

#include <algorithm>
#include <cctype>

namespace
{
    constexpr int kHeartbeatIntervalMs = 100;
}

OverlayGuard::~OverlayGuard()
{
    Stop();
}

void OverlayGuard::Start()
{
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
            InterlockedExchange(&_control->dllStatus, 0);
            InterlockedExchange(&_control->reserved, 0);
        }
    }
    else
    {
        Log("control mapping create failed error=%lu", static_cast<unsigned long>(GetLastError()));
    }

    _heartbeatWake = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    _heartbeatThread = std::thread(&OverlayGuard::HeartbeatLoop, this);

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
    if (_heartbeatWake != nullptr)
    {
        SetEvent(_heartbeatWake);
    }
    if (_heartbeatThread.joinable())
    {
        _heartbeatThread.join();
    }
    if (_heartbeatWake != nullptr)
    {
        CloseHandle(_heartbeatWake);
        _heartbeatWake = nullptr;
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
}

void OverlayGuard::HeartbeatLoop()
{
    while (!_stop)
    {
        if (!_heartbeatRunning)
        {
            if (_heartbeatWake != nullptr)
            {
                WaitForSingleObject(_heartbeatWake, 500);
            }
            else
            {
                Sleep(20);
            }
            continue;
        }

        {
            std::lock_guard<std::mutex> lock(_mutex);
            if (_enabled)
            {
                TouchHeartbeatLocked(false);
            }
        }

        if (_heartbeatWake != nullptr)
        {
            WaitForSingleObject(_heartbeatWake, kHeartbeatIntervalMs);
        }
        else
        {
            Sleep(kHeartbeatIntervalMs);
        }
    }
}

void OverlayGuard::StartHeartbeat()
{
    if (_heartbeatRunning.exchange(true))
    {
        return;
    }
    if (_heartbeatWake != nullptr)
    {
        SetEvent(_heartbeatWake);
    }
}

void OverlayGuard::StopHeartbeat()
{
    if (!_heartbeatRunning.exchange(false))
    {
        return;
    }
    if (_heartbeatWake != nullptr)
    {
        SetEvent(_heartbeatWake);
    }
}

void OverlayGuard::TouchHeartbeatLocked(bool force)
{
    if (_control == nullptr)
    {
        return;
    }

    const ULONGLONG now = GetTickCount64();
    if (force || now - _lastHeartbeatTick >= kHeartbeatIntervalMs)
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
        changed = !_enabled || _mode != mode;
        _mode = mode;
        _enabled = true;
        ApplyFlagsLocked();
    }
    StartHeartbeat();
    if (changed)
    {
        Log("enabled mode=%s", mode == SuppressMode::Hide ? "Hide" : "Untopmost");
    }
}

void OverlayGuard::SetMode(SuppressMode mode)
{
    std::lock_guard<std::mutex> lock(_mutex);
    const bool changed = _mode != mode;
    _mode = mode;
    if (!_enabled || !changed)
    {
        return;
    }

    ApplyFlagsLocked();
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
    }
    StopHeartbeat();
    if (wasEnabled)
    {
        Log("disabled");
    }
}

std::string OverlayGuard::Status()
{
    std::lock_guard<std::mutex> lock(_mutex);
    char buffer[512];
    DWORD heartbeatAge = 0;
    LONG dllStatus = 0;
    if (_control != nullptr)
    {
        dllStatus = _control->dllStatus;
        if (_control->heartbeat != 0)
        {
            heartbeatAge = static_cast<DWORD>(GetTickCount() - static_cast<DWORD>(_control->heartbeat));
        }
    }

    DWORD sessionId = 0;
    ProcessIdToSessionId(GetCurrentProcessId(), &sessionId);
    snprintf(buffer, sizeof(buffer),
             "STATUS enabled=%d mode=%s session=%lu pid=%lu heartbeatAge=%lu hookOk=%d fallback=%d dllStatus=%ld",
             _enabled ? 1 : 0,
             _mode == SuppressMode::Hide ? "Hide" : "Untopmost",
             static_cast<unsigned long>(sessionId),
             static_cast<unsigned long>(GetCurrentProcessId()),
             static_cast<unsigned long>(heartbeatAge),
             (dllStatus & kDllStatusHooksOk) != 0 ? 1 : 0,
             (dllStatus & kDllStatusFallback) != 0 ? 1 : 0,
             static_cast<long>(dllStatus));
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
