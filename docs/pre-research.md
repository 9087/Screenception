# 「窗口即屏幕」虚拟显示器小工具 · 可行性预研

> 预研日期：2026-12-12 ｜ 目标平台：Windows 11（本机 23H2 / 22631）｜ 结论：**可行，难度中等偏低（拼装路线）/ 中等（自研驱动路线），「套娃」是必须当 P0 设计的真实风险**
>
> 证据标注：**【实】**＝本机实测或官方文档；**【案】**＝开源项目/社区事故案例；**【推】**＝推断，需实测确认。

---

## 0. 一句话结论

1. **可行。** Windows 有官方机制（IddCx 间接显示驱动）可以造出一块"真显示器"：出现在显示设置里、能设位置、能把窗口拖进去。之后再写一个普通用户态窗口程序，把这块屏的画面捕获并显示在窗口里。两段式是唯一形态，但每一段都有成熟先例。
   - 但 **"捕获"这一步存在条件性**：DXGI 桌面复制（DDA）对虚拟/间接显示输出有"永久拒绝"的源码级证据，也有社区在强制扩展模式下成功的实践；所以 P0 第一件事必须是实测本机捕获路径（见 §4.1）。
2. **难度不在"显示"，在"集成与稳定性"。** 拼装现成签名虚拟屏驱动 + 自研 viewer：**MVP 约 1～2 周（熟手 5～10 人日）**；一体化到"能发给别人用"约 **1～2 个月**。从零写驱动再加 **3～6 周**，且驱动签名**不是**主要门槛（IddCx 是 UMDF 用户态驱动，微软官方说明不需要 WHQL/微软签名，x64 上普通代码签名即可）。
3. **套娃一定会出现。** 把"显示某块屏的窗口"放回它自己显示的那块屏，必然形成视频反馈自环（OBS 官方称之为 Video Feedback Effect）。轻则无限镜+持续满载，重则显示拓扑抖动，**已有虚拟屏驱动 + 多屏合成导致 DWM/DXGI/内核 bugcheck、以及"拓扑归零→dwm 黑屏→显示 API 永久失效只能断电"的真实事故记录**。所以必须做成硬阻止 + 熔断，而不是事后补丁。

**给一个人用的小工具，最短路径**：装 MttVDD（MIT、已签名、10.8k★）+ Raiton（现成"把扩展屏显示进窗口"的免费软件）→ 今天就能体验到目标形态；缺的只是"一体化 + 防套娃 + 自动清理 + 更好的光标/DPI 体验"。

---

## 1. 需求拆解：为什么必须是「驱动 + 窗口」两段式

### 1.1 三个需求，对应三层系统能力

| 用户需求 | 系统层要求 | 唯一可行实现 |
|---|---|---|
| 新加一块屏幕，显示设置里能看到、能设位置 | 图形栈里多一条 display path / output，由显示驱动向系统报告 monitor | **IddCx 间接显示驱动（UMDF 用户态驱动）** |
| 窗口里显示这块屏的画面 | 捕获该 output 的合成画面，渲染进普通窗口 | **DXGI Desktop Duplication / Windows Graphics Capture**（或由驱动直接共享帧） |
| 从其它屏把窗口拖进它里面 | 原生扩展桌面行为 | 驱动造出的真显示器**自动支持**，无需额外代码 |

### 1.2 两个关键事实

- **普通窗口无法注册成显示器。** DWM 只把 display path 当输出，窗口只是合成结果；系统级"多显示器"由 WDDM/显示驱动提供。纯用户态、图形 Hook、RDP 方案要么不满足"显示设置里是显示器"，要么不稳定/已淘汰。**【实】**
- **IDD 驱动自己也不能画窗口。** 微软文档要求间接显示驱动不得调用 GDI/窗口化 API（它跑在 Session 0 的 WUDFHost 里）。所以"窗口"只能由另一个用户态 viewer 程序提供。**【实】**

> 推论：**目标形态 = 一块真虚拟显示器（驱动） + 一个把它画进窗口的 viewer（应用）**。这不是取巧，而是 Windows 显示模型的必然分工。

### 1.3 一个容易误解的点

"拖进虚拟屏"的窗口和 viewer 窗口是**两回事**：
- 被拖进去的窗口，是操作系统真的把它移到了"虚拟显示器"的桌面区域，位置由**显示设置里的拓扑**决定；
- viewer 窗口在物理屏上，只是"这块虚拟屏的取景器"，它放哪儿都不影响系统拓扑（除非我们主动把两者联动，见 §4.6）。

这正好满足需求：拖拽、定位、窗口管理全部是原生行为；viewer 只负责"让你看见"。

---

## 2. 技术路线对比

| 路线 | 做法 | 需求满足度 | 工作量 | 主要风险 | 结论 |
|---|---|---|---|---|---|
| **A. 纯镜像窗口** | DDA/WGC 抓物理屏 → 窗口显示 | 1/3（只是镜像，不是新显示器，不能拖入、显示设置里没有） | 1～2 天 | 无 | 不满足需求，放弃 |
| **B. 现成签名 VDD + 自研 viewer** ⭐ | 用 MttVDD/SudoVDA 等造屏，自己写捕获+窗口+防套娃+生命周期 | **100%** | MVP 5～14 人日（若捕获必须改走"驱动直供帧"：再 +15～30 人日）；产品化 30～60 人日 | **捕获路径条件性**、驱动安装体验、DWM/拓扑稳定性、细节（光标/DPI/HDR） | **推荐先走这条** |
| **C. 自研 IddCx 驱动 + viewer 一体化** | fork MttVDD/RustDeskIddDriver，加自己的命名/EDID/IOCTL/直供帧 | **100% + 深度集成** | 再 +15～30 人日 | 驱动兼容性、Windows 更新、维护成本 | 第二阶段可选 |
| **D. 图形 Hook / RDP / usbmmidd** | Hook D3D、RDP 虚拟会话、旧式 USB 假显示器 | 不满足/不稳定/已淘汰 | — | 反作弊、蓝屏、合规 | 不推荐 |

**关于签名（路线 B/C 的最大顾虑，实际上比想象小）：**
- IddCx 驱动是 **UMDF 用户态驱动**，不是内核驱动。微软官方博客明确：*"UMDF drivers do not require Code Integrity Signing since they aren't kernel-mode code"*，驱动包做普通 Authenticode 签名即可（否则会有"未签名驱动"提示）。**【实】**[^umdf-sign]
- 现成先例：MttVDD 全量采用 **SignPath Foundation 的代码签名证书（GlobalSign 签发，不是微软签名）**，x64 包直接分发安装，累计下载数万次。**【实】**[^vdd]
- 例外/风险：**Windows on ARM64 目前只认微软签名的驱动包**（x64 不受影响）；2026-04 起微软收紧"内核驱动信任"（废除旧交叉签名），**该策略明确只针对内核态驱动**，UMDF 目前不受影响，但长期需持续关注。**【实】**[^driver-policy]
- **attestation signing 仍可用，但官方定位是"仅测试用途"**（需 EV 证书，不能发布到 Windows Update、不支持 Windows Server）；只有要进 Windows Update / Server 分发才需要 WHQL/WHCP。**【实】**
- 结论：**开发/自用**用自有代码签名证书即可（不需要改 Secure Boot/HVCI）；**对外分发**建议申请一个 OV/EV 代码签名证书（约 $200～500/年，开源项目可申请 SignPath 免费签名），**不需要 WHQL/attestation**（x64）。

---

## 3. 推荐架构与数据流

### 3.1 组件

```
┌──────────────── 物理显示器 (DISPLAY1) ────────────────┐
│                                                       │
│   ┌───────────────────────────────────────────┐       │
│   │ Viewer 窗口（.NET 9 + WinForms/WPF）       │       │
│   │  ┌─────────────────────────────────────┐  │       │
│   │  │   虚拟显示器 DISPLAY2 的画面          │  │       │
│   │  │   （等比缩放 / 光标补画 / 可选全屏）  │  │       │
│   │  └─────────────────────────────────────┘  │       │
│   └───────────────────────────────────────────┘       │
│            ▲  present（D3D11 flip / DComp）            │
└────────────┼──────────────────────────────────────────┘
             │
      ┌──────┴───────┐   DDA / WGC 捕获 DISPLAY2 输出
      │  Viewer 进程  │──────────────────────────────┐
      └──────────────┘                              │
                                                    ▼
                                        ┌───────────────────────┐
                                        │ DWM 合成 DISPLAY2      │
                                        │ （桌面2：被拖入的窗口） │
                                        └──────────┬────────────┘
                                                   │ 交给 IddCx swapchain
                                        ┌──────────▼────────────┐
                                        │ 虚拟显示器（IddCx 驱动）│
                                        │ 显示设置可定位/可拖入   │
                                        └───────────────────────┘
```

| 层 | 选型（推荐） | 说明 |
|---|---|---|
| 虚拟显示器 | **MttVDD / Virtual-Display-Driver**（MIT，10,858★，2026-12 仍活跃；最新版 IddCx 1.11，HDR10/12bit、硬件光标、自定义 EDID、动态分辨率） | 已签名、可直接用；也可选 SudoVDA（IOCTL 控制更规范）或 Parsec VDD（≤16 屏、无 HDR）。注意：23H2/24H2 系统对应 **IddCx 1.10**，1.11 需 Win11 26H1；最新版源码编译需 VS2026 + WDK 28000，用官方预编译签名包则不需要 |
| 驱动控制 | MttVDD 的命名管道 / XML 配置（配套 Virtual Driver Control 开源） | 插拔虚拟屏、改分辨率、选 GPU |
| 捕获 | **DXGI Desktop Duplication（主）**，Windows Graphics Capture（备） | 低延迟、成熟；DDA 每 output 每进程一个 duplication、同会话默认最多 4 进程，需注意 |
| 呈现 | Win32/WinForms 窗口 + D3D11 flip-model swapchain（或 DirectComposition） | 无边框可缩放、可选全屏、置顶 |
| 显示配置 | QueryDisplayConfig / SetDisplayConfig | 判断拓扑、检测复制模式、保存/恢复布局 |
| 守护 | 进程 keep-alive + 退出清理 + 崩溃看门狗 | 防幽灵屏、防拓扑残留 |

### 3.2 一次"拖窗口进去"的完整数据流

1. 用户在显示设置把虚拟屏 DISPLAY2 摆到物理屏右侧；
2. 用户把记事本从 DISPLAY1 往右拖 → 跨过边界进入 DISPLAY2 的桌面区域（原生行为，窗口在物理上不可见）；
3. DWM 把 DISPLAY2 的桌面（含记事本）合成，通过 IddCx swapchain 交给虚拟显示驱动；
4. 我们的 viewer 用 DDA 从 DISPLAY2 的 output 取帧；
5. viewer 把帧画进物理屏上的窗口；
6. 鼠标在 DISPLAY2 区域移动时，系统光标实际在 DISPLAY2 上（viewer 需补画光标，见 §4.2）；
7. 用户在 viewer 窗口里看到记本事——**交互是原生的**（点击、键盘焦点都直接作用于真实位置），viewer 只做"显示"。

### 3.3 为什么 MVP 先不自己写驱动（以及什么情况下必须写）

- 现成驱动已经覆盖 90% 需求（多屏、分辨率、刷新率、HDR、EDID、硬件光标、动态插拔）；
- 自研驱动的收益：自定义显示器名字/EDID、窗口尺寸=分辨率联动、**驱动直供帧**（绕过捕获 API，传输可做到亚毫秒、无 DDA 进程上限、HDR 可直通）、更干净的生命周期控制；
- **但捕获路径是本项目最大的技术不确定性**：DDA 对"虚拟/间接显示输出"存在永久拒绝的源码级证据，也有在强制"扩展"模式下成功的社区实践；WGC 更稳，但未找到"抓 IddCx 屏"的直接实证。所以：
  - **P0/P1 第一优先级：实测 DDA 能否抓本机虚拟屏**（强制 EXTEND、Per-Monitor-V2、非空闲电源门控）；不行再试 WGC；
  - 如果两者都不行，就必须走"驱动直供帧"（fork 驱动，见 §4.1 Path B），这会把难度从 5/10 提到 7/10、工期 +3～6 周；
  - 因此 MVP 工期要在 P0 实测后重新估算，不要提前承诺。

---

## 4. 关键技术点与坑（决定成败的细节）

### 4.1 捕获路径（本项目最大的技术风险点）

| 方案 | 现状与证据 | 坑 |
|---|---|---|
| **DXGI Desktop Duplication（DDA）** | **条件可用**。FreeRDP 源码注释明确：虚拟/间接显示适配器的输出会被 DDA **永久拒绝**（不会自愈）；但社区实践在**强制 EXTEND 拓扑**、Per-Monitor-V2、非空闲状态下能抓到 IddCx 屏（Raiton 也证明生产可用） | 新 IddCx 屏默认落入 **CLONE** 模式 → 驱动不收到 ASSIGN_SWAPCHAIN → **0 帧**，必须强制扩展；空闲虚拟屏会被电源门控 → duplication 失效；D3D 设备必须建在 output 所属 adapter，否则 `E_INVALIDARG`；每 output 每进程 1 个 duplication；同会话默认最多 4 进程；模式切换易 `ACCESS_LOST` |
| **Windows Graphics Capture（WGC）** | **交互式应用最稳的兜底**：Win10 1903+ 可用，光标默认包含（2004+ 可关），API 友好 | **服务/Session 0 不可用**；24H2 上有 `CreateForMonitor` 失败报告；未找到"WGC 抓 IddCx 屏"的直接实证，需实测 |
| **Magnification API** | 理论上可显示任意屏幕区域 | 限制多、不适合产品级呈现、对 IDD 未验证 |
| **驱动直供帧（Path B）** | **已验证成立**：IddCx 的 `pSurface` 就是 `IDXGIResource`，可经共享 NT 纹理 + keyed mutex（或 D3D12 fence ring）交给独立进程；RemoteIdd 实测路径 p99 **0.71ms@1080p60 / 0.82ms@4K60**；Rubylight / LuminalVGD 有开源实现 | 需要自研/签名驱动、跨会话 DACL、恢复逻辑；HDR/FP16 需用 `...Buffer2`；D3D11 共享纹理**跨 adapter 打开会失败**（需回读或 D3D12 跨适配器堆）；实现复杂度高 |

**推荐策略（按顺序探测）：DDA → WGC → 驱动直供帧（Path B）。**
- Raiton / OBS / Sunshine 等生产工具已证明"虚拟屏可被捕获"，但**具体到本机驱动/拓扑/系统版本必须实测**；
- P0 专门留一步：对虚拟屏开 DDA 探测（可写 20 行探针或直接看 OBS 能否出画面），记录是否 CLONE、是否 0 帧、空闲 2 分钟后是否掉帧；
- 只有 A 路彻底不通，才把 Path B 从"优化项"升级为"必需项"。**【实+案+推】**

### 4.2 光标（体验分水岭）

- 虚拟屏驱动若声明**硬件光标**（MttVDD 支持），光标不会进帧 → viewer 必须用 DDA 的 `GetFramePointerShape` + `PointerPosition` 自己画；
- 若驱动用**软件光标**，光标在帧里，viewer 什么都不用做；
- 最省事：让 VDD 用软件光标（若可配）；否则 viewer 补画光标，并处理光标形状/DPI 缩放。
- **不做这一步，用户会觉得"鼠标不见了/错位"，直接判死刑。**

### 4.3 分辨率与窗口尺寸

- MVP：虚拟屏固定 1920×1080@60，viewer 等比缩放 + 黑边（letterbox）；
- P1：窗口缩放结束后，通过 VDD 控制接口把虚拟屏分辨率改成窗口客户区尺寸（体验最好，但**改拓扑会引发短暂闪屏/DWM 抖动**，要防抖/合并请求）；**【推】**
- 也可提供预设分辨率菜单（1080p/1440p/4K）。

### 4.4 DPI / HDR / 刷新率 / 多 GPU

- viewer 必须 **Per-Monitor DPI Aware V2**；本机主屏就是 120% 缩放（1080×1920 竖屏），不处理会糊/错位。**【实】**
- HDR：虚拟屏开 HDR 后 DDA 出 FP16；MVP 先强制 SDR，HDR→SDR 色调映射放 P2；
- 刷新率：虚拟屏可跑 120/144Hz，但 viewer 呈现受物理屏 vsync 限制；对齐即可，不必强求；
- 多 GPU：D3D 设备要建在 output 所属 adapter 上（IddCx 1.4+ 支持指定 render adapter，MttVDD 可选 GPU）。本机单 NVIDIA，风险低。**【实】**

### 4.5 延迟与性能（给用户的心理预期）

| 环节 | 典型开销 |
|---|---|
| DWM 合成虚拟屏 | ~1 帧 |
| IddCx swapchain 交付 | ~1 帧 |
| 捕获（DDA/WGC） | ~1 帧 |
| viewer 呈现（vsync） | ~1 帧 |
| **合计（实测口径约 17～50ms）** | **60Hz 下约 33～66ms；优化后 17～30ms** |
| **驱动直供帧**（Path B） | 传输 p99 < 1ms，端到端主要只剩合成+呈现 |

- 对桌面/办公/网页/视频：完全够用；
- 对拖拽窗口、鼠标跟手：有可感知但可接受的延迟；
- 对游戏/竞技：不够（可上 120Hz 虚拟屏 + 无 vsync + 驱动直供帧优化，目标 15～25ms）。
- 性能预算：1080p60 BGRA ≈ 0.5GB/s、4K60 ≈ 2GB/s 拷贝，GTX 1070 上单路毫无压力；**真正的成本是 DWM 多合成一块屏 + 多个虚拟屏的显存占用**（社区测量 DWM 可吃 1～3GiB 显存，多屏更明显）。**【案】**

### 4.6 显示器身份与布局记忆

- Windows 按 monitor 的 EDID/容器 ID 记忆"这块屏放在哪、什么分辨率"；如果每次启动都生成新的随机身份，会出现**编号漂移、布局重置、幽灵屏堆积**；
- 对策：用固定 EDID/序列号（MttVDD 支持自定义 EDID）、显示器命名固定、尽量"复用同一块虚拟屏"而不是反复创建销毁。**【实+推】**

### 4.7 生命周期与清理（最容易被忽视）

- 启动：创建/启用虚拟屏 → 设置模式/位置 → 开始捕获 → 开窗；
- 退出/崩溃：**必须拔掉虚拟屏并恢复原拓扑**，否则显示设置里留一块"看不见的屏"，用户的窗口会丢进去；
- 驱动侧 keep-alive：Parsec VDD 的模式是"不 ping 就自动拔屏"，可借鉴；
- **拔屏前确认还有其他活动显示器**：如果虚拟屏是唯一活动显示，拔掉会让拓扑归零（事故见 §5.3）。**【案】**

---

## 5. 「套娃」风险分析（重点）

### 5.1 机理

> 捕获源（DISPLAY2）里包含了 viewer 窗口本身（因为 viewer 窗口被拖到了 DISPLAY2 上）→ 窗口显示"包含自己的画面" → 下一帧又包含上一帧 → 无限隧道。OBS 官方 KB 把它命名为 **Video Feedback Effect**，并给出"把捕获端移到别的显示器"的解法。**【实】**[^obs-kb]

**关键结论：不会算力爆炸。** 每帧只是一次捕获+呈现，成本恒定；它表现为"无限镜/闪烁/持续满载"，而不是递归死循环。真正的危险在**显示栈/DWM 层**（见 §5.3）。

### 5.2 四种会把套娃"接上"的拓扑（产品必须逐一挡住）

| # | 触发方式 | 说明 | 危险度 |
|---|---|---|---|
| **A. 自嵌套** | 用户把 viewer 窗口拖到它自己显示的那块虚拟屏上 | 最常见；用户出于好奇"看看这块屏"就会触发；OBS 同类问题天天被问 | 中（视觉+满载，可熔断） |
| **B. 复制模式** | 虚拟屏被设为"复制"物理屏（duplicate） | **即使不拖窗口也会自环**：虚拟屏内容=物理屏内容=包含 viewer；且 duplicate 拓扑在 IDD 上本身就不稳 | **高**（不可避免、且拓扑易抖动） |
| **C. 多实例串联** | A 显示 B、B 显示 C……或两个实例互相显示 | 每层多 1～2 帧延迟、线性叠加负载；**撞 DDA 4 进程上限**；拓扑变更次数×N | 中高 |
| **D. 幽灵屏堆积** | 反复创建/销毁虚拟屏、安装/卸载驱动 | 不是图像套娃，是"套娃式"残留：显示设置里重复"通用即插即用监视器"、删不掉、编号漂移；本机已存在 3 条历史显示器残留记录 | 中（可清理，但很脏） |

### 5.3 真实事故（不是理论）

| 案例 | 现象 | 教训 |
|---|---|---|
| **VDD issue #490**（Win11 26200 + 4 块虚拟屏） | Kernel-Power 41 静默重启 + 0xA/0xD1 bugcheck；崩溃前 ETW 集中在 `Dwm-Core`/`DxgKrnl`/`IndirectDisplays-ClassExtension`/`DXGI`/`D3D11`（7 秒 39,071 条事件） | 多块虚拟屏 + 持续合成本身就有系统级风险；报告者自述不证明唯一根因，但共同因素明确 |
| **LuminalVGD** 记录 | 虚拟屏 departure 导致**活动显示数归零 → dwm 黑屏 → QueryDisplayConfig 永久失效 → 只能断电** | **拔屏前必须保证还有其他活动显示**；拓扑归零是整机级故障 |
| **VDD issue #148** | 重复虚拟屏删不掉、不 ping 就 unplug → 拓扑 churn | 生命周期/清理必须设计好 |
| **OBS KB / 论坛** | 自环=无限镜、持续高负载 | 套娃是"一定会被用户触发"的路径，不是边缘 case |

### 5.4 防护设计（P0 必须，全部可做）

1. **自捕获检测（硬阻止）**：捕获前/捕获中对比"viewer 窗口所在 monitor"与"被捕获 output 的 monitor"（`MonitorFromWindow` + output 的 device/target 信息）；一旦相同 → 立即暂停捕获、窗口提示、禁止继续。**【推，需实测】**
2. **复制模式检测与强制 extend**：用 `QueryDisplayConfig` 读路径的 clone 信息；检测到 duplicate 就警告并提供"一键改回扩展"。MVP 只允许 extend。**【推，需实测】**
3. **单实例 + 监视器占用登记**：命名互斥量/命名管道登记"这块虚拟屏归谁显示"，杜绝两个 viewer 抢同一个 output（DDA 第二个会直接失败）。
4. **嵌套深度上限**：MVP 深度=1（即禁止自环）；即使做"实验模式"，也限制 1 层 + 5 秒自动停止 + 默认关闭。
5. **`WDA_EXCLUDEFROMCAPTURE` 兜底**：尝试把 viewer 窗口从捕获中排除，从根上切断自环；**对 DDA 是否生效未证实，需实测**。**【推/待验】**
6. **keep-alive 看门狗**：viewer 心跳消失 → 驱动/守护进程自动拔屏（借鉴 Parsec VDD）。
7. **退出/崩溃清理 + 恢复原拓扑**：保存进入前的 display config，退出时恢复；异常退出后下次启动自检并清理。
8. **健康监控**：DDA `ACCESS_LOST` 计数、`QueryDisplayConfig` 返回路径数、帧间隔；异常即降级/停止，避免把系统拖进 wedge。
9. **绝不拔掉最后一块活动显示器**（防 §5.3 LuminalVGD 式故障）。

### 5.5 能不能把套娃做成彩蛋？

技术上可以（无限镜确实好看），但**不建议默认**：持续满载、发热、闪烁，且会掩盖真实 bug；在漏掉 §5.4 的情况下还可能触发 DWM/驱动级问题。若要，做成隐藏开关 + 深度 1 + 5 秒自动停止。

---

## 6. 本机环境评估（实测）

| 项目 | 实测结果 | 对项目的影响 |
|---|---|---|
| 系统 | Windows 11 23H2，Build 22631.6199，x64，Professional | 支持 IddCx 1.10（含 HDR10、硬件光标）**【实】**；但 23H2 已停止支持（Win10 也已于 2025-10-14 EOL），产品建议面向 Win11 23H2+ 并持续跟进 24H2/25H2/26H1 回归 |
| CPU / 内存 | i9-13900KF / 79.8GB | 完全够用 |
| GPU | NVIDIA GTX 1070，驱动 32.0.15.6094 | 单路 4K60 采集/呈现无压力；支持 D3D11/12 |
| 显示器 | 1 块活动屏：DELL U2414H（竖屏 1080×1920，120% 缩放） | viewer 需处理竖屏 + DPI；单屏也能做 P0 |
| 历史显示器残留 | 2×AW2521HFL + 1×DEFAULT_MONITOR（均 Unknown 状态） | **本机已存在幽灵屏现象**，正好作为清理逻辑的测试样本 |
| 虚拟屏驱动 | **已装 ToDesk 5.3.4 的 `Todesk Virtual Display Adapter`（`tdIdd`，IddCx 1.2，UMDF 2.25，微软 WHCP 签名，2023-04）** | 说明本机可装/可跑 IddCx 驱动；但控制接口私有，不适合复用；可作为"驱动能跑"的旁证 |
| 开发工具 | VS 2022 Enterprise ✅；Windows SDK 22621/26100 ✅；**.NET 9 SDK ✅**；Node 24 / Python 3.10 / Git ✅；**WDK 未安装**（无 IddCx.h / km / wdf） | MVP 用 C# 可立即开工；fork 驱动需装 WDK（免费，几 GB）：IddCx **1.10** 目标用 VS2022 + WDK 26100 即可，最新 **1.11** 需 VS2026 + WDK 28000.3231 |
| 权限 | 当前 shell **非管理员**；UAC 可用（用户在场） | 安装驱动/首次配置需用户点一次 UAC；日常运行不需要管理员 |
| 虚拟化/安全 | HypervisorPresent=True；Secure Boot/HVCI 状态需管理员才能查询 | 走 UMDF 普通签名路线，不依赖测试签名，不受 Secure Boot 影响 |

**结论**：本机完全够做 P0/P1。**不需要 WDK、不需要测试签名、不需要关 Secure Boot**。

---

## 7. 分阶段验证与实施计划

### P0 · 半天，零代码，验证"真的可行"（强烈建议先做）

1. 安装 **MttVDD**（Virtual Driver Control 2.0.1，官方签名，管理员一次）→ 设 1 块 1920×1080@60 虚拟屏；
2. 打开 **显示设置**：确认新屏出现、能拖动位置、能设分辨率 → 把任意窗口拖进去（它会"消失"到虚拟屏，物理屏看不到）；
3. 用 **Raiton**（免费，专做"把扩展屏显示进窗口"）或 OBS 显示捕获+预览，把虚拟屏显示到窗口 → 验证目标形态；
4. 把 Raiton/OBS 窗口**拖到虚拟屏上** → 观察无限镜、GPU/CPU 占用、是否闪烁/卡死（这就是套娃一手数据）；
5. 把虚拟屏设为"复制主屏" → 观察是否自环、系统是否抖动；再改回"扩展"；
6. 反复开关虚拟屏 20 次 → 看显示设置/设备管理器里是否出现重复屏、删不掉；
7. 记录：光标在窗口里是否可见、拖窗口延迟体感、4K60 时 GPU 占用、DWM 内存；
8. **专项验证捕获路径**：确认虚拟屏拓扑是"扩展"而非"复制"（CLONE 会导致 0 帧）；用 OBS/Raiton 尝试捕获虚拟屏；观察空闲 2 分钟后是否因电源门控掉帧；记录 DDA 探测结果（决定 P1 用 DDA 还是 WGC，甚至是否需要驱动直供帧）。

> 这 8 步做完，"可行/难度/套娃"三个问题都会有本机第一手答案，再决定要不要投入 P1。
> 本机已有 ToDesk VDD，可先看 ToDesk 是否提供"虚拟屏"开关（其虚拟屏面向远程场景，本地是否可开不确定）；没有就装 MttVDD。

### P1 · MVP，5～14 人日，单实例+单虚拟屏

**功能清单（验收标准）**
- [ ] 首次运行引导安装 VDD（UAC 一次）；之后免管理员；
- [ ] 自动创建/启用虚拟屏（1080p@60，扩展模式，位置"主屏右侧"）；
- [ ] viewer 窗口：无边框可缩放、等比缩放、可选全屏/置顶、记住位置尺寸；
- [ ] 捕获（按 P0 结论选 DDA/WGC + 自动回退）+ 光标补画 + DPI 感知；掉帧/ACCESS_LOST 自动恢复；
- [ ] **防套娃**：自嵌套硬阻止 + 复制模式检测 + 单实例 + 监视器占用登记；
- [ ] 退出/崩溃清理：拔屏、恢复拓扑、不留幽灵屏；keep-alive 看门狗；
- [ ] 托盘菜单：显示/隐藏、暂停、分辨率、清理虚拟屏、退出；
- [ ] 日志与"一键诊断"（导出显示拓扑、DDA 状态、GPU 信息）。

**技术栈**：C# / .NET 9 + WinForms（或 WPF）+ Vortice.Windows（DXGI/D3D11）+ P/Invoke（显示配置、光标）+ MttVDD 控制通道。**不用写驱动。**

### P2 · 产品化，2～6 周
- 安装器（驱动随包分发，MIT 署名；或引导用户装官方包）、自动更新、代码签名；
- 多虚拟屏 + 多 viewer（受 DDA 4 进程/单 duplication 约束，需共享捕获）；
- 窗口尺寸=分辨率联动（防抖）、HDR/SDR、刷新率选择、多 GPU 选择；
- 更完善的防套娃/健康监控/自动恢复；中英文 UI。

### P3 · 自研驱动（可选），3～6 周
- fork MttVDD（需要 IddCx 1.10 → VS2022 + WDK 26100；或 1.11 → VS2026 + WDK 28000.3231）改 INF/HardwareID/EDID/显示器名；
- 加 IOCTL：插拔、改模式；**把合成帧直接交给 viewer**（Path B：`pSurface` 是 `IDXGIResource`，用 `SHARED_NTHANDLE|SHARED_KEYEDMUTEX` + `CreateSharedHandle`；HDR 用 `...Buffer2`；跨进程要处理跨会话 DACL；跨 adapter 需回读或 D3D12 跨适配器堆）；
- 额外工程：睡眠/唤醒后重建 swapchain、GPU 驱动更新后黑屏恢复、看门狗、拔屏顺序（绝不只剩虚拟屏）；
- 需要 WDK（免费）、代码签名证书（开发期可自签/提示安装，分发再买 OV/EV 或申请 SignPath 免费签名）。

**工作量速查**

| 工作包 | 人日（熟手） |
|---|---|
| P0 手工验证 | 0.5 |
| P1 viewer 原型（DDA+窗口+光标） | 3～5 |
| P1 VDD 控制（插拔/模式/布局） | 2～4 |
| P1 防套娃 + 单实例 + 健康监控 | 2～3 |
| P1 生命周期/清理/恢复 | 2～3 |
| P2 安装器/签名/多屏/HDR/测试 | 20～40 |
| P3 驱动 fork + 直供帧 | 15～30 |

---

## 8. 风险登记表

| 风险 | 影响 | 概率 | 缓解 |
|---|---|---|---|
| 多虚拟屏 + DWM/驱动不稳定（bugcheck、黑屏、拓扑失效） | 高（整机级） | 低～中 | 默认单屏；不拔最后一块活动显示；健康监控；恢复拓扑；跟随驱动项目修复 |
| **捕获路径不通**（DDA 永久拒绝 / WGC 抓不到 IddCx 屏） | 高（MVP 方案要改，+3～6 周） | 中 | P0 先实测；WGC 兜底；预留驱动直供帧方案（LumaIddDriver / Rubylight / LuminalVGD 参考） |
| 新虚拟屏默认 CLONE 模式 → 0 帧；空闲虚拟屏被电源门控 → duplication 失效 | 中 | 高（默认行为） | 强制 EXTEND；保持活动/临时帧请求；失效后重建 duplication |
| 24H2/25H2 的 DDA/WGC 回归（CreateForMonitor 失败等） | 中 | 中 | 版本门控 + 多路径回退 + 灰度验证 |
| 幽灵屏/卸载残留 | 中（脏、难清） | 中 | 固定显示器身份；退出清理；提供"一键清理/恢复布局" |
| 驱动安装体验（UAC、杀软、SmartScreen） | 中（劝退用户） | 中 | 官方签名驱动；安装器做好说明；可选"手动安装"引导 |
| 签名政策变化（2026-04 内核驱动信任政策、ARM64 更严） | 中 | 低（x64 UMDF 目前不受影响） | 只做 x64；优先复用已签名驱动；持续关注政策 |
| Windows 更新/驱动版本兼容 | 中 | 中 | 锁定验证过的 VDD 版本；自动检测驱动状态；本机系统 23H2 已 EOL 需注意 |
| 光标/DPI/HDR 细节体验差 | 中（差评） | 中 | 专项测试矩阵；先 SDR、软件光标 |
| 多 GPU/混合显卡下捕获/呈现异常 | 中 | 低（本机单 N 卡） | 指定 render adapter；测试 AMD/Intel |
| 延迟不达预期（尤其游戏） | 中 | 中 | 明确场景定位（办公/演示）；P3 直供帧优化 |
| 许可/商标（VDD MIT、Raiton 闭源不可复用） | 低 | 低 | 只用 MIT 组件并署名；不复制闭源软件 |
| 竞品/先例（Raiton、DeskPad、Parsec/ToDesk 自带虚拟屏） | 低（但说明需求真实） | — | 差异化：一体化 + 防套娃 + 自动清理 + 更好体验 |

---

## 9. 结论与建议

**可行性评分：8.5/10。** 技术上没有不可逾越的障碍：驱动侧有官方机制 + 成熟开源实现，窗口侧是普通用户态编程，两个半成品都有生产级先例（Raiton、DeskPad、RustDesk/Parsec/TeamViewer）。扣分点只有一个但很实在：**"捕获"环节对 IddCx 输出存在条件性**，必须 P0 实测；万一 DDA/WGC 都不行，就要走驱动直供帧（技术成立，但工期 +3～6 周、难度 7/10）。

**难度评分：**
- 拼装路线（现成 VDD + 自研 viewer）：**5/10**，MVP 1～2 周；
- 若 P0 实测发现 DDA/WGC 都抓不到虚拟屏 → 必须改走驱动直供帧，拼装路线实际难度 **7/10**，MVP 按 +3～6 周重估；
- 一体化产品（安装器/多屏/HDR/测试）：**6/10**，1～2 个月；
- 自研驱动 + 直供帧：**7/10**，再 3～6 周；
- 签名：**不是难点**（UMDF 无需微软 WHQL；x64 普通代码签名即可）。

**套娃：真实存在，且是产品 P0。** 自环不会算力爆炸，但会持续满载 + 无限镜；真正的雷在显示拓扑/DWM 层（已有 bugcheck、黑屏、显示 API 永久失效的事故记录）。必须硬阻止自嵌套、强制 extend、单实例、看门狗清理、绝不拔掉最后一块活动显示器。

**建议路线：**
1. **先做 P0（半天）**：装 MttVDD + Raiton 亲手体验 + 触发套娃，拿到本机数据；
2. **再做 P1（1～2 周）**：自研 viewer + 防套娃 + 自动清理，做出"开箱即用的小工具"；
3. **视需要 P2/P3**：产品化 / fork 驱动做直供帧；
4. **不要一上来写驱动**——收益低、周期长、把难度从 5 拉到 7。

**这个空档是真实存在的**：Windows 上没有"虚拟屏 + 窗口 viewer + 防自捕获 + 一键清理"一体化成品；Raiton 只有 viewer，VDD 只有驱动，两者拼起来能用但没有防套娃和生命周期管理。做一个小而美的工具，定位清晰（办公/演示/开发调试/单机多屏），是有价值的。

---

## 附录 A · 关键参考资料

**微软官方**
- IddCx 间接显示驱动概述：<https://learn.microsoft.com/en-us/windows-hardware/drivers/display/indirect-display-driver-model-overview>
- IddCx 版本表（23H2/24H2=1.10；1.11=Win11 26H1 最新）：<https://learn.microsoft.com/en-us/windows-hardware/drivers/display/iddcx-versions>
- UMDF 驱动是否需要签名（微软博客）：<https://learn.microsoft.com/en-us/archive/blogs/peterwie/do-umdf-drivers-require-signing>
- Windows Driver Policy（2026-04 内核驱动信任收紧，仅内核态）：<https://support.microsoft.com/en-us/windows/hardware/drivers/the-windows-driver-policy>
- DXGI Desktop Duplication：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput>
- DXGI 共享资源 CreateSharedHandle（Path B 关键 API）：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgiresource1-createsharedhandle>
- IddCx DDI 元数据（pSurface=IDXGIResource；HDR 用 Buffer2）：<https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_metadata>
- WGC 官方介绍（1903+、光标默认包含、2004+ 可关）：<https://blogs.windows.com/windowsdeveloper/2019/09/16/new-ways-to-do-screen-capture/>
- 24H2 CreateForMonitor 失败报告：<https://learn.microsoft.com/en-us/answers/questions/5772548/igraphicscaptureiteminterop-createformonitor-fails>
- 驱动签名选项（attestation 官方定位仅测试用途）：<https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings>
- WDK 下载（1.10 用 VS2022+26100；1.11 用 VS2026+28000.3231）：<https://learn.microsoft.com/en-us/windows-hardware/drivers/download-the-wdk>
- Windows Graphics Capture：<https://learn.microsoft.com/en-us/windows/uwp/audio-video-camera/screen-capture>
- `SetWindowDisplayAffinity` / `WDA_EXCLUDEFROMCAPTURE`：<https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity>

**开源驱动 / 工具**
- MttVDD（Virtual-Display-Driver，MIT，10,858★，2026-12 活跃）：<https://github.com/VirtualDrivers/Virtual-Display-Driver>
  - 注：微软官方 IddCx 样例为 MS-PL 许可（不是 MIT）；VDD 才采用 MIT。
- MttVDD 最新版（26.12.3，IddCx 1.11）：<https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/latest>
- RustDeskIddDriver（MS-PL，官方样例衍生）：<https://github.com/rustdesk-org/RustDeskIddDriver>
- Parsec VDD（用户态 API 参考）：<https://github.com/nomi-san/parsec-vdd>
- SudoVDA / Apollo（IOCTL 控制方式参考）：<https://github.com/SudoMaker/SudoVDA>
- virtual-display-rs（Rust 实现）：<https://github.com/MolotovCherry/virtual-display-rs>
- usbmmidd_v2（旧式，已淘汰）：<https://www.amyuni.com/downloads/usbmmidd_v2.zip>
- QuickDesk 虚拟屏技术方案（中文，方案对比完整）：<https://github.com/barry-ran/quickdesk/blob/main/docs/dev/%E8%99%9A%E6%8B%9F%E5%B1%8F%E6%8A%80%E6%9C%AF%E6%96%B9%E6%A1%88.md>

**先例 / 产品**
- Raiton（Windows，把扩展屏/虚拟屏显示进窗口，免费带广告）：<https://forest.watch.impress.co.jp/docs/news/1663575.html> ｜ v1.0.2：<https://forest.watch.impress.co.jp/docs/news/2094081.html>
- DeskPad（macOS，虚拟屏在窗口内镜像，MIT，7,977★）：<https://github.com/Stengo/DeskPad>
- LuminalVGD（虚拟屏/DWM 事故一手记录）：<https://github.com/NortheBridge/LuminalVGD>
- Saretheya/CustomVDD（专门解决 topology churn / DWM freeze）：<https://github.com/Saretheya/CustomVDD>
- LumaIddDriver（驱动把帧暴露给应用，Path B 参考）：<https://github.com/LumaLinkDevTeam/LumaIddDriver>
- Rubylight（UMDF IddCx 驱动 + SignPath 签名实践，Path B 实现参考）：<https://github.com/RamazanKara/Rubylight>

**套娃 / 事故**
- OBS 官方 KB：Video Feedback Effect：<https://obsproject.com/kb/video-feedback-effect-troubleshooting>
- VDD issue #490（4 虚拟屏 + DWM/DXGI/内核不稳定）：<https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/490>
- VDD issue #148（幽灵屏/删除残留）：<https://github.com/VirtualDrivers/Virtual-Display-Driver/issues/148>
- LuminalVGD release notes（拓扑归零→dwm 黑屏→显示 API 永久失效）：<https://github.com/NortheBridge/LuminalVGD/releases>
- FreeRDP 源码注释（虚拟/间接显示输出被 DDA 永久拒绝）：<https://pub.freerdp.com/api/win__dxgi_8c_source.html>
- RemoteIdd 直供帧实测（present→pixel p99 0.71ms@1080p60 / 0.82ms@4K60）：<https://github.com/openstreamco/openstreammultiseat/blob/main/Native/RemoteIdd/GUIA.md>
- punktfunk 提交（新 IddCx 屏默认 CLONE → 0 帧；需 Per-Monitor-V2）：<https://git.unom.io/unom/punktfunk/commit/c4a8b465d9fa6b7594be39a5ed3530a3e83d6e5d.patch>
- foundation-sunshine #880（服务模式 WGC 不可用）：<https://github.com/AlkaidLab/foundation-sunshine/issues/880>

> 本目录下另有本次并行调研的原始材料：`research/01-driver-layer.md`（驱动/签名）、`research/02-capture-present.md`（捕获/呈现）、`research/03-products-recursion.md`（产品与套娃证据）。

---

## 附录 B · 术语表

| 术语 | 说明 |
|---|---|
| IDD / IddCx | Indirect Display Driver / Class eXtension，微软官方的虚拟显示器驱动框架（UMDF 用户态） |
| WDDM | Windows Display Driver Model，Windows 显示驱动模型 |
| DWM | Desktop Window Manager，桌面合成器 |
| DDA | DXGI Desktop Duplication API，桌面复制/捕获接口 |
| WGC | Windows Graphics Capture，Windows 图形捕获（WinRT） |
| UMDF | User-Mode Driver Framework，用户态驱动框架（崩溃不蓝屏） |
| WHCP / WHQL | Windows 硬件兼容性计划 / 徽标认证（IddCx 不需要） |
| EDID | 显示器身份/能力描述数据（决定显示器名字、分辨率、布局记忆） |
| 套娃 / Video Feedback | 捕获源包含显示窗口本身形成的画面自环 |
| 幽灵屏 | 已拔掉但仍在系统里残留的显示器记录 |

[^umdf-sign]: 微软博客《Do UMDF drivers require signing?》：UMDF 不使用内核 Code Integrity 签名，但驱动包应签名以避免"未签名驱动"提示。
[^vdd]: MttVDD README 与 release 说明：驱动由 SignPath Foundation/GlobalSign 签名，非微软签名；x64 安装可用，ARM64 仅认微软签名。
[^driver-policy]: 微软《The Windows Driver Policy》：2026-04 起收紧内核态驱动信任（废除旧交叉签名），并明确"该策略只作用于内核态驱动，用户态应用不受影响"。
[^obs-kb]: OBS 官方知识库 Video Feedback Effect：捕获端与显示器重合导致无限重复，解法是把捕获端移到别的显示器。
