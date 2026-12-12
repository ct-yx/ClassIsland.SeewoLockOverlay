// SeewoLockOverlay.Injector
//
// 注入到目标进程，把"窗口置顶"这件事从源头掐掉。
//
// 为什么是窗口过程而不是只 hook SetWindowPos：
//   Chromium 的 HWNDMessageHandler 在 always_on_top_ 为真时，会在
//   WM_WINDOWPOSCHANGING 里把 hwndInsertAfter 强行改回 HWND_TOPMOST。
//   所以光在 SetWindowPos 入口做降级，消息一进窗口过程又被抬回去。
//   这里在窗口过程返回之后修正 hwndInsertAfter —— 最后写入的值才是生效的值，
//   于是目标进程自身的置顶逻辑、以及任何第三方子类化（windowHookFfi.dll）都拦不住。
//
// 三道防线：
//   1. CreateWindowExW 之后套一层窗口过程，改 WM_WINDOWPOSCHANGING
//   2. hook SetWindowPos，入口处降级 HWND_TOPMOST
//   3. hook SetWindowLongPtrW，禁止把 WS_EX_TOPMOST 写进扩展样式

#include <windows.h>
#include <unordered_map>
#include <mutex>

#include "minhook/include/MinHook.h"

namespace
{
    using CreateWindowExW_t = HWND(WINAPI*)(DWORD, LPCWSTR, LPCWSTR, DWORD,
                                            int, int, int, int, HWND, HMENU, HINSTANCE, LPVOID);
    using SetWindowPos_t = BOOL(WINAPI*)(HWND, HWND, int, int, int, int, UINT);
    using SetWindowLongPtrW_t = LONG_PTR(WINAPI*)(HWND, int, LONG_PTR);

    CreateWindowExW_t g_createWindowExW = nullptr;
    SetWindowPos_t g_setWindowPos = nullptr;
    SetWindowLongPtrW_t g_setWindowLongPtrW = nullptr;

    std::mutex g_mutex;
    std::unordered_map<HWND, WNDPROC> g_origProcs;

    // 隐藏模式开关：helper 在目标会话里创建/重置这个事件，
    // 注入模块只负责读。进程被 guard 重新拉起时，事件还在，
    // 新进程注入后立刻沿用同一状态，不需要外部再下发一次。
    constexpr wchar_t kHideEventName[] = L"Local\\ClassIslandSeewoHide";

    bool IsHideMode()
    {
        const HANDLE handle = OpenEventW(SYNCHRONIZE, FALSE, kHideEventName);
        if (handle == nullptr)
        {
            return false;
        }

        const bool signaled = WaitForSingleObject(handle, 0) == WAIT_OBJECT_0;
        CloseHandle(handle);
        return signaled;
    }

    void Log(const char* text)
    {
        wchar_t path[MAX_PATH];
        if (GetTempPathW(MAX_PATH, path) == 0)
        {
            return;
        }

        wcscat_s(path, L"SeewoLockOverlay.Injector.log");

        HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ,
                                  nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE)
        {
            return;
        }

        DWORD written = 0;
        WriteFile(file, text, static_cast<DWORD>(strlen(text)), &written, nullptr);
        WriteFile(file, "\r\n", 2, &written, nullptr);
        CloseHandle(file);
    }

    /// 窗口过程：先交给原过程（含第三方子类化），再修正 z 序请求。
    LRESULT CALLBACK GuardProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
    {
        WNDPROC original = nullptr;
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            auto it = g_origProcs.find(hwnd);
            if (it != g_origProcs.end())
            {
                original = it->second;
            }
        }

        if (original == nullptr)
        {
            return DefWindowProcW(hwnd, msg, wParam, lParam);
        }

        const LRESULT result = CallWindowProcW(original, hwnd, msg, wParam, lParam);

        if (msg == WM_WINDOWPOSCHANGING && lParam != 0)
        {
            auto* pos = reinterpret_cast<WINDOWPOS*>(lParam);
            if (pos->hwndInsertAfter == HWND_TOPMOST)
            {
                pos->hwndInsertAfter = HWND_NOTOPMOST;
            }
        }

        // 隐藏模式：不管谁把窗口 show 出来，这里都按回去。
        // 走窗口消息而不是外部轮询，所以 guard 把进程重新拉起来也照样生效。
        if (IsHideMode() && IsWindowVisible(hwnd))
        {
            ShowWindow(hwnd, SW_HIDE);
        }

        if (msg == WM_NCDESTROY)
        {
            std::lock_guard<std::mutex> lock(g_mutex);
            g_origProcs.erase(hwnd);
        }

        return result;
    }

    void Attach(HWND hwnd)
    {
        if (hwnd == nullptr || !IsWindow(hwnd))
        {
            return;
        }

        // 只管顶层窗口，子控件不参与 z 序竞争
        if ((GetWindowLongPtrW(hwnd, GWL_STYLE) & WS_CHILD) != 0)
        {
            return;
        }

        std::lock_guard<std::mutex> lock(g_mutex);
        if (g_origProcs.find(hwnd) != g_origProcs.end())
        {
            return;
        }

        const auto original = reinterpret_cast<WNDPROC>(
            SetWindowLongPtrW(hwnd, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(GuardProc)));

        if (original != nullptr && original != GuardProc)
        {
            g_origProcs[hwnd] = original;
        }
    }

    HWND WINAPI Hook_CreateWindowExW(DWORD exStyle, LPCWSTR className, LPCWSTR windowName,
                                     DWORD style, int x, int y, int width, int height,
                                     HWND parent, HMENU menu, HINSTANCE instance, LPVOID param)
    {
        const HWND hwnd = g_createWindowExW(exStyle, className, windowName, style,
                                            x, y, width, height, parent, menu, instance, param);
        Attach(hwnd);
        return hwnd;
    }

    BOOL WINAPI Hook_SetWindowPos(HWND hwnd, HWND insertAfter, int x, int y, int cx, int cy, UINT flags)
    {
        if (insertAfter == HWND_TOPMOST)
        {
            insertAfter = HWND_NOTOPMOST;
        }

        return g_setWindowPos(hwnd, insertAfter, x, y, cx, cy, flags);
    }

    LONG_PTR WINAPI Hook_SetWindowLongPtrW(HWND hwnd, int index, LONG_PTR value)
    {
        if (index == GWL_EXSTYLE)
        {
            value &= ~static_cast<LONG_PTR>(WS_EX_TOPMOST);
        }

        return g_setWindowLongPtrW(hwnd, index, value);
    }

    DWORD WINAPI InitThread(LPVOID)
    {
        // 已经存在的顶层窗口也补上，覆盖注入前就创建好的那些
        const bool hideMode = IsHideMode();

        EnumWindows([](HWND hwnd, LPARAM param) -> BOOL
        {
            Attach(hwnd);

            // 注入发生在窗口创建之后时，这里补一刀
            if (*reinterpret_cast<const bool*>(param) && IsWindowVisible(hwnd))
            {
                ShowWindow(hwnd, SW_HIDE);
            }

            return TRUE;
        }, reinterpret_cast<LPARAM>(&hideMode));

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

        MH_CreateHook(reinterpret_cast<LPVOID>(GetProcAddress(user32, "CreateWindowExW")),
                      reinterpret_cast<LPVOID>(&Hook_CreateWindowExW),
                      reinterpret_cast<LPVOID*>(&g_createWindowExW));

        MH_CreateHook(reinterpret_cast<LPVOID>(GetProcAddress(user32, "SetWindowPos")),
                      reinterpret_cast<LPVOID>(&Hook_SetWindowPos),
                      reinterpret_cast<LPVOID*>(&g_setWindowPos));

        MH_CreateHook(reinterpret_cast<LPVOID>(GetProcAddress(user32, "SetWindowLongPtrW")),
                      reinterpret_cast<LPVOID>(&Hook_SetWindowLongPtrW),
                      reinterpret_cast<LPVOID*>(&g_setWindowLongPtrW));

        const MH_STATUS status = MH_EnableHook(MH_ALL_HOOKS);
        Log(status == MH_OK ? "hooks enabled" : "MH_EnableHook failed");

        return 0;
    }
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(instance);
        // 不能在 DllMain 里做 hook：会撞 loader lock
        CloseHandle(CreateThread(nullptr, 0, InitThread, nullptr, 0, nullptr));
    }

    return TRUE;
}
