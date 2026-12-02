# 无线外设（USB 无线接收器）L1/L2 只读电量协议参考手册

本文档作为 [ADR-0011](../adr/0011-unified-wireless-peripheral-observer-and-usb-receiver-tiers.md) 的配套技术协议基线，汇总所有经开源社区（Solaar、Linux 内核 `hid-logitech-hidpp` / `hid-pulsar` / `hid-playstation`、OpenRazer、G-Helper、ckb-next、rivalcfg、HeadsetControl、lamzu-ctl、rapoo-software-linux、glorious-i2-battery、zowie-battery-tray、UnofficialEGGWebConfig、HyperX-Battery-Tray、BatteryHub / HaloBattery 等）公开核验的 **只读** 电池与链路探测协议，确保 v1 首版即实现最大范围的品牌兼容与零盲发安全红线。

---

## 一、通用安全与访问约束（全协议强制遵守）

1. **只读优先、共享访问与跨进程互斥**：打开 Win32 HID 设备句柄统一使用 `FILE_SHARE_READ | FILE_SHARE_WRITE`，不请求独占访问；纯被动心跳协议（雷柏 `0x24AE`、Glorious `0x06 0xFB`、DualSense/DS4 输入报）仅执行非阻塞读取，**不写入任何输出/特征帧**；所有主动写入型 L2 协议在发包前后按物理接收器粒度（`Local\MechrevoConsole.UsbHidL2.<VID>_<PID>`）通过跨进程命名互斥锁串行化（带短超时，争用超时直接保留既有 L2 状态且不计入硬件熔断），避免 `Mechrevo.Console` 与 `Mechrevo.TrayOsd` 在 Windows HID 广播模型下发生同句柄并发串包。
2. **白名单准入与严格帧校验**：所有主动查询型 L2 协议必须同时匹配已验证 `VID`（及对应受支持 `PID` / `UsagePage`），且回包必须通过 Report ID、命令回显、校验和（XOR / `0x55` 模和）、状态枚举/位掩码边界与范围边界（`0 <= pct <= 100`）校验，任意校验失败一律丢弃，绝不展示脏值。
3. **超时、增量事件过滤与自动熔断**：单设备单次查询硬超时 `<= 800 ms`，总并发受控；常规轮询沿用前台 15s / 后台任务栏 30s 深度节拍（离页或主屏全屏暂停），USB 插拔事件防抖与到达后稳态重试（`+1.6s`、`+4.2s`）仅增量探测新增、离线或缺失电量的接收器，近期已健康在线的 L2 接收器直接沿用快照不重复发包；若某设备连续 3 次返回 `ERROR_SHARING_VIOLATION` / 超时 / 异常帧，则自动熔断降级回 **L1 接收器已接入** 状态，避免与官方驱动（G HUB / Synapse / Armoury Crate 等）竞争。

---

## 二、L1 通用层（适用全部 2.4G / 5.8G / 星闪 USB 接收器）

| 通道 | 读取方式 | 可获取信息 | 备注 |
| :--- | :--- | :--- | :--- |
| **Windows PnP / Device Container** | `CfgMgr32` 枚举 `USB` 与 `HID` 节点，按非本机 `DEVPKEY_Device_ContainerId` 聚合同一物理接收器 | `FriendlyName`、`BusReportedDeviceDesc`、`Manufacturer`、`VID/PID/REV`、序列号、接口类别（鼠/键/耳机/手柄） | 过滤内置 I2C/PS2/ACPI、虚拟 HID（VHF/ViGEm/LGHUB 虚拟键鼠）及普通有线外设 |
| **PnP 标准电量属性** | `DEVPKEY_Device_BatteryLevel` (`{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2`) 与 `BatteryPlusCharging` (`... 3`) | 百分比（`0..100`）、充电标志 | 少数经 Windows 认证或自带内核驱动的接收器可直接命中 |
| **USB HID 标准电源页** | `HidP_GetCaps` / `HidP_GetValueCaps` 检测 Usage Page `0x84`（Power Device）、`0x85`（Battery System，Usage `0x66` RemainingCapacity / `0xD0` Charging）与 `0x06:0x20`（Generic Device Controls: Battery Strength） | 标准电量与充电状态 | 零侵入标准描述符读取，无需私有协议 |

---

## 三、L2 已验证公开协议族矩阵（12 大协议族）

### 协议族 1 — 罗技 Logitech HID++ 2.0（`VID 0x046D`，Usage Page `0xFF00`）
- **覆盖范围**：罗技几乎全系无线外设，包括 **GPW / PRO X SUPERLIGHT / PRO X SUPERLIGHT 2（`PID 0xC54D`）/ G502 X / G305 / G309 / G903 / G915 / G915 X / G PRO X TKL / G715 / MX Master / MX Keys / G Pro X & G733 & G535 & G935 无线耳机**。
- **常见接收器 PID（已知标注）**：
  - LIGHTSPEED（`2.4G 接收器`）：`0xC539`、`0xC53A`、`0xC53F`、`0xC541`、`0xC545`、`0xC547`、`0xC54D`、`0xC551`、`0xC554` 等
  - Logi Bolt（`Bolt 无线接收器`，支持 1 拖 6）：`0xC548`
  - Unifying（`2.4G 接收器`，支持 1 拖 6）：`0xC52B`、`0xC52F`、`0xC532`
  - LIGHTSPEED 耳机接收器：`0x0A66`（G533）、`0x0A89`（G935）、`0x0AB5`（G733）、`0x0ABA`（G Pro X Wireless）、`0x0AC4`（G535）、`0x0AF7`（G Pro X 2）等
- **帧结构与防串包校验**：Short Report `0x10`（7 字节） / Long Report `0x11`（20 字节）；Byte 1 为 `deviceIndex`（一拖多接收器枚举 `0x01..0x06`，单直连/耳机尝试 `0xFF` 与 `0x01`）；Byte 2 为动态 `featureIndex`；Byte 3 高 4 位为 `functionId`、低 4 位为 `swId`（按进程隔离分配，如 `Mechrevo.Console` 使用 `0x0A/0x0C`、`Mechrevo.TrayOsd` 使用 `0x0B/0x0D`，避开 G HUB 常用的 `0x01..0x07` 与跨进程碰撞）。查询 `IRoot (0x0000)` 解析 `0x0005`/`0x0003`/`0x1004` 等索引时强制校验索引唯一性；解析 `0x1004`（`UnifiedBattery`）严格校验 `coarseLevel` 高 4 位为 0、`chargingStatus <= 4` 及扩展位 `<= 1`，彻底杜绝 `0x0003`（`DeviceFwVersion`）Bootloader 帧（如 `01-42-4C-...`）被误解析为 `1%`。
- **核心 Feature ID（均通过 `0x0000` IRoot 动态查询索引）**：
  - `0x0005`（`DeviceNameType`）：获取真实外设名称（如 `PRO X SUPERLIGHT 2`）与设备类型（鼠标/键盘/耳机等）。
  - `0x0003`（`DeviceFwVersion`）：获取固件版本号与硬件版本。
  - `0x1004`（`UnifiedBattery`，现代 GPW2 / Bolt / LIGHTSPEED 首选）：Function `0x01`（GetStatus）返回 `Byte 4 = 精确百分比(0..100)`、`Byte 5 = 档位`、`Byte 6 = 充电态`（`0x00` 放电、`0x01` 充电、`0x02` 满电、`0x03` 慢充）。
  - `0x1000`（`BatteryStatus`，传统 HID++ 2.0）：Function `0x00` 返回 `Byte 4 = 电量%`、`Byte 6 = 充电态`。
  - `0x1001`（`BatteryVoltage`，部分老款 G 系列鼠标/耳机）：Function `0x00` 返回 `Byte 4..5` 大端毫伏 `mV`（经锂电放电曲线换算百分比）与 `Byte 6` 充电标志。
- **在线态判定**：若对槽位 ping（`IRoot 0x0000`）返回 HID++ 错误码 `0x09`（`ResourceError` / 设备不可达）或超时，则判定该槽位外设为「未连接」（关机/休眠断链）。

---

### 协议族 2 — 雷蛇 Razer 90 字节 Power Class（`VID 0x1532`）
- **覆盖范围**：Viper V2/V3 Pro / Ultimate、DeathAdder V2/V3 Pro、Basilisk V3 Pro / Ultimate / X HyperSpeed、Cobra Pro、Naga Pro / V2 Pro、Orochi V2、HyperPolling Dongle、BlackWidow V3/V4 Mini & Pro、DeathStalker V2 Pro、BlackShark V2 Pro / Barracuda X 等无线接收器。
- **帧结构**：90 字节 HID Feature Report（`HidD_SetFeature` → 延时 20–50 ms → `HidD_GetFeature`）：
  - `buf[0] = 0x00`（请求状态；回包 `0x02` 成功、`0x01` 忙、`0x04` 休眠/离线、`0x05` 不支持）
  - `buf[1] = transactionId`（现代无线鼠 `0x1F`、无线耳机 `0x3F`、无线键盘 `0x9F`、兼容旧款 `0xFF`）
  - `buf[5] = 0x02`（Data Size），`buf[6] = 0x07`（Power Command Class）
  - `buf[7] = 0x80`（Get Battery Level）：回包 `buf[9]` 为 `0..255`，换算 `round(buf[9] * 100.0 / 255.0)`
  - `buf[7] = 0x84`（Get Charging Status）：回包 `buf[9]` 或 `buf[11]`（按机型对齐 OpenRazer 字段，非零即充电中）
  - `buf[88]`：`buf[2..87]` 的逐字节 XOR 校验和。
- **在线态判定**：回包 `buf[0] == 0x04`（Timeout/Sleep）或电量与充电同时全 0 且无响应时标记为离线/休眠。

---

### 协议族 3 — Compx / CX52850 / Nordic 公模 17 字节协议（国产与轻量电竞鼠标主力）
- **覆盖范围**：Pulsar（X2 / X2V2 / X2H / Xlite V3）、Lamzu（Atlantis / Maya / Thorn）、VGN / VXE（蜻蜓 F1 / R1 系列）、ATK（F1 / X1 / Z1 系列）、Darmoshark 达摩鲨（M3 / M3S）、Zaopin 枣品（Z1 / Z2）、Kysona、Ninjutso（Sora 系列）、Attack Shark、Incott、迈从部分 Compx 无线鼠等（按已验证 VID/PID 白名单匹配，如 `0x3554` / `0x3710` / `0x373B` / `0x373E` / `0x25A7` 等）。
- **帧结构**：17 字节 HID 报告（Report ID `0x08`，Sub-Command `0x04` 电源状态查询）：
  - 请求：`08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49`
  - 校验规则：17 字节无符号累加和满足 `sum(buf[0..16]) & 0xFF == 0x55`。
  - 回包校验通过后：`buf[6]` = 电量百分比（`0..100`）；`buf[7]` = 充电/有线标志（`1` 为充电/有线，`0` 为无线供电）；`buf[8..9]` = 大端电池电压（mV）。

---

### 协议族 4 — 华硕 ASUS ROG 无线键鼠与 Omni 接收器（`VID 0x0B05`）
- **覆盖范围**：ROG Azoth 夜魔、Falchion 魔导士、Scope II 96 游侠 2、Claymore II、Harpe Ace 龙鳞、Gladius III 战刃 3、Keris II 月刃 2、Chakram、Spatha 及 **ROG Omni Receiver**（`PID 0x1ACE` 等，Usage Page `0xFF00` / `0xFF02`）。
- **帧结构**：64 字节 HID Output/Input 报告：
  - 标准 ROG 电池查询：请求 `[0x00, 0x12, 0x07, ...]`（或 Omni 接收器扩展帧 `0xCC 0x12` 查询已配对槽位）；
  - 回包匹配 `resp[1] == 0x12 && resp[2] == 0x07` 时：`resp[5]` = 电量百分比（`0..100`），`resp[10] > 0` = 充电中。

---

### 协议族 5 — 海盗船 Corsair Bragi / Slipstream 与 VOID（`VID 0x1B1C`）
- **覆盖范围**：K57 / K65 Plus / K70 Pro Mini / K100 Air Wireless、Dark Core / Harpoon / Ironclaw / Katar / M75 Wireless、Slipstream 一拖多接收器、Virtuoso / HS70 / HS80 / VOID Wireless 耳机。
- **帧结构**：
  - **Bragi 64 字节协议**（键鼠 / Slipstream / Virtuoso / HS80）：发送 `GET_PROPERTY`（命令 `0x02`）查询属性 `0x0F`（电量，返回小端 `uint16`，范围 `0..1000`，除以 10 得百分比）与 `0x10`（充电/供电状态）；支持通过子设备路由字节读取 Slipstream 接收器下多台配对设备。
  - **VOID 经典协议**：发送 2 字节命令 `0xC9 0x64`（Report ID `0xC9`, Cmd `0x64`），解析回包中的电量百分比与充电位。

---

### 协议族 6 — 赛睿 SteelSeries 无线键鼠与 Arctis / Nova 耳机（`VID 0x1038`）
- **覆盖范围**：Aerox 3 / 5 / 9 Wireless、Prime Wireless、Rival 3 / 650 Wireless、Apex Pro Mini / TKL Wireless（Usage Page `0xFFC0`）、Arctis 1 / 7 / 7+ / 9 / Pro / Nova 7 / Nova Pro Wireless。
- **帧结构**：
  - **现代无线键鼠**：发送查询字节 `0x92`（或固件变体 `0xD2`），回包值字节 `v`：`charging = (v & 0x80) != 0`，`percent = clamp(((v & 0x7F) - 1) * 5, 0, 100)`。
  - **Arctis / Nova 无线耳机**：经典 Arctis 7/9 发送 `0x06 0x18`，Nova Pro / 基站协议发送 `0x06 0xB0`，按对应 PID 解析电量与在线态。

---

### 协议族 7 — 极度未知 HyperX 无线键鼠与耳机（`VID 0x03F0` / `0x0951`）
- **覆盖范围**：Pulsefire Haste 2 / Dart Wireless、Cloud II / Cloud III / Cloud III S / Cloud Alpha / Cloud Flight Wireless。
- **帧结构**：
  - **Pulsefire Haste 2 Wireless（`0x03F0`, Usage Page `0xFF00`, 64B）**：发送 `0x50 0x02`，回包 `0x51 0x02` 时 `in[2]` = 电量百分比、`in[3] != 0` = 充电中、`in[8]` = 在线唤醒标志。
  - **Cloud Alpha Wireless（Usage Page `0xFF43`）**：发送 `0x21 0xBB <CMD>`（`0x0B` 电量、`0x0C` 充电、`0x03` 连接态），回包 `in[3]` 为结果值。
  - **Cloud III / Cloud III S Wireless（Usage Page `0x01C0`）**：发送 `0x0C 0x02 0x03 0x01 0x00 0x06` 查询电量/电压，同时兼容监听 `0x0D 0x02 0x03 0x00` 主动电量与插拔事件。

---

### 协议族 8 — 雷柏 Rapoo 2.4G / 5.8G 被动心跳协议（`VID 0x24AE`，零写入）
- **覆盖范围**：支持状态心跳广播的雷柏无线键鼠接收器（VT9 / VT9Pro / VT3 / VT1 / MT760 等，Usage Page `0xFF00` Usage `0x0002` / `0x000E`）。
- **帧结构（纯被动监听，不主动发包）**：设备每约 3 秒主动推送 19 字节 Input Report `0x07`：
  - `buf[0] == 0x07`
  - `buf[7]`：供电态（`1` 放电，其余有效充电态按位解析）
  - `buf[8]`：精确电量百分比（`0x00..0x64`）
  - `buf[18]`：Bit 7 = 射频在线标志（`1` 在线），低 7 位 = RSSI 信号强度。
- **校验防误读**：严格校验长度、Report ID `0x07`、`buf[8] <= 100` 及 CPI 字段合理区间。

---

### 协议族 9 — Glorious 无线鼠被动广播协议（零写入）
- **覆盖范围**：Glorious Model I 2 / O / D Wireless 等支持 `0xFF00` 状态广播的接收器。
- **帧结构（纯被动监听）**：Input Report `0x06 0xFB <percent> <flags> ...`，直接解析 `<percent>`（`0..100`）。

---

### 协议族 10 — 卓威 BenQ Zowie & Endgame Gear 无线电竞鼠
- **BenQ Zowie（`VID 0x04A5`，EC-DW / U2-DW / FK-DW / CW 系列）**：向厂商 HID 节点发送只读查询 `0x08 0xB4 0x15 ...` 解析回包电量/电压。
- **Endgame Gear（`VID 0x3367`，XM2we / XM2w / OP1 4K 系列）**：通过已验证的只读特征报 `0xA1` / `0xB4` 获取电池电量与充电状态。

---

### 协议族 11 — 主流三模无线机械键盘公开协议族（白名单限定）
- **覆盖范围与诚实边界**：
  - **迈从 MCHOSE（G75 / G87 / K87 等已验证 PID）**：`Usage Page 0xFF00/0xFFFF` 64 字节 Feature Report 命令 `0x83` 电量查询。
  - **Akko / MonsGeek / NuPhy / 狼蛛 AULA（已验证 PID 映射）**：仅对已公开核验的 64 字节 Feature Report 映射生效，响应必须通过回显头与 `0..100` 边界校验。
  - **Keychron（`VID 0x3434`）**：原厂 2.4G Keychron Link 固件默认不在 2.4G 通道上报电量（仅蓝牙模式上报）；若刷写支持 QMK 扩展查询命令 `0xA4` 的社区固件，则命中 L2 读取，否则 L1 诚实标注「接收器已接入 / 暂不支持电量读取」。

---

### 协议族 12 — 2.4G 无线游戏手柄原生协议
- **Xbox 无线适配器（Microsoft 2.4G 专有无线，`VID 0x045E`）**：优先调用 Windows 官方现代 **`Windows.Gaming.Input.RawGameController`**（启动预热约 100ms 异步枚举），直接获取 `IsWireless`、精确子手柄 `PID`（映射如 `0x0B00` Elite Series 2 / `0x0B12` Series X|S 等真实型号）与 `TryGetBatteryReport()` 精确百分比及充放电状态；通过 PnP 父节点隔离 `PID_02E6 / 0x02FE / 0x02F9` 适配器下派生的全部子 HID 节点（含 `0x0B00` 手柄与 `0x0B02` 辅助键盘接口），并按物理父总线与蓝牙专属 PID 严格区分 2.4G 与蓝牙（蓝牙连入手柄绝不重复生成 2.4G 条目，可借用 WGI 补齐蓝牙电量）。仅在 WGI 无返回时回退至 `xinput1_4.dll`（`XInputGetState` + `XInputGetBatteryInformation` 4 档映射，且排除有线 `0x01` 并兼容 Win11 24H2 `xinputhid` 下在线却报 `0x00` 的异常场景）。
- **Sony DualShock 4 / DualSense（`VID 0x054C`）**：纯被动解析标准 Input Report `0x01`（DS4 位于 Payload Byte 30，低 4 位为 0–10 档电量、Bit 4 为 USB 供电标志；DualSense 位于 Payload Byte 53–54 电量档位与充电标志）。
- **第三方 2.4G X360 伪装接收器边界（如飞智 `VID_045E&PID_028E` 纯 XInput 模式）**：部分第三方 2.4G 手柄在 PC XInput 模式下将全部 USB 接口声明为微软有线 Xbox 360 专有类（`Class 0xFF`、`xusb22.sys` 独占，无任何 `Class 0x03` 厂商 HID 端点或标准 HID 电源页），且 `XInputGetBatteryInformation` 恒返回 `BATTERY_TYPE_WIRED (0x01)` 与满电假值。此类设备在无驱动替换前提下无法无侵入读取真实电量与远端开关机态，因此严格保持诚实 L1「接收器已接入 / 暂不支持电量」，并依据 `BusReportedDeviceDesc` / 序列号元数据还原真实第三方品牌（如 `Flydigi`）而非按 `VID_045E` 误归属 `Microsoft`。

---

## 四、未知接收器的诊断扩展闭环

针对当前未在 L2 白名单中覆盖的新款 2.4G / 5.8G / 星闪接收器，L1 层会自动识别其基础信息（或在「管理外部 USB 设备」中由用户一键纳管），详情页提供 **「复制接收器诊断特征」**（仅包含去敏后的 `VID/PID/REV`、全部 HID `UsagePage/Usage/ReportLength` 与接口描述，不含隐私信息），便于后续以最小成本持续补充新的 L2 协议适配器。
