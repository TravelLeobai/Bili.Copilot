# 转手文档：播放器右键菜单改版

日期：2026-12-29
仓库：`E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`
分支：`master`，远程 `github` = `https://github.com/TravelLeobai/Bili.Copilot.git`
最新已推送提交：`6829dd9`（菜单图标改用 ThemedIcon Layered 分层着色）
当前还有未提交改动：`PlayerInteractivePanel.xaml`、`PlayerInteractivePanel.ContextMenu.cs`（薄亚克力背景与尺寸间距调整，见文末“未提交状态”）

---

## 1. 这段时间做了什么

把播放器右键菜单从原来的 `MenuFlyout` 重写成自定义 `Flyout`，因为 `MenuFlyoutItem.Icon` 只能接收 `IconElement`，放不下 DevWinUI 的 `ThemedIcon` 和左侧选中条。

已实现内容：

- 自定义 `Flyout` + `ScrollViewer` + `StackPanel`（`ContextMenuPanel`），`OnFlyoutOpened` 时按当前状态重建菜单。
- 顶部 quickactionbar：左对齐紧凑排布，四项「重载 / 截图 / 发送弹幕 / 属性」。
- 字幕设置、弹幕设置相邻放在快捷栏下方，均为子菜单：
  - 字幕设置：新建 `SubtitleSettingsPanel.xaml/.cs`，复用原有 TeachingTip 里的字幕开关、位置、字号、字体、延迟设置。
  - 弹幕设置：复用已有 `DanmakuDisplayOptions`，放进嵌套 Flyout。
- 空降行为：子菜单提供「自动跳过 / 只提示不自动跳 / 关闭空降助手」，读写 `EnableSponsorBlock`、`SponsorBlockManualMode`。
- 移除了播放器右上角的旧 `AdSkipIndicatorControl` 入口。
- CDN 合并进「CDN 优选」子菜单：
  - CDN 优选开关
  - 换一个 CDN 节点
  - 视频 PCDN（`CurrentVideoCdnSummary`）/ 音频 PCDN（`CurrentAudioCdnSummary`）两行信息
- AI 跳过、帧插值保留子菜单。
- 着色器子菜单去掉了多余的 Wand 图标。
- NVIDIA 超分辨率与 RTX Video HDR 合并到「NVIDIA 画质增强」子菜单。
- 新增 `ElasticPill` 选中指示条，带弹性动画；按用户要求只出现在子菜单里，不在主菜单出现。
- 菜单图标改用 `DevWinUI.ThemedIcon`；按用户指定的参数改成 Layered：
  - `IsToggled = true`
  - `IconColorType = Normal`
  - `IconType = Layered`
  - 每个图标 3 层：`Base` 主体路径 + `Accent` 小圆徽标 + `AccentContrast` 徽标高光
  - ThemedIcon 按 24px 出图，再包 `Viewbox` 缩到 20/16/14/12px，避免 24px 路径在 16px 画布上被裁切。
- 右键菜单位置：`ShowAt` 使用 `FlyoutPlacementMode.BottomEdgeAlignedLeft`，左上角贴鼠标指针右下展开；靠近窗口边缘时由 Flyout 边界约束翻转/夹回。
- 最新一次未提交调整：尝试薄亚克力背景（`AcrylicBrush`，`TintOpacity=0.22`）、行高 32、菜单字号 14、快捷栏字号 13、子菜单最小宽度 240、间距收紧。

---

## 2. 关键文件

| 文件 | 作用 |
| --- | --- |
| `src/Desktop/BiliCopilot.UI/Controls/Core/PlayerInteractivePanel.xaml` | 菜单资源样式、`ContextMenuFlyout`、`ContextMenuPanel` |
| `src/Desktop/BiliCopilot.UI/Controls/Core/PlayerInteractivePanel.xaml.cs` | 指针交互、右键触发、`ShowAt` 位置 |
| `src/Desktop/BiliCopilot.UI/Controls/Core/PlayerInteractivePanel.ContextMenu.cs` | 菜单动态构建、子菜单、快捷栏、图标与 pill、Flyout 动作 |
| `src/Desktop/BiliCopilot.UI/Controls/ElasticPill.cs` | 左侧选中指示条与弹性动画 |
| `src/Desktop/BiliCopilot.UI/Controls/Core/PlayerMenuIcons.cs` | 菜单图标 24px 路径常量（部分从 Fluent UI 下载，部分手写） |
| `src/Desktop/BiliCopilot.UI/Controls/Player/SubtitleSettingsPanel.xaml/.cs` | 新的字幕设置面板 |
| `src/Desktop/BiliCopilot.UI/ViewModels/Core/PlayerViewModel/PlayerViewModel.CdnStatus.cs` | 拆分 `CurrentVideoCdnSummary` / `CurrentAudioCdnSummary` |
| `src/Desktop/BiliCopilot.UI/Controls/Core/PlayerOverlay.xaml/.cs` | 移除了右上角 `AdSkipIndicatorControl` 与 `GetAdSkipVisibility` |

最近提交：

```
6829dd9 菜单图标改用 ThemedIcon Layered 分层着色
faa8a4f 右键菜单改为在鼠标指针右下展开，边界自动调整
122d6a0 移除着色器子菜单内多余的图标
ee8c5cb 字幕设置改为子菜单并与弹幕设置相邻，属性移入快捷栏，移除右上角空降行为入口
6c7ef77 右键菜单快捷栏改为左对齐紧凑排布，修复 ThemedIcon 裁剪，CDN 信息合并进 CDN 优选子菜单
c859526 重构播放器右键菜单：ThemedIcon、CDN 分行、画质增强分组与 ElasticPill 状态条
```

---

## 3. 构建与启动

构建前先杀掉运行中的进程，并清掉可能占用中的 `resources.pri`（已知 PRI210 文件移动错误）：

```powershell
Get-Process | Where-Object { $_.ProcessName -like '*BiliCopilot*' } | Stop-Process -Force
$env:TEMP='E:\temp'; $env:TMP='E:\temp'
$pri='E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\_build\x64\Debug\BiliCopilot.UI\bin\resources.pri'
if (Test-Path $pri) { Rename-Item $pri "resources.pri.old-$(Get-Date -Format 'HHmmss')" -Force }
D:\dotnet\dotnet.exe build src\Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Debug -p:Platform=x64 `
  "-p:SolutionDir=E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src\" `
  -m:1 -nodeReuse:false -p:UseSharedCompilation=false
```

启动：

```powershell
[Environment]::SetEnvironmentVariable('BILICOPILOT_OPEN_BV','BV1zoSVzLE7b','User')
Start-Process 'shell:AppsFolder\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46!App'
```

日志：

```
%LOCALAPPDATA%\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger\log-YYYY-MM-DD.txt
```

推送用临时 `git-auth.cfg`（gh token），推完删除，不要提交。

---

## 4. 目前不满意 / 已知问题

1. **Layered 图标是“假的”多层**
   - 现在是在 Fluent 单层 outline 路径上叠了一个统一的 Accent 小圆点 + AccentContrast 高光点，不是 DevWinUI Gallery 里那种图标自带语义的多层路径。
   - 视觉上分层着色很弱，只是图标右下多了个小色点，和参考差很远。
   - 正确做法：能套用 DevWinUI 内置 `App.ThemedIcons.*` 样式就套用（`Refresh`、`Info` 等已有现成 layered 样式），其余图标需要找/画真正的多层路径，不能继续用统一小圆点糊弄。

2. **薄亚克力背景未最终确认**
   - 最新改动加了 `AcrylicBrush`（`TintColor=SystemChromeMediumColor`、`TintOpacity=0.22`）并给 FlyoutPresenter 设置 `Background`，构建通过了，但最后一次截图被别的窗口抢了前台，没有拿到有效画面。
   - WinUI 3 的 Flyout/Popup 里 `AcrylicBrush` 有已知限制；如果实际不模糊，需要改用 Flyout 的 `SystemBackdrop`（`DesktopAcrylicBackdrop`）或自定义 FlyoutPresenter 模板；再不行只能退化为半透明色。
   - 需要分别检查浅色/深色主题和视频画面上方的实际效果。

3. **排版尺寸没有完全对齐 Windows 原生右键菜单**
   - 最新未提交调整：行高 32、菜单字号 14、快捷栏字号 13、快捷图标 20 / 列表图标 16、子菜单最小宽度 240、`ContextMenuPanel Spacing=0`、分隔线 `6,4,6,4`。
   - 这些数值是估算的，没有和参考图逐像素比对；需要实测并继续微调：
     - 原生菜单宽约 280 DIP、行高约 32、顶栏高度约 50–54、图标 16、文字 14。
     - 当前主菜单 MinWidth 280、Top 快捷栏按钮 Width 62 × 4；可能需要改回 64 或调整间距。
   - 子菜单里没有图标的行仍保留 20px 图标列，会多出缩进；`CreateRow` 可改成无图标时把图标列宽度设为 0（目前没有做）。

4. **子菜单层级行为未完整手测**
   - 普通二级子菜单（弹幕设置、空降行为、CDN、着色器）看过截图，正常。
   - 三级子菜单（帧插值里的预处理/GPU/模型/倍数、NVIDIA 画质增强里的 VSR）没有稳定用真实鼠标完整点过；UIA 的 `Invoke` 有时会把 Flyout 关闭，不能作为可靠验证。
   - `AddSubmenuRow` 的 `Func<Flyout>` 重载忽略 `closeParent`，字幕/弹幕设置子菜单不会关主菜单；其余子菜单用 `CloseAll` 关闭父级。需要确认各层级关闭行为一致。

5. **遗留死代码 / 重复 UI**
   - `PlayerOverlay.xaml` 里旧的字幕设置 TeachingTip 和 `OnSubtitleSettingsRequested`、`OnSubtitleSettingItemClick` 仍在；右键快捷栏已不触发 `SubtitleSettingsRequested`，这段现在是死路径。
   - `AdSkipIndicatorControl.xaml/.cs` 文件还在，只是从 `PlayerOverlay.xaml` 移除了引用。
   - `PlayerMenuIcons.cs` 里 `Runtime`、`Swap`、`FastForward`、`Interpolate`、`Chevron`、`Music` 是手写路径，部分来源的 Fluent 图标名当时 404；这些路径比较粗糙。

6. **菜单键盘/无障碍未验证**
   - 自定义 Button 行基本支持 Tab/Enter，但没有按 `MenuFlyout` 的键盘行为专门处理；Escape、方向键、焦点恢复、读屏名称需要验证。

7. **右键位置边界处理依赖 Flyout 自动行为**
   - `BottomEdgeAlignedLeft` 在左上区域验证过：菜单从指针右下展开。
   - 在窗口中下部右键时会因为垂直空间不足翻到指针上方并夹到窗口顶边；这符合“超出边界自动调整”，但翻转位置是否自然还要继续看。

---

## 5. 建议的接手顺序

1. 先处理 **Layered 图标**：用 DevWinUI 内置 layered 样式替换能替换的图标；不能替换的设计真正三/四层路径，删掉统一的 Accent 小圆点方案。
2. 处理 **薄亚克力**：实测最新未提交样式；不行就尝试 `Flyout.SystemBackdrop = new DesktopAcrylicBackdrop()` 或自定义模板。
3. 对照 Windows 原生右键菜单逐项调 **字号/行高/图标/内边距/圆角/分隔线**，并补一张浅色、深色、视频背景上的对比截图。
4. 用真实鼠标完整走一遍所有子菜单，尤其是三级子菜单，修关闭和边界问题。
5. 清理死代码（旧字幕 TeachingTip、AdSkipIndicatorControl、SubtitleSettingsRequested）。
6. 补键盘/读屏检查。
7. 注意发布节奏：每 10 个提交才做 Release；平时只用 loose 注册验证，不打包 MSIX、不发布 release。

---

## 6. 未提交状态

执行 `git status --short` 当前为：

```
 M src/Desktop/BiliCopilot.UI/Controls/Core/PlayerInteractivePanel.ContextMenu.cs
 M src/Desktop/BiliCopilot.UI/Controls/Core/PlayerInteractivePanel.xaml
```

这两个文件是最近一次“薄亚克力 + 字号/图标/间距调整”，已经 `dotnet build` 成功（0 错误），但还没提交、还没完成有效截图验证。接手后先确认是否保留这些改动，再继续调。
