#include "SeewoKiller.h"

namespace
{
    bool IsKillTarget(const wchar_t* name)
    {
        return _wcsicmp(name, L"SeewoServiceAssistant.exe") == 0 ||
               _wcsicmp(name, L"SeewoService.exe") == 0;
    }
}

void SeewoKiller::Start()
{
    _thread = std::thread(&SeewoKiller::Watch, this);
}

void SeewoKiller::Stop()
{
    {
        std::lock_guard<std::mutex> lock(_mutex);
        _stopping = true;
    }
    _cv.notify_all();
    if (_thread.joinable())
    {
        _thread.join();
    }
}

int SeewoKiller::KillOnce()
{
    int killed = 0;
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE)
    {
        return 0;
    }

    PROCESSENTRY32W entry = {};
    entry.dwSize = sizeof(entry);
    if (Process32FirstW(snapshot, &entry))
    {
        do
        {
            if (!IsKillTarget(entry.szExeFile))
            {
                continue;
            }

            HANDLE process = OpenProcess(PROCESS_TERMINATE, FALSE, entry.th32ProcessID);
            if (process == nullptr)
            {
                continue;
            }

            if (TerminateProcess(process, 1))
            {
                ++killed;
            }
            CloseHandle(process);
        } while (Process32NextW(snapshot, &entry));
    }

    CloseHandle(snapshot);
    return killed;
}

int SeewoKiller::Suppress(int seconds)
{
    const int clamped = seconds < 1 ? 1 : (seconds > 300 ? 300 : seconds);
    const int killed = KillOnce();
    {
        std::lock_guard<std::mutex> lock(_mutex);
        _until = GetTickCount64() + static_cast<ULONGLONG>(clamped) * 1000ULL;
    }
    _cv.notify_all();
    return killed;
}

void SeewoKiller::Watch()
{
    std::unique_lock<std::mutex> lock(_mutex);
    while (!_stopping)
    {
        if (_until == 0)
        {
            _cv.wait(lock);
            continue;
        }

        const ULONGLONG now = GetTickCount64();
        if (now >= _until)
        {
            _until = 0;
            _cv.wait(lock);
            continue;
        }

        lock.unlock();
        KillOnce();
        lock.lock();
        _cv.wait_for(lock, std::chrono::milliseconds(500));
    }
}
