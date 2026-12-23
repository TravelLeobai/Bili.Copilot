# 2026-12-23 定向性能优化记录

执行顺序：任务 4 → 任务 1 → 任务 3 → 任务 2。
基线：本机已安装 release **2.3.68.20**；验证：loose Debug **2.3.68.24**。Debug 与 release 的内存绝对值不直接横比，下表的横比只在同配置/同场景内成立。

## 任务 4：诊断零成本与首帧保护窗口

### 改动

- `VideoDanmakuPanel.xaml.cs`：`DanmakuRebuildTimings` 只在 `PerfProbe.IsEnabled` 时分配；关闭探针时不构造计时对象、不格式化 `DANMAKU | rebuild` 日志。
- `PlayerViewModel.Diagnostics.cs`：DEBUG 下的 `PlaybackStallWatch` 改为仅在 `PerfProbe.IsEnabled` 时启动。
- `PlayerViewModel.cs`：`OnIsControlsVisibleChanged` 中的 `PerfProbe.Measure(...)` lambda 改为先判断 `PerfProbe.IsEnabled`，关闭时直接走原逻辑，不产生捕获闭包。
- `LoadSponsorBlockAsync`：等待首帧或 2500ms 超时后再开始换 BV 与多源查询；四路来源经独立 `SemaphoreSlim(2)` 闸门；切集时代次变化直接退出，`finally` 只由当前代次清理 loading 标志。
- `PlayerViewModel.Methods.cs`：首帧回调里 `TrySetResult(true)` 放行等待中的旁路查询。

### 实测

| 指标 | 基线（2.3.68.20） | 改后（2.3.68.24） | 口径 |
|---|---|---|---|
| 首帧耗时 P50 / P95 | 14838 / 34530 ms | 单次样本 14182 ms（未重新取 n≥5） | 日志 `首帧就绪：gen=… elapsed=…ms`，n=19（基线），同一网络时段 |
| 空降查询相对首帧 | 首帧前 37ms 启动 | 首帧后 689ms 启动 | 日志时间戳：13:00:27.976 首帧，13:00:28.665 空降设置/检查 |
| 常态诊断日志 | 每次弹幕重建写 `DANMAKU | rebuild` | 13:00 后 `DANMAKU | rebuild` 0 条、`STALL` 0 条、`PERF` 0 条 | 无 `perf-probe.txt` |
| 构建 | — | `0 个错误`，27 个既有警告 | `dotnet build src\Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false` |
| 测试 | — | MediaCache 109/109；Diagnostics 23/23；cargo test 79/79 | 串行执行 |

未完成/未测：5 次快速切集的首帧 P50/P95 与并发请求计数、线程池队列长度；基线日志里的 n=19 含不同网络时段，不能当作严格受控样本。首帧保护窗口只验证了“空降查询不再早于首帧启动”。

## 任务 1：常驻内存、线程与句柄

### 改动

- `MediaRangeCache.cs`：新增 `GetRecommendedCapacityBytes()`，按物理内存分档：≤8GB 为 64MiB，≤16GB 为 128MiB，更大 256MiB。
- `MediaBufferProxy.cs`：`MediaProxyOptions.CapacityBytes` 默认使用分档值；`SocketsHttpHandler` 增加 `PooledConnectionIdleTimeout = 1min`；Janitor 在没有活动登记时清空块缓存（日志 `媒体代理空闲：释放块缓存 … KiB`）。
- `MediaPrefetchScheduler.cs`：预取账本预算取 `min(256MiB, 推荐缓存容量)`，低内存机器同步收紧。

### 审计结论（未改代码的部分）

- `MediaBufferProxyBridge.IsEnabled` 读 `PrefetchProxyEnabled`，默认 false；`EnsureStarted` 仅在启用后创建代理；`MediaPrefetchScheduler.EnsureService` 仅在代理与预取都开启时创建 `MediaPrefetchService`。启动日志为 `预取：未启用，视口哨兵空转`，没有 `媒体代理已启动`。
- Rust `kernel.rs` 的 `OnceLock<Runtime>` 已是 `worker_threads(2)`，未发现 `spawn_blocking`；该部分无新增收益，未改。
- `StartupStaticWarmup` 仍保留：其注释说明了 AOT 下 cctor 不能在 ASTA 续体上触发；移除会冒启动死锁风险。
- `MediaRangeCache` 自身已是 LRU 淘汰（MediaCache 测试覆盖），本次只加内存分档、空闲清空与 HTTP 空闲连接回收。

### 实测

| 场景 | WS / Private / Threads / Handles | 说明 |
|---|---|---|
| 搜索首页 30s，含 VSR 背景 | 537.3 / 1060.9 MB / 117 / 4611 | release 基线 |
| 动态页稳定 | 273.3 / 316.2 MB / 182 / 3399 | release 基线 |
| 播放 10 分钟 | 774.5 / 1763.5 MB / 120 / 2935 | release 基线，CPU 604.5s；含 VSR 播放 |
| 播放 30s GC/分配 | GC 堆 12.09 MB，分配 913.6 KB/s，ThreadPool 队列 0 | release 基线 |

未完成/未测：改后没有做同 release 配置的内存回归；“播放 10 个视频后内存回落”与句柄泄漏复测未做；代理/预取在本机用户设置中是关闭的，无法直接测到它们的运行期内存收益。任务 1 的本次价值是上限分档与空闲释放路径，属结构性改动，未把未测数据写成收益。

## 任务 3：bili-kernel-rs FFI 边界与 A/B

### 工具

新增 `tools/kernel-ab`（net11.0 控制台，引用 `Richasy.BiliKernel.Services.Search` / `Services.Media`，P/Invoke 调 `bilicopilot_native.dll`）。同一进程、同一 `buvid3=1` Cookie、IPv4 `SocketsHttpHandler`、先各调一次预热 WBI/连接池，再取 7 次样本。结果数也打印出来，避免只比“快”却比了空响应。

### A/B 数据（2026-12-23 13:21，网络有波动）

| 接口 | 实现 | 结果数 | P50 | P95 |
|---|---|---|---:|---:|
| 热搜 | C# | 10 | 272.5 ms | 794.2 ms |
| 热搜 | Rust | 10（应用日志口径） | 271.0 ms | 2233.7 ms |
| 联想词 | C# | 10 | 335.0 ms | 1099.4 ms |
| 联想词 | Rust | 10（应用日志口径） | 245.7 ms | 1677.3 ms |
| 视频搜索 | C# | **0** | 320.5 ms | 869.6 ms |
| 视频搜索 | Rust | 20 | 458.1 ms | 3461.2 ms |
| 视频详情 | C# | 正常返回 | 2018.7 ms | 3496.3 ms |
| 视频详情 | Rust | 正常返回 | 288.4 ms | 296.9 ms |

前一轮样本：C# 热搜 264.8 / Rust 261.1；C# 联想词 291.5 / Rust 314.4；C# 视频搜索 291.8 / Rust 797.2（当时未校验结果数，检查后 C# 返回 0 条，判为无效对照）。C# 视频详情 1544ms / Rust 274ms。

### 决策与落地

- **热搜、联想词**：C# 返回 10 条，尾延迟更低；`SearchBoxViewModel` 改为 C# 主路径，Rust 仅作失败兜底；日志验证 `search_suggest → legacy（10 条）`。
- **视频搜索**：C# `GetComprehensiveSearchResultAsync` 实测返回 0 条，不能用于主路径；`SearchPageViewModel` 与 `VideoSearchSectionDetailViewModel` 已回退到 Rust 主路径，日志验证 `search_video(first) → rust（20 条，next=2）`。
- **视频详情**：C# 约 1.5–2.0s，Rust 约 0.27–0.29s；`VideoConnectorViewModel` 维持 Rust 主路径。
- **未做的减负**：Rust 内部的“B 站 JSON → 结构体 → 再序列化 → C# 再反序列化”未改，拆 `Tokio/reqwest/rustls` 与计算模块也未做；原因是本轮测量只支持“路由边界”结论，改 FFI/协议的生命周期与回归面远大于收益，按“最小改动”原则留下记录，不硬改。

### 验证

- 构建 `0 个错误`；`cargo test --release`（BiliCopilot.Native）79 passed；`dotnet test Diagnostics` 23 passed；MediaCache 109 passed。
- 运行日志：`search_suggest → legacy（10 条）`，`search_video(first) → rust（20 条，next=2）`。

## 任务 2：Reactor + XAML 与 PlayerViewModel 瘦身审计

### 审计结果

- Reactor 目录中已没有实际的 `UseObservableTree` 调用；`PlayerShell` 使用 `UsePropertySubscription(viewModel, ShellProperties)`，白名单只有 `IsConnecting`、`Player`、`ErrorMessage`，播放进度/弹幕等高频属性不触发壳重渲染。
- `LiveSidePanel`、`CommentPanel`、`FavoritesSectionList`、`HistoryTabs`、`PartitionShells`、`SearchShell` 均已改为细粒度订阅；`XamlHostElement` 在 `PlayerShell` 中复用同一 `PlayerOverlay` 实例，没有在 Render 中重建播放器。
- 当前 Debug 日志的 Reactor 计量：进入搜索页 `SearchShell:2`、`renders=3 elements=58`；随后 `SearchShell:1`、`renders=1 elements=15`；`MainShell` 各 1 次 / 25 元素；未出现 `renders>0 && elements=0` 的无意义重渲染。
- `PlayerViewModel` 仍是一个大 partial 类；但壳层与各侧栏已经通过属性白名单/局部状态隔离高频源。没有证据表明把进度、缓冲、音量等字段拆成子 VM 能减少当前页面重绘，拆分收益未被本轮基线证明，按“没有收益不改”原则不拆。

### 结论

本阶段**无代码改动**（审计与已有实现一致）；不改 `PlayerViewModel` 结构，不引入新的状态容器或订阅层。已有 Reactor 计量与 `UsePropertySubscription` 证据留在 `docs/perf/reactor-render-budget.md` 与本次日志中。基线播放 GC 数据见任务 1 表（GC 堆 12.09 MB、分配 913.6 KB/s）；未做页面切换/动态滚动的帧时间与 Gen0/Gen1 专项复测。

## 追加：画质解锁首帧路径（提交 `0b97fe7`、`4a9c9a2`、`1b06b3a`）

- 去掉同一次解锁里两份 ui 的串行 `nav` 请求：改为 `BuildUiPairAsync` 只读一次账号资料，并加 2 分钟 `ProfileCache`（按 mid/cookie 键，失败不缓存）。
- `RegisterAsync` 不再 await 在解锁主请求前，避免服务端登记（约 1.4s）挡住 `bzview2` 请求；登记失败仍由原有 catch 兜底。
- `ResolveVideoIdsAsync` 用一次 `view` 请求同时拿 bvid/aid，替换原先 `NormalizeBvidAsync` + `GetAidAsync` 的串行两次 view。
- `RustKernelBridge.TryGetVideoDetail` 解析 composite 时把 aid→bvid 写入进程内缓存，画质解锁优先用缓存，正常起播路径直接跳过 view 请求。

实测（Debug 2.3.68.24 → 2.3.68.27，同一网络时段，单次样本）：

| 时间点 | 改前（2.3.68.25 前） | 改后（2.3.68.27） |
|---|---|---|
| 画质解锁开始 → ui 字段 | 53.370 → 56.108（2.74s，两次 nav） | 21.120 → 22.621（1.50s，一次 nav；缓存命中时为 0） |
| 画质解锁开始 → 成功 | 53.370 → 59.090（5.72s） | 21.120 → 28.365（7.25s，本次服务端较慢；此前 2.3.68.26 为 4.96s） |
| 解锁 view 请求 | 每次按 aid 进入会打两次 view | 日志 `使用详情缓存 bvid`，0 次 view |
| 首帧 | elapsed 14182ms（13:00 样本） | elapsed 12837ms（14:21 样本；网络波动，不能当严格对照） |

验证：构建 0 错误，27 个既有警告；日志确认 `使用详情缓存 bvid` 且 `画质解锁 ui 字段` 每次只出现一条；未改画质选择逻辑，未静默降档（日志明确显示 qn=120 → qn=116 的降档提示）。

## 连续优化第二轮（15:55–16:40，已发布 2.3.68.34）

本轮用 UIA 反复驱动：冷启动 → 搜索「植物大战僵尸」→ 打开首个视频 → 读首帧日志/进程计数 → 返回动态页/滚轮尝试；并做了 10 个提交后的 Release：

- `af17472`：主壳挂载时预加载账号资料（幂等保护），画质解锁优先复用账号页资料；已有 buvid3 时跳过 fingerprint/spi；bvid 使用 video_detail 缓存。
- `698ea37`：启动时后台预热 WBI 密钥（`BiliWbiSigner.WarmUpAsync`），首次解锁的 `SignAsync` 不再串行等 nav。

实测（同一视频，单次样本，网络有波动）：

| 阶段 | 16:17（2.3.68.32） | 16:39（2.3.68.36） |
|---|---|---|
| 画质解锁开始 → ui 字段 | 1.15s | 0.29s（资料缓存命中） |
| 画质解锁开始 → 成功 | 3.50s | 2.87s |
| 首帧 elapsed | 8873ms | 9957ms（网络波动，不能作严格对照） |

`2.3.68.34` 已构建 MSIX 并在本机注册，提交 `af17472` 已推送，GitHub Release `v2.3.68.34` 已创建（含 312MB MSIX）。之后又有 `698ea37` 一个提交；下一个 Release 按 10 个提交规则继续积累。

补充计数器（同机 Debug 2.3.68.36 播放 30s，`dotnet-counters`）：GC 堆中位 15.05 MB，分配 49.1 KB/s，Gen0/Gen1/Gen2 均为 0 次/秒，ThreadPool 线程 6、队列 0；基线 release 2.3.68.20 播放 30s 的分配中位为 913.6 KB/s、GC 堆 12.09 MB（不同配置，仅作趋势参考）。16:44 连续播放约 5 分钟后进程：WS 448.9 MB / Private 1112.3 MB / 118 线程 / 2984 句柄。

UIA 交互发现：从推荐卡片 `Invoke` 切视频时，日志出现 `NVvsr` 被停用及 `Couldn't resize swapchain ... 0x887a0005`，随后进程退出；该现象发生在 VSR 开启且连续播放后，属于稳定性问题，未纳入本轮性能提交，留给后续单独排查。

## 未完成项 / 风险

1. 任务 4 的 5 次快速切集首帧 P50/P95、并发请求数、线程池队列未系统采样；只在日志里验证了空降查询的首帧保护顺序。
2. 任务 1 改后没有同 release 配置内存回归，也没有 10 视频切换回落/句柄泄漏复测；代理/预取本机未启用，无法量化其内存收益。
3. 任务 3 的网络延迟抖动大，C# 与 Rust 的 P50 差异有时在噪声内；视频搜索的 C# 实现返回 0 条是本次回退的直接原因。Rust FFI 的双重 JSON 与 runtime 拆分未做。
4. 任务 2 未拆分 `PlayerViewModel`，未测页面切换/滚动帧时间与 Gen0/Gen1 分配；现有证据只支持“没有发现无意义重渲染”。
