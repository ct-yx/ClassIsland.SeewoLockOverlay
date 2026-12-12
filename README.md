# ClassIsland.SeewoLockOverlay

把 ClassIsland 主界面覆盖到希沃管家全屏锁屏之上的插件。

## 为什么不用「抢置顶」

两个窗口都在 `ZBID_DESKTOP` 的 topmost 组里时，**谁最后调用 `SetWindowPos` 谁在上面**。
双方互相抢就是持续拉锯，每次被盖住的那几十毫秒就是肉眼看到的闪烁；
而且 `SetWindowPos` 即使位置没变也会触发 z 序重排和重绘，高频调用本身就在制造闪烁。

所以这里不抢。做法是反过来：**让锁屏窗口不再是 topmost**，主界面自然就在上面。

## 架构

```
ClassIsland（用户会话，标准权限）
  └ SeewoLockOverlay 插件
      ├ 每秒检测希沃锁屏窗口
      ├ 进入覆盖时给主界面提一次 topmost（之后不再动）
      └ 通过命名管道通知 helper

SeewoLockOverlay.Helper（同一用户会话，SYSTEM 权限）
  ├ SetWinEventHook 订阅 SHOW / HIDE / REORDER
  ├ 锁屏窗口每次试图置顶，立刻把它踢回 HWND_NOTOPMOST
  └ 插件关闭时恢复原状
```

主界面全程只动一次，闪烁源不存在。

## 为什么是 SYSTEM 而不是内核驱动

内核驱动在 64 位 Windows 上必须由微软签名（Win10 1607 起），自签名只能靠
`testsigning on`，而它要求关掉 Secure Boot；即使加载成功，改 win32k 内部结构会被
PatchGuard 判 `CRITICAL_STRUCTURE_CORRUPTION` 直接蓝屏。

而驱动能解决的唯一问题是「绕过 UIPI 去操作别的进程窗口」，这一层用 SYSTEM 权限就够了。
SYSTEM 通过**计划任务**（`/ru SYSTEM`）获得，不是 Windows 服务 ——
服务跑在 Session 0，看不见用户桌面的窗口。

## 安装

1. 从 Actions 的 `cipx` artifact 下载，丢进 ClassIsland 插件目录；
2. 打开 设置 → 希沃锁屏覆盖 → 后台服务 → **安装并启动**（会弹一次 UAC）；
3. 之后开机随登录自动启动，不再需要提权。

## 压制方式

| 方式 | 效果 |
|---|---|
| 踢出置顶（默认） | 锁屏仍然显示，只是压不住主界面 |
| 隐藏锁屏 | 直接把锁屏窗口藏掉，最彻底 |

## 已知限制

- 多显示器：希沃为每屏创建一个锁屏窗口，主界面只在「窗口停靠显示器」那屏上。
- 只在 Windows 上生效。
- 覆盖层只做展示，键盘仍被希沃的钩子拦截。
- helper 崩溃或被结束时，锁屏窗口会恢复原来的置顶状态，不会留下副作用。
