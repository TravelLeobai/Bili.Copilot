# 变更整理：v2.3.0 → v2.3.4（2026-12-14 ～ 2026-12-21）

本文档整理自 `v2.3.0` 标签之后至 `77d9f39` 的 **212 个非合并提交**（以及配套的原生 `libmpv-2.dll` 混合管线编译集成），按主题归档改动内容、关键提交与工程收益。

---

## 1. RIFE 混合插帧管线与 VapourSynth 清理

- **混合管线（720p DirectML 光流 + 原生全分辨率 D3D12 Warp 着色器）**：
  - 提取 5 通道（4 通道双向光流 + 1 通道遮罩）模型 `src/Desktop/BiliCopilot.UI/Assets/libmpv/x64/models/rife_lite_fp16_flow.onnx`（5,270,336 B）。
  - 在 `Richasy/mpv` 分支编译 `cs_hybrid_warp.hlsl` → `cs_hybrid_warp.dxil.h`，并在 `video/filter/vf_rife.c` 中支持 5 通道输出：当 `preScaleHeight > 0`（如 720p）时，DirectML 仅在缩放分辨率上推理光流与遮罩，随后由 D3D12 Compute Shader 直接在原始分辨率输入纹理（`zc_pack_in_tex_prev` / `zc_pack_in_tex_cur`）上执行双线性 Warp 与融合，避免全帧放大带来的糊化。
  - `FrameInterpolationService.ResolveModelPath` 在 `preScaleHeight > 0` 时自动优先选用 `rife_lite_fp16_flow.onnx`。
- **1.5× 插帧、自动旁路与真实设备名**（`9e67283`、`7851492`）：
  - 新增 `FrameInterpolationFactor.X1_5`，走原生 `vf_rife`（`multiplier=3` + `lavfi=[framestep=2]` 抽掉一半中间帧）。
  - 检测到视频源帧率 ≥ 60fps 时自动旁路插帧，低于 60fps 时自动恢复原设置。
  - 识别并展示真实 GPU 适配器名称，修正模型选项标签口径。
- **彻底移除 VapourSynth 方案**（`77d9f39`）：
  - 删除 `BiliCopilot.UI.csproj`、`App.xaml.cs`、`FrameInterpolationService.cs`、`PlayerViewModel.Statistics.cs` 及 `tools/*.ps1` 中的 VapourSynth 运行库检测、环境注入、`bili-rife.vpy` 生成与回退逻辑，并移除 `tools/fetch-vapoursynth.ps1` 与 `Assets/vapoursynth/`。
  - 原生 `vf_rife` 或 `.onnx` 模型不可用时直接回退 mpv 内置补帧；MSIX 安装包从 `346.2 MB`（`1020` 项）缩减至 `295.7 MB`（`689` 项）。

---

## 2. 弹幕引擎：Rust 原生计算、Win2D 图集与 pakku 风格去重

- **Rust 计算下沉与单调时钟同步**（`bee047e`、`e9ae525`、`2c27ed3`、`8d6ebec`、`b491a00`）：
  - Rust `danmaku.rs` 接管弹幕 Protobuf 批量解码与预处理、时间索引、轨道分配、碰撞检测、Seek 重建与跳转时间文本解析；同 y 轨道占用表跨模式（滚动/逆向/顶部/底部）互相避让，消除重叠。
  - C# 侧改由「播放时钟锚点 + 单调时钟」推导位置；修复窗口大小变化后重下发视口宽高（120ms 合并）与暂停时只记锚点不推进窗口（`84d3034`）。
- **Win2D 绘制与 `Reactor.Advanced` 画布**（`8ceff41`、`167867a`、`08bef1b`、`f35d208`、`011de5e`、`2560d23`、`fcacc2f`）：
  - 绘制层改为文字纹理缓存 + `CanvasSpriteBatch` 批量提交，三缓冲指针轮换（`SetFrame`），图集页上限扩至 12 页并支持栅格缓存 blit 与页池复用。
  - `Win2DAnimatedCanvas` 转正为默认弹幕画布，刷新率按显示器最高对齐至 `240Hz`。
- **pakku 风格弹幕处理**（`ffa6528`、`248c86b`、`88a4afc`、`eaf6a5d`）：
  - Rust 侧实现 2-gram 词频余弦 + 20s 时间窗近文本合并与 `233/666/f/h` 同形归一（`bili_danmaku_merge_similar_sorted`）。
  - C# 弹幕面板新增「合并重复弹幕」「相似度阈值」「合并角标（`×N`，只改绘制/测量文本不改源文本）」「同屏密度上限（`RollingDensity`）」「同类弹幕处理」控件并全部接入生效。

---

## 3. Rust 原生引擎扩展与 SIMD 向量化

- **新增原生解析路径**（`2c27ed3`、`37aa5f4`、`25c72cf`、`a31d26c`）：
  - `live.rs`：WebSocket 二进制帧切分、`op=3` 心跳/人气提取、内建 zlib 解压、`adler32` SSSE3 向量路径（含 0..48 长度与 3000 字节一致性测试）。
  - `json_fast`：零拷贝 JSON 扫描（AVX2 加速路径 + 标量基线），用于评论楼层级提取。
  - `media_index.rs`：`find_sidx_box` 兜底字节扫描 AVX2 路径、DASH 解析 `bili_dash_parse`。
- **.NET 11 SIMD 与零分配**（`41b9f3e`、`42f59e6`、`dd27854`～`7b72630`）：
  - `Vector256.Unzip`（密度峰值 `MaxCount`）、`Vector256.ConcatUpperLower`（`MediaSegmentIndex` 前缀和）、`Vector256.Dot<double>`（`NativeDanmakuPerfMeter.Mean`）、`Vector<int>`（分桶最大值扫描）。
  - Markdown、评论、直播互动消息、图片 URL、MPV 日志关键词、`IdToolkit`、`MediaByteRanges` 等高频路径改用 `ReadOnlySpan`、`FrozenSet` / `FrozenDictionary`、`SearchValues<char/string>`、`ArrayPool<double>`、`ConcurrentBag<StringBuilder>`、`System.Threading.Lock`、`CollectionsMarshal.GetValueRefOrAddDefault`、`LoggerMessage` 源生成与 `TimeProvider`。

---

## 4. Reactor 页面重构与设置页彻底升级

- **播放器外壳 Reactor 化**（`44d9501`）：`PlayerShell` 完整迁移至 Reactor，保留 `PlayerOverlay` 作为 `XamlHostElement` 宿主；跳过提示与跳过日志浮层由 `SkipPromptOverlay` / `AdSkipLogOverlay` 承载（`4e40e9b`、`20a06e8`）。
- **设置页全 Reactor 卡片化**（`fd63a9d`～`d6a0713`、`53be88c`、`8575864`、`bba5ade`）：
  - 19 个二级分类全部改为 Reactor 单项卡片，配合顶部 `BreadcrumbBar`、侧栏固定搜索框与 `AutomationName` 无障碍名称。
  - 删除 21 个旧 XAML 设置控件（42 个文件）与 26 个无引用死设置键，移除未接入的「AI 平台」分类。
  - `SettingsShell` 与 `VideoChapterPanel` 引入 `UseMemoCellsByKey`，`VideoSeasonPanel` / `LiveSidePanel` 使用 `UseElementRef` + `OnMount/OnUnmount`，弹幕/直播/评论列表补齐稳定 Key 与越界保护（`3ca4a21`）。

---

## 5. 播放稳定性、CDN/IPv6 修复、画质解锁与空降助手

- **IPv6 不通环境兼容**（`60d3e2a`、`b82fe4c`）：`PlayUrlOptimizer` 探活拒掉含 `AAAA` 记录的 CDN 主机；`BiliKernel` 内部 `BiliHttpClient` 替换为强制 IPv4 的 `HttpClient`，解决直播/动态/消息接口 30 秒超时与 SSL connect error。
- **不使用 P2P 节点**（`1bf4ff3`）：开启时剔除 PCDN 候选并用官方 CDN 备用地址替换非官方主地址。
- **画质解锁与备用源回退**（`49ec6d3`、`16bef3a`）：探测/验活独立 8s 预算，避免迟到取消误判；`bilihelper.cv` 回退默认复用个人数据并补齐 `{ui, url, body, iic}` 请求体，提供 `QualityUnlockShareToBackup` 开关。
- **空降助手升级**（`62bf0aa`）：从上游 `BilibiliSponsorBlock/server_list` 拉取服务器列表，支持多服务器并发测速与按延迟 fallback，并将 B 站弹幕时间戳识别跳过做成可配置细项开关。
- **生命周期与存储可靠性**（`429b10c`、`d9c9f0a`、`0a968e7`、`bfba177`）：修复 SMTC 释放顺序、收口 mpv 实例换代检查、用户状态文件改原子替换、弹幕分片失败风暴增加并发/退避/预算控制。

---

## 6. 工程化、测试与 NativeAOT/R2R

- **MVVM 与依赖清理**（`5292ab9`、`068f562`、`9120a91`、`2ede5ab`）：`CommunityToolkit.Mvvm` 固定 `8.4.0` 并迁移 `[ObservableProperty]` 为 `partial` 属性，删除 7 个未引用包，修复 `BizGpu.Tests` 与 `Notify.Tests`。
- **R2R 与 AOT 打包**（`ec70362`、`2f67bf3`、`e802f5b`、`71b6361`）：Release 默认启用 ReadyToRun，新增 `tools/make-msix-aot.ps1`。
