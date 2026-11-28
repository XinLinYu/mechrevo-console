# Mechrevo Console · 机械革命电竞控制台重构版 (`WinUI 3 + .NET 8 + C++20`)

一款独立开源的 Windows 11 笔记本硬件控制中心，基于 **WinUI 3 (`Windows App SDK 1.8`) + `.NET 8` + `C++20` Native DLL** 从零构建，面向 **MECHREVO 旷世 16 Pro (`GM6PQ7X` · Intel Core i9-13900HX + RTX 4070 + BOE0A3B 2560×1600@240Hz)** 完成全功能底层硬件引擎实现与无损接管体验。

> [!WARNING]
> **硬件底层操作免责声明 / Hardware Risk Disclaimer**
>
> 本项目直接通过签名内核驱动通道（`\\.\ACPIDriver`）与固件接口（UEFI NVRAM `UniWillVariable`）读写嵌入式控制器（EC）寄存器及 BIOS 配置。尽管内置了四重硬件安全护栏，不同模具或 BIOS 版本的 EC 寄存器定义可能存在差异，在未经核对的机型上盲目写入可能导致风扇异常、重启或硬件风险。
> - **已实机验证机型**：`MECHREVO 旷世 16 Pro (GM6PQ7X)`（Uniwill/Tongfang 平台）。
> - 使用前请先查阅 [硬件协议与寄存器参考](docs/architecture/hardware-protocol-reference.md)；本软件按 MIT 协议以“现状（AS IS）”提供，使用风险由使用者自行承担。

---

## 核心特性

- **完全独立的硬件控制引擎**：无需常驻原厂 `GCUBridge` / `GCUService` 进程，直接通过 `\\.\ACPIDriver` IOCTL、ACPI WMI、UEFI NVRAM、NVAPI、Win32 Battery IOCTL、GDI32/Magnification/WCS 与 CoreAudio 驱动底层硬件。
- **前后台三体进程架构（Session 0 / Session 1 严密分离）**：
  - **`Mechrevo.Service`**（Session 0 `LocalSystem`）：专职 EC 读写、UEFI MUX 独显直连、PnP 摄像头启停、开机默认运行模式恢复与 WMI Fn 硬件快捷键监听。
  - **`Mechrevo.TrayOsd`**（Session 1 用户态，极致低内存常驻）：系统托盘快控、240Hz 无焦点硬件 OSD 浮窗、进程生命周期**应用配置绑定**监听、Windows 原生右下角 Toast 通知与键盘空闲自动熄灯。
  - **`Mechrevo.Console`**（Session 1 WinUI 3 主程序，免 UAC 启动、关闭即释放内存）：零卡片现代扁平网格界面、左下角深/浅双主题无缝切换、Lucide 矢量图标、`Ctrl+K` 全局指令面板、Win2D GPU 加速仪表与 5 级 240Hz 贝塞尔动效系统。
- **全量 6+1 硬件控制模块**：
  1. **总览仪表盘**：CPU/GPU 温度、双核实时示波器、双涡轮转速风扇、功耗与系统遥测。
  2. **常规设置**：Win 键锁、USB 关机充电、精确式触控板、Fn 锁、AC 断电恢复、UEFI 独显直连 (MUX)、Wi-Fi/蓝牙/摄像头、一键息屏与无损接管管理。
  3. **性能与散热**：办公 / 均衡 / 狂暴 / 自定义四档模式、一键强冷、CPU PL1/PL2/PL4 与 TCC 偏移、GPU cTGP / Dynamic Boost、RAM Fan 1.5 双风扇 16 点自定义曲线编辑器。
  4. **应用配置绑定**：按进程启动/退出生命周期自动切换运行模式与强冷（高功耗档位优先、尊重运行期手动改档、离电保护联动、进程全退自动还原 + Windows 原生通知）。
  5. **键盘背光**：单区 EC RGB 静态/呼吸/彩虹/渐隐灯效、30 色白平衡校准与 AC/DC 独立 5 档亮度记忆。
  6. **电池健康**：`BatteryProtection2` 高性能 / 均衡 80% / 长寿 60% 及自定义充放电上下限、循环次数与健康度遥测。
  7. **显示与色彩**：色温 / Gamma / RGB / 饱和度 / 对比度实时矩阵调节与 `BOE0A3B` 出厂 WCS ICC 校色档案管理。
- **四重硬件安全护栏**：异常断电/蓝屏（`EventID=41` / `OverClockRecoveryFlag`）自动回滚、离电高功耗锁定、风扇曲线单调递增与 ≥85°C 安全转速底线钳位、UEFI NVRAM 写入前结构长度校验与二次确认。
- **100% 无损接管与一键还原**：绝不卸载或改动原厂安装目录；启动时自动探测冲突进程并支持一键无损切换或随时完整还原原厂控制台。

---

## 仓库结构

```text
mechrevo-console/
├── MechrevoConsole.sln                   # Visual Studio / .NET 8 解决方案
├── Directory.Build.props                 # 统一编译属性（x64 / C# latest）
├── GLOSSARY.md                           # 项目领域词汇表
├── LICENSE                               # MIT 开源协议
├── docs/
│   ├── adr/                              # 架构决策记录（ADR-0001 ~ ADR-0004）
│   └── architecture/
│       └── hardware-protocol-reference.md # GM6PQ7X EC / WMI / UEFI 协议参考
├── src/
│   ├── Mechrevo.Contracts/               # 跨进程状态契约与 IPC 协议模型
│   ├── Mechrevo.Hardware.Native/         # C++20 原生 DLL（ACPIDriver IOCTL / UEFI / Battery / NVAPI）
│   ├── Mechrevo.Hardware.Core/           # 独立硬件引擎、安全护栏、Session 1 服务与跨会话路径解析
│   ├── Mechrevo.Service/                 # LocalSystem Windows 后台硬件服务
│   ├── Mechrevo.TrayOsd/                 # 轻量用户态托盘守护与 240Hz 硬件 OSD 浮窗
│   ├── Mechrevo.Motion/                  # 240Hz GPU Composition 贝塞尔与弹簧动效体系
│   ├── Mechrevo.Controls/                # Win2D 硬件仪表控件与 Lucide 图标封装
│   └── Mechrevo.Console/                 # WinUI 3 (Windows App SDK 1.8) 主应用
├── tests/
│   └── Mechrevo.Hardware.Tests/          # xUnit 寄存器编解码、安全护栏与应用绑定自动化测试
└── tools/
    ├── Install-Takeover.ps1              # 管理员无损接管脚本
    └── Restore-OriginalConsole.ps1       # 一键 100% 还原原厂控制台脚本
```

---

## 环境要求与构建

### 前置条件
- **Windows 10 (19041+) / Windows 11 x64**
- **.NET 8 SDK (x64)**（含 Windows 10.0.26100.0 Targeting Pack，可由 `dotnet` 自动还原）
- **LLVM-MinGW / MSYS2 UCRT64 `clang++`**（用于编译 `Mechrevo.Hardware.Native.dll`；置于 `PATH` 或通过 `$env:MECHREVO_CLANGXX` 指定）
- 运行硬件控制功能需要系统已安装原厂签名 ACPI 驱动 `UWACPIDriver.sys`（随出厂系统预装）

### 编译与测试

```powershell
# 1. 编译 C++20 原生硬件桥接 DLL（可选：通过 $env:MECHREVO_CLANGXX 指定 clang++ 路径）
powershell -ExecutionPolicy Bypass -File .\src\Mechrevo.Hardware.Native\build-native.ps1

# 2. 编译全解决方案（Release x64）
dotnet build .\MechrevoConsole.sln -c Release -p:Platform=x64

# 3. 运行自动化单元测试（寄存器编解码、四重护栏、应用绑定状态机与路径解析）
dotnet test .\tests\Mechrevo.Hardware.Tests\Mechrevo.Hardware.Tests.csproj -c Release -p:Platform=x64
```

### 发布自包含组件（推荐布局）

```powershell
dotnet publish .\src\Mechrevo.Service\Mechrevo.Service.csproj -c Release -p:Platform=x64 -o .\app\Service
dotnet publish .\src\Mechrevo.TrayOsd\Mechrevo.TrayOsd.csproj -c Release -p:Platform=x64 -o .\app\TrayOsd
dotnet publish .\src\Mechrevo.Console\Mechrevo.Console.csproj -c Release -p:Platform=x64 -o .\app\Console
```

---

## 运行时数据目录与无损接管

- **跨会话共享数据目录**：配置（`config\console-state.json`）与日志（`logs\takeover.log`、`logs\ui-errors.log`）默认存储在 `%ProgramData%\MechrevoConsole`，确保 Session 0（`LocalSystem` 服务）与 Session 1（主程序/托盘）访问同一份状态；也可通过环境变量 `MECHREVO_CONSOLE_DATA_DIR` 指定自定义目录（详见 [ADR-0004](docs/adr/0004-cross-session-runtime-paths.md)）。
- **可选一键无损接管**（以管理员身份运行，不卸载或改动原厂文件）：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\tools\Install-Takeover.ps1
  ```
- **一键 100% 还原原厂服务与计划任务**（以管理员身份运行）：
  ```powershell
  powershell -ExecutionPolicy Bypass -File .\tools\Restore-OriginalConsole.ps1
  ```

---

## 相关架构文档

- [领域词汇表 (`GLOSSARY.md`)](GLOSSARY.md)
- [ADR-0001：完全自研独立硬件引擎](docs/adr/0001-independent-hardware-engine.md)
- [ADR-0002：WinUI 3 + C++20 混合栈与三体进程架构](docs/adr/0002-hybrid-winui3-and-split-service-topology.md)
- [ADR-0003：Session 0/1 硬件执行边界与进程生命周期应用绑定](docs/adr/0003-session-boundary-and-app-binding.md)
- [ADR-0004：跨会话共享运行时数据目录](docs/adr/0004-cross-session-runtime-paths.md)
- [GM6PQ7X 底层硬件协议与寄存器参考](docs/architecture/hardware-protocol-reference.md)

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
