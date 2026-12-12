# 队长独立核验：t65 审查 t50（review evidence，2026-12-12）

区别于报告工件 t65-review-accepted.md，本文件只记录队长自己执行的核验。

## 核验动作与结果
1. `git diff --stat a97182f 82a1842 -- src/Desktop/BiliCopilot.UI/Reactor/FavoritesSectionList.cs` → **1 file changed, 21 insertions(+), 9 deletions(-)**，与审查报告「差异只有 A11Y 修饰符和注释，+21/−9」逐字吻合。→ 重做未改崩溃相关代码，F1 前提成立。
2. `grep IsLoading|ScrollViewElement|GridElement|_rows.Count <= alive FavoritesSectionList.cs`：
   - :146 `if (!vm.IsLoading)` → 根元素按 IsLoading 分支（审查指 :146-155 类型切换）。
   - :246 `if (_rows.Count <= alive.Count)` → F4 prune 整段跳过守卫存在。
3. 上游佐证（web_search，microsoft/microsoft-ui-reactor 官方仓）：
   - docs/guide/element-pool.md：每类型固定栈 **cap 32**；composition-taint 排除；ForceDetach 用 scratch-panel Add+Remove 清 WinUI 内部父级跟踪，否则再父化时抛 **COMException**。→ 审查「池满/污染/ForceDetach 三处静默跳过→孤儿 Parent」机制与上游文档一致。
   - commit 6c9fdfe「work around WinUI ItemsView recycled-anchor crashes (#1214)」、8ee940c「Evicted pool entries are now unmounted…re-minted container is one more permanently-parented ItemsRepeater child」→ 同类孤儿父级/回收锚崩溃是上游已知问题类；本仓 preview.17 早于这些修复。
   - https://github.com/microsoft/microsoft-ui-reactor/blob/main/docs/guide/element-pool.md
   - https://github.com/microsoft/microsoft-ui-reactor/commit/6c9fdfe16df2e78e2911646bbdf8ab9a7e400943
   - https://github.com/microsoft/microsoft-ui-reactor/commit/8ee940cbf73360d4216a7926671651a9e6546bf8

## 判定
accepted（审查工作本身）。needs_revision 结论采纳，修复链已派：
- t84（impl-b）契约细化消息 6e562598：F1 方案(a)常驻 Grid 根不切换 +(b)显式脱离保险；F3 同 Refresh 路径；F2 对照 3e2a38d 恢复行外壳；F7 白名单订阅。
- t85（search-review）复审挂 t84 后。
- t53 真机追加「连续刷新10次 + >32分区刷新」两用例（消息 7b1ac3a1），开跑前确认 t84 已合入。

## 覆盖与边界
- 覆盖：diff 数字、两处关键行号、上游机制佐证。
- 未做：真机复现 >32 必崩（归 t53）；未独立重跑构建。
- 「>32」阈值基于 preview.17 平铺 cap 32；上游 newer 版本改为 per-shape 窗口（floor 32, clamp 8 shapes），本仓不适用，修复仍按常驻 Grid 方案。
- 协作模式：队长代登记 read/report/review（cooperative 降级），契约以任务消息送达。