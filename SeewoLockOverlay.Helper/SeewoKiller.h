#pragma once

#include "Common.h"
#include <condition_variable>

class SeewoKiller
{
public:
    void Start();
    void Stop();
    int Suppress(int seconds);

private:
    static int KillOnce();
    void Watch();

    std::thread _thread;
    std::mutex _mutex;
    std::condition_variable _cv;
    ULONGLONG _until = 0;
    bool _stopping = false;
};
