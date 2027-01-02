// Copyright (c) Bili Copilot. All rights reserved.

using System.ComponentModel;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Xaml;
using Richasy.BiliKernel.Models;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Comment;

/// <summary>
/// 评论详情面板.
/// </summary>
public sealed partial class CommentMainPanel : CommentMainPanelBase
{
    /// <summary>
    /// 是否隐藏内部顶栏（标题「评论列表」与排序下拉框，由宿主放到 SelectorBar 同行）.
    /// </summary>
    public static readonly DependencyProperty HideHeaderProperty = DependencyProperty.Register(
        nameof(HideHeader),
        typeof(bool),
        typeof(CommentMainPanel),
        new PropertyMetadata(false, OnHideHeaderChanged));

    /// <summary>
    /// Initializes a new instance of the <see cref="CommentMainPanel"/> class.
    /// </summary>
    public CommentMainPanel() => InitializeComponent();

    /// <summary>
    /// Gets or sets a value indicating whether the internal header row is hidden.
    /// </summary>
    public bool HideHeader
    {
        get => (bool)GetValue(HideHeaderProperty);
        set => SetValue(HideHeaderProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        UpdateHeaderVisibility();
        if (ViewModel is null)
        {
            return;
        }

        CheckSortType();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        if (ViewModel is not null)
        {
            ViewModel.ListUpdated -= OnCommentListUpdatedAsync;
            ViewModel.Initialized -= OnInitialized;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(CommentMainViewModel? oldValue, CommentMainViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.ListUpdated -= OnCommentListUpdatedAsync;
            oldValue.Initialized -= OnInitialized;
            oldValue.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (newValue is not null)
        {
            newValue.Initialized += OnInitialized;
            newValue.ListUpdated += OnCommentListUpdatedAsync;
            newValue.PropertyChanged += OnViewModelPropertyChanged;
        }

        UpdateHeaderVisibility();
    }

    private static void OnHideHeaderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => (d as CommentMainPanel)?.UpdateHeaderVisibility();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || string.Equals(e.PropertyName, nameof(CommentMainViewModel.SelectedItem), StringComparison.Ordinal))
        {
            UpdateHeaderVisibility();
        }
    }

    private void UpdateHeaderVisibility()
    {
        if (HeaderGrid is null || RootGrid is null)
        {
            return;
        }

        var hasSelectedReply = ViewModel?.SelectedItem is not null;
        if (HideHeader)
        {
            HeaderGrid.Visibility = Visibility.Collapsed;
            RootGrid.RowSpacing = hasSelectedReply ? 12 : 0;
            HeaderRow.Height = hasSelectedReply ? GridLength.Auto : new GridLength(0);
        }
        else
        {
            HeaderGrid.Visibility = hasSelectedReply ? Visibility.Collapsed : Visibility.Visible;
            RootGrid.RowSpacing = 12;
            HeaderRow.Height = GridLength.Auto;
        }
    }

    private async void OnCommentListUpdatedAsync(object? sender, EventArgs e)
    {
        await View.DelayCheckItemsAsync();
    }

    private void OnInitialized(object? sender, EventArgs e)
        => CheckSortType();

    private void CheckSortType()
    {
        var selectedIndex = (int)ViewModel.SortType;
        if (SortTypeComboBox.SelectedIndex != selectedIndex)
        {
            SortTypeComboBox.SelectedIndex = selectedIndex;
        }
    }

    private void OnSortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || SortTypeComboBox.SelectedIndex < 0)
        {
            return;
        }

        var sortType = (CommentSortType)SortTypeComboBox.SelectedIndex;
        if (sortType != ViewModel.SortType)
        {
            ViewModel.ChangeSortTypeCommand.Execute(sortType);
        }
    }
}

/// <summary>
/// 评论主面板基类.
/// </summary>
public abstract class CommentMainPanelBase : LayoutUserControlBase<CommentMainViewModel>
{
}
