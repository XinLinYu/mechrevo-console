---
status: accepted
---

# 无线外设事件驱动发现、短休眠宽限保持与任务栏浮层稳定性架构

ADR-0011 确立了统一**无线外设**与 L1/L2 双层 USB 接收器观测模型，但在实机高频使用中暴露出三类体验缺陷：其一，已插主机上的 2.4G 接收器（含 Xbox Wireless Adapter、罗技 LIGHTSPEED）在远端外设开机连入时不会触发 `GUID_DEVINTERFACE_HID` 插拔事件，叠加 30 秒定时器与 `>= 60s` 深度刷新时间戳漂移（首次异步枚举完成后才打时间戳导致 60 秒刻度被跳过）、`Xbox Wireless Adapter` 所属 `Net` 类被过滤，且在 Windows 11 24H2（`xinputhid`）下旧版 `XInputGetBatteryInformation` 对经由无线适配器连接的 Xbox Elite 二代（`PID_0B00`）等现代 GIP 手柄长期返回 `BATTERY_TYPE_DISCONNECTED (0x00)`（即使 `XInputGetState == 0`），同时适配器派生的子 HID 节点（`PID_0B00` / `PID_0B02`）因 `HidD_GetProductString` 不含 `wireless` 关键字而漏入「USB 接收器」手动候选列表，导致新连入 Xbox 无线手柄完全不显示或延迟 90–120 秒才出现；其二，2.4G 外设进入短休眠或与官方驱动短暂争用导致单次 L2 探测无回包时即刻清零电量并标为「未连接」，叠加 Windows 11 任务栏 `Shell_TrayWnd` Z 序覆盖、`SHQueryUserNotificationState(QUNS_BUSY)` / 系统外壳层全屏误判及阶段一刷新漏保留 BLE GATT 电量，造成**任务栏外设电量条**偶发消失后又恢复；其三，`ContextMenuStrip` 在 `Closed` 回调内同步释放引发 `ObjectDisposedException`。

我们在不违背 ADR-0011 诚实连接边界与零盲发约束的前提下确立以下演进策略：

1. **多源事件监听 + Xbox WGI 主通道与子 HID 隔离 + 分层刷新节奏**：
   - 在现有蓝牙 AEP 与 HID 监听之外，补齐原生内核 PnP 设备接口变更通知（`CM_Register_Notification` 覆盖 USB / HID / XUSB / 蓝牙设备接口）、`Windows.Gaming.Input`（`GamepadAdded`/`Removed` 与 `RawGameControllerAdded`/`Removed`，启动时同步预热约 100ms 异步枚举）、系统休眠唤醒（`PowerModeChanged`）与 `DeviceWatcher.Stopped` 自恢复；
   - 对新到达或刚连入的外设自动排程短间隔握手重试（`+1.6s`、`+4.2s`），确保 Xbox GIP 电量帧与 BLE GATT 服务初始化完成后秒级呈现；
   - Xbox 2.4G 无线手柄升级为 **`Windows.Gaming.Input.RawGameController` 主通道 + `XInput` 兜底**：L1 PnP 阶段记录 `Xbox Wireless Adapter`（`Net` 类，`PID_02E6 / 0x02FE / 0x02F9`）及其物理子设备 PID（并将所有父节点归属于该适配器的 `PID_0B00 / 0x0B02` 等子 HID 节点从通用 L1 与手动 USB 候选弹窗中隔离，无在线手柄时不展示空闲适配器占位）；主通道直接读取 `VID_045E` 且 `IsWireless == true` 的手柄精确型号名、`TryGetBatteryReport()` 百分比与充电态，按物理父总线与蓝牙专属 PID 严格区分 2.4G 与蓝牙（蓝牙连入的手柄绝不重复生成 2.4G 条目，但可借用 WGI 补齐蓝牙缺失电量）；仅在 WGI 尚未枚举到任何微软无线手柄时启用 `XInput` 兜底（排除有线 `0x01`，且当物理适配器下存在在位子手柄时不再因 `BatteryType == 0x00` 丢弃 `XInputGetState == 0` 的在线手柄）；
   - 修复时间戳漂移（改用单调时间步长与独立深度刷新节拍）：「无线外设」页在前台可见时采用 **5 秒轻量在线 / 15 秒深度 L2 与 GATT**，仅「任务栏外设电量条」在后台常驻且非全屏时采用 **15 秒轻量在线 / 30 秒深度 L2 与 GATT**，全屏退出后立即执行一次补偿刷新。
2. **2.4G 接收器短休眠宽限保持与 BLE 阶段一电量承接**：
   - 仅当 **USB 无线接收器**仍在主机在位且此前已由 L2 确认为「已连接」时，允许最多 **连续 2 次探测失败且不超过 90 秒** 的短时宽限窗口，期间保留最近一次有效电量与在线态以过滤驱动短暂争用与浅休眠抖动；一旦超过宽限期仍无响应（或物理拔出接收器 / 蓝牙断开），立刻诚实转为「未连接」并撤出任务栏，守住不伪造关机设备长期在线的底线；
   - 阶段一轻量刷新合并同时承接 USB L2 与已连接 BLE GATT 的最近有效电量，避免非深度轮询周期清空 BLE 电量。
3. **任务栏外设电量条抗遮挡、精准全屏判定与菜单安全释放**：
   - 右键/浮窗样式菜单严禁在 `Closed` 事件中同步 `Dispose()`，统一延迟至消息循环下一拍释放；
   - 全屏抑制收紧为真独占/主屏内容覆盖判定：不再把通用 `QUNS_BUSY`（可能由副屏全屏、系统浮层等触发）直接当成主屏全屏，并在 `coversMonitor` 检测中排除 Windows 11 开始菜单/搜索/通知中心等外壳宿主窗口（`Windows.UI.Core.CoreWindow`、`XamlExplorerHostIslandWindow` 等）与透明/隐藏窗口；
   - 几何守护轮询检测 `Shell_TrayWnd` 相对 Z 序，若任务栏在点击/切换后盖过浮层则主动重新置顶恢复显示。

## Considered Options

- **继续仅依赖 `XInputGetBatteryInformation`（不接入 WGI）**：实机验证 Windows 11 24H2 `xinputhid` 驱动下经由 Xbox Wireless Adapter 连接的精英二代（`PID_0B00`）长期返回 `BatteryType = 0x00`，无法获取电量且容易误判为已断开；引入第三方 `GameInput` 则额外增加原生 Redist 运行时依赖，而系统内置 WinRT `Windows.Gaming.Input.RawGameController` 零外部依赖即可直接读出 `IsWireless`、精确 PID、充放电状态与容量百分比。
- **在无手柄开机时将 `Xbox Wireless Adapter` 标为「接收器已接入」**：违背 `GLOSSARY.md` 中「接收器已接入」仅用于无法核实远端开关机态设备的语义，也会让常插主机的适配器在闲置时制造列表噪音。
- **只要 USB 接收器在位就永久保留上次电量**：虽可避免鼠标深度休眠后从任务栏消失，但用户拨动鼠标开关关机后旧电量会无限期停留，直接违背 ADR-0011 诚实遥测边界。
- **后台常驻全程 5 秒高频轮询 L2 HID++ 通道**：可缩短已插接收器上外设开机的发现时间，但高频主动发包可能干扰无线鼠休眠省电或增加与 G HUB 等官方驱动的争用概率。

## Consequences

- `BluetoothPage` 与 `TaskbarBluetoothController` 共享同一套无状态/纯逻辑合并与短休眠宽限规则，可在 `Mechrevo.Hardware.Tests` 中通过确定性单元测试覆盖（包括 BLE 阶段一电量承接、2.4G 单次超时保留、超阈值撤出与 Xbox 蓝牙/2.4G 去重）。
- 若无线鼠标静置超过 60–90 秒真正进入深度休眠，仍会按预期诚实撤出任务栏并在移动唤醒后的 15–30 秒内（或前台 5–15 秒内）自动恢复。
