// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using DevWinUI;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Pages.Overlay;

/// <summary>
/// 动态图片详情页导航参数.
/// </summary>
public sealed record MomentDetailNavigationArgs(MomentItemViewModel Moment, int InitialIndex = 0);

/// <summary>
/// 动态图片详情页（左侧 DevWinUI StoriesViewer 展示图片 + 底部点赞/转发；右侧正文 + SelectorBar 评论/点赞/转发）.
/// </summary>
public sealed partial class MomentDetailPage : Page, IParameterPage
{
    private MomentItemViewModel? _moment;
    private CommentMainViewModel? _commentModule;
    private bool _reactionsLoaded;
    private string? _loadedMomentId;

    /// <summary>
    /// Initializes a new instance of the <see cref="MomentDetailPage"/> class.
    /// </summary>
    public MomentDetailPage()
    {
        InitializeComponent();
        _commentModule = this.Get<CommentMainViewModel>();
        CommentPanel.ViewModel = _commentModule;
        Unloaded += OnUnloaded;
    }

    /// <inheritdoc/>
    public void SetParameter(object? parameter)
    {
        MomentItemViewModel? moment = null;
        var initialIndex = 0;

        if (parameter is MomentDetailNavigationArgs args)
        {
            moment = args.Moment;
            initialIndex = args.InitialIndex;
        }
        else if (parameter is MomentItemViewModel direct)
        {
            moment = direct;
        }

        if (moment is null)
        {
            return;
        }

        _moment = moment;
        _reactionsLoaded = false;
        _loadedMomentId = moment.Data.Id;
        BindMomentHeaderAndActions(moment);
        BindStoriesImages(moment, initialIndex);
        InitializeComments(moment);
        DetailTabBar.SelectedItem = CommentsTab;
        SwitchPane("comments");
        _ = LoadReactionsAsync(moment.Data.Id);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ImageStoriesViewer.ItemsSource = null;
    }

    private void BindMomentHeaderAndActions(MomentItemViewModel moment)
    {
        AuthorAvatar.Source = moment.Avatar;
        AuthorNameText.Text = moment.Author ?? string.Empty;
        PublishTipText.Text = moment.Tip ?? string.Empty;

        if (moment.Description is not null && !string.IsNullOrWhiteSpace(moment.Description.Text))
        {
            DescriptionBlock.Text = moment.Description;
            DescriptionBlock.Visibility = Visibility.Visible;
        }
        else
        {
            DescriptionBlock.Text = null!;
            DescriptionBlock.Visibility = Visibility.Collapsed;
        }

        SyncLikeVisual(moment);
    }

    private void SyncLikeVisual(MomentItemViewModel moment)
    {
        LikeButton.IsChecked = moment.IsLiked;
        LikeIcon.IconVariant = moment.IsLiked ? FluentIcons.Common.IconVariant.Filled : FluentIcons.Common.IconVariant.Regular;
        LikeCountText.Text = moment.LikeCount is > 0 ? moment.LikeCount.Value.ToString() : "点赞";
    }

    private void BindStoriesImages(MomentItemViewModel moment, int initialIndex)
    {
        var rawImages = moment.FindInnerContent<IEnumerable<BiliImage>>()?.Where(static i => i?.Uri is not null).ToList() ?? [];
        var stories = new List<StoryItem>(rawImages.Count);
        for (var i = 0; i < rawImages.Count; i++)
        {
            var img = rawImages[i];
            var highRes = ImageUrlToolkit.BuildAspectPreservingSource(img.Uri, 1440) as Uri ?? img.Uri;
            stories.Add(new StoryItem
            {
                Id = $"{moment.Data.Id}-{i}",
                ImageUri = highRes,
                Caption = rawImages.Count > 1 ? $"{i + 1} / {rawImages.Count}" : string.Empty,
            });
        }

        ImageStoriesViewer.ItemsSource = stories;
        if (stories.Count > 0)
        {
            var target = Math.Clamp(initialIndex, 0, stories.Count - 1);
            ImageStoriesViewer.DispatcherQueue?.TryEnqueue(() => ImageStoriesViewer.SelectedIndex = target);
        }
    }

    private void InitializeComments(MomentItemViewModel moment)
    {
        if (_commentModule is null || string.IsNullOrWhiteSpace(moment.Data.CommentId) || moment.Data.CommentType is null)
        {
            return;
        }

        _commentModule.Initialize(moment.Data.CommentId, moment.Data.CommentType.Value, CommentSortType.Hot);
        _ = _commentModule.LoadItemsCommand.ExecuteAsync(default);
    }

    private async Task LoadReactionsAsync(string? momentId)
    {
        if (string.IsNullOrWhiteSpace(momentId) || _reactionsLoaded)
        {
            return;
        }

        ReactionsLoadingRing.IsActive = true;
        ReactionsLoadingRing.Visibility = Visibility.Visible;
        try
        {
            var logger = this.Get<ILogger<MomentDetailPage>>();
            var (likes, forwards) = await MomentReactionService.GetReactionsAsync(momentId, logger);
            if (!string.Equals(_loadedMomentId, momentId, StringComparison.Ordinal))
            {
                return;
            }

            _reactionsLoaded = true;
            LikesListView.ItemsSource = likes;
            ForwardsListView.ItemsSource = forwards;
            LikesEmptyText.Visibility = likes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ForwardsEmptyText.Visibility = forwards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            LikesTab.Text = likes.Count > 0 ? $"点赞 ({likes.Count})" : "点赞";
            ForwardsTab.Text = forwards.Count > 0 ? $"转发 ({forwards.Count})" : "转发";
        }
        finally
        {
            if (string.Equals(_loadedMomentId, momentId, StringComparison.Ordinal))
            {
                ReactionsLoadingRing.IsActive = false;
                ReactionsLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnDetailTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var tag = (sender.SelectedItem as SelectorBarItem)?.Tag as string ?? "comments";
        SwitchPane(tag);
    }

    private void SwitchPane(string tag)
    {
        CommentsPane.Visibility = tag == "comments" ? Visibility.Visible : Visibility.Collapsed;
        LikesPane.Visibility = tag == "likes" ? Visibility.Visible : Visibility.Collapsed;
        ForwardsPane.Visibility = tag == "forwards" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnLikeClick(object sender, RoutedEventArgs e)
    {
        if (_moment is null)
        {
            return;
        }

        await _moment.ToggleLikeCommand.ExecuteAsync(null);
        SyncLikeVisual(_moment);
    }

    private void OnForwardClick(object sender, RoutedEventArgs e)
    {
        _moment?.ForwardCommand.Execute(XamlRoot);
    }

    private void OnAuthorClick(object sender, RoutedEventArgs e)
    {
        _moment?.ShowUserSpaceCommand.Execute(null);
    }
}
