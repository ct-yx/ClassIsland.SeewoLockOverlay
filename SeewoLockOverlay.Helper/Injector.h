#pragma once

#include "Common.h"

// 由 x86 helper 直接向 x86 目标进程注入原生 DLL。
// 成功返回 true，并校验远程线程返回值和目标模块列表。
bool InjectDll(DWORD pid, const std::wstring& dllPath, std::wstring& error);
