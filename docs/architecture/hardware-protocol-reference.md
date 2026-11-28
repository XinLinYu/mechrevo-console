# 机械革命电竞控制台（GM6PQ7X）底层硬件协议与寄存器参考

本文档整理自面向 **MECHREVO 旷世 16 Pro (`GM6PQ7X`)** 的底层硬件通信通道分析与实机验证结果，涵盖内核 ACPI EC 驱动 IOCTL、ACPI WMI 事件、UEFI NVRAM 变量、NVAPI 与显示校色接口，作为自研**独立硬件引擎**的实现契约。

---

## 一、底层传输通道（内核驱动 / WMI / UEFI）

### 1.1 `\\.\ACPIDriver` (`UWACPIDriver.sys`) IOCTL 通道
通过 Win32 `CreateFile("\\\\.\\ACPIDriver", GENERIC_READ|GENERIC_WRITE, FILE_SHARE_READ|FILE_SHARE_WRITE, OPEN_EXISTING)` 与 `DeviceIoControl` 访问 EC RAM、ACPI 方法与 SMAPCTable（全局互斥锁 + 每次 EC 读写后 10 ms 稳定延时）：

| IOCTL 名称 | 十进制值 | 十六进制值 | 输入缓冲 | 输出缓冲 |
| :--- | ---: | :--- | :--- | :--- |
| `IOCTL_GPD_ACPI_ECREAD` | `2621482120` | `0x9C402408` | `int32[1] { addr }` (4B) | `int32` 低 8 位 `out & 0xFF` |
| `IOCTL_GPD_ACPI_ECWRITE` | `2621482124` | `0x9C40240C` | `int32[2] { addr, data }` (8B) | `int32` (4B) |
| `IOCTL_GPD_ACPI_PEREAD` | `2621482144` | `0x9C402420` | `int32[1] { addr }` (4B) | `int32` PCI DWORD |
| `IOCTL_GPD_ACPI_SMAPCTABLE` | `2621482240` | `0x9C402480` | 读：`byte[2] { 0xBB, offset }`；写：`byte[] { 0xAA, ...data }` | `byte[4]` |
| `IOCTL_GPD_ACPI_CUSTOMCTL` | `2621482244` | `0x9C402484` | `int32[2] { FourCC(name), input }` (8B) | `int32` 低 8 位 |

### 1.2 ACPI WMI 事件与备用 EC 读写通道 (`root\WMI`)
- **EC 备用读写**：`AcpiTest_MULong.InstanceName='ACPI\PNP0C14\1_1'` -> `GetSetULong(Data)`
  - 读：`Data = 0x10000000000UL + addr`，返回 `Return & 0xFF`
  - 写：`Data = (value << 16) + addr`
- **硬件快捷键 / EC 异步扫描码订阅**：WQL `SELECT * FROM AcpiTest_EventULong` (`root\WMI`)
  - `1` CapsLock / `2` NumLock / `3` ScrollLock / `4` TouchpadOn / `5` TouchpadOff
  - `59..63` 键盘背光亮度 `0..4` 档
  - `64` Win 键锁定 / `65` Win 键解锁
  - `164` 飞行模式 / `167` 风扇强冷状态变更 / `169` LCD 切换 / `172` EC 退出强冷
  - `176` Fn 模式切换键 / `179` 背光档位变化 / `180` 背光开关变化
  - `183` 麦克风静音切换 / `184` Fn 键锁定状态变化 / `186` 唤起控制台
  - `187` 高温安全保护 / `188` WhisperMode 更新 / `195` 合盖 / `196` 开盖 / `200` 温控保护 / `201` 自定义模式热键

### 1.3 UEFI NVRAM 变量通道（独显直连 MUX / BIOS 标志）
- 需提升进程令牌权限：`SeSystemEnvironmentPrivilege`（并支持 `SeBackupPrivilege` / `SeRestorePrivilege`）
- **变量名**：`UniWillVariable`
- **命名空间 GUID**：`{9f33f85c-13ca-4fd1-9c4a-96217722c593}`
- **Win32 API**：`GetFirmwareEnvironmentVariableW` / `SetFirmwareEnvironmentVariableW`
- **核心字段（`UniwillNvramStruct`，打包顺序布局）**：
  - `OemDisplayMode`（**独显直连 MUX，Intel GM6PQ7X**）：`0x04` = `Intel_Dynamic`（混合输出），`0x02` = `Intel_dGPU_only`（独显直连），`0xFF` = 不支持（重启生效）
  - `PowerMode`：开机默认运行模式（`0` 办公 / `1` 均衡 / `2` 狂暴 / `3` 自定义）
  - `ACRecoveryStatus` / `ACRecoverySupport`：BIOS 级通电自启恢复
  - `OverClockRecoveryFlag`：BIOS 异常重启超频自动回滚标志
  - `ApExistFlag` / `FnKeyStatus` / `BatteryLimitation` / `ChargeMaximumLimit` / `ChargeMinimumLimit`
  - `ICpuCoreVoltageOffsetValue` / `ICpuCoreVoltageOffsetNegativeValue`（CPU 核心电压偏移）

---

## 二、6 大功能模块精确寄存器与 API 映射表

### 模块 1 · 常规设置
| 功能项 | 底层实现机制（精确地址/位） |
| :--- | :--- |
| **Win 键锁定** | 读状态：EC `1896` (`0x0768`) `bit 0`；切换触发：EC `1895` (`0x0767`) 置 `bit 0 = 1`；同步写入 `HKLM\SOFTWARE\OEM\GamingCenter2\MySetting\WinKeyLock` |
| **USB 关机充电** | EC `1895` (`0x0767`) `bit 4`（`1` 开启 / `0` 关闭） |
| **触控板开关 / LED** | Session 1 读取 Windows 精确式触控板状态（`PrecisionTouchPad\Status\Enabled`），通过热键模拟 `Win + LCtrl + F24` 切换并回读校验；EC `1958` (`0x07A6`) `bit 6` / `bit 3` 为硬件标志位 |
| **Fn 键锁定** | EC `1870` (`0x074E`) `bit 4` + UEFI `FnKeyStatus` |
| **AC 断电恢复** | 若 BIOS `ACRecoverySupport == 1` 写 UEFI `ACRecoveryStatus`；否则读写 EC `1830` (`0x0726`) `bit 3` |
| **独显直连 (MUX)** | 读写 UEFI `UniWillVariable.OemDisplayMode`（Intel 平台：`2` 独显直连 / `4` 混合输出），写入前校验字节长度并提示重启 |
| **Wi-Fi / 蓝牙** | WinRT `Windows.Devices.Radios.Radio`（`RadioKind.WiFi = 1`, `RadioKind.Bluetooth = 3`） |
| **内置摄像头** | Win32 PnP 设备启停（`Class=Camera`, `FriendlyName=*Webcam*/*Camera*`） |
| **屏幕亮度** | WMI `root\WMI\WmiMonitorBrightness`（读）与 `WmiMonitorBrightnessMethods.WmiSetBrightness`（写） |
| **扬声器 / 麦克风静音** | Windows CoreAudio `IMMDeviceEnumerator` -> `IAudioEndpointVolume` |
| **一键息屏** | Session 1 执行 `SendMessageW(HWND_BROADCAST, WM_SYSCOMMAND, SC_MONITORPOWER (0xF170), 2)` |
| **键盘定时熄屏** | Session 1 键鼠空闲监测 (`GetLastInputInfo`)，超时经 IPC 置位 EC `1932 bit 1`，任意输入即时点亮 |
| **独显电源管理** | NVAPI 电源策略接口 + 注册表 `DGpuPowerManagement` |

### 模块 2 · 性能与散热（RAM Fan 1.5 + 功耗墙 + GPU 调节）
| 功能项 | EC 寄存器 / API 精确定义 |
| :--- | :--- |
| **运行模式 & 风扇强冷** | EC **`1873` (`0x0751`, `ADDR_MAFAN_CONTROL_BYTE`)**：<br>• 均衡 (`1`)：`0x00`（强冷叠加 `bit 6 = 0x40`）<br>• 办公 (`0`)：`0xA0`（`160`，强冷叠加 `bit 6 = 0x40`）<br>• 狂暴 (`2`)：`0x10`（`16`，强冷叠加 `bit 6 = 0x40`）<br>• 自定义模式激活标志：EC `1798` (`0x0706`) 写 `65`（开启）/ `64`（关闭）<br>• 电源指示灯与静音/强效状态：EC `1957` (`0x07A5`) `bits 0..1` LED、`bit 2` 静音、`bit 4` OverBoost、`bit 7` 高功率 |
| **CPU PL1 / PL2 / PL4** | EC **`1923` (`0x0783`)** = PL1 (W)、**`1924` (`0x0784`)** = PL2 (W)、**`1925` (`0x0785`)** = PL4 (W)；默认值读取自 `1840..1847`（均衡/办公）与 `1959..1962`（狂暴），并强制维持 `PL1 <= PL2 <= PL4` |
| **CPU TCC 温度墙偏移** | EC **`1926` (`0x0786`)** = `offset | 0x80`（默认读取自 `2008..2010`） |
| **CPU 核心电压偏移** | UEFI `UniWillVariable`：`ICpuCoreVoltageOffsetValue`（正偏移）与 `ICpuCoreVoltageOffsetNegativeValue`（负偏移 mV） |
| **风扇切换平滑速率** | EC **`1927` (`0x0787`)** = `(ms / 100) | 0x80` |
| **GPU cTGP / Dynamic Boost** | EC **`1859` (`0x0743`)**：`bit 0` DB 功能使能、`bit 1` DB 开关、`bit 2` cTGP 使能<br>EC **`1860` (`0x0744`)** = `cTGP - DefaultTGP`；**`1861` (`0x0745`)** = TotalProcessingPowerTarget；**`1862` (`0x0746`)** = DynamicBoost 最大增量 (0..25W) |
| **GPU 超频 / 温墙 / WhisperMode** | NVAPI（`GPUInfoDLL.dll` / `nvapi64.dll`）：核心/显存频偏、温墙策略、WhisperMode 与 EC `1989` (`bits 5..6`)、`1990` (`bits 0..1`) |
| **RAM Fan 1.5 16 点风扇表** | CPU：UpT `3840..3855`（末项 `0xFF`）、DownT `3856..3871`、Duty `3872..3887`（**存储值 = `Duty% * 2`**）<br>GPU：UpT `3888..3903`、DownT `3904..3919`、Duty `3920..3935`（**存储值 = `Duty% * 2`**）<br>双风扇独立/联动开关：EC `1989` (`0x07C5`) `bit 7`（`0x80` 独立 / `0x00` 联动）<br>加载 EC 出厂表握手：`3935` 写模式（`1` 狂暴 / `2` 均衡 / `3` 办公），`3933=253, 3934=201`，轮询直至值变更后读出 |
| **四重安全护栏** | ① 检测 Windows System 日志 `EventID=41`（异常断电/蓝屏）及 BIOS `OverClockRecoveryFlag==1` 自动重置默认配置；② 离电 (`ACLineStatus==0`) 自动禁止高功耗超频与 Dynamic Boost；③ 风扇曲线单调递增与 ≥85°C 最低安全转速钳位；④ UEFI 写入前结构校验与二次确认 |
| **应用配置绑定** | 在 Session 1（`Mechrevo.TrayOsd` / `Mechrevo.Console`）以**进程生命周期**驱动（`AppBindingEvaluator`）：按运行中进程集合匹配规则，采用高功耗档位优先策略、尊重运行期手动改档、联动离电保护、进程全部退出后自动还原基线模式，并通过右下角 Windows 原生 Toast 通知反馈 |

### 模块 3 · 键盘背光（`KeyboardType=1`, 单区 EC RGB）
- **总开关（禁用位）**：EC **`1932` (`0x078C`) `bit 1`**（`1` = 熄灭，`0` = 点亮）
- **AC / DC 独立 5 档亮度（0..4）**：EC **`1932` (`0x078C`) `bits 4..7`**
  - `bit4 = 1`；Level `0..4` 对应 `bits[5..7]`：`0→000`、`1→100`、`2→010`、`3→110`、`4→001`
  - 插拔电源自动在 `_AC_LightLevel` 与 `_DC_LightLevel` 间切换，并与 Fn 扫描码 `59..63` 双向同步
- **单色静态 RGB**：
  - 写入 EC `1897` (R: `0..50`)、`1898` (G: `0..50`)、`1899` (B: `0..50`)（含 30 色白平衡校准映射）
  - EC `1895` (`0x0767`) 置 **`bit 5 = 1`** 生效
- **彩虹循环**：`1897..1899` 清零，EC `1895` 置 **`bit 7 = 1`**（停止则清零 `bit 7`）
- **呼吸灯效**：EC **`1989` (`0x07C5`) `bits 0..2`**（`0` 停，`1..4` 呼吸色档）
- **多色渐隐轮换**：后台平滑插值定时器循环下发多色 `SetRGBColor`

### 模块 4 · 电池健康与状态（`BatteryProtection2` + Win32 Battery IOCTL）
- **三档健康保护**：EC **`1958` (`0x07A6`) `bits 4..5`**
  - 高性能（100%）：`bit4=0, bit5=0`
  - 均衡（80%）：`bit4=1, bit5=0`
  - 长寿（60%）：`bit4=0, bit5=1`
- **自定义充放电上下限**：
  - 上限：EC **`1977` (`0x07B9`)** 低 7 位（`0` 表示 `100%`，其余 `50..99` 保留 `bit 7`）
  - 下限：EC **`2000` (`0x07D0`)** 低 7 位（`1..95`，`0` 表示默认 `95%`，保留 `bit 7`）
- **电池遥测**：EC 循环次数 `((EC[1191] << 8) | EC[1190])`、EC 告警 `EC[1172]`、温度 `EC[1186]`、RSOC `EC[1195]`、适配器功率档 `EC[1183] & 0x78`；结合 Win32 `IOCTL_BATTERY_QUERY_INFORMATION/STATUS` 获取设计容量、满充容量、实时电压 (mV) 与充放电功率 (mW)。

### 模块 5 · 显示色彩与出厂校色（GDI32 LUT + Magnification + WCS ICC）
- **Gamma / 色温 / RGB / 亮度**：通过 `EnumDisplayMonitors` + `CreateDC` + GDI32 `SetDeviceGammaRamp` 写入 256 级 16-bit RGB LUT（色温采用 Tanner 普朗克黑体近似公式，亮度与 Gamma 按 `pow(i/256, 1/gamma)*65535 + offset` 计算）。
- **饱和度 / 对比度矩阵**：通过 `Magnification.dll` 的 `MagInitialize` + `MagSetFullscreenColorEffect` 施加 5×5 `MAGCOLOREFFECT` 色彩矩阵（饱和度权重 `0.3086 / 0.6094 / 0.0820`）。
- **出厂色彩校正 (WCS ICC)**：探测本机 `BOE0A3B` 面板对应的 `.icm` 档案（位于原厂 `ICCProfile\` 与 Windows 色彩目录），通过 `Mscms.dll` 的 `WcsSetCalibrationManagementState(true)`、`InstallColorProfile`、`WcsSetUsePerUserProfiles(0)` 与 `WcsSetDefaultColorProfile(SYSTEM_WIDE, deviceKey, CPT_ICC, CPST_RGB_WORKING_SPACE, 0, file)` 实现出厂校色加载与还原。

### 模块 6 · 实时硬件监控与 SMBIOS
- **双风扇实时转速与占空比**：
  - CPU 风扇：`RPM = (EC[1124] << 8) | EC[1125]`，`Duty% = EC[1883] / 2`
  - GPU 风扇：`RPM = (EC[1132] << 8) | EC[1131]`，`Duty% = EC[1884] / 2`
  - 风扇异常告警：`EC[1857]`
- **GPU / CPU / 内存 / 磁盘 / 网络 / SMBIOS**：
  - NVIDIA GPU：NVAPI（温度、占用、核心/显存频率、P-State、显存、功耗）
  - CPU：PDH / 性能计数器 + WMI / ACPI Thermal Zone
  - 内存：`GlobalMemoryStatusEx`；SMBIOS：`GetSystemFirmwareTable('RSMB')` + WMI；磁盘 SMART：Win32 `IOCTL_STORAGE_QUERY_PROPERTY`；网络：`NetworkInterface.GetIPv4Statistics()` 速率差分。
