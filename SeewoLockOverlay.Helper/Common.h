#pragma once

#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0601
#endif
#ifndef WINVER
#define WINVER 0x0601
#endif

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef _CRT_SECURE_NO_WARNINGS
#define _CRT_SECURE_NO_WARNINGS
#endif

#include <windows.h>
#include <tlhelp32.h>
#include <string>
#include <vector>
#include <mutex>
#include <atomic>
#include <thread>
#include <iterator>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <cwchar>

// 注入模块和 helper 必须使用同一份控制块布局。
struct ControlBlock
{
    volatile LONG flags;
    volatile LONG heartbeat;
    // DLL 写入：表明已挂接、Hook 链状态或内部 7ms 回退状态。
    volatile LONG dllStatus;
    volatile LONG reserved;
};

constexpr wchar_t kControlMapName[] = L"Local\\ClassIslandSeewoControlV2";
constexpr wchar_t kPipeName[] = L"\\\\.\\pipe\\ClassIsland.SeewoLockOverlay";

constexpr LONG kFlagHide = 0x01;
constexpr LONG kFlagDisarm = 0x02;
constexpr LONG kFlagNoTopmost = 0x04;

constexpr LONG kDllStatusAttached = 0x01;
constexpr LONG kDllStatusHooksOk = 0x02;
constexpr LONG kDllStatusFallback = 0x04;

// helper 每 100ms 刷新一次心跳；超过这个时间 DLL 就按未启用处理。
constexpr DWORD kHeartbeatTimeoutMs = 1500;

enum class SuppressMode
{
    Hide,
    Untopmost
};

std::wstring GetExePath();
std::wstring GetExeDirectory();
std::wstring GetProcessImagePath(DWORD pid);
std::wstring GetProcessBaseName(DWORD pid);
bool IsProcessAlive(DWORD pid);
bool IsSameProcessName(const std::wstring& name, const wchar_t* expected);
void Log(const char* format, ...);
