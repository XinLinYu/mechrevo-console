---
status: accepted
---

# 免 UAC 双向运行权交接、Session 1 拓扑持久化缓存与离电自定义护栏对齐

在机械革命蛟龙系列（`JIAOLONG Series-X6xR55xK-B2`，AMD Ryzen 9 8945HX + RTX 5060，原厂 `GamingCenter2 5.56.60.20`）持续实机测试中，暴露出四类影响日常可用性与硬件安全边界的系统问题：

1. **退出或关自启后原厂控制台无限转圈**：`Install-Takeover.ps1` 将原厂 `GCUBridge` 设为 `Disabled` 并将 `MechrevoConsoleService` 设为 `Auto`；此前**彻底退出**仅停止我方进程而未拉起 `GCUBridge`，关闭「开机自启」也仅删除托盘 `Run` 键，既未把 `MechrevoConsoleService` 切为 `Manual`，也未解除 `GCUBridge` 的禁用态，导致退出或重启后原厂 UI 永远无法连接本地 MQTT 桥接服务。
2. **显卡直连状态中途跳回混合输出并突现 BIOS 提示**：`MechrevoConsoleService` 运行在无交互桌面的 Session 0，`EnumDisplayDevicesW` 主屏驱动名为空，只要同时检测到核显与独显就会误判为 `HybridDynamic`；而前端 `ConsoleBackendClient` 仅在冷启动覆写了一次 Session 1 显示拓扑、从未缓存，后续任何 `refreshIcc: false` 的 IPC 返回都会被 Session 0 的误判值覆写；同时冷启动短暂回退非提权本地后端时返回 `UnavailableRetryable`（不展示 BIOS 提示），数秒后自动升级连上 `SYSTEM` 服务转为 `ViewOnly`，造成中途突然冒出“暂不支持软件切换”提示。
3. **离电越权切入自定义模式与风扇曲线协议位偏差**：前端性能页离电保护仅锁定了 6 个功耗/超频滑块，遗漏了温度墙滑块、**风扇曲线表**画布交互、预设按钮与独立温控按钮；后端 `UpdatePerformanceDetailed` 也缺少离电护栏校验；此外写入自定义模式时未按原厂 `MyFanManager_RamFan1p5.SetFanMode` 置位 `EC[1830] bit 7 (0x80)`，且在 `EC[1873]` 误写入 `0x10`（Turbo 位），在离电态被 EC 固件忽略。
4. **跨会话问题定位缺乏时序日志**：仅依赖静态诊断报告难以还原服务交接、MUX 状态跃迁与 EC 读写回验的时序因果。

我们确立以下架构决策：

1. **免 UAC 双向运行权交接与写锁门禁（演进 `ADR-0009` 与 `ADR-0010`）**：
   - 依赖首次**无损接管**已为 `MechrevoConsoleService` 配置的普通用户启停 ACL 与 `SYSTEM` 身份，围绕「开机自启（开/关）× 运行态（运行中/彻底退出）」建立四态无冲突交接矩阵，并以软件内「开机自启」开关为整套服务自启同步的唯一权威入口（Windows「启动应用」仅管理托盘登录项）：
     - **彻底退出（先锁写、再交棒、绝不二次清零）**：进入交接前立即锁住本方全部 EC 写入通道（含休眠唤醒补置 `ApExist`），再清零 `EC[1857] bit 0`、依据 `oem-takeover-snapshot.json` 调整原厂后台服务启动类型并拉起原厂服务，同时在单一墙钟预算内通过只读 `GetExtendedTcpTable` 核对 `GCUBridge` 监听（端口 `13688` 及 PID 归属）并诚实区分「检测到监听（原厂可用性以界面加载为准） / 仅服务已启动 / 启动失败」。交棒后停机时 `StopAsync` 严禁再清一次 `ApExist`；交接失败时必须先停掉已拉起的原厂组件、回滚旧启动类型并读回确认干净后才允许恢复本方写入，状态不明时保持只读安全态。客户端采用大于服务端预算的超时并在超时后按本次 `OperationToken` 核对原事务状态，绝不盲目重试或唤醒服务二次抢占。
     - **关闭/开启开机自启与覆盖安装原子回滚**：变更两套 Windows 服务（`MechrevoConsoleService` 与原厂后台服务）启动类型前先快照旧值、写后逐一读回确认，任一项失败立即回滚并二次核验；`Install-Takeover.ps1` 在修改原厂服务前先原子落盘快照，并在后续新服务启动失败时自动执行 `Invoke-TakeoverRollback` 还原并重启原厂服务；安装程序 `MechrevoConsole.iss` 强制核验接管脚本退出码。
     - **再次打开本控制台**：UI 经 SCM 免 UAC 启动 `MechrevoConsoleService`；服务在完成只读机型兼容校验且确认本机已获准控制后，立即在初始化 EC 之前静默停止原厂服务并清理原厂进程（零 UAC、零阻塞冲突弹窗，仅前端展示轻提示）。
2. **笔记本内屏活动路径核对与显卡状态三元分离**：
   - 优先通过 Win32 `QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS)` 锁定笔记本内置屏幕（`INTERNAL` / `DISPLAYPORT_EMBEDDED` / `LVDS` / `UDI_EMBEDDED`），将路径适配器映射回真实完整显卡型号名再判断独显/核显（严禁仅凭 `VEN_1002` / `VEN_8086` 厂商号猜核显，防止外接屏设主屏或 `Microsoft Basic Display Adapter` 误判混合输出），并在外接屏变化与睡眠唤醒后自动重测。
   - 契约与 UI 将**当前输出（内屏实态）**、**待重启目标**、**软件切换能力**（含冷启动 `ServiceConnecting` 与未接入通道的 `ChannelNotIntegrated`）彻底拆分，未验证蛟龙写入通道前绝不承诺软件可切换。
3. **离电 Fail-Closed 实时供电核验、RAM Fan 1.5 严格回读与部分写入硬件恢复**：
   - 后端性能/模式写入前直查 Win32 `GetSystemPowerStatus` 三态供电（`AcOnline` / `OnBattery` / `Unknown`），离电保护开启时 `OnBattery` 与 `Unknown` 一律拦截，且覆盖 `GpuTempLimitC`、温度墙、功耗/超频、风扇曲线与独立温控按钮。
   - `PerformanceEngine` 对齐原厂 `MyFanManager_RamFan1p5.SetFanMode`：自定义模式激活回验严格要求 `EC[1830] bit 7 == 1`、`EC[1857] bit 0 (ApExist) == 1`、`EC[1873]` 基准位与曲线抽样点同时匹配（废除 `EC[1830] || EC[1798]` 宽松 `OR`）；写入或回验失败时绝不将请求曲线/模式落盘或留存内存态，优先将 EC 回滚恢复至上一次核验状态并二次确认，若恢复亦无法确认则将性能域标为「硬件状态未确认」防止旧 UI 冒充实态。
4. **跨会话去敏结构化运行日志**：
   - 在 `%ProgramData%\MechrevoConsole\logs\runtime.log` 引入跨进程互斥锁保护的 2 MB 双文件滚动日志（`runtime.log` / `runtime.log.1`），仅记录 `MUX`、`HANDOFF`、`SERVICE`、`PERF`、`FAN`、`GUARD`、`INIT` 关键状态跃迁与硬件读写回验，零高频遥测刷屏，并在「我的设备」提供一键定位入口。

## Considered Options

- **继续保持原厂服务禁用直至用户手动点击「恢复原厂控制台」**：最简单，但与用户日常临时回切原厂对照测试或关闭自启停用本软件的真实诉求矛盾，会导致原厂界面无限转圈。
- **关闭开机自启时一并恢复原厂 UWP/托盘全部自启项**：开机后原厂托盘自动驻留，与用户选择关闭本软件自启期望获得干净开机环境不符，且削弱了「恢复原厂控制台」的清晰语义边界。
- **在 Session 1 反复调用 `EnumDisplayDevicesW` 而不缓存**：每次滑块/切换都触发额外 Win32 枚举，增加交互延迟；显卡直连需重启才改变拓扑，单会话内缓存 Session 1 拓扑既准确又零开销。

## Consequences

- 已完成一次无损接管的设备可在两套控制台之间实现零 UAC 双向切换，同时继续保证任意时刻 EC 单写入者互斥与未适配机型的零写入安全门禁。
- 后续排查蛟龙及其他新机型 MUX / 风扇 / 接管问题时，除静态诊断报告外，可直接结合 `runtime.log` 时序日志精准定位底层寄存器与系统调用行为。
