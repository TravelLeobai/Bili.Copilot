using System.Collections.Frozen;
// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Search;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Richasy.WinUIKernel.Share.Toolkits;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 搜索结果页外壳（Reactor 重写）.
/// 只重排顶栏与分区栏：搜索框复用搜索首页的 XAML 控件，排序按钮与视频卡片仍是原有 XAML 控件，
/// 分区栏用 SelectorBar 横向排在顶栏下面（下划线选中样式）.
/// 结果区由一个固定的粗粒度宿主承载（见 <see cref="SearchResultsHost"/>），
/// 加载中 / 空结果 / 加载失败三种占位状态也在这里渲染.
/// </summary>
public sealed class SearchShell : Component
{
    /// <summary>
    /// 顶栏与分区栏的宽度分界（DIP）：宽于此值排序/刷新留在顶栏，窄于此值挪到分区栏那一行.
    /// </summary>
    private const double WideBreakpointDip = 1000d;

    /// <summary>
    /// 这个外壳真正渲染到的页面属性白名单.
    /// 原来是 <c>UseObservableTree(_viewModel)</c>：整树订阅，于是分区里每加一条结果、
    /// 每次 IsLoading/IsEmpty 抖动都会把整个外壳（含搜索框宿主、分区栏）重跑一遍 Render。
    /// 现在只认这几个属性，输入框打字、结果集合追加都不再触发外壳重渲染.
    /// </summary>
    private static readonly FrozenSet<string> ShellPropertyNames = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(SearchPageViewModel.Keyword),
        nameof(SearchPageViewModel.IsSearching),
        nameof(SearchPageViewModel.HasError),
        nameof(SearchPageViewModel.SelectedSection),
        nameof(SearchPageViewModel.Sections),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly SearchPageViewModel _viewModel;

    // 搜索框由 SearchInputHost 钉死实例：跨 1000 DIP 断点重排顶栏时只是"挪动"，
    // 不会重建 AutoSuggestBox / 建议集合 / 焦点.
    private readonly SearchInputHost _searchInput = new();
    private readonly VideoSearchExtraHeader _videoExtra = new();
    private readonly SearchResultsHost _resultsHost = new();
    private readonly Dictionary<SearchSectionType, FrameworkElement> _contentCache = [];

    private int _version;
    private string _appliedKeyword = string.Empty;
    private bool _popupCleanupDone;
    private FrameworkElement? _shownSectionContent;
    private ISearchSectionDetailViewModel? _appliedSection;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchShell"/> class.
    /// </summary>
    /// <param name="viewModel">搜索页视图模型.</param>
    public SearchShell(SearchPageViewModel viewModel) => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;

        // 只取实例、不整树订阅：重渲染一律由下面白名单里的 setVersion 触发.
        var (version, setVersion) = UseState(0);
        _ = version;

        UseEffect(
            () =>
            {
                void OnProperty(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.PropertyName) || ShellPropertyNames.Contains(e.PropertyName))
                    {
                        setVersion(++_version);
                    }
                }

                viewModel.PropertyChanged += OnProperty;
                return () => viewModel.PropertyChanged -= OnProperty;
            },
            Array.Empty<object>());

        // 重试回调用 UseCallback 稳定引用：搜索页每次重渲染（关键词/加载态/选中分区变化）
        // 不再给错误态按钮新建一个闭包委托；命令与关键词在回调执行时从 viewModel 读取.
        var retrySearch = UseCallback(
            () => viewModel.SearchCommand.Execute(viewModel.Keyword),
            viewModel);

        CloseLingeringSuggestions();

        var sections = viewModel.Sections ?? [];
        var selectedIndex = Math.Max(0, sections.IndexOf(viewModel.SelectedSection));

        // 窗口够宽时排序/刷新留在顶栏；窄窗口顶栏只放搜索框，
        // 排序和刷新挪到分区栏那一行，避免三个东西挤在一起互相压住.
        var isWide = UseBreakpoint(WideBreakpointDip);

        var keyword = viewModel.Keyword ?? string.Empty;
        var isSearching = viewModel.IsSearching;
        var hasError = viewModel.HasError;
        var hasSection = viewModel.SelectedSection is not null;

        var searchBoxHost = ViewLaterShell.Host(_searchInput, _ => ApplySearchInput(keyword))
            .VAlign(VerticalAlignment.Center);
        if (isWide)
        {
            searchBoxHost = searchBoxHost.Width(560);
        }

        // 排序按钮仍是原有 XAML 控件，只在视频分区显示.
        Element extra = viewModel.SelectedSection is VideoSearchSectionDetailViewModel videoSection
            ? ViewLaterShell.Host(_videoExtra, control => control.ViewModel = videoSection)
                .VAlign(VerticalAlignment.Center)
                .WithKey("search-video-extra")
            : TextBlock(string.Empty);

        var refresh = BuildRefreshButton(viewModel);

        var actions = Grid(
            [GridSize.Auto, GridSize.Auto],
            [GridSize.Star()],
            extra.Grid(row: 0, column: 0),
            refresh.Grid(row: 0, column: 1).Margin(8, 0, 0, 0))
            .VAlign(VerticalAlignment.Center);

        Element header;
        Element tabs;
        if (isWide)
        {
            // 顶栏：搜索框居中，排序/刷新靠右.
            header = Grid(
                [GridSize.Star()],
                [GridSize.Star()],
                searchBoxHost.Grid(row: 0, column: 0).HAlign(HorizontalAlignment.Center),
                actions.Grid(row: 0, column: 0).HAlign(HorizontalAlignment.Right))
                .Padding(16, 0, 16, 0)
                .WithKey("search-header");

            // 分区栏单独一行，右侧不放东西.
            tabs = BuildSectionTabs(sections, selectedIndex, viewModel).WithKey("search-tabs-row");
        }
        else
        {
            // 窄窗口：顶栏只放搜索框，铺满整行.
            header = Grid(
                [GridSize.Star()],
                [GridSize.Star()],
                searchBoxHost.Grid(row: 0, column: 0))
                .Padding(16, 0, 16, 0)
                .WithKey("search-header-narrow");

            // 分区栏这一行右侧接上排序和刷新.
            tabs = Grid(
                [GridSize.Star(), GridSize.Auto],
                [GridSize.Auto],
                BuildSectionTabs(sections, selectedIndex, viewModel).Grid(row: 0, column: 0),
                actions.Grid(row: 0, column: 1).Margin(0, 0, 16, 0))
                .WithKey("search-tabs-row-narrow");
        }

        return Grid(
            [GridSize.Star()],
            [GridSize.Px(56), GridSize.Auto, GridSize.Auto, GridSize.Px(1), GridSize.Star()],
            header.Grid(row: 0, column: 0),
            BuildKeywordTitle(keyword).Grid(row: 1, column: 0),
            tabs.Grid(row: 2, column: 0),
            ViewLaterShell.Divider().Grid(row: 3, column: 0),
            BuildContentArea(viewModel, keyword, isSearching, hasError, hasSection, retrySearch).Grid(row: 4, column: 0))
            .WithKey("search-shell");
    }

    /// <summary>
    /// 当前搜索词标题：「搜索 + 关键词」，关键词用强调色。
    /// 这个标题原来在死代码 SearchHeader 里，Reactor 化时丢了；现在补回来。
    /// 关键词为空时整行 Collapsed（Auto 行自动收成 0 高），不占位.
    /// </summary>
    private static Element BuildKeywordTitle(string keyword)
        => HStack(
                4,
                TextBlock(ResourceToolkit.GetLocalizedString(StringNames.Search))
                    .FontWeight(FontWeights.SemiBold),
                TextBlock(keyword)
                    .FontWeight(FontWeights.SemiBold)
                    .Foreground(ViewLaterShell.ResolveBrush("AccentTextFillColorPrimaryBrush"))
                    .MaxLines(1)
                    .TextTrimming(TextTrimming.CharacterEllipsis))
            .Padding(16, 2, 16, 6)
            .IsVisible(!string.IsNullOrWhiteSpace(keyword))
            .WithKey("search-keyword-title");

    /// <summary>
    /// 结果区：固定的内容宿主 + 三种常驻占位状态.
    /// 宿主带固定 key，分区切换只让它换子元素，Reactor 不重建它；
    /// 三个占位层用 IsVisible 切换，只在对应状态下可见，隐藏时不参与命中测试.
    /// </summary>
    private Element BuildContentArea(
        SearchPageViewModel viewModel,
        string keyword,
        bool isSearching,
        bool hasError,
        bool hasSection,
        Action retrySearch)
    {
        var emptyDescription = string.IsNullOrWhiteSpace(keyword)
            ? ResourceToolkit.GetLocalizedString(StringNames.SearchTip)
            : ResourceToolkit.GetLocalizedString(StringNames.NoSpecificData);

        // 内容与错误/空态互斥：加载中或出错时分区内容本来就是空的，直接压在同一个格子里.
        return Grid(
            [GridSize.Star()],
            [GridSize.Star()],
            ViewLaterShell.Host(_resultsHost, _ => ApplySectionContent(viewModel))
                .WithKey("search-results-host")
                .Grid(row: 0, column: 0),
            SearchStateViews.Loading(isSearching)
                .IsVisible(isSearching)
                .WithKey("search-state-loading")
                .Grid(row: 0, column: 0),
            SearchStateViews.Error(ResourceToolkit.GetLocalizedString(StringNames.NetworkError), retrySearch)
                .IsVisible(hasError && !isSearching)
                .WithKey("search-state-error")
                .Grid(row: 0, column: 0),
            SearchStateViews.Empty(emptyDescription)
                .IsVisible(!isSearching && !hasError && !hasSection)
                .WithKey("search-state-empty")
                .Grid(row: 0, column: 0));
    }

    /// <summary>
    /// 把当前分区的内容控件换到稳定宿主上；分区没变时是空操作.
    /// </summary>
    private void ApplySectionContent(SearchPageViewModel viewModel)
    {
        var section = viewModel.SelectedSection;
        var target = section is null ? null : GetOrCreateSectionControl(section);

        if (!ReferenceEquals(_shownSectionContent, target))
        {
            _shownSectionContent = target;
            _resultsHost.Show(target);
        }

        // 只有换了分区才重绑 ViewModel：同分区下结果集合变化由分区控件自己的 x:Bind 跟进，
        // 不需要在这里再赋一次值.
        if (target is not null && !ReferenceEquals(_appliedSection, section))
        {
            _appliedSection = section;
            ApplySectionViewModel(target, section!);
        }
    }

    private FrameworkElement GetOrCreateSectionControl(ISearchSectionDetailViewModel section)
    {
        if (_contentCache.TryGetValue(section.SectionType, out var cached))
        {
            return cached;
        }

        var control = CreateSectionControl(section);
        _contentCache[section.SectionType] = control;
        return control;
    }

    /// <summary>
    /// 分区栏：SelectorBar（选中项带下划线），横向排在顶栏下面.
    /// </summary>
    private Element BuildSectionTabs(
        IReadOnlyList<ISearchSectionDetailViewModel> sections,
        int selectedIndex,
        SearchPageViewModel viewModel)
    {
        if (sections.Count == 0)
        {
            return TextBlock(string.Empty);
        }

        var items = sections
            .Select(section => new SelectorBarItemData(GetSectionName(section.SectionType)))
            .ToArray();

        // 之前用 Unset 让控件自己管选中：程序化切分区（进页恢复、数据到位后自动选第一个）时
        // 指示器不动，用户看到的下划线和实际分类对不上。改成受控 + 幂等回调，
        // 只有索引真的换了才发命令，避免「选中 → 命令 → 再渲染 → 又选中」的回环。
        return SelectorBar(
                items,
                Optional<int>.Of(selectedIndex),
                index =>
                {
                    if (index < 0 || index >= sections.Count)
                    {
                        return;
                    }

                    if (ReferenceEquals(viewModel.SelectedSection, sections[index]))
                    {
                        return;
                    }

                    viewModel.SelectSectionCommand.Execute(sections[index]);
                })
            .Padding(16, 0, 16, 0)
            .WithKey("search-tabs");
    }

    private Element BuildRefreshButton(SearchPageViewModel viewModel)
        => new XamlHostElement(
            () =>
            {
                var button = new Button
                {
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            new FluentIcons.WinUI.SymbolIcon
                            {
                                Symbol = FluentIcons.Common.Symbol.ArrowSync,
                                FontSize = 12,
                            },
                            new TextBlock { Text = ResourceToolkit.GetLocalizedString(StringNames.Refresh) },
                        },
                    },
                    VerticalAlignment = VerticalAlignment.Center,
                };
                return button;
            },
            element =>
            {
                var button = (Button)element;
                var section = viewModel.SelectedSection;
                button.Command = section?.RefreshCommand;
                // 分区结果为空时也允许刷新（之前按 IsEmpty 禁用，空分区就成了死按钮）.
                button.IsEnabled = section is not null;
            })
            .VAlign(VerticalAlignment.Center)
            .WithKey("search-refresh");

    /// <summary>
    /// 搜索首页那个搜索框的建议浮层是 Popup，跳到结果页后仍浮在最上层，会挡住分区栏的点击。
    /// 结果页首次渲染时把整棵树里所有 AutoSuggestBox 的建议列表关掉.
    /// </summary>
    private void CloseLingeringSuggestions()
    {
        if (_popupCleanupDone)
        {
            return;
        }

        _popupCleanupDone = true;

        // 自己这一个先收：C 的 SearchInputHost 里两个浮层都能直接收掉，
        // 不用依赖下面那次全树遍历（遍历只兜"别处还浮着一个"的情况）.
        // Render 里不能让异常漏出去，收浮层失败也不该把整页带崩.
        try
        {
            _searchInput.CollapsePopups();
        }
        catch
        {
            // 收不掉就交给下面那次遍历.
        }

        _searchInput.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try
            {
                if (_searchInput.XamlRoot?.Content is not DependencyObject root)
                {
                    return;
                }

                foreach (var box in FindSuggestBoxes(root))
                {
                    box.IsSuggestionListOpen = false;
                }
            }
            catch
            {
                // 关不掉也不影响其它功能.
            }
        });
    }

    private static IEnumerable<AutoSuggestBox> FindSuggestBoxes(DependencyObject node)
    {
        var count = VisualTreeHelper.GetChildrenCount(node);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is AutoSuggestBox box)
            {
                yield return box;
            }

            foreach (var nested in FindSuggestBoxes(child))
            {
                yield return nested;
            }
        }
    }

    /// <summary>
    /// 关键词变化时把当前搜索词预填进顶栏搜索框；用户点一下就会清空，直接开新搜索.
    /// 这个 updater 每次外壳 Render 都会跑，但外壳已经不再跟着输入框文本变化重建，
    /// 所以这里不会再被逐字符触发；关键词没变时只做一次幂等的浮层压制.
    /// </summary>
    private void ApplySearchInput(string keyword)
    {
        // 每次渲染都压一次建议浮层：它会在各种时机被重新打开，只压一次压不住.
        // C 版 AppSearchBox 里这个方法是幂等的，并且不再动 ItemsSource.
        _searchInput.SuppressSuggestions();

        if (string.Equals(keyword, _appliedKeyword, StringComparison.Ordinal))
        {
            return;
        }

        _appliedKeyword = keyword;

        // 结果页这个搜索框不该在页面加载时抢焦点（会连带弹出建议浮层），
        // 从 Tab 序列里摘掉，用户点击时仍可正常输入.
        _searchInput.SetTabStop(false);
        _searchInput.PrefillKeyword(keyword);
    }

    private static FrameworkElement CreateSectionControl(ISearchSectionDetailViewModel section)
        => section switch
        {
            VideoSearchSectionDetailViewModel => new VideoSectionDetailControl(),
            PgcSearchSectionDetailViewModel => new PgcSectionDetailControl(),
            LiveSearchSectionDetailViewModel => new LiveSectionDetailControl(),
            UserSearchSectionDetailViewModel => new UserSectionDetailControl(),
            ArticleSearchSectionDetailViewModel => new ArticleSectionDetailControl(),
            _ => new Grid(),
        };

    private static void ApplySectionViewModel(FrameworkElement element, ISearchSectionDetailViewModel section)
    {
        switch (element)
        {
            case VideoSectionDetailControl control:
                control.ViewModel = (VideoSearchSectionDetailViewModel)section;
                break;
            case PgcSectionDetailControl control:
                control.ViewModel = (PgcSearchSectionDetailViewModel)section;
                break;
            case LiveSectionDetailControl control:
                control.ViewModel = (LiveSearchSectionDetailViewModel)section;
                break;
            case UserSectionDetailControl control:
                control.ViewModel = (UserSearchSectionDetailViewModel)section;
                break;
            case ArticleSectionDetailControl control:
                control.ViewModel = (ArticleSearchSectionDetailViewModel)section;
                break;
        }
    }

    private static string GetSectionName(SearchSectionType type)
        => type switch
        {
            SearchSectionType.Video => ResourceToolkit.GetLocalizedString(StringNames.Video),
            SearchSectionType.Anime => ResourceToolkit.GetLocalizedString(StringNames.Anime),
            SearchSectionType.Live => ResourceToolkit.GetLocalizedString(StringNames.Live),
            SearchSectionType.Cinema => ResourceToolkit.GetLocalizedString(StringNames.Cinema),
            SearchSectionType.User => ResourceToolkit.GetLocalizedString(StringNames.User),
            SearchSectionType.Article => ResourceToolkit.GetLocalizedString(StringNames.Article),
            _ => type.ToString(),
        };
}
