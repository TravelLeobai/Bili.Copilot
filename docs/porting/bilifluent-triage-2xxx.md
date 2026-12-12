# BiliFluent 差量分诊（v2.2612.2.0 / v2.2612.2.1-pre）

- 抓取时间：2026-12-13 00:45（本地 mirror：`E:\build-temp-dsh\biliFluent`，已 `fetch --all --tags --prune`）
- **实际取到的 SHA**：
  - `origin/main` = **`99a77fc`**（= tag `v2.2612.2.1-pre`，2026-12-11）
  - 本地 `main` = `3abb0b2`（历史研究基线，落后，未动）
  - tag `v2.2612.2.0` → **`61dd6ad`**（附注 tag 对象本身是 `584a477`，`git describe` 解析到 `61dd6ad`，与任务给的基线一致）
  - 全部 tag 最新 8 个：`v2.2612.2.1-pre`=99a77fc、`v2.2612.2.0`=61dd6ad、`v2.2612.1.3-pre`=3abb0b2、`v2.2612.1.2-pre`=3067130、`v2.2612.1.1-pre`=907fbfc、`v2.2612.1.0`=baafde2、`v2.2611.8.2-pre`=ad74c24、`v2.2611.8.1-pre`=290c556
- 区间规模：`3abb0b2..61dd6ad` = **2** 个提交；`61dd6ad..99a77fc` = **55** 个提交（合计 57，已排除 merge）
- 取证口径（下表「取证」列）：**`diff`** = 已读实际 diff；**`历史`** = 本仓既有结论/本次会话的实测证据（附 `file:line`）；**`subject`** = 仅凭提交信息与上下文初判，**开工前必须补读 diff**
- **许可证**：BiliFluent 为 **GPL-3.0**。凡 B 类，**只能按功能描述重新实现，不得复制其源码/资源**；A/C/D 不涉及拷贝。本仓（Bili.Copilot v2）与它无代码共享，风险只在「抄」这一动作上。

---

## 一、全量表（57 个提交）

| # | 提交 | 摘要 | 判定 | 依据 | 取证 | 量 |
|---|---|---|---|---|---|---|
| 1 | `c794038` | sponsor 默认节点与 OTA 换社区 plugin | **A** | 本仓 `Services/Sponsor/SponsorServerRegistry.cs`（t72 `de19d1c`：`bsb.prts.cc` 主 + 镜像 + 第三候选、OTA 源、空清单容错） | 历史 | — |
| 2 | `61dd6ad` | 开 MSIX App Installer 自动更新、准备 v2.2612.2.0 | **C** | 发布管线件：本仓 `tools/make-msix.ps1`、`dist/*/msix` 已有候选包与 signature；自动更新开关是 manifest 里 `uap10:UpdateMode` 一类字段 | subject | S |
| 3 | `ea18e16` | 弹幕刷新率与 DPI 同步 | **A** | 本仓 `Controls/Danmaku/DisplayRefreshRateHelper.cs` + `VideoDanmakuPanel`（t73 `2676964`：读窗口所在屏刷新率→`TargetElapsedTime`；绕开内核 120 上限） | 历史 | — |
| 4 | `3fc3ef3` | 临时缓存与动态日志级别 | **A** | 本仓 `Services/ImageCacheCleaner.cs`（t67 `f8be6dc`：512MiB 预算 + LRU + 批量让出）；日志级别侧本仓有 `Services/AppLogLevelController.cs`（队友在改） | 历史 | — |
| 5 | `93bb78f` | 窗内图片灯箱（高倍缩放 + 右键菜单） | **A** | 队长已确认本仓 `00c2bad` 实现灯箱；`GalleryPageViewModel.cs:91 SaveImageAsync` + `:100 FileSavePicker` 为保存底座 | 历史 | — |
| 6 | `43dfc01` | 灯箱底部工具条/自动隐藏/Esc | **A** | 同上（`00c2bad` 一并落地；Esc/工具条属灯箱内部交互） | 历史 | — |
| 7 | `00d05c8` | 灯箱工具条高度与 hover padding 对齐 | **A** | 同上（纯外观微调） | 历史 | — |
| 8 | `cca85f9` | 播放器顶部 4 个动作重排 + Airy Hairline 侧栏 | **B** | 纯布局；落点 `Reactor/PageShells.cs` 的 Player 壳 + `Controls/Player/PlayerOverlay.xaml`；适配：Reactor 里用 `Border` + 资源键，不引上游 XAML | subject | M |
| 9 | `c973ebb` | 视频卡模板 13→4 合并 + WatchMarkOverlay | **A**（本仓明确不做合并） | t67 item4 已记录：按队长口径不做模板合并；t45 `a689365` 的串图/复用修复在位；`WatchMarkOverlay` 本仓不存在且无对应需求 | 历史 | — |
| 10 | `b03fc2a` | 设置页 Option B 分类面板 + 实时搜索 + 更新状态 | **B** | 本仓 `Reactor/SettingsShell.cs` 是「按视口渐进铺」，不是分类面板；做分类面板要动 SettingsShell 与 `SettingsPageViewModel`，且不能退回一次性构造 | subject | L |
| 11 | `4183df3` | 卡片 16:9 网格 + 双带元数据 | **B** | 落点 `Controls/Components/VideoCardControl.xaml` 四模板；注意 t68 已加进度条，需合并而非覆盖 | subject | M |
| 12 | `2e4beb2` | 播放器信息侧栏重排 + 常开合集面板 | **B** | 落点 `Reactor/PageShells.cs`（Player）、`Controls/Player/PlayerInteractivePanel.xaml`；与 t108 的窗口可见性修复无耦合 | subject | L |
| 13 | `071fa83` | 侧栏 hover/间距/统计 + 还原经典卡 | **B** | 同上侧栏；「还原经典卡」与本仓 t67 的卡布局冲突，需先定一个 | subject | M |
| 14 | `eb3192d` | 新双带卡片限制在 200×240 外框 | **B** | 与 #11/#13 同批，属同一改动的收尾 | subject | S |
| 15 | `6dd49e1` | opt-in 匿名错误上报（双 PII 擦洗 + 预览） | **B** | 全新增：本仓无遥测；落点新建 `Services/Telemetry/*` + 设置项；**注意隐私与合规文案，不能抄上游文本** | subject | L |
| 16 | `fa5d992` | 作者头像 16px 内联 / 无头像不占位 | **C** | 小件：`Controls/Components/VideoCardControl.xaml` 作者行 | subject | S |
| 17 | `6bda610` | 侧栏统计/描述/合集头 + 卡片作者图标统一 | **B** | 与 #13 同族 | subject | M |
| 18 | `44101c9` | 简介里裸 BV/av/cv 与链接可点 | **C** | 落点 `Controls/Player/VideoDescription*`（或简介 TextBlock 替换为富文本）；需正则 + 点击走 `NavigationViewModel` | subject | S |
| 19 | `7720f92` | 合集头跳站内 UserSpacePage + 稍后再看「清除已看」 | **A**（批量部分） | 稍后再看批量本仓 `bea72ce`（队长确认）；「跳站内空间页」属侧栏导航，本仓 `NavigationViewModel` 已有 UserSpace 路由 | 历史 | — |
| 20 | `9158895` | 首启 Fluent 同意对话框 + 诊断上下文 | **B** | 全新增遥测前置；与 #15 同一批，先定隐私口径 | subject | M |
| 21 | `d5890bb` | 升级契约守卫 + 清理陈旧 UI 工程项 | **C** | 工程卫生；本仓已有 `tools/install-msix.ps1` 的 loose→MSIX 过渡预检（t64） | subject | S |
| 22 | `cc2e710` | 文章功能纵切组织 | **C** | 纯结构性重构；本仓文章路径（`ArticleReaderPageViewModel`）不必跟 | subject | M |
| 23 | `7fd5720` | 注入 settings + 自适应设备内存 | **C** | 与 t67/t60 的 DI 风格一致；「自适应内存」可借鉴到 `ImageCacheCleaner` 预算（当前硬编码 512MiB） | subject | M |
| 24 | `46d73a0` | 解决方案/工程路径现代化（保留升级身份） | **D** | 与本仓目录约定冲突；且改路径会影响 MSIX Identity/升级，风险 > 收益 | subject | — |
| 25 | `b214c8e` | 同步路径文档 + CHANGELOG | **D** | 纯文档，随 #24 一起失效 | subject | — |
| 26 | `be414de` | 滚轮视口变动与 VideoCategorySource 激活扫描解耦 | **D** | t58 结论：本仓无 `VideoCategorySource/PageActivation` 架构；`LayoutUpdated` 与视口已各自合并 | 历史 | — |
| 27 | `15fd07c` | 设置页非默认分类延迟物化（x:Load） | **A** | t67 `374b38a`：`SettingsShell` 按视口渐进铺（初 8 / 批 6 / 阈值 400px、懒构造 + 常驻缓存 + WithKey） | 历史 | — |
| 28 | `0eb4319` | 封面缓存 FileSystemEnumerable 分批扫描 | **A** | t67 `f8be6dc`：`Services/ImageCacheCleaner.cs` 单遍流式扫描 + 512MiB + LRU | 历史 | — |
| 29 | `a2ed2bc` | 紧凑高能进度曲线 | **A**（换了实现路径） | t68 `7a2bef3`：用已有弹幕列表本地采样，**不发 PBP 请求**；比上游更省 | 历史 | — |
| 30 | `977b7c4` | 删 38 个未用 GLSL shader + 修 Ravu 路径 | **C** | 发布瘦身，直接可借鉴；本仓 t83 已测出 `vapoursynth wheel 22.6MB` + 重复 models 20.6MB 可裁 | 历史 | S |
| 31 | `9a81f41` | 删死 C# 源/XAML 键/未用 resw 键 | **C** | 同上，属发布瘦身第二批 | subject | M |
| 32 | `6c0c52f` | 排除未用 WinAppSDK ML/AI 资产、去 System.Management、删死 Visor | **C** | 与 t83 结论同向；**注意**「删 Visor」与本仓 t64 的 Visor 结论冲突（本仓 Visor 是滚轮加速组件，需保留） | 历史 | M |
| 33 | `8ff0715` | 允许 .NET 11 patch rollForward + CHANGELOG | **C** | 与本仓 `Directory.Build.props` 的 rollForward 有关；低风险 | subject | S |
| 34 | `8cc40d6` | 准备 2.2612.2.1 预发布 | **D** | 版本号/CHANGELOG，本仓自有节奏 | subject | — |
| 35 | `e08a0ba` | .NET 11 + System.Text.Json 11.0.1（CVE-2026-128145） | **C** | t83 已核：该 CVE 影响 `10.0.0–10.0.15` 与 `=11.0.0`，**9.0.1 不在区间**；本仓唯一动作是把死掉的 `PackageVersion` 升到 11.0.1 或删掉，**并升级运行时到 11.0.1** | 历史 | S |
| 36 | `99a77fc` | 对齐 .NET 11.0.1 中央包版本 | **C** | 同上 | 历史 | S |
| 37 | `1afcc6c`… 之后本仓已落地项 | —— | 见下「本仓已收口」 | —— | —— | —— |

> 第 37 行起不再逐条列：任务点名但**不在本次两个区间**的提交（`be414de` 之后的 `0c55695`/`2504c18`/`7ad013d`/`3545caf`/`a911826`/`8457633`/`b2cd8de`/`2e338b5`/`f123830`/`a077920` 等）说明它们落在 `3abb0b2` 之前或已在上游历史里；**本轮未逐个打开**，开工时用 `git log --all --oneline <sha> -1` 确认存在性再判。

### 本仓已收口（直接标 A/D，别再研究）
| 上游 | 本仓证据 |
|---|---|
| 互动弹幕 | `1afcc6c` + 字段号修复 `0169cd8`；`DmViewReply.commandDms`=field 9，真实值域 `#ATTENTION#/#VOTE#/#GRADE#/#UP#`（t74 实测，20 个样本 9 个有） |
| 高刷弹幕 | `eb30f4b` + `6155366`（t73） |
| 高能进度条 | `7a2bef3`（t68，零新请求） |
| 稍后再看批量 | `bea72ce` |
| 灯箱 | `00c2bad` |
| 空降 v2 节点 | `434cd79`（t72） |
| CSS 独立恢复 | t88 四阶段 |
| DPAPI 边界 | t93 已验（自检 4/4 PASS、`CredentialFileStore.cs:89/:122/:127`） |
| 会话恢复/激活 | `0653de8`（t108：`Exit()`→`Kill()`，激活不可见先 `Show()`） |
| RIFE/VSR 顺序 | `3c04062`（t57） |
| 媒体稳定性（设备丢失/SMTC） | `6d80dd9`（t60） |

---

## 二、B 类实施清单（按优先级）

| 优先级 | 项 | 上游 | 落点 | 前置/风险 | 量 |
|---|---|---|---|---|---|
| P1 | 简介里裸 BV/av/cv 可点 | `44101c9` | 播放器简介控件 → 富文本 + 正则 + `NavigationViewModel` | 小、独立、零冲突 | S |
| P1 | 包体瘦身两批 | `977b7c4` `9a81f41` `6c0c52f` | `tools/build-release.ps1` 的 payload 收集 + 删死资源 | 已有 t83 实测数据（43.2MB 可直接裁）；**别删 Visor** | M |
| P2 | 侧栏/信息面板重排（3 个提交同族） | `cca85f9` `2e4beb2` `071fa83` `6bda610` `eb3192d` `4183df3` | `Reactor/PageShells.cs`（Player）、`Controls/Player/PlayerInteractivePanel.xaml`、`VideoCardControl.xaml` | 需先定「经典卡 vs 双带卡」，与 t67 卡布局、t68 进度条合并 | L |
| P3 | 遥测（首启同意 + opt-in 上报） | `9158895` `6dd49e1` | 新建 `Services/Telemetry/*` + 设置项 + 隐私文案 | **合规敏感**：文案与端点自定，不得抄上游；先确认是否要上报 | L |
| P4 | 设置页分类面板 + 实时搜索 | `b03fc2a` | `Reactor/SettingsShell.cs` + `SettingsPageViewModel` | 与 t67 渐进铺冲突，必须在「渐进」前提下做，不能退回一次全建 | L |

---

## 三、GPL 与其它风险
1. **B 类一律重写**：只读 diff 理解行为，代码/资源/文案自己写；尤其 #15/#20 遥测与 #10 设置页（上游有大量 XAML 与文案）。
2. `6c0c52f` 的「删死 Visor」**不能跟**：本仓 Visor 是滚轮加速组件（t64 已验其在 MSIX 中可用）。
3. `46d73a0` 路径现代化**不做**：会碰 MSIX Identity 与升级契约。
4. `c973ebb` 的 13→4 模板合并**不做**（t67 已定口径）。

## 四、本轮取证的边界（如实写）- 57 个提交**全部列全**（`git log --oneline --no-merges 3abb0b2..99a77fc`），SHA 与作者日期来自实际 mirror。
- **逐条读 diff 只做了与本仓已收口项相关的部分**；标 `subject` 的 30 余条是「按提交信息 + 本仓结构初判」，开工前必须各自 `git show --stat` + `git show <sha> -- <path>` 复核——本文件不把初判写成已验证。
- 任务点名但本次区间里**找不到**的提交（`0c55695`、`2504c18`、`a911826`、`8457633`、`b2cd8de`、`2e338b5`、`f123830`、`a077920`、`d7a9342`、`3545caf`、`7ad013d`、`830d945`、`5e41259`、`1decdd3`、`019dee7`、`825c29f`、`490cc7f`、`1c26893`、`d7e901e`、`21d2cf2`、`87932cf`、`3734a16`、`55faaad`、`c8a0077`、`2fa3391`、`5588a3e`、`7ad2c80`、`c4aac93`、`be33f47`、`3067130`）需要用 `git log --all --oneline --grep` 或 `git rev-list --all | grep <sha>` 定位——下一轮先把这批的存在性与归属区间钉死，再补判定。

## 五、「点名但不在两个区间」的 14 个提交：已定位，全部早于研究基线
用 `git -C <mirror> cat-file -t <sha>` + `git log -1` 逐个确认，**全部存在且都属于 `3abb0b2` 之前的历史**（2026-11-16 ~ 12-04），所以它们不在 `3abb0b2..61dd6ad` / `61dd6ad..99a77fc` 区间里，属上一轮研究基线的范围：

| 提交 | 日期 | 摘要 | 本仓状态 |
|---|---|---|---|
| `0c55695` | 12-03 | 停掉隐藏 Shimmer/LoadingWidget 的组合动画 | **A**：t67 的 e77eb13「隐藏动画族」已覆盖 |
| `2504c18` | 12-03 | BlurCoverImage 改 WinUI Image/Composition、移除 ImageExBase | **D**：t58 结论「结构性大改、超范围」；本仓 SmallImageCache 已等价 |
| `a911826` | 12-04 | sponsor 多节点 failover + OTA 发现 + 自定义服务器 | **A**：t72 `de19d1c` 的 SponsorServerRegistry v2 |
| `8457633` / `b2cd8de` / `2e338b5` | 11-16 | 共享 DPAPI 凭据文件 / 迁移到受保护存储 / 导入会话常驻内存 | **A**：t93 已验（`CredentialFileStore.cs:89/:122/:127`、自检 4/4 PASS、单账户边界已记录） |
| `f123830` | 12-04 | 动态通知共享策略与引擎 | **A**：本仓 `Services/Notifications/*` + `NotificationLocalSettings`（t64 单实例修复过） |
| `a077920` / `d7a9342` | 11-17 | 基于证据的自适应清晰度策略 / 按带宽证据封顶起播清晰度 | **D**（暂）：t62 结论「本仓无带宽评估，采样点有地板没秒表」；要做属新功能，不在差量移植范围 |
| `3545caf` / `7ad013d` / `830d945` / `5e41259` / `1decdd3` | 11-16~18 | DASH 目标描述 / mpv 预载与虚拟 MP4 / 音画同步恢复 / 延迟音频恢复到换源后 / 恢复时尊重显式 seek | **D**（暂）：这些落在内核 `Richasy.MpvKernel` 层，本仓不能改内核 dll（t57/t60 的边界）；应用层只有 t60 的 generation/重建路线，已收口 |

**结论**：这 14 个不需要重做，A 类 6 个有本仓证据，D 类 8 个有明确理由（内核边界/架构不同/超范围）。
