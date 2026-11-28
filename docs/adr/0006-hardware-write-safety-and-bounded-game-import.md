---
status: accepted
---

# 硬件安全写入分流、防 IPC 超时双写与受控平台游戏发现边界

底层 ACPI EC 协议要求每次单字节寄存器读写保留 `10ms` 总线稳定延时；切换**运行模式**需写入模式控制位、功耗墙、NVAPI 参数、UEFI NVRAM 及双通道 16 点**风扇曲线表**（约 110 次 EC I/O，实测 1.1–1.7 秒）。此前 `ConsoleIpcClient` 默认 1500ms 超时会导致提权服务正在正常写表时前端误判超时并回退到进程内 `EnsureLocalFallback()` 二次双写，且每次操作返回后都会在 UI 线程同步扫描磁盘 ICC 与枚举 WinRT 无线电，引发界面卡顿；同时新增**导入平台游戏**功能若做全盘遍历极易在休眠机械盘、符号链接环或大目录下拖死界面。

我们明确确立三条硬边界：
1. **硬件安全写入分流与零降级双写**：保留 `MechrevoNative.cpp` 的 `10ms` EC 总线稳定延时不动；凡涉及**运行模式**切换的操作无条件执行 100% 完整全量写入（含完整双通道风扇表，防止 EC 固件切模式重置表）；仅对同模式内互不干扰的单一子操作（仅开关 WhisperMode、仅调风扇曲线、已在自定义模式下仅调功耗/显卡滑块）跳过无关硬件域；写硬件 IPC 超时放宽至 `6000ms`，仅在管道连接本身失败（服务未运行）时允许回退本地直通，提权服务在线时严禁超时降级双写；`EnrichWithSession1HardwareStateAsync` 拆解并全量移至后台线程按需刷新。
2. **离散防重入 + 连续防抖合并 + GPU 加载态**：离散硬件按钮/分段条采用局部禁用锁定（`try/finally` 必解锁）+ `120ms` 防闪烁延迟的 GPU DirectComposition 旋转/流光加载态；连续滑块与风扇曲线采用 `180ms` 防抖 + 串行最新值合并队列（绝不中途取消正在进行的 EC 写入，且拖拽期间不反向覆写控件值）。
3. **纯元数据定向发现 + 双级硬超时（导入平台游戏）**：仅从 Steam（`libraryfolders.vdf` / `appmanifest_*.acf`）、Epic（`Manifests\*.item`）、Ubisoft Connect（注册表）与 EA App（注册表 / `__Installer\installerdata.xml` / `EA Desktop` 元数据）定位已安装游戏根目录，单目录受限于深度 ≤ 3、跳过重解析点、1.5s / 400 文件上限，单平台上限 4s，全局上限 8s，全程后台线程执行，任何异常或超时均隔离并保留已扫出的部分结果。

## Considered Options

- **缩短 EC `Sleep(10)` 延时或在切换运行模式时做单字节差量写风扇表**：虽能再压低数百毫秒延迟，但存在 EC 总线时序冲突或切换模式触发固件重置 RAM Fan 1.5 表导致曲线失效的风险，违背硬件可靠性底线。
- **全盘扫描各盘符 `Games\` / `Program Files` 查找游戏 `.exe`**：能覆盖免安装盗版/便携游戏，但磁盘 I/O 不可控且极易误扫非游戏程序并引发卡死。
- **仅在前端加全屏阻塞加载遮罩而不改底层**：既无法避免 UI 线程同步 I/O 导致的动画冻住，也掩盖了 1500ms IPC 超时双写雪崩这一真实故障。

## Consequences

- `ConsoleBackendClient` 必须维护轻量 Session-1 状态缓存，并在非常规/显示/自启的写操作路径中直接复用，避免每次切档触发磁盘与 WinRT 枚举。
- `PerformanceEngine` 的 `UpdatePerformance` 需结合变更前状态安全路由到子写入方法，而 `SetOperatingMode` 及跨模式变更始终调用完整全量 `ApplyModeAndSettings`。
- 未来如需扩展新的游戏平台导入器，只需实现受 `CancellationToken` 与单目录/单平台配额约束的平台发现适配器，不得引入无边界目录递归。
