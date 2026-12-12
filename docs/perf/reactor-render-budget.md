# Reactor 渲染预算：插桩 + 5 页基线（t104）

> 基线：`bili-copilot-v2` master `3545378`（本文件随第二次提交落盘）。SDK `11.0.100`，Debug x64，sln 构建。
> 本文只写**测到的**与**没测到的**，两者分开标；没测到的一律不进结论。

## 0. 结论先说

1. **插桩已完成并合入**（`3545378`）：把包里已有的 `Microsoft-UI-Reactor` EventSource 接进应用日志，每秒一行
   `REACTOR | renders=… elements=… top=…`，开关 `BILICOPILOT_REACTOR_METER=1`（DEBUG 默认开），
   Release 未开开关时不构造 `EventListener` ⇒ 进程内不产生计数开销。构建 0 error。
2. **5 页基线未取证**，**因此第三步（消除无意义重渲染）一行代码都没改** —— 按红线「只修有证据的」，
   没数据就不动。阻塞原因见 §4（不是没试，是机器上测量窗口被占用）。
3. 插桩自身开销（alloc-rate 前后对比）同样**未取证**，需要一次可部署的窗口；方法已写在 §3.3。

## 1. 插桩：用包里的诊断面，不自写计数器

Reactor 每次组件渲染都会经过（反编译 `Microsoft.UI.Reactor.Core 2.x` 确认）：

```
RootRenderDiagnostics.TraceRendered(componentName, hotReloadRender, forcePending, elapsedMs)
  → ComponentRenderControls.TraceRootRendered(ref id, ref rendered, name, hotReload, forcePending, ms)
      → if (!ComponentRenderTrace.IsEnabled) return false;      // 没监听者就到此为止
      → ReactorEventSource.Log.ComponentRendered(name, id, reason, elapsedUs)
```

- `RootRenderDiagnostics` 是 **internal**，应用调不到；但 `ReactorEventSource`（`EventSource(Name="Microsoft-UI-Reactor")`）
  是公共 ETW 面，应用侧挂进程内 `EventListener` 即可 —— **不改包、不逐组件插桩**。
- 事件：**id 40** `ComponentRendered`（Level=Verbose，Keywords=`Render|RenderDetail`=`16386`，
  负载 `componentName, componentId, reason, elapsedMicroseconds`）；
  **id 2** `ReconcileStop`（Keywords=`Reconcile`=`1`，负载含 `diffed/skipped/created/modified`）。
- `reason` 词表是稳定 wire token：`mount / state / props / context / parent / hotReload / forced`
  —— 判定「无意义重渲染」的关键：`reason=parent|state` 但 reconcile 的 `created+modified = 0`，
  就是「重渲染了、元素树没变」。

实现：`src/Desktop/BiliCopilot.UI/Services/Diagnostics/ReactorRenderMeter.cs`
- 按 `componentName` 用 `Interlocked` 累加 renders / elapsedMicroseconds（`ConcurrentDictionary<string, RenderCounter>`）；
- reconcile 收尾按 `PayloadNames` 取 `uiElementsCreated / uiElementsModified`（**按名匹配，不认死下标**）；
- **每秒 flush 一行**，字符串只在 flush 时拼：

```
REACTOR | renders=<n> elements=<n> top=<ComponentA:12,ComponentB:8>
```

  - `renders` = 该窗口全部组件渲染次数之和；
  - `elements` = 该窗口 reconcile 的 `created + modified` 之和（**元素级改动量**，不是元素总数）；
  - `top` = 渲染次数前 5 的组件（`名字:次数`）；
  - 明细 `elapsedMs / created / modified / components` 走 **Trace** 级，默认不落盘，不污染上面那行格式。
- 装配点：`App.xaml.cs` 的 `GlobalDependencies.Initialize()` 之后（`RunIfRequested(logger)`）。

### 1.1 为什么 Release 是零开销（引用包内注释，不是推测）
`ComponentRenderTrace.IsEnabled` 的实现是
`ReactorEventSource.Log.IsEnabled(EventLevel.Verbose, 16386)`，包内注释原话：
「With no listener this is the EventSource's own enabled-field test, so the disabled cost is one call that reads a bool and returns.」
也就是说：**没有监听者时，每次渲染只多一次 bool 读**。而本类在没有开关时连 `EventListener` 都不构造
（`RunIfRequested` 第一步就返回 null），所以 Release 未开开关时框架那条判断永远返回 false，计数与字符串都不发生。

## 2. 5 页 × 动作 → 渲染次数：**未取证**

要求的口径（每页记「动作 → Render 次数 → 第二次 Element 树是否无差异」）：

| 页面 | 动作 | renders | elements | 第二次树无差异？ |
|---|---|---|---|---|
| `FavoritesSectionList` | 切分区 | 未取证 | 未取证 | 未取证 |
| `HistoryTabs` | 切页签 / 滚动 | 未取证 | 未取证 | 未取证 |
| `SearchShell` | 同关键词往返一次 | 未取证 | 未取证 | 未取证 |
| `SettingsShell` | 进/出 + 改一项设置 | 未取证 | 未取证 | 未取证 |
| `LiveSidePanel` | 开关播放器 | 未取证 | 未取证 | 未取证 |

判读规则（数据到手后按这个判，避免事后挑数字）：
- 一次动作 = 一次 UIA 点击到界面稳定（`IsConnecting=false` 或 800 ms 无新 `REACTOR` 行）之间的窗口；
- **「无意义重渲染」判定**：该窗口 `renders > 0` 且 `elements = 0`（或 `modified=0 && created=0`）⇒
  组件重跑了但元素树没变；同一动作重复两次结论一致才算成立；
- 同一页同一个动作跑 3 次，取中位数；**差异必须大于该动作自身极差**才认（与 t105 同一口径）。

## 3. 怎么补这份数据（可照抄）

### 3.1 部署（唯一需要独占地一步）
```
pwsh -File tools\register-app.ps1 -BinDir <你的隔离构建>\BiliCopilot.UI\bin -NewVersion <已注册版本+1>
```
**注意**：注册会替换同身份在线版本，测完要还原，且会丢登录态 —— 先把
`%LOCALAPPDATA%\Packages\<pkg>\Settings\settings.dat` 备份出来（本仓 procedures 里踩过）。

### 3.2 采样
- 开关：`BILICOPILOT_REACTOR_METER=1`（DEBUG 构建默认已开）。用户级环境变量会被 AppX 激活的新进程继承，
  进程级环境变量不会 —— 想临时关掉做对照，用**用户级** `setx` 或 `[Environment]::SetEnvironmentVariable(...,'User')` 后重启应用。
- 日志：`%LOCALAPPDATA%\Packages\<pkg>\LocalState\Logger\log-<date>.txt`，grep `REACTOR |`。
- 动作驱动：UIA 按 `AutomationId` 定点找（**别整树 `FindAll`**，见 t106：整树枚举会踩 WinUI UIA 提供程序空指针
  `Microsoft.UI.Xaml.Controls.dll+0x9dbd`），工具已在 `tools/uia-safe.ps1`。

### 3.3 插桩自身开销（alloc-rate 前后对比）
同一构建、同一动作窗口（例如动态页滚动 30 s），只翻 `BILICOPILOT_REACTOR_METER=0/1`：
```
dotnet-counters collect --counters System.Runtime[alloc-rate,gc-heap-size,gen-0-gc-count] ^
  --interval 1 --duration 00:00:32 -p <pid> -o meter-<on|off>.csv --format csv
```
各跑 3 次取中位数；alloc-rate 差必须大于两组极差较大者才算「插桩有可测开销」（预期在噪声内：
每事件只有一次 `Interlocked` + 一次字典查找，字符串只在每秒 flush 时拼一次）。

## 4. 为什么本次没测到（阻塞证据，不是"没试"）

2026-12-13 00:5x 实测：
- 已注册**两个**同族包：`Richasy.BiliCopilot.Dev 1.24.0.0` 与 `Richasy.BiliCopilot.V110 1.24.0.0`
  （任务书里写的是「只有一个 Dev 1.23.0.0」，实际不是）；
- `Richasy.BiliCopilot.Dev` 的实例**正在运行**（pid 40684，`src\_build\deploy\Debug\BiliCopilot.UI.exe`，00:53 启动），
  另一个 agent 在做真机验收；`settings.dat` 被该进程占用（备份 `Copy-Item` 直接失败：being used by another process）；
- 同机还有 3 个 `dotnet/MSBuild` 进程在跑。

在这种状态下注册我自己的构建 = 把别人的验收窗口打断，且冷/热启动那类墙钟数字必然被并发构建污染。
所以本文只交第 1 步与测量规程，**不编第 2、3 步的数字**。

## 5. 第三步的候选清单（有数据才动，全部未改）

按「最可能命中也最安全」排，等 §2 数据到位后逐条对证据：

| 候选 | 怎么判它有问题 | 风险 |
|---|---|---|
| 仍在用 `UseObservableTree` 的位置 | `reason=state` 但 `elements=0` 频繁出现 | 中：改订阅粒度要重看渲染依赖 |
| `UseEffect` deps 用整个 VM | 该组件 `renders` 远高于同页其他组件 | 低 |
| 每次 Render 重建集合/委托 | `mount` 型渲染重复出现（每次都是新身份） | 低：`UseMemo` 包一下 |
| 订阅未成对（`+=` 无 `-=`） | 离开页面后仍持续出 `REACTOR` 行 | 低 |

**已知已修、不要重启**：`SettingsShell` 整树订阅（`f3371af`）、收藏分类栏重挂（`edbead8` / `7f95c09`，t97 复审 pass）。

红线（本任务全程遵守）：不重写 `SearchShell`（已验收）；不把成熟 XAML 控件 Reactor 化；不为「Reactor 比例」改页面；
不为凑数删功能。本次改动只有插桩一处，未触碰任何页面组件。
