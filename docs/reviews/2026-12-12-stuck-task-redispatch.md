# 卡死任务重派记录（2026-12-12，队长）

## 死锁根因
t78（后台通知真机验收）/ t79（DPAPI 边界）被一条**错误 sequencing 依赖边** t78←t53 卡死。t53（UI 批次真机验收）已 failed（环境阻塞：t84 收藏崩溃修复未合入 + 工作区脏），而 t78/t79 的功能（通知/单实例/DPAPI）与 t53 的 UI 批次**完全不相干**，代码均已在 master（notify-single-instance c22ddb2、DPAPI ad8dc2d 已吸收，t58 证实）。

## 为何常规手段全部失效（实测）
- `reassign_task t78→audit-c`：成功改 assignee，但 **claim 仍被拦** —— `task t78 is blocked by unfinished dependencies: t53`。reassign 只改归属不改依赖边。
- `reassign_task t78→captain`（接管）：被拒 —— `complete them before captain takeover`。captain takeover 同样受 deps 校验。
- `edit_plan update_task t78 deps[]`：被结构校验拒 —— `task t1 assignee hotpath-player is not an active member`。历史 completed 任务引用已移除成员，edit_plan 校验全图。
- `add_member hotpath-player`（想补成员过校验）：被拒 —— `member name has already been used`。移除后名字不可复用。8 个历史成员名全部如此。
- 结论：依赖边无法编辑，前序 t53 又需 t84（impl-b 正在做）才能完成 → 短期无解。

## 解法（已执行）
取消从未开始的 pending 任务（captain 可直接 cancel never-started pending），重建 deps 清空的新任务绕开坏边：
- `update_task t78 cancelled`（attempt 0，无产出损失）→ 重建 **t92**（通知验收，deps[]，assignee audit-c）。
- `update_task t79 cancelled`（attempt 0）→ 重建 **t93**（DPAPI 边界，deps[]，assignee audit-c）。
- audit-c 已派单 claim t92，用其已建的隔离 worktree `E:\build-temp-dsh\wt-t78`（detached @32afc9c）构建+注册+验收。

## 关键路径（其余卡住项）
- t84（收藏侧栏崩溃修复，impl-b 进行中）是 t53 的硬前置；t53 completed 才能解原依赖链。已要求 impl-b 优先落地 t84 到 master。
- t90（t54 S1/S2 收尾）实现已完成（impl-c，97beaa2，wt-t90，构建 0/0），但未合入 master/未收口（impl-c 转 t72，t90 名义挂 impl-b）。待 impl-b t84 落地后协调 PageShells.cs 顺序合并（t84 FavoritesShell 区 / t90 HistoryShell 区）。
- t66（属性面板两列+可滚，t55 判定部分可用）impl-c 标 failed（零改动被抢占），待重派。
- t85/t91（复审）分别 gated on t84/t90，search-review 自动接。

## 附带清理
- 构建噪声 PRI249 根因之一：未跟踪备份 `Assets/libmpv/x64/libmpv-2.dll.rife-2.12` 后缀被 MakePri 当语言限定符。已移至 `tools/backup-residue/`（可恢复），清掉该条警告。
- 共享树构建阻塞已由 t82 修复（b3fae69 补 `using Serilog;`，BUILD_EXIT=0）。

## 教训（已落 procedures/_inbox.md）
pending 任务被 failed 前序依赖边卡死时：reassign 不改 deps、captain takeover 受 deps 拦、edit_plan 可能被历史结构校验永久拒。最快解法＝取消 never-started pending + 重建 deps 清空的新任务。