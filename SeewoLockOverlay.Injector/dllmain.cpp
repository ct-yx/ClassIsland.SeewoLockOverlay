// SeewoLockOverlay.Injector
//
// 注入到 x86 目标进程，在控制位有效且心跳新鲜时执行窗口压制。
// helper 停止刷新心跳、写入 0 或退出后，本模块自动停止干预并恢复自己隐藏的窗口。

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
    };

    constexpr wchar_t kControlName[] = L"Local\\ClassIslandSeewoControlV2";
    constexpr wchar_t kOrigProcProp[] = L"CiSeewoOrigProc";
    constexpr DWORD kHeartbeatTimeoutMs = 1500;

    constexpr DWORD kFlagHide = 0x01;
    constexpr DWORD kFlagDisarm = 0x02;
    constexpr DWORD kFlagNoTopmost = 0x04;

    constexpr int kWhKeyboardLl = 13;
    constexpr int kWhMouseLl = 14;

    HMODULE g_module = nullptr;
    std::mutex g_attachMutex;
    std::mutex g_logMutex;
    std::mutex g_controlMutex;
    std::mutex g_hiddenMutex;
    std::atomic<ControlBlock*> g_control{ nullptr };
    std::atomic<DWORD> g_nextOpenAttempt{ 0 };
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

        HANDLE map = OpenFileMappingW(FILE_MAP_READ, FALSE, kControlName);
        if (map == nullptr)
        {
            g_nextOpenAttempt.store(now + 1000, std::memory_order_release);
            return nullptr;
        }

        view = static_cast<ControlBlock*>(MapViewOfFile(map, FILE_MAP_READ, 0, 0, sizeof(ControlBlock)));
        if (view == nullptr)
        {
            CloseHandle(map);
            g_nextOpenAttempt.store(now + 1000, std::memory_order_release);
            return nullptr;
        }

        g_controlMap = map;
        g_control.store(view, std::memory_order_release);
        return view;
    }

    // 心跳不新鲜时返回 0，等同于 helper 已经不在控制。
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

    bool IsFullscreenTopLevel(HWND hwnd)
    {
        if (hwnd == nullptr || !IsWindow(hwnd))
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
            if (IsWindow(hwnd) && g_showWindow != nullptr)
            {
                g_showWindow(hwnd, SW_SHOWNOACTIVATE);
                ++restored;
            }
        }
        return restored;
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
            if (wParam != FALSE && Has(kFlagHide) && g_showWindow != nullptr)
            {
                g_showWindow(hwnd, SW_HIDE);
                RememberHidden(hwnd);
            }
            else if (wParam == FALSE && Has(kFlagHide))
            {
                // helper 也会直接隐藏窗口；收到隐藏通知时一并记账，
                // 这样 helper 异常退出后心跳失效仍能恢复。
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

    BOOL CALLBACK HideExistingProc(HWND hwnd, LPARAM)
    {
        if (IsWindowVisible(hwnd) && IsFullscreenTopLevel(hwnd))
        {
            g_showWindow(hwnd, SW_HIDE);
            RememberHidden(hwnd);
        }
        return TRUE;
    }

    void HideExisting()
    {
        if (g_showWindow == nullptr || !Has(kFlagHide))
        {
            return;
        }

        EnumWindows(HideExistingProc, 0);
    }

    BOOL CALLBACK AttachExistingProc(HWND hwnd, LPARAM)
    {
        Attach(hwnd);
        return TRUE;
    }

    DWORD WINAPI MonitorThread(LPVOID)
    {
        bool wasHide = false;
        while (true)
        {
            const bool hide = Has(kFlagHide);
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
            Sleep(50);
        }
    }

    DWORD WINAPI InitThread(LPVOID)
    {
        EnumWindows(AttachExistingProc, 0);

        if (MH_Initialize() != MH_OK)
        {
            Log("MH_Initialize failed");
            return 0;
        }

        const HMODULE user32 = GetModuleHandleW(L"user32.dll");
        if (user32 == nullptr)
        {
            Log("user32 not found");
            return 0;
        }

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

        for (const auto& spec : specs)
        {
            const auto address = GetProcAddress(user32, spec.name);
            if (address == nullptr)
            {
                Log("hook target not found");
                continue;
            }

            const MH_STATUS createStatus = MH_CreateHook(reinterpret_cast<LPVOID>(address), spec.detour, spec.target);
            if (createStatus != MH_OK)
            {
                Log("MH_CreateHook failed status=%d", static_cast<int>(createStatus));
            }
        }

        const MH_STATUS status = MH_EnableHook(MH_ALL_HOOKS);
        Log(status == MH_OK ? "hooks enabled" : "MH_EnableHook failed");

        HideExisting();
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
