> **冻结归档（2026-12-15，t195）**：NativeAOT 不转正、保持 opt-in；本文件是 AOT 实验/取证文档，已归档不再更新。现行发布默认走 R2R（`tools/build-release.ps1` 的 `-ReadyToRun` 默认 true，回退 `-NoReadyToRun`）。归档说明见 `docs/archive/aot/README.md`。

# t180 · AOT 包缺 `bilicopilot_native.dll`（Rust 弹幕引擎 unavailable）修复

日期：2026-12-15。基线 `e802f5b`。素材：`D:\build-temp-dsh\wt-t176a` 的 AOT publish + `dist\2f67bf3a5e0e\payload`。

## ① 原因（已定位）

`bilicopilot_native.dll` **不是 csproj 工程项**：`BiliCopilot.UI.csproj` 里搜不到它（只有 `Assets/ffmpeg`、`Assets/libmpv` 等是工程里的 Content/None 项，
所以 AOT publish 带上了 ffmpeg/libmpv）。它是靠两条旁路进包的：

- `tools/build-release.ps1:297` `Copy-IntoPayload $nativeDll 'bilicopilot_native.dll'`（普通发布由 build-release 单独塞）；
- `tools/sync-worktree-assets.ps1:58` 只把它拷进 `bin\`，不是 publish 项。

AOT 走的是 raw `dotnet publish`（t174/t176 手工跑，不经 build-release）→ MSBuild 不知道这个文件 → **605 文件的 AOT publish 里没有它**
（实测：`…\win-x64\publish\bilicopilot_native.dll` 不存在；普通 payload 有，254,976 B）。
结果 `NativeDanmakuEngine.Probe()` DllNotFound → `Available=false` → 不建 NativeDanmakuCanvas → 回退旧 DanmakuFrostMaster（t178 观察）。

## ② 修法（`tools/make-msix-aot.ps1`，同 ffmpeg/libmpv 待遇）

新增 `-NativeDll <path>`（可选）；不给时按候选顺序找：
`AOT publish 目录 → 普通 payload 目录 → 主检出 src\Native\BiliCopilot.Native\target\release\bilicopilot_native.dll`；
找到后拷进 layout 根（`bilicopilot_native.dll`），**加入必带条目断言**（和 `ffmpeg`/`libmpv-2.dll` 同一张 required 表），
进 `msix-report.json` 的 `nativeDll`（bytes/sha256/source/wasInAotPublish）。都找不到直接报错（不再静默出一个跑回退的包）。

## ③ 重出结果

| 项 | 值 |
|---|---|
| MSIX | `D:\build-temp-dsh\t180-msix\Richasy.BiliCopilot.AOT_2.7.0.0_x64.msix` |
| 条目 / 大小 / SHA256 | **655 项 / 319.5 MB（334,984,493 B）/ `4C07969F…BBEE6`** |
| nativeDll | `bilicopilot_native.dll`，**254,976 B**，sha256 `5F4D00DA8B4ED103…816E`，来源 `dist\2f67bf3a5e0e\payload`，wasInAotPublish=False |
| 必带断言 | 9 项全 OK（含 `bilicopilot_native.dll`），pdb 残留 0 |
| loose 包 | `Richasy.BiliCopilot.AOT` **2.7.0.0** @ `D:\build-temp-dsh\t180-msix\layout`，Status=Ok；`bilicopilot_native.dll` 在 layout 里；LocalState 816 文件保留 |
| MSIX 安装 | 仍被证书根信任 0x800B0109 挡（cap 指示不装证书），**复测走 loose 包** |

注：AOT worktree `wt-t176a` 没有 cargo 产物（`src\Native\…\target` 不存在），所以 dll 取自普通 payload（同 SHA 2f67bf3 系、同 ABI v1）。
若以后 AOT 要独立发货，建议 `build-release.ps1` 也走 AOT 路径（那步本来就会 `Copy-IntoPayload $nativeDll`）。

## ④ 复测结果（verify-d，t181，PASS）

走 loose 包 `Richasy.BiliCopilot.AOT 2.7.0.0` @ `D:\build-temp-dsh\t180-msix\layout`；证据 `tools\smoke-results\t181\`
（`RESULTS-t181.md`、`aot-synth1000.log`、`aot-plain*.log`）。**补的 `bilicopilot_native.dll` 生效了**：

1. **Rust 引擎真加载**：`DANMAKU | rebuild … events=1000`（synth=1000）/ `events=300`（synth=300）—— 不再 events=0；
   `native-atlas-size dpi=216.0 pageDip=2048x2048 pagePx=4608x4608 sprite=315x41 textLen=12 pages=1 sprites=0`；
   `native-perf`、`frame-rate hz=240 panel-hz=240` 都在。
2. **synth=1000 不退化**：submit 1000/1000；draw p50 **0.41–0.47** / p95 **0.55–0.71** / p99 0.79–0.94
   （对照 6004947 基线 p50 0.44–0.54 / p95 0.82–1.10 / p99 1.44–2.88）；over 0–1/窗（≤0.09%）；
   fps 回调率 225.9–239.5；update 样本 1200/5s；overflow 0；draw/update-error 0。
3. **synth=300**：5 轮 4 轮通过（events=300，p50 0.17–0.24 / p95 0.24–0.44，fps 234–239）。
4. **普通播放 ≥45 s**：第 3 次通过（约 50 s 存活，native-perf 10 条 frames 1159–1199，fps 231.8–239.7，无 error/崩溃；
   该视频弹幕 0 条所以 events=0）。

**要留意（不是补 dll 引入）**：AOT 2.7.0.0 **启动期偶发死/挂 3/9 轮**，全在 create-player 阶段
（`画质解锁成功 qn=116` 后、`CDN 优选`/`播放器就绪` 前）——15:50:35 进程消失、16:04:53 进程消失、16:07:03 起挂死
（进程活着、`Responding=False`，8 分钟没恢复，手动 kill）。无 WER 1000/1001、无 CrashDumps、无 crash-*.txt、
无 AppModel 容器销毁事件；**t178 的 1.0.0.0 也出现过同样的**（15:35:21）。复现率约 1/3，全在开播前 → 记为**已知偶发、根因待查**。
另：mpv `playback_stall event=seek … exhausted` 每轮都有（playback_pts 0.066→0.266 不动），Dev 包同期也一样——不是 AOT 特有。

**包状态**：`Richasy.BiliCopilot.AOT 2.7.0.0` loose @ `D:\build-temp-dsh\t180-msix\layout` 仍注册（Status=Ok，
layout 内 `bilicopilot_native.dll` 254,976 B / `5F4D00DA8B4ED103…` 已核实）；Dev 2.4.2.1 未动；无残留 BiliCopilot.UI 进程。
