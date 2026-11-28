---
status: accepted
---

# 采用 Inno Setup 6 分发、覆盖/卸载重装双路径与 GitHub Releases 后台预下载升级架构

本控制台由运行在 Session 0 的 `LocalSystem` 硬件服务（`Mechrevo.Service`）与运行在 Session 1 的 WinUI 3 主界面（`Mechrevo.Console`）及托盘守护（`Mechrevo.TrayOsd`）组成，同时需要与原厂控制台实现**无损接管**与随时还原。

我们决定采用 **Inno Setup 6** 构建单一 x64 安装包（默认安装至 `%ProgramFiles%\MechrevoConsole`），并结合 **GitHub Releases API + `SHA256SUMS.txt` 强制校验 + 后台自动预下载**实现端到端升级闭环：
- **版本单一真相源**：全仓库以 `Directory.Build.props` 中的 SemVer 版本号为唯一源，编译时注入三个组件可执行文件、Inno Setup 安装包与界面展示；推送 `v*` 标签后由 GitHub Actions 自动构建、测试、打包（Setup `.exe` + Portable `.zip` + `SHA256SUMS.txt`）并发布正式 Release。
- **后台预下载与显眼提示**：每次启动主界面时异步检查最新正式 Release，发现更高版本即在后台静默下载至 `%ProgramData%\MechrevoConsole\updates\`（同版本缓存去重）并强制校验 SHA-256；标题栏左上角品牌名称右侧亮起高对比 Lucide 升级徽标（区分下载中与就绪态），用户点击后在摘要弹窗确认再启动安装程序。
- **覆盖安装 / 卸载重装双路径**：常规兼容升级采用**覆盖安装**（停旧进程与硬件服务、就地替换、重启服务并保留 `%ProgramData%\MechrevoConsole` 配置，应用内触发时自动走极简进度模式）；若检测到降级安装、旧版本低于安装包声明的最低可覆盖版本、安装路径变更或非安装器注册的残留 `MechrevoConsoleService`，则切换至**卸载重装**路径并在安装程序中明确弹窗告知原因，允许用户随时取消，确认后保留个人配置、先清理旧程序与服务再安装新版。
- **主动卸载还原原厂**：仅当用户从 Windows「应用和功能」主动彻底卸载时，自动无损还原原厂 `GCUBridge` 与 UWP 自启并询问是否保留个人配置；卸载重装内部调用旧版卸载时通过专用标记跳过原厂还原与配置删除。

## Considered Options

- **MSIX 打包与 App Installer**：微软现代应用推荐形态，但 MSIX 容器不支持原生注册与管理 Session 0 `LocalSystem` Windows 服务（`MechrevoConsoleService`），且难以在安装/卸载时精细编排原厂服务停用与还原，代码签名证书门槛也高。
- **Velopack / Squirrel 用户目录静默更新**：更新流畅度高，但默认安装在 `%LOCALAPPDATA%` 下，不适合运行需管理员/系统级权限且跨会话共享的 `LocalSystem` Windows 服务，也缺乏安装器内交互式「卸载重装」确认向导。
- **WiX Toolset MSI**：企业级规范，但定制中文交互弹窗、条件式调用旧版卸载程序并保留原厂接管状态的开发与维护复杂度远高于 Inno Setup 6 Pascal Script。

## Consequences

- 所有通过本安装程序部署的实例都会在 `HKLM\Software\MechrevoConsole` 写入结构化安装元数据（版本、安装目录、架构代际），使后续安装包能够准确判定走**覆盖安装**还是**卸载重装**。
- Release 流水线必须始终同时上传 `MechrevoConsole-Setup-vX.Y.Z-x64.exe` 与 `SHA256SUMS.txt`，客户端绝不执行未通过 SHA-256 校验的下载文件。
- 未来若引入跨大版本的目录或服务架构破坏性变更，只需在安装包脚本中提升 `MinInPlaceUpgradeVersion` 常量即可自动触发面向旧版用户的交互式卸载重装提醒。
