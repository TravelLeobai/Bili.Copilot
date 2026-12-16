> **冻结归档（2026-12-15，t195）**：NativeAOT 不转正、保持 opt-in；本文件是 AOT 实验/取证文档，已归档不再更新。现行发布默认走 R2R（`tools/build-release.ps1` 的 `-ReadyToRun` 默认 true，回退 `-NoReadyToRun`）。归档说明见 `docs/archive/aot/README.md`。

# t186 · AOT 真修复测：bea81e0（#132352 RunClassConstructor 预热）r66 N=10

日期：2026-12-15 17:35–18:31。被测提交 `bea81e0`（t185：`Program.Main` 在 `InitializeComWrappers()` 后、`Application.Start`
前 `WarmUpRuntimeStatics()` → `RuntimeHelpers.RunClassConstructor` 跑 runtime 的 `FindReferenceTargetsCallback` cctor
（dotnet/runtime#132352 官方 workaround）；`StartupStaticWarmup` 从 `[ModuleInitializer]` 改为 App 启动显式调（#107699 规避）；
两条 `AOT-TRACE` 日志保留）。

## 结论

**AOT 死/挂 0/10（vs 基线 3/9 ≈33%、e2f074e 3/10）——#132352 真修有效。**
另 unlock-timeout 1/10（R7，单列）、正常播放 9/10。样本小（10 轮），但方向与社区定位一致；
Fisher 双侧 p：t181(3/9) vs 本测(0/10) = 0.087，合并修前 6/19 vs 0/10 = 0.068。

| 轮 | 结果 | AOT-TRACE(1=resumed/2=beforeRank) | 备注 |
|---|---|---|---|
| R1 | 正常 | 1/1 | rebuild at +31s；native-perf fps≈239 draw p50 0.16–0.17 |
| R2 | 正常 | 1/1 | +25s |
| R3 | 正常（unlock 拒 2 次 → 回退路径） | 0/0 | +39s |
| R4 | 正常（unlock 拒 1 次 → 回退） | 0/0 | +39s |
| R5 | 正常 | 1/1 | +33s |
| R6 | 正常（unlock 拒 2 次 → 回退） | 0/0 | +40s |
| R7 | **unlock-timeout** | 0/0 | `[WRN] 画质解锁被拒绝：code=2 message=timeout`（18:14:46）；`readerReady=0 rebuild=0`，进程随后退出（ALIVE=False），无 crash 文件、无 CrashDump |
| R8 | 正常（unlock 拒 2 次 → 回退） | 0/0 | +42s |
| R9 | 正常 | 1/1 | +32s |
| R10 | 正常 | 1/1 | +28s |

**三个数**：正常播放 **9/10**｜AOT 死/挂 **0/10**｜unlock-timeout **1/10**。
**trace 0/0 的正常轮（R3/R4/R6/R8）原因**：unlock 被拒后走回退路径，没进 `unlocked.Success` 分支，所以 trace 不打——
与 t184 的 R7 同一个解释，不是故障。
**#107699 新死法（启动即挂、还没进播放）**：本轮 **0 次**；10 轮全部至少走到画质解锁请求阶段，9/10 到 native-perf。

## 关于 R7 / 磁盘（回答监工的两个确认）

- R7 的 `REBUILT=False` **不是 E 盘满导致**：① 失败点明确是 B 站解锁 API 返回 `code=2 message=timeout`（18:14:46，`unlockOK=0`），
  之后日志停、进程退出，从未进「播放器就绪」；② E 盘全程稳定 3.8 GB 空余（没继续变少）；③ 应用日志在
  `C:\...\Packages\Richasy.BiliCopilot.AOT_...\LocalState\Logger`（C 盘），r66 的截图/console 写到 E 的 `tools\smoke-results\t186\`
  也都成功落盘（`run7/aot-play*.png` 在）。④ 无 CrashDump、无 crash-*.txt（和 t184 R3/R8 的 unlock-timeout 一样：安静退出）。
  所以按口径记 **unlock-timeout**，不进 AOT 死/挂率；不需要重跑。
- **build/publish 中间目录全在 D**：worktree `D:\build-temp-dsh\wt-t184` 的 `obj/bin`、PublishDir `D:\build-temp-dsh\t186-publish`、
  打包 `D:\build-temp-dsh\t186-msix`（含 layout）。只有 `TEMP/TMP=E:\temp`（makeappx 的临时文件，3.8 GB 够）。

## 构建与包（同 t180/t184 流程）

- worktree `D:\build-temp-dsh\wt-t184` 从 e2f074e `git switch --detach bea81e0`（csproj 的 `<PublishAot>true</PublishAot>` 保留在工作树）；
  清掉旧 `t184-publish` + UI 的 `obj/bin`。
- `dotnet publish Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Release -p:Platform=x64 -r win-x64 -p:SolutionDir=<wt>\src\ -p:PublishDir=D:\build-temp-dsh\t186-publish\ -p:DebugType=none -p:TreatWarningsAsErrors=false`
  → **EXIT=0，483 s**。
- `tools\make-msix-aot.ps1 -AotPublishDir D:\build-temp-dsh\t186-publish -NormalPayloadDir dist\2f67bf3a5e0e\payload -NewVersion 2.9.0.0 -OutDir D:\build-temp-dsh\t186-msix`
  → `Richasy.BiliCopilot.AOT_2.9.0.0_x64.msix` **655 项 / 319.5 MB / SHA256 `38E3F864AAB9230A…`**；9 项断言全 OK（含 `bilicopilot_native.dll`），pdb 0。
- loose 注册：`Add-AppxPackage -Register D:\build-temp-dsh\t186-msix\layout\AppxManifest.xml -ForceUpdateFromAnyVersion`
  → `Richasy.BiliCopilot.AOT` **2.9.0.0** @ `D:\build-temp-dsh\t186-msix\layout`，Status=Ok，LocalState 826 文件保留；Dev 2.4.2.1 未动。

## 测试

`tools\t68-accept\r66-aot-play.ps1` ×10（`-Bv BV146C9zoEJ8 -Synth 300 -AfterMs 30000`），循环 `E:\temp\t184-r66-loop.ps1 -OutRoot …\tools\smoke-results\t186`。
证据：`tools\smoke-results\t186\run1..10\`（`aot-play.log` + png）与 `rounds.txt`。

环境备注：本轮每轮 wrapper elapsed ≈ 290–312 s（t184 是 ~110–130 s）—— 因为 `r66` 每 800ms 全文 `Get-Content` 一次当天的
`log-2026-12-15.txt`（已长到 2.9 MB），越读越慢；不是挂死（REBUILT 仍 +25–44 s 正常、每轮都自然结束）。不影响判定口径。

## 复现命令

```powershell
# 1) worktree 更新到目标 sha（复用 D:\build-temp-dsh\wt-t184；csproj 里保留 <PublishAot>true</PublishAot>）
$wt='D:\build-temp-dsh\wt-t184'; git -C $wt switch --detach <sha>
# 清旧 publish/obj/bin（PowerShell Remove-Item 显式路径）
# 2) AOT publish
Push-Location "$wt\src"
dotnet publish Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Release -p:Platform=x64 -r win-x64 "-p:SolutionDir=$wt\src\" -p:PublishDir=D:\build-temp-dsh\tN-publish\ -p:DebugType=none -p:TreatWarningsAsErrors=false
# 3) 打包 + loose 注册
pwsh -NoProfile -File tools\make-msix-aot.ps1 -AotPublishDir D:\build-temp-dsh\tN-publish -NormalPayloadDir dist\2f67bf3a5e0e\payload -NewVersion 2.9.0.0 -OutDir D:\build-temp-dsh\tN-msix
Add-AppxPackage -Register D:\build-temp-dsh\tN-msix\layout\AppxManifest.xml -ForceUpdateFromAnyVersion
# 4) r66 ×10
pwsh -NoProfile -File E:\temp\t184-r66-loop.ps1 -N 10 -Synth 300 -AfterMs 30000 -OutRoot <repo>\tools\smoke-results\t186
# 5) 分类：grep 每轮 aot-play.log 的 画质解锁成功/被拒绝、播放器就绪、DANMAKU | rebuild、native-perf、AOT-TRACE 两条
```
注意：r66 遇到挂死进程会卡在 `PrintWindow`；跑批量时看 `rounds.txt` 落盘节奏，超过预期没落盘就 kill 挂死的 `BiliCopilot.UI`。

## 对照表（三轮同口径）

| | 基线 t181（2.7.0.0，e2f074e 前） | t184（2.8.0.0 = e2f074e） | **t186（2.9.0.0 = bea81e0）** |
|---|---|---|---|
| AOT 死/挂 | 3/9（33%） | 3/10（30%） | **0/10（0%）** |
| unlock-timeout | （未单列） | 3/10 | 1/10（R7） |
| 正常播放 | 6/9 | 4/10 | **9/10** |
| 修复内容 | — | 自家类 cctor 预热（无效） | runtime `FindReferenceTargetsCallback` cctor `RunClassConstructor` + 移出 ModuleInitializer |

结论：**#132352 的官方 workaround 有效，AOT 启动死/挂归零（0/10）**；AOT 是否可以升默认由 captain 决定
（本轮只做验证，不宣称真 240FPS；AOT 仍 opt-in，未改仓库 csproj）。
