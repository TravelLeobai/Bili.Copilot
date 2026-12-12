# 待验队列（七项，一次干净实例可全跑完）

前置（必须全部满足，否则数据作废）：
1. `Get-Process BiliCopilot.UI` → **0 个**（有就先按 pid 关掉，别按名 Kill）；
2. 包只有 `Richasy.BiliCopilot.Dev 1.28.0.0`（`Get-AppxPackage Richasy.BiliCopilot*`）；
3. 启动后立刻核对三对齐：包版本 / 进程 `StartTime` / 日志最后一条 `App version: 1.28.0.0`；
4. 环境变量一律**用户级**（`[Environment]::SetEnvironmentVariable(...,'User')`），进程级对 AppX 无效；
5. 日志路径：`%LOCALAPPDATA%\Packages\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46\LocalState\Logger\log-2026-12-13.txt`；
6. **每批动作前重读** `GetWindowRect`——窗口会自己移动，别沿用旧坐标。

---

## 1. 属性浮层（最快，一次点击定论）
- 打开任意视频 → 画面中央右键 → 点「属性」；
- 判读：
  - 日志出现 `属性浮层：命令已执行，IsStatisticsVisible=True` + 浮层出现 → **PASS**；
  - 有日志但浮层不见 → 查 `StatisticsTransform` 是否被推到区外（`PlayerOverlay.xaml.cs:641-644` 的 `Math.Clamp`）；
  - **无日志** → 命令没执行，查 `PlayerInteractivePanel` 的 `ViewModel` 时序（`PlayerOverlay.xaml.cs:143` 注释已提示）。

## 2. 灯箱（t109）
动态页点图 / 评论点图 → 判据：铺满窗口（不是 548 宽）→ ←/→ 连切 5 张不白屏 → 4x 平移 / 1x 回中 → Esc 后焦点回原卡 → 保存落盘能打开。
已知边界：文章 WebView2 内点图不归本项。

## 3. 后台通知开关（t92④）
设置页 → 展开「通知设置」→ 在整页按该 expander 的 **Y±200 带**找名字含「后台通知 / 关闭应用后」的 Toggle → 用 `TogglePattern.Toggle()`（**不要坐标点击**，实测三次点不动）→ 开→关→开。
判据：日志顺序 `BgNotify | registered` → `unregistered` → `registered`。

## 4. 多选批量
列表页进多选模式 → 选 3 项 → 批量操作一次 → 判据：操作后选择态清空、无重复请求、失败项有提示。

## 5. 空降节点 v2
播放带 OP/ED 的视频 → 看空降按钮是否出现且位置正确 → 点击后跳转误差 < 2 秒。

## 6. 图片闸门「该出的还得出」
动态页滚 10 屏 → 逐屏截图。
判据：图片正常显示（**不能靠"失败条数为 0"证明**——那也可能是全都没加载）；同时 `Failed to load image from` ≤ 唯一 URL 数 × 2。

## 7. 互动弹幕渲染 2/3
`BV1pAyczKEz7`（`cid=44386815006`）→ seek 到 **53 秒** → 判据：卡片有选项文字 + 17/12 票数 → 点卡片区仍能暂停/播放。

---

## 收尾
每项写完 PASS / FAIL / **无法判定** 三态之一；「无法判定」必须写清卡在哪一步（坐标没命中 / 控件不在可达树 / 实例被抢），**不许写成"部分覆盖"**。
