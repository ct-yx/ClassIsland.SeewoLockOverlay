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

## 压制层级

1. **主链路（DLL Hook）**：注入到希沃 x86 主进程的 `SeewoLockOverlay.Injector.dll` 通过 MinHook + 窗口子类化，从源头拦截窗口显示、置顶和输入钩子。
2. **最终兜底（插件进程内 7ms 主窗口置顶）**：进入覆盖后立即在 ClassIsland 插件进程内部每 7ms 把**自己的主窗口**重新提回 topmost，直到 helper、注入和 DLL Hook 链全部就绪。只操作自身窗口，不依赖外部进程，也不受跨进程 UIPI 影响。

外部 helper 不参与窗口压制，只负责以 SYSTEM 身份注入 DLL、维护共享内存控制位与 100ms 心跳。

## 架构

```
ClassIsland（用户会话，.NET 8，宿主提供运行时）
  └ SeewoLockOverlay 插件（C#）
      ├ 每秒检测希沃锁屏窗口
      ├ 进入覆盖时先启动插件内 7ms 主窗口置顶兜底
      ├ 通过命名管道串行下发 ENABLE / DISABLE，并轮询原生链路健康状态
      └ helper、注入和 DLL Hook 就绪后停止兜底；链路未就绪时持续保护主窗口

SeewoLockOverlay.Helper（x86 原生 C++，无 .NET 依赖）
  ├ Session 0 启动器 → 切换 SYSTEM 令牌到活动用户会话的 worker
  ├ 只向拥有 Electron 顶层窗口的 x86 目标主进程注入 x86 DLL
  └ 共享内存控制位 + 100ms 心跳，不直接操作目标窗口

SeewoLockOverlay.Injector.dll（x86 原生 C++，MinHook 静态编译）
  ├ CreateWindowExW 子类化 + SetWindowPos / SetWindowLong / ShowWindow Hook
  ├ SetWindowsHookExW / BlockInput Hook（仅 Hide 模式解除输入拦截）
  ├ 上报 Hook 链是否就绪（hookOk）；Hook 链不可用时由插件内兜底接管
  └ 监控共享内存心跳；DISABLE / 退出 / 心跳失效时恢复自己隐藏的窗口
```

## 安装

1. 从 [Releases](https://github.com/ct-yx/ClassIsland.SeewoLockOverlay/releases) 下载最新的 `SeewoLockOverlay.cipx`；
2. 在 ClassIsland 的插件管理中导入该 `.cipx`（或按宿主支持的插件安装方式安装）；
3. 打开 设置 → 希沃锁屏覆盖 → 后台服务 → **安装并启动**（会弹一次 UAC 授权）；
4. 之后随登录自动启动 helper，日常使用不再需要手动提权。

## 配置

设置页位于 **设置 → 希沃锁屏覆盖**：

| 配置项 | 默认值 | 说明 |
|---|---|---|
| 显示策略：优先显示课表 | 默认 | 清除希沃锁屏窗口的置顶，让课表显示在其上方 |
| 显示策略：隐藏界面 | 关闭 | 隐藏希沃全屏锁屏窗口并解除输入拦截 |

配置文件为宿主分配给该插件的配置目录下的 `settings.json`，字段对应关系：

```json
{
  "HideLockScreen": false
}
```

- `HideLockScreen`：`false` 为优先显示课表（默认），`true` 为隐藏界面；
- 修改显示策略后需要重启 ClassIsland，新的注入模式会在宿主启动时初始化。

## 显示策略

| 策略 | 说明 |
|---|---|
| 优先显示课表（默认） | 目标窗口保留可见，清除其置顶，让课表浮在其上 |
| 隐藏界面 | 隐藏目标全屏窗口并解除输入拦截，课表可见 |

## 已知限制

- 多显示器：希沃为每屏创建一个锁屏窗口，主界面只在「窗口停靠显示器」那屏上。
- 只在 Windows 上生效。
- 覆盖层只做展示，键盘仍被希沃的钩子拦截（隐藏界面模式除外）。
- 插件内 7ms 兜底只负责把 ClassIsland 自己的主窗口重新提回置顶，不直接修改希沃窗口的显示或隐藏状态；原生链路就绪或退出覆盖时自动停止。
- helper 崩溃或被结束时，DLL 心跳超时后会自动恢复它隐藏的窗口。
- helper 由 SYSTEM 计划任务启动 supervisor，supervisor 会在 worker 退出或活动会话切换时重新拉起 worker；这属于进程存活守护，不等同于防止更高权限程序对 helper 做反向 Hook。
