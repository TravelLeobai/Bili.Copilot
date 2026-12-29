// Copyright (c) Bili Copilot. All rights reserved.

using System.ComponentModel;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Richasy.BiliKernel.Models;

namespace BiliCopilot.UI.Controls.Player;

/// <summary>
/// 视频播放页侧边栏头部.
/// </summary>
public sealed partial class VideoPlayerSideHeader : VideoPlayerControlBase
{
    private CommentMainViewModel? _activeCommentViewModel;
    private bool _isSyncingSort;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPlayerSideHeader"/> class.
    /// </summary>
    public VideoPlayerSideHeader() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        Selector.SelectionChanged += OnSelectorChanged;
        if (ViewModel is null)
        {
            return;
        }

        InitializeChildPartitions();
        AttachCommentSortSource(ViewModel.SelectedSection as CommentMainViewModel);
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        if (ViewModel is not null)
        {
            ViewModel.SectionInitialized -= OnViewModelSectionInitialized;
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        AttachCommentSortSource(null);
        Selector.SelectionChanged -= OnSelectorChanged;
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(VideoConnectorViewModel? oldValue, VideoConnectorViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.SectionInitialized -= OnViewModelSectionInitialized;
            oldValue.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (newValue is null)
        {
            AttachCommentSortSource(null);
            return;
        }

        newValue.SectionInitialized += OnViewModelSectionInitialized;
        newValue.PropertyChanged += OnViewModelPropertyChanged;
        InitializeChildPartitions();
        AttachCommentSortSource(newValue.SelectedSection as CommentMainViewModel);
    }

    private void OnViewModelSectionInitialized(object? sender, EventArgs e)
    {
        InitializeChildPartitions();
        AttachCommentSortSource(ViewModel?.SelectedSection as CommentMainViewModel);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoConnectorViewModel.SelectedSection))
        {
            AttachCommentSortSource(ViewModel?.SelectedSection as CommentMainViewModel);
        }
    }

    private void OnSelectorChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is null)
        {
            return;
        }

        var item = sender.SelectedItem.Tag as IPlayerSectionDetailViewModel;
        ViewModel.SelectSectionCommand.Execute(item);
        AttachCommentSortSource(item as CommentMainViewModel);
    }

    private void OnSelectorWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(SelectorScrollViewer).Properties.MouseWheelDelta;
        if (delta == 0 || SelectorScrollViewer.ScrollableWidth <= 0)
        {
            return;
        }

        var target = Math.Clamp(
            SelectorScrollViewer.HorizontalOffset - delta,
            0,
            SelectorScrollViewer.ScrollableWidth);
        SelectorScrollViewer.ChangeView(target, null, null, disableAnimation: false);
        e.Handled = true;
    }

    private void InitializeChildPartitions()
    {
        Selector.Items.Clear();
        if (ViewModel.Sections is not null)
        {
            foreach (var item in ViewModel.Sections)
            {
                Selector.Items.Add(new SelectorBarItem()
                {
                    Text = item.Title ?? default,
                    Tag = item,
                });
            }
        }

        Selector.SelectedItem = Selector.Items.FirstOrDefault(p => p.Tag == ViewModel.SelectedSection);
    }

    private void AttachCommentSortSource(CommentMainViewModel? commentVm)
    {
        if (ReferenceEquals(_activeCommentViewModel, commentVm))
        {
            UpdateCommentSortUi();
            return;
        }

        if (_activeCommentViewModel is not null)
        {
            _activeCommentViewModel.PropertyChanged -= OnCommentPropertyChanged;
        }

        _activeCommentViewModel = commentVm;
        if (_activeCommentViewModel is not null)
        {
            _activeCommentViewModel.PropertyChanged += OnCommentPropertyChanged;
        }

        UpdateCommentSortUi();
    }

    private void OnCommentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CommentMainViewModel.Sorts)
            or nameof(CommentMainViewModel.SortType)
            or nameof(CommentMainViewModel.SelectedItem))
        {
            UpdateCommentSortUi();
        }
    }

    private void UpdateCommentSortUi()
    {
        var vm = _activeCommentViewModel;
        var shouldShow = vm is not null && vm.SelectedItem is null && vm.Sorts is { Count: > 0 };
        CommentSortComboBox.Visibility = shouldShow ? Visibility.Visible : Visibility.Collapsed;
        SelectorFadeMask.OpacityMask = shouldShow
            ? (Microsoft.UI.Xaml.Media.Brush)Resources["SelectorRightFadeMask"]
            : null;
        SelectorScrollViewer.Padding = shouldShow ? new Thickness(8, 0, 28, 0) : new Thickness(8, 0, 8, 0);

        if (!shouldShow || vm is null)
        {
            return;
        }

        _isSyncingSort = true;
        try
        {
            var sorts = vm.Sorts!;
            if (CommentSortComboBox.Items.Count != sorts.Count)
            {
                CommentSortComboBox.Items.Clear();
                foreach (var sort in sorts)
                {
                    CommentSortComboBox.Items.Add(new ComboBoxItem
                    {
                        Content = GetSortName(sort),
                        Tag = sort,
                    });
                }
            }

            var selectedIndex = Math.Max(sorts.IndexOf(vm.SortType), 0);
            if (CommentSortComboBox.SelectedIndex != selectedIndex)
            {
                CommentSortComboBox.SelectedIndex = selectedIndex;
            }
        }
        finally
        {
            _isSyncingSort = false;
        }
    }

    private void OnCommentSortSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSort || _activeCommentViewModel is null)
        {
            return;
        }

        if (CommentSortComboBox.SelectedItem is ComboBoxItem { Tag: CommentSortType sortType }
            && sortType != _activeCommentViewModel.SortType)
        {
            _activeCommentViewModel.ChangeSortTypeCommand.Execute(sortType);
        }
    }

    private static string GetSortName(CommentSortType sortType)
        => sortType == CommentSortType.Time ? "最新评论" : "最热评论";
}
