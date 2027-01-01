# 哔哩助理（Bili.Copilot 自用版）

[![Telegram 交流群](https://img.shields.io/badge/Telegram-%E5%8A%A0%E5%85%A5%E4%BA%A4%E6%B5%81%E7%BE%A4-26A5E4?style=flat&logo=telegram&logoColor=white)](https://t.me/+Rr2KLJ5-_eg1Mzdl)

个人自用的哔哩哔哩 Windows 桌面客户端。基于 **WinUI 3 + .NET 11（`net11.0-windows10.0.22621.0`）+ Microsoft.UI.Reactor + DevWinUI**，播放走 libmpv，热点路径接入了部分 Rust 原生库。

当前版本 **2.3.68.69**，安装包见 [最新 Release](https://github.com/TravelLeobai/Bili.Copilot/releases/tag/v2.3.68.69)，反馈交流见 [Telegram 群](https://t.me/+Rr2KLJ5-_eg1Mzdl)。

> **v2.3.68.69**：本版集中修复起播诊断与媒体打开失败链路，标题栏改为整条可拖拽 + 交互区 Passthrough，新增 HTTP/3 实验开关与 .NET 11 实验性 runtimeconfig 全量开关，并完成 Reactor 0.1.0-preview.17 的 UseReducer / UseContext 试点与剩余锁迁移。

上游是 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot)（作者 **云之幻**），部分 UI 性能与失效收藏机制参考并移植自同源 GPL-3.0 分支 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)。本仓库为自用主线分支 `master`，改动与问题由本仓库自行维护。

---

## 界面预览

### 搜索首页（自定义装扮背景）

支持导入 B 站主题装扮包、本地图片与视频作为搜索页背景；所选主题的 `tail_icon_*.png` 也会自动替换应用内各处缺省页的默认 👀 图标。

![搜索首页](docs/screenshots/01-search-home.jpg)

### 动态视频流与「已看过」面板

视频卡片支持紧凑度预设、多种已看过标记（含强调色边框、角标等）；右侧「已看过」栏与全局缺省页风格统一。

![动态视频流](docs/screenshots/02-moment-video-feed.jpg)

### 动态直播 / 录播区

统一展示关注 UP 的直播与录播卡片，支持按 UP 筛选。

![动态直播区](docs/screenshots/03-moment-live-feed.jpg)

### 动态图片详情浮窗

基于 `DevWinUI.StoriesViewer` 的居中圆角浮窗：背景实色不透字，画幅外缘按 **边缘均值色（0.55）+ 中位色（0.45）** 混合适配亮/暗模式并在切图后延迟 `90ms` 平滑过渡。左上为作者信息、左下为完整正文、右下为无底部白栏的点赞（主题强调色填充 + 字重连续动画）与转发按钮；单击图片可将顶部/底部渐变阴影与叠加内容按阻尼曲线收起或展开，切图通过滑动、横向滚轮或 hover 圆形箭头按钮完成；右侧 `SelectorBar` 切换评论、点赞名单（`detail/reaction`）与转发名单（`detail/forward`）。

![动态图片详情浮窗](docs/screenshots/04-moment-detail-popup.jpg)

### 设置 · 界面与页面

全 Reactor 声明式卡片布局，支持吸顶分组小标题与实时搜索；异步操作使用 `DevWinUI.ProgressButton`（与原生按钮等尺寸、系统强调色进度动画、无文字重叠）；支持自定义拉丁 / 中文字体（光学尺寸 `opsz` 随字号自动适配）。

![设置界面与页面](docs/screenshots/05-settings-appearance.jpg)

### 设置 · AI 功能

统一管理 OpenAI 兼容接口（如 DeepSeek、OpenRouter、SiliconFlow 等）与余额查询；顶部左侧为预估消费进度条，右侧集成响应式 `DevWinUI.GitHubActivityGrid` 按天跟踪各功能（广告识别、评论筛选、兴趣分析、推荐过滤、接口测试）消费明细。

![设置 AI 功能](docs/screenshots/06-settings-ai.jpg)

### 播放器右键菜单（Windows 11 原生比例 + Layered 多层图标）

重构为自定义 `Flyout`（主题感知薄亚克力背景），顶部左对齐快捷栏（重载 / 截图 / 发送弹幕 / 属性）；重载、属性、切换节点与着色器直接复用 DevWinUI 内置 `App.ThemedIcons.*` 多层样式，其余图标全部拆分为真实的 `Alt` / `Base` / `Accent` 语义图层，子菜单支持弹性选中条 `ElasticPill`。

![播放器右键菜单](docs/screenshots/07-player-context-menu.png)

### 播放器步骤中心（DevWinUI `StatusCenter`）

右下角圆形入口按钮（进行中带外圈旋转 `ProgressRing` 与计数 `InfoBadge`），弹出卡片采用 DevWinUI `StatusCenterItem` 布局与着色分类角标（广告跳过 / AI 识别与筛选 / 画质解锁 / CDN / PCDN / RIFE 与滤镜），仅记录当前视频内操作，右上角显示本期 AI 消费预估，支持单条移除、清空与脱敏导出 `.log`。

![播放器步骤中心](docs/screenshots/08-player-status-center.jpg)

---

## 核心能力

- **视频 / 番剧 / 直播 / 动态 / 文章 / 消息 / 收藏 / 历史**
  - 动态瀑布流按真实图片比例渲染，剥离 `@240w_240h_1c` 预裁切参数，卡片顶对齐；纯文本动态保留全文气泡，含图动态统一打开浮窗详情。
  - 专栏文章支持 `cv` → `opus` 回退解析 `__INITIAL_STATE__`，绕过 `x/article/view` `-352` 拦截，并保留 WebView2 缓存与阅读进度百分比 `BackToTop`。
  - 统一缺省页 `EmptyHolder`：选中装扮主题后随机展示对应角色图，未选主题统一回退 👀。
- **AI 能力**
  - 统一接口、余额条与每日使用热力图（`ai-daily-usage.json`）。
  - AI 广告识别（文本 + 可选音频分析）与观看兴趣分析。
  - **AI 评论筛选**：参考 `BewlyCat` 思路，支持正则表达式、本地规则与置信度阈值。
  - **AI 推荐 / 视频过滤**：参考 `bilibili-ai-up-filter`（MIT），本地 UP/标题黑白名单 + 决策缓存 + 可选自动监视，现已覆盖**热门推荐、播放器侧栏推荐、专栏文章流以及搜索页视频结果**。
- **播放与渲染**
  - `Richasy.MpvKernel`（libmpv）独立 `MpvSurfaceService` 托管，换集不重建播放器实例。
  - 原生 `vf_rife`（ONNX / DirectML）+ 720p 光流推理与原生全分辨率 D3D12 Warp 混合着色器，支持 2× / 3×（及 1.5×）、60fps+ 自动旁路恢复、真实 GPU 名称识别与 NVIDIA VSR。
  - 音频透传（`ac3` / `eac3` / `dts` / `dts-hd` / `truehd` 等）与画质解锁链路额度展示。
- **弹幕与字幕**
  - Rust 原生弹幕引擎（`danmaku.rs`）：批量导入、Protobuf 解码、pakku 风格滑窗近文本合并、轨道分配与可见窗口查询。
  - 直播与视频弹幕渲染路径统一；支持账号云端屏蔽规则同步与本地增删编辑；统一低等级用户（等级 `< 3`）屏蔽开关。
  - 弹幕互动卡片：关注引导 / 三连（联动 `DevWinUI.BubbleProgressButton`）/ 评分（`DevWinUI.SegmentedMeter` 5 分制分段色条）。
  - 弹幕与字幕字体均为系统字体 `ComboBox` 选择，弹幕字体按字库能力动态显示可变字重（`wght`）与字宽（`wdth`）滑块。
- **空降与广告**
  - 整合 SponsorBlock / Bilijump 云端广告库 / AI 识别 / 弹幕空降为统一的「空降与广告」设置大类。
- **性能与原生模块**
  - Rust 原生库 `bilicopilot_native.dll`（`danmaku.rs` / `live.rs` / `media_index.rs` / kernel bridge），SIMD（AVX2 / SSSE3）与 .NET 11 向量 / `FrozenSet` / `SearchValues` / `ArrayPool` 热路径优化。
  - 媒体缓存代理（64 KiB 块缓存 + `ArrayPool`）与 CDN 探活恢复；**不做自动画质 / ABR，不静默降档**。
  - 凭据使用 DPAPI 加密落盘（`LocalState\credentials.*.dat`），不将 Cookie 明文写入 `LocalSettings`。
- **DevWinUI 12.1.0 深度集成**
  - `StoriesViewer`（动态浮窗）、`GitHubActivityGrid`（AI 每日消费）、`ProgressButton`（设置页异步操作）、`BackToTop`（全中文化、阅读百分比）、`SegmentedToggle`（用户空间排序）、`SegmentedMeter`（评分色条）、`BubbleProgressButton`（一键三连）。

---

## v2.3.68.69 主要更新（相对 v2.3.68.68，14 笔提交）

- **AI 推荐与内容治理**（`c0b1d95` `dda4e14` `4c94af9`）：
  - AI 兴趣推荐新增推荐理由与置信度展示、不感兴趣反馈入口，并采用 Apple Intelligence 风格封面边框。
  - 修复 AI 推荐卡片边框显示与封面比例；AI 推荐改为按间隔混入正常列表，避免整屏被推荐占满。
  - 跑马灯边框改用 Grid 原生 BorderBrush 描边，避免子 Border 在部分版本不渲染。
- **动态、播放与起播诊断**（`e980bb5` `d4243f6` `b0936cd`）：
  - 修复视频动态刷新后旧卡片 shimmer 残留：复用同条动态 VM 并清理旧 VM 状态。
  - 修复 BackgroundVsrPlayer 离页释放：立即移出活跃集合并隐藏 mpv 子窗口，避免后台占用。
  - 起播诊断覆盖 `detail-api` / `unlock-api` / `probe` / `mpv-load` 分段耗时，记录 `ytdl=no`、`msg-level=ao=v` 以及 `audio-buffer`、`ao`、`hwdec`、VSR、fps 等状态；补充媒体打开失败链路、CDN 与解锁候选、`PlayUrlOptimizer` 对齐和 Visor 修复。
- **标题栏与输入**（`1ed5ff9`）：
  - 使用 WinAppSDK `InputNonClientPointerSource` 设置 Passthrough 区域：整条标题栏可拖拽，返回按钮等交互区域正常响应。
  - 弹幕表情目录改用 `GetAlternateLookup<ReadOnlySpan<char>>()` 做 Span 查表，减少热路径字符串分配。
- **HTTP/3 与实验开关**（`4acfd80` `67f798a` `6c88d16`）：
  - 新增实验性 HTTP/3（QUIC）支持：`Version30 + RequestVersionOrLower`，可在「设置 → 播放代理与解锁 → 播放代理」单独开关；记录协商版本与回落统计，不支持或失败自动回落 HTTP/2/1.1。
  - 修复 HTTP/3 读取设置早于 Kernel 初始化导致的静态构造 `NullReferenceException`，画质解锁页不再出现 Render error。
  - .NET 11 实验性 runtimeconfig 全量开启：`System.GC.DynamicAdaptationMode=1`、`System.GC.ConserveMemory=5`、`System.Runtime.TieredPGO=true`、`System.Runtime.TieredCompilation.QuickJitForLoops=true`、`EnablePreviewFeatures=true`，均支持 MSBuild 属性一键覆盖。
- **Reactor 0.1.0-preview.17 与现代化**（`d71b3ae` `e888c42` `f446a3a` `685ff8f` `6c88d16`）：
  - 盘点 preview.17 API 与避坑并写入 `docs/perf/reactor-preview17.md`；背景管理状态机改用 `UseReducer`，AI 余额卡片接入 `UseContext` 共享字体上下文（`UseMemo` 稳定值）。
  - 新增 C# 14 `field` 关键字与 `extension(...)` 扩展成员编译试点探针。
  - 移除上游遗留 AgentKernel / WinUIKernel.AI 套件，精简未使用依赖与旧 AI 面板代码。
  - 剩余非 `Lock` 锁目标迁移为 `System.Threading.Lock`，当前仓库所有 `lock` 语句均面向 `Lock` 类型。

## v2.3.68.68 主要更新（相对 v2.3.68.67，41 笔提交）— 紧急更新

> **请所有用户尽快同步到本版。** 本版修复动态页刷新后看不到新内容、`shimmer` 一直不消失/旧内容透出、订阅合集侧栏 UP 主头像缺失，以及 bilihelper 备用源未受控请求等问题。

- **动态与订阅合集刷新（重点修复）**（`eb13428` `f60262e` `1ceadf1` `7d8e7e3` `2e41f48`）：
  - 订阅合集刷新改为保留现有卡片、在原位置叠加卡片级 `shimmer`，请求返回后原地更新，不再清空整屏。
  - 重做 `CardShimmerOverlay`：按封面、头像、标题、正文与操作栏槽位绘制骨架，使用 GPU 对角扫光，并区分视频卡片、综合动态与视频动态版式。
  - 修复 `shimmer` 关闭后仍停留、半透明旧内容透出等问题：关闭逻辑改为立即停止并搭配 Composition 淡出与定时器兜底折叠；遮罩改为完全不透明。
  - 刷新返回后若上游没有新增视频、动态或合集，立即取消 `shimmer` 并保留现有卡片，不再白等最短动画时长或重复替换列表。
  - 动态 `shimmer` 卡片底色与视频卡片保持一致；订阅合集侧栏 UP 主头像缺失时从该合集首条视频的 UP 主信息补全。
- **动态体验**（`6c396f5` `41de3b9` `f777b1d` `44d1fa8` `2e8957e` `ed5461a` `1c5d26a` `6bd0195` `94af195`）：
  - 动态详情保留原始 GIF 地址以支持原生自动播放，加强底部渐变；图片灯箱替换为 `GalleryWindow`；内核同步 `MomentAdapter` 去重修复。
  - 新增兴趣日志 AI 推荐重排，动态页新增订阅合集更新分区；订阅合集支持侧栏按合集筛选、标题上方显示合集名、侧栏右键菜单、全部合集封面底板、回顶按钮与卡片尺寸/封面标题错位修复。
  - 修复直播卡片点击被内部按钮误触发浏览器打开的问题。
- **画质解锁与 bilihelper 备用源**（`ebf4581` `9900758`）：
  - 修复 bilihelper 额度总额被默认 100 截断的问题，按接口返回的 `points` / `remainingParses` 推断总额。
  - bilihelper 备用源默认关闭，须在设置页单独开启；开启前弹出确认，要求先在 Telegram 群组 `https://t.me/alirdev` 完成 B 站 UID 绑定，并提供打开群组按钮。
  - bilihelper 请求增加滚动 1 秒最多 5 次的限流（备用回退、额度查询与直连 bilihelper 均生效）；关闭备用源时不再回退或查询备用额度。
- **播放器、直播、文章与 AI**（`c17686b` `60c63aa` `b41ee0a` `de597c4` `f35775c` `c075a76` `4329d8f` `461bcd3`）：
  - 长按一键三连修复竞态，直播支持行内表情，点赞/投币/收藏交互与自定义字体（含 Pantone 奖牌色年度自动更新）同步改进。
  - 专栏支持 `cv` → `opus` 阅读增强、`AnimatedToc` 与状态初始化，接入 bili-kernel 直播历史、标题、表情与装扮。
  - 播放器右键菜单拆分 partial 并收口 `async void` 事件，`ElasticPill` 随主题响应；修复三连语义、重置中断与 PGC 预览/音轨解锁探测。
  - CDN 节点选择改为分层 `WhenAny` 避免慢节点阻塞；直播通知补齐 `Origin`、批量间隔与 15 分钟冷却；AI 兴趣分析推理模型 `max_tokens` 提升至 4096 并记录 `finish_reason`。
  - 关闭的 WebView2 回退降级处理 `ObjectDisposedException`。
- **内核、依赖与构建**（`e74578c` `2c10516` `db7cf1a` `3457236` `e5ef393` `541e9e6`）：
  - 9 个 Richasy.BiliKernel 包切换至 `externals/bili-kernel` 源工程引用，随后升级至 GA 11.0 并同步动态去重修复。
  - 移除未使用的 Windows / Youdao AgentKernel connector 包；剩余 `JsonSerializer` 调用统一接入 source-generated `JsonSerializerContext`。
  - 修复 Release 构建中 kernel 子模块被误按 Debug 构建导致的 PRI 缺失/PDB 重复，以及 `PublishReadyToRun` 错误传入子模块导致的 `NETSDK1094`。
  - CI 增加 Pantone 年度奖牌色自动更新任务。

---

## v2.3.68.67 主要更新（相对 v2.3.68.66，22 笔提交）

- **播放器右键菜单重构**（`c859526` `6c7ef77` `ee8c5cb` `122d6a0` `faa8a4f` `6829dd9` `fb2b10e` `7d7fac8`）：
  - 由 `MenuFlyout` 重构为自定义 `Flyout`（主题感知薄亚克力背景，`TintOpacity=0.22`，对齐 Windows 11 原生行高 `32`、顶栏 `66×52`、贴边细分割线与无图标列去缩进）。
  - 顶部左对齐快捷栏（重载 / 截图 / 发送弹幕 / 属性）；字幕设置（新建 `SubtitleSettingsPanel`）与弹幕设置（复用 `DanmakuDisplayOptions`）相邻收拢为子菜单；空降行为、CDN 优选（含视频/音频 PCDN 节点状态）及 NVIDIA 画质增强（VSR + RTX Video HDR）分组收拢；移除右上角旧空降行为入口与着色器子菜单多余图标；清理无用 `SubtitleSettingsRequested` 事件。
  - 菜单在指针右下展开并随窗口边界自动翻转/夹回；子菜单左侧新增带弹性动画的 `ElasticPill` 选中指示条。
  - 取消统一 Accent 小圆点假多层方案，重载 / 属性 / 切换节点 / 着色器复用 DevWinUI 内置 `App.ThemedIcons.*` 多层样式（`Refresh` / `Info` / `Actions.Sync` / `Settings.Experimental`），其余图标全部拆分为真实的 `Alt` / `Base` / `Accent` 语义图层。
- **视频侧栏顶部标签栏优化**（`3f63bb2` `7cf6094` `590e9f9`）：仅在视频播放页侧栏移除评论区内部冗余顶栏，将「最热/最新评论」`ComboBox` 移至顶部 `SelectorBar` 右侧独立列，支持鼠标滚轮左右平滑滚动（楼中楼回复时自动隐藏；移除会遮蔽 `SelectorBar` 的 `OpacityMaskView` 及会产生色块的纯色遮罩）。
- **画质解锁与 CDN 稳定性**（`6f2de3b` `78cda30` `eeae145`）：
  - 修复 `UnlockDashSelection` 误将 `*.mcdn.bilivideo.cn` 排在最前的 Bug，改为优先 `upos-*.bilivideo.com` 官方镜像并保留全部 `backupUrl` 与同档位其他编码流。
  - 视频与音轨验活改为并发探测与并行换镜像（`TryRebindAsync`），音轨探测预算放宽至 4s 并扫描响应内全部音轨，失败自动驱逐坏 `UnlockCache`。
  - 确立「画质解锁返回地址高于其他一切 PCDN」策略，仅当常规音轨可用且非 PCDN 时才回退，杜绝未验活 `mcdn:8082` 覆盖导致无声/加载失败；持久化 CDN 选择并按视频/音频偏好分别汇报路由。
- **播放器渲染、步骤中心与互动修复**（`4898b30` `60f349c` `7a33f2e` `04b960e`）：修复 VSR/着色器记忆加载（出帧后按视频单独应用、重载前摘除旧滤镜）；步骤中心 `StatusCenter` 区分失败 / 警告 / 跳过图标；投票互动弹幕复用 `CommentVotePanel`；修复发评论/取消关注闪退（恢复 `PageProgressRingStyle` 并兜住 `TipPopup RO_E_CLOSED`）。
- **头像与加载动效**（`a4d2aae` `d1acec6` `accae5f` `d23c4a2`）：新增 `ShimmerAvatar` 并统一头像加载与 `DevWinUI.Shimmer` 占位；弹幕列表匿名头像改用 `DevWinUI.Gravatar` 并修复滚轮被空状态层遮挡；「正在分析观看兴趣…」替换为 `DevWinUI.TypingIndicator` 气泡跳动圆点控件。

---

## v2.3.68.66 主要更新（相对 v2.3.68.65，53 笔真实提交）

- **播放器交互与步骤中心**（`5c200bb` `2afe5e9` `c79d414` `7c7e278` `c6ef7b0` `db8d8ce` `52b2ff5`）：
  - 一键三连蓄力动画：长按点赞键时点赞/投币/收藏三枚圆形进度条同步蓄力，松开同时播放 DevWinUI `BubbleProgressButton` 气泡爆裂动画（修复 `TipProperty` 拼写 Bug）。
  - 播放器右下角引入 DevWinUI `StatusCenter`（原生图标、进行中旋转 `ProgressRing` + 计数 `InfoBadge`、高对比强调色适配、着色分类角标、本期 AI 消费预估、单条移除/清空/脱敏导出 `.log`）；右键菜单新增 `RTX Video HDR` 开关并整合「AI 跳过」。
  - 完善 `BackgroundVsrPlayer` 守护与滤镜顺序；支持直播面板响应式布局与直播弹幕表情解析。
- **AI 能力、日志工具与原生取消**（`090fb66` `89c9614` `7bf14f3` `742180c` `b05f4dc` `6292eae` `427d6e9` `75ff7aac` `81aabcb` `6f89760` `244965b` `972fad1` `24c88ff` `9372716`）：
  - 对齐 `bilijump-ai` 修复 AI 字幕广告分析（中文字幕优先、60s 超时与取消透传、`wbi/v2 → v2` 回退、`max_tokens=8192` 并先于 AI 发布快源结果）；提高推理模型在 `AiCommentFilterService` 中的 `max_tokens`。
  - 新增悬浮表格弹窗展示被 AI 屏蔽的视频/动态/评论并附网页直链，动态信息流全面接入 AI 过滤并在刷新/切页/卸载时取消在飞任务。
  - 新增 `AI 字幕与音频广告分析日志` 与 `画质解锁历史日志`（含封面、标题、UP 主、BV 号、失败原因、异步回填与导出），统一接入 `DevWinUI.PagerControl`（ComboBox 模式）并修复页脚截断。
  - 扩充 AI 每日使用热力图原生 `PART_Tip`，显示当日各功能消费明细并按右边界自动左翻/钳制。
  - 新增高频 kernel 调用原生取消令牌（ABI v2），覆盖视频搜索、详情与分 P 预取。
- **动态图片浮窗与弹幕体验**（`146c01e` `28770c2` `c263b8b` `247223b` `fdc76a8` `6b47109` `476569b` `e7d166f` `f0644a1` `4a4016d`）：
  - `MomentDetailPage` 分段条移至顶部阴影之上（`ZIndex=10`），隐藏阴影时保留 `StaticSegmentBar` 并按顶部亮度自适应对比；隐藏点赞数、拉全转发后再显示数量。
  - 图片背景取色优化：四周同纯色时直接取该纯色；亮色模式下黑边图片切换黑色背景；单图自动关闭轮播，右键支持暂停/恢复轮播。
  - 互动弹幕增强：投票弹幕可点击并弹出饼图投票浮窗；弹幕面板新增点赞与同款样式屏蔽按钮并打通本地/云端屏蔽同步；修复表情横向拉伸与无方括号直播表情离线解码。
  - 评分弹幕分数改用 Win2D 绘制，精确应用 `Bricolage Grotesque` 可变轴（`wght=800 / wdth=75 / opsz=96`）并移除未使用的 `BebasNeue`。
- **专栏文章、底层重构与稳定性**（`210a436` `a0d9430` `533780c` `dce7f48` `4f9d1b3` `f45f2e3` `4cf7774` `36cc5aa` `a0c0b96` `189f1fd` `cf4fca6` `55a6f18` `aab665c` `bb97d7f` `c5ddb75` `5777f77` `b9a81d2` `881e62e`）：
  - 修复专栏文章闪退与无限重试（拷贝 `Assets/Reader` 模板、修复 `PartitionView.Select(-1)` 崩溃、守卫 WebView2 生命周期），检测到章节标题时自动显示系统强调色 `DevWinUI.AnimatedToc`。
  - 收口 `SharedHttp` 与统一 UA 常量，为 `ImageColorAnalyzer` 字节缓存增加明确上限淘汰；Rust `bili_danmaku_abi_version` 升至 `2` 防止误加载旧 DLL。
  - 修复直播间点击闪退（兜住 `TipPopup RO_E_CLOSED`）与后台通知超时任务未观测异常；`build` 支持从 GitHub Release 恢复固定版本 x64 RIFE 运行时/模型/FFmpeg。
  - 设置页 SponsorBlock / CDN 测速统一 `ProgressButton` 并复用测速弹窗、删去重复刷新按钮；修复用户空间按热度排序缺失点赞量；搜索结果页移除关键词标题行；补齐空状态主题图标与全页面动态 `opsz` 适配；README 加入 Telegram 交流群徽章。

---

## v2.3.68.65 主要更新（相对 v2.3.68.64）

- **动态图片详情浮窗**：从全屏页重构为居中响应式实色浮窗（`OverlayFrame` 栈顶透明透出压暗背景）；支持顶部/底部渐变阴影与左上作者/左下全文/右下按钮阻尼撤离动画；屏蔽 `StoriesViewer` 内置点击切图与残留暗带；未开自动轮播时显示静态实心分段条；新增「动态详情图片自动轮播」设置项；移除「灯箱查看原图」右键菜单项。
- **动态互动与取色**：修复 `detail/reaction` 扁平 JSON 解析并并行拉取 `detail/forward`，点赞/转发名单恢复正常，空态复用 `EmptyHolder`；背景取色结合 `ColorHelperEx.GetBalancedImageColorAsync`（边缘均值 0.55 + 中位色 0.45）与 `ColorArchiveScroll` 0.58 亮度阈值及 90ms 延迟跟进过渡。
- **点赞按钮交互**：移除粉色高亮，改为系统强调色填充 + Outline→Filled 图标切换 + 复用 `LikeButtonWeightAnimator` 字重连续动画。
- **AI 搜索过滤**：将 `AiVideoFilterService` 接入搜索页视频结果（首屏、翻页与排序），先同步执行本地规则与缓存过滤，再在开启自动监视时异步补筛。
- **设置与 UI**：字幕字体改为系统字体 `ComboBox`（与弹幕字体一致）；AI 余额卡片右侧合并每日消费热力图；修复专栏 `cv`/`opus` 打不开并接入 AI 推荐过滤；统一 DevWinUI `ProgressButton`、`BackToTop` 中文化、`About` 页开源致谢与 3×9 网格排版。

---

## 技术栈

- **.NET 11**（`net11.0-windows10.0.22621.0`，`LangVersion=preview`，`runtime-async=on`）
- **WinUI 3 / Windows App SDK**（`Microsoft.UI.Reactor` + `.Advanced`、**DevWinUI 12.1.0**、Win2D）
- **Richasy.BiliKernel**（业务 API）、**Richasy.MpvKernel**（libmpv）
- **Rust cdylib**（`bilicopilot_native.dll`：danmaku / live / media_index / kernel bridge）
- **CommunityToolkit.Mvvm**、**Serilog**、**xUnit / MSTest**

## 仓库结构

```text
src/
  Desktop/
    BiliCopilot.UI/                 主程序（WinUI 3，MSIX）
      Reactor/                      Reactor 外壳 / 面板 / 设置卡片
      Controls/                     XAML 控件（Danmaku / Player / Comment / Moment …）
      Pages/Overlay/                浮层页（MomentDetailPage / ArticleReaderPage / UserSpacePage …）
      Services/                     缓存代理、CDN 恢复、AI 服务、图片取色、互动名单、文章回退、RIFE/VSR
      Resolvers/                    点播 / 番剧 / 直播媒体源解析
      Toolkits/                     设置读写、光学尺寸字体（OpticalSizeFont）、播放地址优选
      ViewModels/                   MVVM 视图模型
    BiliCopilot.UI.Models/          共享模型与 StringNames / SettingNames
    BiliCopilot.Visor/              独立无边框横向滚动宿主（Native AOT）
  Native/
    BiliCopilot.Native/             Rust 原生库
tests/                              10 套单元测试
tools/                              原生编译、Release 打包、MSIX 签名与安装脚本
docs/                               截图、变更记录、任务台账与实验报告
```

## 构建与打包

环境：Windows 11、.NET 11 SDK（`11.0.100`）、Rust 工具链（`stable-x86_64-pc-windows-msvc`）、Windows SDK（`makeappx.exe` / `signtool.exe`）。

首次构建 x64 时，先恢复 [原生播放依赖](https://github.com/TravelLeobai/Bili.Copilot/releases/tag/native-rife-x64-e5e5a519cf16)。该版本附有本地 mpv 源码和构建补丁。脚本按仓库中的 JSON 清单校验压缩包和每个文件的 SHA-256，已有文件全部匹配时可离线运行。校验失败时会中止。仅需标准版时可显式传入 `-Standard`，此版本不提供原生 RIFE。ARM64 沿用标准版。

```powershell
# 克隆仓库（包含 externals/bili-kernel 子模块）
git clone --recursive https://github.com/TravelLeobai/Bili.Copilot.git
# 若已克隆但未初始化子模块：git submodule update --init --recursive

# 建议将 TEMP/TMP 指到剩余空间充足的盘（Release 打包签名约需 1 GB）
$env:TEMP = "E:\build-temp-dsh\tmp"; $env:TMP = "E:\build-temp-dsh\tmp"
$env:RUSTUP_HOME = "D:\rust\rustup"; $env:CARGO_HOME = "D:\rust\cargo"

# 恢复带 RIFE 的 libmpv、DirectML、ONNX Runtime、ggml、libwhisper、模型和 FFmpeg
pwsh -NoProfile -File scripts\Setup-LibMpv.ps1 -Platform x64 -IncludeFFmpeg

# 1) Rust 原生库
pwsh -NoProfile -File tools\build-native.ps1 -Configuration Release -RustupHome "D:\rust\rustup"

# 2) 整解串行构建（Debug）
cd src
D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false
```

### Release MSIX 打包（需 PowerShell 7 `pwsh`）

```powershell
pwsh -NoProfile -File tools\build-release.ps1 -RustupHome "D:\rust\rustup"   # -> dist\<sha12>\payload
pwsh -NoProfile -File tools\make-msix.ps1 -DistDir "dist\<sha12>" -NewVersion 2.3.68.68
# 安装/升级：pwsh -NoProfile -File tools\install-msix.ps1 -MsixPath "dist\<sha12>\msix\BiliCopilot.UI_2.3.68.68_x64.msix"
```

## 边界说明与致谢

- 视频、音频、封面、弹幕、评论版权归哔哩哔哩与对应 UP 主 / 版权方所有；本项目仅用于客户端界面与播放研究，不分发内容。
- Release `.msix` 使用自签名开发证书（`CN=Richasy`），安装前请自行确认是否信任随附 `.cer`。
- 沿用上游 **GPL-3.0** [LICENSE](LICENSE)。感谢 **云之幻** 的 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot) 与 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)，以及 **Richasy** 的 BiliKernel / MpvKernel、**Microsoft.UI.Reactor**、**DevWinUI**（MIT）、**BewlyCat**（参考评论过滤思路）与 **bilibili-ai-up-filter**（MIT，参考视频过滤思路）。
