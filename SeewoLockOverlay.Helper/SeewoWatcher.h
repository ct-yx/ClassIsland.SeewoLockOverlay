#pragma once

#include "Common.h"
#include <map>

class SeewoWatcher
{
public:
    void Start(const std::wstring& dllPath);
    void Stop();
    std::string Status();

private:
    void Loop();
    void Sweep();
    bool OwnsElectronWindow(DWORD pid);

    std::wstring _dllPath;
    std::thread _thread;
    std::atomic<bool> _stop{ false };
    std::mutex _stateMutex;
    std::vector<DWORD> _injected;
    std::vector<DWORD> _failed;
    std::map<DWORD, ULONGLONG> _retryAfter;
    std::wstring _lastError;
};
