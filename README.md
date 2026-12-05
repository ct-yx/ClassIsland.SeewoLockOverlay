# ClassIsland.SeewoLockOverlay

把 ClassIsland 主界面覆盖到希沃管家全屏锁屏之上的插件。

## 原理

希沃管家的锁屏界面是 `SeewoServiceAssistant` 里的 Electron 窗口，调用 `setAlwaysOnTop(true, "screen-saver")` 后由一个顶层队列**每秒**重新置顶一次。

ClassIsland 主界面本身已经是一块全屏透明、鼠标穿透的覆盖窗口（`WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE`），只是没有一直压在最上面。

插件做的事：

1. 每秒枚举窗口，找 `SeewoServiceAssistant` 的全屏可见窗口；
2. 命中后调用主界面的 `AcquireTopmostLock`，并每 50ms 执行一次 `SetWindowPos(HWND_TOPMOST)`；
3. 锁屏消失后释放锁，恢复鼠标淡出设置。

50ms 对 1s，稳定压在锁屏之上。

`AcquireTopmostLock` 会置上 `IsNotificationWindowExplicitShowed`，主界面的 `ExplicitShowed` 伪类因此生效，自动跳过 `HideOnFullscreen`、隐藏规则等所有隐藏判定 —— 这就是点击后主界面不会消失的原因。

## 安装

从 Actions 的 `cipx` artifact 下载，丢进 ClassIsland 插件目录即可。

## 已知限制

- 多显示器：希沃为每个屏创建一个锁屏窗口，主界面只在「窗口停靠显示器」那一个屏上，其他屏不会被覆盖。
- 只在 Windows 上生效。
- 覆盖层只做展示，键盘仍被希沃的钩子拦截。
- 需要 ClassIsland 主界面本身可见（设置 → 显示主界面）。
