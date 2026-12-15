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

## ④ 复测（已通知 verify-d）

请按 t178 同一套：`OPEN_BV` + `BILICOPILOT_DANMAKU_SYNTH=300`，走 loose 包
`Richasy.BiliCopilot.AOT 2.7.0.0`（AUMID `Richasy.BiliCopilot.AOT_g7ew4fxhv1f46!App`）。判据：
日志出现 `rebuild events=300` + `native-atlas-size` + `native-perf`，5 轮无崩溃、mpv 起播正常。
（复测结果回填本节。）
