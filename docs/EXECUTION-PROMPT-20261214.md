# Bili.Copilot 全仓库现代化执行 Prompt（DSH 直接照此执行）

仓库：E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2（GitHub TravelLeobai/Bili.Copilot）
基线：master 当前 HEAD（2026-12-14 夜为 f2af891）
共同前提：生产代码优先；允许先建可逆候选实现，再用真实测量决定保留或回退；不要只写研究文档；不要为新 API 而改；不要降低画质/音质/弹幕数量/视觉质量；G: 盘不可用；不 push、不发版、不装证书。

## 0. 必读
docs/TASK-LEDGER.md（任务台账，只写状态/commit/实测/阻塞）、docs/porting/README.md、当前 HEAD 的 git log。此前审查只是线索，一律以当前源码为准。

## 1. 生产深化（第一层，直接做）
1) Win2D CanvasSpriteBatch：弹幕/直播弹幕/重复图标迁到批量绘制，减少独立 draw call、纹理切换、DrawingSession 与原生调用。
2) GPU Texture Atlas：真正做页内拼图（Shelf Packing + 分页 + 区域回收 + LRU + 活跃引用保护 + DPI 失效 + Device Lost 重建），替换当前「每条文字一张 CanvasRenderTarget」的写法；预算显存；正确处理彩色 Emoji、描边、半透明、高 DPI。
3) CanvasTextLayout 缓存：key=文本+字体族+字号+加粗+描边宽+颜色+DPI，与纹理缓存/图集索引/帧指令分层，失效精确（不能无差别清空）。
4) Rust 持久化引擎正式接管：检查 NativeDanmakuEngine / NativeLiveParser / NativeMediaIndex / NativeRangeMath 是否真到生产路径、C# 是否仍重复算、是否有不必要转换/句柄泄漏；扩到文本匹配、关键词过滤、空降分析、批量预处理、直播协议、媒体索引、缓存淘汰、高级弹幕数学。默认路径只允许一个引擎算同一批弹幕；旧 C# 引擎作回退与有限差分。
5) SafeHandle / LibraryImport：全仓审 DllImport / IntPtr / 回调 / GCHandle / Marshal；手头有所有权的资源包 SafeHandle（区分拥有/借用）；rust ABI 保持 repr(C)+长度+错误码，panic 不跨 C ABI。
6) 高频/低频状态隔离：播放进度、弹幕位置、GPU/RIFE 统计、缓冲量、直播消息、图片进度、mpv 属性事件、滚动状态，从整树 Render 与整棵 ViewModel 通知里剥离，用局部订阅/Ref/独立轻量控件/Composition 属性集/有界快照。
7) 有界缓冲与批量：Bounded Channel 做背压批处理（直播消息、MPV 事件、后台任务、图片加载、Rust 计算、通知）；播放控制/生命周期/投票/账户/错误事件不得 Drop 或合并；原生回调不得阻塞入队。
8) Reactor Memo / MemoCells：按当前包真实 API（先读 Reactor.xml，别按名字猜 API）在首页、搜索、热门、动态瀑布流、收藏、历史、稍后再看、评论、视频卡片、直播列表、播放器侧栏、设置页重复单元格上用；Keyed Reconciliation + 虚拟化 + 稳定业务 Key（BVID/CID/评论ID/动态ID/收藏夹ID/直播间ID），索引只给固定位置。

## 2. P1 选择性利用（候选 + 实测）
System.Threading.Channels（直播/MPV/后台）、System.IO.Pipelines（媒体代理/DASH/缓存写入/WebSocket，不另建缓存）、Span/Memory/ArrayPool/stackalloc（遵守 List 活跃期约束）、CollectionsMarshal（FFI 批量输入）、FrozenDictionary/FrozenSet（固定映射/过滤表）、SearchValues（字符/分隔符扫描）、Vector128/256（Zip/Unzip/Concat/Reverse/CreateGeometricSequence/Dot/Half↔Single 转换，先核 .NET 11 实际可用性）、JIT/Dynamic PGO（核现状，不要全仓加 AggressiveInlining）、Microsoft.Extensions.ObjectPool（带所有权/容量/重置/异常回收）、TimeProvider+Stopwatch（播放时钟、过期、重试间隔；每帧路径别硬套）、System.Threading.Lock（有竞争的短临界区）、LoggerMessage 源生成（高频日志）、GeneratedComInterface（可控 COM 层，别动框架包装器）、ReadyToRun（独立发布配置 A/B，需同时量冷启动/首次页面/首次播放器/包体/工作集；此前结论是包体 +35MB、运行期收益未测）。

## 3. P2 实验（要真实候选实现，不是文档）
Windows ML / ONNX Runtime 执行提供程序（RIFE 保持 DirectML 主线；保留 1080p/scale=1.0/60fps/33.3ms 目标）、Direct3D 12 精细化 GPU 资源治理、ComputeSharp GPU Compute（弹幕位置插值/颜色/大批量数值）、Composition 动画与原生属性集、自定义 CanvasSwapChain 宿主（Win2DAnimatedCanvas 不满足时的 240FPS 备选）、GPU compute shader、局部 NativeAOT（独立辅助程序，非整个 UI）、Rust SIMD（SoA/scratch/arena/有界并行；禁止 target-cpu=native 只为开发机；保留基线路径）。
每项都要：候选实现 → 行为对照 → 性能对照（同机同条件、A/B 只改一个变量）→ 生产准入或回退。

## 4. 必须替换或清理的旧技术栈
- 告警治理：NoWarn / SuppressMessage / Directory.Build.props|targets 审计；恢复 NU1903 漏洞告警；IL2026/IL3050/IL2067/MVVMTK0045/0046/CS1998/REACTOR_THEME 现状；建独立严格分析配置（不要一开始全部设成错误）。
- 旧兼容依赖：System.ValueTuple、System.Threading.Tasks.Extensions、System.Private.Uri、Microsoft.Bcl.HashCode、Microsoft.Bcl.AsyncInterfaces、Microsoft.Bcl.TimeProvider、System.Linq.Async 等 —— 区分直接/传递/第三方必需，逐项验证 restore+build+publish+MSIX。
- MVVM Toolkit：升级到经 WinUI3 验证的版本；[ObservableProperty] 字段 → partial 属性（MVVMTK0045/0046），保持属性名/通知顺序/x:Bind/Reactor 订阅语义。
- 旧弹幕组件：DanmakuFrostMaster / Danmaku.Legacy / Danmaku.Core / DanmakuRenderer 降级为回退并清死代码，保留高级/特殊弹幕兼容。
- 旧异步与同步写法：async void（UI 事件可保留但处理异常）、Task.Result/Wait/GetAwaiter().GetResult()、Thread.Sleep、无 CT、循环内 LINQ、重复 ToArray、全量响应缓冲、每次新建 HttpClient、反射序列化、高频闭包/装箱 —— 只改生产热路径与生命周期关键路径。
- 设置/持久化：AppStateStore/LiveEmoteStore/SettingsToolkit/SharedSettingsToolkit/后台通知状态；UI 线程同步 I/O、高频写、跨进程一致性、原子替换、损坏恢复；已做 JSON 源生成的别重迁。
- DI/所有权：GlobalDependencies/Service Locator/单例隐式持有已关闭播放器或原生资源 → 会话级所有权、Scoped、显式 Dispose/IAsyncDisposable。
- Richasy.MpvKernel：选择性内置源码或建本地封装（许可合规），优先拿回事件循环/属性观察/回调/创建关闭/排空/D3D11 surface/GPU 设备/多窗口/SafeHandle 的控制权；不得覆盖已定制的 RIFE/VSR/零拷贝。
- Richasy.BiliKernel 选择性现代化：媒体地址解析、CDN 候选、续期、登录凭据、直播数据、互动弹幕协议等有真实限制的接口；搜索/收藏/历史/资料/评论不动。
- 保留不动：XAML、x:Bind、成熟 Fluent 控件、MVVM 骨架、普通 Dictionary/List/lock、Serilog、Markdig、HtmlAgilityPack、QRCoder、ResourceGenerator（netstandard2.0 保持编译器宿主兼容）、已验收的 Reactor 搜索结果页、DPAPI、画质解锁、手动选画质/音质、RIFE/VSR/媒体缓存/CDN 独立恢复。

## 5. 测量与验收口径
固定采样窗口（播放后第 60 秒起采 20 秒，pos= 对齐）；alloc-rate 与 gen0 成对读；差异小于噪声不下结论；受污染数据作废；同机同条件、A/B 单变量；Release 口径测性能、Debug 数字只作参考。
禁止冒充 240FPS：不把 Update/Timer/Invalidate/OnDraw 回调频率、显示器刷新率、空画布或离屏吞吐当屏幕呈现；拿不到就写 unavailable。
性能目标（争取，不是已测得）：CPU −20~40%、高频托管分配 −30~70%、部分 UI 更新 −30~60%、高密度弹幕吞吐 2–4×、后台热点 2–5×、冷启动 −10~25%、弹幕最高 240FPS、1080p RIFE 向 33.3ms。
播放器 30 轮同进程启停 + 至少 10 分钟稳定性 + 多窗口/RIFE/VSR/画质切换/Seek/暂停恢复/设备丢失。

## 6. 分工（AgentTeams net11-hotpath）
release-d：t125 告警+旧依赖+MVVM；impl-d：t126 弹幕旧组件退出+原生互操作（并追 1000 条崩溃/500 update 异常）；media-d：t127 Channels/Pipelines/Span/同步 I/O；search-review：t128 能力覆盖矩阵+Reactor Memo/虚拟化；feat-d：t118 图集真页化（Shelf Packing）；verify-d/verify-e：t124 密度矩阵/生命周期；audit-d：独立审查是否真进生产链、宣传是否属实。
工作树隔离、共享文件单一归属、重活串行（构建/UIA/CPU/GPU benchmark 不并发）。