# 驱动选型预研：是否换掉 MttVDD

结论：**换驱动更靠谱**（对"单屏插拔 + 多应用共存 + 关闭/崩溃释放"这个诉求而言）。
首选 **SudoVDA**，备选 **Parsec VDD**；MttVDD 保留为"功能最全但不适合共存"的参考。

## 1. 为什么当前的 MttVDD 不适合

- 控制模型是 **全局 count**（XML / 控制通道），没有"单显示器 plug/unplug"IOCTL；
- 多应用共用同一驱动时，数量/分辨率/EDID 都是最后写入者赢；
- 释放只能"禁用整个适配器"（会波及其他应用）或"逐显示器 detach"（我们还没修通）；
- 结论：MttVDD 适合**独占式**使用，不适合"我们自己创建/销毁自己的那一块"。

## 2. 候选对比

| 驱动 | IddCx | 签名 | 单屏插拔 | HDR | 硬件光标 | 控制方式 | 许可/打包 | 维护 |
|---|---|---|---|---|---|---|---|---|
| **SudoVDA**（SudoMaker） | 1.10 | 项目证书 | ✅ IOCTL | ✅ 24H2 | ✅ | IOCTL + 注册表 | 开源（MIT，需核实） | 活跃 |
| **Parsec VDD**（parsec-vdd） | 1.9 | Parsec 官方签名 | ✅ IOCTL（≤16/适配器）+ 需 ping 保活 | ❌ | ✅ 有限 | IOCTL/注册表 | 驱动二进制属 Parsec，**不可随意打包** | 成熟稳定 |
| **MttVDD**（当前） | 1.11 | SignPath | ❌ 仅全局 count | ✅ 10/12bit | ✅ | XML + 命名管道 | MIT，可打包 | 活跃 |
| **RustDeskIddDriver** | 1.2/1.4 | 仅测试签名 | ✅ IOCTL | ❌ | ❌（双光标） | IOCTL | MS-PL，可打包但需自签 | 小、停更风险 |
| **ZakoDisplay / Foundation Sunshine** | 1.10 | 测试证书 | ✅ IOCTL/XML | ✅ | ✅ | IOCTL | 需自签 | 活跃 |
| **virtual-display-rs** | 1.4 | 项目证书 | ✅ pipe JSON | ❌ | — | JSON over pipe | 开源 | 一般 |
| **usbmmidd**（Amyuni） | 非 IddCx | 旧模型 | — | ❌ | — | CLI | 商业许可 | 淘汰 |

## 3. 推荐方案

### 首选：SudoVDA
- IddCx 1.10（正好匹配 Win11 23H2 的上限），HDR、硬件光标、IOCTL 单屏插拔都具备；
- 控制接口是文档化 IOCTL，用户态可直接 `DeviceIoControl` 调 `plug/unplug`；
- 风险：项目签名证书与具体许可条款需核实（能否随我们的 app 分发）；代码复杂度中等。

### 备选：Parsec VDD
- 最成熟、大量串流软件在用，IOCTL API 简单（VddInit/VddPlugIn/VddPlugOut/VddPing）；
- **注意**：驱动二进制属于 Parsec，打包分发有法律风险（只能要求用户装 Parsec 或用其官方包）；
- 需要 keep-alive ping，否则约 1 秒自动拔屏（这反而天然解决了"崩溃释放"）；
- 无 HDR。

### 保留 MttVDD 的条件
仅当"不需要多应用共存、也不需要关闭时释放"时继续用；或者我们接受"只做逐显示器 detach"的折中（创建侧仍是全局 count）。

## 4. 换驱动后我们的收益

- 创建：`PlugIn` 得到自己的显示器 handle——**所有权天然明确**；
- 释放：`PlugOut` 只拔自己那块，其他应用/其他显示器不受影响（正常退出、看门狗崩溃兜底都一样安全）；
- 看门狗：只要持有所属 handle，进程死了也只是"我们这块没拔"，配一个独立看门狗（或驱动 keep-alive）即可兜底；
- 分辨率联动：只改自己那块屏，不会打断别人的推流；
- 不再需要 `disable-device` 这种全局破坏性操作。

## 5. 需要验证的点（下一轮 PoC）

1. 本机（Win11 23H2 / GTX 1070）安装 SudoVDA / Parsec VDD，验证 `PlugIn ×2` 后桌面出现两块独立虚拟屏；
2. 用我们的 DDA 捕获其中一块，确认可抓（IddCx 输出同理）；
3. 并存测试：两块虚拟屏 + MttVDD/ToDesk 虚拟屏 + 两块物理屏，各自插拔互不影响；
4. 崩溃测试：进程强杀后，另一块虚拟屏是否完全不受影响（对照当前 MttVDD 的 disable-device 会全灭）；
5. 核实 SudoVDA 许可证/签名分发条款，以及 Parsec 驱动的分发限制；
6. 评估迁移成本：控制层换 IOCTL（约 1~3 天）、其余捕获/渲染/UI 不变。

## 6. 结论

**"换驱动"比"在 MttVDD 上继续打补丁"更符合你的需求**，尤其是"我们创建的 monitor 我们自己销毁、不动其他"这条。
代价是一次控制层迁移 + PoC 验证（约 2~5 天）。若 PoC 通过，建议正式切换到 SudoVDA（或 Parsec VDD 视许可而定）。
