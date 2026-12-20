# Reactor 能力落点审计：Win2D 画布族（preview.17）

> 日期：2026-12-20。范围：`Microsoft.UI.Reactor` / `Microsoft.UI.Reactor.Advanced` 0.1.0-preview.17。
> 结论先行：**Win2DVirtualCanvas、UseDrawState、UseDrawCommand 本轮没有代码落点**，原因在下；不硬造页面。

## 1. 本仓库现有的 Win2D 用法（全量 grep 结果）

| 位置 | 类型 | 性质 |
|---|---|---|
| `Controls/Danmaku/DanmakuCanvasBody.cs` | `Win2DAnimatedCanvas` | 逐帧动画画布（弹幕），60fps 游戏循环 |
| `Controls/Danmaku/NativeDanmakuCanvas.cs` | `CanvasAnimatedControl`（旧路径）/ 接收 Reactor 路径的同一控件 | 弹幕精灵批量绘制 |
| `Controls/BasicCoverImage.cs`、`Controls/BlurCoverImage.cs` | `CanvasImageSource` / `CanvasBitmap` / `CanvasEffect` | Offscreen 图片解码与模糊，**不是画布控件** |
| `Controls/Comment/CommentVotePie.xaml`、`Controls/Core/DanmakuDensityTrackBar.xaml`、`Controls/Player/LiveDanmakuOverlay.xaml` | XAML `Canvas` 面板（`Children` 里放 Shape） | 保留 UI 元素布局，**不是 Win2D 画布** |

`CanvasControl`（manual，需要 `Invalidate()` 才重绘）与 `CanvasVirtualControl` 在仓库里**一处都没有**。
`Win2DCanvas(...)`、`Win2DVirtualCanvas(...)` 两个工厂也未被调用。

## 2. 为什么不在本轮落地

### 2.1 UseDrawState / UseDrawCommand

- 这两个 hook 的消费方是 **manual `Win2DCanvas`**（`UseDrawCommand` 产出的
  `Action<CanvasDrawingSession, CanvasDrawEventArgs>` 只能喂给 `Win2DCanvas` 的 `onDraw`）。
- 仓库唯一的 Reactor 画布是 `Win2DAnimatedCanvas`（弹幕）。动画画布的绘制回调签名是
  `CanvasAnimatedDrawEventArgs`，与 `UseDrawCommand` 的委托类型不兼容；强行套只会编译不过。
- 弹幕画布明确**不能**改成 `UseDrawState` / `UseCanvasResources`：`UseDrawState<T>`（`T : IDisposable`）和
  `UseCanvasResources` 都在卸载时 `Dispose` 其对象，而这里传进去的是 `NativeDanmakuCanvas` 实例，
  它在整个播放面板生命周期里存活并持有图集/精灵资源；换成 hook 托管会在组件重挂时把内核 Dispose 掉、丢图集。
  （见 `Controls/Danmaku/NativeDanmakuCanvas.cs` 的 Reactor 画布接入注释。）
- 为了用这两个 hook 临时造一个 manual 画布页面（比如把 `CommentVotePie` 的扇形图或
  `DanmakuDensityTrackBar` 的密度条改画到 Win2D 上）属于重写成熟 XAML 控件，收益只有「用上新 API」，
  与项目「成熟 XAML 控件保留、不为纯 Reactor 重写」的约定冲突，不做。

**重新评估条件**：出现真正需要立即模式绘制的 manual 画布（大图缩放平移、波形/进度条自绘、粒子等）时，
再以「`ctx.UseDrawState<T>(() => new T())` 持有帧状态 + `ctx.UseDrawCommand(state, draw, deps)` 产出绘制委托 +
`Win2DCanvas(draw, redrawKey)`」的组合接入；`UseDrawState` 的 `T` 必须只放可安全 Dispose 的帧状态（缓冲、
几何体等），不能放 ViewModel 或持有其他资源的宿主对象。

### 2.2 Win2DVirtualCanvas

- `Win2DVirtualCanvas(onRegionDraw, contentSize)` 面向「逻辑内容远大于视口、按失效区域分块重绘」的
  单一巨大表面（超大画布、海量节点图、地图式内容）。
- 仓库里看起来像候选的三处都不是这种表面：
  - `Reactor/MomentWaterfall.cs`：瀑布流是 XAML 卡片（`VideoCardControl` 等成熟控件）按列摆放，
    不是一块画布；改成 Win2D 自绘等于把卡片控件全部重写，还要重做点击/无障碍/图片解码。
  - `Reactor/CommentPanel.cs` / `DanmakuPanel.cs`：`VirtualList` 逐项卡片，已有回收与 `Memo(key, factory)`，
    条目高度由 XAML 控件决定，没有「大画布」语义。
  - `Controls/Components/TimelineControl.xaml`：只是日期分组标题（TextBlock + InfoBadge），不是时间线画布。
- 结论：没有满足「大逻辑画布 + 分块重绘」的现有表面，按任务要求不硬凑，记此说明。

**重新评估条件**：出现单画布逻辑尺寸超过视口数倍、且内容可由 `(ds, Rect)` 分块绘制的界面
（例如播放器的逐帧缩略图时间轴、大型分布图/热力图）时再引入；
注意其 `InvalidateRegions` 是命令属性（变更时要传**新**列表实例），绘制回调在 Win2D 线程，不能碰 XAML 控件。

## 3. 本轮已落地的 Reactor 能力（供对照）

- `Reactor/SettingsShell.cs`：侧栏导航项与首页分类卡片改用 `UseMemoCellsByKey`，
  key 取业务键，选中态/主题色参与依赖；搜索框每按键重渲染时不再重建这 40 个左右的元素。
- `Reactor/VideoChapterPanel.cs`：章节列表由逐项 `Memo((item, colorScheme), ...)` 改为
  `this.UseMemoCellsByKey(viewModel.Items, chapter => chapter.Index, builder, colorScheme)`。
