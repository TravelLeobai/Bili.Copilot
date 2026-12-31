# 转手文档：BiliCopilot AI 推荐改动

- 日期：2026-12-31
- 仓库：`E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`
- 分支：`master`
- 本轮改动前的 HEAD：`4215330ef5ac3630cfa6a508cff2b886da319137`（`修复 NativeArtifact 模式下工具链身份取值`）
- 本轮提交：master 上新增的一笔提交（短哈希见提交回复或 `git log -1 --oneline`）
- 说明：该提交只在本地 `master`，未 push；同时存在的未跟踪文件 `HANDOVER-播放器右键菜单.md` 与本轮无关，未包含在提交里。
- 关联插件：`E:\Downloads\B站AI助手.js`（轻哩插件 v2.4，不在本仓库内，已被推送到手机；不在本次 BiliCopilot 提交范围）

## 1. 这轮改了什么

### 1.1 后端：AI 兴趣排序带理由/置信度 + 不感兴趣反馈

文件：`src/Desktop/BiliCopilot.UI/Services/AiInterestRecommendationService.cs`

- 排序提示词改为输出 `{"scores":[{"id":"v1","score":0.0,"confidence":0.0,"reason":""}]}`。
- 解析返回时读取 `confidence`（缺省回退到 `score`，clamp 0~1）和 `reason`（trim 后截断到 48 字），一起写入内存评分缓存。
- 新增 `TryGetPresentation(videoId, out AiRecommendationPresentation)`，卡片可按 BV 号读取 `Score/Confidence/Reason`。
- 新增 `ai-interest-feedback.json`（LocalFolder）持久化 `不感兴趣` 记录，最多 200 条；记录字段 `id/title/author/ts`。
- `MarkNotInterested(video)` 写入反馈、移除该视频的评分缓存和展示缓存。
- `RerankAsync` 开始时直接过滤掉已反馈的视频；`BuildProfile` 把反馈条目（最多 20 条）拼在兴趣日志后面，并参与指纹，反馈变化会让评分缓存失效。
- 新增 `FeedbackCount`、`IsNotInterested`、`ClearFeedback`；清空反馈时同时清空评分缓存与展示缓存。

### 1.2 流光边框控件

新文件：`src/Desktop/BiliCopilot.UI/Controls/Components/AiMarqueeBorder.cs`

- `UserControl`，依赖属性：`IsActive`、`StrokeThickness`、`Radius`（没有用 `BorderThickness`/`CornerRadius`，因为会撞 `Control` 继承成员 CS0108）。
- 内部两层 `Border`：主描边 + 6px、Opacity 0.42 的发光层；`LinearGradientBrush` 的起点/终点随 `DispatcherQueueTimer`（33ms）绕中心旋转，9 个 GradientStop 在蓝/紫/粉/橙/黄/青之间循环取样。
- `IsLoaded && IsActive` 才启动计时器，`Unloaded` 停止。`IsHitTestVisible=false`。
- 没有做系统减少动效（Reduced Motion）适配。

### 1.3 卡片展示与服务扫描

文件：
- `src/Desktop/BiliCopilot.UI/ViewModels/Items/VideoItemViewModel/VideoItemViewModel.Properties.cs`
- `src/Desktop/BiliCopilot.UI/ViewModels/Items/VideoItemViewModel/VideoItemViewModel.cs`
- `src/Desktop/BiliCopilot.UI/Controls/Components/VideoCardControl/VideoCardControl.xaml`
- `src/Desktop/BiliCopilot.UI/Controls/Components/VideoCardControl/VideoCardControl.cs`
- `src/Desktop/BiliCopilot.UI/Reactor/VideoCardBody.cs`

改动：
- `VideoItemViewModel` 新增 `IsAiRecommended`、`AiRecommendationText`、`IsNotInterested` 三个 observable 属性；构造末尾和重排后调用 `RefreshAiRecommendation()`，文本格式为「推荐理由：… · 置信度 xx%」（无理由时为「AI 推荐 · 置信度 xx%」）。
- 构造参数新增可选 `notInterestedAction`；`NotInterested()` 命令写入反馈、设置 `IsNotInterested=true`、调用回调移除卡片，并弹提示。
- `VideoCardBody` 改为继承 `ReactiveComponentBase`，通过 `UsePropertySubscription` 监听 `IsAiRecommended` 和 `AiRecommendationText`；Reactor 版推荐卡在标题下方加一行 AI 文案，封面层叠 `AiMarqueeBorder`。
- XAML 版 `HotVideoCardStyle`、`SearchVideoCardStyle`、`PlayerRecommendVideoCardStyle` 增加 AI 文案行、`local:AiMarqueeBorder` 覆盖封面；`Hot/Search` 信息区从 116 调高到 156，`PlayerRecommend` 卡片从 104 调高到 144，并相应调整行号和 stats 所在行。
- `VideoCardControl` 增加 `video-card-ai-marquee` 之外的右键菜单项「不感兴趣」；订阅 `ViewModel.PropertyChanged` 在 `IsNotInterested=true` 时把整张卡片设为 `Collapsed`；`OnViewModelChanged` 会重绑订阅。
- 右键菜单项对所有普通视频卡片可用，不限于 AI 推荐卡。

### 1.4 各处的重排后刷新

- `VideoSearchSectionDetailViewModel.cs`：重排后过滤反馈视频、刷新 `Items` 中每个 VM 的 AI 状态；新增 `OnNotInterestedVideo` 从集合移除；去掉「rank.Count < 2 就直接 return」的早退，否则反馈删到只剩少量视频时列表不会更新。
- `PopularPageViewModel.Requests.cs`：重排后过滤反馈、刷新状态；新增 `RemoveNotInterestedVideo`；两处创建 `VideoItemViewModel` 时都传入移除回调。
- `VideoPlayerRecommendSectionDetailViewModel.cs`：重排后刷新 VM；新增 `OnNotInterestedVideo`。
- `PlayerViewModel.EndScreen.cs`：结束页候选重排后刷新 VM；回退构造的 VM 传入 `notInterestedAction` 以从 `EndRecommendations` 移除。

### 1.5 设置页

- `SettingsPageViewModel.AiFilters.cs`：新增 `AiInterestFeedbackSummaryText`，加载时显示 `已记录 N 条「不感兴趣」修正`；新增 `ClearAiInterestFeedbackCommand`。
- `Reactor/SettingsCards.cs`：`AiAdPage` 新增「不感兴趣修正」卡片和「清空修正记录」按钮。

## 2. 验证情况

已做：
- `D:\dotnet\dotnet.exe build Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Debug -p:Platform=x64 "-p:SolutionDir=E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\" -p:DebugType=None -p:DebugSymbols=false` → 0 error（最后两次构建）。
- 已启动到主窗口：`BiliCopilot.UI` 进程存在，窗口标题「哔哩助理」。说明：最终启动验证发生在最后一次改高度之前的那次构建；之后重新构建成功，但没有重新验证 UI 布局。
- 本轮未跑完整 `tools\smoke-test.ps1`，未做 UIA 点击验证，未配置真实 AI Key 跑过「理由/置信度」真实返回，也未验证右键菜单实际弹出。
- 构建曾遇到环境问题：默认打包因 `Richasy.BiliKernel.*.pdb` 同时来自 `bin/Debug` 和 `bin/x64/Debug` 报 `APPX1101`，因此验证构建关闭调试符号；另一次因 `resources.pri` 占用报 `PRI210`，把旧的 `src\_build\x64\Debug\BiliCopilot.UI\bin\resources.pri` 重命名后重建通过。这些都不是本轮 C# 编译错误。

## 3. 预期治理点（请重点看）

1. **未本地化，且文案写死**：右键菜单「不感兴趣」、提示「已记录，不再推荐相似内容」、AI 行「推荐理由：…」全部硬编码中文，未走 `Resources.resw`/`StringNames`。
2. **右键菜单项对所有卡片生效**：包括不是 AI 推荐、甚至没开启 AI 兴趣分析的列表；是否应改成只在 `IsAiRecommended` 或 `AiInterestRecommendationService.IsEnabled` 时显示，需要产品判断。
3. **卡片高度硬改**：`Hot/Search` 116→156、`PlayerRecommend` 104→144，会影响所有卡片（不只 AI 卡）的密度；没有 UIA/截图确认是否挤压或留白，也没验证 `UniformGridLayout` 下的实际效果。
4. **`VideoCardControl` 事件订阅**：`OnViewModelChanged` 时订阅 `PropertyChanged`，但没有在控件卸载时统一解绑，长时间复用可能持有旧 VM；另外 `_subscribedViewModel` 在控件生命周期内可能晚于旧值释放。
5. **`AiMarqueeBorder` 性能/动效**：每张 AI 卡片一个 33ms `DispatcherQueueTimer`，列表多时可能有 UI 线程/耗电成本；没有减少动效开关，颜色写死为 Apple 配色。
6. **AI 反馈语义**：
   - `BuildProfile` 只在有兴趣日志时才拼反馈；只有反馈、没有日志时不会走 AI（但仍会过滤反馈视频）。
   - 反馈条目没有按场景/时间衰减，200 条永久生效，只按最近 20 条进提示词。
   - `Presentations` 只按 bvid 缓存、不区分场景，且不会被新一轮重排主动清理；可能在其他列表里继续显示上一次 AI 标签。
   - 低分项只要返回了分数就 `IsAiRecommended=true`（置信度 0 也会显示 AI 边框和文案）。
7. **服务层未做完整持久化**：评分缓存 `ScoreCache`、`Presentations` 仅进程内；重启后要等下一次重排才有 AI 显示。AI 请求仍是 15 秒超时、无重试/退避。
8. **设置页摘要不实时**：`AiInterestFeedbackSummaryText` 只在设置页加载时读一次，用户右键反馈后回到设置页若页面不重建不会刷新数字。
9. **清理按钮清空反馈时不会自动触发当前各列表刷新/重排**：只清文件与缓存，要等下一次加载/重排才反映。
10. **验证闭环不完整**：未做 `smoke-test.ps1`/UIA，未做真实 AI 请求；本次仅保证 C#/XAML 编译通过和主窗口能启动。
11. **附带环境残留**：`src\_build\x64\Debug\BiliCopilot.UI\bin\resources.pri.old` 是构建时重命名旧文件留下的构建产物（bin 下，未纳入 git）；正常打包前建议清理。
12. **工作区还有未跟踪的交接文档/脚本产物**：`HANDOVER-播放器右键菜单.md` 不是本轮内容；`tools\` 下曾有临时脚本已删除。

## 4. 回滚 / 检查命令

```powershell
cd E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2
git show --stat --oneline HEAD
git show --name-only HEAD
# 只撤销本轮提交（保留后续工作）：
git revert <本轮提交短哈希>
# 如果这是唯一本地提交且没有别的未保存改动，硬回滚到父提交：
# git reset --hard 4215330ef5ac3630cfa6a508cff2b886da319137
```

正常打包需要先解决 `Richasy.BiliKernel.*.pdb` 重复路径问题（或先清理 kernel 的 `bin\Debug`/`bin\x64\Debug` 双份产物），再跑 `tools\run-app.ps1` 或 `tools\smoke-test.ps1` 做完整注册、启动、UIA 回归。

## 5. 如果重做，建议的收敛方向

- 右键「不感兴趣」只在 `IsAiRecommended` 卡上出现，文案走 resw。
- 卡片保留原有高度，把 AI 文案做成覆盖在标题区的单行 hint，或只在 AI 卡片上加高（用 `Visibility` 自适应高度，不要全局改模板高度）。
- `AiMarqueeBorder` 改成共享计时器/仅对当前可见卡启用，或改成一次性静态渐变，降低每卡定时器开销。
- `AiInterestRecommendationService` 的分场景展示缓存与反馈存储分离；置信度低于阈值的不标 AI 边框；反馈按时间衰减。
- 至少补一个真实 AI 返回样例 + 一次 UIA 右键菜单/排序后刷新的冒烟测试。
