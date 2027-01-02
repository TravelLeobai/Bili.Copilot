# .NET 11 / Runtime 实验开关实测记录

## 构建开关（`BiliCopilot.UI.csproj`）

- `BiliGcDynamicAdaptation`（默认 `true`）：写入 `System.GC.DynamicAdaptationMode=1`。
- `BiliGcConserveMemory`（默认 `5`）：写入 `System.GC.ConserveMemory=5`。
- `BiliTieredPgo`（默认 `true`）：写入 `System.Runtime.TieredPGO`。
- `BiliQuickJitForLoops`（默认 `true`）：写入 `System.Runtime.TieredCompilation.QuickJitForLoops`。
- `BiliEnablePreviewFeatures`（默认 `true`）：设置 `<EnablePreviewFeatures>true</EnablePreviewFeatures>`。

一键关闭示例：`-p:BiliGcDynamicAdaptation=false -p:BiliGcConserveMemory=0 -p:BiliTieredPgo=false -p:BiliEnablePreviewFeatures=false`。

## 实测结果（2027-01-01，Debug x64）

增量构建命令：

```
dotnet build Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Debug -m:1 -nodeReuse:false --no-restore -p:PublishReadyToRun=false
```

结果：0 error，23 warning（均为既有 `REACTOR_DIALOG_001` / `REACTOR_THEME_004` / `REACTOR_THEME_001`）。
生成产物 `BiliCopilot.UI.runtimeconfig.json` 中确认已写入：

```json
"System.Runtime.TieredPGO": true,
"System.Runtime.TieredCompilation.QuickJitForLoops": true,
"System.GC.DynamicAdaptationMode": 1,
"System.GC.ConserveMemory": 5,
"MVVMTOOLKIT_ENABLE_INOTIFYPROPERTYCHANGING_SUPPORT": false,
"System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization": false,
"CSWINRT_USE_WINDOWS_UI_XAML_PROJECTIONS": false,
"Reactor.DevtoolsSupport": true
```

当前默认全量写入 `System.GC.DynamicAdaptationMode=1`、`System.GC.ConserveMemory=5`、`System.Runtime.TieredPGO=true`、`System.Runtime.TieredCompilation.QuickJitForLoops=true`，并设置 `EnablePreviewFeatures=true` 与 `Features=;runtime-async=on`。
`PublishReadyToRun=true` 仍在 csproj 中；本地增量构建为避开 `crossgen2` 长耗时临时传了 `-p:PublishReadyToRun=false`。

## C# 14 语法试点（已扩大到生产链路）

- `ExperimentalSyntaxProbe`：扩展成员 `extension(string? text)` 提供 `IsBlank` / `OrFallback(...)` / `TrimToMax(...)`，以及 `field` 关键字（`Counter` 边界校验），已直接用于 `Http3Experiment` 与 `Http3ExperimentCard`。
- `Http3Experiment`：`IsEnabled` 使用 C# 14 `field` 关键字做可重读缓存；新增 `extension(HttpResponseMessage response)`（`AltSvcHeader` / `AdvertisesHttp3`）统一识别 `Alt-Svc: h3`；已接入 `SharedHttp`、`MediaBufferProxy`、`MediaPrefetchService`、`QualityUnlockService`、`PlayUrlOptimizer`、`Danmaku*`（互动/评分/屏蔽/表情/防挡蒙版）、`LiveRoomApi`/`LiveRoomSendApi`、`VideoMomentWebFetcher`、`VideoConnectorViewModel`、`GalleryPageViewModel` 等 25+ 客户端入口（保留需独立编译的 `SponsorServerRegistry` / `CommentVoteService` / `BiliWbiSigner` / `LiveDanmakuClient` 与第三方 `InvalidFavoriteRestoreService` 不动）。

## `System.Threading.Lock` 审计结果

- **主仓 `src/`（903 文件）**：**274** 处 `lock(...)` 语句全部为 `System.Threading.Lock`（**0** 个旧 `object` 锁、**0** `Monitor.*`、**0** `ReaderWriterLock*`、**0** `SpinLock`；其余 6 处 `SemaphoreSlim(1, 1)` 均跨 `await` 不可替换）；补齐了 `BiliEmoteService` 此前未加 `CacheLock` 的 3 处读写路径（`AddDynamic` / `TryLoadFromCache` / `SaveToCache`）。
- **测试 `tests/`（43 文件）**：已将 `MediaCache.Tests` 中仅剩的 3 个 `object _gate` 与 1 处 `lock (events)`（`List<T>`）全部迁为 `System.Threading.Lock`。
- **子模块 `externals/bili-kernel/`（389 文件）**：`BiliAuthenticator._wbiGate` 与 `LiveHeartbeatPolicy._gate` 均已为 `System.Threading.Lock`（至此全仓含测试与子模块共 **1,335** 个 `.cs` 文件已 **0** 个旧 `object` 锁残留）。

## 待补测量

- 首页/搜索页/播放页 Private Working Set 与 GC 暂停对比（需要在安静窗口跑 DATAS / ConserveMemory 组合）。
- 当前环境未完成该 A/B 数据采集，不写入推测数字。


## WinAppSDK 2.7.1-experimental 实测（2027-01-02）

### 包、运行时与构建

- `src/Directory.Packages.props`：`Microsoft.WindowsAppSDK` 由 `2.6.5` 精确升级到 `2.7.1-experimental`（NuGet 缓存实查存在；元包同时带入 WinUI / AI / Foundation / Runtime 的 `2.7.1-experimental`）。
- `externals/bili-kernel/src/Directory.Packages.props` 仍钉 `2.6.5`（子模块未改）。应用侧直接引用 `2.7.1-experimental`，NuGet 在应用工程统一解析；被引用的 kernel 工程只编到各自 dll，不再单独升级。
- `BiliCopilot.UI.csproj`：`<PublishReadyToRun>` 增加 `Condition="'$(Configuration)' == 'Release'"`，Debug 增量构建不再走 crossgen2。
- WinUI 2.7.1 生成的 `XamlTypeInfo.g.cs` 会登记新增 `[Experimental]` 类型，`TreatWarningsAsErrors` 下触发 CS8305；这里只把 CS8305 放进 `WarningsNotAsErrors`（**不是 NoWarn**，告警照常打印），本项目自有实验 API 调用点另用 `#pragma warning disable CS8305` 局部抑制。
- 单工程构建修正：`BiliCopilot.UI.Models.csproj` 的 `AdditionalFiles` 原写 `$(SolutionDir)Desktop\...`，而单工程构建时 `SolutionDir` 未定义，`ResourceGenerator` 产出空 `StringNames`，下游报 CS0246 并连带 XAML WMC0001/WMC1509；已改为 `$(MSBuildThisFileDirectory)..\BiliCopilot.UI\Resources\zh-Hans-CN\Resources.resw`。
- **本机运行要求**：先安装 `2.7.1-experimental` 对应的 Runtime。NuGet 包内路径：
  `microsoft.windowsappsdk.runtime/2.7.1-experimental/tools/MSIX/win10-x64/Microsoft.WindowsAppRuntime.2-experimental0.msix`
  （清单实查 Identity：`Name="Microsoft.WindowsAppRuntime.2-experimental0"`、`Version="2.7.1.0"`；另有 DDLM / Main / Singleton 三个同版本 msix）。
- `tools/make-msix.ps1`：不再硬编码稳定版依赖，优先识别 `Microsoft.WindowsAppRuntime.2-experimental0`（MinVersion `2.7.1.0`），否则回退 `Microsoft.WindowsAppRuntime.2`（`2.7.0.0`）；报告输出实际依赖名与 MinVersion。实验版包安装前缺少这个 experimental Runtime 会启动失败。

### 1. XamlOptionalChanges（已接入主启动链路，可逐项开关）

实查 `Microsoft.UI.Xaml.winmd`（2.7.1-experimental）的 `Microsoft.UI.Xaml.Settings.XamlChangeId` **全量 4 个成员**：

| 枚举成员 | 数值 | 本仓库默认 |
|---|---:|---|
| `DefaultStyleOptimizations` | 60995620 | 启用 |
| `OptimizeApplyStyles` | 61697456 | 启用 |
| `DeferContextFlyoutInit` | 61098986 | 启用 |
| `IconNoGridOptimization` | 61276805 | 启用 |

实查签名（`Microsoft.UI.Xaml.Settings.XamlOptionalChanges`，静态类）：

```csharp
static bool EnableChange(XamlChangeId changeId);
static bool DisableChange(XamlChangeId changeId);
static bool IsChangeEnabled(XamlChangeId changeId);
static bool Lock();
static bool IsLocked();
```

- 落地文件：`src/Desktop/BiliCopilot.UI/Services/WinAppSdkOptionalChanges.cs`、`Program.cs`（`Application.Start` 之前调用 `Apply()`）、`App.xaml.cs`（`OnLaunched` 依赖注入完成后 `LogSummary()`；`DeferContextFlyoutEnabled` 改从服务回读）。
- `Program.cs` 已有自定义入口（`DISABLE_XAML_GENERATED_MAIN`）。后台 COM 宿主分支在 `Apply()` 之前 return，不会在没有 XAML 的进程里碰 XAML 状态；共享逻辑在 `Application.Start` 前、主线程调用一次。
- 逐项 `try/catch`；每项记录枚举名、数值、是否请求、`EnableChange` 返回值、`IsChangeEnabled` 最终值到 `StartupTrace`（`xaml-optional-changes:item` / `:summary`）和 Serilog 启动日志（`WinAppSDK XAML 可选变更：...`）。
- 一键回退：`BILICOPILOT_DISABLE_XAML_OPTIONAL_CHANGES=1` 全部不启用（回到 WinUI 默认行为）。单项关闭（值 `1/true/yes/on`）：
  - `BILICOPILOT_DISABLE_XAML_DEFAULT_STYLE_OPTIMIZATIONS`
  - `BILICOPILOT_DISABLE_XAML_OPTIMIZE_APPLY_STYLES`
  - `BILICOPILOT_DISABLE_XAML_DEFER_CONTEXT_FLYOUT_INIT`（兼容旧变量 `BILI_DEFER_CONTEXT_FLYOUT=0`）
  - `BILICOPILOT_DISABLE_XAML_ICON_NO_GRID_OPTIMIZATION`
- 旧 AppContext 双开关（`DeferContextFlyoutInit` / `DefaultStyleOptimizations`）与 `defer-context-flyout.flag` 逻辑已移除，避免两套控制互相覆盖。
- 样式自查：`App.xaml` 与 `Styles/` 中仅 `Styles/Overrides.xaml` 的 `AppItemContainerStyle` 使用 `PART_*`，全部是自定义 `ItemContainer` 模板内部命名且 VisualState 在同一模板内，不依赖 WinUI 默认 `ScrollBar` / `MenuFlyout` / `ContentDialog` / 图标模板内部 `PART_*`。未在真机做逐控件视觉回归。

### 2. ScrollView.CanContentRenderOutsideBounds + Window.PlacementId（已接入）

实查 `Microsoft.UI.Xaml.winmd`：

- `ScrollView.CanContentRenderOutsideBounds : bool`、`ScrollPresenter.CanContentRenderOutsideBounds : bool`、`ScrollViewer.CanContentRenderOutsideBounds : bool` 均存在。
- `Window.PlacementId : string` 挂在 `Microsoft.UI.Xaml.Window`（`IWindowFeature_ExperimentalApi`，标记 `[Experimental]`），**不在 AppWindow**。

落地：

- 显式 `ScrollView` 直接 XAML 开启：`IncrementVerticalScrollControl.xaml`（统一覆盖 AppRepeater 卡片列表）、`OverlayTransportControls.xaml`、`VideoRecommendSection.xaml`、`VideoMomentSectionDetailControl.xaml` 的 `WatchedView`；`PlaybackEndPanel.xaml` 的 `ScrollViewer` 同开。
- Reactor 的 `MomentWaterfall.cs` 在 `OnMountAdd` 中对 `ScrollView` 设 `true`（动态卡片瀑布流）。
- `Toolkits/ScrollViewportToolkit.cs`：`ItemsView` 附加属性 `CanContentRenderOutsideBounds`；加载后设置 `ItemsView.ScrollView`，并在视觉树里兜底查找 `ScrollView` / `ScrollPresenter` / `ScrollViewer`；已挂到 `VideoMomentSectionDetailControl.UperView`（本仓库卡片列表主要是 `AppRepeater` 而非 `ItemsView`，所以卡片覆盖靠上面显式 ScrollView）。
- 溢出约束：所有改动都局限在各自滚动宿主内，未提升到页面/根布局层级；滚动区域仍受宿主页面边界约束，不会越过标题栏/侧边栏。此项为静态核对，未做真机边界视觉回归。
- `Services/WindowPlacementPersistence.cs`：包身份可用且未设 `BILICOPILOT_DISABLE_WINDOW_PLACEMENT_ID=1` 时，在首次 `Activate` 之前设置 `PlacementId`；成功/跳过/异常均写 `StartupTrace`（`window-placement-id:*`）。
- `MainWindow`：ctor 设 `BiliCopilot.MainWindow`；保留旧 `MoveAndResize` 作为首次 Activate 前的兜底（首次运行/从旧版升级迁移）；首次 `Activated` 若 PlacementId 生效则不再 `MoveAndResize`，避免覆盖 WinUI 刚恢复的 placement。`GalleryWindow`：设 `BiliCopilot.GalleryWindow`，`Activated` 后不再手动 `Maximize`。`SettingNames.*` 的本地保存逻辑全部保留，作为关闭 PlacementId 或未打包运行时的回退；两套恢复逻辑不会互相覆盖。
- `PlayerWindow` 用 `AppWindow.Create()` + `DesktopWindowXamlSource`，不是 XAML `Window`，没有 `PlacementId`，保留现有 `MoveAndResize` 手动实现。
- 已知限制：PlacementId 只支持有包身份的进程和 Overlapped presenter；WinUI 在窗口关闭时保存，隐藏到托盘（Closing 被取消）或 `Environment.Exit` 直接退出时是否落盘取决于 WinUI 内部时序，所以手动本地设置继续保留。

### 3. ResourceCandidate.ValueAsMemoryBuffer 零拷贝读取（已接入，有回退与自检）

实查 `Microsoft.Windows.ApplicationModel.Resources.winmd`：

```csharp
// IResourceCandidate2
Windows.Foundation.IMemoryBuffer ValueAsMemoryBuffer();
// ResourceCandidate：Kind / ValueAsBytes / ValueAsString / QualifierValues ...
```

- 仅 `ResourceCandidateKind.EmbeddedData` 可用；其他 Kind 抛 `HRESULT_FROM_WIN32(ERROR_MRM_RESOURCE_TYPE_MISMATCH)`（`0x80073B0D`）。
- 原始指针接口：`IMemoryBufferByteAccess`（GUID `5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D`），`void GetBuffer(out byte* buffer, out uint capacity)`。规格示例的 `WindowsRuntimeMarshal.TryGetDataUnsafe` 在本项目会与 `System.Runtime.InteropServices.WindowsRuntime` 包同名类型冲突（CS0433），所以走 C#/WinRT 的 `reference.As<IMemoryBufferByteAccess>()` 等价路径。
- 落地文件：`src/Desktop/BiliCopilot.UI/Toolkits/ZeroCopyResourceReader.cs`。
  - `TryOpen(resourceName)` → `ZeroCopyResourceLease`（`Span` 直接指向 PRI 映射，无中间 `byte[]`）；
  - `TryReadAllBytes(resourceName, out bytes)`：lease 路径只做一次最终拷贝，失败回退 `ValueAsBytes`；
  - `RunSelfTest()`：真实读取本应用 PRI 内嵌资源 `Files/App.xbf`（dump 确认 `type="EmbeddedData"`），与 `ValueAsBytes` 比对长度 + FNV-1a 哈希，写 `StartupTrace` 的 `zerocopy-resource:selftest`（`len` / `hash` / `match`）。
- 接入点：`App.OnLaunched` 依赖注入就绪后立即执行自检（只读一个 XBF 头部视图，不复制整块数据）。
- 已知限制：无 PRI 环境（例如普通 xUnit 主机没有包/资源上下文）无法构造 `ResourceManager`，因此不做独立单元测试，由启动自检覆盖；`ResourceManager` 懒创建，失败只记日志并回退。

### 4. VideoScaler 独立实验探针（默认关闭，不碰主播放链路）

实查 `Microsoft.Windows.AI.Video.winmd`（命名空间 `Microsoft.Windows.AI.Video`）：

```csharp
static AIFeatureReadyState VideoScaler.GetReadyState();
static IAsyncOperation<VideoScaler> VideoScaler.CreateAsync();                       // FaceFocused + Default + Automatic
static IAsyncOperation<VideoScaler> VideoScaler.CreateAsync(VideoScalerCreationOptions options);
VideoScalerResult VideoScaler.Scale(IDirect3DSurface input, IDirect3DSurface output, VideoScalerOptions options);
VideoScalerResult VideoScaler.ScaleImageBuffer(ImageBuffer input, ImageBuffer output, VideoScalerOptions options);

enum AIComputeDevice { Default = 0, CPU = 1, NPU = 2, GPU = 3 }
VideoScalerCreationOptions { ExecutionDevice, Scenario, QualityPreference }
VideoScalerScenario { FaceFocused = 0, TextFocused = 1, Gaming = 2, Stabilization = 3 }
VideoScalerQualityPreference { Automatic = 0, FavorPerformance = 1, FavorQuality = 10 }
VideoScalerOptions { RegionsOfInterest, InputColorMatrix, InputColorRange }
VideoColorMatrix { Bt601 = 2, Bt709 = 1 }
VideoColorRange { Full = 1, Limited = 2 }
VideoScalerStatus { Success = 0, InvalidInputFormat = 1, InvalidOutputFormat = 2, InvalidPlaneSize = 3,
    InvalidFrameData = 4, ModelNotAvailable = 5, OutOfMemory = 6, Failure = 7 }
```

- 落地文件：`src/Desktop/BiliCopilot.UI/Services/WinAppSdkVideoScalerService.cs`。`ProbeAsync(force, ct)` 先 `GetReadyState()`，非 `Ready` 直接降级；否则按 `NPU → GPU → CPU → Default`（或 `BILICOPILOT_VIDEO_SCALER_DEVICE` 指定单一设备）尝试 `CreateAsync`，逐设备记录耗时与异常，成功即缓存实例、写 `StartupTrace`（`video-scaler:probe` / `:result` / `:degraded`）与 Serilog，并持久化最近成功的设备/场景/画质/耗时到 `video-scaler-probe.json`（下次优先该设备并标记 `cachedDeviceHit`）。
- NV12 色彩配置默认 `Bt709 + Limited`，可用 `BILICOPILOT_VIDEO_SCALER_MATRIX=Bt709|Bt601`、`BILICOPILOT_VIDEO_SCALER_RANGE=Limited|Full` 切换；`CreateScaleOptions()` 返回按当前配置构造的 `VideoScalerOptions`（不自动调用 `Scale`）。`Scenario` / `QualityPreference` 也可用环境变量覆盖（默认 `FaceFocused` / `Automatic`）。
- **编译模型持久化缓存**：2.7.1-experimental 没有公开 API（winmd 中没有相关类型/方法；发布说明只写运行时在合格 NPU 路径上默认启用内部缓存），本服务只持久化设备/选项选择，不宣称模型缓存。
- 开关与入口：默认关闭；`BILICOPILOT_ENABLE_VIDEO_SCALER=1` 时 `App.OnLaunched` 起后台探测一次；也可诊断/实验入口直接调用 `WinAppSdkVideoScalerService.ProbeAsync()` / `DescribeConfiguration()`。`ResetScalerInstance()` 释放缓存实例。
- 与主链路关系：**未接入热路径**。不替换/不干扰现有 libmpv + VSR/RIFE；本服务不调用 `Scale`、不创建 Surface、不改播放器配置。硬件不支持 / 未授权（VSR 被禁用）/ Runtime 缺失 / 模型不可用时返回 `Created=false` 并记录原因，不抛异常。
- 已知限制：`VideoScaler` 系列类型全部标记 `[Experimental]`，实验版本 API 可能再变；`ExecutionDevice=Default` 允许运行时回退，显式设备不会回退；当前只验证初始化与设备命中，未在真实视频帧上验证缩放质量/延迟。
- 回退：不设 `BILICOPILOT_ENABLE_VIDEO_SCALER` 即完全不执行；即使误开，失败也只写日志，不影响播放。

### 验证记录（2027-01-02 实机复测更新）

- **构建路径修正**：`tools/run-app.ps1` 与 `tools/smoke-test.ps1` 已移除全局 `-p:Platform=x64`（避免传给 AnyCPU kernel 子模块触发 `APPX1101`）；`src/Directory.Build.props` 已补充 `SolutionDir` 未定义时的 `$(MSBuildThisFileDirectory)` 兜底。
- **单工程构建 & 注册**：`Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj`（`-c Debug -p:SolutionDir="<repo>\src\" -m:1 -nodeReuse:false --no-restore`）**0 error**；已注册 `Richasy.BiliCopilot.Dev_1.1.1.22_x64__g7ew4fxhv1f46`（依赖 `Microsoft.WindowsAppRuntime.2-experimental0 2.7.1.0`）。
- **真机启动日志（`pid=55040`，`App version: 1.1.1.22`）**：
  - `XamlOptionalChanges`：启动前 `masterDisable=False isLocked=False`，4 项全部 `EnableChange=True` / `enabled=True`；XAML 初始化后 Serilog 确认 `已锁定=true`；禁用分支已补显式 `DisableChange(id)` 调用。实测开启 `IconNoGridOptimization` 后 `FontIcon` 内部不再包装多余 `Grid`（`emojiBlock` 的直接视觉父级变为 `FontIcon`），已同步修复 `EmptyStateThemeHelper.cs` 显式处理 `FontIcon` 分支。
  - `ZeroCopyResourceReader`：`Files/App.xbf` `len=8059 hash=0x45E01692 valueAsBytesLen=8059 match=True negativeOk=True`（已补 `Marshal.ReleaseComObject` 释放 COM 包装与缺失资源负面自检）。
  - `Window.PlacementId`：`MainWindow` 与 `GalleryWindow` 已移除构造阶段双重 `MoveAndResize()`（仅在 `_placementPersistenceActive == false` 时执行，主窗口仍保留 `UpdateMaxPageWidth`）；实测 `MainWindow:placement-id-restored | pos=493,350 size=1866x1051 presenter=Overlapped`。
  - `ScrollViewportToolkit`：`Walk` 已增加 `MaxWalkDepth=8` 与 `MaxVisitedNodes=256` 上限；已清理 4 个 XAML 文件的 UTF-8 BOM。
  - **`VideoScaler` 真机探测**（`BILICOPILOT_ENABLE_VIDEO_SCALER=1`）：`ready=Ready copilotPlusPc=false`，`NPU` 返回 `COMException(0x8A1FF064)` 后自动降级到 `GPU` 并成功创建（**`created=True device=GPU initMs=3250.7 nv12Matrix=Bt709 nv12Range=Limited error=none`**）；已新增「解码与渲染 → 实验性 VideoScaler（WinAppSDK 2.7.1）」默认关闭开关与「立即探测」按钮，并在主窗口关闭时调用 `ResetScalerInstance()`。
  - **播放器右键菜单**：已使用 `DevWinUI.MenuFlyoutAttach`（`SecondaryMenuPlacement.Top`、`AutoCloseByClickOnSecondaryMenuItems=true`）重构为真实 `MenuFlyout` + `MenuFlyoutItem` / `MenuFlyoutSubItem`，保留 Layered `ThemedIcon`、亚克力背景、`ElasticPill` 与全部功能。
- **单元测试**：`BiliCopilot.CommentPoll.Tests` **85/85**、`BiliCopilot.Diagnostics.Tests` **23/23**、`BiliCopilot.BizGpu.Tests` **53/53** 通过；`BiliCopilot.MpvCacheOptions.Tests` 编译失败（既有 `RecordingMpvPropertyBridge` 缺少 `IMpvPropertyBridge.TryGetString` 实现）。
- **仍待人工回归**：
  - `tools/make-msix.ps1` 的 experimental0 整包打包验证；
  - `PlacementId` 跨重启/副屏/最大化与 `BILICOPILOT_DISABLE_WINDOW_PLACEMENT_ID=1` 对照；
  - `ScrollView.CanContentRenderOutsideBounds` 阴影/发光边框边缘视觉核对，以及新 `SecondaryMenu` 右键菜单各项点击/子菜单/滑块交互核对；
  - `VideoScaler` 真实 NV12 `Scale` 推理（当前仍为独立探测，不接主播放链路）。
