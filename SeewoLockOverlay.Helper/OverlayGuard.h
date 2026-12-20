#pragma once

#include "Common.h"
#include "SeewoKiller.h"

// helper 侧只负责控制位与心跳，不再直接操作目标窗口。
// 窗口压制全部由注入到目标进程内的 DLL 完成；DLL 内部 Hook 链失效时，
// 由 DLL 自己的 7ms 回退循环直接调整目标窗口。
class OverlayGuard
{
public:
    OverlayGuard() = default;
    ~OverlayGuard();

    void Start();
    void Stop();

    std::string HandleCommand(const std::string& command, SeewoKiller& killer);
    std::string Status();

private:
    void Enable(SuppressMode mode);
    void SetMode(SuppressMode mode);
    void Disable();
    void StartHeartbeat();
    void StopHeartbeat();
    void HeartbeatLoop();
    void ApplyFlagsLocked();
    void TouchHeartbeatLocked(bool force);

    std::mutex _mutex;
    std::atomic<bool> _enabled{ false };
    SuppressMode _mode = SuppressMode::Untopmost;

    std::thread _heartbeatThread;
    std::atomic<bool> _heartbeatRunning{ false };
    std::atomic<bool> _stop{ false };
    HANDLE _heartbeatWake = nullptr;

    HANDLE _controlMap = nullptr;
    ControlBlock* _control = nullptr;
    ULONGLONG _lastHeartbeatTick = 0;
};
