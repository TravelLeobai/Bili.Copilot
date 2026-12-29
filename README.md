# 哔哩助理（Bili.Copilot 自用版）

[![Telegram 交流群](https://img.shields.io/badge/Telegram-%E5%8A%A0%E5%85%A5%E4%BA%A4%E6%B5%81%E7%BE%A4-26A5E4?style=flat&logo=telegram&logoColor=white)](https://t.me/+Rr2KLJ5-_eg1Mzdl)

个人自用的哔哩哔哩 Windows 桌面客户端。基于 **WinUI 3 + .NET 11（`net11.0-windows10.0.22621.0`）+ Microsoft.UI.Reactor + DevWinUI**，播放走 libmpv，热点路径接入了部分 Rust 原生库。

当前版本 **2.3.68.67**，安装包见 [最新 Release](https://github.com/TravelLeobai/Bili.Copilot/releases/tag/v2.3.68.67)，反馈交流见 [Telegram 群](https://t.me/+Rr2KLJ5-_eg1Mzdl)。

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

## v2.3.68.67 主要更新（相对 v2.3.68.66）

- **播放器右键菜单重构**：改为自定义 `Flyout`（对齐 Windows 11 原生比例与薄亚克力半透明背景，适配浅色/深色主题）；顶部新增左对齐快捷栏（重载 / 截图 / 发送弹幕 / 属性）；字幕设置与弹幕设置相邻整合为子菜单，空降行为与 CDN 优选（含视频/音频 PCDN 节点状态）及 NVIDIA 画质增强（VSR + RTX Video HDR）分组收拢；子菜单左侧新增带弹性动画的 `ElasticPill` 状态条；右键菜单在指针右下展开并随窗口边界自动调整。
- **真正的多层 `Layered` 图标**：取消统一 Accent 小圆点方案，重载 / 属性 / 切换节点 / 着色器直接复用 DevWinUI 内置 `App.ThemedIcons.*` 多层样式（`Refresh` / `Info` / `Actions.Sync` / `Settings.Experimental`），其余图标全部拆分为真实的 `Alt` / `Base` / `Accent` 语义图层。
- **视频侧栏顶部标签栏优化**：仅在视频播放页侧栏移除评论区内部冗余顶栏，将「最热/最新评论」`ComboBox` 移至顶部 `SelectorBar` 右侧独立列并支持鼠标滚轮左右平滑滚动（楼中楼回复时自动隐藏）。
- **画质解锁与 CDN 稳定性**：修复 `UnlockDashSelection` 误将 `*.mcdn.bilivideo.cn` 排在最前的 Bug，改为优先 `upos-*.bilivideo.com` 官方镜像并保留全部 `backupUrl` 与同档位其他编码流；视频与音轨验活改为并发探测与并行换镜像（`TryRebindAsync`），验活失败自动驱逐坏缓存；确立「画质解锁返回地址高于其他一切 PCDN」策略，避免未验活的 `mcdn:8082` 覆盖解锁音轨导致无声/加载失败；持久化 CDN 选择并按视频/音频偏好分别汇报路由。
- **播放器渲染、步骤中心与互动修复**：修复 VSR / 着色器记忆加载（出帧后再按视频单独应用、重载前摘除旧滤镜）；步骤中心 `StatusCenter` 区分失败 / 警告 / 跳过图标；投票互动弹幕复用 `CommentVotePanel`；修复发评论与取消关注闪退（恢复 `PageProgressRingStyle` 并兜住 `TipPopup RO_E_CLOSED`）。
- **头像、动态与加载动效**：新增 `ShimmerAvatar` 并统一头像加载与 `DevWinUI.Shimmer` 占位；弹幕列表匿名头像改用 `DevWinUI.Gravatar` 并修复滚轮被空状态层遮挡；「正在分析观看兴趣…」替换为 `DevWinUI.TypingIndicator` 气泡跳动圆点控件。

---

## v2.3.68.66 主要更新（相对 v2.3.68.65）

- **一键三连蓄力动画**：长按点赞键时点赞、投币、收藏三枚圆形进度条同步蓄力，蓄满松开三枚图标同时播放 DevWinUI `BubbleView` 气泡爆裂动画（未蓄满提前松开则同步取消；点按提示弹窗触发同理）。
- **播放器步骤中心（DevWinUI `StatusCenter`）**：将右上角「AI 跳过」选项整合至播放器右键菜单并新增 `NVIDIA RTX Video HDR` 实时开关；右下角新增圆形 `StatusCenter` 按钮（常态透明度与其它按钮一致，展开着色与「弹」按钮统一，原生 `App.ThemedIcons.StatusCenter` 图标，进行中带外圈旋转 `ProgressRing` + 计数 `InfoBadge` 动画并自动高对比适配）；弹窗卡片采用 DevWinUI `StatusCenterItem` 布局，每条带着色分类角标，仅记录当前视频内操作，右上角显示本期 AI 消费预估，支持单条移除、清空与脱敏导出 `.log`。
- **画质解锁历史日志与分页**：新增成功/失败解锁记录（含封面、标题、UP 主、BV 号、失败原因与导出），打开弹窗自动异步回填缺失元数据；`AI 屏蔽与字幕广告日志` 与 `画质解锁历史日志` 统一接入 `DevWinUI.PagerControl`（ComboBox 模式，每页 20 条）并修复底部页脚截断。
- **AI 每日使用热力图与外观细节**：直接扩充原生 `PART_Tip` 展示当日合计与各功能消费明细，按可视边界自动左翻/钳制避免裁切；完善 `BackgroundVsrPlayer` 守护与滤镜挂载顺序；补充直播面板响应式布局与直播弹幕表情解析；移除搜索框与 `SelectorBar` 之间多余标题行；统一补齐空状态主题图标与动态光学字号（`opsz`）适配。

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
pwsh -NoProfile -File tools\make-msix.ps1 -DistDir "dist\<sha12>" -NewVersion 2.3.68.65
# 安装/升级：pwsh -NoProfile -File tools\install-msix.ps1 -MsixPath "dist\<sha12>\msix\BiliCopilot.UI_2.3.68.65_x64.msix"
```

## 边界说明与致谢

- 视频、音频、封面、弹幕、评论版权归哔哩哔哩与对应 UP 主 / 版权方所有；本项目仅用于客户端界面与播放研究，不分发内容。
- Release `.msix` 使用自签名开发证书（`CN=Richasy`），安装前请自行确认是否信任随附 `.cer`。
- 沿用上游 **GPL-3.0** [LICENSE](LICENSE)。感谢 **云之幻** 的 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot) 与 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)，以及 **Richasy** 的 BiliKernel / MpvKernel、**Microsoft.UI.Reactor**、**DevWinUI**（MIT）、**BewlyCat**（参考评论过滤思路）与 **bilibili-ai-up-filter**（MIT，参考视频过滤思路）。
