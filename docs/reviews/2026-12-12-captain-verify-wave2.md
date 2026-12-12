# 队长独立核验 · 2026-12-12 第二波（t60 / t87 / t63 / t52+t54）

> 方法：队长亲自 git show / grep / read 源码比对，不只看子 Agent 自述。构建证据由实施者在隔离 worktree 取得（共享树被 impl-b t82 WIP 挡死，见下）。

## t60 播放器生命周期（impl-a，`6d80dd9`）
- `git show 6d80dd9` 在 master，提交说明与三项改动一致：⑴建 client 前摘旧 SMTC/MediaPlayer（d2413e7 等价）⑵设备丢失不拆 surface 只重指 `SetVideoOutputAsync(GpuNext)` + `Client.IsDisposed` 时 `_clientRebuildDepth` 重建一次（81d7e8a 等价，落在 a9b4455/ede36da generation 路线，ClientGuard 未动）⑶毒化降会话级 `_mpvInitPoisonedMediaId`。
- 构建：impl-a 隔离树 `wt-t60`（detached HEAD + git apply 只带自己 diff）`-m:1 -nodeReuse:false` exit=0 / 0 error，仅 12 条既有 PRI249。日志 `E:\build-temp-dsh\wt-t60-build.log`。
- 判定：**Implemented**（代码完+隔离构建绿）。真机未验，归 t81/t53。
- 风险（交 verifier）：复用 surface 只重指 vo 能否出画无真机证据（失败=黑屏非崩溃）；client 重建瞬间两 core，MpvSurfaceService 按类名取第一个 mpv 子窗口归属未定义；毒化降级换视频最坏再等 20s。⑷错误分级/故障3/4 单开 t89。

## t87 画质解锁基线 + CDN 越权核查（audit-c）
队长源码级复核两条承重结论：
- **⑤ HostProbeCache 永久拉黑**：`Toolkits/PlayUrlOptimizer.cs:32` `static readonly ConcurrentDictionary<string,bool>`；grep 全文件仅 4 命中——`:226` 读（`useCache && TryGetValue … && !cached`）、`:257`/`:266` 写 `=false`；**无 TryRemove/TryUpdate/TTL/Expire 任何淘汰**。证实「一次 4s 超时 = 该 host 拉黑到进程结束」。
- **① 探测失败作废解锁**：`Resolvers/VideoMediaSourceResolver.cs:460-478` 单地址 `IsPlayableAsync` 失败 → `TryRebindAsync` 换节点也失败 → `:476 unlockUsable=false` → `:509 if(unlockUsable)` 整块跳过 → 回落常规档。`:489-517` 音频独立（`audioFallbackToNormal`，`unlockUsable` 不变）证实 ④「音轨连坐视频」已修（1ae3e46）。
- 报告 file:line 与代码一致。工件 `docs/reviews/t87-quality-unlock-baseline.md`。
- 判定：**Completed/Verified**。四条硬约束 + ①⑤⑦ + PGC 不对称（PgcMediaSourceResolver.cs:301-302 无验活）已交 t88。自动画质 grep 零命中，无残留可删。

## t63 RIFE 否定实验移植（impl-c，`874b6e9`）
- 队长抽查 patch blob 哈希：`git rev-parse 725b629:tools/patches/vf_rife-cmdring.patch` = `git hash-object tools/patches/vf_rife-cmdring.patch` = `8ff9213cbcc0e690001a1cc122a1887f562d6dea`，两侧逐字一致。
- 4 文件纯文档/补丁，未改源码、未合并分支、未删 ref。回退说明含 `git apply -R` / dll 备份 `libmpv-2.dll.bak-prering` / 证伪 128.9ms vs 48.1ms。
- 判定：**Completed/Verified**。perf/rife-fp16、perf/rife-zerocopy 内容已落 master，两 ref 可删（待队长处置，本轮不删）。

## t52 历史分区栏 + t54 审查
- t52（impl-c 核对不重做）：`40c19e3` 受控 `Optional<int>.Of(IndexOf(SelectedSection))` + 越界检查 + `ReferenceEquals` 幂等 + 固定 key `history-tabs`，与 SearchShell 同构；HistoryHeader.xaml.cs 152→25 行。隔离树 0 error。
- t54（search-review）：11 项验收全 PASS；两条 medium → t90：S1 `FavoriteButton.xaml.cs:129-135` 程序化 x:Bind 首次赋值也播勾选动画；S2 `PageShells.cs:133-134` 分区栏叠头部整行上层无安全区（640 DIP 压清除历史+抢命中）。两 low：index 回退注释、Moment fallback 每例 new。
- 判定：t52 **Implemented**；t54 **needs_revision**（t90 repair / t91 review）。t50 F1 仍归 t84，不重复计分。

## 共享树构建阻塞（环境，非本批代码缺陷）
- 未跟踪 `Services/AppLogLevelController.cs:12` cref `LoggerConfiguration` 解析不到：文件只 `using Serilog.Core; using Serilog.Events;`，而 `LoggerConfiguration` 在 `Serilog` 命名空间 → CS1574 → XamlCompiler 连锁 WMC0001/WMC9999。属 impl-b t82（动态日志级别）WIP。
- 已责成 impl-b 补 `using Serilog;`（或 cref 全限定）并定向提交 t82 清 WIP。impl-a/impl-c 均用隔离 worktree 取证，未误判为 XAML/并发问题。
- t53 真机验收重开条件：master 出现 t84（+t90）修复提交 且 git status 干净。