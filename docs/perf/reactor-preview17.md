# Microsoft.UI.Reactor 0.1.0-preview.17 能力盘点与避坑

> 依据：NuGet 缓存中的 `Reactor.dll`、`Reactor.xml` 与 `agentkit/reactor.api.txt`，不是猜的。
> 本仓库当前包版本见 `src/Directory.Packages.props`（`0.1.0-preview.17`）。

## 1. 本仓库已经用上的

- 组件：`Component` / `ReactiveComponentBase`、`Factories`（`VStack` / `HStack` / `Grid` / `Border` 等）
- 状态：`UseState`、`UseReducer`（`SearchBackgroundSettingsSection` 背景管理状态机、`Http3ExperimentCard` HTTP/3 探测与统计状态机）、`UseEffect`、`UseMemo`、`UseRef`
- 上下文：`Context<T>` + `.Provide(...)` + `UseContext`（`ReactorFontContext`：由 `SettingsShell`、`SettingsGroupHostComponent` 与 `AiBalanceCard` 提供；`AiUsageActivityCard`、`Http3ExperimentCard`、`QualityUnlockQuotaCard` 等后代共享读取。已修复 `ReactiveComponentBase.UseUiFonts()` 在已有外层 Provider 时仍重复订阅全局 `FontChanged` 的问题；`SettingsShell` 导航与首页卡片也改为通过 `ReactorFontSet` 随字体变更刷新；`VideoPlaylistPanel` 已接入 `UseUiFonts()`。注：播放页 8 个侧栏面板各自挂在独立 XAML `ReactorHostControl` 中，`PlayerShell` 外层 `Provide` 无法跨 XAML 宿主穿透，因此保持面板级订阅。）
- 订阅：`UsePropertySubscription` / `UseCollectionSubscription`（仓库自建基类）、`UseObservableProperty`、`UseCollection`
- 主题：`UseColorScheme`（`Http3ExperimentCard` 徽标与诊断行亮/暗主题自适应、`SettingsShell`）
- 列表：`UseMemoCellsByKey`（`SettingsShell` 导航与卡片）、`UseMemoCells`
- 原生互操作：`XamlHostElement`（91 处用法，保留成熟 XAML 控件）

## 2. preview.17 实际暴露、但本仓库此前未用/少用的高级能力

- **Context**：`Context<T>`（构造：`(defaultValue, name)`）、`Element.Provide(context, value)`、`UseContext<T>(context)`。
  值身份决定订阅者是否重渲染；每次 Render 直接 `new` 一个 record 会让所有消费者白重绘，需 `UseMemo` 稳定。
- **`UseReducer` 两套签名**：
  - `UseReducer<T>(initialValue, threadSafe=false)` → `(T, Action<Func<T,T>>)`
  - `UseReducer<TState,TAction>(reducer, initialValue, threadSafe=false)` → `(TState, Action<TAction>)`
  适合复杂交互面板；状态机不要拆成多个相互依赖的 `UseState`。
- **细粒度订阅**：`UseObservableProperty(source, selector, propertyName)`、`UseCollection(ObservableCollection<T>)`、`UseExternalStore`。
  比 `UseObservableTree` 更适合高频 ViewModel；后者在仓库里实际调用数已为 0（剩余均为注释）。
- **列表缓存**：`UseMemoCellsByKey`、`UseMemoCellsByIndex`、`UseMemoCells`；`SettingsShell` 已用 Key 复用行元素。
- **资源与异步**：`UseResource`、`UseInfiniteResource`、`UseDataSource`、`UseMutation`（可接 `QueryCache`）。
- **命令与输入**：`UseCommand`、`UseFocus`、`UseFocusTrap`、`UseElementFocus`、`UseBreakpoint`。
- **窗口/系统**：`UseWindow`、`UseWindowSize`、`UseWindowState`、`UseWindowDragMove`、`UseDpi`、`UseDisplays`、`UseTrayIcon`、`UseOpenWindow`。
- **无障碍**：`UseAnnounce`、`UseChildValidationContext`、`UseValidationContext`、`UseReducedMotion`。
- **主题/语言**：`UseColorScheme`、`UseIsDarkTheme`、`UseHighContrast`、`UseReducedMotion`、`UseIntl`、`UsePersisted`。

## 3. 本仓库实测避坑

1. **`XamlHostElement` 的 apply 回调只在挂载时执行一次**：数据变化必须在 `Render()` 里直接写控件属性，
   或像 `SkipPromptOverlay` 那样在 `apply` 外暴露的控件上更新；不能指望 apply 每次重跑。
2. **不要把 `XamlHostElement` 的 `new` 放进高频 Render 路径**：工厂 lambda 重用旧控件，但每次新建包装元素会参与 diff。
   能直接用 `Factories` 的文本/布局/按钮就地用；必须保留模板、VisualState、Composition 动画的成熟 XAML 控件才用桥接。
3. **`UseObservableTree` 不要用于高频 VM**：本仓库实际调用已为 0；新增订阅优先 `UsePropertySubscription` 白名单，
   或 `UseObservableProperty`。
4. **Context 值必须 memo**：`AiBalanceCard` 用 `UseMemo` 生成稳定的 `ReactorFontSet` 再 `.Provide`，避免每次父重渲染导致 `AiUsageActivityCard` 跟着重绘。本仓库已在 AI 余额卡片的嵌套组件间接入。
5. **`UseReducer` 的状态更新函数在异步回调里是稳定引用**：`SearchBackgroundSettingsSection` 的导入流程
   通过 `updateUiState(s => s with { ... })` 合并 `Busy/Status/HoveredId`，避免三个 `UseState` 的交叉更新。
6. **preview.17 没有公开的独立批处理/调度控制 API**（未在 `RenderContext` 导出列表中发现 `Batch`/`Schedule`；
   不要从旧文档猜名字）。高频更新仍用「白名单 + 250ms 攒批」。
7. **`UseMemoCellsByKey` 的 builder 建议用静态方法组或稳定委托**；在 Render 内新建捕获 lambda 会使缓存失效。
8. **`XamlHostElement` 数量现状**：仓库约 91 处 `new XamlHostElement`，集中在需要原版模板/控件的
   `LiveSidePanel`、`CommentPanel`、`VideoSidePanels` 等；不是纯数量目标，逐个替换必须保住模板与无障碍。
