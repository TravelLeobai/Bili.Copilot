# 哔哩助理（Bili.Copilot 自用版）

个人自用的哔哩哔哩 Windows 桌面客户端。**WinUI 3 + .NET 11（`net11.0-windows10.0.22621.0`）+ Microsoft.UI.Reactor**，播放走 libmpv，热点路径接了一部分 Rust 原生库。

当前版本 **2.3.68.63**，安装包见 [最新 Release](https://github.com/TravelLeobai/Bili.Copilot/releases/tag/v2.3.68.63)。

上游是 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot)（作者 **云之幻**），部分 UI 性能与失效收藏机制参考并移植自同源 GPL-3.0 分支 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)。本仓库是自用主线分支 `master`，问题与改动本仓库自行承担。

---

## 它现在能做什么

- **视频 / 番剧 / 直播 / 动态 / 消息 / 收藏 / 历史**：主壳与这些页面要么是 Reactor 声明式外壳，要么是 Reactor 与 XAML 混合；列表按视口与解码尺寸收着加载。
- **播放**：`Richasy.MpvKernel`（libmpv），surface 托管在独立 `MpvSurfaceService`，换集 / 换窗口不重建播放器实例；画质、音质、编码、步骤、倍速都在设置里手动选。
- **弹幕引擎**（`src/Native/BiliCopilot.Native/src/danmaku.rs`）：批量导入、滑窗去重合并、过滤、轨道碰撞分配、Seek 重建、可见窗口查询。原生库不可用时退回 C# 等价实现。
- **弹幕互动卡片**：关注引导 / 三连 / 评分弹幕；关注引导读取真实 UP 粉丝数且自己的视频不显示关注按钮，三连卡片复用点赞 / 投币 / 收藏 / 评论入口并带饼图，评分卡片为 5 分制、分段色条，按同一时间窗口的纯数字弹幕统计。
- **用户空间与合集**：视频 / 综合 / 订阅合集三栏；按时间 / 按热度排序（热度补全点赞数）；订阅合集复用收藏合集卡片与详情。
- **分集播放**：分 P 切换使用新播放快照并复用同视频详情，避免重新请求详情与章节；分集列表支持卡片视图 / 仅显示序号，选中项用 2px 强调色边框标记。
- **直播数据**（`live.rs`）：WebSocket 二进制帧切分、内建 zlib 解压、JSON 零拷贝扫描。
- **媒体索引**（`media_index.rs`）：字节区间合并 / 求差、MP4 Box 扫描、SIDX 解析、增量缓存区间索引。
- **媒体缓存代理与 CDN 恢复**：64 KiB 块缓存 + `ArrayPool`；代理按 `OwnerKey` 区分窗口；按发起播放时的画质快照续期，音轨 / 视频轨独立恢复，**不做自动画质 / ABR，不静默降档**。
- **帧插值**：原生 `vf_rife`（ONNX / DirectML）+ 720p 光流推理与原生全分辨率 D3D12 Warp 混合着色器（`rife_lite_fp16_flow.onnx`），支持 1.5×（`×3 + framestep=2`）/ 2× / 3×、60fps+ 自动旁路恢复、真实 GPU 名称识别，以及 NVIDIA VSR。已彻底移除 VapourSynth 运行库与回退路径。
- **空降助手**：SponsorBlock / Bilijump 云端库 / AI 识别（文本、音频）多来源，手动与自动跳转；还可驱动 B 站自带的弹幕时间戳跳转。
- **失效收藏恢复**：失效视频标记保留，App hints / BiliPlus / Jijidown 恢复管线。
- **设置页**：19 个二级分类，全部是 Reactor 卡片（一项一卡），左侧分类栏 + 顶部面包屑 + 固定搜索框（按名称与描述过滤设置项）。设置项只信「写了设置键、别处又真读了它」的这一条。
- **登录与凭据**：DPAPI 加密落盘（`LocalState\credentials.*.dat`），不把 Cookie / 令牌明文写 `LocalSettings`。
- **后台通知**：视频动态后台通知通过 Windows 后台任务触发；任务直接请求 Web 动态接口并用 DPAPI Cookie 读取登录态，不依赖 XAML / DI / gRPC。前台动态提醒同样走 Web 接口。

## 性能与功能现代化进展（2026-12-20 ～ 2026-12-21）

这一轮按「.NET 11 SIMD 全面挖掘 + Reactor.Advanced 深度应用 + RIFE 混合管线」持续推进，完整提交差异整理见 [CHANGELOG-v2.3.0-to-v2.3.4.md](docs/CHANGELOG-v2.3.0-to-v2.3.4.md)：

- **RIFE 混合管线与瘦身**：`Richasy/mpv` 的 `vf_rife.c` 接入 5 通道 Flow+Mask 模型与原生全分辨率 D3D12 Warp 着色器（`cs_hybrid_warp`），720p 推理光流时直接在源分辨率帧上扭曲混合；移除 VapourSynth 运行库与打包资产后 MSIX 体积从 `346.2 MB` 降至 `295.7 MB`。
- **Rust 原生扩展与 SIMD**：`danmaku.rs` 接管 Protobuf 批量解码与 pakku 风格 2-gram 余弦近文本合并；`live.rs` 新增 `op=3` 心跳/人气与 `json_fast` 零拷贝扫描（AVX2 加速）及 `adler32` SSSE3；`media_index.rs` 新增 `find_sidx_box` AVX2 扫描与 DASH 解析 `bili_dash_parse`。
- **.NET 11 新向量 API 与零分配**：生产热路径接入 `Vector256.Unzip` / `ConcatUpperLower` / `Dot<double>` 与 `Vector<int>`；Markdown、评论、直播互动消息、图片 URL、MPV 日志关键词等高频路径改为 `ReadOnlySpan` + `FrozenSet` / `FrozenDictionary` / `SearchValues` + `ArrayPool<double>` / `System.Threading.Lock`。
- **Reactor / 无障碍**：`PlayerShell` 与全部 19 个设置二级分类完成 Reactor 化（删掉 21 个旧 XAML 设置控件与 26 个死设置键）；`SettingsShell` 与 `VideoChapterPanel` 接入 `UseMemoCellsByKey`；`DanmakuCanvasBody` 转正 `Win2DAnimatedCanvas`（最高 240Hz）。
- **画质解锁与空降助手**：`bilihelper.cv` 回退补齐请求体与 `QualityUnlockShareToBackup` 开关、8s 独立探测预算；空降助手支持 `server_list` 并发测速 fallback 与弹幕时间戳细项开关。
- **IPv6**：已移除 `DisableIPv6` 全局开关、`IpV4Connector` 与按 AAAA 记录直接判死的逻辑，恢复 IPv6 支持；个别 CDN 节点不可达时仍由播放地址探活与回退机制换节点。

## 近期更新（v2.3.68.34 → v2.3.68.63）

- **弹幕互动卡片**：关注引导 / 三连 / 评分三类卡片；评分卡切换 5 分制与高 / 中 / 低分段色条；修复合并弹幕字重字宽、弹幕暂停刷新与播放器标题字号。
- **用户空间**：新增订阅合集分区，复用收藏合集；修复热度排序点赞数；恢复排序按钮圆角外框并按背景亮度自动选文字颜色。
- **播放器分集**：修复点击其他分 P 不切换、仅显示序号按钮重叠；选中分集改为普通背景 + 2px 强调色边框。
- **后台通知**：视频动态后台任务改为 Web 接口 + DPAPI Cookie，修复开关默认值与后台注册；应用关闭后由系统定时唤醒推送。

## 技术栈

- **.NET 11**（`net11.0-windows10.0.22621.0`，`LangVersion=preview`，`runtime-async=on`）
- **WinUI 3 / Windows App SDK**（`Microsoft.UI.Reactor` `0.1.0-preview.17` + `.Advanced`，Win2D）
- **Richasy.BiliKernel**（业务 API）、**Richasy.MpvKernel**（mpv）
- **Rust cdylib**（`bilicopilot_native.dll`：danmaku / live / media_index / kernel bridge）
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
pwsh -NoProfile -File tools\make-msix.ps1 -DistDir "dist\<sha12>" -NewVersion 2.3.68.63
# 安装/升级验证：pwsh -NoProfile -File tools\install-msix.ps1 -MsixPath "dist\<sha12>\msix\BiliCopilot.UI_2.3.68.63_x64.msix"
```

> Release 脚本包含中文注释，需用 PowerShell 7（`pwsh`）运行，不要用 Windows PowerShell 5.1。

## 开发时容易踩的坑

- **网络超时要留退路**：B 站部分接口/节点偶发超时；后台任务不要走需要 XAML/DI 的路径，视频动态通知直接走 Web 动态接口，章节等非关键请求不能阻塞起播；切分 P 复用同视频详情，别在取播放地址前重新拉详情和章节。
- **画质链路是红线**：不做自动画质 / ABR；`QualityUnlockService.cs` 此前被点名冻结过，改动前先确认用户是否松口。
- **图标**：Reactor 的 `Icon(string)` 只认 WinUI `Symbol` 枚举且静默丢弃非法名；要用 Fluent 图标就走 `FluentIcons.WinUI.SymbolIcon` + `XamlHostElement`。
- **无障碍**：卡片里的 `ToggleSwitch` / `ComboBox` 需要 `.AutomationName(标题)`，否则 UIA 拿不到名字（`ToggleSwitch` 在 UIA 里是 `ControlType.Button` + `ClassName=ToggleSwitch`）。

## 边界说明

- 视频、音频、封面、弹幕、评论版权归哔哩哔哩与对应 UP 主 / 版权方所有；本项目只做界面与播放，不分发内容、不破解付费内容。
- 使用本仓库代码或 Release 包产生的后果与原作者及哔哩哔哩官方无关。
- Release 的 `.msix` 用自签名开发证书（`CN=Richasy`），安装前请自行决定是否导入随附 `.cer`。

## 致谢与许可

沿用上游 **GPL-3.0** [LICENSE](LICENSE)。感谢 **云之幻** 的原版 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot) 与 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)，以及 Richasy 的 BiliKernel / MpvKernel、Microsoft 的 Reactor。
