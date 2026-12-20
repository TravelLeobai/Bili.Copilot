# 哔哩助理（Bili.Copilot 自用版）

个人自用的哔哩哔哩 Windows 桌面客户端。**WinUI 3 + .NET 11（`net11.0-windows10.0.22621.0`）+ Microsoft.UI.Reactor**，播放走 libmpv，热点路径接了一部分 Rust 原生库。

上游是 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot)（作者 **云之幻**），部分 UI 性能与失效收藏机制参考并移植自同源 GPL-3.0 分支 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)。本仓库是自用主线分支 `master`，问题与改动本仓库自行承担。

---

## 它现在能做什么

- **视频 / 番剧 / 直播 / 动态 / 消息 / 收藏 / 历史**：主壳与这些页面要么是 Reactor 声明式外壳，要么是 Reactor 与 XAML 混合；列表按视口与解码尺寸收着加载。
- **播放**：`Richasy.MpvKernel`（libmpv），surface 托管在独立 `MpvSurfaceService`，换集 / 换窗口不重建播放器实例；画质、音质、编码、步骤、倍速都在设置里手动选。
- **弹幕引擎**（`src/Native/BiliCopilot.Native/src/danmaku.rs`）：批量导入、滑窗去重合并、过滤、轨道碰撞分配、Seek 重建、可见窗口查询。原生库不可用时退回 C# 等价实现。
- **直播数据**（`live.rs`）：WebSocket 二进制帧切分、内建 zlib 解压、JSON 零拷贝扫描。
- **媒体索引**（`media_index.rs`）：字节区间合并 / 求差、MP4 Box 扫描、SIDX 解析、增量缓存区间索引。
- **媒体缓存代理与 CDN 恢复**：64 KiB 块缓存 + `ArrayPool`；代理按 `OwnerKey` 区分窗口；按发起播放时的画质快照续期，音轨 / 视频轨独立恢复，**不做自动画质 / ABR，不静默降档**。
- **帧插值**：DirectML RIFE（FP16 / FP32）与 NVIDIA VSR，按显存与硬件能力选模型。
- **空降助手**：SponsorBlock / Bilijump 云端库 / AI 识别（文本、音频）多来源，手动与自动跳转；还可驱动 B 站自带的弹幕时间戳跳转。
- **失效收藏恢复**：失效视频标记保留，App hints / BiliPlus / Jijidown 恢复管线。
- **设置页**：19 个二级分类，全部是 Reactor 卡片（一项一卡），左侧分类栏 + 顶部面包屑 + 固定搜索框（按名称与描述过滤设置项）。设置项只信「写了设置键、别处又真读了它」的这一条。
- **登录与凭据**：DPAPI 加密落盘（`LocalState\credentials.*.dat`），不把 Cookie / 令牌明文写 `LocalSettings`。

## 性能现代化进展（2026-12-20）

这一轮按「.NET 11 SIMD 全面挖掘 + Reactor.Advanced 深度应用」的清单在逐项落：

- **SIMD**：`DanmakuDensityCurveToolkit` 分桶最大值扫描用 `Vector<int>` 8 路并行；Rust `media_index.rs` 的 sidx 字节扫描加 AVX2 路径（`is_x86_feature_detected!` + 标量回退）；`live.rs` 的 `adler32` 加 SSSE3 向量路径 + 一致性测试。本机探针：Vector128/256 加速、Vector512 无硬件支持（Ryzen 7 5800H，AVX2/FMA 有，AVX-512/AVX-VNNI 无）。
- **零分配**：Markdown（`TagToType` / `IsHeading` / `HtmlWriter` / `ToLanguage` / `MyHeading` / `MyBlock`）、`CommentPanel`、`AppToolkit`、`LiveInteractionViewModel`、`ImageUrlToolkit` 等一批 `ToLower()` / `Substring` / `Split` 改成 `ReadOnlySpan` + `FrozenSet` / `FrozenDictionary` / `SearchValues`。
- **运行时 API**：`MediaBufferProxy` 响应头 `StringBuilder` 池（上限 1024）、`NativeDanmakuPerfMeter.Percentiles` 排序副本 `ArrayPool<double>`、`FirstChanceExceptionDiagnostics` 用 `CollectionsMarshal.GetValueRefOrAddDefault`、`VoteService` 已投缓存改 `(cid, voteId)` 元组键、`NativeDanmakuCanvas` 帧交换锁改 `System.Threading.Lock`、`AppViewModel`/`MainWindow`/`CommandDanmakuService` 接 `LoggerMessage` 源生成与 `TimeProvider`。
- **Reactor / 无障碍**：设置页 19 个分类全 Reactor 卡片（搜索框过滤、卡片 Toggle/Choice 补 `AutomationName`）；`DanmakuCanvasBody` 已用 `Win2DAnimatedCanvas`（`TargetFps = Max(60, Min(panelHz, 240))`、`UseSharedDevice`）；`LoadingView` 复用 XAML `LoadingWidget`。
- **弹幕处理（pakku 风格）**：弹幕面板新增「合并重复弹幕（相似合并）」「相似度阈值」「合并角标（×N）」「同屏密度上限」「同类弹幕处理（2333/666/fff/hhh）」。合并核心在 Rust（2-gram 词频余弦 + 20s 时间窗；文本相同则直接合并，同形规则由开关控制），合并角标只在绘制/测量文本里追加 ×N，不改源 Text；密度上限落到引擎 RollingDensity，由 Rust 在 rebuild_tracks 里过滤。
- **仍待做**：WS‑B 的 Channels(已有一处直播有界队列)/Pipelines、WS‑C 的 ObjectPool 更多点与 TimeProvider 注入、WS‑E 的 Reactor Keyed Reconciliation / `UseRef` / `UseResource` / 原生性能追踪、WS‑H 集成验收（Debug + UIA + Release + push）。WS‑F（ReadyToRun）与 WS‑D 的 D3D12 评估已取消。
- **IPv6 相关**（本机 IPv6 出口不通）：`PlayUrlOptimizer` 探活拒掉有 AAAA 的 CDN 主机；`GlobalDependencies` 反射把 `BiliKernel` 的 `BiliHttpClient` 换成强制 IPv4 的 `HttpClient`；`.NET` 侧走 `IpV4Connector`。

## 技术栈

- **.NET 11**（`net11.0-windows10.0.22621.0`，`LangVersion=preview`，`runtime-async=on`）
- **WinUI 3 / Windows App SDK**（`Microsoft.UI.Reactor` `0.1.0-preview.17` + `.Advanced`，Win2D）
- **Richasy.BiliKernel**（业务 API）、**Richasy.MpvKernel**（mpv）
- **Rust cdylib**（`bilicopilot_native.dll`，纯 `std`）
- **CommunityToolkit.Mvvm**、**Serilog**、**xUnit / MSTest**

## 仓库结构

```text
src/
  Desktop/
    BiliCopilot.UI/                 主程序（WinUI 3，MSIX）
      Reactor/                      Reactor 外壳 / 面板 / 设置卡片（SettingsShell、SettingsCards、…）
      Controls/                     剩余 XAML 控件（Danmaku / Player / Comment / Core …）
      Services/                     缓存代理、CDN 恢复、直播、RIFE/VSR、通知、凭据、IPv4 连接器
      Resolvers/                    点播 / 番剧 / 直播媒体源解析
      Toolkits/                     设置读写、播放地址优选（PlayUrlOptimizer）等
      ViewModels/                   MVVM 视图模型
    BiliCopilot.UI.Models/          共享模型与 StringNames 资源键
    BiliCopilot.Visor/              独立无边框横向滚动宿主（Native AOT）
  Native/
    BiliCopilot.Native/             Rust：danmaku / live / media_index / jump_time
tests/                              10 套测试（MediaCache、LiveParser、Danmaku、BizGpu、MpvCacheOptions、Notify …）
tools/                              原生编译、Release 打包、MSIX、UIA 辅助、RIFE 基准
docs/                               任务台账（TASK-LEDGER.md）、交接与实验记录、执行提示词（prompts/）
procedures/                         踩坑卡
```

## 构建

环境：Windows 11、.NET 11 SDK（`11.0.100`）、Rust 工具链（`stable-x86_64-pc-windows-msvc`）、Windows SDK（`makeappx.exe` / `signtool.exe`）。

```powershell
$env:TEMP = "D:\temp"; $env:TMP = "D:\temp"
$env:RUSTUP_HOME = "D:\rust\rustup"; $env:CARGO_HOME = "D:\rust\cargo"

# 1) Rust 原生库（测试 + 编译 + 同步到 bin）
pwsh -NoProfile -File tools\build-native.ps1 -Configuration Release -RustupHome "D:\rust\rustup"

# 2) 整解串行构建（单工程会缺 ResourceGenerator 生成的 StringNames）
cd src
D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false
```

**构建前先关掉正在跑的 `BiliCopilot*` 进程**，否则 MSB3027/MSB3021 文件锁；还撞 `PRI210 File move failed` 就删掉 `src\_build\x64\Debug\BiliCopilot.UI\bin\resources.pri` 再 build。

### 跑一把（开发机）

```powershell
Add-AppxPackage -Register "src\_build\x64\Debug\BiliCopilot.UI\bin\AppxManifest.xml" -ForceUpdateFromAnyVersion -ForceApplicationShutdown
Start-Process "shell:AppsFolder\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46!App"
```

### 测试

```powershell
cargo test --manifest-path src\Native\BiliCopilot.Native\Cargo.toml
dotnet test tests\BiliCopilot.BizGpu.Tests\BiliCopilot.BizGpu.Tests.csproj -c Debug
dotnet run --project tests\MediaCache.Tests\MediaCache.Tests.csproj -c Debug -p:Platform=x64
# 其余 8 套（LiveParser / Danmaku / CommentPoll / Diagnostics / Moment / MpvCacheOptions / Notify / CredentialStore）同目录
```

### Release 打包

```powershell
pwsh -NoProfile -File tools\build-release.ps1 -RustupHome "D:\rust\rustup"   # → dist\<sha12>\payload
pwsh -NoProfile -File tools\make-msix.ps1 -DistDir "dist\<sha12>" -NewVersion 2.3.0.0
Add-AppxPackage -Register "dist\<sha12>\msix\layout\AppxManifest.xml" -ForceUpdateFromAnyVersion
```

## 开发时容易踩的坑

- **本机 IPv6 出口不通**：`App.xaml.cs` 里 `AppContext.SetSwitch("System.Net.DisableIPv6", true)`，`.NET` 侧走 `IpV4Connector.ConnectAsync` 强制 IPv4；`GlobalDependencies` 把 `BiliKernel` 的 `BiliHttpClient._client` 也换成强制 IPv4 的 `HttpClient`（否则直播 / 动态 / 消息接口 30 秒超时）；`PlayUrlOptimizer` 探活时会**拒掉有 AAAA 记录的 CDN 主机**（mpv / libcurl 先试 AAAA 直接 SSL connect error，且不回退 IPv4）。
- **画质链路是红线**：不做自动画质 / ABR；`QualityUnlockService.cs` 此前被点名冻结过，改动前先确认用户是否松口。
- **图标**：Reactor 的 `Icon(string)` 只认 WinUI `Symbol` 枚举且静默丢弃非法名；要用 Fluent 图标就走 `FluentIcons.WinUI.SymbolIcon` + `XamlHostElement`。
- **无障碍**：卡片里的 `ToggleSwitch` / `ComboBox` 需要 `.AutomationName(标题)`，否则 UIA 拿不到名字（`ToggleSwitch` 在 UIA 里是 `ControlType.Button` + `ClassName=ToggleSwitch`）。

## 边界说明

- 视频、音频、封面、弹幕、评论版权归哔哩哔哩与对应 UP 主 / 版权方所有；本项目只做界面与播放，不分发内容、不破解付费内容。
- 使用本仓库代码或 Release 包产生的后果与原作者及哔哩哔哩官方无关。
- Release 的 `.msix` 用自签名开发证书（`CN=Richasy`），安装前请自行决定是否导入随附 `.cer`。

## 致谢与许可

沿用上游 **GPL-3.0** [LICENSE](LICENSE)。感谢 **云之幻** 的原版 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot) 与 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)，以及 Richasy 的 BiliKernel / MpvKernel、Microsoft 的 Reactor。
