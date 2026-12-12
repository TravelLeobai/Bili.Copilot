# Reactor 渲染预算：插桩 + 5 页基线（t104）

> 插桩提交：`3545378`（master）。本文档随第二次提交落盘，2026-12-13 02:0x 更新。
> SDK `11.0.100`，Debug x64，sln 构建。**只写测到的与没测到的，两者分开标。**

## 0. 结论先说

1. **插桩已完成并合入**（`3545378`）：把包里已有的 `Microsoft-UI-Reactor` EventSource 接进应用日志，每秒一行
   `REACTOR | renders=… elements=… top=…`；开关 `BILICOPILOT_REACTOR_METER=1`（DEBUG 默认开）；
   Release 未开开关时不构造 `EventListener` ⇒ 进程内不产生计数开销。**已由队长在生产日志里实测到输出**。
2. **测到的动作里，没有任何一个命中「无意义重渲染」判据**（`第 2、3 次 renders>0 且 elements=0`）。
   ⇒ 第三步**一行代码未改**（红线：只修有证据的）。这是结论，不是没做。
3. **只测到 2.5 页**（收藏 / 历史 + 搜索页首个动作），搜索第 2 次动作时实例被外部清掉；设置页与直播页**未测到**。
   两次测量都是被**外部动作**打断的（详见 §4），不是脚本自己的问题。
4. **插桩自身开销（alloc-rate 开/关对比）未测到**：需要我能控制的实例活够 2×30 秒，本次没有。

## 1. 插桩：用包里的诊断面，不自写计数器

Reactor 每次组件渲染都会经过（反编译 `Microsoft.UI.Reactor.Core` 确认）：

```
RootRenderDiagnostics.TraceRendered(componentName, hotReloadRender, forcePending, elapsedMs)
  → ComponentRenderControls.TraceRootRendered(ref id, ref rendered, name, hotReload, forcePending, ms)
      → if (!ComponentRenderTrace.IsEnabled) return false;      // 没监听者就到此为止
      → ReactorEventSource.Log.ComponentRendered(name, id, reason, elapsedUs)
```

- `RootRenderDiagnostics` 是 **internal**，应用调不到；`ReactorEventSource`（`EventSource(Name="Microsoft-UI-Reactor")`）
  是公共 ETW 面，挂进程内 `EventListener` 即可 —— **不改包、不逐组件插桩**。
- 事件：**id 40** `ComponentRendered`（Verbose，Keywords=`Render|RenderDetail`=`16386`，负载
  `componentName, componentId, reason, elapsedMicroseconds`）；**id 2** `ReconcileStop`（Keywords=`Reconcile`=`1`，
  含 `diffed/skipped/created/modified`）。
- `reason` 词表：`mount / state / props / context / parent / hotReload / forced`。

实现 `Services/Diagnostics/ReactorRenderMeter.cs`：按 `componentName` 用 `Interlocked` 累加 renders/elapsedUs；
reconcile 的 created/modified **按 `PayloadNames` 名匹配**取；每秒 flush 一行（字符串只在 flush 时拼）：

```
REACTOR | renders=<n> elements=<n> top=<ComponentA:12,ComponentB:8>
```

- `elements` = 该窗口 reconcile 的 `created + modified`（**元素级改动量，不是元素总数**）；
- 明细 `elapsedMs / created / modified / components` 走 Trace 级，默认不落盘。

### 1.1 Release 零开销的依据（包内注释，不是推测）
`ComponentRenderTrace.IsEnabled` = `ReactorEventSource.Log.IsEnabled(Verbose, 16386)`，包内注释原文：
「With no listener this is the EventSource's own enabled-field test, so the disabled cost is one call that reads a bool and returns.」
未开开关时本类连 `EventListener` 都不构造 ⇒ Release 常态下框架那条判断永远 false，计数与字符串都不发生。

## 2. 5 页 × 动作 → 渲染次数（**实测部分**）

实例：`Richasy.BiliCopilot.R104 1.0.1.0`（私有包身份 + 临时 `InstanceKey` 派生，见 §4.1），
日志 grep `REACTOR |`，每个动作跑 3 次、每次 settle 2.5 s。

| 页面 / 动作 | run1 renders / elements | run2 | run3 | 命中判据？ |
|---|---|---|---|---|
| `FavoritesSectionList` 进我的收藏 | 25 / 360 | 1 / 25 | 1 / 25 | **否**（elements>0） |
| `FavoritesSectionList` 重进我的收藏 | 6 / 179 | 4 / 157 | 4 / 157 | **否** |
| `FavoritesSectionList` 切到稍后再看 | 4 / 40 | 1 / 25 | 1 / 25 | **否** |
| `HistoryTabs` 进历史记录 | 5 / 49 | 1 / 25 | 1 / 25 | **否** |
| `HistoryTabs` 重进历史记录 | 3 / 56 | 3 / 56 | 3 / 56 | **否** |
| `SearchShell` 进搜索页 | 1 / 25 | 实例被清 | — | 数据不足 |
| `SearchShell` 重进搜索页 | 实例被清 | — | — | 未测 |
| `SettingsShell` 开/关/重开 | — | — | — | **未验证**（结项口径，见 §2.2） |
| `LiveSidePanel` 进/重进 | 0/0 | 0/0 | 1/21（`LiveSidePanel:1`） | **无法判定**（见 §2.1） |

**判据（队长口径）**：同一动作第 2、3 次 `renders>0` 且 `elements=0` ⇒ 无意义重渲染，才允许改代码。
上表所有有 `renders>0` 的窗口，`elements` 都不为 0（最小 25，来自 `MainShell` 自身的 reconcile），
**没有一条命中** —— 与「`f3371af` 整树订阅、`edbead8`/`7f95c09` 收藏分类栏重挂已修」的台账一致。

补充观察（不进结论，供下一步取样参考）：`History:重进历史记录` 三次都是 `3 / 56`，非常稳定；
`Favorites:重进我的收藏` 也有 `4 / 157` 的稳定台阶，说明这两条路径的渲染量是**确定性的**，
一旦将来引入无意义重渲染，这里的 `elements` 会明显掉到 0/极低 —— 是很好的回归锚点。

### 2.1 `LiveSidePanel`：**无法判定 ≠ 没有无意义重渲染**
第二次窗口（8 分钟）里测直播页时，窗口已从 (284,150) 移到 (224,152)，我仍用旧坐标 x=350
（实际导轨 x≈290），6 次点击只有 1 次真的落到直播页。表里那两行 `0/0` 是**点击没命中**的产物。
所以正确表述是「**无法判定**」；把它读成「0 渲染 ⇒ 没有无意义重渲染」就是拿失败当结论。

### 2.2 结项口径（2026-12-13，队长拍板）
t104 结在「**插桩已合入且生产可用 + 两页有据、三页无据**」，不再开验证窗口。理由：今晚验证资源的争用
（两次清场、坐标三次漂移、实例生命周期不一致）本身在制造废数据，再测很可能只是产出第四组作废数字。
`SettingsShell` / `LiveSidePanel` 记为**未验证**，不写进任何性能结论。

## 3. 怎么把剩下的补完

1. 部署：私有包身份（复制 `src\_build\deploy\Debug` 布局，只改 `Identity` 的 `Name`/`Version`）+ **临时派生
   `InstanceKey`**（见 §4.1，否则会被单实例重定向吃掉）。
2. 采样：`grep "REACTOR |"` 读 `%LOCALAPPDATA%\Packages\<pkg>\LocalState\Logger\log-<date>.txt`。
3. **动作驱动一律按窗口坐标点击**（UIA 只用于一次性拿导航项矩形，深度 ≤ 6、默认 stop classes）。
   - 实测：深度 9 的 `Get-UiaElementsSafe` 会直接触发 t106 那条崩溃（见 §4.2）。
   - 导航项坐标（窗口在 (284,150) 时，x=350）：搜索 291 / 流行 392 / 动态 493 / 视频 594 / 直播 695 /
     动漫 796 / 影视 897 / 文章 996 / 我的收藏 1090 / 稍后再看 1189 / 历史记录 1256。
   - 点击节奏 ≥ 3~4 s：WinUI 有「快速连续导航」崩溃（upstream microsoft-ui-xaml#10920），
     本任务实测同一实例在 ~15 次点击内被清掉过一次。
4. 插桩开销（**本文档未提供可比较结论**）：
   - 实测过两组（30 s，中位）：开 `394,224 B/s`（堆 41 MB、Gen0 119）/ 关 `24,600 B/s`（堆 15 MB、Gen0 0）。
   - **这两组不能比**：开的那次是已运行数分钟的实例，关的那次刚启动 26 秒 —— **实验设计错误**（不是数据错误），
     差异来自实例生命周期，不来自插桩。重测须「同样 90 s 预热 → 各 30 s × 3 次」。
   - 可保留的是**结构性推理（不是测量）**：每次渲染事件 = 1 次字典查找 + 1~2 次 `Interlocked`，
     按 ≤10 渲染/秒算不可能产生 370 KB/s 差值；此外每秒 1 次 flush 拼一个字符串。
   - **开关翻转方式已验证**：用户级 `BILICOPILOT_REACTOR_METER=0` **能传进 AppX 激活的进程**
     （重启后 enable 行 0 条、`REACTOR |` 行 0 条）；**进程级环境变量不行**（AppX 激活用新进程环境块）。
     命令：
     `dotnet-counters collect --counters "System.Runtime[alloc-rate,gc-heap-size,gen-0-gc-count,time-in-gc]" --interval 1 --duration 00:00:30 -p <pid> -o meter-<on|off>.csv --format csv`
5. **坐标系必须先量再点**：`GetWindowRect` 每次动作批次重读一次。实测同一台机两次窗口原点
   (284,150) → (224,152)，沿用旧 x 会让点击整体落到内容区（直播页 6 次点击只命中 1 次），
   而 8 分钟窗内来不及发现，直接产出无效数据。

## 4. 为什么只测到 2.5 页（两条硬阻塞，都有证据）

### 4.1 「私有身份」绕不开单实例（本轮最重要的发现）
`Program.cs:32` `InstanceKey = "Richasy.BiliCopilot"` 是**硬编码常量**，
`Program.Main` 用 `AppInstance.FindOrRegisterForKey(InstanceKey)`。所以：
- 换包身份只隔离 `LocalState`/`settings`，**不隔离进程单例**；后起的私有包实例会被先起的那一个**重定向走**，
  自己拿不到窗口（本轮 01:19 实测：我的 R104 实例起来 30 秒后被重定向，日志只剩 26 行）。
- 01:21 实测机器上同时有 `pid 26588`（`E:\temp\v110-layout`）与 `pid 32008`（`src\_build\deploy\Debug`），
  **两个都没有 `哔哩助理` 窗口** —— 互相重定向，谁也没拿到。这就是「两次合成点击都被别的窗口抢走」的成因。
- 本次基线能跑起来，是靠**在隔离 worktree 里临时把 `InstanceKey` 改成 `"Richasy.BiliCopilot.R104"`**
  （只构建、**不提交**）。要真·并行，产品侧必须「按包身份派生 InstanceKey」，那是一个产品决策。

### 4.2 UIA 整树枚举会杀实例（t106 签名复现）
01:26:58 我的 R104 实例崩在
`Microsoft.UI.Xaml.Controls.dll 3.3.0.0 + 0x9dbd`、`0xc0000005`、dump `BiliCopilot.UI.exe.43544.dmp`，
**与 t106 定性的偏移完全一致**，触发点是我脚本里一次**深度 9** 的 `Get-UiaElementsSafe`。
⇒ 采集一律「一次性拿矩形（深度 ≤ 6）+ 坐标点击」，不要让 UIA 在测量循环里跑。

### 4.3 私有包被外部清掉两次（测量被打断的直接原因）
- 01:47 左右：R104 进程消失，`LocalState\Logger\log-*.txt` **整目录不见**，无 WER、无新 dump ⇒ 不是崩溃，
  是被 `Remove-AppxPackage` 一类外部动作卸载（同轮有另一个 agent 在做「Unregister V110 + R104, keep Dev」）。
- 02:03 左右：同样现象，再次消失。
- 本任务期间 `Dev` 从 1.24.0.0 → 1.25.0.0 → **1.28.0.0**（两次测量之间升了 3 个版本）。

结论：在这台机器上，**任何需要「一个我能独占 3~5 分钟的实例」的测量都会被并发收敛打断**。
本次能落下的 2.5 页数据，幸运地赶在两次清理之间。

## 5. 第三步候选清单（有数据才动，全部未改）

| 候选 | 怎么判 | 风险 |
|---|---|---|
| `UseObservableTree` 残留 | 重进页面 `renders>0` 且 `elements=0` | 中 |
| `UseEffect` deps 用整个 VM | 该组件 renders 远高于同页其他 | 低 |
| 每次 Render 重建集合/委托 | `mount` 型渲染重复出现 | 低（`UseMemo`） |
| 订阅未成对 | 离开页面后仍持续出 `REACTOR` 行 | 低 |

**已测到的两页没有一条命中判据**，所以上面四条一条都没动。
已知已修、不要重启：`SettingsShell` 整树订阅（`f3371af`）、收藏分类栏重挂（`edbead8` / `7f95c09`，t97 复审 pass）。

红线（全程遵守）：不重写 `SearchShell`（已验收）；不把成熟 XAML 控件 Reactor 化；不为「Reactor 比例」改页面；
不为凑数删功能。本任务改动只有插桩一处（`3545378`），未触碰任何页面组件。
