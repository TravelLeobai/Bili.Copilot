# DSH 执行提示词 · Bili.Copilot 性能现代化与旧技术栈清理

> 交付方式：把本文整体交给 DSH（可先用 `agent_teams` 拆子任务，按下文 Workstream 分工）。
> 仓库：`E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`，分支 `master`。

## 0. 背景与现状（必读）

- 技术栈：.NET 11（`net11.0-windows10.0.22621.0`）、WinUI 3 / WindowsAppSDK 2.6.5、Microsoft.UI.Reactor 0.1.0-preview.17、
  Rust 原生库 `src/Native/BiliCopilot.Native`（`cargo`，42 tests）、Win2D、DashScope/mpv 等。
- 构建：`cd src && D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false`
  → 必须 `0 个错误`（`TreatWarningsAsErrors=true`、`AnalysisMode=AllEnabledByDefault`）。
- Release：`pwsh -File tools\build-release.ps1 -SourceRef <sha> -WorktreeRoot D:\build-temp-dsh` → `dist\<sha12>\payload`。
- 部署（dev 包）：`Add-AppxPackage -Register <bin or payload 的 AppxManifest.xml> -ForceUpdateFromAnyVersion -ForceApplicationShutdown`，
  或 `pwsh -File tools\run-app.ps1`；UIA/截图：`tools\smoke-test.ps1`、`tools\uia-safe.ps1`、`tools\t55cap.ps1`（窗口截图）。
- 硬约束（用户红线，不得违反）：
  1. **不得改 `QualityUnlockService`**（画质解锁链路已回退锁定；`QualityUnlockService.cs` 必须是 `86b4998` 版本）。
  2. **不做自动画质/ABR**：不得按带宽/缓冲/窗口/GPU 自动升降画质音质；不得静默降画质；CDN 切换只定位为网络故障恢复。
  3. 不自动 ABR、不静默降弹幕/RIFE/VSR；不引入外部付费服务；不写 G: 盘。
  4. 不得在 Reactor 重渲染里销毁重建播放器实例（mpv client / PlayerSurface 由 PlayerViewModel 管生命周期）。
  5. 新增设置项必须真生效、可持久化；不得新增「只写不读」的假设置。
  6. 每个改动闭环：Debug 全解 0 错 → 部署 → UIA / 截图核验 → 关掉再启动一次 → git commit + push
     （push 用 `gh auth token` 拼 https URL：`git push "https://x-access-token:$tok@github.com/TravelLeobai/Bili.Copilot.git" master`）。
- 记录：所有改动同步写进 `docs/TASK-LEDGER.md`；不得虚报「已验证」。

## 1. 任务目标

在**不改变现有用户可见行为**的前提下，按下列 Workstream 做**低风险、可验证**的性能现代化改造与旧技术栈清理。
每个 Workstream 独立提交、独立验证；互不依赖的可以并行给不同子 agent，但合并前必须 Lead 统一编译 + UIA 回归。

## 2. Workstream 分工（子 agent）

### WS-A · Rust 持久化计算引擎 + 高风险原生互操作
- 评估把目前「每次调用跨 FFI 重新计算」的 Rust 热路径（弹幕引擎 `src/Native/BiliCopilot.Native/src/danmaku.rs`、去重、时间戳解析等）
  改造成**常驻引擎对象**（可复用状态），而不是每次 `new`；用 **`SafeHandle`** 包装原生句柄，用 **`LibraryImport`**（源生成 P/Invoke）
  替换现有 `DllImport`/手工 marshaling（逐文件 grep 确认可替换点）。
- 评估 **`GeneratedComInterface`** 覆盖哪些可控 COM 互操作（只做能验证的，别盲改 WinUI 内部 COM）。
- Rust 侧 SIMD（`std::arch` ×86_64/arm64）：**必须带运行时 CPU 特性检测 + 标量基线实现 + 一致性测试**（同一输入 SIMD 与 scalar 结果逐字节相等）。
- 候选向量操作：`Unzip`（分离交错数据）、`Concat`（向量组合）、`Reverse`（元素重排）、`CreateGeometricSequence`（批量数学）——
  只挑仓库里真实存在的热点数据批量计算（媒体缓冲 / 弹幕时间轴 / 亮度统计等），不要为用而用。
- 验收：`cargo test` 全绿（新增不变量测试）；Debug/Release DLL 双构建；UI 侧调用点编译通过；现有 42+ 测试不回退。

### WS-B · 高频异步/缓冲与解析（.NET 新原语）
- **`System.Threading.Channels`**：直播间消息、MPV 事件、后台任务的**有界队列**合并处理；
  **关键业务事件（投票结果、播放控制、错误事件）不得合并或丢弃**（队列满了要有明确的背压/丢弃策略，写代码注释）。
- **`System.IO.Pipelines`**：媒体代理 / 二进制协议处理（如本地 Range 代理、缓存代理）替换手写流拼接。
- **`Span<T>` / `Memory<T>`**：数据解析、媒体缓冲路径去数组拷贝（找 `ToArray()`/`Convert.FromBase64String` 等热点）。
- **`CollectionsMarshal`**：批量 FFI 输入（`AsSpan(list)`/`GetValueRefOrAddDefault`），只在**热**路径用。
- **`FrozenDictionary`/`FrozenSet`**：固定规则、过滤器、映射表（例如 CDN host 白名单、弹幕字符表、设置键表）；别把可变集合冻结。
- **`SearchValues<char>`**：大量字符/分隔符扫描（弹幕时间戳解析、cookie、URL 查询串）。
- 验收：单测覆盖边界（空输入 / 队列满 / 取消）；Debug 0 错；无 `ConfigureAwait(false)` 落到 UI 线程外碰 XAML。

### WS-C · 运行期吞吐与可测性
- **`.NET 11 JIT / Dynamic PGO`**：确认已在用（默认开启）；不要额外加环境变量硬开关；长期运行热路径可加基准度量。
- **`Microsoft.Extensions.ObjectPool`**：只给合适的可复用对象（比如解析缓存/临时缓冲），**不要池化带状态的 UI 控件**。
- **`TimeProvider`**：播放时钟、缓存过期逻辑注入 `TimeProvider`（生产用 `TimeProvider.System`），让测试能拨钟。
- **`System.Threading.Lock`**：把有竞争的短临界区从 `lock(object)` 换成 `System.Threading.Lock`（只换真正的热点，逐处注释原因）。
- **`LoggerMessage` 源生成**：替换高频日志字符串插值（`logger.LogInformation($"...")` 类）为源生成方法。
- 验收：编译 0 错、0 新警告；新单测（TimeProvider 拨钟 / 队列满 / 锁竞争不破坏语义）。

### WS-D · GPU 与动画（谨慎）
- **Direct3D 12**：只做「更精细 GPU 资源控制」的评估与试点（同步与资源生命周期复杂度高，先写 demo/提案，不改主链路）。
- **Composition 动画**：减少高频 UI 线程工作（弹幕/进度条/卡片悬停），确认不叠加过多 Composition 资源（逐项统计）。
- 验收：有对比数据（UI 线程耗时/帧率），可回滚；不改播放器生命周期。

### WS-E · Reactor 能力深挖（此前已引过 Memo/UseMemoCells，本次继续）
- **Memo / UseMemo / UseMemoCells / UseMemoCellsByKey / UseMemoCellsByIndex / UseCallback**：
  - 检查 `Reactor/*.cs`、`Controls/Settings/*`：长列表、设置卡片、评论区、弹幕面板继续用；
  - `UseMemoCellsByKey` 按 BVID/CID/评论 ID 稳定 key；`UseMemoCellsByIndex` 只给固定位置单元。
  - 注意分析器 `REACTOR_HOOKS_007`（builder 闭包捕获局部需用 static method group 规避）。
- **Keyed Reconciliation 与列表回收**：`VirtualList`/虚拟化组件 + 基于 BVID/CID/评论 ID 的稳定 key；分页追加保持原控件；
  瀑布流滚动减少布局失效；回收卡片的图片**先解绑再移除**（`ViewModel = null`）、状态重置；**不要用索引当业务身份**。
- **UseRef / UseElementRef**：播放器进度、音量、实时统计、弹幕位置等高频值不要每次都触发整树 Render；
  用 ref 保存非渲染状态 / 拿稳定原生控件 / 原生属性更新或 Composition；前提是**不能有两个冲突的状态来源**。
- **UseResource / UseInfiniteResource**：可研究用于新页面；已稳定的 ViewModel 业务服务**不要全面迁移**（避免重复请求/状态同步问题）。
- **Reactor 原生性能追踪**：优先用 Reactor 官方性能事件（devtools/ETW）而非仓库自写的 Render 计数工具；可移除旧的计数工具。
- 验收：每次改完 UIA 截图对比（设置页、弹幕面板、评论区、动态瀑布流、收藏页侧栏）；无回归崩溃。

### WS-F · ReadyToRun 启动优化（评估 + 实验开关）
- 在 Release / 独立发布配置里试 `PublishReadyToRun`（保留 non-R2R 基线对照）。
- 采集：冷启动时间、首次进页面时间、首次打开播放器时间、安装包体积、工作集内存、长期运行性能。
- 结论写进 `docs/TASK-LEDGER.md`：R2R 是否默认开启、哪些模块适合。
- 在此之前不要直接推 NativeAOT；需验证 WinUI、RuntimeAsync 与现有第三方依赖兼容。

### WS-G · 旧技术栈清理（替换/删除）
在动手前先 grep 确认引用为零或可替换，逐项小提交：
1. 设置页剩余 3 个旧 XAML 设置控件改为 Reactor 卡片并**删除对应 XAML/Code-behind**：
   `Controls/Settings/MpvExtraSettingControl`、`ProxySettingControl`、`AdSkipSettingControl`
   （以及已转换但仍残留的 `ThemeSettingControl` / `LayoutSettingSection` / `ScrollSettingControl` /
   `NavigationSettingControl` / `CloseBehaviorSettingControl` / `PlayerControlSettingControl` /
   `PlayerBehaviorSettingControl` / `ScreenshotSettingControl` / `DownloadSettingControl` /
   `CacheSettingControl` / `NotificationSettingControl` / `LoggerSettingControl` / `AboutSettingControl` /
   `SearchRecommendSettingSection` / `InvalidFavoriteRestoreSettingSection` / `AIResponseSettingControl` /
   `PromptTemplateSettingControl` / `QualityUnlockSettingControl` 等——确认无引用后再删）。
2. `SettingNames` 里已无消费者的残留键（此前审计：`CopyAfterScreenshot` 等已删；继续清 `QualityUnlockScriptUrl`、
   `QualityUnlockSendCookie` 这类仅在枚举里的——**QualityUnlock 相关先确认不动锁链逻辑**）。
3. 搜索框过滤能力：设置页侧栏的搜索框 `TextBox` 目前只保存输入、**未过滤**；给 `SettingsCards` 的卡片标题/描述登记可搜索信息
   （或改成产出一份可搜索的目录），实现按名称与描述过滤设置项。
4. 旧的 `TempPlaybackRate`/`IsPlayerSpeedShare` 等命名不一致可保留（用户可见），只清真正的死代码。

### WS-H · 集成验收（Lead 做）
- 全解 Debug 0 错；`cargo test` 42+ 全绿；Release 构建 `status=ok`。
- 部署后 UIA 逐页过一遍：设置（19 个二级页 + 首页 + 侧栏搜索框 + 选中描边）、收藏侧栏、动态瀑布流、
  消息、直播、弹幕面板、评论、播放器起播。
- 关掉再启动一次确认无「重开打不开」。
- 提交全部 push 到 `master`；`docs/TASK-LEDGER.md` 更新每项状态（Implemented / Verified / Cancelled）。
- 汇报格式：每个 WS 一段「改了什么文件 / 验证方式 / 实测数字 / 遗留」。

---

## 变更记录（2026-12-19 深夜）

- WS-F（ReadyToRun 实验）与 WS-D 的 D3D12 评估：**取消**。
- 新增：**NET 11 SIMD 全面挖掘 + Reactor.Advanced 深度应用**——核查 SDK/运行时/CPU 向量支持；Vector<T>/Vector128/Vector256/Vector512（硬件支持时）；System.Runtime.Intrinsics 的 Zip、Unzip、Concat、Reverse、CreateGeometricSequence、Dot、Half 与 Single 批量转换；优先用于 240FPS 播放器架构。同时检查 Win2DCanvas、Win2DVirtualCanvas、Win2DAnimatedCanvas、UseDrawState、UseDrawCommand、UseCanvasResources、Shared CanvasDevice 及当前版本其他绘制能力。探针结果见 docs/TASK-LEDGER.md 同日「任务清单调整」一节。
