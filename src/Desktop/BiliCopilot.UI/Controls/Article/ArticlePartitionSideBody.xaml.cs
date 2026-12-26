// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.ViewModels.View;

namespace BiliCopilot.UI.Controls.Article;

/// <summary>
/// 文章分区侧边栏.
/// </summary>
public sealed partial class ArticlePartitionSideBody : ArticlePartitionSideBodyBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ArticlePartitionSideBody"/> class.
    /// </summary>
    public ArticlePartitionSideBody() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        // 卸载时把 ItemsSource 摘掉了（断开「detached repeater 收到集合变更」这条崩溃边，
        // 见 microsoft-ui-xaml#12488），而 XAML 里是 x:Bind（OneTime）：ViewModel 与集合引用
        // 不变就不会重新求值。重挂回来必须手动接上，否则整条分区列表是空的。
        // 同样的处理见 SearchSideBody / PopularSideBody。
        if (PartitionView.ItemsSource is null && ViewModel.Partitions is { Count: > 0 } partitions)
        {
            PartitionView.ItemsSource = partitions;
        }

        ViewModel.PartitionInitialized += OnPartitionInitialized;
        CheckPartitionSelection();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        PartitionView.ItemsSource = default;
        ViewModel.PartitionInitialized -= OnPartitionInitialized;
    }

    private void OnPartitionInitialized(object? sender, EventArgs e)
        => CheckPartitionSelection();

    private void OnPartitionSelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
    {
        var item = sender.SelectedItem as PartitionViewModel;
        ViewModel.SelectPartitionCommand.Execute(item);
    }

    private void CheckPartitionSelection()
    {
        if (ViewModel.SelectedPartition is not null)
        {
            var partition = ViewModel.Partitions.FirstOrDefault(p => p.Data.Equals(ViewModel.SelectedPartition.Data));
            var index = partition is not null ? ViewModel.Partitions.IndexOf(partition) : -1;
            if (index >= 0)
            {
                PartitionView.Select(index);
            }
        }
    }
}

/// <summary>
/// 文章分区侧边栏基类.
/// </summary>
public abstract class ArticlePartitionSideBodyBase : ReattachAwareControlBase<ArticlePartitionPageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ArticlePartitionSideBodyBase"/> class.
    /// </summary>
    protected ArticlePartitionSideBodyBase() => ViewModel = this.Get<ArticlePartitionPageViewModel>();
}
