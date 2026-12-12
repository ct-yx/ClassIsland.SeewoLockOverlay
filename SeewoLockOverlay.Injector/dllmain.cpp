// SeewoLockOverlay.Injector
//
// 注入到目标进程，把它的"控制台面"能力逐条拆掉，同时保持它自身的行为完全正常。
//
// 设计前提：
//   目标进程由 guard 模块拉起（BootConfig.json 里 needGuard 为 true），
//   杀掉必然被重新拉起。所以不杀它，让它活着、但什么也做不了。
//   注入模块常驻进程内，进程重启后由 helper 重新注入，状态从共享内存读回。
//
// 稳定性约束（任何一条不满足都会让主程序崩）：
//   1. 所有 hook 必须调用保存下来的原函数，绝不能调用同名 API —— 否则无限递归；
//   2. 窗口过程里不能持锁回调原过程 —— 原过程可能同步发消息造成重入死锁，
//      原过程指针一律用窗口属性存放；
//   3. 共享内存读不到就当作全 0，任何失败路径都要能安全返回。
//
// 控制位（共享内存 Local\ClassIslandSeewoControl，DWORD）：
//   bit0  隐藏顶层窗口
//   bit1  解除输入拦截
//   bit2  禁止置顶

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
    using ShowWindow_t = BOOL(WINAPI*)(HWND, int);
    using SetWindowsHookExW_t = HHOOK(WINAPI*)(int, HOOKPROC, HINSTANCE, DWORD);
    using BlockInput_t = BOOL(WINAPI*)(BOOL);

    CreateWindowExW_t g_createWindowExW = nullptr;
    SetWindowPos_t g_setWindowPos = nullptr;
    SetWindowLongPtrW_t g_setWindowLongPtrW = nullptr;
    ShowWindow_t g_showWindow = nullptr;
    SetWindowsHookExW_t g_setWindowsHookExW = nullptr;
    BlockInput_t g_blockInput = nullptr;

    constexpr wchar_t kControlName[] = L"Local\\ClassIslandSeewoControl";
    constexpr wchar_t kOrigProcProp[] = L"CiSeewoOrigProc";

    constexpr DWORD kFlagHide = 0x01;
    constexpr DWORD kFlagDisarm = 0x02;
    constexpr DWORD kFlagNoTopmost = 0x04;

    constexpr int kWhKeyboardLl = 13;
    constexpr int kWhMouseLl = 14;

    std::mutex g_attachMutex;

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

    /// 读控制位。任何失败都返回 0（等于不干预），绝不让调用方拿到坏指针。
    DWORD Flags()
    {
        if (g_controlView != nullptr)
        {
            return *g_controlView;
        }

        const DWORD now = GetTickCount();
        if (now < g_nextOpenAttempt)
        {
            return 0;
        }

        if (g_controlMap == nullptr)
        {
            g_controlMap = OpenFileMappingW(FILE_MAP_READ, FALSE, kControlName);
            if (g_controlMap == nullptr)
            {
                g_nextOpenAttempt = now + 1000;
                return 0;
            }
        }

        g_controlView = static_cast<DWORD*>(
            MapViewOfFile(g_controlMap, FILE_MAP_READ, 0, 0, sizeof(DWORD)));

        if (g_controlView == nullptr)
        {
            CloseHandle(g_controlMap);
            g_controlMap = nullptr;
            g_nextOpenAttempt = now + 1000;
            return 0;
        }

        return *g_controlView;
    }

    bool Has(DWORD flag) { return (Flags() & flag) != 0; }

    /// 只处理铺满整块显示器的顶层窗口。
    /// 不加这个过滤，目标进程自己的设置页、托盘菜单、通知气泡都会被一起藏掉，
    /// 从外部看就是"希沃坏了"。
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

    LRESULT CALLBACK GuardProc(HWND hwnd, UINT msg, WPARAM wParam, LPARAM lParam)
    {
        // 原过程指针存在窗口属性里，读它不需要锁，
        // 也就不会出现"持锁回调原过程 → 原过程同步发消息 → 重入死锁"
        const auto original = reinterpret_cast<WNDPROC>(GetPropW(hwnd, kOrigProcProp));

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

        if (msg == WM_SHOWWINDOW && wParam != FALSE && Has(kFlagHide)
            && g_showWindow != nullptr && IsFullscreenTopLevel(hwnd))
        {
            g_showWindow(hwnd, SW_HIDE);
        }

        if (msg == WM_NCDESTROY)
        {
            RemovePropW(hwnd, kOrigProcProp);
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
        if (cmd != SW_HIDE && Has(kFlagHide) && IsFullscreenTopLevel(hwnd))
        {
            cmd = SW_HIDE;
        }

        // 必须走保存下来的原函数，否则这里会递归回自己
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

    /// 低级钩子一律不挂：键盘、鼠标不再被目标进程截走。
    HHOOK WINAPI Hook_SetWindowsHookExW(int idHook, HOOKPROC proc, HINSTANCE module, DWORD threadId)
    {
        if (Has(kFlagDisarm) && (idHook == kWhKeyboardLl || idHook == kWhMouseLl))
        {
            // 返回非空伪句柄：调用方看到"成功"，不会记错误日志，
            // 后续 UnhookWindowsHookEx 失败也无害。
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

    void HideExisting()
    {
        if (g_showWindow == nullptr || !Has(kFlagHide))
        {
            return;
        }

        EnumWindows([](HWND hwnd, LPARAM) -> BOOL
        {
            if (IsWindowVisible(hwnd) && IsFullscreenTopLevel(hwnd))
            {
                g_showWindow(hwnd, SW_HIDE);
            }

            return TRUE;
        }, 0);
    }

    DWORD WINAPI InitThread(LPVOID)
    {
        EnumWindows([](HWND hwnd, LPARAM) -> BOOL
        {
            Attach(hwnd);
            return TRUE;
        }, 0);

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

        const HookSpec specs[] =
        {
            {"CreateWindowExW", reinterpret_cast<LPVOID>(&Hook_CreateWindowExW),
             reinterpret_cast<LPVOID*>(&g_createWindowExW)},
            {"SetWindowPos", reinterpret_cast<LPVOID>(&Hook_SetWindowPos),
             reinterpret_cast<LPVOID*>(&g_setWindowPos)},
            {"SetWindowLongPtrW", reinterpret_cast<LPVOID>(&Hook_SetWindowLongPtrW),
             reinterpret_cast<LPVOID*>(&g_setWindowLongPtrW)},
            {"ShowWindow", reinterpret_cast<LPVOID>(&Hook_ShowWindow),
             reinterpret_cast<LPVOID*>(&g_showWindow)},
            {"SetWindowsHookExW", reinterpret_cast<LPVOID>(&Hook_SetWindowsHookExW),
             reinterpret_cast<LPVOID*>(&g_setWindowsHookExW)},
            {"BlockInput", reinterpret_cast<LPVOID>(&Hook_BlockInput),
             reinterpret_cast<LPVOID*>(&g_blockInput)},
        };

        for (const auto& spec : specs)
        {
            const auto address = GetProcAddress(user32, spec.name);
            if (address == nullptr)
            {
                continue;
            }

            if (MH_CreateHook(reinterpret_cast<LPVOID>(address), spec.detour, spec.target) != MH_OK)
            {
                Log(spec.name);
            }
        }

        const MH_STATUS status = MH_EnableHook(MH_ALL_HOOKS);
        Log(status == MH_OK ? "hooks enabled" : "MH_EnableHook failed");

        // 注入发生在窗口创建之后时，这里补一刀
        HideExisting();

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
