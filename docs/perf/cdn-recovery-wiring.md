# CDN 恢复的生产调用链：审计（t115 第一步）

只读审计，基线 `bili-copilot-v2` master `5db1f80`。**未改任何代码**。结论全部来自实际 grep / 读源码，行号为当前 HEAD。

## 0. 一句话结论（先纠正任务前提）

`MediaAddressRefresher` **不是完全没接**——它已经接进了**媒体字节代理**（t88 P2 `6e1479e` 的成果）：`MediaBufferProxyBridge` 造好「视频续期 / 音频续期」两个回调，塞进代理登记，代理在上游失败时按 `MediaUpstreamRecovery` 的决策调用 `TryRefreshAddressAsync`。

但生产上仍然等于没接，原因两条：

1. **入口被开关挡着**：整条链路在 `MediaBufferProxyBridge.IsEnabled` 里面，而这个开关是 `PrefetchProxyEnabled`，**默认 false**（`Services/Media/MediaBufferProxyBridge.cs:156-177`；`.cs:154` 注释自己写着"默认 false"）。代理关着 = 0 次续期。
2. **播放器层（不走代理的主路径）没有续期**：mpv 读到坏数据时的唯一处置是 `ReloadAtAsync` 全量重解析重建（`ViewModels/Core/PlayerViewModel/PlayerViewModel.cs:1114-1146` → `PlayerViewModel.Reload.cs:48-74`），既不看签名到期、也不分轨。

任务里问的 `MediaAddress.CreatedAt/ExpireAt` **在本仓不存在**；到期信息是按 URL 签名里的 `deadline` 现算的（`MediaUpstreamAddress.SignedDeadlineUnixSeconds` / `RemainingLifetimeAt` / `IsNearExpiry`，`Services/Media/MediaUpstreamAddress.cs:35,54-88`）。

## 1. 当前调用图

```
VideoMediaSourceResolver.GetPlayUrlsAsync            Resolvers/VideoMediaSourceResolver.cs:409
  ├─ 画质解锁（不动） / PlayUrlOptimizer.PickPlayableUrlAsync(seg.BaseUrl, seg.BackupUrls …)
  │                                                   :633 / :636（拿一排备份地址里"探测可播的那一条"回来）
  └─ if (MediaBufferProxyBridge.IsEnabled && …)      :197        ← 默认 false 的分岔点
        MediaBufferProxyBridge.CreateRequest(…)      MediaBufferProxyBridge.cs:203
          ├─ MediaAddressRefresher.BuildQualitySignature(videos/audios)   :239-240
          ├─ MediaAddressRefresher.Create(qn, codecid, sig, refetch)      :242  → VideoRefreshAddress
          └─ MediaAddressRefresher.CreateForAudio(audioId, sig, refetch)  :249  → AudioRefreshAddress
        TryWrapAsync → 两条独立登记
          ├─ video registration: RefreshAddressAsync=request.VideoRefreshAddress、BackupUrls=GetSameEntityAlternates(VideoUrl)   :387-392
          └─ audio registration: RefreshAddressAsync=request.AudioRefreshAddress、BackupUrls=GetSameEntityAlternates(AudioUrl)   :421-424
                  ↓ 字节读取失败（上游 4xx / 超时 / 读到半截）
        MediaBufferProxy.CopyRangeAsync → MediaUpstreamRecovery.NoteFailure(kind, address, hasAlternate, canRefresh)
                  │                                     Services/Media/MediaUpstreamRecovery.cs:127-187
                  ├─ kind=Retryable && address.IsNearExpiry(margin)  → RefreshAddress（:149-161）
                  │       └─ MediaUpstreamAddress.IsNearExpiry ← deadline 来自 URL 签名
                  ├─ Retryable && !nearExpiry && hasAlternate        → RotateAddress（:172-177）
                  ├─ 短时故障 → 退避重试，连输两次再 Rotate          （:182-187）
                  └─ Permanent / 次数用尽                           → GiveUp
                  ↓ RefreshAddress 分支
        MediaBufferProxy.TryRefreshAddressAsync        MediaBufferProxy.cs:1647
          └─ 续期回调（MediaAddressRefresher）：段数/清晰度签名不一致 → null；qn+codecid 对不上 → null
                  ↓ 成功则 MediaUpstreamAddress.TryReplace（要求"路径相同"） MediaBufferProxy.cs:1629/1681

mpv 侧（代理关，或代理也救不回）：
  PlayerViewModel.cs:1007  mpv 日志"partial file / Invalid data" → HandleMediaReadFailureAsync
  PlayerViewModel.cs:1114-1146  只做一次（_mediaReadRecovered 一次性闸 :1123，节流 2s :1117）
     → ReloadAtAsync(position-2s)   PlayerViewModel.Reload.cs:48-74 → ReloadAsync()（全量重解析 + 重建播放器）+ Seek
```

## 2. 缺口清单（每条 file:line）

| # | 缺口 | 位置 | 影响 |
|---|---|---|---|
| G1 | 续期链路被"代理开关"整体挡住，默认关闭 | `MediaBufferProxyBridge.cs:156-177`（默认 false）、`VideoMediaSourceResolver.cs:197` / `PgcMediaSourceResolver.cs:137` | 默认配置下**一次续期都不会发生**；`RefreshAddressAsync` 生产可达性 = 0（全仓只有测试 lambda 命中：`tests/BiliCopilot.MediaCache.Tests/MediaRecoveryTests.cs:180`） |
| G2 | 端到端"续期"日志不存在 | 全仓 grep `媒体地址续期` = 0 命中 | 判据要求的那行日志没有；代理只有 `DescribeRecovery()`（`MediaBufferProxy.cs:336-340`）输出 `refresh=N`，**没有原因、没有旧/新 qn**。"qn 不变"目前是**结构性保证**（`MediaAddressRefresher.SelectVideoUrl:141-165` 要求 id 相同、signature 相同），但无法从日志自证 |
| G3 | 播放器层没有"先续期、后重载"两级 | `PlayerViewModel.cs:1114-1146` | 一次读失败直接全量重解析（重建 client/surface），代价高；且 `_mediaReadRecovered` 只允许**一次**（:1123），第二次失败后不再自动恢复 |
| G4 | 音视频独立恢复只在代理内成立 | `MediaBufferProxyBridge.cs:392` vs `:424`（两条独立登记 + 独立 `MediaUpstreamRecovery`） | 代理关时，播放器层是单次 `ReloadAsync()`，音视频一起重建 —— 不满足"视频挂了音频不动" |
| G5 | 备用地址只在代理内被消费 | 填充：`MediaBufferProxyBridge.cs:387/421`（`PlayUrlOptimizer.GetSameEntityAlternates`）；消费：`MediaBufferProxy.cs:1574-1634` | `MediaProxyWrappedSource`（`MediaBufferProxyBridge.cs:119`）只带主地址下沉到 mpv；解析器外面 `PickPlayableUrlAsync` 只**挑一条**回来 → 播放器层手里没有任何备用地址 |
| G6 | 到期检测只有一个读点，且是"失败后" | 定义 `MediaUpstreamAddress.cs:54-88`；唯一读点 `MediaUpstreamRecovery.cs:149` | 加载前不检查 TTL；没有 `MediaAddress`/`ExpireAt` 这类类型（任务里问的两个字段不存在）；`MediaUrlFingerprint.cs:77-85` 只用于诊断字符串 |
| G7 | 故障注入钩子不存在 | 全仓 grep `BILICOPILOT_FAULT_INJECT` = 0 | 第三步无从做起 |

**已核对通过的部分**（避免下游重复造轮子）：

- 续期**不会改 qn/编码**：`SelectVideoUrl` 用快照里的 `qualityId`+`codecId` 精确挑段，对不上返回 null（`MediaAddressRefresher.cs:133-165`），外层再加一道 `IsSameQualitySignature`（`:58-61`）；代理侧还有 `TryReplace` 的"路径必须相同"闸（`MediaBufferProxy.cs:1629`）。三道闸都是"宁可失败也不降档"。
- 音频独立回调存在（`CreateForAudio`，`:75-96`），且音频续期不碰视频。
- 代理内的恢复策略有次数上限与分类（Permanent → GiveUp），不会无限重试。

## 3. 最小修补方案（给 impl，按优先序，不要全做）

**P1（把 G1 的入口问题解决 —— 推荐先做这一条）**
把"续期回调"从"代理专属"提升成"媒体源自带"：在 `GetPlayUrlsAsync` 返回前（`VideoMediaSourceResolver.cs:192` 之后 / `PgcMediaSourceResolver.cs:134` 之后）用 `MediaAddressRefresher.Create/CreateForAudio` 建好两个回调，和 `DashMediaInformation` 一起放进一个轻量载体挂到 `PlayerViewModel`（新增 `MediaPlaybackRecovery` 之类，**不要**动 `MpvSurfaceService`）。
然后在 `HandleMediaReadFailureAsync`（`PlayerViewModel.cs:1114`）里改成两级：
```
1) 先按失败轨别调用续期回调（视频坏 → 只调视频的；音频坏 → 只调音频的）
2) 续期成功 → 用新地址 ReloadAtAsync(target)；失败 → 才走现有的全量 ReloadAtAsync
```
这一条就把"默认路径也有续期、且能自证 qn 不变"补上，且完全不动代理/CDN 策略。

**P2（G4/G5，成本高一点，看 P1 真机效果再定）**
- 备用地址下沉：`MediaProxyWrappedSource` 加 `VideoBackups`/`AudioBackups`，与主地址同源（就是 `seg.BackupUrls` 经 `GetSameEntityAlternates` 过滤），`HandleMediaReadFailureAsync` 先试备份、再试续期、最后全量重载。
- 分轨：本仓 mpv 侧只有 `Client.PlayAsync(url, options)` 一次整体加载（`PlayerViewModel.cs:790` 一带），**没有独立的 audio-file 通道** → 严格的"只换音频不碰视频"在播放器层做不到；只能做到"只对坏的那条轨续期，然后整体 reload"。这条事实边界必须写进提交说明，不能宣称"完全独立"。

**P3（G2/G7，判据需要，和 P1 一起做）**
- 在续期回调的成功/失败两处补判据日志：
  `媒体地址续期：原因={signature-near-expiry|http-403|read-failure} 旧qn={qn} 新qn={qn} 位置={pos:F1}s 结果={ok|fail}`
  （旧/新 qn 都从快照取，实际一定相等；日志的意义是**可自证没有降档**）
- 仅 DEBUG 的注入钩子：`BILICOPILOT_FAULT_INJECT=addr-404|addr-timeout`，包在 `refetchCancellationToken` 外层——第一次调用返回 403/超时，第二次透传真地址。位置放在 `MediaAddressRefresher` 旁边（`Create` / `CreateForAudio` 内部统一入口），**发布构建里必须 `#if DEBUG`**，且不开变量时零行为差异。

## 4. 我为什么不继续做第二、三步

本任务派给的是**只读审计**成员（角色写明"不改代码"），而第 2、3 步都要改生产代码 + 真机故障注入验证；另外 `Services/Media/*` 这一片在共享工作区里长期有并发改动（t89/t88 都因为文件被别人改到一半而卡过）。所以本轮交付：调用图 + 缺口 + 可执行的最小补丁方案（上面 P1-P3，含落点行号），实施与真机取证交给 impl / verify 两条线。

## 5. 附：这次审计纠正的两个说法

1. "`MediaAddressRefresher` 没人调用" —— 准确说法是**只在代理开关打开时被调用**（bridge:242/249），默认关闭 ⇒ 效果上等于没人调用。
2. "备用地址没传递" —— 代理内部**有**（`BackupUrls`，bridge:387/421 填充、proxy:1574-1634 消费）；没传递的是**播放器层**（`MediaProxyWrappedSource` 只带主地址）。
