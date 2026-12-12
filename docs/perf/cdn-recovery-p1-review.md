# t115 P1+P3：不交 patch，改交在飞实现的对账（2026-12-13 03:0x）

## 为什么没有 patch 可交

我按队长要求起草了 P1+P3 的 diff（新载体 + 续期回调 + 两级恢复 + 注入），写到一半发现**共享工作区里 impl-d 已经把 t116 实现了**（未提交，`git status`：7 个文件 M + 新文件 `Services/Media/MediaPlaybackRecovery.cs`）。我那份 patch 一旦被 apply 就会和它在飞改动撞出**两个载体类型、两套注入钩子**。

所以：`docs/perf/cdn-recovery-p1.patch` 已删除（它本身也是坏 patch，`git apply --check` 报 corrupt）。这里改成对**实际在飞代码**的对账，供 impl-d 提交前收口。

## 在飞实现（我只读核对，未改动）

| 文件 | 改动 |
|---|---|
| `Services/Media/MediaPlaybackRecovery.cs`（新，68 行） | 载体 + `MediaRefreshResult` 记录 |
| `Services/Media/MediaAddressRefresher.cs` | `+CreatePlaybackRefresh`（一次取回视频+音频两条轨）、`+PrepareRefetch`（仅 DEBUG 注入） |
| `Services/Media/MediaBufferProxyBridge.cs` | `+CreatePlaybackRecovery`（**不查 `IsEnabled`**，:272/:285） |
| `Resolvers/MediaSourceResolverBase.cs` | `+Recovery`、`+TryStageRefreshedAddress`（virtual，默认 false） |
| `Resolvers/VideoMediaSourceResolver.cs` / `PgcMediaSourceResolver.cs` | `GetSourceAsync` 里无条件建载体；`TakeStagedUrls() ?? GetPlayUrlsAsync()` |
| `ViewModels/Core/PlayerViewModel/PlayerViewModel.cs` | 两级恢复 + 判据日志；`+TryRefreshMediaAddressAsync` |
| `ViewModels/Core/PlayerViewModel/PlayerViewModel.Methods.cs` | `+MediaRefreshRecoveryLimit = 3`、`+_mediaRefreshRecoveryCount` |

## 队长四条约束：逐条对账

1. **不依赖 `PrefetchProxyEnabled`** —— ✅ 成立。`MediaBufferProxyBridge.CreatePlaybackRecovery`（:285）不看 `IsEnabled`（该开关只在 :426 的代理包装分支里用）；两个解析器都在 `GetSourceAsync` 里无条件建模。
2. **`_mediaReadRecovered` 从一次性闸改成"成功续期后重置"** —— ✅ 成立，而且比我的原方案稳：成功路径 `_mediaReadRecovered = false`（`PlayerViewModel.cs` 新 `TryRefreshMediaAddressAsync` 尾部），另加 `MediaRefreshRecoveryLimit = 3` 封住"续期成功→重载→再坏"的循环。
3. **边界写进注释** —— ✅ 成立。VM 的 XML 文档明写"mpv 只有一次 `PlayAsync`、没有独立音频通道，所以续期成功后仍是整体 reload，做不到只换音频视频不断"；`MediaPlaybackRecovery` 类文档也写了。
4. **日志要能自证没降档** —— ⚠️ **只成立一半**，见 F1。

## 需要收口的问题（按严重度）

### F1（medium）判据日志里的「新qn」是同一个快照变量的复述，不是"选中结果"

`MediaAddressRefresher.CreatePlaybackRefresh`（:180 附近）成功分支：

```csharp
return new MediaRefreshResult(videoUrl, audioUrl, videoQualityId, audioQualityId, null);
```

第三个参数就是**入参** `videoQualityId`。VM 打日志时 `旧qn={recovery.VideoQualityId}`、`新qn={result.VideoQualityId}` —— 同一个快照读两次，**必然逐字相等**，这行日志证明不了"没降档"，只能证明"我拿到了自己传进去的值"。真正能证伪的是失败分支的 `quality-signature-changed` / `segment-missing`（这两条确实有效，因为 `SelectVideoUrl` 要求 `Id == 快照 qn && CodecId == 快照 codecid`）。

`MediaPlaybackRecovery.cs:16` 的注释"实际匹配到的视频 qn（等于快照值）"**这句话不成立**（没有"匹配到的 id"被回传）。

**requiredFix（二选一）**：
- 要么让 `SelectVideoUrl` 的命中段 id 回传：`MediaRefreshResult` 增加 `MatchedVideoQualityId`，由 `CreatePlaybackRefresh` 里匹配到的 `segment.Id` 填，日志打"新qn=MatchedVideoQualityId"——这样两值来自两条不同路径，才算自证；
- 要么按实事改文案：日志/注释写成"旧qn/新qn 均取自发起播放时的快照（防降档由 signature + codecid 两道闸保证）"，别写成"实际匹配到的"。

### F2（medium）只有音频续期成功也会被当成"续期成功"，可能造成只出声不出画

`MediaRefreshResult.HasAny` = 只要任一 URL 非空即为 true。视频轨存在但续期没拿到视频地址（`VideoUrl=null, AudioUrl=非空`）时，VM 仍会 `TryStageRefreshedAddress` 并 `ReloadAtAsync`；解析器 `TakeStagedUrls()` 返回 `(null, audioUrl)`，随后走 `else if (!string.IsNullOrEmpty(audioUrl)) { fileUrl = audioUrl; }` 分支 —— **只有音频，画面黑**。

**requiredFix**：判定改为"有视频轨就必须有视频地址"（例如 `HasVideo => !string.IsNullOrEmpty(VideoUrl)`，另加 `HasAudioOnly` 仅用于纯音频媒体），视频缺失时返回 `Failure="video-track-lost"` 并退回全量重载。

### F3（low）注入计数器是进程级静态，不是"每场次"

`#if DEBUG private static int s_faultInjectCalls;`（`MediaAddressRefresher.cs:41`）：进程里**第一次**续期失败后永远透传。同一进程里测第二场（换集、换视频、或第一场先触发过一次）时注入已经用完，判据会拿到"没有注入"的假象。

**requiredFix**：加一个仅 DEBUG 的重置入口（`internal static void ResetFaultInjection()`），在 `PlayerViewModel` 里 `_mediaRefreshRecoveryCount = 0` 的同一处（`PlayerViewModel.cs:411` 附近的每场复位块）调一次。

### F4（low）8 秒 CTS 的取消被当成"续期失败"，会白走一次重载

VM 里 `catch (Exception ex)` 会把 `OperationCanceledException` 也吞成 `Failure=OperationCanceledException`。换集/关窗撤 token 时，本该安静退出，却会打一条失败日志再走全量 `ReloadAtAsync`。

**requiredFix**：`catch (OperationCanceledException) { return false; }` 单独一支（且此时**不应**继续重载）。

### F5（low）工厂放在 `MediaBufferProxyBridge` 上，解耦只在行为层

`CreatePlaybackRecovery` 放在代理桥里，功能上没问题（不查开关），但"续期=代理"的错觉会留在代码导航里。建议后续挪到 `MediaPlaybackRecovery` 同文件的静态工厂上（纯搬家，不改行为）。

## 已核对通过、不用再动的

- 「不降档」三道闸一层没拆：`IsSameQualitySignature`（段数/清晰度标识）、`SelectVideoUrl`（qn+codecid 精挑）、代理侧的 `MediaUpstreamAddress.TryReplace`（路径相同）。
- **staged 地址只消费一次**（`TakeStagedUrls` 取出即清），避免换集拿到上一集的旧签名；且"用暂存地址而不是重解析"这一步是对的——重解析会重排 CDN 候选、可能触发画质解锁，等于把续期变成换档。
- `PrepareRefetch` 未设环境变量时 `return refetch`（零包裹、零日志）；Release 走 `#else return refetch`，整段注入编译掉。
- 注入语义符合 P3：首次必败（`addr-404` 抛 `HttpRequestException`、`addr-timeout` 延迟 400ms 后抛 `TimeoutException`），第二次透传。
- 环境变量必须**用户级**这条已写进注释（`#if DEBUG` 那段），与本轮真机结论一致。
- 番剧解析器与点播同构（`Recovery` + `TakeStagedUrls` + `TryStageRefreshedAddress` 三件套对称）。
