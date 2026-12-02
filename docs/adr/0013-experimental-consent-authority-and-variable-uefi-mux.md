---
status: accepted
---

# 试验性兼容授权单一权威、锁定态只读设备页与变长 UEFI / 观测态 MUX 安全写入

`ADR-0009` 引入三级机型适配门禁与**试验性兼容模式**后，机械革命 极光 X（`GM6AR57C`）实机反馈暴露出三类架构问题：第一，`Mechrevo.Service` 仅在启动时读取一次 `console-state.json`，当界面因冷启动管道未就绪降级至本地编排器解锁后，后续重连或晋升会重新拉回后台服务内存中尚未解锁的旧态；同时 `UpdatePreferences` 与托盘控制器会在偏好保存时覆写清空 `ExperimentalCompatibilityFingerprint`，导致已开启的试验性兼容模式自动关闭；第二，落盘失败被静默忽略、全空 SMBIOS 被永久缓存，且前端多条刷新路径未同步 `IsHardwareLocked`，叠加「我的设备」单向隐藏开关与标题栏 `IsHitTestVisible="False"`，形成“界面看似未锁、后端写入全拦、用户找不到重开开关”的幽灵锁死态；第三，极光 X 的 UEFI `UniWillVariable` 实长为 `180B`（短于 `UniwillNvramStruct` 含 `Reserved` 尾部的 `184B`），混合输出编码为 `0x01`（MSHybrid）而非 `0x04`（Intel Dynamic），且狂暴模式出厂功耗墙为 `130/130/200W`。

我们确立以下架构决策：

1. **试验性兼容授权单一权威与三进程强收敛**：
   - 仅显式调用 `SetExperimentalCompatibility(bool)` 可开启或撤回试验性兼容授权；普通偏好更新（`UpdatePreferences`）必须原样保留当前授权指纹与观测态 MUX 编码，严禁跨领域修改门禁态。
   - `ConsoleStateStore` 默认禁止将磁盘已有非空 `ExperimentalCompatibilityFingerprint` 清空，仅在显式撤回（`allowClearExperimentalConsent: true`）时放行；授权变更必须先通过强落盘校验，写盘失败立即回滚内存状态并返回明确权限/占用错误，不产生假成功。
   - 延续 `ADR-0004` 的 `%ProgramData%\MechrevoConsole\config\console-state.json` 单一状态源，由 `Install-Takeover.ps1` 使用语言无关的 `BuiltinUsersSid` 补齐目录修改 ACL；`HardwareOrchestrator` 通过文件元数据轻量检测外部进程写入并在 `GetFullState` / `SyncFromHardware` 即时对账授权指纹，`ConsoleBackendClient` 在晋升/重连后台服务时主动同步本地已解锁态，消除跨进程脑裂。
   - `TelemetryEngine.EnsureIdentityProbed()` 在 WMI 返回全空 SMBIOS 字段时不永久置位缓存，保留冷却重试以避免开机早期误判指纹。
2. **前端锁态统一派生与 `ExperimentalCandidate` 锁定态只读「我的设备」边界**：
   - `MainViewModel` 在全部状态刷新、重连、晋升与授权路径上统一收敛 `IsHardwareLocked` 并触发 `HardwareLockStateChanged`，彻底消除 UI 与后端锁态脱节。
   - 对同平台待验证机型（`ExperimentalCandidate`），锁定态开放只读「我的设备」页（硬件规格、实时温度、检查更新、复制配置/适配诊断、恢复原厂控制台及双向常驻的「试验性兼容模式」开关），禁用右侧写入偏好与「启用独立接管」，同时通过顶部横幅、可点击标题栏状态胶囊与受限 `Ctrl+K` 命令面板提供全天候开启入口；对非适配第三方电脑（`Blocked`）保持严格全量锁灰且不启动后台轮询。
   - 全界面文案统一收口为 `GLOSSARY.md` 规范术语「试验性兼容模式」。
3. **变长 UEFI 写回保尾、观测态混合 MUX 编码与动态 EC 出厂功耗墙**：
   - `NativeUefiTransport` 将 `UniWillVariable` 最小有效长度从完整结构体 `184B` 放宽至 `Reserved` 起始偏移 `108B`；读取时零填充补齐结构后部并保留真实 `rawSize`，写回时先整块读回固件 `expectedSize` 字节，仅覆写前 `108B` 已知字段，第 `108` 字节起全部保留字节原样无损写回。
   - `GeneralDevicesEngine` 同时将 `OemDisplayMode` 的 `0x01`（MSHybrid）与 `0x04`（Intel Dynamic）识别为混合输出，并按本机硬件指纹持久化真实观测到的混合态编码；切回混合输出时优先原样写回本机观测编码，仅已验证白名单机型允许在未观测时回退 `0x04`，未验证主板若首次即处于 `0x02` 且从未观测到混合编码则拒绝盲写并提示在 BIOS 切回一次。
   - `PerformanceEngine` 切换办公 / 均衡 / 狂暴档位时优先动态读取本机 EC 出厂默认功耗寄存器（`1844..1846` / `1840..1842` / `1959..1961`）并经 `SanitizePowerLimits` 校验，读取不可用时回退内置默认预设。

## Considered Options

- **在 `%ProgramData%` 写盘失败时自动降级写入 `%LocalAppData%`**：会破坏 `ADR-0004` 的跨会话单一状态源，导致 Session 0 后台服务永远无法读到当前用户目录中的解锁授权，反而制造新的跨进程脑裂。
- **直接将 `GM6AR57C`（极光 X）加入 `VerifiedProfiles` 白名单**：仅凭静态只读诊断报告无法验证风扇曲线响应、单区背光、电池上限与 MUX 实际切换行为；应先补齐底层协议差异并保持在试验性兼容模式，待实机验证清单全部通过后再转正。
- **为 `OemDisplayMode` 硬编码按 CPU 代际猜测写入 `0x01` 或 `0x04`**：不同代际同方 BIOS 混用方案存在例外，持久化本机真实观测到的混合编码并在缺失时拒绝盲写对未验证主板更安全。

## Consequences

- `AppPreferences` 新增 `ObservedHybridMuxCode` 与 `ObservedHybridMuxFingerprint` 字段（旧版状态文件零值兼容），`ConsoleStateStore` 与 `HardwareOrchestrator` 保证试验性授权跨进程一致且不可被普通偏好写入误撤回。
- 极光 X（`GM6AR57C`）及同代 `180B` UEFI / `0x01` MSHybrid / `130W` Turbo 功耗墙同方笔记本在开启试验性兼容模式后可完整验证独显直连与四档功耗控制，同时保留向已验证机型平滑转正的路径。
