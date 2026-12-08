# 未合并分支构建矩阵（2026-12-08）

基线：master `dd92b25`。各分支在独立 worktree 内 `git rebase master` 后，于 `src` 下执行
`dotnet build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false`。

| 分支 | 相对 master 提交数 | rebase | 构建 | error/warn | 冲突或失败原文 | 建议 |
|---|---|---|---|---|---|---|
| feat/dpapi-credential-lane | 2（rebase 后 tip `1e86b83`） | 干净（2/2 无冲突） | 成功，220.9s | 0 / 1 | — | 可合并 |
| feat/notify-sponsor-lane | 2（rebase 后 tip `db141e9`） | 干净（2/2 无冲突） | 成功，197.4s | 0 / 1 | — | 可合并 |
| fix/notify-single-instance | 3（rebase 后 tip `c6c128e`） | 干净（3/3 无冲突） | 成功，193.6s | 0 / 1 | — | 可合并 |
| fix/gpu-adapter-lane | 1（`34429c9`，已含于 master） | 未执行（无需） | 未构建 | — | — | 已吸收 |

三条可合分支的唯一 warning 都是同一条，与分支无关：
`WINAPPSDKGENERATEPROJECTPRIFILE : warning : PRI249: 0xdef00520 - Invalid qualifier: RIFE-2`（BiliCopilot.UI.csproj）。

## 结论

1. `feat/dpapi-credential-lane`、`feat/notify-sponsor-lane`、`fix/notify-single-instance` 三条 rebase 全部无冲突，构建全部成功，error 0 / warning 1（PRI249 基线告警），没有卡住主线的分支。
2. `fix/gpu-adapter-lane` 已被吸收：`34429c9` 与 master 的 `c86eb4f` patch-id 完全相同（`9d3c576d…`），`git cherry master fix/gpu-adapter-lane` 返回 `-`，且 `c86eb4f` 之后没有提交再改过 `MpvGpuAdapterPlan.cs` / `PlayerViewModel.Methods.cs` / `SettingsPageViewModel.cs`，合它没有增量内容。
3. `fix/notify-single-instance` 自带 `feat/notify-sponsor-lane` 的两个提交（两者改动文件 32 个完全重合），单独合这一条就把两条 lane 一起带进去；先合 sponsor 再合 single 会在同一批文件上重复落同样的改动。
4. `feat/dpapi-credential-lane` 与 notify 线只在 `App.xaml.cs`、`BiliCopilot.UI.csproj` 两个文件上重叠，其余（`Services/Security/*`、`tests/CredentialStore.Tests`）不冲突。
5. 最省事的顺序：先 `feat/dpapi-credential-lane`，再合 `fix/notify-single-instance` 一条（它已经包含 sponsor 内容，可跳过 `feat/notify-sponsor-lane` 单独合并）；`fix/gpu-adapter-lane` 不用合，直接删分支。

## 执行记录

- worktree：`E:\build-temp-dsh\wt-bm-dpapi`、`wt-bm-sponsor`、`wt-bm-single`、`wt-bm-gpu`（四个分支原本已 check out 在 `wt-cred-lane` / `wt-notify-lane` / `wt-notifyfix` / `wt-gpu-lane`，`git worktree prune` 无可清理记录，故用 `git worktree move` 改到本次路径，未删除任何 worktree）。
- `Assets\libmpv`、`Assets\ffmpeg` 四个 worktree 内均已在位，未复制、未跑 `Setup-LibMpv.ps1`。
- 构建日志：`E:\build-temp-dsh\bm-dpapi-build.log`、`bm-sponsor-build.log`、`bm-single-build.log`。
- master 未 checkout / merge / commit / push，除本文件外未改动主仓任何已跟踪文件。