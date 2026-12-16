// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;

namespace BiliCopilot.UI.Controls.Pgc;

/// <summary>
/// 侧边栏时间轴.
/// </summary>
public sealed partial class AnimeTimelineSideControl : AnimeTimelineControlBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AnimeTimelineSideControl"/> class.
    /// </summary>
    public AnimeTimelineSideControl() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        // 控件 Loaded 可能先于 ViewModel 赋值（DP 绑定还没生效）—— 以前这里直接 ViewModel.TimelineInitialized += 就 NRE，
        // 被全局未处理异常钩子吞掉；改由 OnViewModelChanged 补挂（t194）.
        if (ViewModel is null)
        {
            return;
        }

        AttachTimelineViewModel(ViewModel);
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        TimelineView.ItemsSource = default;
        TimelineView.SelectionChanged -= OnTimelineSelectionChanged;
        if (ViewModel is not null)
        {
            ViewModel.TimelineInitialized -= OnTimelineInitialized;
        }
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(AnimeTimelineViewModel? oldValue, AnimeTimelineViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.TimelineInitialized -= OnTimelineInitialized;
        }

        // 已加载才挂（Loaded 之前由 OnControlLoaded 负责），避免「Loaded → 赋值」路径挂两次.
        if (newValue is not null && IsLoaded)
        {
            AttachTimelineViewModel(newValue);
        }
    }

    private void AttachTimelineViewModel(AnimeTimelineViewModel viewModel)
    {
        viewModel.TimelineInitialized -= OnTimelineInitialized;
        viewModel.TimelineInitialized += OnTimelineInitialized;
        viewModel.InitializeCommand.Execute(default);
        TimelineView.SelectionChanged -= OnTimelineSelectionChanged;
        TimelineView.SelectionChanged += OnTimelineSelectionChanged;
        CheckTimelineSelection();
    }

    private void OnTimelineInitialized(object? sender, EventArgs e)
        => CheckTimelineSelection();

    private void CheckTimelineSelection()
    {
        if (ViewModel.SelectedTimeline is null)
        {
            return;
        }

        var index = ViewModel.Timelines.IndexOf(ViewModel.SelectedTimeline);
        TimelineView.Select(index);
    }

    private void OnTimelineSelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is not TimelineItemViewModel vm)
        {
            return;
        }

        ViewModel.SelectTimelineCommand.Execute(vm);
    }
}
