---
status: accepted
---

# 三级机型适配门禁、诚实 SMBIOS 机型展示与快照式全入口无损接管

在 `ADR-0007` 引入单一白名单（`GM6PQ7X`）硬拦截后，实际社区反馈（如机械革命 极光 X 4070）暴露出三项架构缺口：第一，其他同方/Uniwill 平台机械革命笔记本虽与现有 EC 控制契约兼容，却会因不在白名单中被直接锁死，或因共享 `EC ProjectId == 16` 被强行覆写显示为“旷世 16 Pro”；第二，原厂控制中心在不同代际机型上可能通过不同 UWP 包名、Win32 `Run` 键、计划任务或用户态服务自启，原有仅硬编码屏蔽单一 UWP 键的做法会导致重启后原厂空壳仍弹出；第三，代码中仍残留 `BOE0A3B` 面板前缀、写死原厂安装目录与 `EcVersion` 固定值等单机假设。

我们确立以下架构决策：

1. **三级机型适配门禁与 SMBIOS 指纹绑定授权**：
   - **已验证机型（`Verified`）**：命中已实机验证档案的 SMBIOS 标识直接全功能放行；
   - **同厂待验证机型（`ExperimentalCandidate` / `ExperimentalUnlocked`）**：检测到机械革命/同方/Uniwill 厂商标识且底层 EC 通道或原厂驱动/控制环境存在时，默认保持功能锁定并弹出用户友好风险提示；用户主动确认后解锁**试验性兼容模式**，授权绑定本机 SMBIOS 硬件指纹持久化至 `%ProgramData%\MechrevoConsole\config\console-state.json`，由 `Mechrevo.Console`、`Mechrevo.Service` 与 `Mechrevo.TrayOsd` 三进程统一认领（复制配置到其他电脑不会误解锁），标题栏常驻「试验性兼容」标识并支持在「我的设备」随时撤回；保留全部四重安全护栏，涉及 BIOS/UEFI 写入（独显直连 MUX 等）时继续执行结构长度与 `0xFF` 支持位硬校验并叠加额外风险提醒；
   - **非同方/未适配电脑（`Blocked`）**：保持严格全量锁定且不提供解锁入口。
2. **诚实 SMBIOS 机型展示与动态硬件探测**：
   - 仅当 SMBIOS 明确命中已验证机型自身标识（或 SMBIOS 全部为通用占位符且 `ProjectId` 命中）时才采用档案友好名；一旦本机具备独立真实的 SMBIOS 型号（如极光系列），无论是否共享 `ProjectId`，均原样清洗展示本机真实型号，绝不覆写为其他机型；
   - 同步去除 `BOE0A3B`、`62.32 Wh`、`EcVersion = "1.23"` 与写死原厂安装路径等单机残留，改为动态读取真实内置面板硬件 ID、真实 EC 版本号与动态定位原厂 `GPUInfoDLL.dll` / `ICCProfile` 目录；
   - 当底层 `ACPIDriver` 与 WMI 通道均不可用时，在主界面顶部展示非阻断驱动异常提示与排查指引，并在「我的设备」及门禁弹窗提供**去敏适配诊断报告**一键复制（剔除序列号、用户名、计算机名与 MAC 地址）。
3. **快照式全入口无损接管与精准还原**：
   - 延续 `ADR-0001` 与 `ADR-0003` 的「磁盘无损保留、运行期严格互斥」边界；
   - `Install-Takeover.ps1` 改为动态枚举并禁用全部用户 UWP `StartupTask`、`HKLM/HKCU`（含 `WOW6432Node`）原厂 `Run` 项（优先通过 Windows `StartupApproved\Run` 禁用以保留原键值）、原厂计划任务、原厂用户态服务（如 `GCUBridge` / `MyUNIWillService` / `UniwillService`）及启动目录快捷方式，并严格白名单排除 `UWACPIDriver` / `ACPIDriver` 内核驱动；
   - 每次接管将实际变更项与原状态写入 `%ProgramData%\MechrevoConsole\oem-takeover-snapshot.json`，执行「恢复原厂控制台」或从系统彻底卸载时由 `Restore-OriginalConsole.ps1` 按快照 100% 原样还原。

## Considered Options

- **继续保持纯硬白名单并凭猜测提前写入“极光”关键词**：缺乏实机 SMBIOS/`ProjectId` 样本时容易误判或漏配，且每出现一款同方新机都要发版才能试用。
- **直接放开所有机械革命/同方机型且无弹窗确认**：违背安全优先原则，未验证主板可能存在寄存器偏移差异，需经用户知悉风险后主动解锁。
- **直接删除原厂注册表 `Run` 键与快捷方式来阻止自启**：无法在「恢复原厂控制台」或卸载时 100% 还原原厂原始自启状态，违背**无损接管**契约。

## Consequences

- `ADR-0007` 中第 1 条“单一白名单全量硬拦截”边界由本决策演进为三级门禁模型，其余蓝牙双阶段采集与应用绑定退出还原契约保持不变。
- `HardwareCapabilities` 与 `AppPreferences` 新增兼容分级与试验性指纹授权字段，`Mechrevo.Service` 新增即时同步授权并唤醒写通道的 IPC 命令，保证用户在弹窗点击解锁后无需重启即可完整生效。
- 后续社区用户通过「复制适配诊断信息」提交实测反馈后，只需向 `VerifiedProfiles` 注册对应机型 SMBIOS 规则即可平滑升级为官方已验证机型。
