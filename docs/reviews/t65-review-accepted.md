# t65 独立审查 t50（收藏侧栏 Reactor 重做）— needs_revision 与修复链（2026-12-12）

## 审查结论（search-review，只读，AgentTeams t65 output，verdict=needs_revision）
- **F1 blocker**：t50 的 FavoritesSectionList.cs 与已 revert 的 a97182f 在崩溃相关代码上逐字相同（diff 仅 A11Y 修饰符+注释，+21/−9）。机制：IsLoading 时根元素 ScrollViewElement↔GridElement 切换（:146-155）→ CanUpdate false（Reconciler.cs:6264-6272）→ 整列表 unmount/remount；行控件脱离旧 Border 全靠 ElementPool.CleanElement 置 null Child（ElementPool.cs:498），但三处静默跳过：池满 Count<32 不入池不清 Child（:170-178）、IsCompositorTainted（:161）、ForceDetach COMException（:119-121）→ 孤儿 Parent → 下次 Border.Child=row 抛 E_INVALIDARG 0x80070057（历史签名 Border.set_Child）。**分区≤32 恰好安全，>32 每次刷新必崩**。
- 修法推荐(a)：根元素类型永不切换，loading 条做常驻 Grid 只切 IsVisible；(b) 保险：GetOrCreateRow 显式脱离 if (control.Parent is Border b && b.Child == control) b.Child = null。
- F3 medium：FavoritesPageViewModel.Refresh() 先 Sections.Clear()(:58) 不清 CurrentSection → RestoreSelection 前高亮闪没一帧。
- F2 medium：行外壳正常态用 CardBackgroundFillColorDefaultBrush(:273)＝每行一张卡（docs/ui-design.md:36 反例）；丢底部 1px 细线、MinHeight=40(:49)、ItemContainer 焦点视觉、旧侧栏进入动画。
- F7 low：UseObservableTree 整树订阅 + hover 全量重渲染（与 t26 P2 口径不一致）。
- ②③④ PASS：Border SingleContent 带 GetCurrentChild（BorderElement.cs:54-60）结构化 reconcile 成立；选中态单源 CurrentSection 引用比较(:86/:101)；CollectionChanged cleanup(:74-81)；TypeKey 按类型名；A11Y 三件套齐（REACTOR_A11Y_004）；key 全业务身份（video:/ugc:/pgc:/sub:）不含索引/标题。
- ③附 F4：prune 的 if (_rows.Count <= alive.Count) return(:246-249) 会让「删一个加一个」整段跳过 prune。

## 队长处置
- t84（repair r2，impl-b）契约细化已发（消息 6e562598）：F1 方案(a)+(b) 保险、F3 同 Refresh 路径修、F2 对照 3e2a38d 时期侧栏恢复外观（进入动画不好挂可如实跳过）、F7 按 t32 白名单改法。
- t85（review r2，search-review）自动挂 t84 之后。
- t53 真机追加两用例（消息 7b1ac3a1）：连续刷新 10 次；>32 分区刷新一次（真实账号不够就本地临时注入，不动服务端数据；做不到如实记录边界）。t53 开跑前确认 t84 已合入。
- 台账 2.A 收藏页行已改 Needs revision（e365387）。

## 边界
- 审查是代码级判定，未真机；>32 必崩的阈值未经运行时验证（t53 用例补）。
- 队长未独立复跑 diff（采信审查的逐字 diff 结论；t85 复审会再核）。