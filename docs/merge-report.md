# 分支合并与构建验证报告（2026-12-08）

基线：`master` @ `dd92b25`，工作区除未跟踪文件外干净（`git status --porcelain --untracked-files=no` 为空）。
构建命令（在 `src` 下）：`& D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false`。
全程未 push、未 `reset --hard`、未删除任何未跟踪文件（`tools/smoke-results/`、`tools/search-shots/`、仓库根的 `E：\build-temp-dsh\wt-t32` 目录均原样保留）。

## 1. 合并与构建

| 步骤 | 命令 | 结果 | 产物 | error / warn |
|---|---|---|---|---|
| 1 | `git status --short` | 基线确认，无已跟踪改动 | — | — |
| 2 | `git merge --no-ff feat/dpapi-credential-lane` | 干净合并，无冲突 | `ad8dc2d` | 构建 0 error / 6 warn |
| 3 | `git merge --no-ff fix/notify-single-instance` | 干净合并，无冲突（`App.xaml.cs`、`BiliCopilot.UI.csproj` 自动合并成功） | `c22ddb2` | 构建 0 error / 6 warn |
| 4 | `git worktree remove E:\build-temp-dsh\wt-bm-gpu` | 成功（worktree 干净，未用 `--force`） | — | — |
| 4b | `git branch -d fix/gpu-adapter-lane` | **失败**：`error: the branch 'fix/gpu-adapter-lane' is not fully merged` | 分支保留 | — |
| 5 | `dotnet test` / `dotnet run`（见下表） | 6 通过 / 1 构建失败（预存在） | — | — |
| 6 | `git add docs/BUILD-MATRIX.md` + commit | 提交成功 | `8d35c34` | — |

三条合并全部无冲突，未执行 `git merge --abort`。

### 构建告警（两个合并点一致，与分支无关）

6 条全部来自 `WINAPPSDKGENERATEPROJECTPRIFILE`（`BiliCopilot.UI.csproj`）：1 条 `PRI249 ... Invalid qualifier: RIFE-2`，5 条 `PRI249 ... Invalid qualifier: CPYTHON-313`。与 `docs/BUILD-MATRIX.md` 记录的基线告警同源。

## 2. 构建期间遇到的两个环境问题（非代码问题）

**（a）第一次构建失败：运行中的旧实例锁住输出 DLL**

```
error MSB3027: 无法将“...src\_build\AnyCPU\Debug\BiliCopilot.UI.Models\bin\BiliCopilot.UI.Models.dll”复制到“...src\_build\x64\Debug\BiliCopilot.UI\bin\BiliCopilot.UI.Models.dll”。超出了重试计数 10。失败。文件被“BiliCopilot.UI (15608)”锁定。
```

处理：`BiliCopilot.UI`（PID 15608，起于 07:42，本仓库 bin 下的构建产物）正常关闭窗口退出；随后 `BiliCopilot.Visor`（PID 33996，同一时刻的伴生进程，映射着 `bin\Assets\visor\x64\BiliCopilot.Visor.exe`）一并结束。

**（b）第二、三次构建失败：bin 下旧 `resources.pri` 被映射**

```
error PRI210: 0x800704c8 - File move failed from 'C:\Users\黎翱白~1\AppData\Local\Temp\6cb2d0ee-…' to '\\?\...\src\_build\x64\Debug\BiliCopilot.UI\bin'。
```

`0x800704c8` = `ERROR_USER_MAPPED_FILE`。bin 下该 `resources.pri`（07:33 版本）仍被某个进程映射，PRI 任务无法覆盖；把文件单独重命名能成功（说明不是独占打开，是映射段）。处理：将 `resources.pri` 改名为 `resources.pri.prelock.bak`（纯构建产物，未跟踪），第四构建即通过。已在 bin 下留下该备份，另有三份历史 `resources.pri.bak/.old/.old2`，均为先前同样问题的遗留。

## 3. 测试结果

| 项目 | 跑法 | 结果 |
|---|---|---|
| `tests/CredentialStore.Tests`（DPAPI lane 新增） | `dotnet run --project … -c Debug -p:Platform=x64` | **通过**：`PASS 凭据存储自检 4/4（roundtrip / migration-idempotent / tamper-safe / signout-cleanup）` |
| `tests/BiliCopilot.Notify.Tests`（single-instance / sponsor lane 新增） | `dotnet run` | **通过**：13 组，`全部通过：136 项断言` |
| `tests/BiliCopilot.Moment.Tests` | `dotnet run` | **通过**：`Passed 205 moment playback and timeline checks.` |
| `tests/BiliCopilot.CommentPoll.Tests` | `dotnet test … --no-restore` | **通过**：84/84 |
| `tests/BiliCopilot.Diagnostics.Tests` | `dotnet test … --no-restore` | **通过**：23/23 |
| `tests/BiliCopilot.MpvCacheOptions.Tests` | `dotnet test … --no-restore` | **通过**：15/15 |
| `tests/MediaCache.Tests` | `dotnet run` | **构建失败（预存在于 master，与本次合并无关）** |

`MediaCache.Tests` 第一条错误原文：

```
src\Desktop\BiliCopilot.UI\Services\Media\MediaByteRange.cs(231,16): error CS0103: 当前上下文中不存在名称“NativeRangeMath” [tests\MediaCache.Tests\MediaCache.Tests.csproj]
```

原因：该 csproj 用显式 `<Compile Include>` 白名单把 `Services/Media/*.cs` 逐个 link 进来，白名单里没有 `NativeRangeMath.cs` 和 `MediaUrlFingerprint.cs`。两个源文件在基线 `dd92b25` 里已存在（`NativeRangeMath.cs` 由 `d4eee3a`(2026-12-07) 引入，`MediaUrlFingerprint.cs` 由 `d170112`(2026-11-26) 引入），而该 csproj 最后一次改动是 `5c66a85`(2026-11-25)。即：分支合并前 master 上这个测试项目就已经编译不过。

未跑 `dotnet test` 的三个项目是控制台自检程序（`OutputType=Exe`，无 `Microsoft.NET.Test.Sdk`/xunit），`dotnet test` 对它们没有意义，已改用 `dotnet run` 执行其自带断言。仓库里没有 UI/依赖 GUI 的 `.Tests.csproj`，因此没有“跳过 + 原因”的条目。

## 4. `fix/gpu-adapter-lane` 的实际状态

- `git cherry master fix/gpu-adapter-lane` → `- 34429c9…`，补丁内容已在 master（`c86eb4f`）里。
- 但 `git branch --merged master` **不包含**它（`34429c9` 不是 master 的祖先，是 cherry-pick 等价物），所以 `git branch -d` 按“未完全合并”拒绝删除；硬约束只允许 `-d`，故分支保留、未强删。
- worktree `E:\build-temp-dsh\wt-bm-gpu` 已按要求 `git worktree remove` 收掉（worktree 当时 `git status --porcelain` 为空，未触发 `--force`）。
- 需要人工决定是否用 `git branch -D` 收尾。

## 5. `feat/notify-sponsor-lane` 的实际状态

内容已全部在 master：`git cherry master feat/notify-sponsor-lane` 两个提交均返回 `-`；`git diff --stat master feat/notify-sponsor-lane` 只有删除（13 insertions / 1605 deletions），即该分支落后于 master、无增量。

但 `git branch --merged master` 同样**不包含**它——`fix/notify-single-instance` 是 rebase 后的版本，sponsor 的原始 tip `db141e9` 不是祖先。所以“用 `git branch --merged` 确认”这一步在 rebase 场景下不成立，正确的判据是 `git cherry` 全 `-`。该分支未合并、未删除。

## 6. 最终 `git log --oneline -5`

```
8d35c34 docs: 未合并分支构建矩阵（2026-12-08）
c22ddb2 Merge fix/notify-single-instance: 单实例重定向（含 sponsor lane）
ad8dc2d Merge feat/dpapi-credential-lane: DPAPI 凭据迁移
c6c128e fix(app): 自定义入口补单实例重定向，修「连开两次两个进程」
6ba3dbf feat(sponsor): 空降助手多节点故障切换 + 动态清单（OTA）+ 自定义服务器
```

（本报告自身的提交在其之上，故不在上面这五行里。）

## 7. 仍未合并的分支（`git branch --no-merged master`）

```
  backup/pre-push-20261104
+ feat/notify-sponsor-lane      ← 内容已吸收，仅 ref 落后
  fix/gpu-adapter-lane          ← 内容已吸收，仅 ref 落后（-d 拒绝删除）
+ fix/media-player-stability
  perf/rife-fp16
  perf/rife-zerocopy
```

## 8. 结论

1. 两条功能分支（DPAPI 凭据 + 单实例重定向，后者自带 sponsor lane）已合入 master，无冲突，master 可构建（0 error，6 条 PRI249 基线告警）。
2. `fix/gpu-adapter-lane` 与 `feat/notify-sponsor-lane` 的内容都已在 master，但 ref 因 cherry-pick/rebase 不构成祖先关系，`-d` 与 `--merged` 都不会放行；未强删，待人工确认。
3. 测试 6 项通过、1 项（`MediaCache.Tests`）因合并前就存在的 csproj link 白名单缺失而构建失败，与本次三条 lane 无关。
4. 未 push、未改动 .NET 版本 / NuGet 配置 / 包版本。

## 2026-12-08 13:07 补充：白名单修复与真机验证

### 1. `MediaCache.Tests` 编译白名单（已修）

- 原错误：`MediaByteRange.cs(231,16): error CS0103: 当前上下文中不存在名称"NativeRangeMath"`（1 次）。
- 原因：该 csproj `EnableDefaultCompileItems=false`，靠 `<Compile Include="..\..\src\..." Link="Product\..." />` 白名单逐个 link 产品源码；12-01 把字节区间运算下沉 Rust 时新增的 `NativeRangeMath.cs`、`MediaUrlFingerprint.cs` 没补进白名单。
- 修复：只在 `<ItemGroup>` 里补两行，路径/风格与既有行一致（两文件都在 `src\Desktop\BiliCopilot.UI\Services\Media\`）：
  - `NativeRangeMath.cs` → `Link="Product\NativeRangeMath.cs"`（紧跟 `MediaByteRange.cs`）
  - `MediaUrlFingerprint.cs` → `Link="Product\MediaUrlFingerprint.cs"`（紧跟 `MediaBufferProxy.cs`；该文件被 `MediaBufferProxy` 的两处日志调用）
- 未改测试逻辑、未改产品源码。补完这两行即编译通过，**无连锁缺失**（`NativeRangeMathSelfTest.cs` 不需要：它只被产品侧自检引用，测试项目里没有引用点）。

### 2. 全量测试回归

| 项目 | 类型 | 通过 | 失败 | 跳过 | 备注 |
| --- | --- | --- | --- | --- | --- |
| `tests\MediaCache.Tests` | Exe 自检 | 68 | 1 | 1 | 白名单修完才跑起来；失败项见下；跳过项是找不到 `ffmpeg.exe` |
| `tests\BiliCopilot.CommentPoll.Tests` | xunit | 84 | 0 | 0 | |
| `tests\BiliCopilot.Diagnostics.Tests` | xunit | 23 | 0 | 0 | |
| `tests\BiliCopilot.MpvCacheOptions.Tests` | xunit | 15 | 0 | 0 | |
| `tests\BiliCopilot.Moment.Tests` | Exe 自检 | 205 | 0 | 0 | `dotnet run`，输出 “Passed 205 moment playback and timeline checks.” |
| `tests\BiliCopilot.Notify.Tests` | Exe 自检 | 136 | 0 | 0 | `dotnet run`，输出 “全部通过：136 项断言” |
| `tests\CredentialStore.Tests` | Exe 自检 | 4 | 0 | 0 | `dotnet run`，输出 “PASS 凭据存储自检 4/4” |

`MediaCache.Tests` 的唯一失败项：

```
FAIL  代理：上游 403 退避重试后仍能取到数据
        应记到至少一次重试，实际 0
```

两轮独立运行结果一致（68 通过 / 1 失败 / 69 项），不是 flaky。响应状态码 206 与 1000 字节的断言都通过，即“403 之后仍然取到数据”这个行为是好的；坏掉的只有 `stats.UpstreamRetries` 这个计数：`22fedd2` 引入「探测 403 换请求头 / 换 Range 诊断」（`DiagnoseHeaderVariantAsync`）之后，单个 403 在探测阶段就被换头重试吃掉并成功，不再走 `DownloadRangeAsync` 里那条会 `Interlocked.Increment(ref _upstreamRetries)` 的退避路径，于是计数器停在 0。属于计数器语义没跟上新恢复路径（或测试预期过时），本轮只补白名单，未动产品代码，如实留在这里。

### 3. 真机验证（单实例）

- 注册包：`Richasy.BiliCopilot.Dev_1.13.1.0_x64__g7ew4fxhv1f46`，`InstallLocation = src\_build\x64\Debug\BiliCopilot.UI\bin`，其中 `BiliCopilot.UI.exe` 时间戳 `2026-12-08 11:19:30`，晚于 master 的合并提交（11:08 / 11:16），跑的就是合并后的产物，故未重复注册。
- 第一轮（`explorer.exe shell:AppsFolder\...!App` 后等 15s）：`BiliCopilot.UI` 1 个（PID 16876）+ `BiliCopilot.Visor` 1 个（PID 15472）。
- 第二轮（再发一次同样的 AppsFolder 命令，等 10s）：PID 仍是 16876 / 15472，`UI` 计数 1、`Visor` 计数 1 —— **单实例通过**，第二次启动没有拉起第二个 UI 进程。
- 窗口标题「哔哩助理」，进程无 WebView2 子进程，本次未做任何账号输入。近 15 分钟 `Application` 日志无 `Application Error` / `.NET Runtime` 事件。
- 收尾已 `Get-Process BiliCopilot* | Stop-Process -Force`，剩余进程 0。

### 4. worktree 清理

`git worktree remove` 收掉三条已合并 lane 的 worktree：`E:\build-temp-dsh\wt-bm-dpapi`、`wt-bm-sponsor`、`wt-bm-single`（三条均干净删除，未触发 `--force`）。`git branch` 未做任何删除，`fix/notify-single-instance`、`feat/dpapi-credential-lane`、`feat/notify-sponsor-lane` 三个 ref 仍在；`wt-anim`、`wt-scroll-lane`、`wt-anim-lane`、`wt-image-lane`、`wt-rife-lane`、`wt-stab`、`wt-t43` 未动。