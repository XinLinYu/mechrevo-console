---
status: accepted
---

# 采用 C# WinUI 3 + C++20 Native DLL 混合栈与前后台三体进程架构

控制台需要同时满足两项看似冲突的目标：一是达到高水准的 WinUI 3 界面工艺与 240Hz 级精细贝塞尔动效；二是底层硬件操作需要 `LocalSystem` 权限且后台常驻内存必须极低、用户打开主界面永不弹出 UAC。

我们决定采用「C# (.NET 8 LTS) + WinUI 3 (`Windows App SDK 1.8`) + `Microsoft.UI.Composition` + Win2D」作为 UI 与业务层，并配合 C++20 原生动态库（`Mechrevo.Hardware.Native.dll`，经 LLVM-MinGW `clang++` 编译）封装关键底层硬件桥接（ACPI EC IOCTL / UEFI NVRAM / Win32 Battery IOCTL / NVAPI）；同时将进程拆分为三体架构：`Mechrevo.Service`（提权 Windows Service）、`Mechrevo.TrayOsd`（用户态托盘与 240Hz 硬件 OSD 宿主）与 `Mechrevo.Console`（按需启动/关闭即释放内存的 WinUI 3 主应用），三者通过安全双向 Named Pipe 通信。

## Considered Options

- **全栈纯 C++20 / WinRT + WinUI 3**：开窗内存略低约 20–30 MB，但 C++/WinRT 的 XAML/IDL 迭代成本较高，大幅挤压精细 UI 与动效打磨精力；而在 240Hz 动效帧率上，C# 与 C++ 同跑 GPU DirectComposition 线程，无本质差异。
- **单进程管理员提权 WinUI 3 应用**：结构最简单，但关闭窗口需最小化常驻占用 ~80–120 MB 内存，且存在 UAC 弹窗或计划任务提权带来的体验瑕疵。
- **混合双层栈 + 前后台三体进程（已采纳）**：兼顾最高 UI 工艺上限、240Hz 原生 GPU 动效、免 UAC 交互与关闭窗口后 ~15–25 MB 极致后台常驻开销。

## Consequences

- 构建全套组件需要标准 `.NET 8 SDK`（Windows x64）以及用于编译原生硬件桥接库的 LLVM-MinGW `clang++`（支持通过 `PATH` 或 `MECHREVO_CLANGXX` 环境变量定位）。
- 跨进程 Named Pipe 协议需做好 ACL 权限校验（仅允许当前交互会话用户与本地服务通信）与断线自动重连状态同步。
