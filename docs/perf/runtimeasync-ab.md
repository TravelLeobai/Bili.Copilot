# runtime-async 运行期 A/B（t105）

> 目的只有一个：核实"状态机 585 → 79、程序集 −11.2%"这组**体积**结论**不能**当耗时收益用，并说清运行期对照现在到底有没有数据。
> 基线：`bili-copilot-v2` @ `0f16fc36e42081d3a991a94868398f8d4501f44a`（master），SDK `11.0.100`。
> 本文的每一项都标了三件事：**测了什么 / 怎么测的 / 等级**。等级沿用 `NET11_PERFORMANCE_VALIDATION.md` 的三种：受控 A/B、非受控对照、无法对照。

## 0. 结论（先说）

1. **体积收益成立，本期复测过**：同一提交、同一 SDK、同一台机，只翻 `Features` 一个开关，`BiliCopilot.UI.dll` 5,857,280 → 5,162,496 B（**−694,784 B，−11.9%**），`d__` 状态机类型 685 → 89（**−596，−87.0%**）。等级：**受控 A/B**。
2. **耗时收益：本期没有取到任何数据**，一个都没有——不是"测了在噪声内"，是**没测**。原因见 §3：本机在同一时段有多个 agent 并发构建（23:22:16 实测 11 个 dotnet/MSBuild 进程、CPU 96%；23:24:56 复测 9 个进程、CPU 100%），而运行期 A/B 需要"独占应用注册 + 安静机器"，两条都不满足。等级：**无法对照**。
3. 因此，本期能下的判定只有一条：**在拿到运行期 A/B 之前，runtime-async 不得作为性能（耗时）卖点**。这既不是"确认无收益"，也不是"确认有收益"——是**举证责任还空着**。
4. 开关本身建议**保留**：成本是一行 csproj 属性，确定收益是产物体积与类型数，且上游（.NET 11 官方文档、Wolverine、多个公开 microbench）报告过分配与吞吐收益。但"保留"≠"可以当卖点"，两条分开写。
5. 补齐数据的判据已经定好（§5）：两组各 3 轮，**中位数之差必须大于两组极差里较大的那个**才算超出噪声；否则一律写"无显著差异"。

## 1. 受控构建设置（两套产物，只差一个变量）

| 项 | ON | OFF |
|---|---|---|
| worktree | `E:\build-temp-dsh\wt-ra-on` @ `0f16fc3`（detached） | `E:\build-temp-dsh\wt-ra-off` @ `0f16fc3`（detached） |
| 配置 / 平台 | Debug / x64 | Debug / x64 |
| 输出目录 | `E:\build-temp-dsh\ra-out\on\` | `E:\build-temp-dsh\ra-out\off\` |
| `Features` | `runtime-async=on` | 空（关） |
| 构建命令 | 见下 | 见下 |

```powershell
# ON
dotnet build Bili.Copilot.sln -c Debug -p:Platform=x64 `
  -p:SolutionDir=E:\build-temp-dsh\wt-ra-on\src\ `
  -p:Features=runtime-async=on -p:BuildOutDir=E:\build-temp-dsh\ra-out\on\ `
  -m:1 -nodeReuse:false

# OFF
dotnet build Bili.Copilot.sln -c Debug -p:Platform=x64 `
  -p:SolutionDir=E:\build-temp-dsh\wt-ra-off\src\ `
  -p:Features= -p:BuildOutDir=E:\build-temp-dsh\ra-out\off\ `
  -m:1 -nodeReuse:false
```

两次构建都是 **0 error / 5 warning**（5 条全是既有 `PRI249 CPYTHON-313` 限定符噪声，与本开关无关）。墙钟 ON 399.96 s / OFF 341.65 s，**不可比**：OFF 那次与其他 agent 的构建重叠，单次样本也不该拿来比。

### 1.1 开关真的翻过去了（求值证据，不是看结果反推）

```
dotnet msbuild ...BiliCopilot.UI.csproj -getProperty:Features -p:Features=runtime-async=on  -> runtime-async=on
dotnet msbuild ...BiliCopilot.UI.csproj -getProperty:Features -p:Features=                   -> （空）
dotnet msbuild ...BiliCopilot.UI.csproj -getProperty:Features                                -> ;runtime-async=on   # csproj 默认值
```

- 命令行 `-p:` 是全局属性，项目文件里的 `<Features>$(Features);runtime-async=on</Features>` 改不动它，所以 `-p:Features=` 是真的关。
- `Features` **不是** MSBuild 的重编译输入（普通 build 是空操作），所以两侧都换了独立 `BuildOutDir` 强制重编；两棵 worktree 也各自独立，不共享 `obj`。

## 2. 构建产物 A/B（受控 A/B，本期实测）

| 指标 | ON | OFF | 差 |
|---|---|---|---|
| `BiliCopilot.UI.dll` | 5,162,496 B | 5,857,280 B | **−694,784 B（−11.9%）** |
| `BiliCopilot.UI.dll` 里 `d__` 类型数 | 89 | 685 | **−596（−87.0%）** |
| `BiliCopilot.UI.dll` 的 class 数（`ilspycmd -l c` 行数） | 2,243 | 2,854 | −611 |
| `BiliCopilot.Visor.dll` | 31,232 B | 35,328 B | −4,096 B（−11.6%） |
| `BiliCopilot.Visor.dll` 里 `d__` 类型数 | 0 | 3 | −3 |

计数口径：`ilspycmd -l c <dll>` 列出的类型名里匹配 `d__` 的数量，**含 yield 迭代器状态机**（未按 async/yield 拆分）。与台账 §2 的 86 / 592 数字不同是因为代码基线变了（台账在 `555fabf`，本次在 `0f16fc3`），**比例一致**，不是口径冲突。

**这张表只说明"产物更小、类型更少"。** 它不回答任何一个耗时问题：JIT 时间、首次调用开销、稳态吞吐、分配速率都不在表里。

## 3. 运行期指标：本期为什么一个都没取到

任务要求五组读数：冷启动到主壳可交互、播放器打开→首帧、搜索一次往返、动态页滚动 30 s 的 alloc-rate、CPU 时间。本期全部**未取证**，原因是有两个硬性前提同时不满足：

1. **必须独占应用注册**：A/B 两个配置要先后注册成同一个包族（`Richasy.BiliCopilot.Dev`），同一包族在系统里只能有一个版本在线。注册即替换当前在用的构建，会把同一时段别的 agent 正在做的真机验收证据打断（本期团队里同时有 t64 / t68 / t74 / t92 四个任务在跑，23:24 时应用进程还在别的验收窗口里活着）。
2. **必须安静机器**：冷启动与首帧是墙钟指标，同机并发构建直接污染。2026-12-12 23:22:16 实测：`dotnet/MSBuild` 进程 **11 个**、`Win32_Processor.LoadPercentage` **96%**；23:24:56 复测仍是 **9 个进程 / CPU 100%**，且 23:19–23:21 之间持续有新构建起来。这种窗口下测出来的"差异"只会是调度噪声，写进报告比不写更糟。

另外两条已知会让这组 A/B 白跑的坑，执行时必须先处理（都来自本仓台账与 `procedures/`）：

- **登录态会变**：反复 `Add-AppxPackage -Register` 会丢登录态（`procedures/_inbox.md` 2026-11-25），而登录态的冷启动差着几百毫秒（台账 §3/§8：未登录 2,611 ms vs 已登录 2,479–3,200 ms）。**两个配置必须都在同一登录态下测**，重注册前把 `Packages\<pkg>\Settings\settings.dat` 备份好，测完核对两次的产品版本与登录态一致。
- **不要把 `Load.MpvInit` / `Load.Total` 当冷启动**：这两个探针量的是**播放器加载**（`PlayerViewModel.InitializeAsync` 段），不是主壳可交互。冷启动的可执行信号是 `StartupTrace` 写的 `startup-ok.txt`（`tools/smoke-test.ps1` 就是拿它当判据）。

## 4. 机制层的参考数字（**外部数据，不是本应用的测量**）

写在这里是为了给"应该期待多大差异"一个量级锚点，避免把 µs 级的东西当 ms 级卖点。以下全部来自公开来源，**等级：无法对照（非本仓、非本机、非本 SDK）**：

| 来源 | 读数 | 说明 |
|---|---|---|
| [dotnet docs · .NET 11 runtime](https://github.com/dotnet/docs/blob/main/docs/core/whats-new/dotnet-11/runtime.md) | 运行时库自身已用 runtime-async 编译；官方鼓励提交正/负结果 | 只讲机制，没有给本类应用的耗时数字 |
| [dotnet/core preview5 发布说明](https://github.com/dotnet/core/blob/main/release-notes/11.0/preview/preview5/runtime.md) | 挂起/恢复路径：`6357 ms → 457 ms`（挂起重 microbench）、`350.3 → 291.3 ms` | 挂起密集的合成负载，不是 UI 应用 |
| [preview7 发布说明](https://github.com/dotnet/core/blob/main/release-notes/11.0/preview/preview7/runtime.md) | 紧循环 await 已完成 Task 1e8 次：`191 ms → 32 ms`；`await Task.Yield()` 1e7 次：`723 → 534 ms` | 合成 microbench，量的是每次 await 的固有开销 |
| [dotnet/runtime #109632](https://github.com/dotnet/runtime/issues/109632) | 结论"至少不差于编译器 async"，四种返回类型支持，`async void` **不在**支持范围 | 解释了本仓 79 个 `async void` 为什么仍是状态机 |
| [ResultLabIUnion BENCHMARKS](https://github.com/kaldanig/ResultLabIUnion/blob/master/docs/BENCHMARKS.md) | 手写 async：`2.3 ns / 0 B` vs `18 ns / 216 B`；5 步链：`58 ns / 256 B` vs `54 ns / 304 B` | **反例**：链式场景里 runtime-async 时间还略慢（58 vs 54 ns），省的是分配不是时间 |
| [Wolverine 发布说明](https://github.com/JasperFx/wolverine/releases) | 每消息分配 −38%~−84%，吞吐 +最多 17% | 消息处理器密集 async，和本应用 UI 路径结构不同 |

从这张表能得到的推论（写清楚是推论，不是读数）：runtime-async 稳定省的是**每次 await 的状态机分配**与挂起开销；一个 await 的**时间**差在 ns–tens of ns 量级。所以本应用里最可能被看见的指标是 **alloc-rate**，而冷启动/首帧/搜索往返这几项被 IO、XAML、mpv 解码主导，**预计落在噪声内**——但这只是预期，必须实测才能写成结论。

## 5. 补齐运行期数据：怎么跑、怎么判

### 5.1 每配置的执行步骤（顺序照抄）

```powershell
# ① 备份登录态（两个配置都要复原到同一份）
Copy-Item "$env:LOCALAPPDATA\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\Settings\settings.dat" `
          "E:\build-temp-dsh\settings-baseline.dat"

# ② 注册 ON 产物
pwsh -File tools\register-app.ps1 -BinDir E:\build-temp-dsh\ra-out\on\BiliCopilot.UI\bin -NewVersion 1.30.0.0

# ③ 冷启动 ×3（每轮先杀进程、清 startup-ok.txt）
$aumid = "shell:AppsFolder\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46!App"
$trace  = "E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\_build\deploy\Debug\startup-trace"  # 以 register-app.ps1 打印的部署目录为准，默认 src\_build\deploy\Debug
Remove-Item "$trace\startup-ok.txt" -Force -ErrorAction SilentlyContinue
$sw = [Diagnostics.Stopwatch]::StartNew(); Start-Process $aumid
while (-not (Test-Path "$trace\startup-ok.txt") -and $sw.Elapsed.TotalSeconds -lt 40) { Start-Sleep -Milliseconds 200 }
$startupMs = $sw.Elapsed.TotalMilliseconds
$cpuS = (Get-Process BiliCopilot.UI | Select-Object -First 1).TotalProcessorTime.TotalSeconds

# ④ 动态页滚动 30 s 的 alloc-rate + CPU（1 Hz 采样）
$pid = (Get-Process BiliCopilot.UI | Select-Object -First 1).Id
dotnet-counters collect --counters System.Runtime --interval 1 --duration 00:00:32 -p $pid `
  -o E:\build-temp-dsh\ra-on-alloc.csv --format csv
# 采集窗口内用 UI 自动化滚动态页 30 s（脚本见 tools/ui-regression.ps1 的滚动段）

# ⑤ 播放器打开→首帧、搜索一次往返：沿用现成脚本
#    播放：tools/t81-rebuild30.ps1（打开中位 + 日志 Load.MpvInit / create-player:end elapsed）
#    搜索：tools/ui-regression.ps1 的搜索段（同关键词、同排序、同网络条件）

# ⑥ 换 OFF：重复 ②–⑤，版本号换 1.31.0.0，csv 名换 ra-off-alloc.csv
pwsh -File tools\register-app.ps1 -BinDir E:\build-temp-dsh\ra-out\off\BiliCopilot.UI\bin -NewVersion 1.31.0.0
```

### 5.2 判定阈值（先定好，避免事后挑数字）

- 每个指标每组 3 轮，取**中位数**；同时记该组的**极差**（max−min）作为噪声带。
- **超出噪声**的判据：两组中位数之差 **>** 两组极差里较大的那个。否则一律写「**无显著差异**」，不给小数。
- alloc-rate 用 32 个 1 Hz 采样点，**丢掉前 3 秒**（滚动起手），取中位数与 p90；同样按上面的阈值判。
- 每次运行都要记：包版本、登录态（settings.dat 的哈希）、同机是否有并发构建（`Get-Process dotnet,MSBuild` 计数）、采样窗口起止时间。缺任一，这条数据只能算"非受控对照"。

### 5.3 允许与禁止

- **允许**：只翻 `Features`、只换输出目录、只换注册版本号。
- **禁止**（本任务红线，也是以后任何人接手时的红线）：为减少状态机数量改异步语义；引入 `.Result` / `.Wait()` / `GetAwaiter().GetResult()`；关闭或改写 `ConfigureAwait` 相关正确性；为凑指标改探针口径。
- 附带事实：`async void` 不在 runtime-async 支持范围内，本仓那 79 个 `async void` 无论开关都还是状态机；NativeAOT / Mono 不支持 runtime-async，将来若重开 `PublishAot` 要先解决这个冲突（本仓当前已拆掉常开的 `PublishAot`）。

## 6. 建议（结论落地）

| 问题 | 答案 | 依据 |
|---|---|---|
| 体积收益成立吗 | **成立** | §2 受控 A/B |
| 耗时收益成立吗 | **未取证**（本期零数据），不能主张 | §3 |
| 现在能不能当性能卖点 | **不能** | §0-3：主张收益要自己举证 |
| 开关要不要留 | **留** | 成本一行 `Features`；确定收益是体积/类型数；运行期潜力有上游与第三方证据（§4） |
| 什么条件下能升级成卖点 | 按 §5 跑出"超出噪声"的 alloc-rate 或耗时差异，并把 §5.2 的阈值与原始 CSV 一起存档 | §5 |
| 如果跑出来落在噪声内怎么办 | 明确写「保留开关但不再作为性能卖点」，只保留体积/类型数的表述 | §5.2 |

## 7. 本期做了什么 / 没做什么

- 做了：两棵隔离 worktree 各构建一次（0 error）、`Features` 求值证据、产物与状态机计数 A/B、台账 `NET11_PERFORMANCE_VALIDATION.md` 的越界表述更正（§0-1 补"只是体积、不是耗时"，§2 加口径注，§8 补"运行期 A/B 缺失"一行）。
- 没做：五组运行期读数全部未取（§3 的两个前提不满足）；没有写"执行过的测量脚本"——不交付未跑过的脚本，命令与判据都写在 §5，由 verifier 在安静窗口执行。
- 数据位置：`E:\build-temp-dsh\ra-out\{on,off}\`、构建日志 `E:\build-temp-dsh\ra-{on,off}.log`、worktree `E:\build-temp-dsh\wt-ra-{on,off}`。
