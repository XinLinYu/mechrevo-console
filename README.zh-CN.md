<div align="center">

<img src="docs/images/logo.png" alt="机械革命控制台 Logo" width="84" height="84" />

# 机械革命控制台 · Mechrevo Console

**更轻、更快、更顺手的机械革命笔记本开源控制中心 —— 原生 Windows 11（WinUI 3 + .NET 8 + C++20）打造。**

打开免弹 UAC、关窗即释放内存，一站式管理性能档位、自定义双风扇曲线、游戏自动切档、独显直连、键盘背光、电池养护、屏幕校色与 **Windows 任务栏蓝牙实时电量** —— 而且**无需卸载原厂控制台**，随时一键完整还原。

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
| **性能与风扇调校** | 四档性能模式、功耗墙/频偏微调、自由拖拽双风扇曲线与 **85°C 高温转速兜底** | 预设较少，调节自由度有限 |
| **游戏自动切档** | 一键导入 **Steam / Epic / Ubisoft / EA** 本地游戏并展示真实图标；游戏内允许手动切档，退出后自动还原启动前模式 | 需手动配置或缺失 |
| **蓝牙与任务栏电量** | 独立「蓝牙设备」页（10 类设备 SVG + 双层液体波浪充电动画）+ **Windows 任务栏右侧电量挂件**（6 种样式、自动左避让、正上方居中浮窗） | 无此功能 |
| **界面与操作体验** | 原生 WinUI 3 翡翠青扁平视觉、日间/暗黑/跟随系统、240Hz GPU 动效与 `Ctrl + K` 全局秒搜 | 传统界面 |
| **安全与可逆性** | **未适配机型门禁保护**（自动提醒并停用全部控制）；**100% 无损接管**，随时一键还原原厂 | 卸载或恢复繁琐 |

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
- **性能与散热**：支持办公静音、智能均衡、狂暴性能、自定义四档切换与一键强冷；提供处理器功耗墙、温度墙偏移、核心电压微调、显卡频偏/动态加速，以及支持自由拖拽节点的独立/联动双风扇曲线。
- **应用绑定与一键导入平台游戏**：
  - 内置「**导入平台游戏**」，自动识别本机已安装的 **Steam、Epic、Ubisoft Connect、EA** 游戏并显示真实 `.exe` 应用图标，支持按平台筛选与多候选主进程切换。
  - 同时支持拖入 `.exe` / 桌面快捷方式（`.lnk`）或从运行中程序快速添加。
  - 打开绑定游戏自动切入高性能模式（游戏期间随时允许手动切档不抢控），所有绑定游戏退出后**一律自动还原至启动前模式**，下次打开照常触发，并弹出原生 Windows 系统通知。
- **蓝牙设备信息与 Windows 任务栏实时电量**：
  - 全新「**蓝牙设备**」一级模块，汇总展示所有已连接与已配对的经典/低功耗蓝牙外设详情（设备类型、品牌型号、固件版本、信号及真无线耳机分仓电量），绘制 10 类极简设备 SVG 矢量轮廓，详情页配备圆圈内**双层交错液体波浪**充电动画，低开销非阻塞刷新不卡顿不掉电。
  - **Windows 任务栏右侧电量条**：固定展示在任务栏「展开后台图标（`^`）」左侧，若左侧已有其他软件固定图标则自动避让展示在其左侧；仅呈现设备类型图标与电量，提供 **6 种可选样式**（电池+右侧百分比、纯净百分比、空心电池+内部数字、实心电池+内部数字、圆圈总量+内部数字、数字+底部细电量条）。
  - 左键点击任务栏任意蓝牙图标，在所点图标**正上方居中**弹出快捷电量浮窗；右键可随时切换样式、刷新或隐藏；全屏游戏/播放视频自动隐藏，并与主控制台配置面板双向实时同步。
- **键盘背光**：全尺寸键盘实时预览，支持常亮、呼吸、彩虹流光、定时轮播，**插电与用电池两套亮度分开记忆**，支持合盖睡眠或闲置自动熄灯省电。
- **电池养护**：提供 `100% 满充`、`80% 均衡`、`60% 长寿` 三档健康模式以及自定义充放电上下限，长期插电办公或玩游戏也能延缓电芯老化。
- **显示与色彩**：内置标准、鲜艳、网页阅读、影音视频、护眼低蓝光、影院、摄影修图 7 套观感预设，支持色温、鲜艳度、对比度、伽马与三原色实时微调，并可一键应用出厂校色文件。
- **常规与显卡**：集中管理独显直连（混合输出 / 独显直连）、Win 键锁定、触控板开关、关机 USB 供电、Fn 功能锁、摄像头、快捷键屏幕提示（OSD）与一键息屏。
- **多层硬件安全护栏**：
  - **机型适配门禁**：在暂未适配的电脑上启动时主动弹窗提醒（提供「取消」与「退出软件」），自动锁定全部功能模块与后台托盘守护，避免误写底层寄存器风险；
  - **高温兜底 & 拔电保护 & 异常自愈**：85°C 以上强制保障风扇安全转速底线，电池供电时自动保护高功耗档位，异常断电或蓝屏重启后自动回退稳妥默认配置。

---

## 适用机型与安全保护

> [!NOTE]
> - **已实机完整验证机型**：**机械革命 旷世 16 Pro（`GM6PQ7X`）**（i9-13900HX + RTX 4070 + 2560×1600 240Hz）。
> - **未适配机型自动保护**：不同主板或 BIOS 版本的底层控制参数存在差异，若误装在未适配电脑上，打开软件会自动弹出提醒并停用全部控制与后台服务。
> - **保留原厂驱动即可无损接管**：请不要提前卸载系统自带的 ACPI 硬件驱动或原厂控制台，本软件采用 100% 无损接管机制，随时可一键还原回原厂状态。

如需适配其他机械革命 / 同方模具机型，欢迎提交 [Issue](https://github.com/XinLinYu/mechrevo-console/issues) 反馈机型信息。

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
- LLVM-MinGW 或 MSYS2 UCRT64 的 `clang++`（加入 `PATH`，或通过 `$env:MECHREVO_CLANGXX` 指定路径）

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
- 架构设计记录：
  - [ADR-0001：独立硬件控制引擎](docs/adr/0001-independent-hardware-engine.md)
  - [ADR-0002：WinUI 3 + C++20 混合技术栈与三进程拆分](docs/adr/0002-hybrid-winui3-and-split-service-topology.md)
  - [ADR-0003：Session 0/1 执行边界与进程生命周期应用绑定](docs/adr/0003-session-boundary-and-app-binding.md)
  - [ADR-0004：跨会话共享运行时数据目录](docs/adr/0004-cross-session-runtime-paths.md)
  - [ADR-0005：Inno Setup 6 分发与 GitHub Releases 后台预下载升级架构](docs/adr/0005-installer-and-auto-update-architecture.md)
  - [ADR-0006：硬件安全写入分流、防 IPC 超时双写与受控平台游戏发现边界](docs/adr/0006-hardware-write-safety-and-bounded-game-import.md)
  - [ADR-0007：机型适配门禁、双阶段非阻塞蓝牙观测与统一应用绑定退出还原语义](docs/adr/0007-compatibility-gate-bluetooth-observer-and-binding-restore.md)
  - [ADR-0008：任务栏右侧蓝牙电量条零注入浮层架构与跨进程偏好同步](docs/adr/0008-taskbar-bluetooth-battery-widget.md)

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
