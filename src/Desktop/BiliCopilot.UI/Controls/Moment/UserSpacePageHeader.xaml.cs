// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Moment;

/// <summary>
/// 用户空间页面头部.
/// </summary>
public sealed partial class UserSpacePageHeader : UserSpacePageControlBase
{
    private bool _isSyncingSort;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSpacePageHeader"/> class.
    /// </summary>
    public UserSpacePageHeader()
    {
        InitializeComponent();
    }

    /// <summary>
    /// 将当前是否按热度排序映射为分段切换选中下标.
    /// </summary>
    public static int GetSortIndex(bool isHotSortSelected)
        => isHotSortSelected ? 1 : 0;

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        Selector.SelectionChanged += OnSelectorChanged;
        ViewModel.Initialized += OnViewModelInitialized;
        InitializeChildPartitions();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        if (ViewModel is not null)
        {
            ViewModel.Initialized -= OnViewModelInitialized;
        }

        Selector.SelectionChanged -= OnSelectorChanged;
    }

    private void OnViewModelInitialized(object? sender, EventArgs e)
        => InitializeChildPartitions();

    private async void OnVideoSortSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingSort || ViewModel is null || VideoSortSegmented is null)
        {
            return;
        }

        var targetMode = VideoSortSegmented.SelectedIndex == 1
            ? UserVideoSortMode.Hot
            : UserVideoSortMode.Time;
        var currentMode = ViewModel.IsHotSortSelected
            ? UserVideoSortMode.Hot
            : UserVideoSortMode.Time;
        if (targetMode == currentMode)
        {
            return;
        }

        try
        {
            _isSyncingSort = true;
            await ViewModel.ChangeVideoSortAsync(targetMode);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "切换视频排序方式失败：{Mode}", targetMode);
        }
        finally
        {
            _isSyncingSort = false;
        }
    }

    private void OnSelectorChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is null)
        {
            return;
        }

        var item = sender.SelectedItem.Tag as UserMomentDetailViewModel;
        if (item is not null && item != ViewModel.SelectedSection)
        {
            ViewModel.SelectSectionCommand.Execute(item);
        }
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
                    Text = item.Title,
                    Tag = item,
                });
            }
        }

        Selector.SelectedItem = Selector.Items.FirstOrDefault(p => p.Tag == ViewModel.SelectedSection);
    }
}
