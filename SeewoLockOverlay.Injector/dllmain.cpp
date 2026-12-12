// SeewoLockOverlay.Injector
//
// 注入到目标进程，把它的"控制台面"能力逐条拆掉。
//
// 设计前提：
//   目标进程由 guard 模块拉起（BootConfig.json 里 needGuard 为 true），
//   杀掉必然被重新拉起。所以不去杀它，而是让它活着、但什么也做不了。
//   注入模块常驻进程内，进程重启后由 helper 重新注入，状态从共享内存读回，
//   外部不需要重新下发。
//
// 控制位（共享内存 Local\ClassIslandSeewoControl，DWORD）：
//   bit0  隐藏顶层窗口
//   bit1  解除输入拦截（不挂低级钩子、不阻断输入）
//   bit2  禁止置顶
//
// 逐条拆掉的能力：
//   1. 置顶   —— SetWindowPos / SetWindowLongPtrW / WM_WINDOWPOSCHANGING
//   2. 显示   —— ShowWindow / WM_SHOWWINDOW
//   3. 键盘   —— SetWindowsHookExW 的 WH_KEYBOARD_LL
//   4. 鼠标   —— SetWindowsHookExW 的 WH_MOUSE_LL
//   5. 阻断   —— BlockInput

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
    using SetWindowsHookExW_t = HHOOK(WINAPI*)(int, HOOKPROC, HINSTANCE, DWORD);
    using BlockInput_t = BOOL(WINAPI*)(BOOL);

    CreateWindowExW_t g_createWindowExW = nullptr;
    SetWindowPos_t g_setWindowPos = nullptr;
    SetWindowLongPtrW_t g_setWindowLongPtrW = nullptr;
    SetWindowsHookExW_t g_setWindowsHookExW = nullptr;
    BlockInput_t g_blockInput = nullptr;

    constexpr wchar_t kControlName[] = L"Local\\ClassIslandSeewoControl";

    constexpr DWORD kFlagHide = 0x01;
    constexpr DWORD kFlagDisarm = 0x02;
    constexpr DWORD kFlagNoTopmost = 0x04;

    constexpr int kWhKeyboardLl = 13;
    constexpr int kWhMouseLl = 14;

    std::mutex g_mutex;
    std::unordered_map<HWND, WNDPROC> g_origProcs;

    HANDLE g_controlMap = nullptr;
    DWORD* g_controlView = nullptr;
    DWORD g_nextOpenAttempt = 0;

    void Log(const char* text)
    {
        wchar_t path[MAX_PATH];
        if (GetTempPathW(MAX_PATH, path) == 0)
        {
            return;
        }

        wcscat_s(path, L"SeewoLockOverlay.Injector.log");

        const HANDLE file = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ,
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

    /// 读控制位。映射被重建过就重新打开。
    /// 打不开时退避 1 秒，避免 helper 还没起来时每条窗口消息都去试一次。
    DWORD Flags()
    {
        if (g_controlView == nullptr)
        {
            const DWORD now = GetTickCount();
            if (now < g_nextOpenAttempt)
            {
                return 0;
            }

            if (g_controlMap == nullptr)
            {
                g_controlMap = OpenFileMappingW(FILE_MAP_READ, FALSE, kControlName);
            }

            if (g_controlMap == nullptr)
            {
                g_nextOpenAttempt = now + 1000;
                return 0;
            }

            g_controlView = static_cast<DWORD*>(
                MapViewOfFile(g_controlMap, FILE_MAP_READ, 0, 0, sizeof(DWORD)));

            if (g_controlView == nullptr)
            {
                CloseHandle(g_controlMap);
                g_controlMap = nullptr;
                g_nextOpenAttempt = GetTickCount() + 1000;
                return 0;
            }
        }

        return *g_controlView;
    }

    bool Has(DWORD flag) { return (Flags() & flag) != 0; }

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

        // 先让原过程（含第三方子类化）把话说完，再覆盖它写下的值
        if (msg == WM_WINDOWPOSCHANGING && lParam != 0 && Has(kFlagNoTopmost))
        {
            auto* pos = reinterpret_cast<WINDOWPOS*>(lParam);
            if (pos->hwndInsertAfter == HWND_TOPMOST)
            {
                pos->hwndInsertAfter = HWND_NOTOPMOST;
            }
        }

        if (msg == WM_SHOWWINDOW && wParam != FALSE && Has(kFlagHide))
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
        // 创建时就把置顶位摘掉，窗口一出生就没有抢层级的资格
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
        if (cmd != SW_HIDE && Has(kFlagHide))
        {
            cmd = SW_HIDE;
        }

        return ShowWindow(hwnd, cmd);
    }

    LONG_PTR WINAPI Hook_SetWindowLongPtrW(HWND hwnd, int index, LONG_PTR value)
    {
        if (index == GWL_EXSTYLE && Has(kFlagNoTopmost))
        {
            value &= ~static_cast<LONG_PTR>(WS_EX_TOPMOST);
        }

        return g_setWindowLongPtrW(hwnd, index, value);
    }

    /// 低级钩子一律不挂：键盘、鼠标不再被目标进程截走。
    HHOOK WINAPI Hook_SetWindowsHookExW(int idHook, HOOKPROC proc, HINSTANCE module, DWORD threadId)
    {
        if (Has(kFlagDisarm) && (idHook == kWhKeyboardLl || idHook == kWhMouseLl))
        {
            return nullptr;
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

    void ApplyHideToExisting(bool hide)
    {
        EnumWindows([](HWND hwnd, LPARAM param) -> BOOL
        {
            if (*reinterpret_cast<const bool*>(param) && IsWindowVisible(hwnd))
            {
                ShowWindow(hwnd, SW_HIDE);
            }

            return TRUE;
        }, reinterpret_cast<LPARAM>(&hide));
    }

    DWORD WINAPI InitThread(LPVOID)
    {
        EnumWindows([](HWND hwnd, LPARAM) -> BOOL
        {
            Attach(hwnd);
            return TRUE;
        }, 0);

        // 注入发生在窗口创建之后时，这里补一刀
        ApplyHideToExisting(Has(kFlagHide));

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

        MH_CreateHook(reinterpret_cast<LPVOID>(GetProcAddress(user32, "SetWindowsHookExW")),
                      reinterpret_cast<LPVOID>(&Hook_SetWindowsHookExW),
                      reinterpret_cast<LPVOID*>(&g_setWindowsHookExW));

        MH_CreateHook(reinterpret_cast<LPVOID>(GetProcAddress(user32, "BlockInput")),
                      reinterpret_cast<LPVOID>(&Hook_BlockInput),
                      reinterpret_cast<LPVOID*>(&g_blockInput));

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
