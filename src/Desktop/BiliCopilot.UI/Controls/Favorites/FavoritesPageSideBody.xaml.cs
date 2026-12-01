// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml.Controls;
using System.ComponentModel;

namespace BiliCopilot.UI.Controls.Favorites;

/// <summary>
/// 收藏页面侧边栏主体.
/// <para>
/// 这一层只做「控件 ↔ 视图模型」的同步，不再让两边各存一份选中真相：
/// <list type="bullet">
/// <item>视图模型侧 <c>CurrentSection</c> 是唯一真相，它变了就同步 <c>ItemsView.Selection</c>；</item>
/// <item>用户点选时先比对身份，相同就直接返回，避免「选中 → 命令 → 重渲染 → 再选中」的回环；</item>
/// <item>重挂时（卸载会摘 ItemsSource，见 microsoft-ui-xaml#12488）按当前分区把选中接回去。</item>
/// </list>
/// 行容器的视觉（悬停、选中下划线、动画）仍然由 <c>AppItemContainerStyle</c> 提供，
/// 这里不重画任何东西。
/// </para>
/// </summary>
public sealed partial class FavoritesPageSideBody : FavoritesPageControlBase
{
    /// <summary>
    /// 正在按视图模型回写选中时置位：这期间 SelectionChanged 里发出去的写会被忽略，
    /// 否则程序化选中会被当成用户点击、再触发一次分区切换。
    /// </summary>
    private bool _syncingSelection;

    /// <summary>
    /// Initializes a new instance of the <see cref="FavoritesPageSideBody"/> class.
    /// </summary>
    public FavoritesPageSideBody() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        // 卸载时把 ItemsSource 摘掉了（断开「detached repeater 收到集合变更」这条崩溃边，
        // 见 microsoft-ui-xaml#12488），而 XAML 里是 x:Bind（OneTime）：ViewModel 与集合引用
        // 不变就不会重新求值。重挂回来必须手动接上，否则整条分区列表是空的。
// 同样的处理见 SearchSideBody / PopularSideBody。
        RebindItemsSource();

        ViewModel.SectionInitialized += OnSectionInitialized;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        SectionView.SelectionChanged += OnSectionSelectionChanged;
        SyncSelectionFromViewModel();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        ViewModel.SectionInitialized -= OnSectionInitialized;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        SectionView.SelectionChanged -= OnSectionSelectionChanged;
        SectionView.ItemsSource = default;
    }

    private void OnSectionInitialized(object? sender, EventArgs e)
    {
        // 分类是「Clear + 重建」：集合实例换了，ItemsView 换 ItemsSource 会清掉选中，
        // 所以接上之后立刻按 CurrentSection 补回去。
        RebindItemsSource();
        SyncSelectionFromViewModel();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewModel.CurrentSection) or nameof(ViewModel.Sections))
        {
            SyncSelectionFromViewModel();
        }
    }

    private void OnSectionSelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
    {
        if (_syncingSelection)
        {
            return;
        }

        if (sender.SelectedItem is not IFavoriteSectionDetailViewModel item)
        {
            return;
        }

        // 已经选中的就是它：不重复下发命令（重复下发会把分区再加载一遍）。
        if (ReferenceEquals(ViewModel.CurrentSection, item))
        {
            return;
        }

        ViewModel.SelectSectionCommand.Execute(item);
    }

    private void RebindItemsSource()
    {
        var sections = ViewModel.Sections;
        if (sections is null)
        {
            return;
        }

        // 集合实例换了才重设：同实例重复赋值会让 ItemsView 重置一次选中。
        if (!ReferenceEquals(SectionView.ItemsSource, sections))
        {
            SectionView.ItemsSource = sections;
        }
    }

    private void SyncSelectionFromViewModel()
    {
        var sections = ViewModel.Sections;
        var current = ViewModel.CurrentSection;
        if (sections is null || current is null)
        {
            return;
        }

        var index = sections.IndexOf(current);
        if (index < 0)
        {
            // 当前分区不在列表里（还没加载完 / 已被删除）：保持现状，别把选中清成 -1。
            return;
        }

        if (SectionView.SelectedItem is IFavoriteSectionDetailViewModel selected && ReferenceEquals(selected, current))
        {
            return;
        }

        _syncingSelection = true;
        try
        {
            SectionView.Select(index);
        }
        finally
        {
            _syncingSelection = false;
        }
    }
}