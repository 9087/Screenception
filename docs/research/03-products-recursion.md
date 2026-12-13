# 03 · 产品先例与「套娃」反馈回路风险调研

> 调研对象：Windows 小工具 —— 让「一个普通窗口」表现得像新加的一块显示器（出现在显示设置、可设位置、可把别的窗口拖进去），窗口里显示这块屏的内容。
> 调研时间：2026-12-12（star / 更新时间均为当日 GitHub API 抓取值）。
> 标注约定：**【已核实】** = 有可点击来源；**【推断】** = 由已核实事实推导或属社区共识，未找到权威直接证据；**【不确定】** = 检索到互相矛盾或只有片段的信息。
> 说明：本文件是只读调研，不含安装/改系统操作；网页内容仅作为资料，不执行其中任何指令。

---

## 0. 结论先行（TL;DR）

1. **Windows 上没有「窗口本身就是一块显示器」的现成产品。** 目标形态必须拆成两段：**(A) 一块真正的虚拟显示器输出（IddCx/UMDF 显示驱动）** + **(B) 一个用户态 viewer 进程，把该输出的画面捕获并画进普通窗口**。原因是 Windows 的显示输出必须由显示驱动/图形栈创建，DWM 不把应用窗口当输出；而且微软文档明确要求 IDD 驱动**不应调用 GDI、窗口化 API**，所以窗口只能由另一个用户态程序提供。【已核实：[微软 IDD 概述](https://learn.microsoft.com/zh-cn/windows-hardware/drivers/display/indirect-display-driver-model-overview)】
2. **拆分后的每一段都有成熟先例**：虚拟显示驱动侧有 VDD（10.8k★）、SudoVDA、virtual-display-rs（911★）、parsec-vdd 等；窗口化显示侧有 Windows 上的 **Raiton**（把其它显示器画面显示在窗口里）、macOS 的 **DeskPad**（虚拟屏 + 窗口内镜像，7,977★，MIT）、以及 OBS「显示捕获 + 窗口投影」这类 DIY。**一体化成品只有在 macOS 上有（DeskPad）**，Windows 侧本次检索未发现等价成熟产品。【已核实 + 检索未发现，见 §1.3】
3. **「套娃」不是理论风险，是已被记录的真实故障模式**：把「显示某块屏的窗口」放回它自己显示的那块屏，必然形成捕获自环；OBS 官方 KB 专门有一篇 **Video Feedback Effect** 说明这一机制。更危险的是 Windows 显示拓扑本身：多块虚拟屏 + 持续合成已出现 DWM/DXGI/内核路径不稳定与 bugcheck，以及「显示拓扑归零 → dwm 黑屏 → QueryDisplayConfig 永久失效 → 只能断电」的整机级卡死案例。【已核实：OBS KB、VDD issue #490、LuminalVGD release notes，见 §2】
4. **产品化建议**：单实例、单/双虚拟屏、强制「扩展」而非「复制」、viewer 默认锁定在物理屏、**内建自捕获检测与熔断**（详见 §2.7）。不做「多开串联」向导，除非有熔断和上限。

---

## 1. 任务 1：现有产品与先例

### 1.1 先把需求拆成两件事

| 子需求 | 技术实质 | Windows 上的唯一正规路径 | 门槛 |
|---|---|---|---|
| 「真显示器」：出现在显示设置、可定位、可把窗口拖进去 | 图形栈里多一条 **display path / output** | **IddCx 间接显示驱动（UMDF 用户模式驱动）**，由驱动向系统报告 monitor，DWM 才有地方合成 | 驱动**必须签名**、**管理员安装**、触发设备重枚举；卸载/升级会扰动显示拓扑【已核实：LuminalVGD 安装脚本要求 elevated PowerShell；IDD 文档】 |
| 「窗口化显示」：窗口里显示这块屏的内容 | 捕获该 output 的合成画面 → 渲染进普通窗口 | **DXGI Desktop Duplication（DDA）**，或由驱动把 swapchain 帧共享给 app | 普通用户态程序即可；DDA 全机默认**最多 4 个并发捕获应用**、每进程每 output 只能一个 duplication 接口【已核实：[IDXGIOutput1::DuplicateOutput](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput)】 |

关键约束：**[已核实]** 微软 IDD 文档写明「驱动程序不应调用不适合驱动程序使用的用户模式 API，例如 GDI、窗口化 API、OpenGL 或 Vulkan」。也就是说，**驱动负责"造屏"，窗口必须另写一个用户态宿主**——目标产品天然是「驱动 + viewer」两件套，不可能是一个纯 app。

### 1.2 Windows 上的产品/项目盘点

| 名称 | 类型 | 原理 | 满足「真显示器」 | 满足「窗口化显示」 | 收费/开源 | 局限与备注 |
|---|---|---|---|---|---|---|
| **Virtual Display Driver (VDD, VirtualDrivers)** | 开源 IddCx 驱动 | 向 Windows 报告若干虚拟 monitor，可配分辨率/刷新率/EDID | ✅ | ❌（无 viewer，需第三方） | **MIT**，**10,858★**，2026-12-03 有推送，214 open issues | 只造屏；多屏/拓扑/DWM 稳定性问题多（见 §2）；社区事实标准 |
| **SudoVDA** | 开源 fork（VDD 分支） | 同 VDD，偏 HDR/8K | ✅ | ❌ | 无 license，257★，最后推送 2025-04-14 | 已基本停更，作为"另一个驱动来源"存在 |
| **virtual-display-rs** | 开源 Rust IddCx 驱动 | 同 VDD，Rust 实现 | ✅ | ❌ | **MIT**，**911★**，最后推送 2025-03-03 | 同上；社区讨论过 Windows 显示器数量硬限（§2.5） |
| **parsec-vdd / Parsec VDD** | 商业驱动 + 社区重实现 | IddCx 驱动；Parsec 官方给 Teams/Warp 用户最多 3 块虚拟屏 | ✅ | ❌（远程客户端显示，不是本机窗口） | 商业/社区重实现开源 | 社区 README：**单 adapter 最多 16 块**；**app 必须定期 ping 驱动，否则 1 秒内全部 unplug**（拓扑抖动来源）【已核实：[parsec-vdd README](https://github.com/jsqcool/parsec-vdd)】 |
| **Raiton（雷遁）** | Windows 免费软件（闭源，日本 Lancelot） | 把「扩展出来的其它显示器」画面**显示在一个窗口里**；支持用虚拟显示器/HDMI dummy 冒充的"屏" | ❌（它不造屏） | ✅ | **免费 + 偶尔广告**；2025-02 发布，2025-10 仍更新 | **本次检索到最接近"窗口化显示"的 Windows 成品**；与 VDD 组合即可逼近目标形态【已核实：[Impress 报道](https://forest.watch.impress.co.jp/docs/news/1663575.html)、[更新报道](https://forest.watch.impress.co.jp/docs/news/2052989.html)、[freesoft-100 介绍](https://freesoft-100.com/review/raiton.html)（检索摘要）】 |
| **spacedesk** | 驱动 + Viewer（网络） | Windows 装显示驱动，把另一台设备（平板/手机/PC）当扩展屏，Viewer 在**另一台设备**上显示 | ✅（本机多一块屏） | ❌（窗口在别的设备上） | 免费/商业分层 | 证明「驱动 + viewer」架构；本机不提供窗口；驱动控制台有「Clear Windows Display Settings」说明拓扑会脏【已核实：产品说明（检索摘要）】 |
| **Sunshine / Moonlight、LuminalShine + LuminalVGD** | 驱动 + 编码 + 远程客户端 | 虚拟屏 → 捕获 → 编码 → 客户端窗口 | ✅ | ⚠️ 窗口在**远程客户端**；本机不算 | Sunshine 开源；LuminalVGD AGPL-3.0 | 与目标最接近的工程实现，其 release notes 是 §2 的关键事故证据 |
| **Windows「无线显示 / Connect」** | 系统自带 Miracast sink | 把**另一台设备**投过来的屏幕显示在一个窗口里（本机当接收端） | ✅（对方是显示器输出） | ✅（官方窗口化先例） | 系统功能 | 方向相反：显示的是别的设备的桌面，本机窗口拖不进去；Win11 22H2+「Connect」应用不再随系统提供，改为可选功能「Wireless Display」，新版本默认不装【已核实：[MS Q&A](https://learn.microsoft.com/en-ie/answers/questions/4143575/ms-connect-app-not-available-after-installing-wire)、[MS Q&A](https://learn.microsoft.com/en-sg/answers/questions/5562364/can-no-longer-use-my-surface-pro-8-to-project-to-s)】 |
| **Hyper-V VMConnect / RDP / Windows Sandbox** | 会话/虚拟机显示在窗口里 | 虚拟机的虚拟显卡输出渲染到窗口 | ✅（VM 内） | ✅（窗口化） | 系统功能 | 不是「本机桌面的扩展屏」，**不能把宿主窗口拖进去**；属于"另一个会话"【推断/常识】 |
| **ZoneScreen** | 2000s 开源/免费工具 | **内核态虚拟显示驱动 + 用户态 Wizard** 捕获画面并发到另一台 PC 显示 | ✅ | ⚠️ 窗口在另一台 PC | 免费（老工具） | 历史上就验证了「驱动 + 捕获器 + viewer」架构；仅支持到 Win7 时代，已过时【已核实：[ZoneOS 官网](https://zoneos.com/zonescreen/)】 |
| **MaxiVista** | 2000s 商业软件 | 主 PC 上模拟虚拟显卡，副 PC 上跑 viewer | ✅ | ⚠️ 另一台 PC | 商业（已长期停更，推断） | 同上，历史先例【已核实：[MaxiVista 文档](https://www.maxivista.com/doc/)】 |
| **DIY 组合：VDD + Raiton / OBS 投影 / ffplay** | 拼装 | VDD 造虚拟屏；Raiton 或 OBS「显示捕获 + 窗口投影」把该屏显示在窗口；ffmpeg/ffplay 也可抓 DDA 后开窗 | ✅ | ✅ | 各组件开源/免费 | **最现实的 Windows 复现路径**；有作者自述用「虚拟显示驱动 + Raiton」实现演示预览窗口【已核实：Qiita 文章（检索摘要，正文页当前 404）；OBS 方案见 §2】 |

**补充：把「虚拟屏画面」直接给 app 的开源尝试（最接近"驱动内建 viewer 通道"）**
- **LumaIddDriver**（MS-PL，3★，2026-12-05）：IddCx 驱动把帧通过文档化接口暴露给任意应用，而不是让 app 去 DDA 抓屏。【已核实：[GitHub](https://github.com/LumaLinkDevTeam/LumaIddDriver)】
- **adipose/idd-vdisplay**（MIT，1★）：可插拔虚拟显示器，并把桌面送来的原始帧交回用户态。【已核实：GitHub API 检索结果】
- **Saretheya/CustomVDD**（MIT，0★）：主打"**把虚拟显示器与串流连接解耦，避免 display topology churn 与宿主机 DWM freeze**"——直接点出本调研 §2 的核心痛点。【已核实：[GitHub](https://github.com/Saretheya/CustomVDD)】

### 1.3 关键判断：Windows 上到底有没有"接近的产品"？

- **没有"窗口即显示器"的单体成品。** 驱动、viewer 两块都需要，且本次检索未发现 Windows 上有把两者做在一起、并处理了自捕获问题的成熟工具。【检索未发现 / 不确定】
- **最接近的两种形态**：
  1. **成品 + 成品拼装**：VDD（造屏） + Raiton（把屏放进窗口）——用户侧已经有人这么用；缺点是要装驱动、两个软件、无防套娃。
  2. **开源原型**：LumaIddDriver / LumaIddDriver 式"驱动直接交帧"，但目前只有个位数 star、2026-12 才创建，属实验品。
- **最有参考价值的一体化先例在 macOS**：DeskPad 的 README 原文即"creates a virtual display that is mirrored within its application window"，形态与目标 100% 一致。【已核实：[Stengo/DeskPad](https://github.com/Stengo/DeskPad)】
- **产品空档（机会）**：Windows 上缺一个「虚拟屏 + 窗口 viewer + 防自捕获/防幽灵屏 + 一键清理」的一体化工具。这个空档真实存在，但主要成本在**驱动签名/安装/稳定性**，而不是窗口显示本身。【推断】

### 1.4 其它平台先例

**Linux / X11**
- **Xvfb**：虚拟 framebuffer 的 X server，无显示硬件也能跑桌面；**Xephyr**：把另一个 X server 嵌进一个窗口（"窗口即显示"的经典实现）；**Xpra**：远程/无缝窗口，可把远端应用的窗口显示在本机。它们通常是**另一个 X display**，不进入主桌面的多显示器拓扑；要做"主桌面多一块屏"得靠 xrandr/合成器。【已核实：[Xpra issue #1247 讨论 Xvfb/Xephyr 用法](https://github.com/Xpra-org/xpra/issues/1247)、[Xpra X11 配置注释](https://github.com/Xpra-org/xpra/blob/9d980f569f746414af9eb8f975c2e2b32be3f94e/fs/etc/xpra/conf.d/55_server_x11.conf.in)】
- **vkms（Virtual Kernel Modesetting）**：**内核态软件 KMS 驱动**，上游内核自带，"enable a virtual display with no need of a hardware display capability"，是 Linux 版 IddCx 的对应物，且**不需要签名、不需要额外安装**。【已核实：[kernel.org vkms 文档](https://docs.kernel.org/gpu/vkms.html)】
- **Wayland**：合成器可以把虚拟输出做成**窗口**。Hyprland 官方 wiki 明确 `hyprctl output create wayland` 的效果是 "**Creates an output as a Wayland window**"，另有 headless backend 可建无头显示器。【已核实：[Hyprland wiki](https://wiki.hypr.land/0.55.0/configuring/advanced-and-cool/using-hyprctl/)】→ Linux 上"窗口即输出"几乎是**一等公民**。
- **wlroots 系合成器**（sway 等）通过 wlroots 的 output-management 支持创建虚拟/headless 输出，是"多一块屏"的标准做法（`wlr-randr`/合成器 IPC 创建 output）。【推断/常识，基于 wlroots 架构；本次未单独抓到权威链接】这反过来说明：Linux 把"虚拟输出"当普通资源，应用层即可创建。
- 参考项目 **moreland**：用 Hyprland headless 虚拟输出 + 零拷贝捕获，验证了"虚拟输出 + 捕获"的完整链路。【已核实：[moreland 文档](https://github.com/adiimanav/moreland/blob/e333374e2fdefc4bade456de8169621e18db76ce/docs/01-capture.md)】

**macOS**
- **DeskPad**（Swift/MIT/**7,977★**/2026-02-28 最后推送）：创建虚拟显示器并在自己的 app 窗口里镜像；拖鼠标进虚拟屏时会把窗口高亮置前；需要屏幕录制权限。用的是私有 **CGVirtualDisplay** API（Chromium 测试代码与 DeskPad 的私有头文件都佐证）。【已核实：[DeskPad](https://github.com/Stengo/DeskPad)、[Chromium CGVirtualDisplay 用法](https://chromium.googlesource.com/chromium/src/+/HEAD/ui/display/mac/test/virtual_display_util_mac.mm)】
- **BetterDisplay**（商业）：有正式的「Virtual Screen」功能文档，可创建/连接虚拟屏、配模式、做镜像。【已核实：[BetterDisplay Virtual Screen 文档](https://betterdisplay.pro/guide/interface-reference/settings/displays/virtual-screen/)】

### 1.5 为什么 Linux/macOS 容易、Windows 不同

| 维度 | Linux | macOS | Windows |
|---|---|---|---|
| 虚拟显示怎么来 | vkms 内核 upstream；或 Xvfb/Xephyr 用户态服务器 | CGVirtualDisplay 私有 API，用户态可调 | **必须写 IddCx/UMDF 驱动**（或老式 WDDM 内核驱动）【已核实：IDD 文档】 |
| 安装/签名 | 无需签名，模块加载即可 | 私有 API，无驱动签名 | **驱动需签名 + 管理员安装 + 设备重枚举**；升级/卸载扰动拓扑【已核实：LuminalVGD 安装说明】 |
| 窗口能否直接是输出 | **能**（Wayland 合成器 `output create wayland`） | 无，但窗口镜像虚拟屏很自然（ScreenCaptureKit 等） | **不能**；DWM 只把 display path 当输出，窗口只是合成结果【推断，基于 IDD/DDA 文档】 |
| 捕获接口 | PipeWire / 合成器协议 | ScreenCaptureKit | DDA：**全机默认最多 4 个并发捕获应用**、每进程每 output 一个【已核实：DXGI 文档】 |
| 系统级风险 | 合成器崩了只影响会话 | 私有 API 可能随系统升级失效 | **显示拓扑/DWM 是系统级**：拓扑归零可导致 dwm 黑屏、显示 API 永久失效，需重启/断电【已核实：LuminalVGD 事故记录】 |

一句话：**Linux/macOS 的"窗口即屏"能在用户态完成；Windows 必须引入驱动，成本和风险都在驱动层**。【推断，但每一行都有已核实事实支撑】

### 1.6 GitHub 开源项目清单（star/更新/license，2026-12-12 抓取）

| 仓库 | 定位 | ★ | 最近推送 | License | 与目标的差距 |
|---|---|---|---|---|---|
| [VirtualDrivers/Virtual-Display-Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) | Windows 虚拟显示驱动（事实标准） | **10,858** | 2026-12-03 | MIT | 无 viewer；多屏稳定性问题多 |
| [Stengo/DeskPad](https://github.com/Stengo/DeskPad) | macOS 虚拟屏 + 窗口镜像（**最接近目标形态**） | **7,977** | 2026-02-28 | MIT | 仅 macOS；私有 API；无防套娃证据 |
| [roshkins/IddSampleDriver](https://github.com/roshkins/IddSampleDriver) | 最早的社区 IddCx 示例驱动（VDD 的上游） | 846 | 2023-12-19 | 无 | 示例级，无 viewer |
| [ge9/IddSampleDriver](https://github.com/ge9/IddSampleDriver) | 上述的维护分支（VDD 直接父仓库） | 1,028 | 2024-01-08 | 无 | 同上 |
| [MolotovCherry/virtual-display-rs](https://github.com/MolotovCherry/virtual-display-rs) | Rust 虚拟显示驱动 | 911 | 2025-03-03 | MIT | 无 viewer；讨论过 Windows 显示器数上限 |
| [SudoMaker/SudoVDA](https://github.com/SudoMaker/SudoVDA) | VDD 的 HDR/8K 分支 | 257 | 2025-04-14 | 无 | 无 viewer；停更 |
| [NortheBridge/LuminalVGD](https://github.com/NortheBridge/LuminalVGD) | 串流专用 IddCx 驱动（AGPL-3.0，1★） | 1 | 2026-09 | AGPL-3.0 | 其 release notes 是 DWM/TDR 事故的一手证据 |
| [LumaLinkDevTeam/LumaIddDriver](https://github.com/LumaLinkDevTeam/LumaIddDriver) | 驱动把帧暴露给任意 app | 3 | 2026-12-05 | MS-PL | 最接近"驱动+viewer 通道"，但极早期 |
| [Saretheya/CustomVDD](https://github.com/Saretheya/CustomVDD) | 持久化虚拟屏，避免 topology churn/DWM freeze | 0 | 2026-09 | MIT | 设计参考，非产品 |
| [adipose/idd-vdisplay](https://github.com/adipose/idd-vdisplay) | 可插拔虚拟屏并把原始帧交回用户态 | 1 | 2026-09 | MIT | 实验性 |
| [jsqcool/parsec-vdd](https://github.com/jsqcool/parsec-vdd) | Parsec VDD 的社区重实现/工具 | — | — | 见仓库 | 证明了 16/adapter 与"ping 保活"机制 |

> 备注：VDD 本身是 **fork**（`ge9/IddSampleDriver` → `VirtualDrivers/Virtual-Display-Driver`，且 `SudoMaker/SudoVDA` 又是 VDD 的 fork）；上游 `roshkins/IddSampleDriver` 无 license，这是商用前必须理清的法律风险点。【已核实：GitHub API 的 fork/parent 字段】

**「驱动 + viewer 组合」检索结论**：开源世界里**没有**一个仓库同时提供「IddCx 虚拟屏 + 窗口化 viewer + 防自捕获」三件套。最接近的是三种半成品：①驱动 + 把帧暴露给外部 app（LumaIddDriver、adipose/idd-vdisplay）；②驱动 + 远程串流客户端（LuminalVGD/Sunshine 系）；③viewer + 依赖外部驱动（Raiton，闭源）。macOS 的 DeskPad 是唯一「驱动 + 窗口内镜像」一体化开源实现。【已核实 + 检索未发现】

---

## 2. 任务 2：「套娃」/ 反馈回路风险证据

### 2.1 直接自捕获：把 viewer 放到它自己显示的屏上

**机制**：viewer 捕获的是「该 output 最终合成后的画面」。一旦 viewer 窗口本身就落在被捕获的 output 上，捕获帧里就含有 viewer 上一帧的画面；viewer 再显示它 → 下一帧又包含……形成无限递归镜像（mise en abyme）。这与"摄像机对着显示器"的视频反馈完全同构。【已核实：[Wikipedia: Video feedback](https://en.wikipedia.org/wiki/Video_feedback)】

**官方级证据（同一机制的最小复现）**：
- OBS 官方知识库 **Video Feedback Effect Troubleshooting**：「你让 OBS 捕获的显示器恰好就是 OBS 所在的显示器」，画面会像隧道一样无限重复；解决办法是把 OBS 移到别的显示器/最小化。【已核实：[OBS KB](https://obsproject.com/kb/video-feedback-effect-troubleshooting)】
- OBS 论坛（开发者回复）：「这是正常的，因为 OBS 和被捕获的显示器在同一个屏幕上……这叫 Video Feedback Effect」。【已核实：[OBS 论坛](https://obsproject.com/forum/threads/capture-is-mirroring-itself.89296/)】
- OBS 的「源投影/窗口投影」只要落在被捕获的显示器上，同样进入无限预览循环。【已核实：[OBS 论坛](https://obsproject.com/forum/threads/projector-preview-not-working.190119/)】
- 这些案例说明：**只要"显示捕获内容的窗口"出现在"被捕获的输出"上，自环就必然发生**，与是不是虚拟屏无关；虚拟屏只是让这个自环更容易被用户无意触发（因为虚拟屏没有物理实体，用户会把 viewer 拖上去"看看那块屏"）。

**表现（按严重度）**：
1. **无限镜像**：视觉上隧道化，用户立刻可见。【已核实】
2. **画面变暗/变糊/偏色**：每绕一圈都要重新缩放/采样/色彩转换（HDR↔SDR、RGB↔YUV），逐层衰减；视频反馈的经典行为就是中心收敛、整体变暗。【推断，依据 video feedback 机制】
3. **持续满载/卡顿/发热**：自环让被捕获画面**每一帧都在变**，捕获无法进入"画面没变就跳过"的省电路径；叠加 DWM 合成、GPU 拷贝与呈现，形成恒定高负载。OBS 侧的证据是「显示捕获源即使未勾选也会持续运行并造成大幅掉帧」。【已核实：[OBS 论坛](https://obsproject.com/forum/threads/display-capture-runs-even-if-unchecked-causing-massive-frame-drop.39996/)】
4. **驱动/DWM 级故障**：见 §2.3。

### 2.2 四种会把套娃"接上"的拓扑（产品必须逐一挡住）

```
拓扑 A（自环，最常见）
  虚拟屏 V ──合成──▶ 捕获 ──▶ viewer 窗口
       ▲                          │
       └──────── 窗口被拖到 V 上 ──┘

拓扑 B（互环）
  屏 V1 ◀─ viewer2 ◀─ V2
    │                   ▲
    └──▶ viewer1 ───────┘      （两个实例互相显示对方）

拓扑 C（duplicate 环路）
  物理屏 P（复制模式）═ 虚拟屏 V（内容相同）
  viewer 在 P 上显示 V ⇒ V 的画面里有 viewer ⇒ 自环（用户甚至没把窗口拖到虚拟屏）

拓扑 D（N 层串联）
  屏1 → viewer1(在屏2) → 屏2 → viewer2(在屏3) → … → 屏N
  每层 +1 帧延迟 + 1 次重采样；并发捕获进程数累积
```

- **拓扑 C 是 Windows 特有陷阱**：Windows「复制/扩展」二选一。如果虚拟屏设成 duplicate 主屏，那么"viewer 显示虚拟屏"等于"viewer 显示主屏"，窗口必然在画面里 → 自环；用户会以为"我只是想镜像一下"。【推断】
- **拓扑 D 撞 API 上限**：同一会话内默认最多 **4 个进程**能同时使用 DDA，超了返回 `DXGI_ERROR_NOT_CURRENTLY_AVAILABLE`；每个进程对同一 output 只能有一个 duplication 接口。【已核实：[DXGI 文档](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput)】多实例串联时，这条限制会先于"性能不够"触发。

### 2.3 真实故障案例：DWM / 内核 / 显示栈

| 案例 | 现象 | 证据强度 |
|---|---|---|
| **VDD issue #490**（2026-05-30，Win11 26200，4 块 MTT VDD 虚拟屏） | Kernel-Power 41 **静默重启** + 0xA/0xD1 bugcheck（WinDbg 判 memory_corruption）；崩溃前 ETW 集中在 `Dwm-Core`/`DxgKrnl`/`IndirectDisplays-ClassExtension`/`DXGI`/`Direct3D11`（某 7 秒切片 39,071 条事件）；作者指出驱动早于 PR #482「多显示器 swapchain 线程修复」 | **已核实，但报告者自己声明"不证明 VDD 是唯一根因"**，共同因素是 4 块虚拟屏 + 持续合成【[issue #490](https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/490)】 |
| **LuminalVGD alpha.6**（2026-07-31 发布的版本，记录 2026-07-30 事故时间线） | GPU 复位后驱动把「唯一活动虚拟屏」departure → **活动显示数归零 → dwm 报黑屏**；随后 `QueryDisplayConfig` 连续 48 次返回 SUCCESS 但 **0 paths**，再永久 `ERROR_NOT_SUPPORTED`；dwm 被销毁重建并继承 wedge；**只能断电恢复**；同一 departure 广播 `DBT_DEVNODES_CHANGED` 导致游戏 0xC000041D 崩溃 | **已核实（项目自述的一手时间线）**，说明显示拓扑"真空"是整机级故障【[release notes](https://github.com/NortheBridge/LuminalVGD/releases/tag/v0.1.0-alpha.6)】 |
| **LuminalVGD alpha.4 注记** | 「machine-wide display-stack wedges … where a virtual display was the exclusive active display each time」；结论是 TDR 恢复**绝不能等待间接显示路径** | 已核实【[release notes](https://github.com/NortheBridge/LuminalVGD/releases/tag/v0.1.0-alpha.4)】 |
| **LuminalShine 26.06.2 排障建议** | 出现空白/无法恢复时，建议切换虚拟显示驱动并**重启**以清除 "wedged display API" | 已核实【[release note](https://newreleases.io/project/github/NortheBridge/luminalshine/release/26.06.2)】 |
| **显示拓扑变更会打断 DWM/捕获** | 项目自述 `SetDisplayConfig` 每次提交整条活动路径集合会干扰第一块屏的 DWM/capture，"是卡顿的可疑来源（非证明）"；另有 StackOverflow 讨论 `ChangeDisplaySettings` 会导致 DWM buffer 销毁重建/闪屏 | 已核实（但均为二手/自述）【[PERFORMANCE_WORK.md](https://github.com/RamazanKara/Rubylight/blob/v2.2.13/rust/PERFORMANCE_WORK.md)、[SO](https://stackoverflow.com/questions/75835428/difference-between-changedisplaysettings-vs-setdisplayconfig-to-change-the-d)】 |

**结论**：把"多块虚拟屏 + 每屏一个持续捕获 + 每屏一个 viewer"做成常态，等于把系统放在一个社区已经反复踩坑的配置上；**单实例单屏风险可控，多实例串联则进入事故区**。【推断，基于上述已核实案例】

### 2.4 幽灵显示器 / 重复「通用即插即用监视器」/ 编号与布局错乱

| 证据 | 内容 |
|---|---|
| **VDD issue #148**「Duplicate Displays on Reinstall」 | 卸载重装驱动后产生**重复显示器**，设备管理器删不掉、重启又回来；issue 被 close，但 15 条讨论说明不是个例【已核实：[issue #148](https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/148)】 |
| **MS Q&A 多例** | 「明明只有一个显示器却多出来一个显示器」；「虚拟显示器无法删除（NVIDIA app/控制面板会把它装回来）」；「多出来一个不存在的『通用非即插即用监视器』，卸载又出现，疑与远程控制软件创建的虚拟显示器有关」【已核实（官方论坛用户案例）：[1](https://learn.microsoft.com/zh-cn/answers/questions/2337128/question-2337128)、[2](https://learn.microsoft.com/zh-cn/answers/questions/3855243/question-3855243)、[3](https://learn.microsoft.com/zh-cn/answers/questions/4127586/question-4127586)】 |
| **Plugable 官方支持文** | 专门教用户用「设置里的显示编号」找出 phantom display 并清理 → ghost monitor 是行业常见支持项【已核实：[Plugable](https://plugable.com/products/UD-7400PD)（"How To Fix the Phantom Display in Windows"）】 |
| **parsec-vdd** | 驱动要求宿主 app **周期性 ping** 保活，否则 1 秒内**全部 unplug** → "反复创建/销毁"不是假设，是产品默认行为；这类设计最容易留下拓扑残影【已核实：[README](https://github.com/jsqcool/parsec-vdd)】 |
| **CustomVDD** | 直接把「避免 display topology churn 与宿主机 DWM freeze」写进项目简介 → 说明 churn 是公认痛点【已核实：[GitHub](https://github.com/Saretheya/CustomVDD)】 |
| **显示器身份决定布局记忆** | LuminalVGD 明确：恢复时让 monitor 以**相同 container GUID + connector** 重新到达，Windows 才会套用"记住的拓扑" → 反推：身份不稳定 ⇒ 编号/位置/主屏记忆错乱【已核实 release note；推论部分为推断】 |
| **编号错乱实案** | 「更换新显示器后系统始终识别为第二屏、无法设为主屏，需在显示设置里重新识别编号」【已核实（社区文章，非 MS 官方）：[volcengine](https://www.volcengine.com/article/118489)】 |
| **显示器到场失败** | VDD issue #355：设备管理器能看到 VDD，但显示设置里没有对应显示器 → "驱动在但屏不出来"也是常见失败模式【已核实：[issue #355](https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/355)】 |

**对产品的含义**：如果工具每次启动都「创建虚拟屏 → 用 → 销毁」，用户会累积"显示器 2/3/4"残影、布局每次丢失、主屏被抢走；正确做法是**持久化一块稳定的虚拟屏**（固定 EDID/序列/container GUID），只在用户显式删除时才移除。【推断，但 CustomVDD/LuminalVGD/parsec-vdd 三处证据同向】

### 2.5 Windows 对显示数量/拓扑的限制与合成开销

| 项 | 事实/经验值 | 状态 |
|---|---|---|
| OS 级显示器数量 | 微软 Q&A 口径是「没有 OS 硬上限，取决于 GPU/硬件」 | 已核实（[MS Q&A](https://learn.microsoft.com/de-de/answers/questions/2808719/maximale-anzahl-unterst-tzter-anzeigeger-te)） |
| 实际可用数量 | 社区/厂商经验集中在 **10–16 路**：Plugable 支持称"图形子系统硬限在 14–16 台区间"；日媒实测第 17 台能识别但显示异常；virtual-display-rs 讨论称"Windows 似乎有 10 台硬限，也可能 16+" | **不确定**（[Plugable](https://support.plugable.com/t/14-monitor-setup/7869)、[PC Watch](https://pc.watch.impress.co.jp/docs/news/yajiuma/1330073.html)、[discussion #37](https://github.com/MolotovCherry/virtual-display-rs/discussions/37)） |
| 每 adapter 虚拟屏数量 | parsec-vdd：**单 adapter 最多 16 块** | 已核实（README） |
| 每进程/全机 DDA 捕获 | 每 output 每进程 1 个 duplication 接口；**同一会话内默认最多 4 个进程可同时使用 DDA** | 已核实（DXGI 文档） |
| 物理输出/GPU 路径 | 消费级 GPU 常见 3–4 路；NVIDIA 在 DSC 高带宽场景可能降到 2 路 | 已核实（[NVIDIA release notes](http://uk.download.nvidia.com/Windows/512.95/512.95-win11-win10-release-notes.pdf) 检索摘要） |
| 合成开销 | DWM 本身吃显存：社区测量「驱动显示的 GPU 会被桌面合成器占 1–3 GiB VRAM」；多显示器下 dwm 内存膨胀有用户报告 | 已核实为社区测量/用户报告，**非权威**（[文档](https://github.com/devnen/qwen3.6-windows-server/blob/v1.3.4/docs/WINDOWS_VRAM_HEADLESS.md)、[MS Q&A](https://learn.microsoft.com/en-ca/answers/questions/4261321/desktop-window-manager-dwm-high-memory-usage)） |
| 拓扑变更的代价 | 每次 `SetDisplayConfig` 全量提交可能打断其它屏的合成/捕获；驱动 departure 会广播 `DBT_DEVNODES_CHANGED`（可杀全屏游戏） | 已核实（见 §2.3） |

**套娃 N 层的性能退化（推断，基于上述事实）**：
- 延迟 ≈ N ×（捕获延迟 + 合成延迟 + 呈现延迟），每层至少 +1 帧；
- GPU 拷贝/合成像素数随层数线性增长，DWM 需同时合成 N 块虚拟屏；
- 分辨率链路每层可能被缩放一次，N 层后画质明显下降；
- 任一层 DWM 卡顿会沿链传导（每层都在等 compositor present），体感是"整条链一起卡"；
- 多个捕获进程接近 DDA 的 4 应用上限时，新实例直接创建失败；
- 到 10 块屏附近进入社区已知的不稳定区间（§2.5）。

### 2.6 多实例串联（把工具窗口拖进另一个虚拟屏）的已知风险

1. **互环/自环被无意触发**：用户把 A 的 viewer 拖进 B 的虚拟屏、B 的 viewer 拖进 A → 拓扑 B；如果两个 viewer 还恰好都在对方源屏上，就是双自环叠加。【推断，机制由 §2.1 保证】
2. **拓扑抖动放大**：每个实例若各自 create/destroy 虚拟屏，显示拓扑变更次数 ×N，DWM/游戏更容易闪断；ghost monitor 概率上升（§2.4）。【推断】
3. **撞 DDA 上限**：每实例一个捕获进程，第 5 个起可能直接失败；失败后若重试/重建窗口，会进一步加剧抖动。【已核实 API 上限 + 推断行为】
4. **系统级卡死概率上升**：显示栈 wedge 的公开案例都发生在"多块虚拟屏/虚拟屏是唯一活动屏"的配置；串联会把系统推向同类配置（尤其用户把物理屏关掉、只留虚拟屏时）。【推断，依据 §2.3 案例】
5. **资源无声耗尽**：自环/互环不崩溃时会持续满载（GPU/风扇/耗电），用户难以归因到本工具。【推断】
6. **嵌套显示栈**（虚拟屏里再开 VM/沙盒/RDP）会叠加 TDR 与拓扑风险。【推断】

### 2.7 可评估的工程护栏（给后续设计/评审用）

1. **自捕获检测（P0）**：viewer 启动与每次移动/缩放时，判断自身窗口矩形是否与"它所显示的那块 display 的桌面区域"相交；命中则**立即黑屏/暂停捕获/强制移回**，并在 UI 明示原因。
2. **环路熔断**：检测连续 N 帧"捕获画面在 viewer 区域内持续变化"或对 viewer 区域做轻量水印相关性检测；疑似自环则降帧、断流。【推断可行，需实测】
3. **`SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`**：尝试把 viewer 窗口从捕获中排除，从根上切断自环——**是否对 DDA 生效需实测**；这是 Windows 上最直接的防套娃 API 候选。【推断/需验证】
4. **强制 extend、禁止 duplicate**：UI 不提供"复制到虚拟屏"，检测到 duplicate 拓扑直接禁用 viewer。
5. **持久化稳定显示器身份**：固定 EDID/container GUID，不随会话 create/destroy；只在用户显式操作时移除（参考 CustomVDD / LuminalVGD 的做法）。
6. **单实例 + 上限**：全局单实例锁；虚拟屏数量上限建议 2–4，接近 10 直接拒绝创建。
7. **健康监控与主动降级**：监听 DDA 的 `DEVICE_REMOVED/HUNG/RESET`、`QueryDisplayConfig` 连续返回 0 paths 等信号，异常即停捕获并提示重启，避免把系统拖进 wedge。
8. **不做自动多开/串联向导**：若要支持，必须带互环检测、数量上限与明确警告。

---

## 3. 结论与建议

- **技术可行性：高，但重活在驱动层。** 「真显示器 + 窗口化显示」在 Windows 上可复现（VDD + Raiton/OBS 已有用户实践）；一体化产品缺位，机会真实存在。风险排序：**驱动签名/安装/卸载干净度 > 显示拓扑与 DWM 稳定性 > 自捕获与性能 > viewer 体验**。
- **「套娃」是产品 P0，不是彩蛋。** 它不是"用户乱拖才出事"的边缘 case：虚拟屏没有实体，用户天然会把 viewer 拖上去；duplicate 模式下即使不拖也会自环；多实例串联会同时踩中 DDA 上限、拓扑抖动与 DWM wedge。
- **最小可行产品（MVP）边界建议**：单实例、单块虚拟屏、只允许 extend、viewer 固定物理屏、把"自己的窗口拖到自己的虚拟屏"做成硬阻止而非提示；不提供多屏串联；提供一键"清理幽灵显示器/恢复布局"。
- **下一步验证清单**：① `WDA_EXCLUDEFROMCAPTURE` 对 DDA 是否生效；② 自环时的 GPU/CPU/DWM 资源曲线（量化"变暗/卡顿"）；③ 反复 create/destroy 虚拟屏 50 次后幽灵屏/编号漂移的复现率；④ 2 屏互环下 `QueryDisplayConfig` 是否会出现零路径（LuminalVGD 同类故障）；⑤ Windows 10/11 各版本（尤其 24H2/25H2/26200）的拓扑行为差异。

---

## 4. 证据清单（按主题）

**产品/先例**
- Raiton：<https://forest.watch.impress.co.jp/docs/news/1663575.html> ｜ <https://forest.watch.impress.co.jp/docs/news/2052989.html> ｜ <https://freesoft-100.com/review/raiton.html>
- DeskPad（macOS）：<https://github.com/Stengo/DeskPad>
- BetterDisplay Virtual Screen：<https://betterdisplay.pro/guide/interface-reference/settings/displays/virtual-screen/>
- ZoneScreen：<https://zoneos.com/zonescreen/>
- MaxiVista：<https://www.maxivista.com/doc/>
- Windows Wireless Display / Connect：<https://learn.microsoft.com/en-ie/answers/questions/4143575/ms-connect-app-not-available-after-installing-wire>
- parsec-vdd：<https://github.com/jsqcool/parsec-vdd> ｜ <https://github.com/nomi-san/parsec-vdd>
- VDD 主仓库：<https://github.com/VirtualDrivers/Virtual-Display-Driver>
- SudoVDA：<https://github.com/SudoMaker/SudoVDA> ｜ virtual-display-rs：<https://github.com/MolotovCherry/virtual-display-rs>
- LumaIddDriver：<https://github.com/LumaLinkDevTeam/LumaIddDriver> ｜ CustomVDD：<https://github.com/Saretheya/CustomVDD>
- Linux vkms：<https://docs.kernel.org/gpu/vkms.html> ｜ Hyprland 虚拟输出：<https://wiki.hypr.land/0.55.0/configuring/advanced-and-cool/using-hyprctl/> ｜ Xpra/Xvfb/Xephyr：<https://github.com/Xpra-org/xpra/issues/1247>
- CGVirtualDisplay：<https://chromium.googlesource.com/chromium/src/+/HEAD/ui/display/mac/test/virtual_display_util_mac.mm>
- 微软 IDD 概述：<https://learn.microsoft.com/zh-cn/windows-hardware/drivers/display/indirect-display-driver-model-overview>

**反馈回路 / 故障**
- OBS Video Feedback Effect（官方 KB）：<https://obsproject.com/kb/video-feedback-effect-troubleshooting>
- OBS 论坛（自捕获/投影循环）：<https://obsproject.com/forum/threads/capture-is-mirroring-itself.89296/> ｜ <https://obsproject.com/forum/threads/projector-preview-not-working.190119/> ｜ <https://obsproject.com/forum/threads/display-capture-runs-even-if-unchecked-causing-massive-frame-drop.39996/>
- Video feedback 机制：<https://en.wikipedia.org/wiki/Video_feedback>
- VDD issue #490（DWM/DXGI/内核不稳定）：<https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/490>
- VDD issue #148（重复显示器）：<https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/148>
- VDD issue #355（驱动在但屏不出来）：<https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/355>
- LuminalVGD 事故记录：<https://github.com/NortheBridge/LuminalVGD/releases/tag/v0.1.0-alpha.6> ｜ <https://github.com/NortheBridge/LuminalVGD/releases/tag/v0.1.0-alpha.4>
- DXGI 捕获上限：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput>

**幽灵显示器 / 拓扑 / 数量限制**
- MS Q&A：<https://learn.microsoft.com/zh-cn/answers/questions/2337128/question-2337128> ｜ <https://learn.microsoft.com/zh-cn/answers/questions/3855243/question-3855243> ｜ <https://learn.microsoft.com/zh-cn/answers/questions/4127586/question-4127586> ｜ <https://learn.microsoft.com/en-sg/answers/questions/3744487/how-to-disconnect-a-non-existing-monitor>
- Plugable phantom display：<https://plugable.com/products/UD-7400PD>
- 显示器数量讨论：<https://github.com/MolotovCherry/virtual-display-rs/discussions/37> ｜ <https://support.plugable.com/t/14-monitor-setup/7869> ｜ <https://pc.watch.impress.co.jp/docs/news/yajiuma/1330073.html>
- 拓扑变更打断合成：<https://github.com/RamazanKara/Rubylight/blob/v2.2.13/rust/PERFORMANCE_WORK.md> ｜ <https://stackoverflow.com/questions/75835428/difference-between-changedisplaysettings-vs-setdisplayconfig-to-change-the-d>
- DWM 显存：<https://github.com/devnen/qwen3.6-windows-server/blob/v1.3.4/docs/WINDOWS_VRAM_HEADLESS.md> ｜ <https://learn.microsoft.com/en-ca/answers/questions/4261321/desktop-window-manager-dwm-high-memory-usage>

## 5. 本次检索的缺口 / 不确定项

1. **Windows 显示器数量硬限**：官方说无上限、社区说 10–16，未见权威文档给出具体数字；本文件按"不确定"处理。
2. **`WDA_EXCLUDEFROMCAPTURE` 是否对 DDA 完全生效**：未找到权威说明，需实测；这直接影响防套娃方案。
3. **Raiton 是否内建自捕获保护**：只看到功能描述，未见其文档提到防套娃；其官网正文未能抓取（超时）。
4. **DeskPad 在"窗口拖到虚拟屏上"时的行为**：README 未提；未检索到相关 issue。
5. **是否存在 Windows 上一体化成品**：以英文/日文/中文关键词多轮检索未见；不排除存在小众商业工具（检索未发现 ≠ 不存在）。
6. **VDD issue #490 的根因**：报告者本人声明不证明 VDD 是唯一根因，本文件按"多虚拟屏配置下的高风险案例"引用，不当作定罪证据。
