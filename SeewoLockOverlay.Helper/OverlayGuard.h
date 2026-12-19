#pragma once

#include "Common.h"
#include "SeewoKiller.h"

class OverlayGuard
{
public:
    OverlayGuard() = default;
    ~OverlayGuard();

    void Start();
    void Stop();

    std::string HandleCommand(const std::string& command, SeewoKiller& killer);
    std::string Status();
    void OnWinEvent(HWND hwnd, DWORD eventType, LONG idObject);

private:
    void MessageLoop();
    void PumpLoop();
    void Enable(SuppressMode mode);
    void SetMode(SuppressMode mode);
    void Disable();
    void StartPump();
    void StopPump();
    void OnPump();
    void ApplyFlagsLocked();
    void TouchHeartbeatLocked(bool force);
    void RefreshTrackedLocked(bool force);
    void SuppressLocked();
    void HideWindowLocked(HWND hwnd);
    void RestoreHiddenLocked();
    static void ClearTopmostFlag(HWND hwnd);
    static void DropTopmost(HWND hwnd);

    std::mutex _mutex;
    std::atomic<bool> _enabled{ false };
    SuppressMode _mode = SuppressMode::Untopmost;
    std::vector<HWND> _tracked;
    std::vector<HWND> _hidden;

    std::thread _loopThread;
    std::thread _pumpThread;
    std::atomic<bool> _pumpRunning{ false };
    std::atomic<bool> _useTimer{ true };
    std::atomic<bool> _stop{ false };
    HANDLE _pumpTimer = nullptr;
    HANDLE _pumpWake = nullptr;
    HANDLE _loopReady = nullptr;
    DWORD _loopThreadId = 0;
    HWINEVENTHOOK _hook = nullptr;

    HANDLE _controlMap = nullptr;
    ControlBlock* _control = nullptr;
    ULONGLONG _lastHeartbeatTick = 0;
    ULONGLONG _lastEventTick = 0;
    bool _needRescan = false;
    int _pumpTicks = 0;
};
