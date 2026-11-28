---
status: accepted
---

# Session 0 / 用户态硬件执行边界、原厂冲突无损接管与进程生命周期应用绑定

Windows 的 Session 0 隔离导致 `LocalSystem` 系统服务无法直接操作交互用户会话的桌面色彩 LUT / Magnification 矩阵、Windows 11 精确式触控板（`HKCU` / `SPI_SETTOUCHPADPARAMETERS` / 热键输入）、即时息屏消息与右下角 Windows 原生 Toast 通知；同时本机预装的原厂 `GCUBridge` 服务会自动拉起 `GCUService / OSDTpDetect / SystrayComponent`，若与自研控制台并存会争夺 EC IOCTL 通道并引发双端 FanBoost / OSD 冲突。

我们明确划定两层职责边界：
- **提权服务层（`Mechrevo.Service`，Session 0 `LocalSystem`）**：负责内核 EC 寄存器读写（`\\.\ACPIDriver`）、UEFI NVRAM 变量（独显直连 MUX / CPU 降压 / AC 恢复）、PnP 摄像头启停、开机默认运行模式恢复，以及无损接管期间对原厂自启服务与后台进程的统一接管。
- **用户会话层（`Mechrevo.Console` 与轻量托盘守护 `Mechrevo.TrayOsd`，Session 1）**：负责 Windows 11 精确式触控板开关与状态回读、显示色彩 Gamma / Magnification / WCS ICC 校色、一键息屏、键盘空闲自动熄灯监测、硬件 OSD 浮窗，以及按**进程生命周期**驱动的**应用配置绑定**监听器与右下角**系统原生通知**（高功耗档位优先、尊重运行期手动改档、离电保护联动、进程全退自动还原）。

此外，`Mechrevo.Console` 启动时主动探测冲突的原厂控制台服务与进程并弹窗交由用户选择无损接管或保持原厂；关闭主窗口时二次确认“最小化至系统托盘（关主窗并由轻量托盘助手后台守护）”或“彻底退出全部进程”，并支持记住偏好与一键开机自启（同步屏蔽原厂自启项且不卸载任何原厂文件）。

## Considered Options

- **将触控板、屏幕色彩与应用监听全部塞入 `Mechrevo.Service`**：架构看似集中，但在 Windows Session 0 下 `SetDeviceGammaRamp`、`Magnification.dll`、`PrecisionTouchPad` 与用户级 Toast 均会静默失败，被迫引入脆弱的跨会话令牌注入。
- **单进程管理员提权常驻托盘**：免去 IPC，但关闭窗口仍占用 ~80–120 MB WinUI 内存，且每次手动启动触发 UAC 弹窗。
- **窗口焦点驱动（`EVENT_SYSTEM_FOREGROUND`）应用绑定**：玩游戏期间临时 `Alt+Tab` 切去聊天或浏览器会立即降档并反复弹通知，体验割裂，因此修订为进程生命周期驱动。

## Consequences

- `ConsoleBackendClient` 与 `Mechrevo.TrayOsd` 必须将用户态硬件操作（触控板、显示色彩、息屏、空闲监测、应用绑定、Windows 原生通知）固定留在 Session 1 执行，仅将 EC / UEFI / Camera PnP 通过 Named Pipe 委派给 `Mechrevo.Service`（并在未接管时优雅降级本地直通且诚实反馈权限限制）。
- 所有涉及原厂停用/恢复与开机自启屏蔽的提权操作集中在统一无损接管工具脚本中执行，确保任何时候均可一键 100% 还原原厂控制台。
