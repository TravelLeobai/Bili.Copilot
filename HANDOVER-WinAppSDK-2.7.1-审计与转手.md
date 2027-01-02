# 转手文档：WinAppSDK 2.7.1-experimental 接入审计与后续任务（最新版）

更新时间：2027-01-02 11:44（Asia/Shanghai）
仓库：`E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`
分支：`master`
当前 HEAD：`6992dd0`（已 push 到 `github` remote）
本轮结论：**WinAppSDK 2.7.1-experimental 接入已完成代码落地，实验性 Runtime 已安装，app 已能正常启动并通过 smoke；但构建路径、PlacementId 双恢复、ScrollView 视觉回归、VideoScaler 真机探测和打包仍未完成。**

> 工作区中另有与本任务无关的既有未提交修改：`src/Desktop/BiliCopilot.UI/Controls/Dialogs/FloatingLogTableDialog.cs`、`src/Desktop/BiliCopilot.UI/Reactor/Http3ExperimentCard.cs`、`src/Desktop/BiliCopilot.UI/Reactor/VideoSidePanels.cs`、`tools/build-release.ps1`，以及未跟踪的 `HANDOVER-播放器右键菜单.md`。不要随手 `git add -A`。

---

## 1. 提交清单与当前状态

| Commit | 内容 | 当前状态 |
|---|---|---|
| `0e3dea2` | `Microsoft.WindowsAppSDK` 2.6.5 → `2.7.1-experimental`；`PublishReadyToRun` 加 `Condition Configuration==Release`；`make-msix.ps1` 兼容 experimental0/稳定版依赖 | 代码已落；`make-msix` 尚未用新包实测 |
| `3622581` | `BiliCopilot.UI.Models.csproj` 的 `AdditionalFiles` 改用 `MSBuildThisFileDirectory` | 有效 |
| `a61ada7` | `XamlOptionalChanges` 接入（Program 入口、开关、StartupTrace/Serilog） | 已真机验证 4 项全部 `enabled=true` |
| `ba760d2` | `CanContentRenderOutsideBounds` + `Window.PlacementId` | PlacementId 日志已出现；ScrollView 视觉回归未做 |
| `1e26a9d` | `ZeroCopyResourceReader` + `WinAppSdkVideoScalerService` | 零拷贝自检已通过 `match=True`；VideoScaler 仍未真机探测 |
| `52fa565` | `docs/perf/runtime11-experiments.md` 追加 2.7.1-experimental 章节 | 已落；部分验证限制需以本文为准 |
| `6992dd0` | dev 清单源码版本提升到 `1.1.1.22`，避免增量构建后版本回退 | 已 push；当前安装/注册版本仍是 `1.1.1.21` |

### 已实际完成

- **Runtime 已安装**：`Microsoft.WindowsAppRuntime.2-experimental0` `2.7.1.0`（以及 DDLM/Main/Singleton 同版本 msix）。
- **app 已可打开**：`src\_build` 新构建已注册；smoke（首次启动 / UIA / 关闭后第二次启动）全部通过；当前进程曾为 PID `52268`。
- **XamlOptionalChanges 真机日志**（`src\_build\x64\Debug\BiliCopilot.UI\bin\startup-trace\startup-20270102.log`）：
  - 4 项均 `EnableChange=True`、`enabled=True`；
  - 总开关 `masterDisable=False`；
  - Serilog 也记录了 `WinAppSDK XAML 可选变更：已启用=DefaultStyleOptimizations,OptimizeApplyStyles,DeferContextFlyoutInit,IconNoGridOptimization`。
- **ZeroCopy 自检通过**：
  `zerocopy-resource:selftest | name=Files/App.xbf len=8059 ... valueAsBytesLen=8059 match=True`
- **PlacementId 已执行**：
  `window-placement-id:set | id=BiliCopilot.MainWindow window=MainWindow`（GalleryWindow 未验证）。
- **构建**：使用 `-p:SolutionDir=<repo>\src\` 且**不传全局 `-p:Platform`** 时，单工程 Debug 构建 0 error / 43 warning，输出正确落到 `src\_build\x64\Debug\BiliCopilot.UI\bin`。

---

## 2. 当前必须知道的构建/运行事实

### 2.1 构建命令与输出目录

可用命令（在仓库根执行）：

```powershell
$env:PATH='D:\dotnet;'+$env:PATH
dotnet build Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Debug -p:SolutionDir="E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\" -m:1 -nodeReuse:false --no-restore
```

必须注意：

- **不要传 `-p:Platform=x64`**：`BiliCopilot.UI.csproj` 内部会默认 `Platform=x64`；全局传 `-p:Platform=x64` 会传给 AnyCPU 的 kernel 子模块，导致 `externals/bili-kernel/.../bin/Debug` 与 `bin/x64/Debug` 同时存在，打包时报 `APPX1101` 重复 `Richasy.BiliKernel.*.pdb`。
- **必须传 `-p:SolutionDir=<repo>\src\`**：否则 `src/Directory.Build.props` 的 `BuildOutDir` 回退到仓库根 `_build`，虽然构建成功，但 dev 包注册目录 `src\_build` 不会更新，app 仍启动旧产物。`tools/run-app.ps1` / `tools/smoke-test.ps1` 当前显式传了 `-p:Platform=x64`，在 2.7.1 环境下会触发上述重复 PDB，后续应移除该参数。
- 当前源码清单：`src/Desktop/BiliCopilot.UI/Package.appxmanifest` = `1.1.1.22`；已注册/已安装包 = `1.1.1.21`；`src\_build` 里的 bin 清单 = `1.1.1.21`。下次构建会把 bin 清单升到 `1.1.1.22`，构建后需要重新 `Add-AppxPackage -Register`（否则激活可能失败）。

### 2.2 Runtime 要求

本机已安装：

```text
Microsoft.WindowsAppRuntime.2-experimental0 2.7.1.0
Microsoft.WindowsAppRuntime.DDLM.2-experimental0
Microsoft.WindowsAppRuntime.Main.2-experimental0
Microsoft.WindowsAppRuntime.Singleton.2-experimental0
```

来源：`C:\Users\黎翱白Leobai\.nuget\packages\microsoft.windowsappsdk.runtime\2.7.1-experimental\tools\MSIX\win10-x64\`。

产物运行前必须安装这些 Runtime；`tools/make-msix.ps1` 已兼容 `Microsoft.WindowsAppRuntime.2-experimental0`（MinVersion `2.7.1.0`），但还没实际打包验证。

---

## 3. 已发现的问题 / 待补足项（按优先级）

### P1-1：`tools/run-app.ps1` / `smoke-test.ps1` 仍在传 `-p:Platform=x64`

这两个脚本当前构建参数包含 `-p:Platform=x64`，在 2.7.1-experimental 下会复现 `APPX1101`（kernel PDB 同时出现在 `bin\Debug` 与 `bin\x64\Debug`）。需要移除脚本里的 `-p:Platform=x64`，只保留 `-p:SolutionDir=$repo\src\`。另外建议在 `src/Directory.Build.props` 给 `BuildOutDir` 增加 `MSBuildThisFileDirectory` fallback，避免不传 `SolutionDir` 时落到仓库根 `_build`。

### P1-2：`XamlOptionalChanges` 的“关闭”语义不够强

`Services/WinAppSdkOptionalChanges.cs:172-187`：

- `requested == false` 时只跳过 `EnableChange`，没有调用 `DisableChange`；当前 4 项默认 False，所以一般等价，但总开关/单项开关应明确强制关闭。
- 当前没有调用 `XamlOptionalChanges.Lock()`；实查有 `Lock()`/`IsLocked()`，文档称 XAML 初始化时自动锁定。需要确认是否需要显式 Lock，并在日志中记录 `IsLocked()`。

建议：`requested == false` 时在 try/catch 内调用 `DisableChange(id)` 后回读；增加 `IsLocked` 日志；再用环境变量做一次真机对照（总开关 + 单项开关）。

### P1-3：PlacementId 与旧 `MoveAndResize` 仍可能双重恢复

- `MainWindow` 构造函数在 `_placementPersistenceActive == true` 时仍调用 `MoveAndResize()`（并且 `MoveAndResize()` 会按旧 `IsMainWindowMaximized` 调 `Maximize()`）。
- `GalleryWindow` 构造函数在 `TryApply` 后仍无条件调用 `MoveAndResize()`。
- 注释假设 WinUI 在首次 `Activate()` 时用保存的 placement 覆盖旧值，但尚未做“移动/最大化→关闭→重启”真机验证；`OnWindowChanged`/`OnClosed` 也仍持续写旧本地设置。
- `PlayerWindow` 无 XAML Window，仍保留旧手动实现（文档已注明）。

建议：做完整重启/最大化/副屏/回退 env 测试；必要时让 ctor 的 `MoveAndResize()` 只在 PlacementId 未启用时执行，或明确首次迁移策略，避免双重恢复。

### P1-4：`ScrollViewportToolkit` 范围与视觉回归未完成

- `Toolkits/ScrollViewportToolkit.cs:110-138` 的 `Walk` 从 `Loaded` 递归遍历整个视觉树，无深度/节点数上限，会把嵌套的所有 View/Viewer 都打开 `CanContentRenderOutsideBounds`；大型 ItemsView/Repeater 上有 UI 线程性能风险。
- 目前只挂到 `VideoMomentSectionDetailControl.UperView`（ItemsView）；`MomentWaterfall`、显式 ScrollView、`IncrementVerticalScrollControl`、`VideoRecommendSection`、`VideoMomentSectionDetailControl.WatchedView` 已覆盖，但需核对 `AiMarqueeBorder`/`AnimatedRainbowBorder` 的全部宿主。
- 4 个 XAML 文件被写入 UTF-8 BOM（`OverlayTransportControls.xaml`、`IncrementVerticalScrollControl.xaml`、`PlaybackEndPanel.xaml`、`VideoRecommendSection.xaml`），无害但属噪声。
- 尚未做边界视觉回归：阴影/描边不被切边、且不溢出盖住标题栏/侧边栏。

### P1-5：ZeroCopyResourceReader 运行期已通过，但需补健壮性

已确认 `Files/App.xbf` 的 `ValueAsMemoryBuffer` 路径自检 `len=8059`、`match=True`，说明 `reference.As<IMemoryBufferByteAccess>()` 在本机可用。剩余风险：

- `IMemoryBufferByteAccess` 的 COM 包装未显式释放（每次 `TryOpen` 可能产生一个 RCW）；
- `TryReadAllBytes` 最终仍做一次 `ToArray()`，并非全链路零拷贝（`TryOpen`/lease 才是）；
- 只有启动自检；缺少“资源不存在、非 EmbeddedData、回退 `ValueAsBytes`”等自动测试。

### P1-6：VideoScaler 未做真机探测

- 服务默认关闭；只有 `BILICOPILOT_ENABLE_VIDEO_SCALER=1` 才在 `App.OnLaunched` 后台探测；本轮没有运行。
- 没有调用 `Scale`，没有真实 NV12 Surface 输入/输出验证；BT.601/709 + Full/Limited 只验证了配置构造。
- 没有设置页/诊断 UI 入口，只提供环境变量 + 静态 `ProbeAsync`/`DescribeConfiguration`。
- `_scaler` 静态缓存只有 `force` 或 `ResetScalerInstance()` 才重建；应用退出未统一 Dispose；切换 env 配置后不会自动重探测。
- 没有公开的编译模型持久化缓存 API（winmd 实查），当前只持久化设备/场景/画质/耗时到 `video-scaler-probe.json`。

### P2：其他

- `tools/make-msix.ps1` 兼容 experimental0 的逻辑未实际跑过；新版本 MSIX 未生成/验证。
- `externals/bili-kernel/src/Directory.Packages.props` 仍钉 `2.6.5`；应用侧直接引用 `2.7.1-experimental`，编译通过但运行期程序集绑定/异常尚未系统回归，需决定是否同步 kernel props。
- `CS8305` 通过 `WarningsNotAsErrors` 全局降级为可见告警（不是 NoWarn）；自有实验 API 只在封装点 `#pragma` 局部抑制，后续避免在其他文件扩散使用实验 API。
- 单测：子 agent 报告 CommentPoll 85/85、Diagnostics 23/23、BizGpu 53/53 通过；`BiliCopilot.MpvCacheOptions.Tests` 编译失败（`RecordingMpvPropertyBridge` 未实现 `IMpvPropertyBridge.TryGetString`，既有问题）。本轮未重新跑全部 `tests/`。
- `docs/perf/runtime11-experiments.md` 需要按最新真机结果更新：Runtime 已安装、app 已启动、XamlOptional 日志/ZeroCopy 自检已通过，而 ScrollView/PlacementId/VideoScaler/make-msix 仍未回归。

---

## 4. 建议的接手步骤

1. **修构建脚本与路径**
   - 从 `tools/run-app.ps1`、`tools/smoke-test.ps1` 移除 `-p:Platform=x64`，保留 `-p:SolutionDir=$repo\src\`；
   - 可选：在 `src/Directory.Build.props` 给 `BuildOutDir` 加 fallback，确保不传 `SolutionDir` 也不会写根 `_build`；
   - 用正确命令重建 `src\_build`，确认 manifest `1.1.1.22`、experimental0 依赖、native DLL 齐全；增量后重新注册。
2. **XamlOptionalChanges 实测对照**
   - 分别设置 `BILICOPILOT_DISABLE_XAML_OPTIONAL_CHANGES=1`、`BILICOPILOT_DISABLE_XAML_OPTIMIZE_APPLY_STYLES=1`、`BILICOPILOT_DISABLE_XAML_DEFAULT_STYLE_OPTIMIZATIONS=1` 重启，核对 StartupTrace/日志；
   - 如需要，补 `DisableChange` 与 `IsLocked` 日志；
   - 检查设置页、ContentDialog、右键菜单、ScrollBar、图标外观。
3. **PlacementId 回归**
   - 主窗口/画廊窗口移动、缩放、最大化、关闭重开、副屏、多 DPI；对比 `BILICOPILOT_DISABLE_WINDOW_PLACEMENT_ID=1`；
   - 观察 `MainWindow:placement-id-restored` 与旧 `MoveAndResize()` 覆盖顺序，消除双重恢复。
4. **ScrollView 视觉/性能回归**
   - 看动态页视频卡片 AI 跑马灯、播放页推荐、视频详情已看过、合集列表边缘；
   - 给 `ScrollViewportToolkit.Walk` 加深度/节点上限或只在目标滚动器设置；补全遗漏宿主；清理 XAML BOM。
5. **ZeroCopy 健壮性与 VideoScaler 探测**
   - 释放 `IMemoryBufferByteAccess` 包装；补 fallback 自检；
   - 用 `BILICOPILOT_ENABLE_VIDEO_SCALER=1` 在已安装 Runtime 环境运行，查看 `video-scaler:*` StartupTrace/日志；必要时加设置页诊断入口与 `force` 重建；不要接播放器主链路。
6. **打包与测试**
   - 用 `tools/make-msix.ps1` 对新 payload 试打包，验证 `windowsAppRuntimePackageName=Microsoft.WindowsAppRuntime.2-experimental0`、MinVersion `2.7.1.0`；
   - 跑 `tests/` 可独立项目；记录 `MpvCacheOptions.Tests` 既有失败；
   - 更新 `docs/perf/runtime11-experiments.md` 与 README/交接记录。

---

## 5. 关键路径速查

- 入口：`src/Desktop/BiliCopilot.UI/Program.cs`
- XAML 可选变更：`src/Desktop/BiliCopilot.UI/Services/WinAppSdkOptionalChanges.cs`
- 窗口持久化：`src/Desktop/BiliCopilot.UI/Services/WindowPlacementPersistence.cs`
- 滚动工具：`src/Desktop/BiliCopilot.UI/Toolkits/ScrollViewportToolkit.cs`
- 零拷贝：`src/Desktop/BiliCopilot.UI/Toolkits/ZeroCopyResourceReader.cs`
- VideoScaler 探针：`src/Desktop/BiliCopilot.UI/Services/WinAppSdkVideoScalerService.cs`
- 构建脚本：`tools/run-app.ps1`、`tools/smoke-test.ps1`、`tools/make-msix.ps1`
- 构建目录：`src/Directory.Build.props`
- 文档：`docs/perf/runtime11-experiments.md`
- 启动追踪：`src\_build\x64\Debug\BiliCopilot.UI\bin\startup-trace\startup-20270102.log`
- 应用日志：`%LOCALAPPDATA%\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger\log-2027-01-02.txt`

## 6. 交接结论

当前 app 已能正常启动，`XamlOptionalChanges` 4 项在真机全部生效，ZeroCopy 自检通过，PlacementId 已写入主窗口。**主要剩余风险不在“能不能编译”，而在构建脚本路径/Platform 参数、PlacementId 与旧手动恢复的冲突、ScrollView 全树扫描和视觉边界，以及 VideoScaler/make-msix 仍未真正运行验证。**
