# 独立审查：今晚合入 master 的五笔（434cd79 / eb30f4b+6155366 / 1afcc6c / 0653de8）

只读审查（未改任何代码）。基线 `bili-copilot-v2` master `164917a`；结论全部来自 `git show` 的实际 diff + 公开 proto 对照 + `git grep` 调用链，不采信提交说明。

## verdict：`needs_revision`

一条 high（互动弹幕 protobuf 字段号读错，功能静默半残）、两条 medium（零长度字段错位、高刷屏可能整场停在 60）、七条 low。

---

## 1. `1afcc6c` 互动弹幕手写 protobuf —— **1 条 high + 2 条 medium/low**

### R1（high）`extra` / `idStr` 字段号读错两位

`Services/Danmaku/CommandDanmakuParser.cs:104-109` 的映射：

```csharp
case 7 when wireType == 2: extra  = reader.ReadString();
case 8 when wireType == 2: idStr  = reader.ReadString();
```

公开 proto（`bilibili/community/service/dm/v1/dm.proto`，多份镜像一致，见文末链接）里 `CommandDm` 是：

```protobuf
int64 id = 1; int64 oid = 2; (int64|string) mid = 3;
string command = 4; string content = 5; int32 progress = 6;
string ctime = 7; string mtime = 8;   // ← 这两个是时间字符串
string extra = 9; string idStr = 10;  // ← 负载 JSON 与 dmid 在这里
```

即：**`extra` 实际读到的是 `ctime`（创建时间字符串），`idStr` 读到的是 `mtime`**；真正的 `extra`(9)/`idStr`(10) 落进 `default` 被 `TrySkip` 跳过。

后果（全是静默的）：
- `ParseExtra`（`:183-247`）拿 `ctime` 当 JSON 解 → 数字形态（如 `"1753486922"`）解析成非 Object → 五个 payload 全 null；带横线的日期形态（`"2025-07-26 10:22:02"`）直接 `JsonException` → 同样全 null。于是 `#VOTE#` 没有选项/票数（`VoteCommandPayload.Options` 恒空）、`#LINK#` 没有 bvid/标题、`#UP#` 没有头像、`#GRADE#` 没有均分/人数、`#ATTENTION#` 没有坐标（`Normalize` 得 null → 一律贴底，`GetAnchor` 见 `:116-127`）。
- `Id`（`:165-167`）取 `idStr` → 实际是 `mtime` 字符串；`ExtraRaw`（`:174`）是 `ctime`。两者都会进日志/诊断，排查时会被带偏。
- 卡片只剩「正文 + 分类标题」，功能看起来"能显示"但**核心信息全丢**——正是"字段号读错、静默出垃圾"的形态。

**requiredFix**：把 `case 7/8` 改成 `case 9 → extra`、`case 10 → idStr`，`7/8` 只做跳过；并补一条用真实 `DmViewReply` 字节（可从 `x/v2/dm/web/view` 抓一份有互动弹幕的样本，脱敏后作为固定 fixture）断言 `ExtraRaw` 能解析出选项/标题的测试——当前 `tests/` 里**没有任何** `CommandDanmaku` 覆盖（`grep CommandDanmaku|DmViewReply tests/` 零命中）。

### R2（medium）零长度 length-delimited 字段会导致后续解析错位

`CommandDanmakuParser.cs:387`：

```csharp
var length = ReadVarint();
if (length <= 0 || length > _span.Length - _position) return false;
```

`length == 0` 在 protobuf 里**合法**（空嵌入消息 / 空 bytes / 空重复字段）。这里返回 false 时**长度 varint 已经被 `ReadVarint` 消费掉**，调用方 `ParseDmView`（`:46` 条件失败）随后走到 `:56` 的 `TrySkip(wireType)` → 又读一个 varint 当长度，从此**整体错位**（下一个 body 字节被当成长度/标签）。同族问题在 typia 的 issue 里有完整复现（见文末）。

目前后果被下游过滤兜住（`Classify` 白名单 + `Clean` 控制字符判废），不会崩、也大概率不会画出垃圾卡片，但「截断/畸形负载 → 已解出来的留着」这条注释承诺的优雅降级在零长度字段上不成立。

**requiredFix**：`length == 0` 视为合法（`value = default`、`return true`），只把 `< 0`（其实 `ReadVarint` 返回的是无符号 long，负值即超长）与越界判 false；或让 `TryReadLengthDelimited` 失败时把游标推回长度 varint 之前，让调用方的 `TrySkip` 面对同一位置重读。

### R3/R9/R10（low）

- `CommandDanmakuService.cs:121` 只把 `'{'` 开头的响应当 JSON 错误体；`'['`、HTML 错误页、gRPC 错误帧都会进 protobuf 解析（好在 R2 那套保守规则会让它得 0 条）。建议同时判 `[` / `<`，或先看 `Content-Type`。
- `ParseCommandDm` 的 `case 3`（`:92-94`）只支持 varint 形态的 `mid`；公开 proto 有两个版本把它写成 `string`（wire type 2），此时 `SenderId` 会静默变 null。不渲染、不报错，属可接受，但建议注释里写清"只认 varint，string 形态丢弃"。
- `TryReadTag`（`:342-360`）对超大 tag 用 `(int)(tag >> 3)`，可能截成负值后按"结束"处理。方向保守，不构成风险，记录备查。

### 已核对通过的部分（避免误伤）

- **只读边界成立**：只 `GET x/v2/dm/web/view`、不带 csrf、没有任何写请求（`CommandDanmakuService.cs:90-141`）；缓存 10 分钟、最多 8 个分 P（`:28-31`）。
- **越界/长度钳制**：`length > _span.Length - _position` 拒（`:387`）、`Advance` 边界检查（`:419-428`）、varint 最多 10 字节且超长即停（`:366-381`）→ 无 OOB 读；负长度（无符号 long 溢出）被 `length <= 0` 挡住，这类"负长度崩溃"在 wire/protobuf 的公开 advisory 里是真实攻击面，这里方向是对的。
- **`command` 非法值安全丢弃**：`Classify` 只有 6 个白名单值（`:132-141`），其余 `Unknown` → `ParseCommandDm` 返回 null → 不生成卡片；`Clean` 再拦控制字符 + 200 字上限（`:280-301`）。**二进制垃圾进不了白名单，因此"把垃圾画上屏"这条路是堵住的。**
- 卡片 `IsHitTestVisible = false`（`CommandDanmakuCard.cs:49`）→ 不会抢播放器点击；`CommandDanmakuPanel` 不参与撑开父级（`MeasureOverride` 返回 default）。

---

## 2. `eb30f4b` 高刷 + `6155366` 封顶 —— 1 条 medium + 2 条 low

### 设置时机（好）

`VideoDanmakuPanel.xaml.cs:70` 先 `AttachHostObservers()` 再 `ReloadRenderer()`；`:94-96` 在 `DanmakuFrostMaster` 造出 `CanvasAnimatedControl` **之后**从 `RootGrid.Children` 取到画布再 `SyncDanmakuFrameRate(announce: true)` —— 时机正确（不是建画布之前）。

### R4（medium）岛环境晚就绪时可能整场停在 60Hz

`SyncDanmakuFrameRate` 只在两处被调：建画布一次（`:96`）、`XamlRoot.Changed` / `AppWindow.Changed`（`:263`、`:269`）。若建画布时 `XamlRoot?.ContentIslandEnvironment` 还没就绪（代码注释自己承认"有可能比 Loaded 晚一拍"，`:220-221`），`GetHostWindowHandle()` 返回 0 → `GetRefreshRate(0)` = 60 → **早退、不写属性**；此后只有等窗口位置/尺寸/DPI 变化才会补。144Hz 用户整场 60Hz（= 本提交想修的症状原样保留），且日志里只有一行 `hz=60 (canvas default)`，看不出是"真 60Hz"还是"读不到窗口"。

**requiredFix**：加一条确定性补同步——首次 `Update`/`Render` 回调里（或 `RootGrid.SizeChanged` 第一次）再 sync 一次；`GetRefreshRate` 返回 60 与"hwnd==0"要能区分（把 hwnd==0 的结果单独打一行 Debug）。

### R5（low）120 封顶在 144/165Hz 屏上是非整数比

`Math.Max(60, Math.Min(panelHz, 120))` 的映射逐档核对：

| 面板 | 24 | 30 | 60 | 75 | 120 | 144 | 165 | 240 | 480 |
|---|---|---|---|---|---|---|---|---|---|
| 生效 hz | 60 | 60 | 60 | 75 | 120 | 120 | 120 | 120 | 120 |

- **不会把 60Hz 屏提到 120**（`Math.Min` 在前）✓；60Hz → 周期 == `TargetElapsedTime` 默认值 → `delta < 0.1ms` 早退 → **零属性写入**，行为与改动前逐字一致 ✓（`：296-311`）。
- 24/30Hz 被 `Math.Max` 拉到 60，但 60 就是画布默认值 → 同样早退 → 实际仍是旧行为，**不会更卡也不会变静止** ✓。
- 144/165Hz 封到 120 后是 5:6 / 8:11 的非整数推进比 → 会出现周期性微抖（120 步/秒 配 144 次/秒 刷新）。240/480 反而是干净的 2:1 / 4:1。按提交说明这是**用流畅度换 CPU** 的自觉取舍，但 144Hz 面板恰恰是高刷用户主力，建议要么在说明/日志里明说这条，要么取「≤120 的最大整数分频」（144→72、165→55 意义不大）或把上限做成 144。

### R6（low）重挂时会重复订阅旧 `XamlRoot`

`AttachHostObservers`（`:206-217`）每次 `OnControlLoaded` 都会执行 `_observedRoot = XamlRoot; _observedRoot.Changed += ...`，但**没有先对旧 `_observedRoot` 解绑**。面板是 `ReattachAwareControlBase` 派生、重挂是设计内行为（本仓 t38/t46 一整个族的问题），旧 root 上的 handler 会留一份（`SyncDanmakuFrameRate` 被多调一次无害，订阅泄漏真实存在）。`DetachHostObservers` 只解当前那一个。**requiredFix**：入口先 `DetachHostObservers()` 再挂。

---

## 3. `434cd79` 空降助手节点迁移 —— 迁移本身成立，2 条 low

### 已核对通过

- **旧节点确实不再是默认主备**：`BuiltInNodes` 只剩 v2 三台（`SponsorServerRegistry.cs:157-162`）；`OfficialUrl`（ajay.app）从候选表移除、`bsbsb.top`/`bsbsb.cc` 降级为 `LegacyBarePrimaryUrl`/`LegacyAliasUrl` 兼容常量（`:70-78`）；`getReadCandidates` 正常路径不再产明文候选。`BuiltInVersion 1 → 2`（`:110`）满足 OTA 只收严格递增版本的前提。
- **OTA 源指向新上游**：`UpstreamOtaFallbackUri` → `BiliSponsorBlock/plugin@master/ota/servers.json`（`:86-87`）。
- **空清单容错区分了「全解析失败」**：`TryParseOtaPayload` 先 `nodesProp.ValueKind == Array` 校验（`:468-469`），再 `var declared = nodesProp.GetArrayLength()`（`:476`）；`declared > 0 && nodes.Count == 0` → 拒（`:514-517`，= 格式坏/投毒），`nodes.Count > 0 && 无 HTTPS` → 拒（`:519-522`）；`nodes: []` → 解析成功、Nodes 空 = "没有动态清单，保留内置"。**t72 的说法与代码一致。**
- **测试同步更新且加了硬断言**：`tests/BiliCopilot.Notify.Tests/Program.cs` 断言 `healthy[0..2]` 是 v2 三台、`!Contains("ajay.app")`、`!Contains("bsbsb")`、放开明文回退也只有 3 个 HTTPS、空 `nodes: []` 现在应解析成功。

### R7（low）旧域名的"默认服务器"常量没跟着迁

`Services/SponsorBlockService.cs:43` `MirrorServer = "https://bsbsb.top"`、`:74` `DefaultServer => MirrorServer`、`:48` `FallbackServer = "http://103.236.70.57:9876"`、`:72` 注释仍写"默认服务器：官方主站（bsbsb.top）"。当前请求路径走的是 `Registry.GetReadCandidates`（`:101`、`:226`），这三个常量在本仓**没有调用点**（`grep CurrentServer|DefaultServer|MirrorServer|FallbackServer` 只在同文件内命中），所以现在不产生坏请求；但 `CurrentServer` 的回退值仍是死域（`:79-87`），谁把它接进请求路径就复活 v1 + 明文镜像。**requiredFix**：删掉或改指 `Registry.BuiltInNodes[0]`，注释与 v2 表对齐。

### R8（low）`RefreshFromOtaAsync(allowFallbackSnapshot: true)` 的注释与语义

`:581-585` 把"只在所有 HTTPS 失败才用快照"改成"总是允许"，理由是官方 `/api/ota` 稳定 503。这会让每次后台刷新都多打一次 jsDelivr（快照现在恒 `nodes: []`）。属可接受，但建议在 `SponsorOtaRefreshResult.Reason` 里把"快照为空"和"快照拉不到"分开（现在都落 `Empty`/`Unreachable`），否则真机排查分不清。

---

## 4. `0653de8` 激活兜底 —— 方向对，2 条 low

- `OnInstanceActivated`（`App.xaml.cs:344-370`）已 `TryEnqueue` 回 UI 线程（原本就有，这次加强了内容）：有壳且不可见先 `Show()` 再 `Activate()`，无壳 `LaunchCommand.Execute` 重建 —— 与 WindowsAppSDK 单实例样例一致 ✓。
- `Exit()` → `Process.GetCurrentProcess().Kill()`（`:225-232`）符合官方对 ms-xaml#5931 的绕法 ✓。

### R9（low）这条 Kill 分支基本不可达，注释的因果说反了

`Program.cs:51-54` 在**进 XAML 之前**就做单实例重定向并 `return`，所以 `App.OnLaunched` 的 `else`（!IsCurrent）只在两种窄情形下才到：①`Program.TryRedirectToPrimaryInstance` 抛异常（`Program.cs:99-103` 吞掉后按主实例继续）之后这里又判定 `!IsCurrent`；②两次 `FindOrRegisterForKey` 之间键被释放。t108 抓到的僵尸（pid 15932，32MB、零窗口）是否出自这条路径，**提交说明没有给出证据链**。另外 `Kill()` 跳过 `ExitApp()` 里的 `MediaBufferProxyBridge.Shutdown()` / `_notificationManager.Unregister()`（`App.xaml.cs:377-392`）——对被重定向进程无害（它没建过那些对象），但注释应写明"这里是兜底，不是主路径"。

### R10（low）`OnInstanceActivated` 没有空/异常护栏

`:349` 直接 `GlobalDependencies.Kernel.GetRequiredService<AppViewModel>()`：若激活早于 `GlobalDependencies.Initialize()`（或 `ExitApp` 之后到进程真正退出之间），`Kernel` 为 null → NRE 在 `TryEnqueue` 里抛出 → 被 `OnUnhandledException`（`e.Handled = true`）吞掉 → **静默什么都不发生**，日志里也查不到（那条 catch 里用的是 `this.Get<ILogger<App>>()`，Kernel 为 null 时它自己也会炸）。建议 try/catch + 直接 `Serilog.Log`。

---

## 5. 一句话总表

| 提交 | 结论 | 必修 |
|---|---|---|
| `1afcc6c` | **needs_revision** | R1（字段号 7/8→9/10，high）、R2（零长度 LEN 错位，medium） |
| `eb30f4b`+`6155366` | **needs_revision** | R4（岛晚就绪时可能整场 60Hz，medium）、R6（重挂重复订阅，low） |
| `434cd79` | **pass（带低项）** | R7（旧域名常量未迁，low） |
| `0653de8` | **pass（带低项）** | R9/R10（注释因果、缺护栏，low） |

## 6. 外部依据

- `CommandDm` 字段号（`extra = 9`、`idStr = 10`、`ctime = 7`、`mtime = 8`）：[bilibili-API-collect dm.proto](https://raw.githubusercontent.com/SocialSisterYi/bilibili-API-collect/bb437d2012e6291b38c78d42755db9d836d4975f/grpc_api/bilibili/community/service/dm/v1/dm.proto)、[bilibili-grpc-api-go dm.proto](https://github.com/XiaoMiku01/bilibili-grpc-api-go/blob/master/bilibili/community/service/dm/v1/dm.proto)、[danmaku_view_proto.md](https://github.com/Haleclipse/bilibili-API-collect/blob/master/docs/danmaku/danmaku_view_proto.md)
- 零长度 length-delimited 字段会打乱解析（同族缺陷）：[typia#2116](https://github.com/samchon/typia/issues/2116)
- 负长度 / 长度溢出导致越界：Wire [GHSA-7xpr-hc2w-34m9](https://github.com/square/wire/security/advisories/GHSA-7xpr-hc2w-34m9)、[GHSA-9rm7-3qhh-h2mc](https://github.com/square/wire/security/advisories/GHSA-9rm7-3qhh-h2mc)（本仓 `length <= 0` 与越界检查已经挡住这类，记录备查）
