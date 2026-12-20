# ClassIsland.SeewoLockOverlay

> ## 免责声明
>
> 本项目**仅供学习与技术交流**使用，目的是研究 Windows 窗口层级、进程间通信与原生代码注入等桌面开发技术。
>
> - 请勿将本项目用于违反所在学校、单位规章制度或当地法律法规的用途；
> - 使用本项目产生的一切后果由使用者自行承担，作者不承担任何责任；
> - 本项目不提供任何形式的担保，可能随时停止维护；
> - 如果你不是出于学习目的使用，请立即停止并删除所有相关文件。
>
> 下载或使用即表示你已阅读并同意上述内容。

把 ClassIsland 主界面覆盖到希沃管家全屏锁屏之上的插件。

## 为什么不用「抢置顶」

两个窗口都在 `ZBID_DESKTOP` 的 topmost 组里时，**谁最后调用 `SetWindowPos` 谁在上面**。
双方互相抢就是持续拉锯，每次被盖住的那几十毫秒就是肉眼看到的闪烁；
而且 `SetWindowPos` 即使位置没变也会触发 z 序重排和重绘，高频调用本身就在制造闪烁。

所以这里不抢：主界面只在进入时提升一次，之后不再参与层级竞争。

## 架构

```
ClassIsland（用户会话，.NET 8，宿主提供运行时）
  └ SeewoLockOverlay 插件（C#）
      ├ 每秒检测希沃锁屏窗口
      ├ 原生链路正常时只在进入覆盖时给主界面提一次 topmost
      ├ helper 不可用 / 注入失败时启用插件内部 1.0 式主窗口置顶兜底
      └ 通过命名管道串行下发 ENABLE / MODE / DISABLE，并轮询原生链路健康状态

SeewoLockOverlay.Helper（x86 原生 C++，无 .NET 依赖）
  ├ Session 0 启动器 → 切换 SYSTEM 令牌到活动用户会话的 worker
  ├ 只向拥有 Electron 顶层窗口的 x86 目标主进程注入 x86 DLL
  └ 共享内存控制位 + 100ms 心跳，不直接操作目标窗口

SeewoLockOverlay.Injector.dll（x86 原生 C++，MinHook 静态编译）
  ├ 主链路：CreateWindowExW 子类化 + SetWindowPos / SetWindowLong / ShowWindow Hook
  ├ SetWindowsHookExW / BlockInput Hook（仅 Hide 模式解除输入拦截）
  ├ 内部回退：仅当 Hook 链不可用时，才在目标进程内以 7ms 循环直接调整目标窗口
  └ 监控共享内存心跳；DISABLE / 退出 / 心跳失效时恢复自己隐藏的窗口
```

原生链路正常时主界面只在进入时提升一次，不参与拉锯；只有 helper、注入和 DLL Hook
全部不可用时，才退回 1.0 式插件内部定时置顶，保证课表仍能显示。

## 为什么是 SYSTEM 而不是内核驱动

内核驱动在 64 位 Windows 上必须由微软签名（Win10 1607 起），自签名只能靠
`testsigning on`，而它要求关掉 Secure Boot；即使加载成功，改 win32k 内部结构会被
PatchGuard 判 `CRITICAL_STRUCTURE_CORRUPTION` 直接蓝屏。

而驱动能解决的唯一问题是「绕过 UIPI 去操作别的进程窗口」，这一层用 SYSTEM 权限就够了。
SYSTEM 通过**计划任务**（`/ru SYSTEM`）获得，任务本身在 Session 0 启动，
helper 再把 SYSTEM worker 拉起到活动控制台会话，因此能操作桌面窗口并与目标进程共享
Session 1 的 `Local\` 命名对象。

## 安装

1. 从 Actions 的 `cipx` artifact 下载，丢进 ClassIsland 插件目录；
2. 打开 设置 → 希沃锁屏覆盖 → 后台服务 → **安装并启动**（会弹一次 UAC）；
3. 之后开机随登录自动启动，不再需要提权。

## 显示策略

| 策略 | 说明 |
|---|---|
| 优先显示课表（默认） | 目标窗口保留可见，清除其置顶，让课表浮在其上 |
| 隐藏界面 | 隐藏目标全屏窗口并解除输入拦截，课表可见 |

## 已知限制

- 多显示器：希沃为每屏创建一个锁屏窗口，主界面只在「窗口停靠显示器」那屏上。
- 只在 Windows 上生效。
- 覆盖层只做展示，键盘仍被希沃的钩子拦截（隐藏界面模式除外）。
- helper 崩溃或被结束时，心跳超时后目标窗口会恢复原状，不会留下副作用。
