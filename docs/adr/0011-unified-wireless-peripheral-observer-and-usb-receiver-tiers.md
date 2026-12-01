---
status: accepted
---

# 统一「无线外设」只读观测、L1/L2 双层 USB 接收器协议与三态诚实连接架构

现有蓝牙观测模块（ADR-0007 / ADR-0008 / ADR-0010）仅枚举 Windows 蓝牙栈（`BTHENUM` / `BTHLE` / `BTHLEDevice` 与蓝牙 HID），并显式排除 `USB\*` 节点，且将 `IsBluetoothEnabled` 作为整页与任务栏电量条的全局前置门控。然而笔记本高频使用的 2.4GHz、5.8GHz（俗称 5G）及星闪（NearLink）无线键鼠/耳机/手柄均经由 **USB 无线接收器**接入主机：Windows 对这类设备并无统一的电量协议（实机验证罗技 LIGHTSPEED 接收器 `VID_046D&PID_C54D` 在系统 PnP 中仅暴露接收器名与 `IsConnected=True`，无真实外设型号、无电量属性，且远端关机后系统仍报在位），电量与链路态完全藏于厂商私有 HID 通道（如 `Usage Page 0xFF00+`）中。

我们确立以下五条长期架构边界（演进 ADR-0007 第 2 节、ADR-0008 与 ADR-0010 第 1 节）：

1. **统一「无线外设」只读观测域与遥测收敛**：将「蓝牙设备」与「任务栏蓝牙电量条」统一演进为 **无线外设** 与 **任务栏外设电量条**，在同一主页面与任务栏浮层中聚合观测蓝牙外设与 **USB 无线接收器**；遥测范围严格收敛在「身份标识（型号/厂商/VID/PID/传输方式与频段）+ 真实在线态 + 实时电量与充电状态 + 固件/硬件版本」，绝不扩展为 DPI、回报率、宏或灯光调参驱动套件；USB 侧默认仅纳入无线接收器（排除内置键鼠/触控板、虚拟 HID 与普通有线 USB 键鼠），并提供轻量的「手动标记为无线接收器 / 忽略外部 USB 设备」持久化逃生阀以应对无特征名称公模接收器。
2. **L1 通用枚举 + L2 白名单多协议双层架构**：
   - **L1 通用层**：通过 Windows PnP / Device Container 与标准 USB HID 描述符零侵入枚举全部无线接收器基础信息，并优先探测标准 PnP 电量属性与标准 HID 电源页（Usage Page `0x84` / `0x85` / `0x06:0x20`）。
   - **L2 协议适配层**：坚持 **已验证协议白名单制**（严禁对未知 PID 盲发写入报文），首版即内置尽可能完整、经开源社区实机核验的只读电量协议库（详见 [wireless-peripheral-protocol-reference.md](../architecture/wireless-peripheral-protocol-reference.md)），涵盖罗技全系 HID++ 2.0（覆盖 GPW / PRO X SUPERLIGHT 2 等 LIGHTSPEED / Logi Bolt / Unifying 键鼠耳机）、雷蛇 90 字节 Power Class、Compx/Nordic 17 字节公模方案（覆盖 VGN/VXE/ATK/Pulsar/Lamzu/达摩鲨等）、华硕 ROG（含 Omni 接收器与 Azoth 等键鼠）、海盗船 Bragi/Slipstream/VOID、赛睿键鼠与 Arctis/Nova、HyperX、雷柏 2.4G/5.8G 被动心跳、Glorious 被动帧、卓威/Endgame Gear、已验证三模无线机械键盘协议族，以及 Xbox 无线适配器（XInput）与 DualSense/DualShock 4；同时提供「一键复制未知 USB 接收器特征摘要（VID/PID/Usage Page）」以便持续增量扩充。
3. **三态诚实连接模型与频段诚实标注**：将外设连接语义确立为 **「已连接」**（蓝牙已连或 L2 确认射频链路活跃）、**「接收器已接入」**（仅 L1 确认 USB 接收器在位但无法核实远端键鼠开关机态，不伪造绿色在线点，电量诚实标注「暂不支持电量读取」，默认不占位任务栏电量条除非读到标准 L1 电量或开启显示无电量设备）与 **「未连接」**（蓝牙离线或 L2 确认远端外设已关机/断链）；射频频段仅在命中特征库或设备名显式含频段字样时细标 `2.4G 接收器` / `5.8G 接收器` / `星闪接收器`，未知时统一诚实标注 `USB 无线接收器`。
4. **逻辑外设拆分、跨总线不模糊合并与蓝牙开关解耦**：L2 支持多槽位的一拖多接收器（如 Unifying / Bolt / Omni / Slipstream）按独立逻辑外设拆分展示并在详情标明共享接收器，L1 无法拆分的普通套装接收器诚实呈现为单条记录；同时具备蓝牙配对与 USB 接收器的三模外设按总线独立保留，绝不按名称模糊合并；页面右上角系统「蓝牙开关」仅控制 Windows 蓝牙射频，蓝牙关闭或无蓝牙适配器时主页面与任务栏外设电量条仍正常展示并刷新 USB 无线接收器；左侧筛选栏采用 `全部 / 在线 / 未连接`（`在线` 含「已连接」与「接收器已接入」），正文按 `已连接 → 接收器已接入 → 未连接` 分区并附行内协议徽章。
5. **共享句柄、低频按需与官方驱动零冲突熔断**：所有 L2 HID 通道严格以共享读写模式（`FILE_SHARE_READ | FILE_SHARE_WRITE`）打开，绝不独占句柄；沿用前台/任务栏按需 60 秒低频轮询（USB 插拔事件防抖触发即时刷新，离页或全屏游戏/视频立即暂停，优先被动监听协议如雷柏 `0x07` 与 Glorious `0x06` 以实现零发包）；遇到句柄独占、超时或连续异常帧时自动熔断降级回 L1 只读状态并写入去敏诊断日志，确保与 G HUB / Synapse / Armoury Crate 等官方驱动零冲突、不干扰鼠标休眠省电。

## Considered Options

- **仅依赖 Windows「蓝牙和其他设备」PnP 枚举（纯 L1、不引入 L2 私有协议）**：无法获取罗技 GPW / PRO X SUPERLIGHT 2 及绝大多数 2.4G 电竞键鼠的真实型号、真实在线态与电量，无法解决核心痛点。
- **对所有暴露 `Usage Page 0xFF00+` 的未知 USB 设备循环试探私有查询帧**：不同芯片对相同 Report ID 语义截然不同，盲发报文可能导致部分外设短暂断连、切换配置或读出伪造电量数字，违背硬件安全与诚实遥测原则。
- **将未适配的 L1 USB 接收器直接标为「已连接」**：当用户关闭鼠标物理电源而接收器仍插在 USB 口时，界面仍显示绿色已连接，会直接误导用户。
- **按设备名称将蓝牙记录与 USB 接收器记录自动合并**：三模键鼠在蓝牙与接收器下的名称经常不一致（如 `PRO X SUPERLIGHT 2` 与 `LIGHTSPEED Receiver`），反之两台同型号外设名称完全相同，跨总线无唯一硬件标识时模糊合并必然导致错配。
- **另建独立「USB 无线接收器」一级侧边栏页面**：与现有蓝牙页在视觉结构、三态展示和任务栏电量条上高度同构，拆分页面会割裂用户“一眼查看全部无线外设电量”的核心心智。

## Consequences

- `Mechrevo.Contracts` 需向后兼容演进现有 `BluetoothSnapshot` / `TaskbarBluetoothSettings` 序列化字段，确保升级覆盖安装时既有 `console-state.json` 偏好零丢失（并新增手动纳管/忽略的 USB 设备偏好列表）。
- `TaskbarBluetoothGeometry.ProjectDevices` 需移除对 `HasBluetoothAdapter && IsBluetoothEnabled` 的全局硬拦截，改为仅按通道筛选蓝牙项，使关闭系统蓝牙后 USB 无线接收器电量仍持续显示在任务栏。
- 实现期可利用当前开发机实插的罗技 `LIGHTSPEED Receiver`（`VID_046D&PID_C54D`）直接完成 HID++ 2.0 端到端实机验证，并配合确定性字节级单元测试覆盖全部 12 组公开协议帧解析与校验逻辑。
