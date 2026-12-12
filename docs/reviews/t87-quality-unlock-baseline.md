# t87 画质解锁现状 · 回归基线 · CDN 探测越权核查（§5.1 / §5.4 / §4 / §5.2）

- 基线：`master` HEAD = `8fdd46f`（2026-12-12 复核）
- 方法：只读。逐文件读生产代码 + `git log` 追溯；未构建、未启动、未改生产代码。
- 结论口径：**以当前 HEAD 为准**，不假定历史缺陷仍在。

---

## A. 画质解锁完整链路（§5.1）

### A1 生产代码落点

| 环节 | 落点 |
|---|---|
| PlayURL 请求 | `Resolvers/VideoMediaSourceResolver.cs:271` `playerService.GetVideoPlayDetailAsync(...)`；预解析缓存命中短路 `:243-252` |
| 视频/音频轨道解析 | 同文件 `:370-371` `_playbackInfo.Videos / .Audios`；轨道选择 `:380-382`（qn + 偏好 codec，音频取最高档） |
| 画质候选构建 | `:225` `[.. _playbackInfo?.Formats]`；账号门禁过滤 `:92-95`（`p.IsEnabled`） |
| 画质选择（用户偏好） | `:88-149` `GetCurrentFormat()`；偏好入口 `QualityUnlockService.PickPreferredQuality`（`Services/QualityUnlockService.cs:93`），阶梯 `:80`，偏好枚举 `:59/:73` |
| 画质解锁（UGC） | `Resolvers/VideoMediaSourceResolver.cs:394-536`：阶梯 `:403` + **8s 预算** `:409-420` → `QualityUnlockService.GetPlayUrlsAsync`（`Services/QualityUnlockService.cs:293`） |
| 画质解锁（PGC） | `Resolvers/PgcMediaSourceResolver.cs:224-231` → `TryUnlockAsync` `:264-321` → `QualityUnlockService.GetPgcPlayUrlsAsync`（`:381`） |
| 现有 CDN 优选 / 测速 | `Services/CdnAccelerator.cs:282` `RankHostsAsync`（探测 24 个候选，6h 缓存 `:297`）、`:186` `Rewrite`、`:261` `RotateHost` |
| 现有验活（可达性） | `Toolkits/PlayUrlOptimizer.cs:177` `IsPlayableAsync` → `:216` `IsReachableAsync`（`Range: bytes=0-9`，4s 超时 `:238`，不跟随跳转 `:288`） |
| 换节点重试 | `Toolkits/PlayUrlOptimizer.cs:189` `TryRebindAsync`；`:38` `PickPlayableUrlAsync`（原始地址 → 换 host → 兜底） |
| 视频 / 音频分别回退 | `Resolvers/VideoMediaSourceResolver.cs:458-478`（视频）与 `:489-517`（音频，`audioFallbackToNormal`） |
| 画质选择 UI | `ViewModels/Core/PlayerViewModel/PlayerViewModel.Methods.cs:1927-1990` `LoadSourcesAsync` → `Sources`/`SourceItemViewModel`；切换 `ViewModels/Core/PlayerViewModel/PlayerViewModel.cs:1290-1312` `SelectSourceAsync`；设置页 `Controls/Settings/PlayerBehaviorSettingControl.xaml:75-86` + `GetPreferQualityVisibility`（`.xaml.cs:21`，解锁开启时隐藏旧偏好） |

### A2 git 追溯

| 提交 | 主题 |
|---|---|
| `b070e85` | fix(画质解锁): 按偏好挑流，不再永远取返回里的最高档 |
| `5bb16cb` / `8f49d28` | 画质偏好并入画质解锁（选项含自动最高 / 1080P60 / 1080P 高码率）；解锁开着时隐藏旧偏好 |
| `9a5fc46` | fix(CDN): 「自动优选」在解锁分支不生效 |
| `fe321d8` | fix(player): 画质解锁 / 空降助手双双失效（根因 InvalidCastException） |
| `6591a66` | fix(player): CDN 验活识别劫持跳转 + 打开失败自动换节点/回落 |
| `1ae3e46` | fix(player): 音轨验活失败不再连坐视频，4K 解锁恢复生效 |
| `d1b8bd5` | fix(播放器): 顶栏画质按实际生效的 qn 显示 |

### A3 已知边界在当前 HEAD 的状态

| 历史问题 | 当前状态 | 证据 |
|---|---|---|
| 「画质解锁失败」（`InvalidCastException`） | **已消除** | `fe321d8` 修复；当前 `GetCurrentFormat()` 空值走 `:373-376` 的显式异常，且 `:88-149` 保证有可用档时才返回 |
| 「音轨验活失败导致视频轨被放弃」 | **已修复** | `VideoMediaSourceResolver.cs:489-507`：音频验活失败 → `unlockedAudio=null` + `audioFallbackToNormal=true`，`unlockUsable` 保持 `true`；`:511-517` 用常规 `aSeg` 补音频，视频仍是解锁的高 qn |
| 解锁地址被劫持（302 到第三方域） | **已加固（UGC 侧）** | `PlayUrlOptimizer.cs:244-261` 只看可信域跳转；`:189-214` 换节点重试 |
| 同上，**PGC 侧** | **未加固（不对称）** | `PgcMediaSourceResolver.cs:301-302` 只做 `CdnAccelerator.Rewrite`，**没有** `IsPlayableAsync` / `TryRebindAsync`。UGC 在 `6591a66` 修掉的那类劫持，番剧分支目前没有同等保护 |

### A4 回归基线表

可复用的既有证据：台账 §2.E、t8/t10（R1–R4 预取链）、t17（R1–R10 终验）、`docs/回归测试-2026-11-04.md`。

| 维度 | 当前代码可断言的事实 | 需 verifier 真机补的列 |
|---|---|---|
| 合法画质候选 | 来自 `_playbackInfo.Formats`，按 `SourceItemViewModel.IsEnabled`（`ViewModels/Items/SourceItemViewModel*.cs:22`：`!NeedVip \|\| (NeedVip && userIsVip)`）过滤；解锁开启时按 `Preference` 挑一档（`VideoMediaSourceResolver.cs:100-114`） | 同一账号下实际列出哪几档（4K/1080P60/HDR） |
| 实际选择的媒体流 | `ActualQuality`（`:86`）= 解锁 qn 优先，否则 `GetCurrentFormat().Quality` | 顶栏 `/`，实际 mpv 收到的 qn |
| 真实播放结果 | 起播链路见 A1；失败会 `throw InvalidCastException("无法获取到有效的播放地址")`（`:375`）或回落网页播放器 | 起播时延、是否白屏、是否回落 Shaka |
| 起播耗时构成 | 解锁阶梯 ≤8s（`:409`）+ `RankHostsAsync` ≤10s（`CdnAccelerator.cs:502`） | 实测首播时延（分「解锁开/关」两组） |
| A/V 独立 | 视频轨与音频轨可来自不同来源（`:511-517` 注释与实现） | 混用时画面/声音是否真同步 |

---

## B. CDN 探测越权核查（§5.4）——8 条逐条

| # | 命题 | 判定 | 证据 |
|---|---|---|---|
| ① | 某 CDN 探测失败就删整个画质候选 | **成立（UGC）** | `VideoMediaSourceResolver.cs:460-478`：对**单个**解锁地址 `IsPlayableAsync` 失败 → `TryRebindAsync` 换一圈 host 也失败 → `unlockUsable=false` → `:509` 整块跳过 → 回落到 `selectedFormat`（常规最高档）。用户侧：本来能拿到 4K 的一次解锁，因为那个 host 当时不通（或 host 级否定缓存，见 ⑤）整份作废 |
| ② | 一次 HEAD 失败就判媒体流不可播 | **部分成立（判 host 不判流）** | `PlayUrlOptimizer.cs:263-269` 单次失败即写 `HostProbeCache[host]=false`；但 `PickPlayableUrlAsync:122-125` 探测**全败仍返回兜底地址**（不拒播）；代理层 `MediaBufferProxyBridge.cs:373-390` 探测失败也只是回退直连。所以不会"判流不可播"，会"判 host 不可用" |
| ③ | 短时测速不足就限制起播画质 | **不成立** | 验活是 `Range: bytes=0-9` 的 4s GET（`PlayUrlOptimizer.cs:236-239`），只判可达、不测速率；`CdnAccelerator.RankHostsAsync` 的 Mbps 结果**只用来排 host**，不进任何画质决策（`VideoMediaSourceResolver.cs:442-445` 附近无 qn 分支） |
| ④ | 音频验活失败就放弃正常视频高画质轨 | **不成立（已修）** | `VideoMediaSourceResolver.cs:489-517`：音频失败只让音频回常规，`unlockUsable` 不变 |
| ⑤ | 备用地址暂不可用就改已有画质解锁结果 | **成立（间接，且更狠）** | `PlayUrlOptimizer.cs:32` `HostProbeCache` 是 `ConcurrentDictionary`，**全仓只有写入没有淘汰**（`:257`、`:266`），`IsPlayableAsync` 默认吃缓存（`:177-178` → `:226`）。一次 4s 超时 = 该 host 被拉黑到**进程结束**，之后每次解锁都被秒判不可用 → 触发 ① |
| ⑥ | 缓存已有可播数据却因额外探测失败拒起播 | **不成立** | `PickPlayableUrlAsync:122-125` 兜底；`MediaBufferProxyBridge.cs:373-390` 失败即回退直连。唯一副作用：回退直连会丢掉已建立的代理缓存条目（不致命） |
| ⑦ | CDN 健康检查未结束就长期阻塞正常播放 | **成立（有界，可达 ~18s）** | `VideoMediaSourceResolver.cs:442-445` 在返回地址**之前** `await RankHostsAsync`；首次进会话会实测 `CdnPoolService.GetCandidates(max:24)` 个 host，每个 `ProbeHostAsync` 10s 超时（`CdnAccelerator.cs:502`，并行），叠加解锁 8s 预算（`:409`）。6h 内第二次播放走缓存（`CdnAccelerator.cs:297`） |
| ⑧ | 把网络异常错误转换成画质权限不足 | **不成立** | `ViewModels/Items/SourceItemViewModel*.cs:22` 的 `IsEnabled` 只由 `NeedVip` + `userIsVip` 决定；全仓没有把探测/测速结果写进 `IsEnabled` 或 format 可见性的路径 |

**小结**：真正越权的三条是 **①⑤⑦**。其中 ⑤ 是 ① 的放大器（一次网络抖动 → 永久拉黑 host → 后续解锁全废）。

---

## C. 自动画质调用路径核查（§4）

复核命令：`grep -rniE "autoquality|adaptivequality|自动画质|abr|自动降|自动升|带宽画质"` 覆盖 `*.cs` / `*.xaml`（排除 `obj/`）→ **零命中**，与队长结论一致。

相邻但**不是**自动画质的三处（避免误删）：

| 位置 | 它做什么 | 为什么不是自动画质 |
|---|---|---|
| `Services/CdnAccelerator.cs:282` `RankHostsAsync` | 按 Mbps 给 **CDN host** 排序 | 只决定走哪台节点，不动 qn / 不动 `Sources` / 不动 `IsEnabled` |
| `Services/Media/MediaPrefetchService.cs`（`bandwidth` / `resolvedBytesPerSecond`） | 给**预取预算**换算字节窗口 | 只影响预取拉多少，不影响播放画质 |
| `Services/QualityUnlockService.cs:93` `PickPreferredQuality` | 按**用户设置**（自动最高 / 1080P60 / 1080P 高码率）挑一档 | 输入是用户偏好，不是测速/缓冲/GPU |

**结论**：当前**不存在**任何按带宽/缓冲/分辨率/窗口/GPU 负载自动升降清晰度或音质的实现，也没有相应的设置项或开关。**没有需要安全移除的残留**。给 t75 的约束是"不要新增"。

---

## D. 四层边界落点（§5.2）

| 层 | 代码落点 | 职责边界 |
|---|---|---|
| ① 账号权限 / 媒体能力解析 | `VideoMediaSourceResolver.cs:271` `GetVideoPlayDetailAsync`；`_playbackInfo.Formats`（`:225`）；`SourceItemViewModel*.cs:22` `IsEnabled = !NeedVip \|\| (NeedVip && userIsVip)` | 只回答"这个账号能不能看这一档"，输入只有账号与接口返回 |
| ② 画质解锁 + 用户画质选择 | `QualityUnlockService.cs:80/93/293/381`；`VideoMediaSourceResolver.cs:88-149` `GetCurrentFormat`、`:394-536` 解锁分支；`PlayerViewModel.cs:1290` `SelectSourceAsync`；设置页 `PlayerBehaviorSettingControl.xaml:75-86` | 决定"要哪一档 qn"，输入是用户偏好 + 解锁服务返回 |
| ③ CDN 节点选择 + 传输恢复 | `CdnAccelerator.cs:186/261/282`；`PlayUrlOptimizer.cs:38/177/189`；`MediaCdnSignature.cs:35`；`MediaBufferProxy.cs` + `MediaBufferProxyBridge.cs` | 只应决定"同一档走哪台节点 / 哪个地址"，**不应**改 qn |
| ④ MPV 解码 / RIFE / VSR / 呈现 | `MpvPlayer`（Richasy.MpvKernel）；`Services/FrameInterpolationService.cs`（RIFE）；`PlayerViewModel.Commands.cs`（超分/VSR 开关路径） | 只处理已选定的流 |

**③ 是否越权改了 ①②？**
- **会改 ②**（三处）：探测失败丢弃解锁结果（B①）、host 永久否定缓存（B⑤）、起播前同步测速阻塞（B⑦）。
- **不改 ①**：没有任何路径把网络可达性写进 `IsEnabled` / `NeedVip` / format 可见性（B⑧ 不成立）。
- **不改 用户显式选择**：`SelectSourceAsync`（`PlayerViewModel.cs:1290`）只按用户点击改 `SelectedSource`；探测失败不会回写它——但 ① 会让**下一次重载**在 `LoadSourcesAsync` 里选中不同档（因为 `GetCurrentFormat()` 依赖 `LastSelectedVideoQuality`/偏好，而解锁失败时 `:519` 不会写入解锁 qn）。

---

## E. 给 t75 的实施约束建议

1. **分层硬约束**：③ 层（CDN/恢复）只允许改"地址"；禁止写 `SourceItemViewModel.IsEnabled`、禁止改 `_playbackInfo.Formats`、禁止改 `PreferredQuality`。
2. **失败不得作废画质**：沿用 `:489-517` 已有的「视频保持 + 音频单独回退」模式，把「视频地址不可用」也改成「换地址/换 host 重试」，而不是 `unlockUsable=false` 直接丢整份结果（当前 `:471-477` 是丢掉）。
3. **否定缓存必须带 TTL**（建议 5 分钟），且**只在确认劫持**（不可信域 302）时写；超时/异常（`:271-274` 的 catch）不写缓存——否则一次抖动永久拉黑（B⑤）。
4. **起播路径禁止同步等待测速**：`RankHostsAsync`（`:442-445`）应改为「本次用缓存排名，后台刷新」，否则首播最坏 +10s（B⑦）。
5. **不得因为 ③ 层失败改写已有解锁结果**：`LastUnlockSummary` / `_unlockedQuality`（`:389-393`、`:520-528`）只在真正拿到可用地址时更新。
6. **PGC 补齐对称性**：`PgcMediaSourceResolver.cs:301-302` 需要与 UGC 同样的一次 `IsPlayableAsync` + `TryRebindAsync`（当前番剧分支完全没有验活）。
7. **验收口径**（配合 verifier）：
   - 起播时延：解锁开/关各测一次，目标 ≤ 当前基线 + 1s；
   - 解锁 qn 保持：制造"某 host 探测失败"，断言最终 qn 不变（对照 B①）；
   - A/V 独立：制造"音频地址不可用"，断言视频仍是解锁 qn 且能出画；
   - 反向：制造"视频地址不可用但可换节点"，断言不回落常规档。
