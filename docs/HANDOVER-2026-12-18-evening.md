# 交接台账 · 2026-12-18 晚（设置页 Reactor 重构 / 弹幕轨道 / 设置项残留）

> 仓库 `E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`，分支 `master`，
> 当前 HEAD = `43b666d`（与 `github/master` 一致）。
> 本文件只记这一晚（约 20:15 起）的改动与遗留；更早的改动与背景见 `docs/TASK-LEDGER.md`。

---

## 0. 一句概况

这一晚做了四件事：① Reactor 设置页改成「BreadcrumbBar 三级导航 + 自有分类侧栏」的壳；
② Rust 弹幕引擎把 4 套轨道池合并成一张占用表（跨模式避让）；③ 把界面里唯一真正不生效的
设置「不使用 P2P 节点」接上了线路；④ 删掉 4 个设置页旧版残留的死属性 / 设置键。
**设置卡片本身（SettingsExpander）还没有改成 Reactor 单项卡片——这是最大的未完成项。**

---

## 1. 提交清单（按时间）

| commit | 内容 |
|---|---|
| `96d435b` | `perf(reactor)`：引入 `UseMemoCells` / `UseMemoCellsByKey` / `UseMemo` —— `SettingsShell`（当时的旧壳）、`AdSkipLogOverlay`、`MomentWaterfall` |
| `fbb9d81` | docs：台账补记上述改动 |
| `b419a00` | `fix(danmaku)`：Rust 弹幕轨道池合并，跨模式同 y 轨道互相避让 |
| `fd63a9d` | `refactor(settings)`：`SettingsShell` 重写成三级结构（BreadcrumbBar + 分类侧栏 + 卡片总览） |
| `1bf4ff3` | `feat(playback)`：实现「不使用 P2P 节点」设置（`PlayUrlOptimizer`） |
| `43b666d` | `refactor(settings)`：删掉 4 个旧版残留死属性与设置键 |

更早的今天下午（回撤画质解锁、审查修复、测试工程、VirtualList 越界保护等）在
`docs/TASK-LEDGER.md` 的「2026-12-18 下午」一节。

---

## 2. 逐项细节

### 2.1 设置页 Reactor 壳（`fd63a9d`，`src/Desktop/BiliCopilot.UI/Reactor/SettingsShell.cs`）

- 整体重写了 `SettingsShell : Component`，三级结构：
  - **首页**（`sectionIndex = -1`）：9 个分类的卡片总览；
  - **分类页**：该分类下的子页（leaf）卡片列表；
  - **子页**：挂一个原有设置控件（`XamlHostElement`）。
- 顶部用 **WinUI `BreadcrumbBar`**（经 `XamlHostElement` 挂入，字段 `_breadcrumb` 常驻）；
  面包屑项 = `设置` / `设置 > 分类` / `设置 > 分类 > 子页`；
  `ItemClicked` 里 index 0 回首页、index 1 回分类页、最后一项（当前页）不处理。
- 左侧栏是**自拟分类**（没照搬截图）：
  外观与布局 / 导航与窗口 / 播放器 / 网络与画质 / 自动化 / 下载与缓存 / 通知与搜索 / AI 平台 / 系统与关于
  （每类下挂 2~4 个现有设置控件，共 21 个 leaf）。
- 控件**首次进入子页才构造**，构造后常驻缓存（`_controlCache`），打开过的 leaf 全部保持挂载、
  切换只切 `Visibility`（`BuildLeavesHost`）；原因：这些 `LayoutUserControlBase` 卸载后会退订
  `Loaded/Unloaded`，重挂后 `OnControlLoaded` 不再触发 → 订阅丢失。
- 去掉了旧壳的「先铺 8 条 + 滚动补铺」（`InitialRealized` / `BILICOPILOT_SETTINGS_FULL` / `QueueGrowTick`）。
- 卡片的 `ResolveBrush` 是本文件内的私有 helper（`Application.Current.Resources` 取 brush）。
- 导航项 / 卡片是 Reactor `Button(HStack(Icon(icon), TextBlock(...)), onClick).SubtleButton()`，
  都带了 `.AutomationName(title)`（满足 `REACTOR_A11Y_001`）。

**注意：这个壳目前只做了「分类 → 子页 → 旧控件」，子页里仍是原来的 XAML 设置控件。**

### 2.2 未完成：设置卡片还是 SettingsExpander（用户明确要求改但没做完）

用户原话：**「（SettingsExpander 卡片）这个不用保留了，也用 reactor 重写，把所有设置项打散，
每一个卡片只对应一项修改，同时设置界面左边侧边栏的项目不要照搬截图」**。

目前状态：**没做**。`Controls/Settings/*.xaml` 里全是 `base:SettingsExpander` / `base:SettingsCard`
（CommunityToolkit 风格），每张控件里包一堆设置项；`SettingsShell` 只是把整块控件挂进子页。

要做的话方向：
- 现有设置项绑的都是 `SettingsPageViewModel` 的属性（`x:Bind ViewModel.X, Mode=TwoWay`），
  可直接在 Reactor 里用 `ToggleSwitch(value, onChanged)`、`ComboBox(items, selectedIndex, onSelectedIndexChanged)`、
  `NumberBox`、`Slider`、`TextBox`、`RadioButtons` 工厂 + 自己的「卡片」布局（icon / 标题 / 描述 / 控件）；
- 所有设置值都走 `SettingsPageViewModel` 相应属性的 setter → 已有 `OnXChanged` 里写 `SettingsToolkit.WriteLocalSetting`；
- 20 个设置控件共有约 130 个设置项（`Controls/Settings` 下的 XAML 里 `Header=` / `Description=` 可以对照），
  建议按分类逐块迁。

### 2.3 Rust 弹幕轨道统一（`b419a00`，`src/Native/BiliCopilot.Native/src/danmaku.rs`）

- 背景：用户截图里顶部有弹幕叠字。量了截图：行距 43px = 28.5 DIP×1.5，竖向没问题；
  重叠是同一 y 上不同模式弹幕（顶部/滚动等）各自用独立轨道池但共用同一 y 坐标造成的。
- 改动：删掉 `rolling_lanes` / `reverse_lanes` / `top_release_ms` / `bottom_release_ms` 四个池，
  换成一张 `lanes: Vec<RollingLaneState>`（长度 `total_lanes`，按自顶向下索引）：
  - 滚动 / 逆向滚动用 `0..rolling_lane_count`，条件不变（`tail_entered_ms` + `exit_ms` 两条件）；
  - 顶部用 `0..top_lane_count`，要求该轨道 `exit_ms <= start_ms`，占位写成 `{ tail_entered_ms: end_ms, exit_ms: end_ms }`；
  - 底部第 `lane_idx` 条（自底向上）映射到自顶向下 `total_lanes - 1 - lane_idx` 号轨道，同样要求 `exit_ms <= start_ms`。
- 新增测试 `top_danmaku_blocks_rolling_lane_until_released`（`cargo test` 42 passed）。
- 已用 `tools\build-native.ps1 -Configuration Release` / `-Configuration Debug` 重编了 `bilicopilot_native.dll`。
- **未在真机画面里再截图确认**（只是编译 + 单测通过）。

### 2.4 「不使用 P2P 节点」实现（`1bf4ff3`，`Toolkits/PlayUrlOptimizer.cs`）

- 审计发现：设置界面里真正「能改能存但没人读」的设置只剩 `PlayWithoutP2P`（`NoP2P` 开关，
  `PlayerBehaviorSettingControl` 里）。其余候选见 2.5。
- 实现按 BiliLite.UWP `BiliPlayUrlRequest.HandleUrl` 的写法：
  - 开关开（`SettingNames.PlayWithoutP2P` 为 true）时：把候选地址里 host 为
    `bilivideo.com` / `akamaized.net` 的视为「官方 CDN 地址」；主地址不是官方地址时用第一个官方
    backup 地址顶替为主地址；候选只保留官方地址；一个都没有时用 `!AppToolkit.IsP2PUrl(url)`
    （正则：`mcdn.bilivideo.(cn|com)` / `szbdyd.com`）再筛一层；都没有就不动。
  - 开关关时不改行为（`PickPlayableUrlAsync` 原有「非 PCDN 优先」的逻辑还在）。
- 新增私有 `IsOfficialCdnHost(string url)`。
- 覆盖点：所有点播路径都走 `PlayUrlOptimizer.PickPlayableUrlAsync`（`VideoMediaSourceResolver`、
  `PgcMediaSourceResolver`、`MediaPreResolver` 的 video/audio 段；`LiveMediaSourceResolver` 也调用，
  但 `PickPlayableUrlAsync` 里直播地址另有注释/逻辑，未特殊处理）。
- 未写单测、未真机验证。

### 2.5 删掉旧版设置残留（`43b666d`）

删掉（属性定义 + OnXChanged 处理器 + Initialize 里的读取 + `SettingNames` 枚举项 四处一起删）：
- `IsCopyScreenshot` ↔ `SettingNames.CopyAfterScreenshot`
- `IsOpenScreenshotFile` ↔ `SettingNames.OpenAfterScreenshot`
- `PlayerSpeedEnhancement` ↔ `SettingNames.IsPlayerSpeedEnhancement`
- `UseWebPlayerWhenLive` ↔ `SettingNames.UseWebPlayerWhenLive`

说明（为什么删而不是实现）：
- 截图后行为已经由 `ScreenshotAction`（`ScreenshotSettingControl` 的下拉，`PlayerViewModel.Commands`
  里读它做 Copy/Open）实现，这两个 bool 是旧版本的；
- 临时倍速已由 `TempPlaybackRate` + `TripleSpeedAsync/RestoreSpeedAsync` 实现；
- `UseWebPlayerWhenLive` 没有任何 UI 绑定、也没有网页直播播放器实现（若要做得另做一个功能）。
- `QualityUnlockAutoMax` 是 `UnlockQualityPreference` 的旧版镜像（`OnUnlockQualityPreferenceChanged` 里同步写），**没删、也不该删**。
- 本机 LocalSettings 里旧键的历史值没有清理（只是代码不再读写）。

### 2.6 更早的小改动（同一晚之前，也在这条 `master` 上）

- `3ca4a21`：`Reactor/DanmakuPanel.cs`、`CommentPanel.cs` 的 `VirtualList` 行 builder / keySelector 加越界保护（返回 `Empty()` / `out-` key）。
- `2ede5ab`：`tests/BiliCopilot.BizGpu.Tests.csproj` 加 `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`；
  `tests/BiliCopilot.Notify.Tests/NativeDanmakuEngineStub.cs` 新增（`NativeDanmakuEngine.TryParseJumpTime` 桩）。
- `96d435b`：`AdSkipLogOverlay` 用 `UseMemoCellsByKey`；`MomentWaterfall` 用 `UseMemo` 缓存分列；
  （当时 `SettingsShell` 里用的 `UseMemoCells` 在 `fd63a9d` 重写壳后已不存在）。
- 更早：`docs/TASK-LEDGER.md` 里 12-18 下午的条目（回撤 `QualityUnlockService` / 画质解锁开关、审查修复、崩溃线索）。

---

## 3. 构建 / 部署 / 当前机器状态

- Debug 全解：`cd src; D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false`
  → 最近一次 `0 个错误 / 23 个警告`。
- Rust：`pwsh -File tools\build-native.ps1 -Configuration Release`（或 `-Configuration Debug`）。
- Release 流水线：`pwsh -File tools\build-release.ps1 -SourceRef <sha> -WorktreeRoot D:\build-temp-dsh`
  → `dist\<sha12>\payload`；`43b666d` 的产物在 `dist\43b666dee1b0\payload`（1015 files, 732.8 MB, manifest status=ok）。
- **当前注册的包**：`Richasy.BiliCopilot.Dev` **2.4.3.0**，InstallLocation
  `src\_build\deploy\Release-43b666d`（不是原来的 `src\_build\deploy\Release`；旧目录已过时）。
  注册方式：拷 payload 到该目录 → 改 `AppxManifest.xml` 的 Identity Version → 
  `Add-AppxPackage -Register <manifest> -ForceUpdateFromAnyVersion -ForceApplicationShutdown`
  （运行中的旧包会挡注册，要先 `Stop-Process BiliCopilot.UI / BiliCopilot.Visor`）。
  因为旧 `Release` 目录里的 `resources.pri` 被运行中的进程锁着（robocopy 1224），才换的新目录。
- 环境变量 `BILICOPILOT_OPEN_BV` 已清掉（之前测试用来自动打开某视频）。

---

## 4. 遗留 / 风险（重要）

1. **最大遗留**：`Controls/Settings/*.xaml` 的 SettingsExpander/SettingsCard 还没改成 Reactor 单项卡片（见 2.2）。
2. `SettingsShell` 新壳（BreadcrumbBar、分类侧栏、卡片总览、常驻控件切换）**没有跑过 UIA / 真机验证**，
   只通过编译；`BreadcrumbBar.ItemsSource` 每次 Render 赋新 `string[]`、`ItemClicked` 用字段里的
   `_crumbCount/_crumbClicked`——接手时建议先实机点一遍（回首页 / 回分类 / 切分类 / 切子页）。
3. `fd63a9d` 重写壳后，旧壳里「渐进铺条目」相关常量与 `BILICOPILOT_SETTINGS_FULL` 环境变量不再被用；
   旧 UIA 脚本若依赖它需同步调整。
4. Rust 轨道统一改了 4 种模式的轨道池；顶部/底部/逆向的可用轨道数因此受滚动占位影响（密集时可能多丢几条），
   只过了单测，未真机对照。
5. `PlayWithoutP2P` 的实现没写单测；`PlayUrlOptimizer` 里 UGC 已有另一套「非 PCDN 优先」逻辑，两者叠加。
6. 早前已存在的崩溃线索（12:50 `Microsoft.UI.Xaml.dll 0xc000027b`，栈在 Reactor `VirtualList`）仍未定位，无 WinDbg。
7. 用户明确禁改的地方：`QualityUnlockService`（画质解锁链路回撤到 e523909 之前）；不要加自动画质/ABR。
