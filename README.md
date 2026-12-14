# 哔哩助理（Bili.Copilot 自用版）

个人自用的 B 站 Windows 桌面客户端。基于 **.NET 11**（`net11.0-windows10.0.22621.0`，`runtime-async=on`）、**WinUI 3 / Windows App SDK 2.7**、**Microsoft.UI.Reactor**（声明式 UI 与 XAML 混合）、**libmpv** 播放内核与 **Rust 原生计算库**（`bilicopilot_native.dll`）。

上游是 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot)（作者 **云之幻**），部分 UI 性能与失效收藏机制参考并移植自同源 GPL-3.0 分支 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent)。本仓库为自用主线分支 `master`，问题与改动均由本仓库自行承担。

---

## 边界说明

- **内容版权**：视频、音频、封面、弹幕、评论归哔哩哔哩与对应 UP 主、版权方所有；本项目仅处理界面与播放，不提供下载分发或付费内容破解。
- **个人自用**：使用本仓库代码或 Release 包产生的后果与原作者及哔哩哔哩官方无关。
- **安装包说明**：GitHub Release 提供的 `.msix` 使用自签名开发证书（`CN=Richasy` / `B1F108E7…`），安装前需自行决定是否导入随附 `.cer` 至 `CurrentUser\Root` 并开启开发者模式（开发机也可直接松散注册 `msix/layout`）。

---

## 当前版本（v2.3.0）核心特性

### 1. Rust 原生计算引擎（`src/Native/BiliCopilot.Native`）

通过 `.NET` 源生成 `[LibraryImport]`（C ABI 定长结构 + 调用方缓冲，全路径 `catch_unwind` 防跨界 panic）接入，原生库不可用时自动退回 C# 等价实现：

- **弹幕计算引擎（`danmaku.rs`）**：批量导入、20 秒滑窗 $O(n)$ 去重合并、排序、模式/关键词哈希/颜色过滤、滚动/顶部/底部/逆向轨道碰撞分配与 Seek 重建、可见窗口二分查询、高级弹幕轨迹与透明度插值、`O(n)` 密度曲线分桶。
- **直播数据处理引擎（`live.rs`）**：B 站直播 WebSocket 二进制帧切分与显式栈遍历、纯 Rust RFC 1950/1951 Zlib 解压、配合托管侧 `BrotliDecoder` 池化解压及 UTF-8 JSON 零拷贝扫描批量提取（单次 FFI 写入扁平结构数组与 String Arena）。
- **媒体索引与区间引擎（`media_index.rs` + `lib.rs`）**：字节区间合并/求差（有序输入零堆分配）、MP4 Box 扫描（32/64-bit 及 EOF）、SIDX v0/v1 解析与时间↔字节映射、持久化增量缓存区间索引（`buffered_ahead` / 缺口查询 / 预取候选）。

### 2. 媒体缓存代理与 CDN 恢复

- **64 KiB 块缓存 + `ArrayPool<byte>.Shared`**：缓存块低于 85 KB LOH 阈值并池化上游读取缓冲，降低托管堆峰值与 GC 压力。
- **多窗口隔离**：代理 `OwnerKey` 携带窗口/解析器实例标识（`player:{bvid}:{cid}:{instanceToken}`），同一视频多开播放窗口时关闭或切集互不误杀登记。
- **无降档续期与 A/V 独立恢复**：按发起播放时的 `qn` / `codecid` / 清晰度签名快照续期（`MediaPlaybackRecovery` + `MediaAddressRefresher`），支持同实体备用节点轮换；不做自动画质 / ABR，不静默降档，不因单轨故障牵连另一轨。

### 3. 帧插值（DirectML RIFE 混合精度 FP16 / VSR）

- **DirectML 混合精度 FP16 优化（`tools/rife-inference-bench/optimize_fp16.py`）**：折叠 `Conv * beta` 常量乘法，清理动态形状 `value_info` 避免 DML `0x80070057`，保留输入输出、`Resize` `scales` 与 `GridSample` 坐标算术在 FP32、主干卷积与激活转 FP16（`rife_lite_fp16.onnx` 5.03 MB / `rife_fp16.onnx` 10.85 MB，`PSNR ≈ 67.0 dB`）。
- **播放器集成与 GPU 策略**：`FrameInterpolationService` 优先加载 `*_fp16.onnx` 并回落原版 FP32；支持 RIFE 重挂后将 NVIDIA VSR（`@NVvsr`）顶回链尾；支持按 DXGI 适配器显存与硬件能力选择 `Auto` / `HighQuality` / `Fast` 渲染配置（`MpvRenderProfilePolicy`）。
- **实测边界（RTX 3070 Laptop）**：`scale=1.0`（`1920×1080` padding 至 `1088×1920`）下，`mpv` `vf_rife` `zerocopy=yes` 已可稳定运行不崩溃，推理耗时 `P50 = 42.49 ms`（纯 DML IO-Binding `38.18 ms`，较原 FP32 保守路径 `83.40 ms` 提升约 2 倍，但仍高于 `33.3 ms` 的 60fps 硬件预算）；`scale=0.667`（720p）下达 `P50 = 26.54 ms / 60.05 fps`。

### 4. 播放器生命周期与交互

- **防崩溃释放契约（`PlayerViewModel.KernelQuiesce.cs`）**：换代关闸（`BumpClientGeneration`）+ 封闸排空在飞内核调用与被放弃的初始化任务（`QuiesceKernelAsync`）+ 延后安全拆除，避免 `mpv_destroy` 与线程池闭包撞悬空句柄。
- **设备丢失与重入防护**：设备丢失后复用 surface 并重指 `GpuNext` 输出；拆 surface 连带释放共用 client 时自动重建一次 client；重建前先解绑旧 SMTC 与释放旧 `MediaPlayer`。
- **表面交互与设置**：`MpvSurfaceService` 为所有 `class=mpv` 子窗口设置 `WS_EX_TRANSPARENT` 并读回校验；修复属性浮层 `MaxHeight` 绑定问题与起始音量为 0 回填 100。

### 5. UI 性能、Reactor 与业务功能

- **Reactor 细粒度订阅**：保留已验收的搜索结果页（`SearchShell`）不动；引入 `ReactiveComponentBase`（`UsePropertySubscription` / `UseCollectionSubscription`），移除其余 9 个主要 Reactor 外壳/面板中的 `UseObservableTree` 整树订阅，配合 `ShimmerLayout` 可见性门控与滚动节流。
- **`AnimatedIcon` 交互升级**：新增 `AnimatedIconHelper`，为播放器顶栏/控制条、搜索框、直播侧栏、AI 选择器及主壳返回按钮接入带 `FallbackIconSource` 的 `AnimatedIcon`。
- **业务与安全**：
  - **失效收藏恢复**：支持失效视频标记保留、App hints / BiliPlus / Jijidown 恢复管线、临时缓存与轻量化遮罩（`Services/Favorites`）。
  - **弹幕与空降**：高刷屏弹幕步长对齐显示器刷新率（封顶 120Hz）、高能进度条、画面内互动弹幕卡片渲染（只读展示，B 站无公开视频内嵌投票提交接口）、空降助手 v2 多节点与 OTA。
  - **安全与通知**：DPAPI 凭据加密落盘；后台通知区分用户取消与连接超时；单实例重定向防僵尸进程。

---

## 技术栈与仓库结构

- **.NET 11**（`net11.0-windows10.0.22621.0`，`Features=runtime-async=on`）· **WinUI 3**（Windows App SDK 2.7 / Win2D 1.4）· **Microsoft.UI.Reactor** · **CommunityToolkit.Mvvm**
- **Rust cdylib**（`src/Native/BiliCopilot.Native`，pure `std`，`panic = "unwind"`）· **Richasy.MpvKernel** · **Richasy.BiliKernel**

```text
src/
  Desktop/
    BiliCopilot.UI/                 主程序（WinUI 3，单项目 MSIX）
      Controls/                     XAML 与混合控件（Danmaku / Player / Favorites / Settings / Core）
      Reactor/                      Reactor 声明式外壳与细粒度订阅钩子
      Services/                     媒体缓存代理、CDN 恢复、直播通道、失效收藏恢复、RIFE/VSR、通知与安全
      Resolvers/                    点播 / 番剧 / 直播媒体源与历史解析
      ViewModels/                   MVVM 视图模型
    BiliCopilot.UI.Models/          共享模型与设置/资源键（netstandard2.0）
    BiliCopilot.Visor/              独立无边框播放器宿主（Native AOT）
  Native/
    BiliCopilot.Native/             Rust 原生计算引擎（range / danmaku / live / media_index）
tests/                              10 套单元测试与对比基准（net11.0）
tools/                              原生编译、Release 发布、MSIX 打包、RIFE 基准与验证脚本
docs/                               任务台账（TASK-LEDGER.md）、实验记录与交接文档
procedures/                         构建与真机验证踩坑卡
```

---

## 构建与打包

环境要求：Windows 11、.NET 11 SDK（`11.0.100`）、Rust 工具链（`stable-x86_64-pc-windows-msvc`）、Windows 10/11 SDK（含 `makeappx.exe` / `signtool.exe`）。

### 1. 编译 Rust 原生库与 Debug 整解

```powershell
$env:TEMP = "E:\temp"; $env:TMP = "E:\temp"
$env:RUSTUP_HOME = "D:\rust\rustup"; $env:CARGO_HOME = "D:\rust\cargo"

# 1) 测试并编译 bilicopilot_native.dll，同步到 bin
pwsh -NoProfile -File tools\build-native.ps1 -Configuration Release -RustupHome "D:\rust\rustup"

# 2) 必须整解串行构建（单项目构建会缺少 ResourceGenerator 生成的 StringNames）
cd src
D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false
```

### 2. 运行测试

```powershell
# Rust 单元测试（37 项）
cargo test --manifest-path src\Native\BiliCopilot.Native\Cargo.toml

# C# 测试与基准（共 10 套）
dotnet run --project tests\MediaCache.Tests\MediaCache.Tests.csproj -c Debug -p:Platform=x64
dotnet run --project tests\BiliCopilot.LiveParser.Tests\BiliCopilot.LiveParser.Tests.csproj -c Release
dotnet run --project tests\BiliCopilot.Danmaku.Tests\BiliCopilot.Danmaku.Tests.csproj -c Release
dotnet test tests\BiliCopilot.BizGpu.Tests\BiliCopilot.BizGpu.Tests.csproj -c Debug
dotnet test tests\BiliCopilot.CommentPoll.Tests\BiliCopilot.CommentPoll.Tests.csproj -c Debug
dotnet test tests\BiliCopilot.Diagnostics.Tests\BiliCopilot.Diagnostics.Tests.csproj -c Debug
dotnet test tests\BiliCopilot.MpvCacheOptions.Tests\BiliCopilot.MpvCacheOptions.Tests.csproj -c Debug
dotnet run --project tests\BiliCopilot.Moment.Tests\BiliCopilot.Moment.Tests.csproj -c Debug
dotnet run --project tests\BiliCopilot.Notify.Tests\BiliCopilot.Notify.Tests.csproj -c Debug
dotnet run --project tests\CredentialStore.Tests\CredentialStore.Tests.csproj -c Debug -p:Platform=x64
```

### 3. Release 打包与松散注册

```powershell
# 生成 dist/<sha12>/payload（含原生 DLL SHA256 同源校验）
pwsh -NoProfile -File tools\build-release.ps1 -RustupHome "D:\rust\rustup"

# 打包签名 MSIX 并生成 msix/layout
pwsh -NoProfile -File tools\make-msix.ps1 -DistDir "dist\<sha12>" -NewVersion 2.3.0.0

# 开发机免证书松散注册（注意注册 msix/layout，而非 payload）
Add-AppxPackage -Register "dist\<sha12>\msix\layout\AppxManifest.xml" -ForceUpdateFromAnyVersion
```

---

## 致谢与许可

沿用上游 GPL-3.0 [LICENSE](LICENSE)。感谢 **云之幻** 创作了原版 [Bili.Copilot](https://github.com/azpanel/Bili.Copilot)，以及 [BiliFluent](https://github.com/Better-Native-APPs/BiliFluent) 在 UI 性能与失效收藏机制上的贡献。
