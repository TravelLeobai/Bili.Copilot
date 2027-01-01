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
