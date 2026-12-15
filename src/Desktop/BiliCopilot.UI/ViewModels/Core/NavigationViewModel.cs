// Copyright (c) Bili Copilot. All rights reserved.
using System.Diagnostics.CodeAnalysis;

using BiliCopilot.UI.Controls;
using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Pages;
using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.View;
using CommunityToolkit.Mvvm.ComponentModel;
using Richasy.WinUIKernel.Share.Toolkits;
using Richasy.WinUIKernel.Share.ViewModels;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 导航视图模型.
/// </summary>
public sealed partial class NavigationViewModel : ViewModelBase, INavServiceViewModel
{
    private NavigationView? _navigationView;
    private MainFrame? _navFrame;
    private OverlayFrame? _overFrame;

    [ObservableProperty]
    public partial bool IsOverlayOpen { get; set; }

    /// <summary>
    /// 导航条目列表.
    /// </summary>
    [ObservableProperty]
    public partial List<AppNavigationItemViewModel> MenuItems { get; set; }


    /// <summary>
    /// 导航项可见性版本号，变化时触发外壳重新渲染.
    /// </summary>
    [ObservableProperty]
    public partial int NavItemsVersion { get; set; }

    [ObservableProperty]
    public partial bool IsTopNavBarShown { get; set; }

    /// <summary>
    /// 当前页面全名（含 overlay 页），供壳层同步导航项的选中态.
    /// </summary>
    public string? CurrentPageKey { get; private set; }

    [ObservableProperty]
    public partial bool IsFavoritesPage { get; set; }

    [ObservableProperty]
    public partial bool IsHistoryPage { get; set; }

    [ObservableProperty]
    public partial bool IsViewLaterPage { get; set; }

    [ObservableProperty]
    public partial bool IsTemporaryOverlayClosed { get; set; }

    /// <summary>
    /// 底部条目列表.
    /// </summary>
    public ObservableCollection<AppNavigationItemViewModel> FooterItems { get; } = new();

    /// <inheritdoc/>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2092",
        Justification = "接口 INavServiceViewModel 在 Richasy.WinUIKernel.Share 包内、其 pageType 参数没有 DAM 标注且改不了；本仓唯一反射点是 OverlayFrame/MainFrame.NavigateTo 的 Activator.CreateInstance，那里已标注 PublicParameterlessConstructor，调用方传的都是 typeof(...) 字面量，语义等价.")]
    public void NavigateTo(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type pageType,
        object? parameter = null)
    {
        if (_navFrame is null)
        {
            throw new InvalidOperationException("导航框架未初始化.");
        }

        ActiveMainWindow();
        var lastSelectedPage = SettingsToolkit.ReadLocalSetting(SettingNames.LastSelectedFeaturePage, string.Empty);
        if (IsOverlayOpen)
        {
            IsOverlayOpen = false;
            IsTemporaryOverlayClosed = true;
            _overFrame.SetOpen(false);
            CheckSubPageStatus();
        }

        if (lastSelectedPage == pageType.FullName && _navFrame.GetCurrentContent() is not null && _navFrame.GetCurrentContent().GetType().FullName == lastSelectedPage)
        {
            if (_navFrame.GetCurrentContent() is ICancelPageViewModel cancelPage)
            {
                cancelPage.CancelLoading();
            }

            return;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.LastSelectedFeaturePage, pageType.FullName);
        _navFrame.NavigateTo(pageType, parameter);

        // 自绘导航栏：选中态直接写回条目，并让外壳重渲染，触发图标交叉淡入.
        foreach (var entry in MenuItems)
        {
            entry.IsSelected = string.Equals(entry.PageKey, pageType.FullName, StringComparison.Ordinal);
        }

        CurrentPageKey = pageType.FullName;
        NavItemsVersion++;
    }

    public void TryClearOverlayPages()
    {
        if (_overFrame?.GetCurrentContent() is ICancelPageViewModel cancelPage)
        {
            cancelPage.CancelLoading();
        }

        IsOverlayOpen = false;
        IsTemporaryOverlayClosed = false;
        _overFrame?.ClearBackStack();
        _overFrame?.SetOpen(false);
    }

    /// <inheritdoc/>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2092",
        Justification = "接口 INavServiceViewModel 在 Richasy.WinUIKernel.Share 包内、其 pageType 参数没有 DAM 标注且改不了；本仓唯一反射点是 OverlayFrame/MainFrame.NavigateTo 的 Activator.CreateInstance，那里已标注 PublicParameterlessConstructor，调用方传的都是 typeof(...) 字面量，语义等价.")]
    public void NavigateToOver(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type pageType,
        object? parameter = null)
    {
        if (_overFrame is null)
        {
            throw new InvalidOperationException("导航框架未初始化.");
        }

        if (IsTemporaryOverlayClosed)
        {
            TryClearOverlayPages();
            IsTemporaryOverlayClosed = false;
        }

        ActiveMainWindow();
        _overFrame.NavigateTo(pageType, parameter);
        IsOverlayOpen = true;
        _overFrame.SetOpen(true);
        CheckSubPageStatus();

        var searchBox = this.Get<SearchBoxViewModel>();
        if (pageType == typeof(UserSpacePage))
        {
            searchBox.SetExtraRegion("space", ResourceToolkit.GetLocalizedString(StringNames.UserSpace));
        }
        else if (pageType == typeof(HistoryPage))
        {
            searchBox.SetExtraRegion("history", ResourceToolkit.GetLocalizedString(StringNames.ViewHistory));
        }
        else
        {
            searchBox.SetExtraRegion(string.Empty, string.Empty);
            searchBox.Keyword = string.Empty;
        }
    }

    /// <summary>
    /// 执行搜索.
    /// </summary>
    public void Search(string keyword)
    {
        if (_overFrame is not null && _overFrame.GetCurrentContent() is SearchPage page)
        {
            IsOverlayOpen = true;
            page.ViewModel.SearchCommand.Execute(keyword);
            return;
        }

        NavigateToOver(typeof(SearchPage), keyword);
    }

    /// <summary>
    /// 设置导航条目可见性.
    /// </summary>
    public void SetNavItemVisibility(Type pageType, bool isVisible)
    {
        var item = MenuItems.Find(p => p.PageKey == pageType.FullName);
        item?.IsVisible = isVisible;
        CurrentPageKey = pageType.FullName;
        NavItemsVersion++;
    }

    /// <summary>
    /// 在指定区域执行搜索.
    /// </summary>
    public void SearchInRegion(string keyword)
    {
        if (_overFrame.GetCurrentContent() is UserSpacePage usp)
        {
            usp.ViewModel.SearchCommand.Execute(keyword);
        }
        else if (_overFrame.GetCurrentContent() is HistoryPage hp)
        {
            hp.ViewModel.SearchCommand.Execute(keyword);
        }
    }

    /// <summary>
    /// 尝试返回.
    /// </summary>
    public void Back()
    {
        if (_overFrame is not null)
        {
            if (_overFrame.GetCurrentContent() is ICancelPageViewModel cancelPage)
            {
                cancelPage.CancelLoading();
            }

            // 收藏 / 稍后再看 / 历史记录 是抽屉入口页：从侧栏点进来时就该算一层，
            // 返回一次直接退出浮层。以前这里是"有栈就回退一页"，先看收藏再看历史，
            // 栈里就攒了两页 —— 点返回只是换回上一个列表，看着像返回键没反应。
            if (_overFrame.GetCurrentContent() is FavoritesPage or ViewLaterPage or HistoryPage)
            {
                _overFrame.ClearBackStack();
                CloseOverlay();
                CheckSubPageStatus();
                return;
            }

            // 其它浮层页（用户主页之类）才按层级回退.
            var stackBefore = _overFrame.GetBackStack().Count;
            if (stackBefore > 0)
            {
                _overFrame.GoBack();
                if (_overFrame.GetBackStack().Count > 0)
                {
                    CheckSubPageStatus();
                    return;
                }
            }

            CloseOverlay();
        }

        CheckSubPageStatus();
    }

    private void CloseOverlay()
    {
        IsOverlayOpen = false;
        _navFrame?.Focus(FocusState.Programmatic);
        _overFrame?.SetOpen(false);
    }

    /// <summary>
    /// 初始化导航视图模型.
    /// </summary>
    public void Initialize(NavigationView? view, MainFrame navFrame, OverlayFrame overFrame)
    {
        if (_navFrame is not null && _overFrame is not null)
        {
            return;
        }

        _navFrame = navFrame;
        _overFrame = overFrame;
        _navigationView = view;

        // 「顶部导航栏可见性」：控制侧栏底部那三个入口（收藏 / 稍后再看 / 历史记录）.
        IsTopNavBarShown = SettingsToolkit.ReadLocalSetting(SettingNames.IsTopNavBarShown, true);

        MenuItems = [.. GetMenuItems()];

        foreach (var item in GetFooterItems())
        {
            FooterItems.Add(item);
        }
    }

    private IReadOnlyList<AppNavigationItemViewModel> GetMenuItems()
    {
        var lastSelectedPage = SettingsToolkit.ReadLocalSetting(SettingNames.LastSelectedFeaturePage, typeof(PopularPage).FullName);
        var list = new List<AppNavigationItemViewModel>
        {
            // 搜索放第一位：侧栏项多起来之后它会掉到窗口外.
            GetItem<SearchHomePage>(StringNames.Search, FluentIcons.Common.Symbol.Search),
            GetItem<PopularPage>(StringNames.PopularSlim, FluentIcons.Common.Symbol.Rocket),
            GetItem<MomentPage>(StringNames.DynamicFeed, FluentIcons.Common.Symbol.DesignIdeas),
            GetItem<VideoPartitionPage>(StringNames.Video, FluentIcons.Common.Symbol.VideoClip),
            GetItem<LivePartitionPage>(StringNames.Live, FluentIcons.Common.Symbol.VideoChat),
            GetItem<AnimePage>(StringNames.Anime, FluentIcons.Common.Symbol.Dust),
            GetItem<CinemaPage>(StringNames.Cinema, FluentIcons.Common.Symbol.FilmstripPlay),
            GetItem<ArticlePartitionPage>(StringNames.Article, FluentIcons.Common.Symbol.DocumentBulletList),
        };

        foreach (var item in list)
        {
            item.IsSelected = item.PageKey == lastSelectedPage && item.IsVisible;
        }

        if (!list.Any(p => p.IsSelected) && list.Any(p => p.IsVisible))
        {
            list.First(p => p.IsVisible).IsSelected = true;
        }

        return list;
    }

    private IReadOnlyList<AppNavigationItemViewModel> GetFooterItems()
    {
        var list = new List<AppNavigationItemViewModel>
        {
            // GetItem<DownloadPage>(StringNames.Download, FluentIcons.Common.Symbol.CloudArrowDown),
            GetItem<MessagePage>(StringNames.Message, FluentIcons.Common.Symbol.Chat),
            GetItem<SettingsPage>(StringNames.Settings, FluentIcons.Common.Symbol.Settings),
        };

        return list;
    }

    private AppNavigationItemViewModel GetItem<TPage>(StringNames title, FluentIcons.Common.Symbol symbol, bool isSelected = false)
        where TPage : Page
    {
        var isVisible = this.Get<ISettingsToolkit>().ReadLocalSetting($"Is{typeof(TPage).Name}Visible", true);
        return new AppNavigationItemViewModel(this, typeof(TPage), ResourceToolkit.GetLocalizedString(title), symbol, isSelected, isVisible: isVisible);
    }

    private void ActiveMainWindow()
        => this.Get<AppViewModel>().Windows.Find(p => p is MainWindow)?.Activate();

    private void CheckSubPageStatus()
    {
        var overPageType = _overFrame.GetCurrentContent()?.GetType();
        IsFavoritesPage = IsOverlayOpen && overPageType == typeof(FavoritesPage);
        IsHistoryPage = IsOverlayOpen && overPageType == typeof(HistoryPage);
        IsViewLaterPage = IsOverlayOpen && overPageType == typeof(ViewLaterPage);

        // overlay 打开时主框架那些项要取消选中，不然侧栏会同时亮两个
        // （动态还亮着，稍后再看又亮了）.
        if (IsOverlayOpen)
        {
            foreach (var entry in MenuItems)
            {
                entry.IsSelected = false;
            }

            CurrentPageKey = overPageType?.FullName;
        }

        NavItemsVersion++;
    }
}


