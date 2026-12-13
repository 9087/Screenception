# 用 IddCx 在 Windows 上创建虚拟显示器 — 技术预研

- 调研日期：2026-12-12（所有"最新"结论以该日为准）
- 约束：本调研为**只读检索**，未在本机安装任何驱动/软件、未改动任何系统设置；本文件是唯一写入物。
- 证据标注约定：
  - **【已核实】**＝本次抓到了原文/官方文档/仓库 API 数据，并附 URL；
  - **【推断】**＝基于已核实事实的工程推理，未直接找到原文；
  - **【不确定】**＝未找到可靠来源或来源互相矛盾，需实测/向微软/律师确认。
- 说明：learn.microsoft.com 部分页面抓取不稳定，因此多数官方文档是通过 MicrosoftDocs 官方 GitHub 仓库的对应 Markdown 源（`staging` 分支）核对后引用其 learn 规范 URL；文末附关键来源清单。

---

## 0. 结论速览（TL;DR）

1. **技术可行性：高。** IddCx 是微软官方支持的 UMDF2 虚拟显示器机制，从 Windows 10 1607 起存在，当前最新为 **IddCx 1.11**（随 Windows 11 26H1 提供）。一个驱动即可创建虚拟 adapter + 任意多个（实践上限约 16 个/适配器）显示器，可自定义 EDID/分辨率/刷新率，1.10+ 支持 HDR10。
2. **最大门槛不是驱动本身，而是签名/分发。** 2026 年是驱动信任政策大改之年：2026-04 安全更新起，Windows 11 对**内核模式**驱动启用 Windows Driver Policy（默认只信任 WHCP 签名 + 白名单，交叉签名退役）；2026-08 微软又宣布代码签名根证书换代（PCA 2011 于 2026-10-19 到期）。
3. **关键好消息：IddCx 驱动是 UMDF（用户模式）驱动，不是内核模式代码。** 微软自己的说明与 2026 政策 FAQ 都明确：Code Integrity / Windows Driver Policy 只约束内核模式驱动；UMDF 驱动包只需一个受信任的 Authenticode 签名（不必 WHCP/attestation 微软签名），这在 2026 年仍是主流开源 VDD 的实际分发方式（SignPath Foundation/厂商 EV 证书）。
4. **因此，面向个人用户/朋友的最便宜合规路径**＝自有 OV/EV 代码签名证书（约 $200–500/年）+ 自己写安装器，签一个 UMDF 驱动包；**不需要** HLK/WHQL，**不需要** Partner Center，**不需要** 关闭 Secure Boot。attestation signing 仍存在但官方已定性"仅测试"，不建议作为正式发布唯一签名。
5. **若要商业化/进 Windows Update/支持 Windows Server**，则需 WHCP（HLK 测试 + 微软 Dashboard 签名），周期约 2–6 周（市场经验），成本主要为 EV 证书 + HLK 环境 + 人力；纯软件 IDD 的 HLK 产品类型适用性需向微软确认【不确定】。
6. **可复用性**：MIT/MS-PL 项目（微软 sample、Virtual-Display-Driver、parsec-vdd、virtual-display-rs、zako-vdd）可合法二开；GPL-3.0（Apollo/SudoVDA、foundation-sunshine）有传染性；无 License 的（SudoVDA 本体、Easy-Virtual-Display）不可复用；usbmmidd 为闭源免费软件，不可打包再分发【不确定】。
7. **工程上主要坑**：4K60 带宽/GPU 拷贝路径、多显示器性能、睡眠唤醒后 swapchain 重建、GPU 驱动更新导致黑屏、驱动看门狗（WUDFVerifier 0x10f/0x10e）导致显示器掉线、EDID 冲突/幽灵显示器、混合显卡路径。

---

## 1. IddCx 机制入门

### 1.1 是什么 / 架构

- **IddCx = Indirect Display Driver Class eXtension**：微软提供的 UMDF（User-Mode Driver Framework）类扩展，让第三方用**用户模式驱动**实现"没有物理输出口的显示器"（远程串流、虚拟显示器、USB 显示适配器等）。【已核实】[Indirect Display Driver Overview](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview)
- 架构关键点（官方原文要点）：
  - IDD 是第三方提供的 **UMDF 驱动**；通过 IddCx 与图形子系统交互：创建代表间接显示设备的图形 adapter、上报 monitor 连接/断开、提供 monitor 描述（EDID）、提供可用显示模式、支持硬件光标/gamma/I2C/受保护内容、处理桌面图像。
  - IDD 还负责全部 UMDF 职责：设备通信、电源管理、PnP 等。
  - **IDD 运行在 Session 0**，用户会话内没有任何组件，因此"驱动不稳定不会影响整个系统的稳定性"（原文：any driver instability doesn't affect the stability of the system as a whole）。
  - IDD 不支持内核态组件；驱动可以用任意 DirectX API 处理桌面图像；不应调用 GDI/窗口/OpenGL/Vulkan 等非驱动适用 API。
  - 应构建为 **universal Windows driver**；编译时声明所针对的 IddCx 版本，OS 加载时确保加载对应版本的 IddCx。
  - 【已核实】同上 URL。
- 可见的驱动栈：INF 里是 `Class=Display`、根枚举硬件 ID（如 `Root\MttVDD`）、`UpperFilters="IndirectKmd"`、`Include=WUDFRD.inf`、`UmdfService=...`、`UmdfExtensions=IddCx0102`。【已核实】[微软 sample INF](https://github.com/microsoft/Windows-driver-samples/blob/main/video/IndirectDisplay/IddSampleDriver/IddSampleDriver.inf) 与 [VDD 的 MttVDD.inf](https://github.com/VirtualDrivers/Virtual-Display-Driver/blob/master/Virtual%20Display%20Driver%20(HDR)/MttVDD/MttVDD.inf)

### 1.2 支持的 Windows 最低版本 / IddCx 版本（核心表）

官方版本表（【已核实】[IddCx Versions](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx-versions)）：

| IddCx 版本 | IddCxGetVersion | 关键变化 | 随哪个 Windows 提供 |
|---|---|---|---|
| 1.0 | N/A | 初版 | Windows 10 1607 (14393) / 1703 (15063) |
| 1.2 | 0x1200 | IddCxGetVersion、IddCxReportCriticalError 等 | Windows 10 1709 (16299) |
| 1.3 | 0x1300/0x1380 | 可加载按 1.3+ 构建的驱动 | Windows 10 1803/1809 (17134/17763)、Server 2019 |
| 1.4 | 0x1400 | remote session ID、EvtIddCxMonitorGetPhysicalSize、IddCxAdapterSetRenderAdapter、IddCxAdapterDisplayConfigUpdate | Windows 10 1903/1909+ (18362/18363)、Server 1909 |
| 1.5 | 0x1500 | IddCxSwapChainInSystemMemory / ReleaseAndAcquireSystemBuffer（系统内存缓冲，WARP 场景） | Windows 10 2004–22H2 (19041–19045)、Server 20H2 |
| 1.6 | 0x1600 | IddCxSwapChainGetPhysicallyContiguousAddress（未来可能弃用） | WDK 文档标注 |
| 1.7 | 0x1700 | IddCxMonitorQueryHardwareCursor2；弃用 CAN_USE_MOVE_REGIONS | Windows Server 2022 |
| 1.8 | 0x1800 | IDDCX_ADAPTER_FLAGS_PREFER_PRECISE_PRESENT_REGIONS | Windows 11 21H2 (22000) |
| 1.9 | 0x1900 | IddCxSetRealtimeGPUPriority；**禁止 UMDF 进程池共享** | Windows 11 22H2 (22621) |
| 1.10 | 0x1A00 / 0x1A80 | **HDR10 + SDR WCG**、运行时电源管理 | 23H2 (22631) 返回 0x1A00；24H2 返回 0x1A80 |
| **1.11（当前最新）** | **0x1B00** | **D3D12、DisplayID-only 描述符、原子 I2C、静态桌面重编码帧数** | **Windows 11 26H1**（DDI 文档 req.target-min-winverclnt：Windows 11, 26H1 (IddCx 1.11)） |

补充：
- 单个 IDD 二进制可通过运行时检查兼容低版本：1.9/1.10/1.11 的文档均写明"按该版本构建的驱动可在 **Windows 10 1803 及以上**运行"，用 `IDD_IS_FUNCTION_AVAILABLE` / `IDD_IS_FIELD_AVAILABLE` / `IddCxCheckOsFeatureSupport` 做能力探测。【已核实】[IddCx 1.9 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.9-updates)、[1.10 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.10-updates)、[1.11 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1-dot-11-updates)
- 但 **IddCx 1.4+ 驱动无法在 Windows 10 1607–1709 加载**（文档明确 "this driver will not load on Windows 10, versions 1607 through 1709"）。【已核实】[Building IddCx 1.4 drivers](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/building-iddcx1.4-drivers)
- **最新 IddCx 1.11 的最低客户端是 Windows 11 26H1**（DDI 文档逐条标注）。【已核实】[IDDCX_MONITOR_DESCRIPTION](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_monitor_description)、[IddCxCheckOsFeatureSupport](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nf-iddcx-iddcxcheckosfeaturesupport)
- 若产品只面向 Win11 23H2+：用 1.10 即可拿到 HDR；要 D3D12/DisplayID 才需要 1.11（26H1+）。
- **Windows 10 已于 2025-10-14 结束支持**，产品没有理由再以 Win10 为最低目标。【已核实】[Windows 10 release information](https://learn.microsoft.com/en-us/windows/release-health/release-information)
- **Windows 11 26H2 已于 2026-11 全量可用**（release-health 状态页）。【已核实】[Windows 11 26H2 known issues](https://learn.microsoft.com/en-us/windows/release-health/status-windows-11-26H2)

### 1.3 所需 WDK / Visual Studio

- **最新 WDK 28000.3231 + Visual Studio 2026**（Community/Professional/Enterprise 均可）；VS 2022 用户可退回 **WDK 26100.6584**。【已核实】[Download the Windows Driver Kit](https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk)（文档 ms.date 2026-11-19）
- 需要匹配 build 号的 Windows SDK（WDK 28000 配 SDK 10.0.28000.x）；VS 安装时勾选"Desktop development with C++"+"Windows Driver Kit"组件。
- WDK 从 10.0.26100.1 起提供 NuGet 包；WDK 28000 支持 ARM64 原生开发/调试（ARM64 目标也要出货，VDD 就同时发 x64/ARM64）。
- 工程层面（推断自 sample/仓库）：
  - 用 WDK 的 **UMDF2 Driver** 模板或直接克隆 sample 工程；目标 IddCx 版本通过 `IDDCX_MINIMUM_VERSION_REQUIRED`（1.4 起，设为 3 即最低 1.3）和头文件/库版本控制；【已核实】[Building IddCx 1.4 drivers](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/building-iddcx1.4-drivers)
  - 驱动用 `IddCx0102` 作为 INF 的 `UmdfExtensions` 名称（微软 1.4 sample 与 VDD 1.10/1.11 的 INF 都这么写——这是类扩展的稳定名称，具体能力由编译时头和运行时检查决定）。【已核实】见 1.1 的两个 INF 链接
  - 参考实现：微软官方 sample 现位于 **`video/IndirectDisplay`**（目录内含 `IddSampleDriver`（驱动）与 `IddSampleApp`（用软件设备节点实例化驱动的示例应用））。【已核实】[Windows-driver-samples/video/IndirectDisplay](https://github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay)

### 1.4 对象模型与回调（驱动基本组成）

对象创建顺序（【已核实】[IddCx Objects](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx-objects)）：

1. **IDDCX_ADAPTER**：代表驱动的逻辑显示适配器。`IddCxAdapterInitAsync()` 两阶段初始化，OS 回调 `EvtIddCxAdapterInitFinished` 完成。无显式 destroy 回调，随 UMDF 设备停止而失效。创建时提供静态能力：`MaxMonitorsSupported`、`MaxDisplayPipelineRate`（总显示带宽）、`StaticDesktopReencodeFrameCount`、adapter flags、EndPointDiagnostics 等。【已核实】[IDDCX_ADAPTER_CAPS](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_adapter_caps)
2. **IDDCX_MONITOR**：`IddCxMonitorCreate()` + `IddCxMonitorArrival()` 完成到达；拔出时 `IddCxMonitorDeparture()`，对象销毁；再次插拔必须重新走 Departure/Arrival。monitor 信息含 ConnectorIndex（每 adapter 唯一、跨重启/驱动升级稳定，取值 0..MaxMonitorsSupported-1）、MonitorDescription（EDID 等）、**MonitorContainerId**（容器 ID，用于把 monitor 与同一物理设备内的音频/触摸等归组）。【已核实】[IDDCX_MONITOR_INFO](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_monitor_info)
3. **IDDCX_SWAPCHAIN**：OS 创建/销毁并挂到 monitor；驱动在 `EvtIddCxMonitorAssignSwapChain` 收到，在 `EvtIddCxMonitorUnassignSwapChain` 释放；驱动循环 `IddCxSwapChainReleaseAndAcquireBuffer()`（GPU 表面）或 1.5+ 的 `...ReleaseAndAcquireSystemBuffer()`（系统内存表面）→ 编码/处理 → `IddCxSwapChainFinishedProcessingFrame()`。
4. **IDDCX_OPMCTX**：Output Protection Manager 上下文（HDCP 等受保护内容），由 OS 在需要时创建/销毁。

必/可选回调（工程视角，来自 sample 与文档）：`EvtIddCxAdapterInitFinished`、`EvtIddCxAdapterCommitModes`、`EvtIddCxMonitorAssignSwapChain/Unassign`、`EvtIddCxMonitorGetPhysicalSize`（1.4+，无 EDID 时）、`EvtIddCxMonitorQueryTargetModes`、`EvtIddCxParseMonitorDescription`、`EvtIddCxMonitorI2C*`、`EvtIddCxMonitorSetGammaRamp` 等；硬件光标用 `IddCxMonitorSetupHardwareCursor`。【已核实】[1.10 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.10-updates) 列出了 HDR 相关新增 DDI 全表。

### 1.5 最小初始化/帧循环（推断整合，非官方单页）

1. `EvtDeviceD0Entry` 中/之后创建 adapter（`IddCxDeviceInitConfig` + `IddCxAdapterInitAsync`）；
2. 按配置创建 N 个 monitor（`IddCxMonitorCreate` + `IddCxMonitorArrival`），提供 EDID（和/或物理尺寸）；
3. OS 设置模式 → 驱动回调 commit modes；
4. OS 给每个 monitor 分配 swapchain → 驱动选渲染 GPU（`IddCxAdapterSetRenderAdapter`，1.4+）建 D3D device；新线程循环取帧（`ReleaseAndAcquireBuffer`），编码/拷贝，再 `FinishedProcessingFrame`；
5. 退出时 `UnassignSwapChain`、`MonitorDeparture`；D0Exit 释放。
   官方 sample 里有 `Direct3DDevice`、`SwapChainProcessor`、`IndirectDeviceContext` 三个类可作为骨架。【已核实】[sample README](https://github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay)

---

## 2. 一个 IddCx 驱动能做什么、不能做什么

### 2.1 EDID / 分辨率 / 刷新率

- **可以自定义 EDID**：monitor 创建时通过 `IDDCX_MONITOR_INFO.MonitorDescription`（`IDDCX_MONITOR_DESCRIPTION`，`Type=EDID`，可传完整 EDID 数据块）提供；无 EDID 时可返回 NULL，并用 `EVT_IDD_CX_MONITOR_GET_PHYSICAL_SIZE` 提供物理尺寸。【已核实】[IDDCX_MONITOR_DESCRIPTION](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_monitor_description)、[IddCx 1.4 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.4-updates-for-console-and-remote-idds)
- **IddCx 1.11 起支持 DisplayID-only 描述符**（纯 DisplayID、无 EDID；或 DisplayID+EDID 组合），但需先用 `IddCxCheckOsFeatureSupport` 检查 `IDDCX_DEVICE_FEATURES_1_11_DISPLAY_ID_ONLY`；OS 不支持却传 DisplayID-only 会报错。【已核实】[IDDCX_MONITOR_DESCRIPTION 与 IDDCX_MONITOR_DESCRIPTION_TYPE](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ne-iddcx-iddcx_monitor_description_type)
- **分辨率/刷新率由驱动上报的模式决定**：驱动返回 monitor modes/target modes（1.10+ 用 `IDDCX_MONITOR_MODE2` / `IDDCX_TARGET_MODE2` 带位深/色彩空间）；Windows 显示设置只能选驱动上报的模式。开源实现证明可上报 4K240、8K60、500Hz 等（Parsec：4K/240Hz；SudoVDA：640×480–7680×4320、60–500Hz）。【已核实】[Parsec VDD README](https://github.com/nomi-san/parsec-vdd)、[SudoVDA README](https://github.com/SudoMaker/SudoVDA)；模式能力来自文档 1.10。
- 带宽约束：`IDDCX_ADAPTER_CAPS.MaxDisplayPipelineRate` 是 adapter 总带宽，OS 保证所有激活模式之和不超过它；不限制就填 0。【已核实】[IDDCX_ADAPTER_CAPS](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_adapter_caps)
- 自定义模式在多数实现里需要"重启驱动/重新 arrival"才生效（VDD/SudoVDA 都需 reload；Parsec 最多读 5 个注册表自定义模式）。【已核实】[Parsec README](https://github.com/nomi-san/parsec-vdd)、[VDD wiki](https://github.com/VirtualDrivers/Virtual-Display-Driver/wiki)
- EDID 要合法（checksum/时序），否则 Windows 可能拒绝该 monitor 或回退（【推断】来自 EDID 机制与项目 EDID Lab 实践）。

### 2.2 HDR / WCG

- **1.10 起支持 HDR10 和 SDR Wide Color Gamut**：驱动需设置 `IDDCX_ADAPTER_FLAGS_CAN_PROCESS_FP16`，实现 `EVT_IDD_CX_ADAPTER_QUERY_TARGET_INFO`、`EVT_IDD_CX_PARSE_MONITOR_DESCRIPTION2`、`EVT_IDD_CX_MONITOR_QUERY_TARGET_MODES2`，用 `IddCxSwapChainReleaseAndAcquireBuffer2` 收 FP16 surface，接收 HDR metadata，并处理 SDR 白点（鼠标光标）。【已核实】[IddCx 1.10 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.10-updates)
- 版本现实：HDR 需要 **Windows 11 23H2+（IddCx 1.10）**；项目实践称 **24H2 才"完整支持"**，23H2 部分可用；Windows 10 完全不支持。【已核实（VDD wiki/版本表）、项目自述（SudoVDA）】[VDD IddCx-Info wiki](https://github.com/VirtualDrivers/Virtual-Display-Driver/wiki/IddCx-Info)、[SudoVDA README](https://github.com/SudoMaker/SudoVDA)
- HDR 的开关在 Windows 设置（需要显示器 EDID 声明 HDR + 驱动模式带 10-bit/FP16），驱动不能替用户打开 HDR。【推断】

### 2.3 DPI / 缩放

- 驱动**不能直接设定 Windows 缩放百分比**；可影响的是 **monitor 物理尺寸**（EDID 里的 mm 尺寸，或无 EDID 时 `EVT_IDD_CX_MONITOR_GET_PHYSICAL_SIZE` 上报），Windows 据此计算 DPI/推荐缩放，用户仍可在设置里覆盖。【已核实：物理尺寸机制】[IddCx 1.4 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.4-updates-for-console-and-remote-idds)；【推断：Windows 缩放行为】
- 虚拟显示器常见做法：EDID 里给一个合理的物理尺寸（如按 96 DPI 或期望 DPI 折算），让默认缩放符合产品预期；若给 0/非法尺寸，Windows 的行为不保证。【推断】

### 2.4 多个显示器

- 一个 adapter 能连多少 monitor 由 `MaxMonitorsSupported` 声明；`ConnectorIndex` 必须在 `[0, MaxMonitorsSupported-1]` 且跨重启稳定。【已核实】[IDDCX_MONITOR_INFO](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_monitor_info)
- 实践上限：**16 个/适配器**（Parsec：up to 16 per adapter；开源 Rust 实现亦写 `MAX_MONITORS = 16`；SudoVDA 默认 10）。【已核实：Parsec README/项目行为；推断：16 可能是 IDDCX_MAX_MONITORS 常量，微软公开文档未直接列出该常量值】
- 多 adapter：一个 UMDF 设备可创建一个 adapter；多个设备节点/多个驱动实例可创建多个 adapter；系统级显示器总数还受 Windows 限制（未核实具体数字）。【推断】
- VDD 支持运行时增删显示器（读配置/控制管道）；Parsec 要求应用每秒 ping 驱动，否则自动移除显示器。【已核实】[Parsec README](https://github.com/nomi-san/parsec-vdd)

### 2.5 显示器 ID / 序列号 / 幽灵显示器残留

- **Windows 用 EDID 识别显示器**：EDID 存在注册表 `HKLM\SYSTEM\CurrentControlSet\Enum\DISPLAY\...`；多个显示器若 EDID（厂商/产品码/序列号）相同，Windows 可能无法区分，导致显示配置不独立、切换异常。实践建议每个虚拟显示器给**唯一序列号/产品码**，并用 `MonitorContainerId` 保证身份唯一。【已核实：EDID 存储/唯一性要求（Q&A）】[Microsoft Q&A: monitor model/serial](https://learn.microsoft.com/en-us/answers/questions/1525390/command-to-get-monitor-model-number-and-serial-num)、[Multiple touchscreen monitors 唯一 EDID 讨论](https://learn.microsoft.com/en-ca/answers/questions/5595508/multiple-touchscreen-monitors-wont-stay-setup)；【已核实：ContainerId 字段】见 2.4 的 MONITOR_INFO；【推断：唯一性设计】
- **幽灵显示器（phantom/ghost display）**：驱动异常退出/未正确 `MonitorDeparture`、或 Windows 记住了旧拓扑时，会残留"已断开但仍列在设备管理器/显示设置"的显示器；清理通常要：设备管理器→查看→显示隐藏的设备→卸载灰色 monitor；必要时清 `HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\Configuration`（Parsec 已知的"Connectivity 注册表"问题就是 Windows 缓存每种显示器组合的布局）。【已核实：Parsec 已知问题】[Parsec README](https://github.com/nomi-san/parsec-vdd)；【推断：通用清理方法】
- 项目实践：VDD 卸载文档要求清注册表键/文件夹/（旧版）证书；驱动程序正确处理 Departure 是避免残留的关键。【已核实】[VDD Uninstall wiki](https://github.com/VirtualDrivers/Virtual-Display-Driver/wiki/Uninstalling-Virtual-Display-Driver)

### 2.6 安装 / 卸载方式，是否需要重启

- **安装（INF + 根枚举设备）**：
  1. `pnputil /add-driver MttVDD.inf /install` 只对已有设备节点有效；
  2. 根枚举虚拟设备的标准做法是 **设备管理器 → 操作 → 添加过时硬件 → 显示适配器 → 从磁盘安装 INF**；或 `devcon install <inf> Root\<HWID>`；或使用 `nefconw.exe --create-device-node`（Parsec 安装器就这么做）。【已核实：VDD wiki/Parsec README/attestation 文档的 devcon 用法】[VDD Installation wiki](https://github.com/VirtualDrivers/Virtual-Display-Driver/wiki/Installation)、[Parsec README](https://github.com/nomi-san/parsec-vdd)
  3. INF 关键项：`Class=Display`/`ClassGUID={4D36E968-...}`、`[Manufacturer]` 下 `Root\<HWID>`、`Include=WUDFRD.inf` + `Needs=WUDFRD.NT`、`UpperFilters="IndirectKmd"`、`HKR,"WUDF","DeviceGroupId"`、`UmdfService`/`UmdfServiceOrder`、`UmdfExtensions=IddCx0102`、`UmdfLibraryVersion=$UMDFVERSION$`、DLL 拷到 `%12%\UMDF`。【已核实】见 1.1 的 INF 链接
- **卸载**：设备管理器卸载设备（勾"删除驱动程序软件"）或 `pnputil /delete-driver oemXX.inf /uninstall /force`；再清残留配置/注册表。【已核实：VDD uninstall wiki + pnputil 通用用法】
- **是否必须重启**：
  - 正常安装/卸载**通常不需要重启**：设备立即启动/停止，显示器出现/消失；重启更多是"改 testsigning"、"驱动/GPU 驱动更新"、或出现黑屏/残留时的补救。【推断，依据 VDD/Parsec 使用体验与 testsigning 文档】
  - 改 `bcdedit /set testsigning on` **必须重启**；Secure Boot 开启时该命令会被拒（见 3.5）。【已核实】[Loading Test Signed Code](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option)
  - 驱动升级/GPU 驱动升级后建议重启或至少 disable/enable 设备；VDD 官方建议**升级 GPU/芯片组驱动前先卸载 VDD**，否则可能出现虚拟显示器抢占主显示导致黑屏。【已核实】[VDD README Troubleshooting](https://github.com/VirtualDrivers/Virtual-Display-Driver)

### 2.7 不能做什么（边界）

- 不能绕过驱动签名/Code Integrity（见第 3 节）。
- 不能提供内核态任意 hook；IDD 是 UMDF，只做显示。
- 不能直接读屏幕像素来"截屏"——只能拿到 OS 给你的 swapchain 帧（每个被分配的 monitor 一路）；无 swapchain 就无帧。
- 不能直接设置 DPI 缩放、HDR 开关、显示器排列（这些是 OS/用户或通过 Windows API 做的）。
- 不能使用 MPO/多平面叠加等 GPU 硬件特性（IDD 没有物理扫描输出/显示管线；【推断】）。
- 不能保证 HDR/10-bit 在所有 OS 版本可用（依赖 IddCx 1.10+ 和 OS 版本）。
- 纯软件 IDD 在 Windows Server 上要出货需 WHQL（attestation 不支持 Server）；Windows Server 的 IddCx 版本也较老（2019=1.3，2022=1.7）。【已核实】[Driver signing options](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings)、[IddCx versions](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx-versions)

---

## 3. 代码签名与分发（最重要）

### 3.1 前提：IddCx 驱动是 UMDF，不是内核模式代码

- 官方：IDD 是 **UMDF 驱动**，"doesn't support kernel-mode components"。【已核实】[Overview](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview)
- 微软原 Windows 驱动团队博客（存档）："UMDF drivers do not require Code Integrity Signing since they aren't kernel-mode code. However your driver package still needs to be signed so that it can't be tampered with & can be traced back to the author (or you continue to have unsigned driver popups)."【已核实（2007 存档博客，原则至今一致）】[Do UMDF drivers require signing?](https://learn.microsoft.com/en-us/archive/blogs/peterwie/do-umdf-drivers-require-signing)
- **2026 年 Windows Driver Policy 官方 FAQ 明确：该策略只作用于内核模式驱动**（"This feature applies to kernel-mode drivers only. User-mode applications are not affected by this policy."）。【已核实】[The Windows Driver Policy](https://support.microsoft.com/en-us/windows/hardware/drivers/the-windows-driver-policy)
- 结论【推断，但证据强】：**一个 IddCx UMDF 驱动不需要微软 WHCP/attestation 签名，也不需要测试模式；只需要一个 Windows 信任的 Authenticode 签名（厂商 OV/EV 证书，或自签证书预先导入"受信任的根/发布者"）。** 现实证据：VDD 用 SignPath Foundation 的第三方证书签驱动并直接分发；Parsec 用自家签名安装包；两者都在零售 Windows 上正常工作。【已核实（项目自述+签名提供方）】[VDD README（SignPath）](https://github.com/VirtualDrivers/Virtual-Display-Driver)、[Parsec VDD README（signed）](https://github.com/nomi-san/parsec-vdd)
- 注意：**"不需要微软签名" ≠ "不需要签名"**。无签名/不受信签名会弹"Windows 无法验证此驱动程序的发布者"，企业环境/开启 Smart App Control、UMCI、WDAC 时可能直接被拦；给用户分发应正式签名。【推断 + 3.5】

### 3.2 2026 年政策变化时间线（必须知道）

| 时间 | 事件 | 证据 |
|---|---|---|
| 2025-10-14 | Windows 10 结束支持（22H2 是最后版本） | 【已核实】[Windows 10 release info](https://learn.microsoft.com/en-us/windows/release-health/release-information) |
| 2026-03-23 | 微软 Driver Signing Options 文档改版：attestation 被归类为 **"Attestation signed drivers for testing scenarios"**，开篇"**For testing purposes only**" | 【已核实】[Driver signing options](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings)（ms.date 2026-03-23） |
| 2026-03-26/27 | 媒体披露：微软将于 **2026 年 4 月**起，Windows 11 默认不再信任"旧版交叉签名根计划"签发的内核驱动，仅认 **WHCP/WHQL** 签名（+允许列表） | 【已核实：媒体转述微软公告】[c114](https://www.c114.net.cn/cloudnews/71006.html)、[163](https://m.163.com/dy/article/KP0QIIOJ0511BLFD.html?spss=adap_pc) |
| 2026-04 | **Windows Driver Policy** 随 4 月安全更新上线：内核 CI 策略，先 **评估/审计模式**，满足 **250 小时运行 + 3 次重启（Server 2 次）** 且无违规后自动进入**强制模式**；强制后只允许 WHCP 签名驱动 + 白名单；事件日志 **3076（审计）/3077（拦截）**；可通过 `citool.exe --remove-policy "{8F9CB695-...}"` 关闭（2026-07 更新后无需关 Secure Boot） | 【已核实】[The Windows Driver Policy](https://support.microsoft.com/en-us/windows/hardware/drivers/the-windows-driver-policy) |
| 2026-08-20 | 微软 KB5125813：代码签名基础设施换代——**Microsoft Windows Production PCA 2011 于 2026-10-19 到期**，替换为 **Microsoft Windows Production PCA 2026**；2026 年底前转向 **RSA-3072/SHA-384**；**2027 转向抗量子（PQC）签名**；要求应用不要 pin 证书/算法，改用 WinVerifyTrust 等 API | 【已核实】[Preparing the Windows ecosystem for next-generation code signing](https://support.microsoft.com/en-us/servicing/os/windows/docs/2026/08/next-generation-code-signing) |
| 2026-11 | **Windows 11 26H2 全量可用**（含 26H1 早期版本，IddCx 1.11 已进 OS） | 【已核实】[26H2 known issues](https://learn.microsoft.com/en-us/windows/release-health/status-windows-11-26H2) |

对 IddCx 产品的含义：
- 只要 **不碰内核模式驱动**，2026-04 的 Windows Driver Policy 不直接约束我们；UMDF IDD 仍可通过第三方签名安装/加载。【推断，依据 3.1】
- 但 **证书链/签名算法在 2026–2027 会持续变动**：自建签名/验签代码不要 pin 旧根或固定 SHA-256，使用 WinVerifyTrust/系统 API；时间戳服务照常使用。【已核实 KB5125813 原文建议】
- 微软没有公开宣布"attestation 提交将停发"的日期（截至 2026-11 的 Q&A 仍在问；官方仍保留给测试场景）。【已核实：无公开退役日期】[Q&A 2026-11-29](https://learn.microsoft.com/en-sg/answers/questions/6086134/can-an-attestation-signed-driver-be-shipped-to-cus)

### 3.3 attestation signing 现状（截至 2026-12）

官方限制（【已核实】[Driver signing options](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings)、[Attestation sign drivers](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-attestation)）：

- **仍可用**：不需要 HLK，微软自动签名；需要 **EV 代码签名证书** + Partner Center/Hardware Dev Center 账号。
- **官方定性"for testing purposes only"**（2026-03 文档改版后的措辞），不提供"Windows Certified"背书。
- **不能发布到 Windows Update 零售受众**；只能用于 CoDev / Test Registry Key / Surface SSRK 等测试场景。
- **只支持 Windows 10 Desktop 及更高客户端**；**Windows Server 2016+ 不接受 attestation 签名**（要 WHQL）。
- 支持 **内核模式 + 用户模式**驱动（所以 UMDF 也可以送签，但没有必要）。
- 不能用于 ELAM/Windows Hello 等需要 PE 级别属性的二进制。
- **没有公开的 attestation 退役日期**；但"仅测试"定位 + 2026 年 WHCP 强制方向，**不应作为商业分发路径**。

### 3.4 WHQL / WHCP（HLK）

- **WHCP = Windows Hardware Compatibility Program**：用 HLK 测试 → Partner Center 提交 HLK 结果 + 驱动 → 微软签名；"recommended method for driver signing"，可用于 Windows Update 和所有 OS 版本（含 Server）。【已核实】[Driver signing options](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings)
- **注册 Windows Hardware Developer Program 必须已有 EV 证书**；注册需 Entra ID 全局管理员 + 法人联系人；EV 证书上传到 Partner Center。【已核实】[Register for the Hardware Developer Program](https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/hardware-program-register)
- 成本/周期【市场信息，非微软官方报价，标注为推断/参考】：
  - EV 代码签名证书：约 **$287–$685/年**（Sectigo 起价 ~$287、DigiCert ~$685，2026 年市价）；OV 约 $219–$400/年。【已核实：第三方价格页】[SSL Dragon 2026 对比](https://www.ssldragon.com/zh/blog/code-signing-certificate-providers/)
  - Partner Center 硬件开发者计划年费：市场资料称 **约 $99/年**（部分品类减免）；微软注册文档未写费用。【不确定】见 [sslagent WHQL 流程](https://www.sslagent.com/index.php/help/whqlwhcp-JPFYk)
  - WHQL/WHCP：准备到拿签名约 **2–6 周**（含 HLK 调试/返工）；HLK 需要控制器 + 物理测试机（HLK 传统上不支持 VM 作测试客户端，只有 VHLK 控制器虚拟化）。【市场经验 + 推断】[WHQL 2026 流程](https://cncertum.com/article/whql-2026-hlk-partner-center-163.html)
  - 纯软件 IDD 该选哪个 HLK product type（Display？Software Device？）**需向微软确认**，且 IDD 没有真实显示输出，部分显示类 HLK 测试可能不适用。【不确定】
- 结论：**只有当产品要进 Windows Update、要"Certified"品牌、或要支持 Windows Server 时，WHQL 才值得做；面向个人用户的 UMDF 虚拟显示器不必走 WHQL。**

### 3.5 测试签名（test signing）/ Secure Boot / HVCI 的实际可用性与代价

- `bcdedit /set testsigning on` 后**必须重启**；若 Secure Boot 开启，命令会报 **"The value is protected by Secure Boot policy and cannot be modified or deleted"**，必须进 BIOS **关闭 Secure Boot**；BitLocker 也可能阻碍修改。【已核实】[Loading Test Signed Code](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option)
- 测试签名模式会显示 **"Test Mode" 桌面水印**，且降低系统完整性保护，不适合最终用户。【推断/常识】
- **HVCI（内存完整性）**：要求内核驱动签名/兼容性达标；test-signed 内核驱动在 HVCI 开启时会被拦（错误 39/0x...）。【已核实：Q&A/项目实践】[HVCI blocks Custom Kernel Signer](https://learn.microsoft.com/en-au/answers/questions/5913942/hvci-blocks-custom-kernel-signer-cks)、[HVCI 与 WHQL 讨论](https://learn.microsoft.com/en-ie/answers/questions/1059754/i-meet-a-install-issue-on-win11-v22621-the-cerific)
- **但对 UMDF IDD**：HVCI/内核 CI 不检查用户模式 DLL，因此 **不必关 Secure Boot、不必开测试签名、HVCI 开着也能加载**（前提是包有受信任的 Authenticode 签名）。这正是 VDD/Parsec 这类 UMDF IDD 在默认 Win11 上可用的原因。【推断，证据：3.1 的官方说明 + 项目现实；建议做一次实机验证】
- 风险：若未来 Windows 把 UMDF 也纳入强制签名/白名单（政策扩展到 user-mode drivers），自签/OV 证书方案可能受影响；目前 FAQ 明确仅内核模式。【已核实：当前范围】+【推断：未来风险】

### 3.6 分发路径与成本（把驱动给朋友/用户）

| 路径 | 需要什么 | 成本/周期 | 是否合规/可用 | 适用场景 |
|---|---|---|---|---|
| **A. UMDF + 自有 OV/EV 证书签名**（推荐给个人/小产品） | 公信 CA 的代码签名证书（OV 或 EV）、签名 .cat/.dll、安装器 | 约 $200–500/年；1–2 周买证书 | **合规、无微软门槛**；用户安装时发布者可信，通常无警告；企业 SMART/WDAC 环境仍可能拦 | 个人用户、朋友、独立软件 |
| B. UMDF + 自签证书 + 用户导入 | 自签证书、安装脚本把证书导入"受信任的根/发布者" | 免费 | 可用但体验差、不专业；企业/托管环境不建议 | 开发者自用、内部测试 |
| C. 测试签名（testsigning） | 关闭 Secure Boot + 开测试模式 + 重启 | 免费但代价大 | **不建议给用户**（水印、安全性下降、部分设备 Secure Boot 不可关） | 仅开发调试 |
| D. attestation signing | EV 证书 + Partner Center 账号 | 证书费；签名本身免费；数天 | **官方仅测试用途**；不能 WU 零售；不支持 Server | 测试/内部预发 |
| E. WHCP/WHQL | EV + HLK 环境 + 提交 | 证书 + 设备/人力；2–6 周 | 合规、可用于 WU/Server/品牌 | 商业正式发行、企业/Server |
| F. 复用现成已签名包（如 Parsec/VDD 的签名安装包） | 无（直接用别人的二进制） | 免费 | **不适合作为自己产品的核心分发**：签名属于对方、许可证/EULA 限制、无法改代码、供应链风险 | 用户自行选择安装（你只做引导/检测） |

**"给朋友最便宜合规"结论**：
- 如果只是给朋友用：**直接把 MIT 项目（如 Virtual-Display-Driver）的官方签名发布包提供给他们自行安装**，或自己用 OV 证书签一个定制包；不要自己开测试模式。
- 如果想做成产品/收费：**自购 EV/OV 证书 + 自研安装器**（约 $300/年起）是最低门槛；上量/进 WU 再做 WHQL（几周 + EV）。attestation 不再适合作为唯一正式签名。

### 3.7 其他法律/合规注意

- 驱动包内不能包含你不拥有版权的二进制（例如 Parsec 的 `mm.dll`）；MIT 项目需保留版权与许可声明；微软 sample 是 **MS-PL**（不是 MIT），衍生发布需遵守 MS-PL（保留许可、专利授权条款；MS-PL 允许再分发衍生作品，但是否可整体改为 MIT 有争议——保守按 MS-PL 处理）。【推断/需法务确认】
- 2026 年证书换代：给用户签时间戳时用标准时间戳服务；自建验签逻辑避免 pin 微软根证书/算法。【已核实 KB5125813】

---

## 4. 开源可复用项目清点（2025-12 至 2026-12 状态）

> 星标/最后推送时间来自 GitHub API（2026-12-12 抓取）。"已签名"指发布物带有效数字签名（项目自述或签名提供方声明），不代表微软 WHQL。

| 项目 | URL | License | IddCx 目标 | 已签名发布 | 维护状态（2026-12） | 已知问题/备注 | 可复用性 |
|---|---|---|---|---|---|---|---|
| **微软 IddSampleDriver**（现名 `video/IndirectDisplay`，含 IddSampleApp） | [github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay](https://github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay) | **MS-PL** | 1.4 | 否（sample，需自签/测试模式） | 活跃（仓库 2026-12-08 有推送；7.9k★） | 单显示器、极简、无 HDR/EDID 定制；INF 有大量 TODO | ✅ 最佳起点（MS-PL 允许商用/闭源衍生，需保留许可；注意非 MIT） |
| **Virtual-Display-Driver (VDD/HDR)**（原 itsmikethetech，现 VirtualDrivers 组织） | [github.com/VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) | **MIT** | **1.11** | ✅ 是（SignPath Foundation 证书；x64/ARM64 驱动包 + 签名 Control 应用） | **非常活跃**（10.9k★，2026-12-03 发 26.12.3，214 open issues） | HDR 10/12-bit（Win11 23H2+）、D3D12、DisplayID、虚拟 I2C；已知：GPU 驱动更新后黑屏需先卸载、多显示器卡顿、看门狗/崩溃 issue、ARM64 签名 issue | ✅ 可复用/二开（MIT）；但它是微软 sample 衍生，底层有 MS-PL 代码，保守做法同时保留 MS 版权声明 |
| **parsec-vdd**（Parsec VDD 社区仓库） | [github.com/nomi-san/parsec-vdd](https://github.com/nomi-san/parsec-vdd) | **MIT**（仓库代码；驱动二进制为 Parsec 版权） | 1.5（0.45）；0.41=1.4；0.38=1.0 | ✅ 是（Parsec 官方签名安装包，builds.parsec.app） | 活跃（5.8k★，2026-12-12 仍有推送） | 无 HDR；最多 16 显示器；最多 5 个注册表自定义模式；已知隐私模式冲突、Win10 布局缓存问题、无用户登录前不可用 | ⚠️ 代码可复用（MIT），但**驱动二进制是 Parsec 的**，不能打包进自己产品；可作为"借用已签名驱动"的参照/用户自装方案 |
| **RustDeskIddDriver** | [github.com/rustdesk-org/RustDeskIddDriver](https://github.com/rustdesk-org/RustDeskIddDriver) | **MS-PL** | 1.2/1.4（项目自述） | ❌ 测试证书（test cert） | 活跃（108★，2026-11-25 推送） | 面向 RustDesk 的定制；功能有限；无 HDR | ✅ 可复用（MS-PL），但发布签名需自备 |
| **virtual-display-rs** | [github.com/MolotovCherry/virtual-display-rs](https://github.com/MolotovCherry/virtual-display-rs) | **MIT** | 1.4/1.5 | ⚠️ 项目证书（SignPath 等） | **停滞**（911★，最后推送 2025-03-03） | Rust 实现，JSON over pipe 控制；无 HDR；适合参考架构 | ✅ 可复用（MIT，注意近 21 个月未更新） |
| **Apollo（内置 SudoVDA）** | [github.com/ClassicOldSong/Apollo](https://github.com/ClassicOldSong/Apollo) | **GPL-3.0** | 1.10 | ⚠️ 项目证书 | 活跃（11.9k★，2026-05 推送） | HDR（24H2 完整）、小数刷新率；GPL 传染 | ⚠️ GPL-3.0：如果驱动与 Apollo 代码结合分发，需开源；商业闭源慎用 |
| **SudoVDA**（Apollo 的虚拟显示驱动） | [github.com/SudoMaker/SudoVDA](https://github.com/SudoMaker/SudoVDA) | **无 License**（README 称 MIT/CC0，但仓库无 LICENSE 文件 → 默认版权保留） | 1.10 | ⚠️ 项目证书 | 停滞（257★，2025-04 推送） | 8K/500Hz、HDR、GPU 选择、看门狗；License 状态**不确定/危险** | ❌ 不建议商用复用（无明确许可）；可作为技术参考 |
| **foundation-sunshine（含 ZakoDisplay）** | [github.com/AlkaidLab/foundation-sunshine](https://github.com/AlkaidLab/foundation-sunshine) | **GPL-3.0** | 1.10（ZakoDisplay） | ❌/⚠️ 测试证书 | 活跃（9.1k★，2026-12-12 推送） | 集成 ZakoDisplay（MIT）HDR 虚拟显示 | ⚠️ GPL；其中 ZakoDisplay 单独 MIT 可复用 |
| **ZakoDisplay（zako-vdd）** | [github.com/qiin2333/zako-vdd](https://github.com/qiin2333/zako-vdd) | **MIT** | 1.10 | ❌ 测试证书 | 活跃（62★，2026-12-08） | HDR、自定义分辨率、IOCTL 控制 | ✅ 可复用（MIT） |
| **Easy-Virtual-Display** | [github.com/KtzeAbyss/Easy-Virtual-Display](https://github.com/KtzeAbyss/Easy-Virtual-Display) | **无 License** | 1.9（封装 Parsec VDD 0.45） | ✅（用 Parsec 已签名包） | 活跃（1.7k★，2026-10） | 只是 Parsec VDD 的下载/安装封装 | ❌ 不可复用（无许可；且核心是 Parsec 二进制） |
| **usbmmidd_v2（Amyuni）** | [amyuni.com 下载](https://www.amyuni.com/downloads/usbmmidd_v2.zip) | **闭源免费软件**（专有许可） | 1.2（项目表） | ✅ 是（Amyuni 签名，历史上通过微软签名） | 不透明（官网/论坛更新少） | 老旧 IddCx 1.2、无 HDR、CLI/注册表控制；源码不可得 | ❌ 不可修改/再分发（EULA 未核实，保守禁止） |
| **lowlat-idd**（nomi-san/lowlat 的驱动，未发布） | [github.com/nomi-san/lowlat](https://github.com/nomi-san/lowlat) | MIT（仓库） | 1.4 | ❌ | 开发中（未正式发布） | 2025-2026 新项目，流媒体主机用 | 🔍 观察 |
| **2026 年新出现的小项目**：punktfunk（Rust IDD）、NortheBridge/LuminalVGD、RamazanKara/Rubylight、Nonary/vibeshine 等 | 见各 GitHub | 多为 MIT/Apache | 1.4–1.11 | 多为项目证书 | 活跃度/成熟度未逐一核实 | 说明生态仍在快速迭代（Rust 重写、D3D12 路径、HDR 修复） | 🔍 观察，不建议生产依赖 |

**复用结论（法律层面）**：
- **MIT / MS-PL**：可商用、可闭源衍生（保留版权与许可文本；MS-PL 有专利授权条款）。微软 sample 是 MS-PL，VDD 仓库虽标 MIT 但衍生自 MS-PL 代码，保守应同时保留微软版权声明。【推断，需法务复核】
- **GPL-3.0**：传染，分发二进制需提供对应源码；商业闭源产品不建议直接用。
- **无 License**：默认"保留所有权利"，**不能**合法复用/再分发。
- **Parsec/Amyuni 的驱动二进制**：是第三方签名产物，不能打包进你的产品（且无法改）；只能引导用户自行安装。
- **"已签名"≠"你可以签"**：任何复用代码后重新打包，都要用自己的证书重新签名。

---

## 5. 工程坑（性能 / 稳定性 / 兼容性）

### 5.1 性能与 4K60 可行性

- 数据路径：OS/DWM 合成 → GPU surface 交给 IDD → 驱动取出帧 → 编码/发送（远程）或丢弃（虚拟显示器仅维持桌面）。每帧 4K60 BGRA 8-bit 约 **33.2 MB/帧 × 60 ≈ 1.99 GB/s**；10-bit FP16 约 **3.98 GB/s**；4K120 约 3.98/7.96 GB/s。多显示器线性叠加。【推断：纯算术】
- **硬件/GPU 路径可行**：用 D3D11/D3D12 在 GPU 上取帧 + 硬件编码（NVENC/AMF/QSV）或 GPU 拷贝，4K60 在主流独显上可行；IddCx 1.4 起可选渲染 adapter（`IddCxAdapterSetRenderAdapter`），1.9 起可提升实时 GPU 优先级（`IddCxSetRealtimeGPUPriority`）。【已核实 DDI；4K60 可行性为推断】
- **软件/WARP 路径**：WARP 渲染时 swapchain 在系统内存，1.5 的 `IddCxSwapChainInSystemMemory`/`ReleaseAndAcquireSystemBuffer` 可避免一次 subresource copy，但 CPU 拷贝 4K60 ≈ 2 GB/s 内存带宽 + 编码，CPU 占用高、易掉帧；纯 CPU 软件编码 4K60 基本不现实（除非低帧率/低分辨率）。【已核实 1.5 机制；性能结论为推断】
- **D3D12 路径不总是更快**：2026 年有项目修复"4K HDR 在 RX 9070 XT 上变慢"，做法是**默认回退 D3D11 swapchain，把 D3D12 copy-queue 改为可选**——说明 D3D12 copy 队列在部分 GPU/驱动上反而慢。【已核实：第三方项目 release note】[Rubylight v7.8.3 release notes](https://newreleases.io/project/github/RamazanKara/Rubylight/release/v7.8.3)
- 多显示器：VDD issue #140 "2+ virtual monitors causes lag"、#100 "displays disconnect after some time and become CPU-intensive"。【已核实：GitHub issue 标题】[#140](https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/140)、[#100](https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/100)
- 建议：默认渲染在**实际负责编码的 GPU** 上；4K60 用 D3D11 起步、D3D12 作可选；限制模式列表数量；多显示器共享同一 swapchain 处理线程池需谨慎；用 `MaxDisplayPipelineRate` 表达真实带宽。

### 5.2 睡眠 / 唤醒

- IDD 必须正确处理 D0Entry/D0Exit 与电源 IRP；adapter 可在 D0 entry 后、D0 exit 前任一时刻初始化（文档明确允许）。【已核实】[sample README](https://github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay)
- 已知坑：唤醒后 D0 重新进入、控制接口重注册存在时间窗，客户端/控制程序过早判定"驱动死了"会 disable/enable 设备，导致首次会话失败（2026 年 punktfunk 项目的修复记录）。【已核实：第三方 commit】[punktfunk fix](https://git.unom.io/unom/punktfunk/commit/b6acbd09)
- 实践：唤醒后要重新确认 swapchain 有效、必要时重建 D3D device；显示器拔插/模式变化要走完整 Departure/Arrival；IddCx 1.10 提到"runtime power management"支持（版本表）。【已核实版本表；重建逻辑为推断】
- 用户侧：休眠后虚拟显示器丢失/黑屏通常 disable/enable 设备或重启驱动可恢复（VDD Control 提供"restart driver"）。【已核实功能存在】

### 5.3 驱动崩溃的后果（UMDF 是否影响系统稳定）

- **UMDF 崩溃不会蓝屏**：IDD 在 Session 0 的 WUDFHost 进程中运行，官方明确"驱动不稳定不影响系统整体稳定性"；最坏是该设备/该 WudfHost 进程重启，显示器暂时消失。【已核实】[Overview](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview)
- 仍有实际影响：
  - VDD issue #531：**IddCx 看门狗在 Assign/UnassignSwapChain 中杀掉驱动（WUDFVerifierFailure 0x10f/0x10e），虚拟显示器掉线、物理显示器保持黑屏**——UMDF 崩溃也可能让用户短暂无法使用显示。【已核实：issue 标题】[#531](https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/531)
  - 若虚拟显示器被 Windows 设为主显示/唯一显示，驱动重启会造成黑屏/桌面重排；建议产品引导"不要把虚拟显示器设为主显示"或在恢复逻辑上做保护。【推断】
- 隔离设计：给驱动设置唯一 `DeviceGroupId`；IddCx 1.9 起**禁止 UMDF 进程池共享**（驱动独占 WudfHost，避免影响其他 UMDF 驱动）。【已核实】[IddCx 1.9 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.9-updates)
- 驱动内不要做阻塞操作（编码/网络 IO 放线程池），避免看门狗超时（SudoVDA 提供 watchdog 秒数配置，默认 3s，可关）。【已核实：SudoVDA README】

### 5.4 Windows 更新 / 版本兼容

- OS 升级会改变 IddCx 版本（如 22H2→23H2 从 1.9→1.10），驱动必须运行时探测（`IddCxGetVersion`、`IddCxCheckOsFeatureSupport`、`IDD_IS_FUNCTION_AVAILABLE`），不能假设高版本 API 存在。【已核实】[1.11 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1-dot-11-updates)
- **GPU/芯片组驱动更新**：会在枚举显示设备时重排，虚拟显示器可能抢占主显示导致**开机黑屏**；VDD 官方建议更新前先卸载 VDD。【已核实】[VDD README Troubleshooting](https://github.com/VirtualDrivers/Virtual-Display-Driver)
- 2026 年起的驱动信任政策对 UMDF 不直接生效，但可能随未来政策扩展而变化（风险项）。【推断】
- 证书换代（PCA 2011→2026、SHA-384、PQC 2027）会影响签名/验签链，安装器与更新器要兼容。【已核实 KB5125813】
- Windows 10 已 EOL，不要以 Win10 为支持目标；最低建议 Win11 23H2（HDR）或 24H2（更稳）。【推断，基于版本表 + 项目实践】

### 5.5 多 GPU / 混合显卡

- IddCx 1.4 起可用 `IddCxAdapterSetRenderAdapter` 指定 swapchain 渲染 GPU；OS/用户的应用 GPU 偏好会与驱动偏好组合，产生"同 adapter/cross adapter"两条路径（官方文档给 Surface Book Intel+NVIDIA 的组合表）。【已核实】[IddCx 1.4 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.4-updates-for-console-and-remote-idds)
- 实践：应选择**编码/串流所在的 GPU**（如 NVENC 在 NVIDIA）作为 render adapter，否则 cross-adapter 拷贝有额外带宽/延迟；笔记本 dGPU 省电关闭时行为复杂。【推断】
- 1.9 的 `IddCxSetRealtimeGPUPriority` 可减少 GPU 繁忙时 IDD 取帧被饿死；但该 API 曾因滥用风险导致 1.9 禁止 UMDF 进程池共享。【已核实】[1.9 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.9-updates)
- 项目实践：VDD 提供"GPU selection"；SudoVDA 用注册表 `gpuName` 选卡；Apollo 支持小数刷新率/HDR。【已核实项目功能】

### 5.6 与 DWM / HDR 的交互

- HDR 模式下 DWM 提交 FP16 帧 + 每帧 HDR metadata；驱动必须按 1.10 的 DDI 变体实现，否则拿不到 HDR 帧/模式；SDR 内容的白点（SDR white level）需要驱动在光标/合成时应用（默认 80 nits）。【已核实】[1.10 updates](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.10-updates)
- Remote IDD 与 Console IDD 有差异：remote driver 不接收 HDR metadata/3×4 矩阵（应由客户端显示器提供）；可用 `IDDCX_ADAPTER_FLAGS_ALL_TARGET_MODES_MONITOR_COMPATIBLE` 报非常规模式（如按客户端窗口尺寸）。【已核实】同上
- HDR 需要 OS 版本和 EDID 双条件；23H2 可能"看运气"才有 HDR 开关，24H2 才较完整；Win10 无 HDR。【项目自述 + 版本表】
- 虚拟显示器被 Windows 当作真实显示器参与 DWM 合成/多显示器拓扑/全屏优化，可能出现：全屏游戏选错显示器、HDR 与 SDR 混用、刷新率不同导致 DWM 降频等。【推断/常见】

### 5.7 其他工程坑

- **EDID 冲突/幽灵显示器**：给每个虚拟显示器唯一序列号；卸载时正确 Departure；清理 `GraphicsDrivers\Configuration`（见 2.5）。
- **模式列表**：不要上报过多 mode（Windows 枚举/显示设置卡顿）；按需 `IddCxMonitorUpdateModes`/`UpdateModes2`。
- **不要用非驱动适用 API**（GDI/窗口/OpenGL/Vulkan）；用 DXGI/D3D11/D3D12。【已核实】
- **不要把耗时工作放在回调里**：swapchain 回调/看门狗有超时；编码放独立线程/线程池。【官方 sample 建议 + 推断】
- **ARM64**：WDK 28000 支持 ARM64 原生构建；VDD 提供 ARM64 签名包，但社区曾报 ARM64 签名问题（issue #465）。【已核实：issue 标题 + WDK 文档】
- **Hyper-V/GPU-PV/云主机**：虚拟显示器在 VM 中可用，但 GPU 能力/编码器受限；Parsec README 提到 Hyper-V guest 场景。【已核实：Parsec README】
- **安全软件/EDR**：会拦截未知驱动安装；企业环境可能需 WDAC/Intune 白名单。【推断】

---

## 6. POC 建议与待实测清单

**建议路线（面向产品可行性）**
1. 用微软 `video/IndirectDisplay` sample 或 VDD（MIT）做基线，目标 **IddCx 1.10（Win11 23H2+/24H2+）**，先做 1080p/4K60 单显示器 + 自定义 EDID + 多显示器（≤4）验证。
2. 签名：先用**测试证书 + 测试机**开发（或开发机开 testsigning，注意 Secure Boot），**出货前换成自有 OV/EV 证书签的 UMDF 包**；不需要 WHQL。
3. 安装器：`nefconw`/devcon/设备管理器三种方式选一（建议自带 root 设备创建逻辑），卸载要能清设备节点、驱动包、配置/注册表、残留 monitor。
4. 重点做稳定性：睡眠唤醒、GPU 驱动更新、驱动重启后显示拓扑恢复、看门狗超时保护（不要设虚拟显示器为主显示）。
5. 若要 HDR：目标 Win11 24H2+，实现 1.10 HDR DDI 全链路（FP16/metadata/SDR white），并在 NVIDIA/AMD/Intel 三类 GPU 上实测。
6. 若要 WU/Server/品牌：再评估 WHCP；先向微软确认 IDD 的 HLK product type 与测试适用性。

**待实测/待确认清单**
- [ ] 无微软签名的 UMDF IDD 在 **Win11 26H2 全新安装 + Secure Boot + HVCI + Smart App Control 开启**下安装/加载是否无警告（推断可行，需实测）。
- [ ] OV 证书（非 EV）签的 UMDF 驱动在零售 Win11 上安装体验（是否弹发布者警告/SmartScreen）。
- [ ] 纯软件 IDD 的 HLK product type 与 WHQL 可行性（问微软）。
- [ ] IddCx 1.11 在 26H1/26H2 的实际可用性（D3D12/DisplayID 在目标 GPU 上）。
- [ ] 4K60/4K120 多显示器在目标 GPU 上的 GPU/CPU 占用与延迟。
- [ ] 睡眠唤醒 + 驱动重启 + GPU 驱动升级的恢复流程。
- [ ] EDID 唯一性/幽灵显示器在真实用户机器的复现率与清理脚本。
- [ ] 2027 年 PQC/新 PCA 对签名与安装器的影响（持续跟踪）。

---

## 附录：关键来源清单（按重要度）

1. IddCx 版本表：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx-versions
2. IDD 总览（UMDF/Session 0/稳定性）：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview
3. IddCx 对象模型：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx-objects
4. IddCx 1.10（HDR）：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.10-updates
5. IddCx 1.11（D3D12/DisplayID）：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1-dot-11-updates
6. IddCx 1.9（GPU 优先级/禁止进程池）：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.9-updates
7. IddCx 1.4（render adapter/物理尺寸/EDID-less）：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx1.4-updates-for-console-and-remote-idds
8. 构建 1.4 驱动/最低 OS：https://learn.microsoft.com/en-us/windows-hardware/drivers/display/building-iddcx1.4-drivers
9. WDK 下载（28000.3231 + VS 2026）：https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk
10. 微软 IddCx sample：https://github.com/microsoft/Windows-driver-samples/tree/main/video/IndirectDisplay
11. Windows Driver Policy（2026-04，内核模式，3076/3077，评估/强制）：https://support.microsoft.com/en-us/windows/hardware/drivers/the-windows-driver-policy
12. 驱动签名选项（attestation=测试用途，WHCP=推荐）：https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings
13. attestation 流程：https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-attestation
14. 硬件开发者计划注册（EV 必备）：https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/hardware-program-register
15. 代码签名要求（EV）：https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-reqs
16. UMDF 是否需要签名（微软博客存档）：https://learn.microsoft.com/en-us/archive/blogs/peterwie/do-umdf-drivers-require-signing
17. 测试签名（需关 Secure Boot）：https://learn.microsoft.com/en-us/windows-hardware/drivers/install/the-testsigning-boot-configuration-option
18. 2026 下一代代码签名（PCA 到期/新 PCA/PQC）：https://support.microsoft.com/en-us/servicing/os/windows/docs/2026/08/next-generation-code-signing
19. Windows 10 结束支持：https://learn.microsoft.com/en-us/windows/release-health/release-information
20. Windows 11 26H2 状态：https://learn.microsoft.com/en-us/windows/release-health/status-windows-11-26H2
21. VDD（MIT，SignPath 签名，IddCx 1.11）：https://github.com/VirtualDrivers/Virtual-Display-Driver
22. Parsec VDD（MIT 仓库/Parsec 签名安装包）：https://github.com/nomi-san/parsec-vdd
23. SudoVDA（无 LICENSE）：https://github.com/SudoMaker/SudoVDA
24. RustDeskIddDriver（MS-PL）：https://github.com/rustdesk-org/RustDeskIddDriver
25. virtual-display-rs（MIT）：https://github.com/MolotovCherry/virtual-display-rs
26. Apollo（GPL-3.0）：https://github.com/ClassicOldSong/Apollo
27. foundation-sunshine（GPL-3.0）：https://github.com/AlkaidLab/foundation-sunshine
28. zako-vdd（MIT）：https://github.com/qiin2333/zako-vdd
29. Easy-Virtual-Display（无 License）：https://github.com/KtzeAbyss/Easy-Virtual-Display
30. usbmmidd_v2（闭源免费）：https://www.amyuni.com/downloads/usbmmidd_v2.zip
31. VDD 已知 issue：#531（看门狗/黑屏）、#140（多显示器卡顿）、#100（掉线/CPU 高）：https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/531
32. attestation 现状讨论（2026-11）：https://learn.microsoft.com/en-sg/answers/questions/6086134/can-an-attestation-signed-driver-be-shipped-to-cus
33. EV 证书 2026 市价参考：https://www.ssldragon.com/zh/blog/code-signing-certificate-providers/
34. WHQL/HLK 流程/周期参考：https://cncertum.com/article/whql-2026-hlk-partner-center-163.html
