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
"System.Runtime.TieredCompilation.QuickJitForLoops": true
```

当前默认全量写入 `System.GC.DynamicAdaptationMode=1`、`System.GC.ConserveMemory=5`、`System.Runtime.TieredPGO=true`、`System.Runtime.TieredCompilation.QuickJitForLoops=true`，并设置 `EnablePreviewFeatures=true`。
`PublishReadyToRun=true` 仍在 csproj 中；本地增量构建为避开 `crossgen2` 长耗时临时传了 `-p:PublishReadyToRun=false`。

## C# 14 语法试点

新增 `ExperimentalSyntaxProbe` 验证 `field` 关键字与 `extension(...)` 扩展成员在 .NET 11 SDK + `LangVersion=preview` 下可编译；
本次未改动业务语义，后续可把该探针替换为真实重构。

## 待补测量

- 首页/搜索页/播放页 Private Working Set 与 GC 暂停对比（需要在安静窗口跑 DATAS / ConserveMemory 组合）。
- 当前环境未完成该 A/B 数据采集，不写入推测数字。
