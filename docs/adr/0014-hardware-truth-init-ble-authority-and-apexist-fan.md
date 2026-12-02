---
status: accepted
---

# 硬件实态初始化、蓝牙权威链路优先、风扇曲线 `ApExist` 接管与双轨提权交互

在机械革命蛟龙系列（`JIAOLONG Series-X6xR55xK-B2`，AMD Ryzen 9 8945HX + RTX 5060，原厂 `GamingCenter2 5.56.60.20`）实机回归测试中，发现五类影响跨机型正确性与可用性的底层问题：第一，Windows 11 下 BLE 手柄断开后仍将 `BTHLEDevice\{00001812}` / `HID` 辅助子节点保持为 `Present + DN_STARTED` 并保留缓存电量，致使 `ADR-0010` 允许的辅助节点在线判定覆写了 `WinRT-BLE-AEP` 的权威断开态；第二，后台服务以 `SYSTEM` 运行读取 `UniWillVariable` 返回 `RawSize=0` 时，原生层吞掉 `GetLastError()` 且上层将一切失败硬编码提示为「需要管理员权限」，同时缺少 AMD 平台 MUX 编码（`0x00=混合`、`0x01=独显`）以及真正缺权限时的二次确认自动提权弹窗；第三，首次解锁**试验性兼容模式**时 `File.Replace` 将空指纹旧文件轮转至 `.bak`，跨进程对账读盘短暂回退读到 `.bak` 造成解锁态中途意外撤回；第四，EC RAM Fan 1.5 表（`3840..3935`）虽正常写入，但全项目从未按原厂协议置位 `EC[1857] bit 0 (ApExist)`，导致 EC 继续运行内部 ROM 曲线、风扇调节无反应而一键强冷正常；第五，服务开机默认用均衡模式覆写 EC，UEFI 失败时伪造 `HybridDynamic`，多项硬件状态（风扇曲线、功耗/TCC、GPU cTGP/DB、键盘 EC RGB、WCS 校色、GDI Gamma）未在启动时按真实硬件/系统状态初始化。

我们确立以下架构决策：

1. **蓝牙全品类权威链路优先（修订 `ADR-0010` 第 1 条）**：
   - 全品类蓝牙外设（游戏手柄、耳机、键鼠等一视同仁）废除 `HID` / `BTHLEDevice\{00001812}` 辅助节点 `Present + DN_STARTED` 强制在线覆写；CfgMgr32 PnP 节点仅认可 `DEVPKEY_Device_IsConnected == true`。
   - 聚合阶段只要设备桶内存在任意权威链路源（`WinRT-BLE-AEP`、`WinRT-Classic-AEP`、`Win32-BluetoothAPIs` 或主 `BTHLE\DEV_` / `BTHENUM\DEV_` 节点），在线态严格以权威源为准，彻底对齐 Windows 系统蓝牙面板；未连接设备一律剥离电量与信号字段。
2. **硬件实态初始化、服务默认不覆写与三态展示模型**：
   - 新增 `TakeoverStatus.ApplyStartupModeOnBoot`（默认 `false`，界面默认「保持本机当前状态」），后台服务启动仅只读同步硬件实态，除非用户显式指定开机目标模式，否则绝不覆写本机现有**运行模式**与散热表。
   - 主界面冷启动及窗口初始化优先触发全量硬件实态同步，依次从真实 EC、UEFI、NVML/`nvidia-smi`、WCS、GDI32 Gamma 及系统显示拓扑回读全部控制域真实状态，并按本机出厂功耗寄存器动态放宽功耗上限与档位标注；AMD 平台隐藏 Intel 专属电压偏移。
   - 确立统一三态语义：**暂未获取**（`UnavailableRetryable`，瞬时/权限失败，提供重试或授权入口）、**当前机型不支持**（`Unsupported`，高权限确证硬件缺失或固件未开放，不诱导重试）、**仅可查看**（`ViewOnly`，系统拓扑确证真实生效态但固件未开放软件写通道，正常标「当前生效」并明确告知暂需前往 BIOS 调整）。
3. **试验性兼容模式跨进程防误撤回（演进 `ADR-0013` 第 1 条）**：
   - `ConsoleStateStore` 提供持跨进程锁且**仅读主文件**的只读快照接口，禁止跨进程对账路径回退读取 `.bak`（`.bak` 仅用于冷启动损坏恢复）；首次由空指纹写入已解锁指纹时同步刷新 `.bak`。
   - 引入单调递增的 `AppPreferences.ExperimentalConsentRevision`，仅当主文件出现严格更新的修订号且指纹为空时才允许撤回内存解锁态；SMBIOS 4 路 WMI 探测全部无异常完成才固化缓存，前端遥测放宽至 `800ms` 并需连续 3 次失败才降级本地。
4. **`EC[1857] bit 0 (ApExist)` 全生命周期接管与风扇曲线回读校验**：
   - 写入运行模式或 RAM Fan 1.5 风扇曲线前置位 `EC[1857] bit 0 = 1`，拖动曲线节点与点击曲线预设均自动切入自定义模式（`EC[1798] = 65`）；写后回读 `ApExist` 与关键温度点校验，失败即明确告警。
   - 后台服务监听系统休眠唤醒补置 `ApExist = 1`，优雅停机或恢复原厂时清零 `EC[1857] bit 0 = 0`，将风扇控制权安全交还 EC ROM。
5. **AMD/Intel 双平台 MUX、真缺权限统一提权弹窗与全系通用只读诊断**：
   - 原生桥接新增 `McUefiReadUniwillVarEx`（透传真实 Win32 `GetLastError()`）、`McUefiReadVariableByGuid` 与 4KB 写回上限，托管传输层遇 `ERROR_INSUFFICIENT_BUFFER (122)` 自动 `512 -> 1024 -> 2048 -> 4096` 扩容；MUX 编解码同时支持 AMD（`0x00/0x01`）与 Intel（`0x01/0x04` 与 `0x02`）。
   - 严格区分 `NeedsPrivilege` 与 `FirmwareUnsupported`；真缺权限时统一唤起二次确认提权弹窗，提供「开启独立接管（推荐）」（拉起 `SYSTEM` 服务并自动续行原操作）、「仅本次以管理员身份重启」（回定位原页且不静默写硬件）与「取消」。
   - 诊断报告新增三类全系通用零写入去敏探针：UEFI 真实错误码与候选变量、原厂硬件桥接 DLL 纯托管 PE Export 符号清单（绝不调用 `LoadLibrary`）、`root\WMI` OEM ACPI 类名与活跃显卡/内屏挂载拓扑。

## Considered Options

- **仅对游戏手柄取消 HID 辅助节点强制在线，耳机/键鼠保留旧规则**：Win11 下 BLE 音频/鼠标的 GATT/HID 辅助子节点同样会在断开后滞留 `Present + DN_STARTED`，按品类特判仍会留下跨设备幽灵在线漏洞，不如全品类统一以系统权威链路为准。
- **UEFI 读取失败时继续盲试写入或直接调用原厂私有 DLL 切换 MUX**：对未验证 UEFI 布局的固件盲写有变砖风险，加载未知原厂 DLL 违背独立硬件引擎边界与安全原则；通过 OS 拓扑给出诚实的**仅可查看**态并采集只读 PE 导出与 WMI 诊断信息，兼顾安全与后续精准适配。
- **管理员重启后通过命令行参数自动静默执行硬件写入**：跨进程自动写 UEFI 存在用户忘情或上下文漂移风险，不如独立接管在当前会话内自动续行，管理员重启仅负责自动回到原页面。

## Consequences

- `BluetoothAndStateResilienceTests` 中依赖 `ADR-0010` 旧 HID 覆写语义的断言同步迁移至权威链路契约；离线蓝牙设备绝不再展示缓存电量或信号强度。
- `Mechrevo.Hardware.Native.dll` 新增导出函数并在托管层保留旧导出回退；全系列新旧机械革命/同方机型在开启应用后都将优先展示当前电脑真实硬件状态，且可通过标准诊断报告直接支持新平台 MUX/EC 协议适配。
