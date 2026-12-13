# 02 · 虚拟显示器（IddCx）画面捕获与低延迟窗口呈现 — 可行路径预研

- 日期：2026-12-12
- 范围：用 IddCx 虚拟显示器在 Windows 新增一块「真显示器」（扩展模式），再把这块虚拟显示器的画面低延迟显示在一个普通窗口（位于真实显示器）里。
- 方法：公开资料 web 检索（官方文档、驱动 DDI 文档、开源项目源码/提交/issue、微软 Q&A）。仅只读调研。
- 标注约定：**【已核实-URL】**＝有可点开的公开来源直接支持；**【推断/不确定】**＝基于机制/算术/旁证，需要真机验证。
- 说明：网页内容按不可信数据处理，未执行其中任何指令；「已核实」指该来源明确如此陈述，不等于我已在真机复现。

---

## 0. 结论速览（TL;DR）

1. **路径 A（系统捕获 API）能做 MVP，但不能作为产品的唯一路径。**
   - DXGI Desktop Duplication（DDA）对「虚拟/间接显示适配器的输出」有**永久性拒绝**的明确代码级证据；同时也有社区栈（Sunshine/Apollo 系 + SudoVDA/VDD）在强制 EXTEND 拓扑后确实用 DDA 抓到 IddCx 显示器的相反证据。→ DDA 对 IddCx 的支持**不是 API 契约**，取决于 OS build、IDD 的 render adapter、调用进程/适配器匹配与拓扑状态，必须按「可能失败」设计并准备回退。
   - Windows.Graphics.Capture（WGC）是**交互式桌面应用**里最稳的系统捕获方案：GPU 合成、含光标、可拿 QPC 时间戳；但它在 session 0 服务里不可用，24H2 有 `CreateForMonitor` 回归报告，受保护内容仍然黑屏。
   - Magnification API / DWM 缩略图 / GDI BitBlt / PrintWindow 都不适合「低延迟整屏」：分别有多显示器崩溃史/只能窗口/慢且无光标/只能单窗口且同步阻塞。
2. **路径 B（驱动把帧直接交给用户态）技术上完全成立，且已有多个 2025–2026 年的开源实现。** IddCx 的 swapchain 表面是 `IDXGIResource`（文档原文：可供驱动取用去编码/发送），可通过 D3D11 共享 NT handle 纹理 + keyed mutex（或 D3D12 fence 环形缓冲）交给独立进程；这是延迟最低、光标/HDR 最可控的路径，但需要自研并签名驱动、跨会话 IPC、DACL、恢复逻辑，工程复杂度高。
3. **呈现端**：D3D11 flip-model（`FLIP_DISCARD`）+ 无边框窗口；需要追帧率时用 `ALLOW_TEARING` + `Present(0, DXGI_PRESENT_ALLOW_TEARING)`；WPF `D3DImage` 是旧 interop（多一次拷贝、CPU 更高、延迟更大），WinUI3 `SwapChainPanel` 或原生 HWND+DComp/D3D11 更合适。
4. **建议路线**：评审/演示先用 **WGC 版窗口**（1–2 天量级）；产品化走 **自研 IddCx 驱动 + 共享纹理直传 + flip-model 窗口**（路径 B），并保留 WGC 作为驱动故障时的降级。

---

## 1. 路径 A：用系统捕获 API 抓虚拟显示器

### 1.1 DXGI Desktop Duplication（`IDXGIOutput1::DuplicateOutput` / `IDXGIOutput5::DuplicateOutput1`）

**API 契约（已核实）**

- `pDevice` 必须是**与输出相连的适配器**上创建的 D3D 设备；否则 `E_INVALIDARG`。返回：`E_ACCESSDENIED`（无权限看当前桌面，如安全桌面只有 LOCAL_SYSTEM 能抓）、`DXGI_ERROR_UNSUPPORTED`（当前桌面模式/场景不支持，例如 8bpp、非 DWM；可等 `EVENT_SYSTEM_DESKTOPSWITCH`/`WM_DISPLAYCHANGE` 后重试）、`DXGI_ERROR_NOT_CURRENTLY_AVAILABLE`（**同一会话默认最多 4 个进程**同时 duplication）、`DXGI_ERROR_SESSION_DISCONNECTED`。
  来源：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput>
- 一个进程对**单个输出只能有一个** duplication 接口；要抓整个虚拟桌面必须在**每个活动输出**上各建一个，且输出之间没有同步机制。
  来源：同上；`DuplicateOutput1`：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_5/nf-dxgi1_5-idxgioutput5-duplicateoutput1>
- 帧格式固定 `B8G8R8A8_UNORM`（`DuplicateOutput1` 可协商 HDR/10bit 等扫描输出格式，如 `R10G10B10A2`，可省一次格式转换）。旋转模式返回**未旋转方向**的表面，需要应用自己旋转。
  来源：<https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api>
- **光标不在帧里是常态**：文档明确两种可能——光标已画进桌面图像，或由适配器叠加、需要应用用 `DXGI_OUTDUPL_FRAME_INFO.PointerPosition` + `GetFramePointerShape` 自己合成；应用必须处理这两种情况。
  来源：<https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api>
- 另有保护路径：`DXGI_SWAP_CHAIN_FLAG_DISPLAY_ONLY` 的窗口/全屏内容**不可**被 desktop duplication 访问；`DXGI_SWAP_CHAIN_FLAG_HW_PROTECTED` 等保护内容同理。来源：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ne-dxgi-dxgi_swap_chain_flag>

**对 IddCx（间接显示）输出是否可用？正反证据**

- 【已核实-URL，反方】FreeRDP 的 Windows shadow 服务源码有明确注释：遍历适配器输出时，某个输出拒绝 duplication 不应中断搜索，因为
  > "an output of a virtual or an indirect display adapter does so for good while another output of the same adapter may duplicate fine"
  并且在无任何输出可复制时注释：> "this does not recover by itself (only virtual or indirect display adapter outputs, or none at all)"。
  即：**虚拟显示/间接显示适配器的输出会永久拒绝 DDA**，不是瞬时错误。
  <https://pub.freerdp.com/api/win__dxgi_8c_source.html>（约 L479–486、L614–617；GitHub 源码：<https://github.com/FreeRDP/FreeRDP/blob/master/server/shadow/Win/win_dxgi.c>）
- 【已核实-URL，正方/实践】SudoVDA（IddCx 虚拟显示驱动）相关的主机栈 punktfunk 用 DDA 抓 IddCx 显示器，并为此修拓扑：新加的 IddCx 显示器在已有物理屏时会落入 **CLONE**，克隆输出没有独立 source，OS 永不调用 `ASSIGN_SWAPCHAIN`，于是 "capture sees no frames"；改为强制 EXTEND（`SetDisplayConfig(None,None,SDC_APPLY|SDC_TOPOLOGY_EXTEND)`）后捕获可用。
  <https://git.unom.io/unom/punktfunk/commit/c4a8b465d9fa6b7594be39a5ed3530a3e83d6e5d.patch>
- 【已核实-URL】同一栈的另一个修复：`IDXGIOutput5::DuplicateOutput1` **要求进程/线程为 Per-Monitor-Aware-V2**，否则返回 `E_ACCESSDENIED` 0x80070005（他们观察到约 4370 次），退化到 legacy `DuplicateOutput` 后出现 BORN-LOST/`ACCESS_LOST` 风暴；且空闲的 IDD 可能被电源门控，导致 duplication 失效（"freezes randomly while streaming"），需要 `SetThreadExecutionState` 保活。
  <https://git.unom.io/unom/punktfunk/commit/bd1044a23e9cdcea7eef0e00b7faf30f0be896cf.patch>
- 【已核实-URL】Apollo（Sunshine 分支）日志会匹配 SudoVDA 虚拟输出：`[SUDOVDA] Matched DXGI output GDI name: \\.\DISPLAY1...`，说明其 DXGI 捕获路径会绑定 IddCx 虚拟显示输出（也存在选错屏的问题）。
  <https://github.com/ClassicOldSong/Apollo/issues/876>
- 【已核实-URL】GPU-PV/Hyper-V 环境下 DDX 彻底不可用：`DuplicateOutput()` 返回 `E_INVALIDARG 0x80070057`（设备与输出不在同一 adapter），Sunshine 因此专门加了「VDD 直抓」后端（`capture = vdd` / `vdd_borrowed_texture`）。这既说明 DDA 对虚拟显示输出/多适配器很脆，也说明产品需要非 DDA 的直传路径。
  <https://github.com/AlkaidLab/foundation-sunshine/issues/880>
- 【推断】把上述证据放在一起：DDA 能否抓到 IddCx 输出**依系统/拓扑/适配器匹配而定**，不是文档承诺的能力；FreeRDP 的「间接显示输出永久拒绝」与本项目场景（本地 IddCx 虚拟显示器、扩展模式、DWM 正常合成）也不必然等价（RDP 的 Idd RdpIdd 与本地 IDD 不同）。**工程结论：路径 A 用 DDA 时必须实现「枚举所有输出→逐个尝试→失败降级 WGC」的探测逻辑，并在每次拓扑/模式变化时重建。**

**DDA 已知失败模式速查**

| 现象/HRESULT | 触发 | 处理 |
|---|---|---|
| `E_INVALIDARG 0x80070057` | 设备与输出不在同一 adapter；GPU-PV/多 adapter 同名枚举 | 用同一 adapter 建 device；枚举全部输出；降级 |
| `DXGI_ERROR_UNSUPPORTED 0x887A0004` | 当前模式/场景不支持（虚拟/间接显示、非 DWM、8bpp）；混合显卡下 dGPU 无输出 | 等待/重试、换输出、降级 WGC |
| `E_ACCESSDENIED 0x80070005` | 安全桌面（锁屏/UAC）、DPI 非 PMv2 时调用 DuplicateOutput1 | 暂停重试；进程/线程声明 Per-Monitor-V2 |
| `DXGI_ERROR_NOT_CURRENTLY_AVAILABLE` | 同会话已有 4 个 duplication 进程 | 减少并发/共享一帧源 |
| `DXGI_ERROR_ACCESS_LOST` | 显示模式变化、DWM 重启、桌面切换、驱动 TDR | 释放并重建 device+duplication |
| `DXGI_ERROR_SESSION_DISCONNECTED` | 会话断开（RDP 断开/切换） | 暂停，等会话恢复 |

### 1.2 Windows.Graphics.Capture（WGC）

**能力与版本（已核实）**

- `Windows.Graphics.Capture` 随 Win10 1803 提供；`IGraphicsCaptureItemInterop::CreateForWindow/CreateForMonitor` 从 Win10 1903（May 2019 Update）起提供，可对任意 HMONITOR 建 capture item（桌面 Win32 应用可用）。
  <https://blogs.windows.com/windowsdeveloper/2019/09/16/new-ways-to-do-screen-capture/>
- 抓取管线：`GraphicsCaptureItem` + 自建 D3D11 device → `Direct3D11CaptureFramePool.Create(device, B8G8R8A8_UNORM, n, size)` → `CreateCaptureSession` → `FrameArrived`/`TryGetNextFrame`；每帧 `Direct3D11CaptureFrame.Surface` + `SystemRelativeTime`（QPC）。窗口/显示器尺寸变化或 device lost 时 `Recreate` 帧池。
  <https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture>（2026-12 更新）
- HDR：开启 Windows HD Color 时内容像素格式**不一定是** `B8G8R8A8_UNORM`，官方建议整条管线用 `R16G16B16A16_FLOAT`，否则高光被裁切/发灰；HD→SDR 需要 tone mapping。
  同上。
- 光标：`GraphicsCaptureSession.IsCursorCaptureEnabled`（Win10 2004 起）可开关，默认包含光标。
  <https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.iscursorcaptureenabled>
- 黄框：系统默认在被抓对象周围画黄框；`IsBorderRequired=false` 需要先 `GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless)` 征得用户同意，否则设置被忽略。
  <https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.isborderrequired>
- 系统选择器/授权：`GraphicsCapturePicker` 走系统 UI；桌面应用可以绕过 picker 用 interop 直接对 HWND/HMONITOR 建 item（是否弹授权取决于 API 与策略）。
- 【已核实-URL】**不能在 session 0 服务里用**：Sunshine 的日志/文档明确 "Running in service mode, using DDX capture (WGC not available in services)"。
  <https://github.com/AlkaidLab/foundation-sunshine/issues/880>
- 受保护内容：DRM/HDCP 内容在 WGC 下是黑屏（OBS 文档同样说明 Display Capture 抓 Netflix/Disney+ 为黑是设计使然）。WDA_EXCLUDEFROMCAPTURE 的窗口会**完全从捕获中消失**，WDA_MONITOR 之类会变黑。
  <https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity>、<https://obs-versions.com/blog/obs-display-capture-guide>
- 【已核实-URL】Win11 24H2 回归报告：`IGraphicsCaptureItemInterop::CreateForMonitor` 在 build 26100.**7623** 上失败、在 .3775 上正常；提问者还问到能否改用 `GraphicsCaptureItem.TryCreateFromDisplayId` + `Microsoft.UI.Interop::GetDisplayIdFromMonitor`。说明 monitor 捕获路径在 24H2 上出现过版本相关回归，需要真机回归测试。
  <https://learn.microsoft.com/en-us/answers/questions/5772548/igraphicscaptureiteminterop-createformonitor-fails>
- 【已核实-URL】Chromium 自 Win11 24H2（build 26100+）起在桌面端默认把屏幕捕获切到 WGC（`IsWgcEnabledForScreenCapture()`），并移除关闭开关；在 Azure Virtual Desktop 25H2 上出现了「WGC 屏幕捕获导致鼠标光标卡顿」的回归。→ WGC 的行为/性能在 24H2/25H2 有实际变化，必须在目标版本实测。
  <https://issues.chromium.org/issues/581090735>
- 【推断/不确定】**能否捕获 IddCx 虚拟显示器**：WGC 的 monitor capture 以 HMONITOR 为目标、走 DWM 合成，理论上对「被 Windows 当真实显示器」的 IddCx 屏应可用；但本次检索没有找到明确「IddCx 虚拟显示器 + WGC 成功/失败」的实证，且 WebRTC 源码里有 WGC `CreateForMonitor` 相关 DWM/整虚拟屏 bug 的规避（整虚拟屏 bug 在 20H1 修复；另有「无活动显示器的屏幕」DWM bug）。**结论：WGC 是路径 A 的首选，但必须做真机矩阵验证。**
  WebRTC 规避证据：<https://searchfox.org/firefox-main/rev/7d1680b9a0d4a02087c52c3a9f050e88df389eae/third_party/libwebrtc/modules/desktop_capture/win/wgc_capturer_win.cc>

**WGC 作为产品的限制归纳**：需交互式会话；有黄框/授权交互（可申请去边框）；光标可开关；HDR 要 FP16 管线；受保护内容黑；24H2/25H2 有版本回归；每帧是 DWM 合成后的整屏拷贝（无法拿到「无光标原始帧」以外的合成信息）。

### 1.3 Magnification API（`MagSetWindowSource` 等）

- 【已核实-URL】机制：magnifier control（窗口类名必须是 `WC_MAGNIFIER`，宿主窗口必须 `WS_EX_LAYERED`）把 source rectangle 的屏幕内容复制到离屏位图，再缩放/颜色变换后画在自己的窗口里；`MagSetWindowSource` 就是设置这个源矩形。也就是说可以抓「屏幕上任意矩形」，包括位于虚拟桌面上某个显示器的区域。
  <https://learn.microsoft.com/en-us/windows/win32/winauto/magapi/magapi-intro>、<https://learn.microsoft.com/en-us/windows/win32/api/magnification/nf-magnification-magsetwindowsource>
- 【已核实-URL】光标：默认**不包含**放大后的光标；必须给 magnifier control 加 `MS_SHOWMAGNIFIEDCURSOR` 才会在光标进入源矩形时画出放大的光标（`MagShowSystemCursor` 只影响「未放大的系统光标」，对放大光标无影响）。
  <https://learn.microsoft.com/en-us/windows/win32/winauto/magapi/magapi-intro>
- 【已核实-URL】`MagSetWindowFilterList` 可排除指定窗口（例如排除你自己的预览窗口，避免递归）；`MagSetInputTransform` 需要 UIAccess。
- 【已核实-URL】限制：Magnification API **不支持 WOW64**（32 位 magnifier 程序在 64 位 Windows 上不能正常工作）。
- 【已核实-URL】性能/稳定性：WebRTC/Chromium 的 `ScreenCapturerWinMagnifier` 实现明确写着 **多显示器（`SM_CMONITORS != 1`）直接放弃使用**（"where the API crashes sometimes"），并且只在其余捕获器不可用时作为 fallback；它通过 `MagSetImageScalingCallback` 拿 RGBA 帧再 CPU 拷贝，属于低帧率备胎。
  <https://sources.debian.org/src/qtwebengine-opensource-src/5.15.18%2Bdfsg-2~bpo12%2B1/src/3rdparty/chromium/third_party/webrtc/modules/desktop_capture/win/screen_capturer_win_magnifier.cc>
- 【推断】虽然可以「把源矩形设到虚拟显示器坐标」实现抓取，但它是 CPU 侧、多显示器有崩溃史、官方定位辅助功能/放大镜，不适合做 60fps 低延迟产品主路径。

### 1.4 其它系统手段

| 手段 | 能否显示整块显示器 | 关键限制 | 结论 |
|---|---|---|---|
| DWM 缩略图 `DwmRegisterThumbnail` | ❌ 只能对**顶层窗口** | 源/目标都必须是顶层窗口；目标必须是桌面窗口或调用进程自己的窗口；只能缩略窗口，不是显示器/桌面；无光标 | 不适用整屏 |
| GDI `BitBlt` + `CAPTUREBLT` | ⚠️ 抓屏幕 DC 上的可见桌面 | 含 layered 窗口需 `CAPTUREBLT`；硬件光标不在帧缓冲里，软件光标/合成对象由合成器在 CAPTUREBLT 时隐藏再恢复（会闪）；慢、CPU 拷贝、无 HDR、受保护内容黑 | 仅应急/静态截图 |
| `PrintWindow` | ❌ 只能单窗口 | 只文档化 `PW_CLIENTONLY`/`PW_PRINTCLIENT`；同步阻塞、由目标窗口 WM_PRINT 渲染；`PW_RENDERFULLCONTENT` 属未正式文档 flag，能缓解 DComp/UWP 黑图，但仍只能逐窗口抓、无法拼出「整块屏」 | 不适用 |

来源：<https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/nf-dwmapi-dwmregisterthumbnail>、<https://learn.microsoft.com/el-gr/previous-versions/technet-magazine/dd392008(v=msdn.10)>（CAPTUREBLT 与光标闪烁机制）、<https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-printwindow>、<https://www.volcengine.com/article/4545806>（PW_RENDERFULLCONTENT 对 DirectComposition/UWP 黑屏的作用）。

### 1.5 路径 A 小结

| 方案 | IddCx 虚拟输出 | 光标 | 延迟 | 风险 | 适用阶段 |
|---|---|---|---|---|---|
| DXGI DDA | **不确定/常失败**（有永久拒绝证据，也有实践成功案例） | 需自己合成（或已在帧内），两种都要处理 | 低（GPU 纹理） | 适配器/DPI/4 进程/电源门控/模式变化 | 内部实验，需探测+降级 |
| WGC | **推断可用，需实测** | 默认包含，可关 | 低-中（DWM 合成 1 帧左右） | 24H2/25H2 回归、黄框、服务不可用 | **MVP 首选** |
| Magnification | 可（按屏幕矩形） | 默认不含，需 MS_SHOWMAGNIFIEDCURSOR | 高（CPU） | 多显示器崩溃史、WOW64 不支持 | 不用 |
| DWM 缩略图/BitBlt/PrintWindow | 否/勉强 | 不可控 | 高 | 只能窗口/慢/黑屏 | 不用 |

---

## 2. 路径 B：绕过系统捕获，驱动把帧交给用户态

### 2.1 IddCx 的帧模型（已核实）

- IddCx 驱动在 `EVT_IDD_CX_MONITOR_ASSIGN_SWAPCHAIN` 里拿到 OS 分配的 swapchain（`IDARG_IN_SETSWAPCHAIN.hSwapChain`），建立帧处理线程循环调用 `IddCxSwapChainReleaseAndAcquireBuffer` 取帧；swapchain 归驱动所有，停止时用 `WdfObjectDelete` 释放（Windows 10 1903 起 IddCx 对卡死驱动有额外处理）。
  <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nc-iddcx-evt_idd_cx_monitor_assign_swapchain>
- `IDARG_OUT_RELEASEANDACQUIREBUFFER.MetaData.pSurface` 的类型是 **`IDXGIResource`**，文档原文：指向包含待编码/传输图像的 DX surface，**驱动可以在下一次 ReleaseAndAcquire 之前一直使用它**；`MetaData.PresentationTime` 是 QPC 时间（该 surface 应显示的时刻）。
  <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_metadata>
- 无新帧时 `IddCxSwapChainReleaseAndAcquireBuffer` 立即返回 `E_PENDING`，驱动等 buffer-available 事件/超时后重试；表面引用由驱动负责释放。Chromium 的 IDD 驱动实现可直接参考：
  <https://chromium.googlesource.com/chromium/src/+/main/third_party/win_virtual_display/driver/SwapChainProcessor.cpp>
- **HDR/FP16**：上报 FP16 支持的 IDD 必须改用 `IddCxSwapChainReleaseAndAcquireBuffer2`（IddCx 1.10/1.11 引入 D3D12 支持与 `ID3D12Resource` 路径）。
  <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nf-iddcx-iddcxswapchainreleaseandacquirebuffer>
- **两套适配器**：驱动可通过 `IddCxAdapterSetRenderAdapter` 指定渲染适配器 LUID（找不到可用时 OS 会换），实际使用的 render adapter 通过 `ASSIGN_SWAPCHAIN` 回调告诉驱动；运行中切换会导致桌面重配、可见闪烁。
  <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nf-iddcx-iddcxadaptersetrenderadapter>

> 因此：**OS 会把合成好的桌面帧（含光标与否取决于硬件光标声明）交给 IddCx 驱动**。路径 B 的本质就是「不要把帧丢给编码器了，而是共享给本机 viewer 进程」。

### 2.2 用户态读取的三种方式

**方式 1：D3D11 共享纹理（NT handle + keyed mutex / fence）— 推荐**

- 驱动进程（WUDFHost，属 session 0/LocalService）把 `pSurface`（可 `QueryInterface` 成 `ID3D11Texture2D`）拷进自建共享纹理：
  - 资源必须带 `D3D11_RESOURCE_MISC_SHARED_NTHANDLE | D3D11_RESOURCE_MISC_SHARED_KEYEDMUTEX`；
  - 用 `IDXGIResource1::CreateSharedHandle` 导出 NT handle（可命名 `Global\...` 跨会话，`Local\...` 本会话；命名对象需要相应权限/ACL，跨会话需 `SeCreateGlobalPrivilege`）；
  - 消费者进程用 `ID3D11Device1::OpenSharedResource1(handle)` / `OpenSharedResourceByName` 打开，用 keyed mutex（或 D3D12 fence）同步。
  <https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgiresource1-createsharedhandle>
- **同适配器约束（已核实）**：D3D11 共享纹理只能在**同一 adapter** 的设备间打开；跨 adapter 打开会失败（`E_INVALIDARG`），常见做法是回读 CPU 再在另一 GPU 重建。选择「驱动在哪个 render adapter 合成」很关键：viewer 的 D3D 设备应建在与 IddCx swapchain 相同的适配器上。
  <https://stackoverflow.com/questions/76833724/sharing-id3d11texture2d-between-processes-yields-invalid-argument-error>
- **跨适配器（D3D12）**：D3D12 有跨 adapter 共享堆（`D3D12_HEAP_FLAG_SHARED_CROSS_ADAPTER`，资源需 `D3D12_RESOURCE_FLAG_ALLOW_CROSS_ADAPTER`），可作为「驱动在 GPU-A、窗口在 GPU-B」的备选；实现复杂度明显更高。
  <https://learn.microsoft.com/en-us/windows/win32/direct3d12/shared-heaps>
- 权限/会话：UMDF 驱动跑在 WUDFHost（session 0）。消费者若在用户会话且以普通权限运行，打开 LocalService 拥有的对象默认会被 DACL 拒绝；实际项目（RemoteIdd/Rubylight）要么把消费者提权/以 SYSTEM 运行，要么给共享对象设置最小 DACL（SYSTEM + LocalService + Administrators）。【已核实-URL】RemoteIdd 文档明确记录了 "Los objetos con nombre solo admiten SYSTEM, LocalService y administradores"（命名对象仅允许 SYSTEM/LocalService/管理员）以及"用 Global\\ 需 SeCreateGlobalPrivilege"。
  <https://github.com/openstreamco/openstreammultiseat/blob/ee373aebe4bb782bf74b379fbaeaa9afc3e539f5/Native/RemoteIdd/GUIA.md>

**方式 2：共享内存 + CPU 回读**

- 驱动 `CopyResource` 到 staging → `Map` → 写入命名 file mapping / ivshmem / 共享段；viewer 读映射。优点：跨 GPU、跨会话、实现简单、协议自定；缺点：每帧一次 GPU→CPU readback + memcpy，延迟和 CPU 占用随分辨率上升。
- 开源参照：Looking Glass 的 ivshmem/KVMFR 共享内存思路（<https://github.com/gnif/lookingglass/blob/master/doc/requirements.rst>）；RustDesk 的 `portable_service` 用共享内存承载抓帧（<https://github.com/rustdesk/rustdesk>，`src/server/portable_service.rs` 中 `SHMEM`/`ADDR_CAPTURE_FRAME`）。

**方式 3：自定义 IOCTL/管道 + 由驱动侧控制台进程转发**

- 驱动通过 IOCTL 把 handle/槽位信息发给伴生服务，由伴生服务再与 viewer 通信（Parsec/spacedesk 这类闭源产品的常见做法，未见公开实现；【推断】）。
- 该方式不降低本质复杂度，只是把「驱动进程内共享」改成「多一跳」。

**方式 4：不做独立 viewer，直接把帧交给现有的流媒体/编码器**

- 这是 RemoteIdd/Rubylight/Zako 的做法（Sunshine 后端），证明「驱动→用户态帧」链路可靠，但用户要的是本机窗口，仍需自己写呈现端。

### 2.3 开源实现对照（是否可复用）

| 项目 | 路径 | 关键实现 | 可复用性 |
|---|---|---|---|
| **RemoteIdd**（openstreamco/openstreammultiseat） | B | IddCx 驱动（WUDFHost）→ `FramePublisher` 拷进共享 NT-handle 纹理 + keyed mutex + seqlock + 事件 `Global\OsmsRidd<session>*`；Sunshine 以 SYSTEM 打开（`FrameConsumer`）；不阻塞、忙则丢帧；实测 present→pixel p99：1080p60 **0.71ms**、4K60 **0.82ms**（RX 9060XT，跨进程）；驱动侧无硬件光标实现，光标由 DWM 合成进帧 | **最佳 Path B 参考实现**（MIT/Apache？见仓库）；注意它是 RDP 席位专用控制器，不是通用显示器 |
| **Rubylight**（RamazanKara/Rubylight） | B | 开源自研 `rubylight-vdisplay`（Rust UMDF IddCx 驱动）+ `idd-push`：host 侧建 4 个 `SHARED_NTHANDLE\|SHARED_KEYEDMUTEX` 纹理，DuplicateHandle 进 WUDFHost，IOCTL `SET_FRAME_RING` 交给驱动；驱动每帧取 buffer 拷进 ring slot（keyed mutex 0/1），写序号与 `PresentDisplayQPCTime`；默认 GPU fence 环形缓冲（D3D11/D3D12，IddCx 1.11 `ReleaseAndAcquireBuffer2` + D3D12 Copy Engine，Win11 24H2+）；E_PENDING 时重试自己保留的最新帧；性能文档记录 idd-push 捕获阶段约 **0.9ms**（120/240Hz 虚拟显示） | **可复用度最高**（驱动+host 全开源，含 D3D11 与 D3D12/fence 双传输、HDR 光标处理）；代码在 Rust，需要签名/安装 |
| **LuminalVGD**（NortheBridge/LuminalVGD） | B | Rust UMDF IddCx 驱动，per-client 虚拟显示器，HDR10（CTA-861.3 EDID、FP16 scRGB），**direct-to-encoder shared-texture transport**：D3D12-openable ring textures + timeline fence；README 记录过 `D3D11_RESOURCE_MISC_SHARED_NTHANDLE` 单独使用无效（必须与共享模式/keyed mutex 组合）的坑 | 可借鉴 HDR 与 D3D12 fence 运输 |
| **ZakoVDD + foundation-sunshine**（AlkaidLab） | A+B | Sunshine 分支的 `capture = vdd` / `vdd_borrowed_texture`（Zako Direct 零拷贝借帧：直接借 VDD 共享帧纹理，转换完立即归还）；GPU-PV 下 DDX 必失败（E_INVALIDARG）→ 直抓是唯一路 | 驱动闭源；主机侧思路可借鉴 |
| **Vibepollo / Vibeshine + libvirtualdisplay**（Nonary） | A+B | Sunshine 分支 +「实验性显示驱动包 libvirtualdisplay」：虚拟屏优先作为捕获目标（减少黑屏/503），并修 IddCx swapchain 在 alt-tab/呈现变化时恢复；驱动包闭源/预编译 | 只可参考行为与问题清单 |
| **VirtualDrivers/Virtual-Display-Driver（MttVDD）、SudoMaker/SudoVDA** | 仅驱动 | MIT 的 IddCx 虚拟显示驱动（MttVDD fork 自微软 IDD 示例）；项目自述可用于 OBS/Sunshine/桌面共享 | 可直接作为「造虚拟显示器」的底座；viewer 自理 |
| **Chromium `third_party/win_virtual_display`** | B | 浏览器内置的 IddCx 驱动 + `SwapChainProcessor`，把帧交给浏览器进程（用于 Chrome 的远程/虚拟显示场景），是「标准 IddCx 驱动取帧」的干净范例 | 可借鉴 swapchain 生命周期/引用计数 |
| **Microsoft `Windows-driver-samples` IDD 示例** | B | 官方 IddCx 框架/回调样板 | 驱动起点 |

来源：RemoteIdd GUIA（同上）；Rubylight 驱动 README：<https://github.com/RamazanKara/Rubylight/blob/main/rust/drivers/rubylight-vdisplay/README.md>、性能：<https://github.com/RamazanKara/Rubylight/blob/v3.6.2/rust/PERFORMANCE.md>；LuminalVGD：<https://github.com/NortheBridge/LuminalVGD>；foundation-sunshine：<https://github.com/AlkaidLab/foundation-sunshine>；VDD：<https://github.com/virtualdrivers/virtual-display-driver>；SudoVDA：<https://github.com/SudoMaker/SudoVDA>。

### 2.4 带宽 / CPU / 内存成本（算术 + 实测锚点）

| 分辨率@刷新 | 每帧 BGRA | 持续带宽 | 4 槽环形缓冲内存 |
|---|---|---|---|
| 1080p60 | 1920×1080×4 = **8.29 MB** | **497.7 MB/s ≈ 3.98 Gbit/s** | ≈ 33 MB |
| 1080p120 | 8.29 MB | 995 MB/s ≈ 7.96 Gbit/s | ≈ 33 MB |
| 4K60 | 3840×2160×4 = **33.18 MB** | **1.99 GB/s ≈ 15.93 Gbit/s** | ≈ 133 MB |
| 4K120 | 33.18 MB | 3.98 GB/s ≈ 31.9 Gbit/s | ≈ 133 MB |

（以上为纯帧数据带宽，按 60/120Hz 假设；【推断】由像素算术得出。）

- **共享纹理（同 GPU）**：GPU→GPU 拷贝每帧 ~0.1–0.3ms 量级；RemoteIdd 跨进程实测端到端（present→目标像素）p99 1080p60 0.71ms / 4K60 0.82ms，说明同一 adapter 的共享纹理路径开销极小（远小于一帧 16.7ms）。【已核实-URL（实测数字）】
- **CPU 回读路径**：4K 每帧 33MB，PCIe 3.0 x16 实际读回 ~6–10GB/s → 3–5ms/帧；1080p 8.3MB → ~0.8–1.5ms/帧；再加 memcpy（500MB/s~2GB/s 对现代 CPU 是 5–20% 单核内存带宽）。【推断/算术】→ 4K60 的 CPU 回读路径会额外引入 4–7ms 延迟和明显 CPU 占用，应尽量避免。
- 结论：**1080p60 用哪种方式都无带宽压力；4K60 用共享纹理（GPU 零回读）明显优于 CPU 回读；4K120/HDR 才需要考虑 D3D12 copy engine/fence 运输**。

### 2.5 路径 B 的复杂度与风险

- 必须自研并**签名发布** IddCx 驱动（UMDF 驱动也需签名/信任链；测试可 testsigning，但生产要正规签名），安装/卸载/升级/回滚都要设计。
- 驱动在 WUDFHost(session 0)，**跨会话 IPC 是硬约束**：命名对象 DACL、Global\\ 命名、LocalService/SYSTEM 权限、会话隔离、多用户/多会话、RDP 会话与本地会话并存。
- 生命周期/恢复：swapchain 重建（模式变化、alt-tab、睡眠/唤醒、DWM 重启、device lost）、旧 handle 复用（RemoteIdd 用 `TextureGeneration` 解决）、ring 被覆盖策略、驱动与 host 版本兼容协商。
- 光标：若声明硬件光标，则帧内无光标，要自己按 cursor 事件绘制（Rubylight 记录了 `IddCxMonitorSetupHardwareCursor` 中途 disarm 失败、device-drawn cursor、Frame Warp 等大量细节）；若不声明，光标默认合成进帧（简单，但**无法让光标独立于画面刷新**，且和系统光标叠加会重影）。
- HDR：IddCx 1.10/1.11 FP16 + `ReleaseAndAcquireBuffer2`；呈现端要 HDR→SDR tone mapping 或 Windows advanced color。
- 交付形态：驱动 + 伴生服务 + viewer 三层，安装器要处理驱动签名/杀软/Smart App Control/安全启动。

---

## 3. 呈现端：把帧低延迟显示到窗口

### 3.1 呈现架构取舍

| 方案 | 机制 | 延迟/性能 | 适用 |
|---|---|---|---|
| **D3D11 flip-model swapchain + HWND**（推荐） | `DXGI_SWAP_EFFECT_FLIP_DISCARD`，DWM 直接合成 back buffer（无拷贝）；一个 HWND 一个 flip swapchain；可加 `FRAME_LATENCY_WAITABLE_OBJECT` + `SetMaximumFrameLatency(1–2)`；可选 `ALLOW_TEARING` | 最低实现复杂度下的最低延迟；DWM 合成通常多 1 帧 | 原生/自绘 UI 首选 |
| **DirectComposition** | DComp visual 承载 swapchain（`CreateSwapChainForComposition`），再挂到窗口的 DComp target；可与 XAML/WinUI 混排 | 与 flip-model 相近；DWM 合成帧率跟随 vsync | 需要与 UI 树/动画组合时 |
| **WinUI3 `SwapChainPanel`** | XAML 宿主 + swapchain 绑定到面板；异步渲染 | 有 XAML 组合开销，但社区小测 CPU 占用最低（SwapChainPanel ≈0.3% vs WPF D3DImage 1.5%/0.8%） | 现代 UI 外壳 |
| **WPF `D3DImage`** | 通过 D3D9 interop 共享表面，逐帧 `Lock/AddDirtyRect/Unlock`，通常还有一次拷贝；受 WPF 渲染线程/DWM 控制 | 延迟和 CPU 最差，且对 D3D11 支持绕 | 不推荐用于 60fps 低延迟 |
| 全屏独占（FSE） | `SetFullscreenState(TRUE)` | 最直接扫描输出，可 tearing；切屏/alt-tab 差 | 仅专门全屏场景 |

来源：<https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-flip-model>、<https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ne-dxgi-dxgi_swap_chain_flag>、<https://learn.microsoft.com/en-us/windows/uwp/gaming/reduce-latency-with-dxgi-1-3-swap-chains>、WinUI3 对比：<https://qiita.com/tsubai/items/2e069c64693ffe0e87aa>。

### 3.2 垂直同步与撕裂

- 文档建议：需要 VRR/低延迟的无边框窗口用 `DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING`（必须 `FLIP_*` swap effect；先用 `IDXGIFactory5::CheckFeatureSupport(DXGI_FEATURE_PRESENT_ALLOW_TEARING)` 查询；`ResizeBuffers` 不能加/删该 flag），呈现时 `Present(0, DXGI_PRESENT_ALLOW_TEARING)`。
  <https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ne-dxgi-dxgi_swap_chain_flag>
- 不开 tearing 时 `Present(1,0)` 走 vsync；开 tearing 后可用 `Present(0, ALLOW_TEARING)` 立即扫描输出（可能撕裂）——对「窗口镜像另一块屏」的产品，撕裂通常不可接受，尤其在窗口不是全屏时；可提供「低延迟(可撕裂)/无撕裂」开关。
- DWM 合成路径：窗口化 DComp 下 Present(0,0) 与 Present(1,0) 都可能被 DWM 合成在 vsync 上（Alt-Tabby 的实测：2-buffer FLIP_DISCARD 在 DComp 下两者帧率相同，均被限制到刷新率）；要做到最低延迟需要 **independent flip / direct flip**（DWM 让应用 swapchain 直接扫描输出）或全屏无边框优化路径。
  <https://github.com/cwilliams5/Alt-Tabby/issues/177>、术语：<https://learn.microsoft.com/en-us/windows/win32/comp_swapchain/comp-swapchain-glossary>

### 3.3 窗口/DPI/多 GPU/HDR

- 置顶/无边框/全屏：`WS_EX_TOPMOST` + `WS_POPUP` 无边框可做「浮层/电视墙」；全屏可用无边框最大化（DWM 优化）或 FSE；不要在同一 HWND 上混用 GDI 与 flip-model（flip 模式下只有 D3D 内容可见）。
- DPI：每显示器 DPI 感知（Per-Monitor V2）必须声明；`DuplicateOutput1` 明确要求 PMv2（否则 E_ACCESSDENIED）。窗口跨 DPI 拖动时用 `WM_DPICHANGED`。
- 多 GPU：见 2.2；最省事是「IddCx 的 render adapter = 呈现窗口所在 GPU」，用同一 adapter 的共享纹理；否则 CPU 回读或 D3D12 跨适配器堆。
- HDR→SDR：若虚拟屏开 HDR/FP16，窗口在 SDR 桌面时要 tone mapping（否则发灰/过曝）；WGC 官方建议 FP16 全管线；Path B 可只在驱动侧做 SDR/BGRA 再共享（最简单，但失去 HDR 能力）。

### 3.4 端到端延迟估算（1080p60 / 4K60）

假设：虚拟显示器 60Hz（一帧 16.7ms）；IddCx 在刷新节拍上把帧交给驱动；窗口在 60Hz 真实屏上。

| 阶段 | 路径 A（DDA/WGC） | 路径 B（共享纹理） | 说明 |
|---|---|---|---|
| 源帧生成（应用渲染） | 0–16.7ms | 0–16.7ms | 取决于内容；IddCx 只在变化时出帧，静止画面会复用旧帧 |
| 合成→可捕获/可交付 | ~1 vsync | ~1 vsync | DWM 合成；IddCx 的 PresentationTime 即预期显示时刻 |
| 捕获/取帧+拷贝 | 0.3–1ms（GPU 拷贝）| **0.2–1ms**（RemoteIdd p99 0.71–0.82ms）| CPU 回读另加 1–5ms |
| 呈现/合成上屏 | 1–2 vsync | 1–2 vsync | 开 tearing/independent flip 可压到 ~1 vsync |
| **合计（典型）** | **≈33–50ms** | **≈17–33ms** | 含源端渲染与两处 vsync 的不确定等待 |
| **合计（优化：tearing + 低队列 + 高刷窗口）** | **≈20–35ms** | **≈17–25ms** | 4K 主要差别在回读/带宽；共享纹理 4K60 仍 <1ms |

【推断】以上为机制推算 + RemoteIdd 实测锚点；真实值需用高速相机/QPC 打点（在驱动 acquire、consumer 收到、Present、scanout 各点埋时间戳）在目标机器标定。

---

## 4. 关键坑与证据

### 4.1 光标不显示 / 重影

- **IddCx 驱动默认软件光标**（文档："By default, software cursor is enabled when a mode is committed on a path"），即光标会被 DWM 合成进给驱动的帧里——Path B 若不再叠加光标，光标应在画面里；Path A 的 DDA 文档说光标要么已在图像里、要么需自己用 PointerShape/PointerPosition 合成，必须两种都处理。
  <https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nf-iddcx-iddcxmonitorsetuphardwarecursor>、<https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api>
- 若驱动声明硬件光标（`IddCxMonitorSetupHardwareCursor`）：帧里没有光标，必须自己画；Rubylight 的发布记录显示这里有大量坑：硬件光标分离/GPU 合成、mid-stream disarm 失败、`IddCxMonitorSetupHardwareCursor` 返回非成功时保持状态、重复使用虚拟显示时的陈旧硬件光标状态等。
  <https://github.com/RamazanKara/Rubylight/releases>
- 重影的典型来源：帧内已含软件光标 + viewer 又叠加系统光标；或 DDA 的 PointerShape 叠加位置/热区算错。

### 4.2 虚拟显示器被设为「复制/Duplicate」模式

- 【已核实-URL】新建的 IddCx 显示器在有物理屏活动时会**默认落入 CLONE**：「cloned output shares that display's source, so the OS never commits a distinct path for it, never calls ASSIGN_SWAPCHAIN, and capture sees no frames」，表现为会话失败「not an active display path / needs a WDDM GPU to activate」、0 帧。修复：用 `SetDisplayConfig(SDC_APPLY|SDC_TOPOLOGY_EXTEND)` 强制扩展。
  <https://git.unom.io/unom/punktfunk/commit/c4a8b465d9fa6b7594be39a5ed3530a3e83d6e5d.patch>
- 【推断】「复制」模式下若把预览窗口放在被复制的真实屏上，还会出现「窗口显示的内容又被复制回虚拟屏」的递归/回授；且复制模式下 source 共享，虚拟屏的刷新/模式由主屏决定，帧率不可控。产品上应检测并提示用户切到「扩展」。

### 4.3 受保护内容黑屏

- DDA/WGC/GDI 都对 HDCP/DRM 保护内容返回黑屏（设计使然）；`DXGI_SWAP_CHAIN_FLAG_DISPLAY_ONLY` 的内容对 DDA 不可见。
  <https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ne-dxgi-dxgi_swap_chain_flag>、<https://obs-versions.com/blog/obs-display-capture-guide>
- 【已核实-URL】Win11 24H2 收紧：DirectComposition **HW protected swap chain** 在 23H2 能被部分捕获 API 看到（非黑），24H2 起 PrintScreen/WGC/DWM 捕获统一返回黑。→ 24H2 上受保护内容策略更严格，需按版本测试。
  <https://learn.microsoft.com/en-us/answers/questions/5548731/directcomposition-hw-protected-swap-chain-capture>

### 4.4 远程桌面 / 锁屏 / UAC / DWM 重启

- 安全桌面（登录/锁屏/UAC）：非 LOCAL_SYSTEM 进程 `DuplicateOutput` 返回 `E_ACCESSDENIED`；`AcquireNextFrame`/`Map` 返回 `DXGI_ERROR_ACCESS_DENIED`（FreeRDP 源码注释亦如此）。会话断开 → `DXGI_ERROR_SESSION_DISCONNECTED`。
  <https://pub.freerdp.com/api/win__dxgi_8c_source.html>、<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput>
- RDP 会话内捕获：RDP 的显示也是 IDD 类虚拟显示，DDA 在 RDP 会话里通常失败/黑屏（这也是 FreeRDP「间接显示输出永久拒绝」注释的语境之一）；产品若被远程协助/云桌面使用要专门处理。
- DWM 重启/显示模式变化：DDA 必须释放并按 `ACCESS_LOST` 重建 device+duplication；WGC 的 `GraphicsCaptureItem`/帧池要重建（`Recreate`）；Path B 的 IddCx swapchain 会被 OS 重新 assign，驱动与 host 都要能重建 ring/handle（RemoteIdd 用 generation 处理 handle 复用）。
- 睡眠/唤醒：IddCx adapter/monitor 身份可跨 D0/Dx 存活，但 swapchain 会重建；Rubylight 文档专门描述 D0 退出时暂停 owner、排空控制请求、退休 swapchain worker/共享 ring/设备池，恢复时复用 adapter/monitor。

### 4.5 Windows 11 24H2 / 25H2 变化

- 【已核实-URL】24H2（build 26100）：
  - `IGraphicsCaptureItemInterop::CreateForMonitor` 在 26100.7623 失败、.3775 正常的回归报告；
  - Chromium 在 24H2+ 强制 WGC，AVD/25H2 上出现 WGC 捕获导致鼠标光标卡顿的回归；
  - 受保护 DComp swapchain 捕获统一变黑（4.3）；
  - GPU-PV/多适配器下 `DuplicateOutput` 返回 `E_INVALIDARG` 的案例（Sunshine/Zako issue）。
- 【不确定】25H2（build 26200）：本次检索只看到 25H2 作为 Chromium issue 的环境出现，未发现针对 DDA/WGC 的专门破坏性变更公告；**结论：24H2 是有明确捕获回归的版本，25H2 需真机验证**。
- 【推断】产品应在 Win10 22H2 / Win11 23H2 / 24H2 / 25H2 各做一轮捕获矩阵回归，并在运行时按 build 选择 DDA/WGC/直传。

### 4.6 其它

- DDA 每会话 4 个 duplication 进程上限；单进程单输出单 duplication；多显示器必须逐输出抓、自己拼接/同步。
- DuplicateOutput1 需 PMv2 DPI；DPI 不感知的进程也可能遇到坐标/尺寸问题。
- 空闲 IDD 被电源门控会导致 duplication 失效/随机冻结（需 `SetThreadExecutionState(ES_CONTINUOUS|ES_DISPLAY_REQUIRED)` 保活）。
  <https://git.unom.io/unom/punktfunk/commit/bd1044a23e9cdcea7eef0e00b7faf30f0be896cf.patch>
- IddCx 只在桌面变化时出帧：静止画面时会长时间 `E_PENDING`，viewer 必须持续重绘最后一帧；驱动侧可利用「无新帧时继续用旧 surface 重编码」。
  <https://chromium.googlesource.com/chromium/src/+/main/third_party/win_virtual_display/driver/SwapChainProcessor.cpp>
- UMDF IddCx 驱动的安装坑（INF `UmdfExtensions` 位置、`UpperFilters=IndirectKmd`、硬件 ID、DACL 含 NetworkService、Win10 缺 wudfrd.inf 等）见 RemoteIdd 实录，可作为驱动工程 checklist。
  <https://github.com/openstreamco/openstreammultiseat/blob/ee373aebe4bb782bf74b379fbaeaa9afc3e539f5/Native/RemoteIdd/GUIA.md>

---

## 5. 现成「虚拟显示器 viewer」项目清单与可复用性

> 检索到的项目里，**没有**发现「用 Magnification/DWM 缩略图把虚拟屏镜像到一个窗口」的成熟项目；社区事实标准是两条：
> (a) 虚拟显示驱动 + 现有捕获栈（OBS/Sunshine 的 DDA/WGC）；
> (b) 虚拟显示驱动直接把帧共享给宿主进程（RemoteIdd/Rubylight/LuminalVGD/Zako）。

| 项目 | 路径 | 是否可复用 | 备注 |
|---|---|---|---|
| VirtualDrivers/Virtual-Display-Driver (MttVDD) | 驱动（A 的源） | 驱动可复用（MIT）；viewer 需自写 | 官方 IDD 示例衍生；自述可配合 OBS/Sunshine |
| SudoMaker/SudoVDA | 驱动（A 的源） | 驱动可复用（fork） | punktfunk/Apollo 用它做虚拟屏 |
| rustdesk/idd | 驱动（B 类，内部用） | 可参考驱动与共享内存管线 | RustDesk 用它做远程虚拟屏 |
| openstreamco/openstreammultiseat `RemoteIdd` | **B 完整参考** | 高：共享纹理+keyed mutex+seqlock+事件+DACL+性能数据 | RDP 席位场景；consumer 以 SYSTEM 打开 |
| RamazanKara/Rubylight `rubylight-vdisplay`+`idd-push` | **B 完整开源实现** | 最高：驱动+host 全开源；keyed-mutex ring 与 GPU fence ring 双路径；含 HDR 光标细节 | Rust/WDK；2026 活跃 |
| NortheBridge/LuminalVGD | B（HDR） | 高：HDR10 FP16、D3D12 fence 直传 | per-client 虚拟屏 |
| AlkaidLab/foundation-sunshine + ZakoVDD | A+B 混合 | 思路可借鉴（capture=vdd 零拷贝借帧） | 驱动闭源 |
| Nonary/Vibepollo、Vibeshine + libvirtualdisplay | A+B | 行为参考（虚拟屏优先捕获、swapchain 恢复） | 驱动包不开源 |
| Chromium third_party/win_virtual_display | B | 可借鉴 swapchain 处理 | 浏览器内置 |
| Looking Glass / KVMFR | B（跨机共享内存） | 可借鉴共享内存/帧同步协议 | 不是 Windows 本机方案 |
| Microsoft Windows-driver-samples `video/IndirectDisplay` | 驱动样板 | 可作起点 | 官方 |

**可复用性判断**：【推断】若团队要最快出「窗口镜像虚拟屏」的 demo，`WGC + WinUI3/D3D11` 一周内可出；若要产品级延迟与光标/HDR 可控，直接以 **Rubylight/RemoteIdd 的共享纹理 ring 协议**为蓝本自研驱动，比从零设计省 2–4 周。

---

## 6. 建议路线（分阶段）

- **阶段 0（1–2 天）**：真机验证矩阵，先回答两个不确定点：
  1) 目标机器上 WGC `CreateCaptureItemForMonitor` 能否抓到 IddCx 虚拟屏（Win10 22H2 / Win11 23H2 / 24H2 / 25H2 各一次）；
  2) DDA 对该虚拟屏输出是成功还是返回 `DXGI_ERROR_UNSUPPORTED`/`E_INVALIDARG`（枚举所有输出、建 PMv2 线程、强 EXTEND 后重试）。
- **阶段 1（MVP，1–2 周）**：WGC 版 viewer（D3D11 flip swapchain + 无边框窗口 + 光标开关 + 帧率/延迟 QPC 打点 + ACCESS_LOST/项丢失自动重建）。
- **阶段 2（产品化，4–8 周+）**：自研 IddCx 驱动（MttVDD/SudoVDA 或官方示例为底座）+ 共享 NT-handle 纹理 ring + 伴生服务 + flip-model/DComp 窗口；实现光标策略、HDR/FP16（可选）、swapchain 恢复、多会话 DACL。
- **阶段 3**：延迟标定（QPC 埋点：驱动 acquire/Publish、consumer 收帧、Present、scanout；高速相机对拍），按 1080p60/4K60 给出 SLA；24H2/25H2 回归。

---

## 7. 证据 URL 汇总

**微软官方文档**
- Desktop Duplication API 概述（格式/脏矩形/光标/旋转）：<https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/desktop-dup-api>
- `IDXGIOutput1::DuplicateOutput` 返回值：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgioutput1-duplicateoutput>
- `IDXGIOutput5::DuplicateOutput1`：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_5/nf-dxgi1_5-idxgioutput5-duplicateoutput1>
- WGC 屏幕捕获指南（HDR/帧池/QPC）：<https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture>
- WGC 光标开关：<https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.iscursorcaptureenabled>
- WGC 边框/授权：<https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.isborderrequired>
- WGC 初版/Interop 版本：<https://blogs.windows.com/windowsdeveloper/2019/09/16/new-ways-to-do-screen-capture/>
- Magnification API 概述（光标/过滤器/WOW64）：<https://learn.microsoft.com/en-us/windows/win32/winauto/magapi/magapi-intro>
- `MagSetWindowSource`：<https://learn.microsoft.com/en-us/windows/win32/api/magnification/nf-magnification-magsetwindowsource>
- `DwmRegisterThumbnail`：<https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/nf-dwmapi-dwmregisterthumbnail>
- `PrintWindow`：<https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-printwindow>
- DXGI flip model：<https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/dxgi-flip-model>
- `DXGI_SWAP_CHAIN_FLAG`（ALLOW_TEARING/DISPLAY_ONLY）：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ne-dxgi-dxgi_swap_chain_flag>
- 低延迟 swapchain（DXGI 1.3）：<https://learn.microsoft.com/en-us/windows/uwp/gaming/reduce-latency-with-dxgi-1-3-swap-chains>
- independent/direct flip 术语：<https://learn.microsoft.com/en-us/windows/win32/comp_swapchain/comp-swapchain-glossary>
- `IDXGIResource1::CreateSharedHandle`：<https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_2/nf-dxgi1_2-idxgiresource1-createsharedhandle>
- D3D12 跨适配器共享堆：<https://learn.microsoft.com/en-us/windows/win32/direct3d12/shared-heaps>
- IddCx `EVT_IDD_CX_MONITOR_ASSIGN_SWAPCHAIN`：<https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nc-iddcx-evt_idd_cx_monitor_assign_swapchain>
- IddCx `IddCxSwapChainReleaseAndAcquireBuffer`（FP16 用 2 版本）：<https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nf-iddcx-iddcxswapchainreleaseandacquirebuffer>
- IddCx `IDDCX_METADATA.pSurface` 是 IDXGIResource：<https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/ns-iddcx-iddcx_metadata>
- IddCx 硬件光标默认关闭/软件光标默认开启：<https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nf-iddcx-iddcxmonitorsetuphardwarecursor>
- IddCx `IddCxAdapterSetRenderAdapter`：<https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/iddcx/nf-iddcx-iddcxadaptersetrenderadapter>
- `SetWindowDisplayAffinity`（WDA_EXCLUDEFROMCAPTURE）：<https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setwindowdisplayaffinity>
- 24H2 `CreateForMonitor` 回归（Q&A）：<https://learn.microsoft.com/en-us/answers/questions/5772548/igraphicscaptureiteminterop-createformonitor-fails>
- 24H2 受保护 DComp swapchain 捕获变黑（Q&A）：<https://learn.microsoft.com/en-us/answers/questions/5548731/directcomposition-hw-protected-swap-chain-capture>

**社区/开源证据**
- FreeRDP shadow DXGI 源码（间接显示输出永久拒绝 DDA）：<https://pub.freerdp.com/api/win__dxgi_8c_source.html>、<https://github.com/FreeRDP/FreeRDP/blob/master/server/shadow/Win/win_dxgi.c>
- punktfunk：强 EXTEND 拓扑修 IddCx 被 CLONE 后无帧：<https://git.unom.io/unom/punktfunk/commit/c4a8b465d9fa6b7594be39a5ed3530a3e83d6e5d.patch>
- punktfunk：DuplicateOutput1 需 PMv2 DPI；空闲 IDD 电源门控使 duplication 失效：<https://git.unom.io/unom/punktfunk/commit/bd1044a23e9cdcea7eef0e00b7faf30f0be896cf.patch>
- RemoteIdd（IddCx→共享纹理 ring→Sunshine）与实测延迟：<https://github.com/openstreamco/openstreammultiseat/blob/ee373aebe4bb782bf74b379fbaeaa9afc3e539f5/Native/RemoteIdd/GUIA.md>
- Rubylight 虚拟显示驱动 README（ring + fence 传输/E_PENDING 策略）：<https://github.com/RamazanKara/Rubylight/blob/main/rust/drivers/rubylight-vdisplay/README.md>；性能：<https://github.com/RamazanKara/Rubylight/blob/v3.6.2/rust/PERFORMANCE.md>；发布记录（光标/HDR/恢复坑）：<https://github.com/RamazanKara/Rubylight/releases>
- LuminalVGD（HDR10/共享纹理 transport）：<https://github.com/NortheBridge/LuminalVGD>
- foundation-sunshine / ZakoVDD（capture=vdd 零拷贝借帧、GPU-PV 下 DDX 必失败）：<https://github.com/AlkaidLab/foundation-sunshine/issues/880>
- Apollo 虚拟屏与 DXGI 输出匹配：<https://github.com/ClassicOldSong/Apollo/issues/876>
- Chromium 24H2+ 强制 WGC、AVD 光标卡顿回归：<https://issues.chromium.org/issues/581090735>
- WebRTC Magnification 捕获器（多显示器放弃/低帧备胎）：<https://sources.debian.org/src/qtwebengine-opensource-src/5.15.18%2Bdfsg-2~bpo12%2B1/src/3rdparty/chromium/third_party/webrtc/modules/desktop_capture/win/screen_capturer_win_magnifier.cc>
- WebRTC WGC 实现的 API 规避注释：<https://searchfox.org/firefox-main/rev/7d1680b9a0d4a02087c52c3a9f050e88df389eae/third_party/libwebrtc/modules/desktop_capture/win/wgc_capturer_win.cc>
- D3D11 共享纹理跨 adapter 失败：<https://stackoverflow.com/questions/76833724/sharing-id3d11texture2d-between-processes-yields-invalid-argument-error>
- Raymond Chen：CAPTUREBLT 与光标闪烁：<https://learn.microsoft.com/el-gr/previous-versions/technet-magazine/dd392008(v=msdn.10)>
- WinUI3/WPF 呈现 CPU 对比：<https://qiita.com/tsubai/items/2e069c64693ffe0e87aa>
- DComp 下 Present(0,0)/(1,0) 被 vsync 限制的实测：<https://github.com/cwilliams5/Alt-Tabby/issues/177>
- VDD（MttVDD）：<https://github.com/virtualdrivers/virtual-display-driver>；SudoVDA：<https://github.com/SudoMaker/SudoVDA>

---

## 附录：仍不确定、需要真机验证的点

1. WGC `CreateCaptureItemForMonitor` 在目标版本/目标 IddCx 驱动上能否稳定抓到虚拟屏（24H2 有回归报告）。
2. DDA 在目标机器上对 IddCx 输出是成功还是永久拒绝（取决于 adapter/拓扑/OS build），以及「成功」时是否包含光标。
3. 目标 IddCx 驱动（自研或第三方）的默认坐标系/rotation/HDR 标志对捕获的影响。
4. 本机窗口在真实 GPU、IddCx 渲染在另一 adapter 时的最优跨适配器路径（D3D12 跨适配器堆 vs CPU 回读）实测延迟。
5. 24H2/25H2 上受保护内容与 WGC/DDA 的具体黑屏边界（HDCP、WDA、DComp protected）。
6. 25H2（build 26200）是否有未公开的捕获行为变化。
