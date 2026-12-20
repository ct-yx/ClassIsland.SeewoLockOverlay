// SeewoLockOverlay.Injector
//
// 注入到 x86 目标进程：
//   1. 主链路：MinHook + 窗口子类化，从源头压制目标窗口；
//   2. 内部回退：只有 Hook 链不可用时，才在目标进程内部以 7ms 循环直接调整目标窗口。
// 外部 helper 只写控制位与心跳，不再直接操作窗口。

#include <windows.h>
#include <unordered_set>
#include <vector>
#include <string>
#include <mutex>
#include <atomic>
#include <cstdarg>
#include <cstdio>

#include "minhook/include/MinHook.h"

namespace
{
    using CreateWindowExW_t = HWND(WINAPI*)(DWORD, LPCWSTR, LPCWSTR, DWORD,
                                            int, int, int, int, HWND, HMENU, HINSTANCE, LPVOID);
    using SetWindowPos_t = BOOL(WINAPI*)(HWND, HWND, int, int, int, int, UINT);
    using SetWindowLongPtrW_t = LONG_PTR(WINAPI*)(HWND, int, LONG_PTR);
    using ShowWindow_t = BOOL(WINAPI*)(HWND, int);
    using SetWindowsHookExW_t = HHOOK(WINAPI*)(int, HOOKPROC, HINSTANCE, DWORD);
    using BlockInput_t = BOOL(WINAPI*)(BOOL);

    CreateWindowExW_t g_createWindowExW = nullptr;
    SetWindowPos_t g_setWindowPos = nullptr;
    SetWindowLongPtrW_t g_setWindowLongPtrW = nullptr;
    ShowWindow_t g_showWindow = nullptr;
    SetWindowsHookExW_t g_setWindowsHookExW = nullptr;
    BlockInput_t g_blockInput = nullptr;

    struct ControlBlock
    {
        volatile LONG flags;
        volatile LONG heartbeat;
        volatile LONG dllStatus;
        volatile LONG reserved;
    };

    constexpr wchar_t kControlName[] = L"Local\\ClassIslandSeewoControlV2";
    constexpr wchar_t kOrigProcProp[] = L"CiSeewoOrigProc";
    constexpr DWORD kHeartbeatTimeoutMs = 1500;
    constexpr int kFallbackIntervalMs = 7;

    constexpr DWORD kFlagHide = 0x01;
    constexpr DWORD kFlagDisarm = 0x02;
    constexpr DWORD kFlagNoTopmost = 0x04;

    constexpr LONG kDllStatusAttached = 0x01;
    constexpr LONG kDllStatusHooksOk = 0x02;
    constexpr LONG kDllStatusFallback = 0x04;

    constexpr int kWhKeyboardLl = 13;
    constexpr int kWhMouseLl = 14;

    HMODULE g_module = nullptr;
    std::mutex g_attachMutex;
    std::mutex g_logMutex;
    std::mutex g_controlMutex;
    std::mutex g_hiddenMutex;
    std::atomic<ControlBlock*> g_control{ nullptr };
    std::atomic<DWORD> g_nextOpenAttempt{ 0 };
    std::atomic<bool> g_canWriteStatus{ false };
    std::atomic<bool> g_hooksOk{ false };
    HANDLE g_controlMap = nullptr;
    std::unordered_set<HWND> g_hiddenWindows;

    std::wstring GetLogPath()
    {
        wchar_t path[MAX_PATH];
        if (g_module != nullptr && GetModuleFileNameW(g_module, path, MAX_PATH) > 0)
        {
            wchar_t* slash = wcsrchr(path, L'\\');
            if (slash != nullptr)
            {
                *(slash + 1) = L'\0';
                return std::wstring(path) + L"injector.log";
            }
        }

        if (GetTempPathW(MAX_PATH, path) > 0)
        {
            return std::wstring(path) + L"SeewoLockOverlay.Injector.log";
        }
        return L"";
    }

    void Log(const char* format, ...)
    {
        char message[512];
        va_list args;
        va_start(args, format);
        vsnprintf(message, sizeof(message), format, args);
        va_end(args);

        char line[640];
        snprintf(line, sizeof(line), "[%lu] %s\r\n", static_cast<unsigned long>(GetTickCount()), message);

        std::lock_guard<std::mutex> lock(g_logMutex);
        const std::wstring logPath = GetLogPath();
        if (logPath.empty())
        {
            return;
        }
        HANDLE file = CreateFileW(logPath.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE,
                                  nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE)
        {
            return;
        }
        DWORD written = 0;
        WriteFile(file, line, static_cast<DWORD>(strlen(line)), &written, nullptr);
        CloseHandle(file);
    }

    ControlBlock* EnsureControlView()
    {
        ControlBlock* view = g_control.load(std::memory_order_acquire);
        if (view != nullptr)
        {
            return view;
        }

        const DWORD now = GetTickCount();
        if (now < g_nextOpenAttempt.load(std::memory_order_acquire))
        {
            return nullptr;
        }

        std::lock_guard<std::mutex> lock(g_controlMutex);
        view = g_control.load(std::memory_order_acquire);
        if (view != nullptr)
        {
            return view;
        }

        if (now < g_nextOpenAttempt.load(std::memory_order_acquire))
        {
            return nullptr;
        }

        DWORD access = FILE_MAP_READ | FILE_MAP_WRITE;
        HANDLE map = OpenFileMappingW(access, FALSE, kControlName);
        if (map == nullptr)
        {
            access = FILE_MAP_READ;
            map = OpenFileMappingW(access, FALSE, kControlName);
        }
        if (map == nullptr)
        {
            g_nextOpenAttempt.store(now + 1000, std::memory_order_release);
            return nullptr;
        }

        view = static_cast<ControlBlock*>(MapViewOfFile(map, access, 0, 0, sizeof(ControlBlock)));
        if (view == nullptr)
        {
            CloseHandle(map);
            g_nextOpenAttempt.store(now + 1000, std::memory_order_release);
            return nullptr;
        }

        g_canWriteStatus.store((access & FILE_MAP_WRITE) != 0, std::memory_order_release);
        g_controlMap = map;
        g_control.store(view, std::memory_order_release);
        return view;
    }

    DWORD ReadFlags()
    {
        ControlBlock* view = EnsureControlView();
        if (view == nullptr)
        {
            return 0;
        }

        const LONG flags = view->flags;
        const LONG heartbeat = view->heartbeat;
        if (flags == 0 || heartbeat == 0)
        {
            return 0;
        }

        const DWORD age = GetTickCount() - static_cast<DWORD>(heartbeat);
        if (age > kHeartbeatTimeoutMs)
        {
            return 0;
        }
        return static_cast<DWORD>(flags);
    }

    bool Has(DWORD flag)
    {
        return (ReadFlags() & flag) != 0;
    }

    void UpdateDllStatus()
    {
        ControlBlock* view = EnsureControlView();
        if (view == nullptr || !g_canWriteStatus.load(std::memory_order_acquire))
        {
            return;
        }

        const LONG status = kDllStatusAttached |
                            (g_hooksOk.load(std::memory_order_acquire) ? kDllStatusHooksOk : kDllStatusFallback);
        InterlockedExchange(&view->dllStatus, status);
    }

    bool IsFullscreenTopLevel(HWND hwnd)
    {
        if (hwnd == nullptr || !IsWindow(hwnd))
        {
            return false;
        }

        DWORD pid = 0;
        GetWindowThreadProcessId(hwnd, &pid);
        if (pid != GetCurrentProcessId())
        {
            return false;
        }

        if ((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) != 0)
        {
            return false;
        }

        if (GetWindow(hwnd, GW_OWNER) != nullptr)
        {
            return false;
        }

        RECT rect;
        if (!GetWindowRect(hwnd, &rect))
        {
            return false;
        }

        const HMONITOR monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        MONITORINFO info = { sizeof(MONITORINFO) };
        if (!GetMonitorInfoW(monitor, &info))
        {
            return false;
        }

        constexpr int tolerance = 2;
        return abs(rect.left - info.rcMonitor.left) <= tolerance
            && abs(rect.top - info.rcMonitor.top) <= tolerance
            && abs(rect.right - info.rcMonitor.right) <= tolerance
            && abs(rect.bottom - info.rcMonitor.bottom) <= tolerance;
    }

    void RememberHidden(HWND hwnd)
    {
        std::lock_guard<std::mutex> lock(g_hiddenMutex);
        g_hiddenWindows.insert(hwnd);
    }

    void ForgetHidden(HWND hwnd)
    {
        std::lock_guard<std::mutex> lock(g_hiddenMutex);
        g_hiddenWindows.erase(hwnd);
    }

    size_t RestoreHidden()
    {
        std::vector<HWND> copy;
        {
            std::lock_guard<std::mutex> lock(g_hiddenMutex);
            copy.assign(g_hiddenWindows.begin(), g_hiddenWindows.end());
            g_hiddenWindows.clear();
        }

        size_t restored = 0;
        for (HWND hwnd : copy)
        {
            if (IsWindow(hwnd))
            {
                if (g_showWindow != nullptr)
                {
                    g_showWindow(hwnd, SW_SHOWNOACTIVATE);
                }
                else
                {
                    ShowWindow(hwnd, SW_SHOWNOACTIVATE);
                }
                ++restored;
            }
        }
        return restored;
    }

    void DropTopmostDirect(HWND hwnd)
    {
        if (hwnd == nullptr || !IsWindow(hwnd))
        {
            return;
        }

        const LONG_PTR exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOPMOST) == 0)
        {
            return;
        }

        const LONG_PTR newStyle = exStyle & ~static_cast<LONG_PTR>(WS_EX_TOPMOST);
        if (g_setWindowLongPtrW != nullptr)
        {
            g_setWindowLongPtrW(hwnd, GWL_EXSTYLE, newStyle);
        }
        else
        {
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, newStyle);
        }

        if (g_setWindowPos != nullptr)
        {
            g_setWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        else
        {
            SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
    }

    void HideWindowDirect(HWND hwnd)
    {
        if (!IsFullscreenTopLevel(hwnd))
        {
            return;
        }

        DropTopmostDirect(hwnd);
        if (g_showWindow != nullptr)
        {
            g_showWindow(hwnd, SW_HIDE);
        }
        else
        {
            ShowWindow(hwnd, SW_HIDE);
        }
        RememberHidden(hwnd);
    }

    BOOL CALLBACK HideExistingProc(HWND hwnd, LPARAM)
    {
        if (IsWindowVisible(hwnd) && IsFullscreenTopLevel(hwnd))
        {
            HideWindowDirect(hwnd);
        }
        return TRUE;
    }

    void HideExisting()
    {
        if (!Has(kFlagHide))
        {
            return;
        }
        EnumWindows(HideExistingProc, 0);
    }

    BOOL CALLBACK ClearTopmostProc(HWND hwnd, LPARAM)
    {
        if (IsFullscreenTopLevel(hwnd))
        {
            DropTopmostDirect(hwnd);
        }
        return TRUE;
    }

    void ClearTopmostExisting()
    {
        EnumWindows(ClearTopmostProc, 0);
    }

    LRESULT CALLBACK GuardProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
    {
        const auto original = reinterpret_cast<WNDPROC>(GetPropW(hwnd, kOrigProcProp));
        if (original == nullptr)
        {
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        const LRESULT result = CallWindowProcW(original, hwnd, msg, wParam, lParam);

        if (msg == WM_WINDOWPOSCHANGING && lParam != 0 && Has(kFlagNoTopmost))
        {
            auto* pos = reinterpret_cast<WINDOWPOS*>(lParam);
            if (pos->hwndInsertAfter == HWND_TOPMOST)
            {
                pos->hwndInsertAfter = HWND_NOTOPMOST;
            }
        }

        if (msg == WM_SHOWWINDOW && IsFullscreenTopLevel(hwnd))
        {
            if (wParam != FALSE && Has(kFlagHide))
            {
                DropTopmostDirect(hwnd);
                if (g_showWindow != nullptr)
                {
                    g_showWindow(hwnd, SW_HIDE);
                }
                else
                {
                    ShowWindow(hwnd, SW_HIDE);
                }
                RememberHidden(hwnd);
            }
            else if (wParam == FALSE && Has(kFlagHide))
            {
                RememberHidden(hwnd);
            }
        }

        if (msg == WM_NCDESTROY)
        {
            RemovePropW(hwnd, kOrigProcProp);
            ForgetHidden(hwnd);
        }

        return result;
    }

    void Attach(HWND hwnd)
    {
        if (hwnd == nullptr || !IsWindow(hwnd))
        {
            return;
        }

        if ((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) != 0)
        {
            return;
        }

        if (GetPropW(hwnd, kOrigProcProp) != nullptr)
        {
            return;
        }

        std::lock_guard<std::mutex> lock(g_attachMutex);
        if (GetPropW(hwnd, kOrigProcProp) != nullptr)
        {
            return;
        }

        const auto original = reinterpret_cast<WNDPROC>(
            SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(GuardProc)));

        if (original != nullptr && original != GuardProc)
        {
            SetPropW(hwnd, kOrigProcProp, reinterpret_cast<HANDLE>(original));
        }
    }

    HWND WINAPI Hook_CreateWindowExW(DWORD exStyle, LPCWSTR className, LPCWSTR windowName,
                                     DWORD style, int x, int y, int width, int height,
                                     HWND parent, HMENU menu, HINSTANCE instance, LPVOID param)
    {
        if (Has(kFlagNoTopmost))
        {
            exStyle &= ~WS_EX_TOPMOST;
        }

        const HWND hwnd = g_createWindowExW(exStyle, className, windowName, style,
                                            x, y, width, height, parent, menu, instance, param);
        Attach(hwnd);
        return hwnd;
    }

    BOOL WINAPI Hook_SetWindowPos(HWND hwnd, HWND insertAfter, int x, int y, int cx, int cy, UINT flags)
    {
        if (insertAfter == HWND_TOPMOST && Has(kFlagNoTopmost))
        {
            insertAfter = HWND_NOTOPMOST;
        }
        return g_setWindowPos(hwnd, insertAfter, x, y, cx, cy, flags);
    }

    BOOL WINAPI Hook_ShowWindow(HWND hwnd, int cmd)
    {
        if (cmd != SW_HIDE && Has(kFlagHide) && IsFullscreenTopLevel(hwnd))
        {
            DropTopmostDirect(hwnd);
            cmd = SW_HIDE;
            RememberHidden(hwnd);
        }
        return g_showWindow(hwnd, cmd);
    }

    LONG_PTR WINAPI Hook_SetWindowLongPtrW(HWND hwnd, int index, LONG_PTR value)
    {
        if (index == GWL_EXSTYLE && Has(kFlagNoTopmost))
        {
            value &= ~static_cast<LONG_PTR>(WS_EX_TOPMOST);
        }
        return g_setWindowLongPtrW(hwnd, index, value);
    }

    HHOOK WINAPI Hook_SetWindowsHookExW(int idHook, HOOKPROC proc, HINSTANCE module, DWORD threadId)
    {
        if (Has(kFlagDisarm) && (idHook == kWhKeyboardLl || idHook == kWhMouseLl))
        {
            return reinterpret_cast<HHOOK>(static_cast<INT_PTR>(1));
        }
        return g_setWindowsHookExW(idHook, proc, module, threadId);
    }

    BOOL WINAPI Hook_BlockInput(BOOL block)
    {
        if (Has(kFlagDisarm))
        {
            return TRUE;
        }
        return g_blockInput(block);
    }

    BOOL CALLBACK AttachExistingProc(HWND hwnd, LPARAM)
    {
        Attach(hwnd);
        return TRUE;
    }

    DWORD WINAPI MonitorThread(LPVOID)
    {
        HANDLE timer = nullptr;
        if (!g_hooksOk.load(std::memory_order_acquire))
        {
            timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (timer != nullptr)
            {
                LARGE_INTEGER due;
                due.QuadPart = -static_cast<LONGLONG>(kFallbackIntervalMs) * 10000LL;
                if (!SetWaitableTimer(timer, &due, kFallbackIntervalMs, nullptr, nullptr, FALSE))
                {
                    CloseHandle(timer);
                    timer = nullptr;
                }
            }
        }

        bool wasHide = false;
        while (true)
        {
            const DWORD flags = ReadFlags();
            const bool active = flags != 0;
            const bool hide = active && (flags & kFlagHide) != 0;
            const bool hooksOk = g_hooksOk.load(std::memory_order_acquire);

            if (hide != wasHide)
            {
                wasHide = hide;
                if (hide)
                {
                    Log("hide enabled");
                    HideExisting();
                }
                else
                {
                    const size_t restored = RestoreHidden();
                    Log("hide cleared, restored=%zu", restored);
                }
            }

            if (!hooksOk)
            {
                if (hide)
                {
                    HideExisting();
                }
                else if (active && (flags & kFlagNoTopmost) != 0)
                {
                    ClearTopmostExisting();
                }
            }

            UpdateDllStatus();

            if (!hooksOk)
            {
                if (timer != nullptr)
                {
                    WaitForSingleObject(timer, INFINITE);
                }
                else
                {
                    Sleep(kFallbackIntervalMs);
                }
            }
            else
            {
                Sleep(50);
            }
        }
    }

    DWORD WINAPI InitThread(LPVOID)
    {
        EnumWindows(AttachExistingProc, 0);

        bool hooksOk = MH_Initialize() == MH_OK;
        if (!hooksOk)
        {
            Log("MH_Initialize failed");
        }
        else
        {
            const HMODULE user32 = GetModuleHandleW(L"user32.dll");
            if (user32 == nullptr)
            {
                hooksOk = false;
                Log("user32 not found");
            }
            else
            {
                struct HookSpec
                {
                    const char* name;
                    LPVOID detour;
                    LPVOID* target;
                };

#ifdef _WIN64
                constexpr const char* kSetWindowLongName = "SetWindowLongPtrW";
#else
                constexpr const char* kSetWindowLongName = "SetWindowLongW";
#endif

                const HookSpec specs[] =
                {
                    { "CreateWindowExW", reinterpret_cast<LPVOID>(&Hook_CreateWindowExW),
                      reinterpret_cast<LPVOID*>(&g_createWindowExW) },
                    { "SetWindowPos", reinterpret_cast<LPVOID>(&Hook_SetWindowPos),
                      reinterpret_cast<LPVOID*>(&g_setWindowPos) },
                    { kSetWindowLongName, reinterpret_cast<LPVOID>(&Hook_SetWindowLongPtrW),
                      reinterpret_cast<LPVOID*>(&g_setWindowLongPtrW) },
                    { "ShowWindow", reinterpret_cast<LPVOID>(&Hook_ShowWindow),
                      reinterpret_cast<LPVOID*>(&g_showWindow) },
                    { "SetWindowsHookExW", reinterpret_cast<LPVOID>(&Hook_SetWindowsHookExW),
                      reinterpret_cast<LPVOID*>(&g_setWindowsHookExW) },
                    { "BlockInput", reinterpret_cast<LPVOID>(&Hook_BlockInput),
                      reinterpret_cast<LPVOID*>(&g_blockInput) },
                };

                bool allCreated = true;
                for (const auto& spec : specs)
                {
                    const auto address = GetProcAddress(user32, spec.name);
                    if (address == nullptr)
                    {
                        allCreated = false;
                        Log("hook target not found");
                        continue;
                    }

                    const MH_STATUS createStatus = MH_CreateHook(reinterpret_cast<LPVOID>(address), spec.detour, spec.target);
                    if (createStatus != MH_OK)
                    {
                        allCreated = false;
                        Log("MH_CreateHook failed status=%d", static_cast<int>(createStatus));
                    }
                }

                const MH_STATUS enableStatus = MH_EnableHook(MH_ALL_HOOKS);
                if (enableStatus != MH_OK)
                {
                    hooksOk = false;
                    Log("MH_EnableHook failed status=%d", static_cast<int>(enableStatus));
                }
                else if (!allCreated)
                {
                    hooksOk = false;
                }
            }
        }

        g_hooksOk.store(hooksOk, std::memory_order_release);
        UpdateDllStatus();
        Log(hooksOk ? "hooks enabled" : "hook chain unavailable, internal 7ms fallback active");
        CloseHandle(CreateThread(nullptr, 0, MonitorThread, nullptr, 0, nullptr));
        return 0;
    }
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = instance;
        DisableThreadLibraryCalls(instance);
        CloseHandle(CreateThread(nullptr, 0, InitThread, nullptr, 0, nullptr));
    }
    return TRUE;
}
