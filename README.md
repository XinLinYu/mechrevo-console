# 机械革命控制台 · Mechrevo Console

一款更轻、更快、更好用的机械革命笔记本开源控制中心。采用原生 Windows 11（WinUI 3）打造，打开免弹 UAC、关窗即释放内存，一站式管理性能档位、自定义风扇曲线、应用自动切档、键盘背光、电池养护与屏幕色彩——而且**无需卸载原厂控制台**，随时都能一键完整还原。

![机械革命控制台 · 暗黑模式首页总览](docs/images/overview-dark.png)

| 日间浅色模式 | 性能调校与自定义风扇曲线 |
| :---: | :---: |
| ![日间浅色模式](docs/images/overview-light.png) | ![性能与散热](docs/images/performance-dark.png) |
| **键盘背光实时预览与双场景亮度** | **显示观感预设与出厂校色** |
| ![键盘背光](docs/images/lighting-dark.png) | ![显示与色彩](docs/images/display-dark.png) |

---

## 为什么选择它？

- **界面清爽顺手，贴合 Windows 11**：采用统一翡翠青主色系的现代无卡片扁平布局与 240Hz GPU 贝塞尔动效（硬件写入配备流畅就地加载反馈），左下角随时切换**日间 / 暗黑 / 跟随系统**主题；按下 `Ctrl + K` 就能秒搜并直达任意开关或设置。
- **打开不弹窗，关窗超省内存**：点击图标即可直接进入，不再每次弹出管理员确认框；关闭主窗口后可仅保留极轻量的托盘小助手在后台守护，几乎不占内存和电量。
- **不依赖原厂后台常驻**：直接与笔记本硬件对话，彻底告别老旧后台服务卡顿或重复弹窗。
- **打游戏、剪片自动切档，支持一键导入平台游戏**：除了手动拖入程序外，内置「**导入平台游戏**」功能，一键自动识别本机已安装的 **Steam、Epic、Ubisoft Connect、EA** 游戏并批量绑定；打开游戏自动切到狂暴模式（可联动一键强冷），退出后自动切回日常模式，并在右下角弹出温柔的 Windows 系统通知。
- **内置多层安全保护，放心调节**：
  - **高温自动兜底**：自定义风扇曲线时，85°C 以上自动保障最低散热转速，不怕手滑拉太低导致过热；
  - **拔电贴心保护**：使用电池时自动限制高功耗与超频档位，避免出门在外电量瞬间掉空；
  - **异常自动恢复**：若遇到意外断电或蓝屏重启，下次开机会自动回退到稳妥的默认设置；
  - **关键改动二次确认**：切换独显直连等需重启生效的设置前会再次提醒，防止误触。
- **100% 无损接管，随时反悔一键还原**：绝不卸载或删改电脑自带的原厂机械革命电竞控制台。首次打开检测到原厂后台在运行时，会先由你决定是否接管；以后哪天想用回原厂，一键就能完好无损地还原。

---

## 主要功能一览

- **首页总览**：一屏掌握整机运行模式、处理器与显卡状态、双风扇散热、电池健康、键盘灯效及常用快捷开关。
- **性能与散热**：支持办公静音、智能均衡、狂暴性能、自定义四档切换与一键强冷；提供处理器功耗墙、温度墙偏移、核心电压微调、显卡频偏/动态加速，以及可自由拖拽节点的双风扇转速曲线。
- **应用绑定**：支持一键**导入平台游戏**（自动识别 Steam / Epic / Ubisoft / EA 本地已安装游戏，按平台筛选勾选、智能匹配主进程并内置超时保护），也支持直接拖入 `.exe` / 桌面快捷方式（`.lnk`）或从正在运行的程序列表快速添加；按程序启动与退出自动切档并还原，不会因为切屏回消息而反复乱切。
- **键盘背光**：内置全尺寸键盘实时预览，支持常亮、呼吸、彩虹流光、定时轮播；**插电与用电池两套亮度分开记忆**，还支持合盖睡眠或闲置一段时间后自动熄灯省电。
- **电池养护**：提供 `100% 满充`、`80% 均衡`、`60% 长寿` 三档健康模式以及自定义充放电上下限，长期插电办公或玩游戏也能延缓电池老化。
- **显示与色彩**：内置标准、鲜艳、网页阅读、影音视频、护眼低蓝光、影院、摄影修图 7 套观感预设，支持色温、鲜艳度、对比度、伽马和三原色实时微调，并可一键应用出厂逐台校色文件。
- **常规与显卡**：集中管理独显直连（混合输出 / 独显直连）、Win 键锁定、触控板开关、关机 USB 供电、Fn 功能锁、摄像头、快捷键屏幕提示（OSD）与一键息屏。

---

## 适用机型与温馨提示

> [!NOTE]
> - **已实机完整验证机型**：**机械革命 旷世 16 Pro（`GM6PQ7X`）**（i9-13900HX + RTX 4070 + 2560×1600 240Hz）。
> - 本软件需配合系统出厂自带的 ACPI 硬件驱动使用，**请不要提前卸载原厂驱动或原厂控制台**。
> - 不同机型或 BIOS 版本的硬件控制参数可能存在差异。如果你在其他同模具机械革命笔记本上体验，建议先从基础查看开始，调节风扇与功耗后注意观察温度与转速反馈。软件按 MIT 协议开源提供，请结合自身设备情况谨慎使用。

---

## 快速上手

### 方式一：下载官方安装程序（推荐）

前往 [GitHub Releases](https://github.com/XinLinYu/mechrevo-console/releases/latest) 下载最新版 **`MechrevoConsole-Setup-vX.Y.Z-x64.exe`** 运行即可：
- **自动检查与后台下载更新**：每次启动主界面自动检查 GitHub 最新正式版，发现更新后后台自动下载并完成 SHA-256 完整性校验，在左上角标题右侧亮起醒目升级图标，确认即可一键升级。
- **智能覆盖安装 / 卸载重装保护**：本机已安装兼容版本时自动停用旧进程与服务并**覆盖安装**（完整保留个人配置与风扇曲线）；如遇降级、架构升级、更换安装目录或旧版非安装器服务，安装程序会主动弹窗告知原因并支持随时取消。
- **随时一键还原回原厂控制台**：可在软件「我的设备」中一键还原，或直接从 Windows「应用和功能」卸载软件（主动卸载时自动还原原厂控制台服务，并默认询问保留个人配置）。

> 也同步提供免安装压缩包 `MechrevoConsole-Portable-vX.Y.Z-win-x64.zip` 供高级用户使用。

### 方式二：手动无损接管或还原脚本

1. **启用完整硬件控制（无损接管原厂服务）**：
   - 首次打开时若检测到原厂控制台后台在运行，按窗口提示点击确认即可平滑接管；
   - 也可以右键以**管理员身份**运行仓库中的脚本完成接管：
     ```powershell
     powershell -ExecutionPolicy Bypass -File .\tools\Install-Takeover.ps1
     ```
2. **随时一键还原回原厂控制台**：
   - 可在软件「我的设备」中一键还原，或以管理员身份运行：
     ```powershell
     powershell -ExecutionPolicy Bypass -File .\tools\Restore-OriginalConsole.ps1
     ```
3. **配置、日志与更新缓存位置**：个人偏好、应用绑定规则、更新缓存与运行日志默认保存在 `C:\ProgramData\MechrevoConsole`（如需更换路径，可设置系统环境变量 `MECHREVO_CONSOLE_DATA_DIR`）。

---

## 自己动手从源码编译

如果你想亲自编译最新代码或参与改进，环境要求非常简单：

- Windows 10（19041+）或 Windows 11（x64）
- [.NET 8 SDK (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)
- LLVM-MinGW 或 MSYS2 UCRT64 的 `clang++`（加入 `PATH`，或通过 `$env:MECHREVO_CLANGXX` 指定路径，用于编译底层原生桥接库）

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
<summary>开发者文档与项目结构（点击展开）</summary>

- [项目术语表 (`GLOSSARY.md`)](GLOSSARY.md)
- [GM6PQ7X 底层硬件协议与寄存器参考](docs/architecture/hardware-protocol-reference.md)
- 架构设计记录：
  - [ADR-0001：独立硬件控制引擎](docs/adr/0001-independent-hardware-engine.md)
  - [ADR-0002：WinUI 3 + C++20 混合技术栈与三进程拆分](docs/adr/0002-hybrid-winui3-and-split-service-topology.md)
  - [ADR-0003：Session 0/1 执行边界与进程生命周期应用绑定](docs/adr/0003-session-boundary-and-app-binding.md)
  - [ADR-0004：跨会话共享运行时数据目录](docs/adr/0004-cross-session-runtime-paths.md)
  - [ADR-0005：Inno Setup 6 分发与 GitHub Releases 后台预下载升级架构](docs/adr/0005-installer-and-auto-update-architecture.md)
  - [ADR-0006：硬件安全写入分流、防 IPC 超时双写与受控平台游戏发现边界](docs/adr/0006-hardware-write-safety-and-bounded-game-import.md)

```text
src/
├── Mechrevo.Console/          # WinUI 3 主界面程序
├── Mechrevo.TrayOsd/          # 轻量托盘常驻助手与屏幕快捷 OSD 浮窗
├── Mechrevo.Service/          # 后台硬件服务（开机默认档位恢复与底层读写）
├── Mechrevo.Hardware.Core/    # 硬件控制逻辑、安全护栏与应用绑定引擎
├── Mechrevo.Hardware.Native/  # C++20 原生驱动与固件桥接库
├── Mechrevo.Controls/         # Win2D 硬件仪表控件与矢量图标
├── Mechrevo.Motion/           # 240Hz GPU 贝塞尔动效系统
└── Mechrevo.Contracts/        # 跨进程数据与通信契约
```

</details>

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源，欢迎提出建议、反馈机型适配情况或提交 PR。
