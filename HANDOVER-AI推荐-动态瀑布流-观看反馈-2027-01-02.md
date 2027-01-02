# 接手文档：AI 推荐边框 / 动态瀑布流 / AI 观看完成度反馈

更新时间：2027-01-02 16:50（Asia/Shanghai）
仓库：`E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`
分支：`master`
当前 HEAD：`965f5b6`（已 push）
工作区状态：干净
当前安装/运行版本：`1.1.1.35`（源码清单也是 `1.1.1.35`）
进程：`BiliCopilot.UI` 运行中（PID 会变，写本文时是 `44560`）

> 旧交接文档 `HANDOVER-WinAppSDK-2.7.1-审计与转手.md` 仍保留，里面是 WinAppSDK 2.7.1-experimental 接入与审计的历史信息；本文覆盖之后关于 AI 推荐边框、动态瀑布流、闪退和观看完成度反馈的最新状态。若两文冲突，以本文和当前代码为准。

---

## 1. 用户原始要求（按时间顺序，尽量保留原话）

下面是用户在本轮连续任务里明确提出的要求，接手 agent 需要逐条对照检查，不要只看当前实现：

1. **修复 app 打不开**
   - 原话：“打不开app，你修一下.”
   - 背景：WinAppSDK 已升到 `2.7.1-experimental`，dev 包与 Runtime、bin 清单、版本发生错位。

2. **重写转手文档**
   - 原话：“以最新修改为准，重写转手文档”
   - 要求：以最新代码和验证结果为准更新交接文档，不沿用过期状态。

3. **推送全部未提交修改，并修三个问题**
   - 原话：“push一下目前所有未提交的修改，然后修一下封面的跑马灯边框不显示的问题，修一下ai屏蔽动态后一整列空白直到下拉刷出新动态的问题，尝试抓一下log看看为什么偶现闪退”
   - 要求：
     - 先把当时工作区所有未提交修改提交并 push；
     - 修复 AI 推荐视频封面跑马灯边框不显示；
     - 修复 AI 屏蔽动态后整列空白、直到下拉刷新才恢复的问题；
     - 抓日志分析偶现闪退原因。

4. **明确边框问题范围**
   - 原话：“问题是所有ai推荐的视频的跑马灯边框都不会显示在ai推荐视频上”
   - 说明：不是个别卡片，是所有 AI 推荐视频的边框都不显示。

5. **继续修三个问题，并研究边框为何还没修好**
   - 原话：“修一下ai屏蔽动态后一整列空白直到下拉刷出新动态的问题，尝试抓一下log看看下滑刷新动态为什么偶现闪退，ai推荐视频卡片的封面跑马灯边框还是没有修复，你研究一下为何”

6. **保留 Grid.BorderBrush、用 UIA 检测、必要时回退边框修改**
   - 原话：“Grid.BorderBrush 请继续用，然后诊断问题出在哪，uia搜个什么检测一下，如果有必要可以回退一部分ai推荐视频边框相关的修改（仅限边框相关修改到31分钟的提交以前的版本）”
   - 约束：
     - 继续使用 `Grid.BorderBrush`；
     - 用 UIA 搜索/检测验证；
     - 如果必要，只允许回退 **AI 推荐视频边框相关修改**，回退目标限制在“31 分钟前的提交以前”的版本（这里指 `8766f27` 之前的 `11786b8` 版本）；
     - 不要回退无关功能。

7. **重做动态瀑布流分列**
   - 原话：“动态页接入ai屏蔽动态后仍然有大块整列空缺，修复，调整瀑布流动态卡片排列算法”
   - 要求：修复 AI 屏蔽后大块整列空缺，并调整瀑布流动态卡片排列算法。

8. **新增 AI 观看完成度反馈与设置**
   - 原话：“在ai判断依据中追加一个用户打开视频实际观看时间，分析总时长与实际观看时长的比值，达到一定比值后把所看的视频信息传回给ai，让ai依据这个视频调整推荐倾向，同理如果比值过低也会回传信息，让ai更倾向于屏蔽他认为同类的视频（有置信度限制），给以上功能追加设置项，允许用户开关与调整”
   - 要求要点：
     - AI 判断依据中加入视频总时长与实际观看时长、完成度比值；
     - 高完成度反馈回传视频给 AI，调整推荐倾向；
     - 低完成度也回传，供 AI 倾向屏蔽同类；
     - 低完成度过滤有置信度限制；
     - 提供用户开关与可调设置项。

9. **要求补交接文档（第一次）**
   - 原话：“做一个接手文档，告诉别的agent你做了什么尝试，还有什么问题，把我之前和你说的一切内容一切要求也写进文档供agent分析”

10. **稳定每个 AI 推荐视频的封面边框**
    - 原话：“并不是每个ai推荐视频都能稳定在封面渲染跑马灯边框，你尝试修复一下”
    - 要求：不是只修某一个页面或某一张卡片，要让每个 AI 推荐视频都能稳定在封面显示跑马灯边框，包括异步 rerank 后出现的卡片和列表滚动复用的卡片。

11. **再次要求更新交接文档**
    - 原话：“做一个接手文档，告诉别的agent你做了什么尝试，还有什么问题，把我之前和你说的一切内容一切要求也写进文档供agent分析”
    - 即本文档；需要包含第 10 条的最新尝试、当前验证和遗留问题。

### 既有工作约定（之前对话中反复强调，继续遵守）

- 项目为 WinUI 3 / WinAppSDK 2.7.1-experimental / .NET 11 / Microsoft.UI.Reactor。
- **不新增 `NoWarn`**；已有 `WarningsNotAsErrors=CS8305`，不要扩大。
- **不要跑整解决方案 `-t:Rebuild`**；使用单工程增量构建。
- 每个模块独立提交，提交信息中文，保持 app 可启动。
- 每次改动后用 loose 注册验证：`Add-AppxPackage -Register ...\AppxManifest.xml -ForceApplicationShutdown`；**不要打 MSIX、不要发 GitHub Release**（发布节奏是累计每 10 个提交才构建/注册/发布一次）。
- 不把无关脏文件提交进去。
- 用户偏好中文回复、反感 AI 腔、汇报要结论先行；涉及列表/条目要给原链接（本任务无列表输出，但文档写作仍遵守）。
- 多显示器环境：UIA/新窗口尽量放显示器 2（非 Acer 主显示器）。
- 本机 `dotnet` 在 `D:\dotnet`，PowerShell 执行 dotnet 前把 `D:\dotnet` 加进 PATH。
- 操作前注意本地 `web_search` 插件门禁；若命令被“先查资料”拦截，先做一次 web_search 再继续。
- 工具执行路径：仓库 `E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`。

---

## 2. 当前提交时间线

| Commit | 时间 | 内容 |
|---|---|---|
| `6992dd0` | 11:40 | 提升 dev 清单版本，避免增量构建后版本回退 |
| `8766f27` | 14:20 | 提交当时累积改动（AI 推荐、封面边框、诊断、交接文档等）；**包含 AiMarqueeBorder 的 Composition glow 改动** |
| `7d9036d` | 14:47 | 第一轮修 AI 推荐边框、动态 AI 过滤空列、瀑布流 hook 顺序、CsWinRT 编译错误 |
| `96f7996` | 15:06 | 保留 `Grid.BorderBrush`，修复热门页 rerank 结果被丢弃导致边框不出现，增强瀑布流列同步 |
| `4535608` | 15:20 | 重做综合动态瀑布流：单 XAML Grid 宿主统一同步三列，改按估算高度均衡分列 |
| `5988208` | 15:33 | 新增观看完成度反馈与设置项 |
| `c982a7a` | 16:07 | 第一次补充 `HANDOVER-AI推荐-动态瀑布流-观看反馈-2027-01-02.md` 接手文档 |
| `965f5b6` | 16:47 | 稳定 AI 推荐封面跑马灯边框：Reactor 固定保留覆盖层、XAML 模板代码后置同步状态（最新） |

> `8766f27` 是用户所说“31 分钟前的提交”所指的那次边界提交；其之前的 `11786b8` 版本的 `AiMarqueeBorder.cs` 只使用 `Grid.BorderBrush` + 一个 glow Border。

---

## 3. 做过什么尝试、结果如何

### 3.1 修复 app 打不开（历史背景，已完成）

- 根因：
  - 缺少 `Microsoft.WindowsAppRuntime.2-experimental0 2.7.1.0`；
  - dev 包版本高于 `src\_build` 里旧 bin 清单版本，触发 0x80073D06 一类版本回退问题；
  - 传全局 `-p:Platform=x64` 会让 AnyCPU kernel 子模块同时生成 `bin\Debug` 与 `bin\x64\Debug`，打包报 `APPX1101` 重复 PDB；
  - 不传 `-p:SolutionDir` 会输出到仓库根 `_build`，不会更新 dev 包目录 `src\_build`。
- 已做：
  - 安装 4 个 experimental Runtime MSIX（在 NuGet 缓存 `microsoft.windowsappsdk.runtime\2.7.1-experimental\tools\MSIX\win10-x64`）；
  - 正确单工程构建到 `src\_build\x64\Debug\BiliCopilot.UI\bin`；
  - 提升 `src/Desktop/BiliCopilot.UI/Package.appxmanifest` 版本并注册；
  - smoke 两次启动通过。
- **正确构建命令**（在 `src` 目录执行）：

```powershell
$env:PATH='D:\dotnet;'+$env:PATH
dotnet build Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Debug `
  -p:SolutionDir="E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\" `
  -m:1 -nodeReuse:false --no-restore
```

- 注意事项：
  - **不要传 `-p:Platform=x64`**；
  - 构建前若 app 还在运行，会锁 `BiliCopilot.UI.exe`，先杀 `BiliCopilot*`；
  - 偶发 `PRI210` 文件移动失败（资源被占用）时，删除 `src\_build\x64\Debug\BiliCopilot.UI\bin\resources.pri` 后重试。

### 3.2 AI 推荐视频跑马灯边框

#### 尝试过的方案

1. `8766f27` 之前：`AiMarqueeBorder` 继承 Grid，用 `Grid.BorderBrush` + 一个 glow Border 子元素；没有 Composition glow。
2. `8766f27`：改成 `Grid.BorderBrush` + Composition `VisualSurface`/`GaussianBlurEffect` 内发光，尝试增强流光效果。
3. `7d9036d`：去掉 Composition glow，恢复两个显式 Border 子元素（描边 `_strokeBorder` + 发光 `_glowBorder`），同时保留 `Grid.BorderBrush`。
4. `96f7996`：保留 `Grid.BorderBrush` + 显式 Border 兜底；修复 `PopularPageViewModel` 的 rerank 时序。
5. 用户要求继续用 `Grid.BorderBrush` 后，**曾临时把 `AiMarqueeBorder.cs` 回退到 `11786b8`（`8766f27` 之前）测试**。
   - 回退测试中发现只靠 `Grid.BorderBrush` 的路径在 Reactor/XamlHostElement 与模板复用组合下不能稳定显示边框；
   - 最终**没有停在回退版本**，恢复了 `96f7996` 的 `Grid.BorderBrush` + 显式 Border 兜底版本；
   - 当前工作区代码即这个版本。
6. `965f5b6`：用户反馈“并不是每个 AI 推荐视频都能稳定在封面渲染跑马灯边框”后的二次修复。
   - **Reactor 路径（`VideoCardBody.Cover()`）**：
     - 之前 `IsAiRecommended == false` 时只返回封面 `XamlHostElement`；
     - `IsAiRecommended == true` 时再改成 `Grid(封面, AiMarqueeBorder)`；
     - 问题在于异步 rerank 把 `IsAiRecommended` 从 false 改成 true，或者列表滚动/容器复用时，Reactor 要替换整棵子树的根；部分卡片因此没有稳定切出边框。
     - 改为无论是否 AI 推荐，始终返回固定的 `Grid(cover-image, ai-recommend-border)` 两层层级；两层都带 key，只更新覆盖层的 `Visibility` 和 `IsActive`，同时用工厂/apply 回调和 Reactor `.IsVisible(isAi)` 两条路径同步。高对比度模式也用同一个外层结构，只换覆盖层的实现。
   - **XAML 模板路径**：
     - `HotVideoCardStyle`、`SearchVideoCardStyle`、`PlayerRecommendVideoCardStyle` 中的 `AiMarqueeBorder` 之前只靠 `IsAiRecommended` 绑定驱动；
     - 现在三个模板都命名为 `AiMarquee`，`VideoCardControl` 在 `OnApplyTemplate`、`OnControlLoaded`、`OnViewModelChanged` 以及 `OnViewModelPropertyChanged(IsAiRecommended)` 中直接更新 `Visibility` / `IsActive`，不再只依赖绑定刷新。
   - **验证情况**：
     - 构建 `0 error`；
     - 打开热门页，等待 AI rerank 完成，日志显示 `兴趣推荐排序完成：scene=popular candidates=21 scored=21 promoted=3`；
     - 截图中推荐视频区 3 个被 AI promotion 的卡片封面都出现了跑马灯边框；
     - 注意截图时间早于 rerank 完成时，卡片边框还没出来；等待 `流行视频 AI 推荐状态已刷新（N 条）` 之后再截图确认。
     - **本轮只实际截图验证了热门页「推荐视频」区**；热门页「热门」区、搜索页、播放页相关推荐使用不同的 XAML 模板，代码已统一接入 `UpdateAiMarquee()`，但还需要接手 agent 做视觉复测。

#### 真正找到的根因

- 直接诊断日志（临时加过 `AI-DIAG` 日志，后来已删除）显示：
  - `AiMarqueeBorder` 确实被创建、`Loaded` 时 `Visible`、尺寸正常（如 `276x176`）、`BorderBrush` 非空；
  - 但热门页 AI 推荐在用户翻页期间经常**不出现**边框。
- 根因在 `PopularPageViewModel.RerankVideosAsync`：
  - 每次翻页/刷新都递增 `_interestRerankVersion`；
  - 之前逻辑只要 `version != _interestRerankVersion` 就直接 `return`，连已完成排序得到的 `presentation` 也不调用 `RefreshAiRecommendation`；
  - 用户连续下滑加载时，前面的 AI 排序结果全部被丢弃，边框要等最后一轮重排完成才出现，表现就是“所有 AI 推荐视频都没有边框”。
- `96f7996` 修复：
  - 旧版本结果不再直接丢弃：只跳过顺序重排，仍对当前 `Videos` 调用 `RefreshAiRecommendation("popular")`；
  - 只有最新版本才调整顺序；
  - 日志改为 `流行视频 AI 推荐状态已刷新`。
- 实测：等待 AI 排序完成后，热门页 AI 推荐卡片封面出现彩色渐变边框（截图验证）；`AiMarqueeBorder` 的 `Loaded` 日志也曾确认 `visible=Visible size=276x176`。
- 但只修 rerank 时序还不够：**Reactor 条件切换 `Cover()` 子树 + XAML 模板仅靠绑定更新**，会在部分卡片/复用场景丢边框；`965f5b6` 的固定覆盖层和代码后置同步是第二层修复。

#### 需要后续注意的点

- **当前环境 `UseAccessibilityPreferences().ReducedMotion` 返回 true**（启动日志曾出现 `animate=false reduced=true`），因此 `VideoCardBody` 给 `AiMarqueeBorder` 的 `IsActive=false`，只显示静态渐变边框，不跑 33ms 动效。
  - 如果用户后续说“边框在但不流动/跑马灯不动”，先查系统“动画效果”设置或 `SystemAccessibilityStore` / `UISettings.AnimationsEnabled`，不要先怀疑边框渲染。
  - 若要强制动画需要产品决策，不要让高基数列表无条件绕过减少动态效果偏好。
- UIA 搜不到 `AI 推荐`/`推荐理由`：React 卡片的 ToolTip 文本没有进 UIA 树；UIA 搜索热门页只能找到 `精选推荐`、`推荐视频`、`刷新` 等。不要用“UIA 没搜到 AI 推荐”判断边框没显示，应以 runtime 日志 + 截图为准。
- 不要再次回退到 `11786b8` 的单 `Grid.BorderBrush` 版本而不保留显式 Border 兜底；那一步已经验证不可靠。
- 不要再用“有 AI 推荐时才把封面子树换成 Grid”的写法；Reactor 路径必须保留固定的 `Grid(cover-image, ai-recommend-border)` 两层结构，`.WithKey` 不要删。
- XAML 模板的 `x:Name="AiMarquee"` 和 `VideoCardControl.UpdateAiMarquee()` 是兜底同步，不要以为 XAML 绑定已经够用就删掉；本轮只实测推荐区，热门区/搜索页/播放页推荐必须在真实 rerank 后复测。

### 3.3 AI 屏蔽动态后整列空白 / 动态瀑布流

#### 尝试过但不够的方案

1. `7d9036d`：把 `MomentWaterfall.Render()` 里的 `UseMemo` / `UseEffect` 移到 `if (items.Count == 0) return` 之前，修复空/非空切换时 hook 数量不一致；同时给 `_columnPanels` 数组和 effect 作同步。
2. `96f7996`：给列面板加 `InvalidateMeasure()`；这一轮仍未彻底解决用户看到的整列空白。
3. 用户截图（综合动态三列，左右有卡片、中间整列空白）说明旧的多 `XamlHostElement` 列方案仍不可靠：
   - 三列各用一个带 key 的 `XamlHostElement`，依赖它们的 apply 回调同步 `StackPanel`；
   - AI 过滤删除卡片后，部分列没有重新同步，留下整列空面板；
   - 另外旧的 `PartitionColumns` 直接按 `i % columnCount` 分配，删除条目后按索引重新取模，列稳定性差。

#### 当前实现（`4535608`）

`src/Desktop/BiliCopilot.UI/Reactor/MomentWaterfall.cs` 已重构：

- **单个 XAML Grid 宿主**：
  - 只保留一个 `XamlHostElement`，内部是 `Microsoft.UI.Xaml.Controls.Grid`；
  - `_columnsGrid` 由 apply 回调保存；
  - `SyncColumns` 统一维护 `ColumnDefinitions`、`StackPanel` 列、列间距、卡片子项；
  - `UseEffect` 在 `columnCount / version / items` 变化后主动调用 `SyncColumns`；
  - `OnUnmountAdd` 清理 `_columnsGrid`。
- **分列算法改为高度均衡**：
  - 前 `columnCount` 条动态先每列分配一条，保证 `Items.Count >= 列数` 时没有空列；
  - 后续每条动态放入当前估算高度最低的一列；
  - `_itemHeights` 按动态 ID 记录已测量卡片的 `ActualHeight`；未知时用正文长度 + 是否有视频标题估算；
  - 不再使用 `i % columnCount`。
- `SyncColumn` 复用卡片时继续使用 `ReferenceEquals(card.Tag, item)` 身份比对；删卡/换绑前先置空 `ViewModel` 取消图片请求。
- `MomentUperSectionViewModel.FilterAddedMomentsAsync` 的过滤删除仍保留；`VideoMomentSectionDetailViewModel` 过滤删除后补发 `ListUpdated`。

#### 验证情况

- 构建 `0 error`；
- 启动后最大化窗口进入「动态 → 综合」，三列均正常显示卡片，没有整列空缺（截图确认）；
- **但注意**：当前测试会话中没有成功触发一条真正被 AI 过滤掉的动态（日志没有 `AI 推荐过滤：本次隐藏` 输出），因此“AI 过滤删除卡片之后三列立即重排”的极端路径，需要接手 agent 在打开 AI 视频过滤且确实有屏蔽命中时再复测一次。

### 3.4 偶现闪退日志分析

#### 抓到的证据

- 崩溃 dump 目录：`%LOCALAPPDATA%\CrashDumps\`
  - 最近样本：`BiliCopilot.UI.exe.34564.dmp`（2027-01-02 14:15:49），以及 12:12、11:39 等。
- Windows 事件日志（Application）：
  - `2027-01-02 14:15:26`：`BiliCopilot.UI.exe`，`CoreMessagingXP.dll 12.7.1.0`，异常 `0xc000027b`，HRESULT `80131500`；
  - `2027-01-02 12:11:55`：`CoreMessagingXP.dll`，`0xc000027b`，HRESULT `80004005`；
  - `2027-01-02 11:39:30`：`Microsoft.UI.Xaml.Controls.dll 3.3.0.0`，`0xc0000005`；
  - `2027-01-02 11:29:24`：`CoreMessagingXP.dll 12.7.2.0`，`0xc000027b`。
- 14:15 那次崩前应用日志（`%LOCALAPPDATA%\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger\log-2027-01-02.txt`）：
  - 14:15:16 进入动态 → 综合，出现 `动态哨兵（综合）：挂上滚动宿主`；
  - 14:15:17 `REACTOR | renders=4 elements=39 top=VideoCardBody:3,MomentWaterfall:1`；
  - 14:15:21 仍在渲染 `MomentWaterfall`；
  - 14:15:26 左右崩溃，之后无应用日志。
- `dotnet-dump analyze` 托管栈：
  - 主线程停在 `Microsoft.UI.Xaml.Application.Start` / `Program.Main`；
  - 终结器线程停在 `WinRT.ObjectReferenceWithContext.Release()` / `IObjectReference.Finalize()`；
  - 没有落在业务 C# 栈上，属于 WinRT/XAML 原生 stowed exception 方向。

#### 已做的修复/推测

- `MomentWaterfall` 之前存在 **hook 顺序问题**：`UseMemo` / `UseEffect` 放在 `if (items.Count == 0) return` 之后；动态页首次加载或刷新时 `Items` 从空变非空，hook 数量变化，Reactor 在 XAML 回调里抛异常的概率很高，可能表现为 `CoreMessagingXP` 原生崩溃。
- `7d9036d` / `4535608` 已把 hook 全部移到提前 return 之前，并改为单宿主同步列。
- 另外移除了 `AiMarqueeBorder` 的 Composition 资源创建/释放路径（原来会创建 `VisualSurface`、`GaussianBlurEffect` 等），降低原生崩溃面。
- 目前新一轮运行/浏览未见新的 `CoreMessagingXP` 崩溃日志；但用户报告的是“偶现”，**需要继续观察**，不能宣布彻底根治。

#### 若再复现的排查顺序

1. 先看 `%LOCALAPPDATA%\CrashDumps` 新 dump 和 Application Event Log 的时间、模块、异常码；
2. 看 `%LOCALAPPDATA%\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger\log-YYYY-MM-DD.txt` 最后 30 行及 `REACTOR | renders=...`；
3. 检查是否有 `Layout cycle detected`、`Application.UnhandledException`、`TaskScheduler.UnobservedTaskException` 日志；
4. 可临时设置 `BILICOPILOT_DISABLE_XAML_OPTIONAL_CHANGES=1` 或逐个关闭 `XamlOptionalChanges` 4 项做对照：
   - `DefaultStyleOptimizations` `60995620`
   - `OptimizeApplyStyles` `61697456`
   - `DeferContextFlyoutInit` `61098986`
   - `IconNoGridOptimization` `61276805`
5. 仍复现则把 dump 用 WinDbg/cdb 的 `!analyze -v` 或 `dotnet-dump` 进一步看 stowed exception，并记录复现操作（进入动态页 / 下拉刷新 / 滑动加载）。

### 3.5 AI 观看完成度反馈（`5988208`，最新功能）

#### 用户要求

- 在 AI 判断依据中加入用户实际观看时长与总时长、比值；
- 完成度高 → 视频信息回传 AI，调整推荐倾向；
- 完成度低 → 回传 AI，倾向于屏蔽同类，且有置信度限制；
- 提供开关和可调设置。

#### 当前实现

- `src/Desktop/BiliCopilot.UI.Models/PlaybackWatchTracker.cs`
  - 新增 `WatchedSeconds` 属性；
  - 新增累计逻辑保持：忽略暂停/缓冲/拖动，只累计连续实际播放。
- `PlayerViewModel`：
  - 原来 `TrackWatchedVideo()` 在 `_watchRecorded` 为 true 后直接 return，导致观看超过 60 秒后不再累计；
  - 已改为继续调用 `_watchTracker.Observe(...)`，只把“标记已看过”控制为一次；
  - 新增 `FlushAiWatchFeedback(reason)`：
    - 仅在 `BiliMediaType.Video`、非私密、`snapshot.Video` 有效、`watched > 0`、`duration > 0` 时调用；
    - `watched = _watchTracker.WatchedSeconds`；
    - `duration = Player.Duration` 优先，否则 `video.Duration`；
    - 调用 `AiWatchFeedbackService.Evaluate(...)`。
  - 触发点：
    - `InitializeCoreAsync` 开头，切换媒体且 `GetSnapshotMediaId` 不同时 flush；
    - `MarkPlaybackEnded()` 播到片尾时 flush；
    - `Dispose()` 开头 flush。
  - 同视频短时间重复触发在服务层去重，不重复提交。

- `src/Desktop/BiliCopilot.UI/Services/AiWatchFeedbackService.cs`（新文件）
  - `IsEnabled = AiWatchFeedbackEnabled && AiInterestAnalyzer.IsConfigured && (AiInterestAnalyzer.IsEnabled || AiVideoFilterService.IsEnabled)`；
  - `HighRatio` 默认 `0.80`，范围 `0.50~1.00`；
  - `LowRatio` 默认 `0.20`，范围 `0.05~0.50`，且强制低于高阈值；
  - `MinSeconds` 默认 `20`，范围 `0~300`，实际观看不足不反馈；
  - 判定：
    - `ratio >= HighRatio` → `interested=true`；
    - `ratio <= LowRatio` → `interested=false`；
    - 中间不动；
  - 15 分钟内同 ID 且比例差异 <0.25 去重；
  - 记录日志：`观看完成度反馈：正面/负面 id=... watched=...s duration=...s ratio=... trigger=...`；
  - 异步调用 `AiInterestRecommendationService.SubmitWatchFeedbackAsync(...)`。

- `AiInterestRecommendationService.cs`
  - `FeedbackEntry` 新增末尾可选字段 `Origin = "explicit"`；JSON 读写 `origin`，旧文件默认 explicit；
  - `FindPreference` 只把 `Origin=="explicit"` 的反馈当作硬偏好：
    - 自动观看反馈不会直接把同一视频硬屏蔽/硬放行；
    - 低完成度仍通过正面/负面画像影响 AI 排序，通过 `GetFilterFeedback()` 进入 AI 视频过滤提示词；
    - 同类过滤继续受 `AiVideoFilterConfidenceThreshold` 置信度阈值约束。
  - `SaveFeedback(..., origin, contextOverride)`：
    - 如果已有用户手动 explicit 反馈，不被 watch 反馈覆盖；
    - watch 的 Context 为：`观看完成度 85%：实际观看 510 秒 / 总时长 600 秒 · 原 DescribeVideo 信息`（Compact 到 320 字符）；
  - `SubmitFeedbackAsync(video, interested, origin, watchedSeconds, durationSeconds)`：
    - watch 分支 evidence 增加实际观看秒数、总时长、完成度百分比；
    - 高完成度提示“推断有兴趣”；低完成度提示“推断缺乏兴趣，归纳过滤特征，不要仅凭作者/单一标签/时长下结论”；
    - 提示词区分 active feedback 与 watch feedback；
  - `SubmitWatchFeedbackAsync(...)` 为新入口；
  - `BuildProfile` 的正负反馈标题改为正面/负面反馈，并带上观看完成度语境；
  - `GetFilterFeedback` 仍用于 AI 视频过滤，watch 负面反馈会进入 `manualFeedback`，AI 自动过滤时仍按 threshold 判定。

- 设置：
  - `SettingNames` 新增：`AiWatchFeedbackEnabled`、`AiWatchFeedbackHighRatio`、`AiWatchFeedbackLowRatio`、`AiWatchFeedbackMinSeconds`；
  - `SettingsPageViewModel.AiFilters.cs` 新增可观察属性、加载、写回逻辑；
  - `Reactor/SettingsCards.cs` 的 `AiAdPage` 新增：
    - Toggle「按实际观看时长调整 AI 兴趣」
    - Card「高完成度阈值」`NumberBox` 0.5~1.0，默认 0.8
    - Card「低完成度阈值」`NumberBox` 0.05~0.5，默认 0.2
    - Card「最少实际观看秒数」`NumberBox` 0~300，默认 20
  - UI 文案说明低完成度过滤仍受 AI 判定置信度阈值限制；置信度限制沿用 `AiVideoFilterConfidenceThreshold`（设置 → AI 功能 → 视频/动态/文章推荐过滤里的「AI 判定置信度阈值」）。

#### 验证状态（重要：尚未完整验证）

- 构建 `0 error`；app 已注册启动。
- **尚未做真实播放的高/低完成度端到端验证**：
  - 没有实际播放一个视频并等待/关闭后确认 `观看完成度反馈` 日志；
  - 没有确认 `ai-interest-feedback.json` 里出现 `origin:"watch"`；
  - 没有确认 AI 请求体里包含观看完成度文本；
  - 没有确认低完成度反馈在 AI 视频过滤里按置信度阈值生效；
  - 没有 UIA 完整走到新设置卡片（设置页 UIA 元素在屏幕外时取 BoundingRectangle 会得到 NaN，需要滚动或键盘导航）。
- 接手 agent 应优先做上述验证，或让用户试播后看日志。

---

## 4. 未验证 / 仍存在的问题 / 风险清单

### P0/P1

1. **观看完成度反馈未做端到端实测**
   - 需要播放 > MinSeconds 的视频，并在结束/切换/关闭时验证日志、feedback JSON、AI 请求内容；
   - 特别要测：
     - 完成度 ≥ 0.8（高反馈）；
     - 完成度 ≤ 0.2 且观看 ≥ 20s（低反馈）；
     - 中间区间不反馈；
     - 手动 explicit 反馈不被 watch 覆盖；
     - 同一视频重复触发去重；
     - 私密/直播/PGC/短于 MinSeconds 跳过；
     - 视频总时长未知（Duration=0）跳过；
     - 自动过滤置信度阈值是否真的约束低完成度同类屏蔽。

2. **AI 动态过滤删除后整列空白的真实过滤路径未复测**
   - 新算法已解决“分列/同步”的结构问题，并在三列布局看到正常结果；
   - 但测试会话没有触发实际 `AI 推荐过滤：本次隐藏 N 个视频`，因此需要开启 AI 视频过滤并确认有命中后再看三列重排。
   - 若仍有空列，重点看 `MomentWaterfall.SyncColumns` / `_columnsGrid` 是否在 Reactor 卸载挂载时被清空，以及 `MomentUperSectionViewModel.FilterAddedMomentsAsync` 的 `Items` 删除顺序。

3. **偶现闪退未彻底根治**
   - 已修条件 hook（`MomentWaterfall`）并去掉 Composition glow；
   - 但历史崩因还包含 `Microsoft.UI.Xaml.Controls.dll c0000005`，不排除 WinAppSDK 2.7.1-experimental / XamlOptionalChanges / 其他 XAML 组件问题；
   - 继续监控 `%LOCALAPPDATA%\CrashDumps` 与 Application Event Log。

4. **AI 推荐边框动画受 ReducedMotion 限制**
   - 当前环境 `ReducedMotion=true`，边框只显示静态渐变，不流动；
   - 需要确认是系统设置还是 `SystemAccessibilityStore` 误报；若是后者修 accessibility store，否则与用户确认是否绕开系统动画偏好。
   - `Grid.BorderBrush` + 显式 Border 兜底都要保留；不要只留 Grid.BorderBrush。

5. **`Grid.BorderBrush` 单独路径不可靠**
   - 已实测回退到 `11786b8` 的旧 `AiMarqueeBorder` 后，仅 Grid.BorderBrush 不能稳定显示；
   - 当前代码保留 Grid.BorderBrush 作为主描边，同时用 `_strokeBorder` 兜底。用户要求“继续用 Grid.BorderBrush”已满足，但若后续有人清理 `_strokeBorder` 会复发。

6. **AI 推荐边框在其他卡片模板和滚动复用下的验证不完整**
   - `965f5b6` 只在热门页「推荐视频」区看到 3 个 promoted 卡片全部出现边框；
   - 还需要验证：
     - 热门页「热门」区（`HotVideoCardStyle`）；
     - 搜索页（`SearchVideoCardStyle`）；
     - 播放页相关推荐/结束页（`PlayerRecommendVideoCardStyle`）；
     - 上下滚动触发容器复用后，原来推荐卡的边框不会残留到非推荐卡、非推荐卡变成推荐后也能立即出边框；
     - 取消/重新排序及 AI 推荐状态从 true 变 false 时，边框正确消失。
   - 如果某模板仍失败，优先查 `VideoCardControl.GetTemplateChild("AiMarquee")` 是否拿到控件、`OnViewModelPropertyChanged` 是否被订阅，而不是再改 `AiMarqueeBorder` 的绘制。

### P2

- `AiInterestRecommendationService` 里 `AiInterestAnalyzer` 的“历史样本”路径（`InterestSample`）没有单独加入观看完成度字段；当前观看完成度只通过 watch feedback 进入 AI profile/filter feedback。用户若要求历史分析也逐条带观看比例，需要再扩展 `InterestSample`/历史查询。
- PGC 剧集、番剧、直播不参与观看完成度反馈（当前仅 `BiliMediaType.Video`）；用户若要求番剧/课程也支持，需要扩展 `MediaSnapshot` 的 `Episode`/剧集元数据转 `VideoInformation` 或给反馈服务加 Episode 版本。
- `AiVideoFilterService` 的过滤置信度沿用现有 `AiVideoFilterConfidenceThreshold`，没有单独的“观看完成度负反馈置信度”设置；若用户希望低完成度过滤有独立阈值，需要新增设置并传递到 `FilterAsync`。
- 新增设置卡片放在 `AiAdPage`（AI 功能）；实际设置页入口可能被折叠/在下方，UIA 验证时需要先滚动设置侧栏到“AI 功能”。
- `tests/` 未全量跑；已知 `BiliCopilot.MpvCacheOptions.Tests` 曾因 `RecordingMpvPropertyBridge` 未实现 `IMpvPropertyBridge.TryGetString` 编译失败（既有问题）。
- 项目发布节奏：每 10 个提交才发布；不要因为一次修复立刻打 MSIX / 发 Release。
- 旧 `HANDOVER-WinAppSDK-2.7.1-审计与转手.md` 中未完成的 WinAppSDK 审计项仍在（XamlOptionalChanges 关闭语义/Lock、Window.PlacementId 双重恢复、ScrollView 视觉回归、VideoScaler 真机探针、make-msix 未实测、kernel 2.6.5/2.7.1 混用等）。

---

## 5. 关键文件索引

| 用途 | 路径 |
|---|---|
| AI 推荐边框控件 | `src/Desktop/BiliCopilot.UI/Controls/Components/AiMarqueeBorder.cs` |
| 视频卡 Reactor/边框挂载 | `src/Desktop/BiliCopilot.UI/Reactor/VideoCardBody.cs` |
| 视频卡模板与 XAML 边框同步 | `src/Desktop/BiliCopilot.UI/Controls/Components/VideoCardControl/VideoCardControl.xaml`、`VideoCardControl.cs` |
| 热门页 rerank / AI 推荐刷新 | `src/Desktop/BiliCopilot.UI/ViewModels/View/PopularPageViewModel/PopularPageViewModel.Requests.cs` |
| 动态瀑布流 | `src/Desktop/BiliCopilot.UI/Reactor/MomentWaterfall.cs` |
| 综合动态 VM / 过滤 | `src/Desktop/BiliCopilot.UI/ViewModels/Items/MomentUperSectionViewModel/MomentUperSectionViewModel.cs` |
| 视频动态 VM / 过滤 | `src/Desktop/BiliCopilot.UI/ViewModels/Components/VideoMomentSectionDetailViewModel/VideoMomentSectionDetailViewModel.cs` |
| AI 兴趣/反馈服务 | `src/Desktop/BiliCopilot.UI/Services/AiInterestRecommendationService.cs` |
| 观看完成度反馈服务 | `src/Desktop/BiliCopilot.UI/Services/AiWatchFeedbackService.cs` |
| AI 视频过滤 | `src/Desktop/BiliCopilot.UI/Services/AiVideoFilterService.cs` |
| 实际观看时间累计 | `src/Desktop/BiliCopilot.UI.Models/PlaybackWatchTracker.cs` |
| 播放器追踪/触发 | `src/Desktop/BiliCopilot.UI/ViewModels/Core/PlayerViewModel/PlayerViewModel.Methods.cs`、`PlayerViewModel.cs`、`PlayerViewModel.EndScreen.cs` |
| 设置模型 | `src/Desktop/BiliCopilot.UI/ViewModels/View/SettingsPageViewModel/SettingsPageViewModel.AiFilters.cs` |
| 设置卡片 UI | `src/Desktop/BiliCopilot.UI/Reactor/SettingsCards.cs` |
| 设置键 | `src/Desktop/BiliCopilot.UI.Models/Constants/SettingNames.cs` |
| 应用日志 | `%LOCALAPPDATA%\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger\log-YYYY-MM-DD.txt` |
| 启动追踪 | `src\_build\x64\Debug\BiliCopilot.UI\bin\startup-trace\startup-*.log` |
| 崩溃 dump | `%LOCALAPPDATA%\CrashDumps\BiliCopilot.UI.exe.*.dmp` |

---

## 6. 接手建议（按优先级）

1. **先验证观看完成度反馈端到端**
   - 启动 app，进入设置确认 4 个新设置控件存在且可改；
   - 播一个 >20s 的视频，分别测看完/快速关掉/中途切走；
   - 看日志 `观看完成度反馈`、`ai-interest-feedback.json` 的 `origin:"watch"`、AI 请求 `观看完成度` 文本；
   - 再验证低完成度反馈下 AI 视频过滤是否受 `AiVideoFilterConfidenceThreshold` 限制。

2. **复测 AI 动态过滤**
   - 打开 AI 视频过滤并确认真实屏蔽命中；
   - 看综合动态三列是否没有整列空白，滑动加载更多是否正常；
   - 若仍空列，检查 `MomentWaterfall.SyncColumns` 的 `_columnsGrid` 生命周期和 `UseEffect` 触发时机。

3. **验证 AI 推荐边框与动画**
   - 热门页等待 AI rerank 完成，确认 `流行视频 AI 推荐状态已刷新` 和卡片边框；
   - 分别验证热门页「推荐视频」「热门」、搜索页、播放页相关推荐的边框；
   - 滚动列表触发容器复用后确认边框不残留、不丢失，推荐状态 false 时边框消失；
   - 检查 `ReducedMotion` 来源，决定是否需要修 `SystemAccessibilityStore`；
   - 保持 `Grid.BorderBrush` + `_strokeBorder` 兜底，保留 `VideoCardBody` 固定两层结构和 XAML 模板 `AiMarquee` 代码同步。

4. **继续观察闪退**
   - 记录新 dump 与事件日志；若复现，比较是否在 `MomentWaterfall` / Reactor / XamlOptionalChanges；
   - 必要时用环境变量做 A/B 排查。

5. **遵守构建与发布约定**
   - 单工程、无 `-p:Platform=x64`、带 `SolutionDir`；
   - 只 loose 注册，不发 Release；等累计 10 个提交再走发布节奏。

---

## 7. 一句话交接

当前 `master`（`965f5b6`）已包含：热门页 AI 推荐边框时序修复与双保险绘制、Reactor 固定两层封面覆盖层 + XAML 模板代码后置状态同步（解决“部分 AI 推荐卡片不稳定出边框”）、综合动态瀑布流单宿主重排+高度均衡、AI 过滤空列/hook 顺序修复、闪退日志与 dump 初步定位，以及按实际观看完成度回传 AI 正负反馈和设置项。**最需要接手 agent 做的是：验证热门/搜索/播放页各卡片模板及滚动复用下的边框稳定性；对观看完成度反馈做真实播放验证；在真实 AI 过滤命中场景复测动态三列；闪退和 ReducedMotion 动画继续观察。**
