# 验证记录 · 2026-12-13

环境：Windows 11 23H2 (22631.6199) / i9-13900KF / 80GB / NVIDIA GTX 1070（驱动 32.0.15.6094）
物理显示器：DISPLAY2 1920×1080 @ (0,0) 主屏 + DISPLAY1 1920×1080 @ (1920,0)
虚拟显示器：MttVDD 26.12.3（IddCx 间接显示驱动，MIT，SignPath 签名），1920×1080 @ (3840,0)，软件光标

## 1. 环境与工具链

- .NET 9.0.318 SDK；NuGet 可用
- VS 2022 Enterprise；Windows SDK 22621/26100；未装 WDK（本项目不写驱动，不需要）
- 现有虚拟屏先例：ToDesk 5.3.4 自带 `tdIdd`（IddCx 1.2，微软 WHCP 签名）——证明本机可跑 IddCx 驱动
- 当前会话非管理员；驱动安装通过 `Start-Process -Verb RunAs` 弹 UAC 完成

## 2. 采集管线验证（物理屏）

命令：`Screenception.Probe --check-dda`

```
[DDA-OK] \\.\DISPLAY2 1920x1080 -> duplication ok
[DDA-OK] \\.\DISPLAY1 1920x1080 -> duplication ok
```

`--probe 0 --seconds 3`：`texture=1920x1080 B8G8R8A8_UNorm`，acquire avg 6.14ms，frameAge 0.1ms。

## 3. viewer 显示验证（物理屏 → 物理屏）

命令：`Screenception.exe --viewer 0 --on \\.\DISPLAY1 --fullscreen --auto-exit 8`

```
DDA 创建成功: [0] \\.\DISPLAY2 1920x1080 @(0,0) PRIMARY
窗口 1920x1080 @ (1920,0), swapchain 已创建
frames=467 timeouts=41 guard=False exitCode=0
fps ≈ 57.8（稳定）
```

证据：`docs/evidence/viewer-display2-on-display1.png`（左右两半内容一致 = 右半是左半的镜像）

## 4. 套娃守卫验证（物理屏）

命令：`Screenception.exe --self-test 0 --auto-exit 8`（窗口放在被捕获的同一块屏上）

```
窗口 1920x1080 @ (0,0), swapchain 已创建
[WARN] GUARD_TRIGGERED: viewer 窗口与捕获输出在同一块显示器上，已停止捕获（自环/套娃）
窗口关闭 frames=30 timeouts=7 guard=True exitCode=0
```

约 0.5 秒（30 帧）内触发并停止。

## 5. 虚拟显示驱动安装

- 驱动包：MttVDD 26.12.3 `VirtualDisplayDriver-x64.Driver.Only.zip`（189KB，INF `UmdfExtensions = IddCx0102`，兼容 IddCx 1.10）
- 安装：`pnputil /add-driver /install` + `nefconc install MttVDD.inf Root\MttVDD`
- 结果：`Virtual Display Driver` ROOT\DISPLAY\0001 Status OK；显示器 `Generic Monitor (VDD by MTT)` Status OK
- 配置：`C:\VirtualDisplayDriver\vdd_settings.xml`（1 屏 / 1080p60 / 软件光标 / 日志开启）

安装日志：`tools/vdd/install.log`

## 6. 虚拟屏捕获（关键验证）

```
DXGI outputs: 3
  [0] \\.\DISPLAY2 ... NVIDIA GeForce GTX 1070
  [1] \\.\DISPLAY1 ... NVIDIA GeForce GTX 1070
  [2] \\.\DISPLAY8 1920x1080 @(3840,0) | monitor=0x61801F18 | NVIDIA GeForce GTX 1070

[DDA-OK] \\.\DISPLAY8 1920x1080 -> duplication ok
```

**结论：DDA 对 IddCx 虚拟输出在本机可用。**（预研阶段最大不确定点解除；仍保留 WGC 回退设计）

## 7. 端到端：虚拟屏 → 窗口 → 拖窗口进去

命令：viewer 捕获 output 2（DISPLAY8），全屏显示在 DISPLAY1；随后把演示窗口从 (220,160) 移到 (3960,160)

```
demo hwnd=1226447802
before rect=(220,160,1080,640)
moved=True after rect=(3960,160,4820,640) (virtual area starts at x=3840)
viewer exit=0  guard=False
```

证据：`docs/evidence/FINAL2-virtual-screen-in-window.png`
（左半物理屏没有那个窗口；右半 viewer 里能看到蓝色 "VIRTUAL-SCREEN TEST WINDOW"）

## 8. 套娃守卫验证（虚拟屏）

命令：`Screenception.exe --self-test 2 --auto-exit 8`

```
[WARN] GUARD_TRIGGERED ... 已停止捕获（自环/套娃）
窗口关闭 frames=30 timeouts=1 guard=True exitCode=0
```

## 9. 帧率说明

- 虚拟屏空闲时 DDA 每帧超时是正常的：DWM 仅在内容变化时出帧（`frames=2..47 / timeouts=57..664`）
- 有变化时帧间 acquire ~15ms、frameAge ~0.1ms，画面立即更新
- 物理屏镜像测试（持续有变化）稳定 57.8 FPS

## 10. 踩坑清单

| 问题 | 处理 |
|---|---|
| Vortice.Windows 元包在 NuGet 不可用 | 改用 Vortice.Direct3D11 / DXGI / Mathematics 分装包 |
| `D3D11CreateDevice` 出参顺序 | 反射 ApiDump 后确认 `device → featureLevel → context` |
| `IDXGISwapChain.GetBuffer` | 用泛型 `GetBuffer<T>(0)` |
| Windows PowerShell 5.1 无 `Start-Transcript -LiteralPath` | 改用 `-Path` |
| .ps1 含中文被按 ANSI 读取导致解析错误 | 演示脚本改纯 ASCII（工具脚本注释不影响） |
| Notepad/CMD 的 `MainWindowHandle` 为 0 | 用 EnumWindows 按标题找窗口 |
| UAC 第一次安装因脚本报错静默退出 | 修复脚本后重试，成功 |

## 11. 窗口模式 + 缩放渲染（2026-12-13 02:30~02:32）

命令：`Screenception.exe --viewer 1 --rect 120,60,1000,700`

- 窗口客户区 984×661（窗口 1000×700），虚拟屏 16:9 画面按比例 **letterbox**
- 用 `MoveWindow` 把窗口改成 1500×500 → 触发 `ResizeBuffers`（客户区 1484×461），画面自动变 **pillarbox**，比例保持
- 证据：`docs/evidence/windowed-final.png`、`docs/evidence/windowed-final-resized.png`
- 日志：`docs/evidence/windowed-viewer.log`（`窗口缩放 → 1484x461`）

## 12. 渲染修正记录（黑屏 → 正确画面）

| 问题 | 现象 | 修复 |
|---|---|---|
| 全屏三角形绕序 | 整个窗口纯黑 | D3D11 默认剔除背面；加 `RasterizerDescription { CullMode = None }` |
| UV 的 Y 轴 | 画面上下颠倒 | `o.uv = float2(uv.x, 1.0 - uv.y)`（NDC y 向上 / 纹理 y 向下） |
| 单三角形缩放 | 右上角黑楔形 | 改用四边形 + `TriangleStrip` + `Draw(4,0)` |
| 光标 | viewer 里看不到指针 | DDA 对 pointer-only 更新不出帧；下一步用 `GetFramePointerShape` 自绘（待办） |

## 13. 演示窗口（留在屏幕上）

- `Screenception.exe --viewer 1 --rect 120,60,1000,700`：普通窗口，显示虚拟屏画面，可拖动/缩放，Esc 关闭
- 虚拟屏上有一个蓝色演示窗口 `VIRTUAL-SCREEN TEST WINDOW`（`tools/demo-window.ps1`）
- 虚拟屏当前在 `\\.\DISPLAY8` @ (1920,0)（物理副屏被断开后拓扑变了，索引以 `Probe --list` 为准）


## 14. 无边框窗口任意位置拖动（2026-12-13 02:48）

- 实现：`ViewerForm.WndProc` 在 `_settings.Borderless && !_isFullscreen` 时，对 `WM_NCHITTEST` 的 `HTCLIENT`(1) 返回 `HTCAPTION`(2)
- 验证：无边框模式下对窗口 4 个位置（中心、左上、右下、顶部）发送 `WM_NCHITTEST`，返回值全部为 **2 (HTCAPTION)**；非无边框模式保持 HTCLIENT
- 注：HTCAPTION 行为下双击无边框窗口会最大化（系统默认），如需可禁用

## 15. 输入转发 + 禁止拖入自身屏幕（2026-12-13 02:58）

- 去掉无边框"任意处拖动"（WM_NCHITTEST→HTCAPTION）行为
- 窗口内鼠标按下（左/中/右）→ 按 letterbox 反推出虚拟屏桌面坐标 → SendInput 绝对坐标移动 + 按键（物理按住则只注入按下，松开由系统自然传递）
- 防套娃：窗口与它显示的屏幕有重叠时，不转发
- 窗口弹回：WM_MOVING + OnLocationChanged 双重钳制，窗口绝不允许与它显示的虚拟屏重叠，效果类似"拖到屏幕边缘不能再拖"
- 验证：
  - 输入转发日志 `输入转发: (500,400) -> 屏幕(2420,413)`，且 `GetCursorPos` 返回 `(2420,413)`（已在虚拟屏区域）
  - 程序化移动窗口到 (2500,300) 后被弹回 `L=920`
