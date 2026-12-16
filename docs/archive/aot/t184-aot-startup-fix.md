> **冻结归档（2026-12-15，t195）**：NativeAOT 不转正、保持 opt-in；本文件是 AOT 实验/取证文档，已归档不再更新。现行发布默认走 R2R（`tools/build-release.ps1` 的 `-ReadyToRun` 默认 true，回退 `-NoReadyToRun`）。归档说明见 `docs/archive/aot/README.md`。

# t184 · AOT 候选修复（e2f074e）实测：r66 N=10 轮死/挂率

日期：2026-12-15 16:40–17:30。被测提交 `e2f074e`（t183：`[ModuleInitializer] StartupStaticWarmup` 预热
`CdnAccelerator`/`QualityUnlockService` cctor + `VideoMediaSourceResolver` 两条 `AOT-TRACE` 日志）。
对照基线：t181（`2.7.0.0`，e2f074e 之前）**3/9 ≈ 33%** 启动期死/挂。

## 结论（先说）

**e2f074e 没降低 AOT 死/挂率：3/10（30%）vs 基线 3/9（33%）**——预热自家类无效，与社区定位一致
（真凶是 runtime cctor `FindReferenceTargetsCallback` 在 GC restricted callout 里分配，dotnet/runtime#132352；
真修是 t185 `bea81e0` 的 `RuntimeHelpers.RunClassConstructor`，待 t186 用同口径复测）。
三个失败轮 **AOT-TRACE 两条都 0/0** → 都死在 `await QualityUnlockService` 续体恢复之前。

## 构建与包

- worktree `D:\build-temp-dsh\wt-t184` @ `e2f074e`；`<PublishAot>true</PublishAot>` 只写进 worktree 的 `BiliCopilot.UI.csproj`
  （**不在命令行传**，否则 `NETSDK1207` 传染 ResourceGenerator）；`sync-worktree-assets.ps1 -WorktreePath` 同步
  libmpv/ffmpeg/vapoursynth + `bilicopilot_native.dll`（worktree bin）。
- publish：`dotnet publish Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Release -p:Platform=x64 -r win-x64 -p:SolutionDir=<wt>\src\ -p:PublishDir=D:\build-temp-dsh\t184-publish\ -p:DebugType=none -p:TreatWarningsAsErrors=false`
  → **EXIT=0，430 s**（不加 `-p:TreatWarningsAsErrors=false` 时 ILC 的 IL2026/IL3050/IL2072/IL2067/IL2075 分析告警是 error → MSB3073 失败；
  这与 t176a 的成功日志里那些是 warning 一致）。
- 打包：`tools\make-msix-aot.ps1 -AotPublishDir D:\build-temp-dsh\t184-publish -NormalPayloadDir dist\2f67bf3a5e0e\payload -NewVersion 2.8.0.0 -OutDir D:\build-temp-dsh\t184-msix`
  → `Richasy.BiliCopilot.AOT_2.8.0.0_x64.msix` **655 项 / 319.5 MB / SHA256 `72CEFB79BF45…`**；9 项断言全 OK（含 `bilicopilot_native.dll` 254,976 B），pdb 0。
- loose 注册：`Add-AppxPackage -Register D:\build-temp-dsh\t184-msix\layout\AppxManifest.xml -ForceUpdateFromAnyVersion`
  → `Richasy.BiliCopilot.AOT` **2.8.0.0** @ `D:\build-temp-dsh\t184-msix\layout`，Status=Ok，LocalState 822 文件保留；Dev 2.4.2.1 未动。

## 测试

`tools\t68-accept\r66-aot-play.ps1` ×10 轮（`-Bv BV146C9zoEJ8 -Synth 300 -AfterMs 30000`），循环脚本 `E:\temp\t184-r66-loop.ps1`；
证据 `tools\smoke-results\t184\run1..10\`（`aot-play.log`、截图）与 `rounds.txt`。

| 轮 | 结果 | AOT-TRACE(1=resumed/2=beforeRank) | 日志尾 |
|---|---|---|---|
| R1 | 正常（rebuild+native-perf） | 1/1 | native-perf fps=237.1 draw p50=0.18 |
| R2 | 正常（unlock 先拒 1 次后成功） | 1/1 | native-perf fps=239.0 draw p50=0.16 |
| R3 | **unlock-timeout** | 0/0 | `[WRN] 画质解锁被拒绝：code=2 message=timeout`（进程随后退出） |
| R4 | 正常 | 1/1 | native-perf fps=239.0 draw p50=0.16 |
| R5 | **AOT 死** | 0/0 | `[INF] 画质解锁成功：qn=116` 后进程消失（ALIVE=False） |
| R6 | **AOT 挂死** | 0/0 | `[INF] 章节：平台章节 0 条（117784948313792/44442651854）` 后无日志；Responding=False 持续 10 分钟，手动 kill（elapsed 674 s） |
| R7 | 正常（unlock 拒 2 次 timeout 后走回退路径） | 0/0 | native-perf fps=238.8 draw p50=0.17 |
| R8 | **unlock-timeout** | 0/0 | `[WRN] 画质解锁被拒绝：code=2 message=timeout`（进程随后退出） |
| R9 | **unlock-timeout**（存活但未进播放） | 0/0 | unlock 拒 2 次 timeout；mpv init 2 次但无 播放器就绪/rebuild；ALIVE after wait=True |
| R10 | **AOT 死** | 0/0 | `[INF] 画质解锁成功：qn=116` 后进程消失（ALIVE=False） |

**三个数（captain 口径）**：
- **AOT 死/挂 3/10**（R5、R6、R10）——R5/R10 死在「画质解锁成功 qn=116」之后、续体恢复之前（trace 0/0）；
  R6 挂死在 create-player/mpv 初始化之后（日志止于「章节：平台章节 0 条」，进程活、Responding=False）。三种都 trace 0/0。
- **unlock-timeout 3/10**（R3、R8、R9）——B 站解锁 API `code=2 message=timeout`；R3/R8 进程随后也退出，R9 存活但没进播放。
  单独计，不算进 AOT 死/挂率。
- **正常播放 4/10**（R1、R2、R4、R7）。

**关于 R6 是不是「启动即挂、还没进播放」的 ModuleInitializer 新死法**：不是那种——它已经过了 mpv client 创建、首帧渲染
（`PERFWM3:first-frame`）、缓冲参数下发，停在章节之后；未见启动最早期就挂的样例。
**关于 R7 的 trace 0/0**：这轮 unlock 被拒两次后走的是非解锁回退路径，`unlocked.Success` 分支根本没进，所以 trace 不打——正常。

## 对照

| | 基线（t181，2.7.0.0，e2f074e 前） | 本测（t184，2.8.0.0 = e2f074e） |
|---|---|---|
| AOT 死/挂 | 3/9 ≈ 33% | **3/10 = 30%** |
| 表现 | 全在启动 create-player 阶段；3 死、1 挂 | 2 死 + 1 挂；全 trace 0/0 |

→ 无改善（样本小，10 轮 vs 9 轮，但方向与预期一致：自家类预热治不动 runtime cctor 死锁）。

## 复现命令（给 t186 同口径对比）

```powershell
# 1) worktree + PublishAot（只写进 worktree csproj）+ sync assets
$wt='D:\build-temp-dsh\wt-t186'; git -C <repo> worktree add --detach $wt <sha>
# 在 $wt\src\Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj 的 <Nullable>enable</Nullable> 后加 <PublishAot>true</PublishAot>
pwsh -NoProfile -File tools\sync-worktree-assets.ps1 -WorktreePath $wt
# 2) AOT publish
Push-Location "$wt\src"
dotnet publish Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Release -p:Platform=x64 -r win-x64 "-p:SolutionDir=$wt\src\" -p:PublishDir=D:\build-temp-dsh\t186-publish\ -p:DebugType=none -p:TreatWarningsAsErrors=false
# 3) 包 + loose 注册（新版本号，-ForceUpdateFromAnyVersion）
pwsh -NoProfile -File tools\make-msix-aot.ps1 -AotPublishDir D:\build-temp-dsh\t186-publish -NormalPayloadDir dist\2f67bf3a5e0e\payload -NewVersion 2.9.0.0 -OutDir D:\build-temp-dsh\t186-msix
Add-AppxPackage -Register D:\build-temp-dsh\t186-msix\layout\AppxManifest.xml -ForceUpdateFromAnyVersion
# 4) r66 ×10（每轮独立 Out；轮间杀干净 BiliCopilot.UI；挂死时手动 kill 该进程，r66 卡在 PrintWindow）
pwsh -NoProfile -File E:\temp\t184-r66-loop.ps1 -N 10 -Synth 300 -AfterMs 30000 -OutRoot <repo>\tools\smoke-results\t186
```

注意：`r66-aot-play.ps1` 遇到挂死的进程时会卡在 `PrintWindow`（本轮 R6 就卡了 11 分钟，我手动 kill 后才继续）——
跑批量时建议盯 `rounds.txt`，发现某轮 elapsed 长时间不落盘就 kill 挂死的 `BiliCopilot.UI`。
