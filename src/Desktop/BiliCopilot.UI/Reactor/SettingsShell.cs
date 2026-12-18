// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Settings;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Reactor.Hooks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using BiliCopilot.UI.ViewModels.View;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 使用 Reactor 重写的设置页面外壳.
/// 分组标题与滚动容器由 Reactor 声明式渲染，具体设置项复用原有设置控件.
/// <para>
/// 设置控件按需构造（上游 15fd07c 的延迟加载思路）：原来构造函数一次性 new 出 16 个设置控件，
/// 进设置页就要把「网络/通用/关于」等折在下面的分区全部建出来（每个控件都有自己的模板/绑定/Loaded）。
/// 这里改成先铺前 <see cref="InitialRealized"/> 个条目，滚到接近底部或视口没填满时再按批补，
/// 控件实例首次挂载时才构造、之后常驻缓存（不回收，Loaded 只跑一次）.
/// </para>
/// </summary>
public sealed class SettingsShell : Component
{
    /// <summary>首次进入设置页先铺出来的条目数（含分组标题）。</summary>
    /// <remarks>
    /// 默认 8 条渐进铺；设环境变量 <c>BILICOPILOT_SETTINGS_FULL=1</c> 时一次铺满。
    /// <para>
    /// 加这个开关是因为 UIA 实测发现：渐进铺法下「通知」等后半页的条目**根本不在可访问树里**
    /// （深度 9 遍历零命中），且列表没有暴露 <c>ScrollPattern</c>，自动化与屏幕阅读器都到达不了。
    /// 这既是验证障碍也是可访问性缺陷，正式修法是暴露滚动入口；在此之前先给验证留一个入口，
    /// 产品默认行为保持不变。
    /// </para>
    /// </remarks>
    private static readonly int InitialRealized =
        Environment.GetEnvironmentVariable("BILICOPILOT_SETTINGS_FULL") == "1" ? int.MaxValue : 8;

    /// <summary>每次补铺的条目数。</summary>
    private const int GrowBatch = 6;

    /// <summary>距底部小于该像素（或内容不足一屏）时补铺下一批。</summary>
    private const double GrowThreshold = 400d;

    private readonly SettingsPageViewModel _viewModel;

    /// <summary>有序条目表：分组标题或设置控件工厂。构造时只建表，不构造控件。</summary>
    private readonly List<Entry> _entries;

    /// <summary>已构造的设置控件缓存（按控件 Key），只增不回收。</summary>
    private readonly Dictionary<string, FrameworkElement> _controlCache = new();

    private ScrollView? _scrollView;
    private DispatcherQueue? _dispatcher;
    private int _realizedCount;
    private Action<int>? _setRealizedCount;
    private bool _growTickQueued;

    /// <summary>
    /// Initializes a new instance of the <see cref="SettingsShell"/> class.
    /// </summary>
    public SettingsShell(SettingsPageViewModel viewModel)
    {
        _viewModel = viewModel;
        _entries = new List<Entry>
        {
            new("播放器", null, null),
            new(null, () => new PlayerControlSettingControl(), "settings-PlayerControlSettingControl"),
            new(null, () => new PlayerBehaviorSettingControl(), "settings-PlayerBehaviorSettingControl"),
            new(null, () => new MpvExtraSettingControl(), "settings-MpvExtraSettingControl"),
            new(null, () => new ScreenshotSettingControl(), "settings-ScreenshotSettingControl"),
            new(null, () => new DownloadSettingControl(), "settings-DownloadSettingControl"),
            new("自动化", null, null),
            new(null, () => new AdSkipSettingControl(), "settings-AdSkipSettingControl"),
            new("网络与加速", null, null),
            new(null, () => new ProxySettingControl(), "settings-ProxySettingControl"),
            new(null, () => new QualityUnlockSettingControl(), "settings-QualityUnlockSettingControl"),
            new("通用", null, null),
            new(null, () => new ThemeSettingControl(), "settings-ThemeSettingControl"),
            new(null, () => new LayoutSettingSection(), "settings-LayoutSettingSection"),
            new(null, () => new CacheSettingControl(), "settings-CacheSettingControl"),
            new(null, () => new InvalidFavoriteRestoreSettingSection(), "settings-InvalidFavoriteRestoreSettingSection"),
            new(null, () => new NavigationSettingControl(), "settings-NavigationSettingControl"),
            new(null, () => new ScrollSettingControl(), "settings-ScrollSettingControl"),
            new(null, () => new NotificationSettingControl(), "settings-NotificationSettingControl"),
            new(null, () => new LoggerSettingControl(), "settings-LoggerSettingControl"),
            new("关于", null, null),
            new(null, () => new AboutSettingControl(), "settings-AboutSettingControl"),
        };
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        // 【不要在这里 UseObservableTree(_viewModel)】
        // 本壳的条目表是构造时静态建好的（分组标题 + 控件工厂），Render 不读视图模型任何一个属性。
        // 而 UseObservableTree 按官方文档「订阅每层嵌套属性、每次渲染遍历整个对象图」，
        // 于是任意设置 VM 的属性变化都会把整页重渲一遍。实测代价很实在：
        // 首次进设置页时某个控件初始化会同步写一次设置（日志同秒出现「CDN 设置已保存」），
        // 该写入 → PropertyChanged → 整页重渲 → 正好在布局过程中重建视觉树 →
        // native AV（Microsoft.UI.Xaml.Controls 3.3.0.0 / 0xc0000005 / +0x9dbd）。
        // 这与搜索页 SearchShell 的做法一致：只订阅真正参与渲染的属性；本组件参与渲染的属性是零个。
        // 各设置控件自己绑定各自的 VM，不依赖外壳的订阅。
        var (realizedCount, setRealizedCount) = UseState(InitialRealized);

        // 滚动回调与补铺 tick 都在 Render 之外跑，读字段拿最新值；setter 每轮同步.
        _realizedCount = realizedCount;
        _setRealizedCount = setRealizedCount;
        _dispatcher = DispatcherQueue.GetForCurrentThread();

        // 内容不足一屏时 ViewChanged 不会持续触发，靠这条按 realizedCount 触发的 effect
        // 排一个低优先级 tick 复查「视口填满没」，形成自动补铺链，直到铺满或内容溢出视口.
        UseEffect(
            () =>
            {
                QueueGrowTick();
                return () => { };
            },
            realizedCount);

        var header = Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Star()],
            TextBlock("设置").SemiBold().FontSize(18).VAlign(VerticalAlignment.Center))
            .Height(56)
            .Padding(16, 0);

        // UseMemoCells：条目表构造后不再变，22 个 cell 只构建一次；realizedCount 增长时
        // 只是把缓存的 Element 多摊几个出去，不再每轮重渲重建 XamlHostElement 让 reconciler 重新 diff.
        var cells = this.UseMemoCells(_entries, BuildEntryCell);
        var take = Math.Min(realizedCount, cells.Length);

        var body = ScrollView(VStack(4, cells[..take]).Padding(16, 0))
            .OnMountAdd(element =>
            {
                if (element is ScrollView scroll)
                {
                    _scrollView = scroll;
                    scroll.ViewChanged += OnScrollViewChanged;
                }
            })
            .OnUnmountAdd(element =>
            {
                if (element is ScrollView scroll)
                {
                    scroll.ViewChanged -= OnScrollViewChanged;
                    if (ReferenceEquals(_scrollView, scroll))
                    {
                        _scrollView = null;
                    }
                }
            });

        return Grid(
            columns: [GridSize.Star()],
            rows: [GridSize.Auto, GridSize.Star()],
            header.Grid(row: 0),
            body.Grid(row: 1));
    }

    private Element BuildEntryCell(Entry entry, int index)
        => entry.Title is not null
            ? SectionTitle(entry.Title)
            : Control(entry);

    private static Element SectionTitle(string text)
        => TextBlock(text).FontSize(13).SemiBold().Margin(0, 12, 0, 4);

    private Element Control(Entry entry)
        => new XamlHostElement(
            () => GetOrCreateControl(entry),
            _ => { })
            .WithKey(entry.ControlKey!);

    private FrameworkElement GetOrCreateControl(Entry entry)
    {
        if (!_controlCache.TryGetValue(entry.ControlKey!, out var control))
        {
            control = entry.Factory!();
            _controlCache[entry.ControlKey!] = control;
        }

        return control;
    }

    private void OnScrollViewChanged(ScrollView sender, object args)
    {
        // 绝不能在 ViewChanged 里同步改状态：那会在 WinUI 自己的布局回调栈里触发 Reactor 重渲，
        // 等于在布局过程中重写视觉树（还要把 _controlCache 里的控件在新旧 VStack 之间搬），
        // 实测直接把进程打进 native AV —— Microsoft.UI.Xaml.Controls 3.3.0.0 / 0xc0000005 / +0x9dbd，
        // 1.16.0→1.18 全部复现，且只有设置页会崩（全仓只有这里在布局回调里改树）。
        // 延迟通道（QueueGrowTick，Low 优先级 + 去重）本来就是为这条路写的，之前没接上。
        QueueGrowTick();
    }

    private void QueueGrowTick()
    {
        if (_growTickQueued || _dispatcher is null)
        {
            return;
        }

        _growTickQueued = true;
        if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _growTickQueued = false;
            TryGrow();
        }))
        {
            _growTickQueued = false;
        }
    }

    private void TryGrow()
    {
        // 卸载后 _scrollView 被置空，tick 即便排到了也不该再驱动重绘.
        if (_setRealizedCount is null || _scrollView is null || _realizedCount >= _entries.Count)
        {
            return;
        }

        var scroll = _scrollView;
        if (scroll.ScrollableHeight - scroll.VerticalOffset < GrowThreshold)
        {
            var next = Math.Min(_realizedCount + GrowBatch, _entries.Count);
            if (next != _realizedCount)
            {
                // 先落字段再 setter：同一拍里 ViewChanged 与 tick 可能都进来，避免重复增长.
                _realizedCount = next;
                _setRealizedCount(next);
            }
        }
    }

    /// <summary>有序条目：分组标题（Title 非空）或设置控件（Factory + ControlKey 非空）。</summary>
    private readonly record struct Entry(string? Title, Func<FrameworkElement>? Factory, string? ControlKey);
}
