---
status: accepted
---

# 三通道原生蓝牙观测、原子配置防丢与全进程彻底退出架构

在旷世 16 Pro 实机验证与 Windows 11 底层复现中暴露出两类高危架构缺陷：其一，原蓝牙采集依赖 WinRT AQS 过滤 `System.Devices.EnumeratorName` 在 Windows 上必抛 `Full text search is not supported` 并被静默吞掉，导致系统 PnP 蓝牙节点、连接态与电量完全丢失，退化为单一 WinRT AEP 通道后又受 2.5s 共享超时、无线键鼠浅休眠 `Aep.IsConnected=false` 及 `Radio.GetRadiosAsync()` 空集误报「蓝牙已关闭」影响；其二，后台硬件服务在 `lock (_gate)` 内同步执行无超时 `nvidia-smi` / WMI 采样导致 IPC 管道假连接超时返回全空 `_lastState`（首页电量 `0%`、应用绑定列表为空），叠加 `console-state.json` 非原子覆写与升级强杀并发导致 20+ 条用户配置面临清零风险，且主界面/托盘的退出流程均未停止 Session 0 服务与残留进程。

我们确立以下四条长期架构边界（演进 ADR-0007 第 2 节并补齐稳定性基线）：

1. **三通道并行蓝牙观测与多源在线判定**：阶段一由 **Win32 原生 PnP（`CfgMgr32` 枚举 `BTHENUM`/`BTHLE`/`BTHLEDevice` 及蓝牙 `HID` 子节点并直读 `DEVPKEY`）+ Win32 经典蓝牙（`BluetoothAPIs.dll`）+ WinRT AEP** 三通道独立超时并行采集，彻底绕开 WinRT AQS 语法陷阱与单通道隐私/提权失效；排除本机容器 GUID `{00000000-0000-0000-ffff-ffffffffffff}`，按同一物理外设聚合多源状态，只要任一权威通道（AEP `IsConnected`、PnP `DEVPKEY_Device_IsConnected`、Win32 `fConnected`、或键鼠类蓝牙 HID 活跃在位态）在线即判定为「已连接」；适配器开关按 WinRT Radio（优先 `On`）→ `BluetoothAdapter.GetDefaultAsync()` → Win32 `BluetoothFindFirstRadio` → 在线设备反推四级综合判定；未连接设备不在列表、电量概况或任务栏展示过期 PnP 缓存电量；同时将去敏蓝牙探针摘要纳入诊断报告与错误日志。
2. **原子配置存储、双备份与读盘失败防空覆盖熔断**：统一由 `ConsoleStateStore` 承担 `console-state.json` 的原子持久化（写 `.tmp` 刷盘 → 反序列化校验 → 原子替换 + 滚动维护 `.bak` 备份），移除 `TrayOsd` 用未初始化内存态直写磁盘的回退路径；启动读盘支持共享读写、短暂重试与 `.bak` 自动恢复，若主备文件均损坏则先归档 `console-state.corrupt-<timestamp>.json` 并触发防覆盖熔断，严禁后续开机初始化把空默认规则覆盖写回磁盘；升级安装器停机前亦自动生成 `console-state.pre-upgrade.bak`。
3. **锁外异步遥测采样、禁止空白 IPC 兜底与电池多级降级**：`TelemetryEngine` 在独立后台循环刷新最新遥测快照（`nvidia-smi` 改为带硬超时强杀的异步读取），`GetFullState()` / `GetTelemetryOnly()` 仅读取快照绝不在 `lock (_gate)` 内执行任何进程/WMI/服务枚举；`ConsoleBackendClient` 在首次初始化遇到管道未就绪或超时时自动退避重试，严禁将未初始化的空白 `new ConsoleFullState()` 暴露给界面（若最终仍连不上服务，则只读加载磁盘快照展示用户绑定并提示重连）；`McBatteryQuery` 改为只读权限 `GENERIC_READ` 并遍历全部电池接口，失败时自动降级 `GetSystemPowerStatus` 与 EC `BatteryRsoc (1195)`。
4. **全进程统一「彻底退出」与免 UAC 自动拉起服务**：安装/接管脚本仅为 `MechrevoConsoleService` 授予 `Authenticated Users` 启停与查询权限（`RP;WP;LC`），服务管道同步开放受控 `CmdShutdownService` 命令；无论从主界面还是系统托盘触发「彻底退出」，均统一执行「优雅停止 `MechrevoConsoleService`（退出码 0，不触发 SCM 崩溃 3 秒自拉起）→ 彻底清理全部 `Mechrevo.TrayOsd` 与 `Mechrevo.Console` 实例」；主界面新增全局单实例互斥锁避免双开，重新打开软件时若服务已停则免 UAC 自动拉起并等待管道就绪。

## Considered Options

- **仅修复 WinRT AQS 字符串继续依赖单一 WinRT 蓝牙栈**：在 Windows 11 提权上下文、隐私开关收紧或无线键鼠浅休眠时，WinRT AEP 与 Radio 仍可能返回空集或滞后，原生 `CfgMgr32` + `BluetoothAPIs` 作为零依赖内核底座显著更可靠。
- **「彻底退出」只杀 Session 1 界面与托盘、继续保留 `Mechrevo.Service` 常驻**：当后台服务处于异常态或用户明确要求杀死软件全部进程时，保留常驻服务会导致重开软件复用脏状态，违背用户对「彻底退出」的预期。
- **使用 `taskkill /F` 直接强杀 `Mechrevo.Service.exe`**：一方面普通用户无权强杀 `LocalSystem` 进程，另一方面非零退出码会触发 Windows SCM 的 `restart/3000` 崩溃自愈规则在 3 秒后自动复活，必须采用受控正常停机。

## Consequences

- 彻底退出后，后台 Fn 快捷键 OSD、应用自动切档与任务栏蓝牙电量条会随之停止，直到用户再次启动软件（自动免 UAC 拉起服务）或重启电脑。
- `Mechrevo.Console` 单实例激活后，重复双击桌面图标会唤醒并置顶现有窗口而非创建第二个争抢配置与管道的进程。
- 原生电池查询改用 `GENERIC_READ` 需同步重编 `Mechrevo.Hardware.Native.dll`（或保持托管降级路径在无原生库重编环境同样生效）。
