// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;

namespace BiliCopilot.UI.Controls.Message;

/// <summary>
/// 消息页面侧边栏主体.
/// </summary>
public sealed partial class MessagePageSideBody : MessagePageControlBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MessagePageSideBody"/> class.
    /// </summary>
    public MessagePageSideBody() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        // 卸载时把 ItemsSource 摘掉了（断开「detached repeater 收到集合变更」这条崩溃边，
        // 见 microsoft-ui-xaml#12488），而 XAML 里是 x:Bind（OneTime）：ViewModel 与集合引用
        // 不变就不会重新求值。重挂回来必须手动接上，否则整条分区列表是空的。
        // 同样的处理见 SearchSideBody / PopularSideBody。
        if (SectionView.ItemsSource is null && ViewModel.Sections is { Count: > 0 } sections)
        {
            SectionView.ItemsSource = sections;
        }

        ViewModel.SectionInitialized += OnSectionInitialized;
        ViewModel.ChatSessionsUpdated += OnChatSessionsUpdatedAsync;
        SectionView.SelectionChanged += OnSectionSelectionChanged;
        SectionView.ScrollView.ViewChanged += OnViewChanged;
        CheckSectionSelection();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        SectionView.ItemsSource = default;
        ViewModel.SectionInitialized -= OnSectionInitialized;
        ViewModel.ChatSessionsUpdated -= OnChatSessionsUpdatedAsync;
        SectionView.SelectionChanged -= OnSectionSelectionChanged;
        SectionView.ScrollView.ViewChanged -= OnViewChanged;
    }

    private void OnSectionInitialized(object? sender, EventArgs e)
        => CheckSectionSelection();

    private void OnSectionSelectionChanged(ItemsView sender, ItemsViewSelectionChangedEventArgs args)
    {
        var item = sender.SelectedItem as IMessageSectionDetailViewModel;
        ViewModel.SelectSectionCommand.Execute(item);
    }

    private void OnViewChanged(ScrollView sender, object args)
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (SectionView.ScrollView.ExtentHeight - SectionView.ScrollView.ViewportHeight - SectionView.ScrollView.VerticalOffset <= 240)
            {
                ViewModel.LoadChatSessionsCommand.Execute(default);
            }
        });
    }

    private async void OnChatSessionsUpdatedAsync(object? sender, EventArgs e)
    {
        await Task.Delay(500);
        CheckChatSessionCount();
    }

    private void CheckSectionSelection()
    {
        if (ViewModel.CurrentSection is not null)
        {
            SectionView.Select(ViewModel.Sections.IndexOf(ViewModel.CurrentSection));
        }
    }

    private void CheckChatSessionCount()
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (SectionView.ScrollView.ScrollableHeight <= 240 && ViewModel is not null)
            {
                ViewModel.LoadChatSessionsCommand.Execute(default);
            }
        });
    }
}
