// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;

namespace BiliCopilot.UI.Controls.Search;

/// <summary>
/// 搜索侧边栏.
/// </summary>
public sealed partial class SearchSideBody : SearchPageControlBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SearchSideBody"/> class.
    /// </summary>
    public SearchSideBody() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        ViewModel.SectionInitialized += OnSectionInitialized;
        SectionView.SelectionChanged += OnSectionSelectionChanged;

        // Unload 时把 ItemsSource 摘掉了（断开「detached repeater 收到集合变更」这条崩溃边），
        // 而它是 x:Bind：ViewModel 和集合引用不变就不会重新求值。重挂回来必须手动接上，
        // 否则整条分区列表（含热搜入口）是空的。同样的处理见 VideoMomentSectionDetailControl.OnControlLoaded.
        if (SectionView.ItemsSource is null && ViewModel.Sections is { Count: > 0 } sections)
        {
            SectionView.ItemsSource = sections;
        }

        CheckSectionSelection();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        SectionView.ItemsSource = default;
        ViewModel.SectionInitialized -= OnSectionInitialized;
        SectionView.SelectionChanged -= OnSectionSelectionChanged;
    }

    private void OnSectionInitialized(object? sender, EventArgs e)
        => CheckSectionSelection();

    private void OnSectionSelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
    {
        var item = sender.SelectedItem as ISearchSectionDetailViewModel;
        ViewModel.SelectSectionCommand.Execute(item);
    }

    private void CheckSectionSelection()
    {
        if (ViewModel.SelectedSection is not null)
        {
            SectionView.Select(ViewModel.Sections.ToList().IndexOf(ViewModel.SelectedSection));
        }
    }
}
