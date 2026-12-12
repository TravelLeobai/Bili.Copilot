# BiliFluent 基线盘点（2026-12-12）

- 上游：<https://github.com/Better-Native-APPs/BiliFluent>（本地只读克隆 `E:\build-temp-dsh\bilifluent`）
- 本仓：`E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`（`master`）
- 许可证：两仓同为 **GPL-3.0**。本文件是来源台账：只记录机制与结论，**不搬运代码文本**。
- 抓取动作：`git fetch --all --tags --prune`（2026-12-12 执行，exit 0）

## 1. 抓取结果

| 引用 | 实际 commit | 说明 |
|---|---|---|
| `origin/main` | **`99a77fc`** | 最新 main HEAD |
| `origin/dev` | 不存在 | 上游只有 `main` 一个远端分支 |
| `v2.2612.2.0` | **`61dd6ad`** | 与预期一致 |
| `v2.2612.2.1-pre` | **`99a77fc`** | 与预期一致，等于 main HEAD |
| `v2.2612.1.3-pre` | `3abb0b2` | 本次对比基线 |
| 其它新标签 | `v2.2612.1.0` / `v2.2612.1.1-pre` / `v2.2612.1.2-pre` / 更早若干 | 均在基线之前或本次 fetch 前已有 |

本次 fetch 新增：`3abb0b2..99a77fc`（**57 个提交**）+ 两个新标签。

## 2. 全量提交清单（57 条，分类）

分类口径：功能 / 性能 / 稳定性 / 依赖 / 文档。`merge:` 行是 lane 合并点，归入其主题。

### 2.1 依赖（2）

| commit | 主题 | 要点 |
|---|---|---|
| `e08a0ba` | 依赖 | .NET 11 runtime/SDK + `System.Text.Json` 升到 11.0.1（**CVE-2026-128145**） |
| `99a77fc` | 依赖 | 对齐 .NET 11.0.1 中央包版本（`Microsoft.Bcl.AsyncInterfaces`、`System.*`、`Extensions.*`） |

### 2.2 发布工程 / 打包瘦身（9）

| commit | 要点 |
|---|---|
| `8cc40d6` | 2.2612.2.1 pre-release 版本准备 |
| `8ff0715` | 允许 .NET 11 patch rollForward；CHANGELOG 汇总 cpuopt/highenergy/slim |
| `80d4449` | `merge: slim lane`（**-55.3 MB MSIX**，未开 PublishTrimmed） |
| `6c0c52f` | 排除未用的 WinAppSDK ML/AI 资源、去 `System.Management`、移除废弃 Visor |
| `977b7c4` | 删 38 个未用 GLSL 着色器 + 修 Ravu LiteArR3 路径 |
| `9a81f41` | 清理已验证的死代码（C# 源、XAML key、resw key） |
| `b214c8e` | 文档：同步 stage 4a 后的路径 |
| `46d73a0` | 解决方案/工程路径现代化（保留 upgrade identity） |
| `d5890bb` | 升级契约守卫 + 清理 UI 工程过期条目 |
| `61dd6ad` | 启用 Windows 原生 MSIX App Installer 自动更新；发 v2.2612.2.0 |

### 2.3 性能（5）

| commit | 要点 |
|---|---|
| `be414de` | 把滚动视口抖动与 `VideoCategorySource` 激活扫描解耦 |
| `15fd07c` | 设置页非默认分类用 `x:Load` 延迟物化 |
| `0eb4319` | 封面图缓存用 `FileSystemEnumerable` 分批扫描（有界批次） |
| `a2ed2bc` | 高能进度条（B 站 PBP 接口，紧凑曲线） |
| `ea18e16` | Win2D 弹幕刷新率与屏幕同步 + 跨 DPI 布局稳定 |

### 2.4 功能（12）

| commit | 要点 |
|---|---|
| `9158895` | 原生 Fluent 首次运行遥测同意对话框 + 诊断上下文增强 |
| `6dd49e1` | 可选匿名错误上报，**双层 PII 清洗** + 样本预览对话框 |
| `7720f92` | 合集头跳转到应用内 UserSpacePage；稍后再看加「清除已看」菜单 |
| `44101c9` | 视频简介里的裸 BV/av/cv 号与链接可点；保留 `-` 占位符 |
| `b03fc2a` | 设置页 Option B（Win11 分类栏 + 实时搜索 + App Installer 更新状态） |
| `c973ebb` | 视频卡片模板 13 → 4 合并；库/历史列表接入 `WatchMarkOverlay` |
| `cca85f9` | 播放器顶部 4 个操作按钮重做 + Airy Hairline Fluent 侧栏 |
| `2e4beb2` | 视频信息侧栏重排；合集面板改「常开网页式」 |
| `93bb78f` | 窗口内 Fluent 图片灯箱（高倍缩放 + 右键新窗口） |
| `3fc3ef3` | 临时缓存改到 Windows TemporaryFolder + 动态日志级别 |
| `c794038` | 赞助节点默认值与 OTA 发现切到社区 `BilibiliSponsorBlock/plugin` |
| `61dd6ad` | App Installer 自动更新通道 |

### 2.5 稳定性 / UI 修复（9）

| commit | 要点 |
|---|---|
| `fa5d992` | 有 16px 作者头像就内联显示，没有就省略图标 |
| `6bda610` | 侧栏统计/描述/合集头打磨；统一卡片作者图标 |
| `eb3192d` | 两段式卡片布局收在 200×240 外框内 |
| `071fa83` | 播放器侧栏 hover/间距/统计；回退经典卡片布局 |
| `c96d645` | 设置分类栏极简 + 内容列数学居中 |
| `4183df3` | 卡片 16:9 比例 + 两行元数据节奏 |
| `43dfc01` | 灯箱改底部居中 Fluent 工具条、自动隐藏、Esc 可靠关闭 |
| `00d05c8` | 灯箱工具条按钮高度与 hover padding 对齐 |
| `7fd5720` | 设置与自适应设备内存协调器改为可注入 |

### 2.6 架构 / 文档 / 合并点（其余）

`2372cc3`/`c26ea17`/`abcc551`/`cd27908`/`9a798b4`/`e4725b0`/`936248a`/`78a9438`/`77d2f21`/`45a10c1`/`49d4ff5`/`3e42c61`/`0df3308`/`65d2b2f`/`dc27908`/`c9df916`/`8a18910`/`1f334e5`/`9080b8e`（lane merge）、`b214c8e`/`caeb9d0`（文档）、`cc2e710`（文章 vertical slice）。

## 3. 参考提交核对（总指令点名的 56 个）

结论：**56 个全部真实存在，无一个缺失**。其中 23 个落在本次范围内，33 个早于基线 `3abb0b2`（属于更早批次，本次只是复核其后续修复）。

| 主题 | 提交 | 日期 | 位置 | 触及文件（要点） | 后续修复 |
|---|---|---|---|---|---|
| 滚动激活解耦 | `be414de` | 12-11 | 范围内 | `VideoCategoryActivationState.cs`、`VideoCategorySource.cs` | 无 |
| 〃 | `7c71c1e` | 12-03 | 早于基线 | `EmoteTextBlock`、`WatchMarkOverlay`、`IncrementVerticalScrollControl`、`VideoItemViewModel` | 见下（卡片/滚动系列） |
| 〃 | `22a752f` | 12-03 | 早于基线 | 8 个分页列表 XAML + `IncrementVerticalScrollControl` | `c4aac93` |
| 动画生命周期 | `0c55695` | 12-03 | 早于基线 | `LoadingWidget.xaml.cs`、`Shimmer.xaml.cs`、两个播放器 Widget、`BasicCoverImage` | 无 |
| 设置延迟加载 | `15fd07c` | 12-11 | 范围内 | `SettingsPage.xaml(.cs)` | 无 |
| 封面缓存清理 | `0eb4319` | 12-11 | 范围内 | `CoverImageCacheCleaner.cs`、`NativeCoverImageCache.cs` | 无 |
| 〃 | `2504c18` | 12-03 | 早于基线 | `BlurCoverImage.cs`、`ImageExBase/*`（整包移除） | — |
| 〃 | `3fc3ef3` | 12-08 | 范围内 | `ManagedTemporaryCache`、`AppLogLevelController`、`NativeCoverImageCache`、日志设置 | 无 |
| 卡片 | `c973ebb` | 12-08 | 范围内 | `VideoCardControl.xaml`、`WatchMarkOverlay`、6 个列表 XAML | `4183df3` `eb3192d` `071fa83` `6bda610` `fa5d992` |
| 媒体恢复 | `3545caf` | 11-16 | 早于基线 | `Resolvers/*`（CdnFailover、SeamlessSwitchPolicy、SelectedRelayWatchdog…） | 见 87932cf 等 |
| 〃 | `87932cf` | 11-17 | 早于基线 | 同上 + `PlayerViewModel.{AudioTrack,Network,Quality,Replay,Seamless}` | `830d945` `1decdd3` |
| 〃 | `3734a16` | 11-16 | 早于基线 | `BiliFluent.Mpv` 轨道操作 | — |
| 〃 | `019dee7` | 11-16 | 早于基线 | `MpvPlayer.Seamless*`（外部轨切质量） | `87932cf` |
| 〃 | `825c29f` | 11-16 | 早于基线 | `Dash/Dash{ByteRange,Fragment,Index}.cs` | — |
| 〃 | `7ad013d` | 11-16 | 早于基线 | `Relay/LoopbackMediaRelay*`、虚拟偏移映射 | `490cc7f` |
| 〃 | `830d945` | 11-18 | 早于基线 | `PlayerViewModel.AudioResume` | `5e41259` |
| 〃 | `5e41259` | 11-18 | 早于基线 | `MpvAudioResumeRecovery`、`MpvClient.AudioResume` | — |
| 〃 | `1decdd3` | 11-17 | 早于基线 | 分辨率恢复时尊重显式 seek 目标 | — |
| 带宽自适应 | `a077920` | 11-17 | 早于基线 | `AdaptiveBandwidthHistory/QualityPolicy/Thresholds` | `d7e901e` |
| 〃 | `d7a9342` | 11-17 | 早于基线 | `AdaptiveQualitySelection` + 两个 Resolver | `d7e901e` |
| 〃 | `d5d9c4f` | 11-17 | 早于基线 | `PlayerViewModel.AdaptiveQuality`（静默无缝切换） | `d7e901e` |
| 〃 | `490cc7f` | 11-18 | 早于基线 | `RelayThroughputMeter/Observation`（未限速上行吞吐） | `1c26893` |
| 〃 | `1c26893` | 11-18 | 早于基线 | `MpvPlayer.Relay` 暴露 next-load 可用性与分段 | `d7e901e` |
| 〃 | `d7e901e` | 11-18 | 早于基线 | 用 relay 吞吐证据驱动自动清晰度 + 诊断 | — |
| 〃 | `21d2cf2` | 11-18 | 早于基线 | `BiliFluent.Mpv.RelayCheck` 契约测试 | — |
| 高刷弹幕 | `ea18e16` | 12-08 | 范围内 | `DisplayRefreshRateHelper.cs`、`VideoDanmakuPanel`、`DanmakuRender`、`App.xaml.cs` | `46d73a0`（仅路径） |
| 高能进度条 | `a2ed2bc` | 12-11 | 范围内 | `HighEnergyCurveBuilder/TrackBar`、`Island/OverlayTransportControls`、`PlayerViewModel.HighEnergy` | 无 |
| 灯箱 | `93bb78f` | 12-08 | 范围内 | `ImageLightboxOverlay`、`RootLayout`、`MomentImageGallery`、`GalleryPage` | `43dfc01` `00d05c8` |
| 〃 | `43dfc01` | 12-08 | 范围内 | 灯箱底部栏 / 自动隐藏 / Esc | `00d05c8` |
| 〃 | `00d05c8` | 12-08 | 范围内 | 工具条按钮高度与 hover padding | 无 |
| 稍后再看批量 | `7720f92` | 12-08 | 范围内 | `ViewLaterHeader`、`ViewLaterPageViewModel`、`UserSpacePage`、`TextLink` 无关 | 无 |
| 侧栏导航 | `cca85f9` | 12-08 | 范围内 | 播放器顶部 4 按钮 + 侧栏重做 | `2e4beb2` `071fa83` |
| 〃 | `2e4beb2` | 12-08 | 范围内 | `VideoInfoSection`/`VideoSeasonSection`/`VideoPartsSection`/`VideoPlaylistSection` | `071fa83` |
| 〃 | `071fa83` | 12-08 | 范围内 | 侧栏 hover/间距 + `VideoCardControl.xaml` 回退 | `4183df3` |
| 〃 | `44101c9` | 12-08 | 范围内 | `TextLinkParser.cs`（BV/av/cv 可点） | 无 |
| 失效收藏 | `55faaad` | 12-03 | 早于基线 | `BiliKernel` 收藏接口/适配器保留 invalid 标记 + App hints 兜底 | `c8a0077` |
| 〃 | `c8a0077` | 12-03 | 早于基线 | `InvalidFavoriteRestoreService`、`InvalidFavoriteTempCache`、设置名 | `5588a3e` `7ad2c80` |
| 〃 | `2fa3391` | 12-03 | 早于基线 | 设置开关 UI + 卡片 UX + `VideoFavoriteBody` | `5588a3e` `7ad2c80` |
| 〃 | `5588a3e` | 12-03 | 早于基线 | 默认开启、多页取消、卡片细化 | `7ad2c80` `c4aac93` |
| 〃 | `7ad2c80` | 12-03 | 早于基线 | 滚动掉帧 + 失效封面克制阴影 | `c4aac93` |
| 〃 | `c4aac93` | 12-03 | 早于基线 | 收藏列表统一 `IncrementVerticalScrollControl` | 无 |
| DPAPI | `8457633` | 11-16 | 早于基线 | `Resolvers/Shared/ProtectedCredentialStore.cs` | `b2cd8de` |
| 〃 | `b2cd8de` | 11-16 | 早于基线 | WinUI cookies/token resolver 改受保护存储 | `2e338b5` |
| 〃 | `2e338b5` | 11-16 | 早于基线 | 导入 cookie 会话在内存中保留到发 token | — |
| 后台通知 | `f123830` | 12-04 | 早于基线 | `NotificationLocalSettings`、`VideoMomentNotification{Policy,Engine}` | `f793b38` |
| 〃 | `f793b38` | 12-04 | 早于基线 | MSIX 进程外 COM 后台任务注册（manifest + Program） | `3067130` |
| 〃 | `be33f47` | 12-04 | 早于基线 | `NotificationSettingControl` + 系统状态 | — |
| 〃 | `3067130` | 12-04 | 早于基线 | 源生成 COM 包装 | — |
| 空降助手 | `a911826` | 12-04 | 早于基线 | `SponsorBlock/*`（节点注册表、传输、读写、持久化、设置 UI） | **`c794038`** |
| 发布工程 | `d5890bb` | 12-08 | 范围内 | `Test-UpgradeContract.ps1`、UI csproj | — |
| 〃 | `46d73a0` | 12-08 | 范围内 | 全仓路径现代化 + 发布脚本群 | `6c0c52f` |
| 〃 | `6c0c52f` | 12-11 | 范围内 | `release.yml`、`Build-Release.ps1`、`native-assets.json`、去 Visor | — |
| 〃 | `977b7c4` | 12-11 | 范围内 | 删 38 个 GLSL | — |
| 〃 | `9a81f41` | 12-11 | 范围内 | 死代码/死 XAML key/resw 清理 | — |
| 依赖维护 | `e08a0ba` | 12-11 | 范围内 | `global.json`、`runtime-pin.targets`、`Directory.Packages.props` | `99a77fc` |
| 〃 | `99a77fc` | 12-11 | 范围内 | `Directory.Packages.props` | — |

## 4. 与 Bili.Copilot 对照（主题 → 现状 → 动作）

状态口径：`已有等价` / `部分` / `缺失`。所有判断都来自本仓 grep（命令见 §7）。

| # | 主题 | BiliFluent 做了什么 | 本仓现状 | 建议动作 | 依赖 |
|---|---|---|---|---|---|
| 1 | 滚动激活解耦 `be414de` | 视口滚动不再触发分类激活扫描 | **部分**：`IncrementVerticalScrollControl` 已有（31 文件），但无「激活扫描与视口解耦」这层 | 先量本仓滚动热路径，再决定是否搬这层解耦 | 需要先有本仓自己的性能采样 |
| 2 | 卡片模板 13→4 + WatchMark `c973ebb` | 模板收敛 + 观看进度覆盖层 | **部分**：`VideoCardStyle`/模板选择器在（35 文件），无 `WatchMark` | 模板收敛收益有限（本仓已较少）；`WatchMarkOverlay` 值得单独评估 | 依赖 1（滚动） |
| 3 | 灯箱 `93bb78f`+3 | 窗口内 Fluent 灯箱、自动隐藏、Esc | **缺失**（`ImageLightbox` 0 命中；只有 `MomentImageGallery`） | 低风险补齐项：独立 overlay + 关闭/缩放 | 无 |
| 4 | 高能进度条 `a2ed2bc` | PBP 接口 → 紧凑曲线轨道 | **缺失**（`HighEnergy` 0 命中） | 需先补 PBP 接口层，再谈 UI | 接口 + 播放器进度条 |
| 5 | 带宽自适应 `a077920`…`d7e901e` | 实测吞吐 → 启动/切换清晰度 | **缺失**（`AdaptiveQuality` 0 命中；本仓有 CDN 加速/签名，但非吞吐自适应） | 大件：需要 relay 吞吐度量才能谈；本仓无 relay 层 | 依赖 media relay（本仓无） |
| 6 | 失效收藏恢复 `55faaad`…`c4aac93` | 保留 invalid 标记 + 恢复服务 + 卡片 UX | **缺失**（`InvalidFavorite` 0 命中） | 中件，收益明确（失效收藏不再是死条目）；需 kernel 接口配合 | 依赖 `BiliKernel` 收藏接口 |
| 7 | 封面缓存清理 `0eb4319`/`3fc3ef3` | 有界批次扫描 + 临时缓存 + 动态日志级别 | **缺失**（`CoverImageCacheCleaner`/`ManagedTemporaryCache` 0 命中；有 `BasicCoverImage`/`SmallImageCache`） | 推荐先搬「动态日志级别」（独立性最好），缓存清理次之 | 无 |
| 8 | 设置页延迟物化 `15fd07c` | `x:Load` 只物化当前分类 | **部分**（本仓 `x:Load` 11 处，但设置页按 shell 分区，未按分类懒物化） | 观察设置页首开耗时后再决定 | 无 |
| 9 | 设置页重设计 `b03fc2a` | Option B 分类栏 + 实时搜索 + 更新状态 | **部分**（本仓设置页已有分区控件，无实时搜索/更新状态） | 只搬「实时搜索」这一项 | 无 |
| 10 | 弹幕刷新率 `ea18e16` | Win2D 弹幕同步屏幕刷新 + 跨 DPI 稳定 | **部分**（本仓 `Danmaku/*` 有渲染链路，无 `DisplayRefreshRate` 适配） | 值得搬：高刷屏收益直观 | 需真机高刷验证 |
| 11 | 稍后再看「清除已看」 `7720f92` | 头部菜单清空已看；合集头跳 UserSpace | **部分**（`ViewLaterPageViewModel` 只有 `ClearAllAsync` 全清；无「仅清已看」） | 小件、可直接补 | 无 |
| 12 | BV/av/cv 可点 `44101c9` | 简介内裸 ID/链接可点，保留 `-` 占位 | **部分**（`TextLinkParser` 存在；需核裸 ID 与占位符规则） | 只补裸 ID 规则 | 无 |
| 13 | 侧栏/顶栏重做 `cca85f9` `2e4beb2` `071fa83` | Airy Hairline 侧栏 + 常开合集面板 | **部分**（本仓播放器侧栏是 XAML 控件群，结构不同） | **不建议整段移植**：结构差异大，收益是视觉不是性能 | — |
| 14 | 后台通知 `f123830`…`3067130` | 进程外 COM 任务 + 共享策略引擎 | **已有**（`VideoMomentBackgroundTask`、`BackgroundTaskComServer`、`NotificationPolicy`、注册器齐备） | 只对比策略参数，不搬代码 | — |
| 15 | DPAPI `8457633`…`2e338b5` | 受保护凭据文件存储 | **已有**（`Services/Security/Dpapi*`、`CredentialFileStore`、self-test） | 只对比「导入会话保留到发 token」这条语义 | — |
| 16 | 空降助手 `a911826`+`c794038` | 多节点 + OTA 发现 + 自定义服务器 | **部分（节点清单已过时，见 §5）** | **优先**：更新节点与 OTA 来源 | 无（本地表更新） |
| 17 | 遥测 `9158895`/`6dd49e1` | 首次运行同意 + 匿名错误上报 + 双层 PII 清洗 | **缺失**（本仓仅评论投票相关命中，无遥测设施） | 需产品决策；若要做，先做「同意 + 本地开关 + PII 清洗」三件套 | 产品决策 |
| 18 | 发布工程 `46d73a0`/`6c0c52f`/`9a81f41` | 路径现代化、MSIX 瘦身 -55.3MB、死代码清理 | **部分**（本仓有 `scripts/`、`release.yml`；未见瘦身/死码清理流程） | 瘦身思路可借，但**不要**照搬路径重构（会撞本仓分支） | 无 |
| 19 | 依赖 `e08a0ba` | .NET 11.0.1 + `System.Text.Json` 11.0.1（CVE-2026-128145） | **部分**：本机 SDK `11.0.100`、运行时 `Microsoft.NETCore.App 11.0.0`；本仓 `Directory.Packages.props` 把 `System.Text.Json` 钉在 **9.0.1**，`Microsoft.WindowsAppSDK` 2.6.5 | **最高优先**：先确认 CVE 影响面（`System.Text.Json` 9.0.1 → 11.x 跨度大，需评估 ABI/行为差异），再决定是升 11.0.1 还是取 9.x 补丁版 | 无 |
| 20 | App Installer 自动更新 `61dd6ad` | 原生 MSIX 自动更新通道 | **缺失**（`AppInstaller` 0 命中） | 与发布流程一起评估 | 发布流程 |
| 21 | 高能/灯箱以外的新 UI 打磨（`fa5d992`/`6bda610`/`4183df3`/`eb3192d`） | 卡片与侧栏视觉细节 | **不适用**（本仓卡片结构已不同） | 不搬 | — |

## 5. 空降助手专项（节点与 OTA 实际内容）

BiliFluent `origin/main:src/Desktop/BiliFluent.App/SponsorBlock/Api/SponsorServerRegistry.cs`：

| 常量 | 值 |
|---|---|
| `DefaultPrimaryUrl` | `https://bsb.prts.cc/` |
| `OfficialMirrorUrl` | `https://bsb.mugendaimewtype.com/` |
| `LegacyPrimaryUrl` | `https://www.bsbsb.top/` |
| `LegacyBarePrimaryUrl` | `https://bsbsb.top/` |
| `UpstreamOtaFallbackUri` | `https://cdn.jsdelivr.net/gh/BilibiliSponsorBlock/plugin@master/ota/servers.json` |
| OTA 上限 | `MaxOtaNodes = 16`、`MaxOtaPayloadBytes = 64 * 1024` |

机制要点（来自同一文件的注释与分支逻辑）：官方模式下健康 HTTPS 节点优先、冷却中的 HTTPS 节点其次、**官方 HTTP 镜像仅在显式允许时追加**；自定义服务器隔离只打自己的 host；持久化的 origin 白名单同时接受 legacy `www.bsbsb.top`。

本仓 `src/Desktop/BiliCopilot.UI/SponsorBlock/Api/SponsorServerRegistry.cs` 现状：

| 项 | 本仓 |
|---|---|
| 主站 | `https://bsbsb.top/`（`PrimaryUrl`） |
| OTA 回退 | `https://cdn.jsdelivr.net/gh/hanydd/BilibiliSponsorBlock@master/ota/servers.json` |
| 镜像 | `SponsorBlockService.MirrorServer = "https://bsbsb.top"` |
| OTA 能力 | 有（`SponsorServerRegistryBootstrap` 解析 `/api/ota` 信封与裸对象两种形状） |

**差异结论**：本仓已有「注册表 + OTA + 自定义服务器」这套机制，缺的是**节点清单与上游 OTA 地址的更新**（`hanydd` → `BilibiliSponsorBlock/plugin`，主站 `bsbsb.top` → `bsb.prts.cc` + `bsb.mugendaimewtype.com` 镜像）。这是本轮**最小、最确定**的移植项。

## 6. 许可证与移植纪律

- 两仓同为 **GPL-3.0**，属同源分叉。移植代码必须：保留原版权头、在提交信息与本台账中记录来源 commit。
- 本文件**不含任何上游代码文本**，只记录常量值（API 地址属配置事实）、机制描述与结论。
- 建议：单个移植项不超过一个提交，提交信息写明 `port(<theme>): <机制> (upstream <hash>)`，方便日后审计与回退。

## 7. 复核命令（可重跑）

```powershell
$git = 'C:\Users\黎翱白Leobai\AppData\Local\dsh-tools\niubash-1.5.0\winuxcmd\usr\bin\git.exe'
$repo = 'E:\build-temp-dsh\bilifluent'
& $git -C $repo fetch --all --tags --prune
& $git -C $repo log --oneline --no-decorate 3abb0b2..origin/main          # 57 条
& $git -C $repo rev-parse --short 'v2.2612.2.0^{commit}'                  # 61dd6ad
& $git -C $repo rev-parse --short 'v2.2612.2.1-pre^{commit}'              # 99a77fc
& $git -C $repo log --oneline <hash>..origin/main -- <path>               # 后续修复
```

本仓对照用到的 grep 维度：`bsb.prts.cc|mugendaimewtype|bsbsb.top|servers.json`、`HighEnergy`、`ImageLightbox`、`AdaptiveQuality|AdaptiveBandwidth`、`InvalidFavorite`、`DisplayRefreshRate`、`WatchMark`、`CoverImageCacheCleaner|ManagedTemporaryCache`、`BackgroundTask|BackgroundNotification`、`DPAPI|ProtectedCredentialStore`、`Telemetry`、`AppInstaller`。

## 8. 最关键的 10 条缺口（按建议落地顺序）

1. **依赖安全**：`System.Text.Json` 11.0.1（CVE-2026-128145）——先自查本仓版本，零风险高收益。
2. **赞助节点清单过时**：`bsb.prts.cc` / `bsb.mugendaimewtype.com` / OTA 改 `BilibiliSponsorBlock/plugin`——本地表就能改，立即生效。
3. **失效收藏恢复**：本仓完全缺失，用户可见度最高的一类「假死条目」。
4. **图片灯箱**：完全缺失，独立组件、低耦合。
5. **弹幕刷新率适配**：高刷屏收益直观；本仓有渲染链路缺同步层。
6. **稍后再看「清除已看」**：小件，`ClearAllAsync` 已有，差一个「仅清已看」。
7. **封面缓存清理 + 有界扫描**：长时间使用后磁盘/内存收益。
8. **动态日志级别**：排障期最有用的一个开关，独立性好。
9. **BV/av/cv 裸 ID 可点**：小件，`TextLinkParser` 已在。
10. **发布瘦身（-55 MB 思路）**：只借「排除未用资源 + 死码清理」的做法，不碰路径重构。

> 明确不建议整段移植：侧栏/顶栏视觉重做（`cca85f9` `2e4beb2` `071fa83`）与卡片模板收敛（`c973ebb`）——本仓结构已不同，视觉收益大于性能收益，且与在飞分支冲突面大。