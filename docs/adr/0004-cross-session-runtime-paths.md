---
status: accepted
---

# 采用 `%ProgramData%\MechrevoConsole` 作为跨会话共享运行时数据目录

三体架构中，`Mechrevo.Service` 以 `LocalSystem` 运行在 Session 0，而 `Mechrevo.Console` 与 `Mechrevo.TrayOsd` 运行在交互用户所在的 Session 1，此外提权接管脚本（`Install-Takeover.ps1` / `Restore-OriginalConsole.ps1`）需要在管理会话写入日志并由主程序读取。如果将配置文件放在 `%LOCALAPPDATA%`，Session 0 与 Session 1 会解析到完全不同的用户目录，导致离线回退读取与配置持久化分裂。

我们决定通过统一路径解析层（`ConsolePaths`）将运行时配置与日志默认放在系统级共享目录 `%ProgramData%\MechrevoConsole`（`config/console-state.json`、`logs/takeover.log`、`logs/ui-errors.log`），同时支持通过环境变量 `MECHREVO_CONSOLE_DATA_DIR` 覆盖以适配便携部署或自动化测试；组件可执行文件、图标资源与 `tools/` 脚本则全部基于 `AppContext.BaseDirectory` 与 `$PSScriptRoot` 动态相对定位，彻底消除本机盘符硬编码。

## Considered Options

- **`%LOCALAPPDATA%\MechrevoConsole`**：对普通桌面软件最直观，但在 Session 0 `LocalSystem` 下会指向 `C:\Windows\System32\config\systemprofile\AppData\Local`，与交互用户完全隔离。
- **程序同级目录便携存储（`.\config` / `.\logs`）**：结构简单，但当用户将程序部署在 `C:\Program Files` 等受保护目录时，非管理员运行的主程序与托盘进程会因缺少写权限而失败。

## Consequences

- 同一台机器上的所有本地用户会话与 `LocalSystem` 硬件服务天然共享同一份硬件策略与日志路径。
- 便携场景或单元测试只需设置 `MECHREVO_CONSOLE_DATA_DIR` 即可完全隔离运行时文件，无需修改源码。
