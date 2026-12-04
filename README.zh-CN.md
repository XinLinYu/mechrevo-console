<div align="center">

<img src="docs/images/logo.png" alt="机械革命控制台 Logo" width="84" height="84" />

# 机械革命控制台 · Mechrevo Console

**更轻、更快、更顺手的机械革命笔记本开源控制中心 —— 原生 Windows 11（WinUI 3 + .NET 8 + C++20）打造。**

打开免弹 UAC、关窗即释放内存，开机实态同步并一站式管理性能档位、自定义双风扇曲线、游戏自动切档、独显直连、键盘背光、电池养护、屏幕校色与 **无线外设（蓝牙 + 2.4GHz USB 接收器）任务栏实时电量** —— 而且**无需卸载原厂控制台**，随时一键完整还原。

<p>
  <a href="https://github.com/XinLinYu/mechrevo-console/releases/latest">
    <img src="https://img.shields.io/github/v/release/XinLinYu/mechrevo-console?style=flat-square&color=14B8A6&label=%E6%9C%80%E6%96%B0%E7%89%88%E6%9C%AC" alt="最新版本" />
  </a>
  <a href="https://github.com/XinLinYu/mechrevo-console/releases">
    <img src="https://img.shields.io/github/downloads/XinLinYu/mechrevo-console/total?style=flat-square&color=0D9488&label=%E4%B8%8B%E8%BD%BD%E9%87%8F" alt="总下载量" />
  </a>
  <a href="https://github.com/XinLinYu/mechrevo-console/actions/workflows/release.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/XinLinYu/mechrevo-console/release.yml?style=flat-square&label=%E6%9E%84%E5%BB%BA%E7%8A%B6%E6%80%81" alt="构建状态" />
  </a>
  <img src="https://img.shields.io/badge/%E7%B3%BB%E7%BB%9F-Windows%2010%20%2F%2011%20x64-0078D6?style=flat-square" alt="Windows 10/11 x64" />
  <img src="https://img.shields.io/badge/%E6%8A%80%E6%9C%AF%E6%A0%88-WinUI%203%20%C2%B7%20.NET%208%20%C2%B7%20C%2B%2B20-512BD4?style=flat-square" alt="WinUI 3 .NET 8 C++20" />
  <a href="LICENSE">
    <img src="https://img.shields.io/github/license/XinLinYu/mechrevo-console?style=flat-square&color=22C55E&label=%E5%BC%80%E6%BA%90%E5%8D%8F%E8%AE%AE" alt="MIT 开源协议" />
  </a>
</p>

<p>
  <a href="README.md">English</a> &nbsp;·&nbsp; <strong>简体中文</strong>
  &nbsp;&nbsp;|&nbsp;&nbsp;
  <a href="https://github.com/XinLinYu/mechrevo-console/releases/latest"><strong>下载最新版</strong></a>
  &nbsp;·&nbsp;
  <a href="#核心功能一览">核心功能</a>
  &nbsp;·&nbsp;
  <a href="#适用机型与安全保护">适用机型</a>
  &nbsp;·&nbsp;
  <a href="#从源码自行编译">源码编译</a>
</p>

<br />

<img src="docs/images/overview-dark.png" alt="机械革命控制台 · 暗黑模式首页总览" width="100%" />

</div>

---

## 为什么选择机械革命控制台？

相比原厂自带控制软件体积臃肿、打开频繁弹管理员权限提示、后台常驻进程过多，**机械革命控制台**以原生轻量化、交互流畅度与硬件安全为核心从零重构：

| 对比维度 | 机械革命控制台（开源重构版） | 原厂控制台 |
| :--- | :--- | :--- |
| **启动与内存占用** | 点击直进**免弹 UAC**；关窗自动释放主界面内存，仅保留轻量托盘助手 | 多后台进程常驻，启动偏慢或反复弹窗 |
| **性能与风扇调校** | 四档性能模式（动态读取本机 EC 功耗标定）、写前实时 SmartAPC 显卡功耗护栏、功耗墙/频偏微调、自由拖拽双风扇曲线与 **`ApExist` 握手 + 16 点全量回读校验、失败自动回滚与 85°C 高温转速兜底** | 预设较少，调节自由度有限 |
| **游戏自动切档** | 一键导入 **Steam / Epic / Ubisoft / EA** 本地游戏并展示真实图标；游戏内允许手动切档，退出后自动还原启动前模式 | 需手动配置或缺失 |
| **无线外设与任务栏电量** | 统一「**无线外设**」页（经典/低功耗蓝牙 + 2.4GHz USB 接收器 L1/L2 探测，10 类 SVG + 双层液体波浪球）+ **任务栏右侧电量挂件**（6 种样式、自动避让、动效浮窗） | 无此功能 |
| **界面与操作体验** | 原生 WinUI 3 翡翠青扁平视觉、日间铝感键盘、响应式校色画布、随主题自适应 DPI 的 Lucide OSD、240Hz GPU 动效（空闲自动降耗）与 `Ctrl + K` 秒搜 | 传统界面 |
| **安全与可逆性** | **硬件实态初始化**（默认保持本机当前状态不覆写）、三态诚实状态（`暂未获取` / `当前机型不支持` / `仅可查看`）、统一提权二次确认弹窗、**三层适配门禁与独立权威授权**及 **免 UAC 双向运行权交接** | 卸载或恢复繁琐 |

---

## 界面实景预览

| 日间浅色模式 | 性能调校与自定义风扇曲线 |
| :---: | :---: |
| ![日间浅色模式](docs/images/overview-light.png) | ![性能与散热](docs/images/performance-dark.png) |
| **键盘背光实时预览与双场景亮度** | **显示观感预设与出厂校色** |
| ![键盘背光](docs/images/lighting-dark.png) | ![显示与色彩](docs/images/display-dark.png) |
| **蓝牙设备信息与任务栏电量配置** | **Windows 任务栏 6 种可选蓝牙电量样式** |
| ![蓝牙与任务栏配置](docs/images/bluetooth-taskbar-dark.png) | ![任务栏蓝牙电量 6 种样式](docs/images/taskbar-styles-dark.png) |

---

## 核心功能一览

- **首页总览**：一屏掌握整机运行模式、处理器与显卡实时状态、双风扇转速、电池健康、键盘灯效及常用快捷开关；左上角标题栏动态显示当前电脑真实型号。
- **性能与散热**：支持办公静音、智能均衡、狂暴性能、自定义四档切换与一键强冷，动态展示本机 EC 出厂功率标定与 PL1/PL2/PL4/GPU TGP 功耗上限；提供处理器功耗墙、Intel/AMD 温度墙偏移、AMD VRM 电流释放（仅确认插电时）、核心电压微调（AMD 等不支持机型自动标识「当前机型不支持」）、显卡频偏/动态加速（内置**写前实时 SmartAPC 校验**，拒绝 OEM 与驱动上限冲突或沿用陈旧缓存）、带驱动失败回滚的 WhisperMode 2.0，以及支持自由拖拽节点的独立/联动双风扇曲线 —— 内置 **`EC[1857]` `ApExist` 握手接管、拖动曲线自动切换自定义模式、16 点全量回读校验与写入失败自动回滚**。
- **应用绑定与一键导入平台游戏**：
  - 内置「**导入平台游戏**」，自动识别本机已安装的 **Steam、Epic、Ubisoft Connect、EA** 游戏并显示真实 `.exe` 应用图标，支持按平台筛选与多候选主进程切换。
  - 同时支持拖入 `.exe` / 桌面快捷方式（`.lnk`）或从运行中程序快速添加。
  - 打开绑定游戏自动切入高性能模式（游戏期间随时允许手动切档不抢控），所有绑定游戏退出后**一律自动还原至启动前模式**，下次打开照常触发，并弹出原生 Windows 系统通知。
- **无线外设与 Windows 任务栏实时电量**：
  - 全新「**无线外设**」一级模块，统一支持**经典/低功耗蓝牙**与 **2.4GHz USB 无线接收器**（L1 在线识别 + L2 跨进程命名互斥 HID 电量探测），严格以 Windows 权威链路为准，根除已断开 BLE 外设误报在线的幽灵连接；并内置事件驱动发现与短休眠宽限保持机制。
  - 完整展示设备类型、品牌型号、固件版本、信号及真无线耳机分仓电量，绘制 10 类极简设备 SVG 矢量轮廓，详情页配备圆圈内**双层交错液体波浪**充电动画。
  - **Windows 任务栏右侧电量条**：固定展示在任务栏「展开后台图标（`^`）」左侧，自动左避让已有的第三方图标；提供 **6 种可选样式**、带矢量指示箭头的扁平动效浮窗、全屏自动隐藏，并搭配随主题自适应 DPI 的 Lucide 快捷键 OSD 浮层。
- **键盘背光**：全尺寸键盘实时预览（日间模式采用金属铝感视觉），支持常亮、呼吸、彩虹流光、定时轮播，**插电与用电池两套亮度分开记忆**，支持合盖睡眠或闲置自动熄灯省电。
- **电池养护**：提供 `100% 满充`、`80% 均衡`、`60% 长寿` 三档健康模式以及自定义充放电上下限，长期插电办公或玩游戏也能延缓电芯老化。
- **显示与色彩**：响应式色彩校准画布，内置标准、鲜艳、网页阅读、影音视频、护眼低蓝光、影院、摄影修图 7 套观感预设，支持色温、鲜艳度、对比度、伽马与三原色实时微调，并同步 Windows WCS ICC / GDI32 Gamma 真实状态。
- **常规与显卡**：同时兼容 **Intel 与 AMD 平台独显直连（MUX）** 编码，通过 Session 1 内屏活动路径（`QueryDisplayConfig`）拓扑持久化缓存将「当前内屏输出 / 待重启目标 / 软件切换能力」三元分离（固件未暴露软件切换接口时诚实展示为「**仅可查看**」并附 BIOS 调整指引）；当硬件操作确实需要更高权限时，弹出**统一二次确认提权弹窗**（推荐开启独立接管 / 仅本次以管理员身份重启 / 取消），无需用户手动关闭重开。同时以字段级原子补丁管理 Win 键锁定、触控板开关、写后回读校验的关机 USB 供电、Fn 功能锁、通电自动开机、摄像头、快捷键 OSD 与一键息屏。
- **硬件实态初始化、免 UAC 双向交接、安全护栏与深度诊断**：
  - **全量硬件实态初始化**：冷启动同步真实 EC、UEFI、WCS ICC、GDI32 Gamma 与系统开关状态；后台服务默认开机模式为「**保持本机当前状态**」而不擅自覆写；各硬件项清晰区分「暂未获取（可重试）」「当前机型不支持」与「仅可查看」。
  - **免 UAC 双向运行权交接**：完成一次无损接管后，**彻底退出**或关闭「开机自启」会先锁定本方 EC 写入、释放 `ApExist` 并经端口/PID 核验交还给原厂后台服务（切回原厂控制台不再转圈）；再次打开本软件时后台服务免 UAC 静默接管，全程保证单写入者互斥，安装或交接失败时支持原子回滚核验。
  - **三层机型适配门禁与独立权威授权**：动态识别本机真实型号与面板，已实机验证机型直接放行；同方系机械革命其他机型的**试验性兼容模式**授权独立存放在跨进程互斥锁保护的权威文件（`console-state.json.consent.json`）中，绝不因普通配置保存或旧备份恢复而重新授信，非适配电脑自动锁定保护。
  - **一键去敏深度诊断与结构化运行日志**：严格只读、零写入采集原厂能力矩阵、结构校验后的 UEFI `Win32Error` 及候选变量、纯托管 PE 导出表（零 DLL 加载）、`root\WMI` 原厂 ACPI 类、EC 基线、显卡真实功耗墙与活跃 GPU/显示拓扑，自动剥离全部隐私信息并附带 8 项实测清单；配套跨会话 2 MB 滚动日志 `runtime.log` 精准记录交接、MUX、风扇与护栏状态跃迁。
  - **高温兜底 & 实时离电保护 & 异常自愈**：85°C 以上强制保障风扇安全转速底线，写前直查 Win32 `GetSystemPowerStatus` 实施离电/未知供电 Fail-Closed 保护（覆盖功耗、温度墙与风扇曲线），异常断电或蓝屏重启后自动回退稳妥默认配置。

---

## 适用机型与安全保护

> [!IMPORTANT]
> **目前本项目仅对「机械革命 旷世 16 Pro（`GM6PQ7X`）」一台实机完成了全功能逐项适配与深度验证。** 其他机械革命机型尚未全部实机测试，请先阅读下方说明再使用。

### 1. 已全面适配的机型配置（实机完整验证）

| 硬件维度 | 实机验证配置（机械革命 旷世 16 Pro） |
| :--- | :--- |
| **机型 / 主板代号** | 机械革命 旷世 16 Pro（`GM6PQ7X` / 同方公模 · EC `ProjectId = 16`） |
| **处理器** | Intel Core i9-13900HX（已验证 PL1/PL2/PL4 功耗墙、TCC 偏移与核心降压） |
| **独立显卡** | NVIDIA GeForce RTX 4070 Laptop GPU（已验证 115W cTGP + 25W Dynamic Boost、独显直连 MUX、频偏、温度墙与 WhisperMode 2.0） |
| **内置屏幕** | 16 英寸 2560 × 1600 · 240Hz（`BOE0A3B`，已验证出厂 ICC 校色与实时色彩预设） |
| **散热与风扇方案** | 双风扇 RAM Fan 1.5（16 节点温控曲线 + 85°C 高温转速兜底 + 一键强冷） |
| **键盘背光与电池** | 单区 EC RGB 键盘背光（插电/电池双亮度记忆）· 电池三档 / 自定义充电上限（62.32 Wh） |
| **底层通道** | 原厂 `UWACPIDriver` 内核驱动 + BIOS WMI + UEFI `UniWillVariable` + NVAPI |

### 2. 其他机械革命机型：试验性兼容模式

- **支持范围**：极光 X、极光 Pro、蛟龙、耀世、翼龙、无界等**同方 / Uniwill 平台**机械革命笔记本（需保留原厂 ACPI 驱动或原厂控制台环境）。
- **开启方式**：首次打开会自动识别真实型号并提示「检测到同品牌未验证机型」，点击**「知悉风险并开启试用」**即可解锁全部功能；85°C 高温底线、离电保护与异常回滚等安全护栏仍会全程生效，随时可在「我的设备」中关闭或一键恢复原厂控制台。
- **兼容性预期**：与旷世同源的 Intel + 双风扇机型（如极光 X 等）核心功能大多可直接运行；自 `v1.4.0` 起，AMD 平台（如蛟龙系列）亦已全面增强支持 AMD MUX 编码、Session 1 内屏显示拓扑缓存（固件未开放软件切换时诚实展示为「仅可查看」）、AMD TCC/VRM 功耗策略、写前实时 SmartAPC 显卡功耗护栏、RAM Fan 1.5 `ApExist` 16 点全量回读验证、免 UAC 双向运行权交接与电压偏移自动识别；USB HID 四区/单键 RGB 键盘、三风扇/水冷等特型硬件仍需结合诊断报告逐项适配。
- **从 `v1.3.0` 升级说明**：自 `v1.4.0` 起，试验性兼容模式授权迁移至独立权威授权文件（`console-state.json.consent.json`）。从 `v1.3.0` 升级的非验证机型用户升级后只需在界面重新确认开启一次试验性兼容模式即可；其余普通偏好、风扇曲线与游戏绑定均自动保留。
- **非同方电脑自动保护**：在非机械革命/非同方电脑上运行会自动锁定全部功能与后台服务，保护硬件安全。

### 3. 遇到问题或申请适配新机型？请先提交诊断报告

> [!TIP]
> **没有真机时，一份完整的深度诊断报告是精准适配和排查 Bug 的唯一可靠依据。遇到任何适配问题，请先导出并附上诊断报告，再描述具体问题：**
> 1. 在启动提示窗或「**我的设备 → 适配诊断**」中点击「**复制诊断信息**」；
> 2. 按弹窗引导优先选择「**启用独立接管并复制完整报告**」或「**以管理员身份重新打开并自动复制**」（全程仅作安全只读检测，不改动硬件，且自动隐去用户名、序列号、UUID、MAC 等隐私信息）；
> 3. 前往 [GitHub Issues](https://github.com/XinLinYu/mechrevo-console/issues) 新建反馈，直接粘贴报告、勾选报告末尾的 **8 项功能实测清单**，再补充您遇到的具体问题。

### 4. 保留原厂驱动 & 100% 无损接管

- 请**不要**提前卸载系统自带的机械革命 ACPI 驱动或原厂控制台——本软件采用**快照式无损接管**，会自动暂停原厂服务并完整屏蔽其 UWP / 注册表 / 计划任务 / 启动项自启（重启后不再弹出失效的原厂界面），同时保留全部原厂程序文件，随时可在「我的设备」或卸载时一键 100% 还原。

---

## 快速上手

### 方式一：下载官方中文安装程序（推荐）

前往 [GitHub Releases](https://github.com/XinLinYu/mechrevo-console/releases/latest) 下载最新版 **`MechrevoConsole-Setup-vX.Y.Z-x64.exe`** 运行即可：

- **内置自动检查与后台静默下载更新**：启动主界面自动查询 GitHub 最新正式版，后台下载并完成 **SHA-256 完整性校验**，左上角亮起升级微标一键安装。
- **智能覆盖安装与配置保留**：本机已安装旧版时自动停用旧进程与服务并**覆盖升级**，完整保留个人偏好、风扇曲线与应用绑定规则。
- **随时一键还原原厂控制台**：可在「我的设备」中一键还原，或通过 Windows「应用和功能」卸载时自动恢复原厂服务。

> 每次发布均同步提供免安装便携包 `MechrevoConsole-Portable-vX.Y.Z-win-x64.zip` 与 `SHA256SUMS.txt` 校验文件。

### 方式二：手动无损接管或还原脚本

```powershell
# 启用完整硬件控制（请以管理员身份运行）
powershell -ExecutionPolicy Bypass -File .\tools\Install-Takeover.ps1

# 随时一键还原回原厂控制台（请以管理员身份运行）
powershell -ExecutionPolicy Bypass -File .\tools\Restore-OriginalConsole.ps1
```

个人偏好、应用绑定规则、更新缓存与运行日志默认保存在 `C:\ProgramData\MechrevoConsole`（可通过系统环境变量 `MECHREVO_CONSOLE_DATA_DIR` 自定义）。

---

## 从源码自行编译

### 环境要求

- Windows 10（19041+）或 Windows 11（`x64`）
- [.NET 8 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- LLVM-MinGW 或 MSYS2 UCRT64 的 `clang++`（加入 `PATH`，或通过 `$env:MECHREVO_CLANGXX` 指定路径），或 Visual Studio C++ 桌面构建工具（`cl.exe`）

```powershell
# 1. 编译底层 C++20 原生硬件桥接库
powershell -ExecutionPolicy Bypass -File .\src\Mechrevo.Hardware.Native\build-native.ps1

# 2. 编译整个解决方案并运行单元测试
dotnet build .\MechrevoConsole.sln -c Release -p:Platform=x64
dotnet test .\tests\Mechrevo.Hardware.Tests\Mechrevo.Hardware.Tests.csproj -c Release -p:Platform=x64

# 3. 发布为独立运行的整套程序（默认输出到 .\app\）
dotnet publish .\src\Mechrevo.Service\Mechrevo.Service.csproj -c Release -p:Platform=x64 -o .\app\Service
dotnet publish .\src\Mechrevo.TrayOsd\Mechrevo.TrayOsd.csproj -c Release -p:Platform=x64 -o .\app\TrayOsd
dotnet publish .\src\Mechrevo.Console\Mechrevo.Console.csproj -c Release -p:Platform=x64 -o .\app\Console
```

<details>
<summary><strong>开发者文档与项目结构（点击展开）</strong></summary>

- [项目术语表 (`GLOSSARY.md`)](GLOSSARY.md)
- [GM6PQ7X 底层硬件协议与寄存器参考](docs/architecture/hardware-protocol-reference.md)
- [无线外设底层观测与 USB 接收器协议参考](docs/architecture/wireless-peripheral-protocol-reference.md)
- 架构设计记录：
  - [ADR-0001：独立硬件控制引擎](docs/adr/0001-independent-hardware-engine.md)
  - [ADR-0002：WinUI 3 + C++20 混合技术栈与三进程拆分](docs/adr/0002-hybrid-winui3-and-split-service-topology.md)
  - [ADR-0003：Session 0/1 执行边界与进程生命周期应用绑定](docs/adr/0003-session-boundary-and-app-binding.md)
  - [ADR-0004：跨会话共享运行时数据目录](docs/adr/0004-cross-session-runtime-paths.md)
  - [ADR-0005：Inno Setup 6 分发与 GitHub Releases 后台预下载升级架构](docs/adr/0005-installer-and-auto-update-architecture.md)
  - [ADR-0006：硬件安全写入分流、防 IPC 超时双写与受控平台游戏发现边界](docs/adr/0006-hardware-write-safety-and-bounded-game-import.md)
  - [ADR-0007：机型适配门禁、双阶段非阻塞蓝牙观测与统一应用绑定退出还原语义](docs/adr/0007-compatibility-gate-bluetooth-observer-and-binding-restore.md)
  - [ADR-0008：任务栏右侧蓝牙电量条零注入浮层架构与跨进程偏好同步](docs/adr/0008-taskbar-bluetooth-battery-widget.md)
  - [ADR-0009：三层机型适配门禁、试验性兼容模式与快照式无损接管](docs/adr/0009-tiered-compatibility-and-snapshot-takeover.md)
  - [ADR-0010：三通道原生蓝牙观测、原子配置防丢与全进程彻底退出架构](docs/adr/0010-resilient-bluetooth-observation-atomic-state-and-complete-shutdown.md)
  - [ADR-0011：统一「无线外设」只读观测、L1/L2 双层 USB 接收器协议与三态诚实连接架构](docs/adr/0011-unified-wireless-peripheral-observer-and-usb-receiver-tiers.md)
  - [ADR-0012：无线外设事件驱动发现、短休眠宽限保持与任务栏浮层稳定性架构](docs/adr/0012-wireless-event-discovery-grace-and-taskbar-resilience.md)
  - [ADR-0013：试验性兼容授权单一权威、锁定态只读设备页与变长 UEFI / 观测态 MUX 安全写入](docs/adr/0013-experimental-consent-authority-and-variable-uefi-mux.md)
  - [ADR-0014：硬件实态初始化、蓝牙权威链路优先、风扇曲线 `ApExist` 接管与双轨提权交互](docs/adr/0014-hardware-truth-init-ble-authority-and-apexist-fan.md)
  - [ADR-0015：免 UAC 双向运行权交接、Session 1 拓扑持久化缓存与离电自定义护栏对齐](docs/adr/0015-zero-uac-bidirectional-oem-handoff.md)

```text
src/
├── Mechrevo.Console/          # WinUI 3 主界面程序
├── Mechrevo.TrayOsd/          # 轻量托盘常驻助手、OSD 浮窗与任务栏蓝牙电量挂件
├── Mechrevo.Service/          # 后台硬件服务（开机默认档位恢复与底层读写）
├── Mechrevo.Hardware.Core/    # 硬件控制逻辑、适配门禁、蓝牙采集、任务栏避让与应用绑定引擎
├── Mechrevo.Hardware.Native/  # C++20 原生驱动与固件桥接库
├── Mechrevo.Controls/         # Win2D 硬件仪表控件、液体波动电量球与矢量设备图
├── Mechrevo.Motion/           # 240Hz GPU 贝塞尔动效系统
└── Mechrevo.Contracts/        # 跨进程数据与通信契约
```

</details>

---

## 参与贡献与开源协议

欢迎提交 Issue、功能建议、界面改进与更多机型适配 PR。如果这个项目对你有帮助，欢迎点一颗 **Star** 让更多玩家与开发者看到它！

本项目基于 [MIT License](LICENSE) 开源。
