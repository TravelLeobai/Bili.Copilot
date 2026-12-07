# UI 设计参考：Tobia Donadon · Construct / App Designer

> 参考源：<https://www.tobiadonadon.com/projects/construct/material/skills/app-designer>
> 同源方法论（Art Director）：<https://tobiadonadon.com/projects/construct/material/skills/art-director>
> 适用本仓：Bili.Copilot（WinUI 3 + Reactor + 原版 XAML 混合）。**保留 WinUI 原生风味**是硬约束，
> 下面每条都写了「怎么落到 WinUI」，没写的做法一律不采纳。

## 一、这套方法到底说了什么

原文是给 iPhone App 的设计流程，核心只有四条，去掉手机语境后与平台无关：

1. **先有概念，不是先挑主题。**
   「每个 App 都始于一件真实的东西：一条跑道、一个入睡的村庄、一张剪纸。」那一个念头决定字体、颜色、动效。
   翻成我们的话：一个页面先回答「这页是干什么的、用户在这一页只做哪件事」，再决定用卡片还是列表。

2. **先做三个方向，再定一个。**
   不允许默认交出第一个想法。

3. **自己检查自己的产出。**
   每屏渲染出来，按「AI 设计特征」清单扫一遍，再打分。判断标准是**看得出有没有被决定过**，不是好不好看。

4. **Art Director 那套具体主张**（这是可以直接抄的部分）：
   - 字号要有**真实对比**，不是四个只差一档的尺寸堆在一起；
   - 大字号要**更轻更紧**（display type 越大越轻、字距越收），才像画出来的而不像打出来的；
   - 网格靠**细线**撑住，而不是让一堆卡片浮在阴影上；
   - **一个强调色**，用得够狠才有意义，不要五个颜色都客客气气；
   - 动效是**整页选一个量级**，不是每段各加一个效果；
   - 每页**一个签名动作**，其余保持静止；
   - **关掉动画后这页仍然成立**——只有动着才成立，就是没做完。

## 二、落到 WinUI 3 的硬规则

| 主张 | WinUI 3 的做法 | 禁止 |
|---|---|---|
| 一个强调色 | 只用 `AccentTextFillColorPrimaryBrush` / `SystemAccentColor` 系；选中态用 2px 描边或指示条 | 自造品牌色、给每个分区换个色 |
| 细线撑网格 | `DividerStrokeColorDefaultBrush` + 1px `Rectangle`/`Border`；列表行用分隔线而不是每行一张卡 | 每行卡片 + `CardBackgroundFillColorDefault*` 叠阴影 |
| 字号有对比 | 跟 Fluent 字阶：页面标题 18 SemiBold、区块标题 14 SemiBold、正文 14、说明 12；**同一层级的标题全站必须同号** | 同一位置一会儿 14 一会儿 18；自己造 15/16/17 |
| 大字号更轻更紧 | 18 以上才允许 SemiBold，20 以上考虑 `CharacterSpacing="-10"` | 大标题用 Bold/Black 又不收字距 |
| 圆角一致 | `ControlCornerRadius` / `OverlayCornerRadius` 主题资源 | 手写 4/6/8 混用 |
| 材质克制 | 窗口背景 `MicaBackdrop`，浮层用 `AcrylicBackgroundFillColorBaseBrush` | 自造半透明「玻璃」叠在内容上 |
| 动效一个量级 | 只用 `ThemeTransition`（`RepositionThemeTransition` / `AddDeleteThemeTransition`）；时长 150–250ms | 每处各写一个 Storyboard；超过 300ms 的入场 |
| 关掉动画仍成立 | 动效只做「状态变化的顺滑」，不承载信息；检查 `UISettings.AnimationsEnabled == false` 时布局不塌 | 靠动画揭示内容、靠动画表达层级 |
| 每页一个签名动作 | 例如：播放器返回键的 Back 动画、收藏按钮的勾选动画。**一页只留一个** | 一页里五处都在动 |

## 三、本仓已经定死、不要再动的

- 页面标题（收藏 / 历史 / 稍后再看 / 动态 / 直播）统一 **18 / SemiBold**，padding 与顶栏一致（提交 `a61e200`）。
- 侧栏选中态：2px 描边 + 背景色区分，**不用左侧小色条**（与系统导航冲突）。
- 列表行高 40（侧栏）、卡片圆角取 `ControlCornerRadius`。
- 选中态的**唯一真相在 ViewModel**，控件只做同步（提交 `3e2a38d`）。这条是正确性规则，不是风格规则。

## 四、定稿前的自检清单

写完一页，逐条过，任何一条「否」就返工：

1. 这页只做一件事吗？用户第一眼知道该点哪里吗？
2. 标题字号与全站同级标题一致吗？
3. 有没有出现「每行一张卡 + 阴影」的默认 AI 排版？能不能换成细线分隔？
4. 强调色只出现在该出现的地方吗（选中、主操作）？
5. 关掉系统动画，这页还看得懂吗？
6. 一页里超过一个「会动的签名动作」吗？
7. 键盘能走完这页的主要操作吗（Tab 顺序、Enter 激活）？

## 五、这套东西**不适用**的地方

- 播放器控制层、弹幕层：信息密度由视频本身决定，硬套大留白只会让人找不到按钮。
- 设置页的表单控件：跟随 WinUI 设置页的既有样式，不为了「设计感」重排。
- 任何需要与系统控件（`SelectorBar`、`ComboBox`、`ToggleSwitch`）保持一致的交互：**平台原生优先于风格主张**。