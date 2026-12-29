// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Core;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Article;
using Richasy.BiliKernel.Models.Article;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 文章阅读器页面视图模型.
/// </summary>
public sealed partial class ArticleReaderPageViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ArticleReaderPageViewModel"/> class.
    /// </summary>
    public ArticleReaderPageViewModel(
        IArticleDiscoveryService discovery,
        IArticleOperationService operation,
        ILogger<ArticleReaderPageViewModel> logger,
        CommentMainViewModel comment,
        AIViewModel ai)
    {
        _discoveryService = discovery;
        _operationService = operation;
        _logger = logger;
        CommentModule = comment;
        AI = ai;
    }

    [RelayCommand]
    private async Task InitializeAsync(ArticleIdentifier article)
    {
        Title = article.Title;
        Content = default;
        IsLoading = true;
        IsLoadFailed = false;
        ErrorMessage = string.Empty;
        Article = article;
        IsCommentsOpened = false;
        IsAIOverlayOpened = false;
        CommentModule.Initialize(article.Id, Richasy.BiliKernel.Models.CommentTargetType.Article, Richasy.BiliKernel.Models.CommentSortType.Hot);
        try
        {
            Content = await _discoveryService.GetArticleContentAsync(article);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "主通道加载文章失败，尝试回退抓取 cv={Id}", article.Id);
        }

        if (Content is null)
        {
            try
            {
                Content = await BiliCopilot.UI.Services.ArticleFallbackLoader.TryLoadAsync(article, _logger);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "回退加载文章内容时失败 cv={Id}", article.Id);
            }
        }

        if (Content is not null)
        {
            AI.InjectArticleAsync(Content);
            InitializeUser();
            InitializeStats();
            ArticleInitialized?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            IsLoadFailed = true;
            ErrorMessage = "文章内容加载失败，可能是新版专栏格式暂不支持或文章已被删除。";
        }

        IsLoading = false;
    }

    [RelayCommand]
    private async Task ToggleLikeAsync()
    {
        if (Article is null)
        {
            return;
        }

        var state = !IsLiked;
        try
        {
            await _operationService.ToggleLikeAsync(Article.Value, state ?? false);
            IsLiked = state;
            if (IsLiked ?? false)
            {
                LikeCount++;
            }
            else
            {
                LikeCount--;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换点赞状态时失败");
        }
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (Article is null)
        {
            return;
        }

        var state = !IsFavorited;
        try
        {
            await _operationService.ToggleFavoriteAsync(Article.Value, state ?? false);
            IsFavorited = state;
            if (IsFavorited ?? false)
            {
                FavoriteCount++;
            }
            else
            {
                FavoriteCount--;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "切换收藏状态时失败");
        }
    }

    [RelayCommand]
    private async Task ToggleCommentsAsync()
    {
        IsCommentsOpened = !IsCommentsOpened;

        if (IsCommentsOpened && CommentModule.Comments.Count == 0)
        {
            await CommentModule.LoadItemsCommand.ExecuteAsync(default);
        }
    }

    [RelayCommand]
    private void ShowUserSpace()
        => this.Get<NavigationViewModel>().NavigateToOver(typeof(UserSpacePage), Content.Author.Profile.User);

    [RelayCommand]
    private void ToggleAIOverlayVisibility()
    {
        IsAIOverlayOpened = !IsAIOverlayOpened;
        if (IsAIOverlayOpened)
        {
            AI.InitializeCommand.Execute(default);
        }
        else
        {
            AI.ClearCommand.Execute(default);
        }
    }

    private void InitializeUser()
    {
        if (Content is null)
        {
            return;
        }

        Author = Content.Author.Profile.User.Name;
        Avatar = Content.Author.Profile.User.Avatar.Uri;
        IsVip = Content.Author.Profile.IsVip ?? false;
        IsFollowed = Content.Author.Community.Relation == Richasy.BiliKernel.Models.User.UserRelationStatus.Following;
    }

    private void InitializeStats()
    {
        if (Content is null)
        {
            return;
        }

        IsLiked = Content.IsLiked ?? false;
        IsFavorited = Content.IsFavorited ?? false;
        if (Content.IsLiked is null || Content.IsFavorited is null)
        {
            _logger.LogInformation("文章点赞/收藏状态缺失（viewinfo 未返回），默认按未互动显示 cv={Id} liked={Liked} fav={Fav}", Content.Identifier.Id, Content.IsLiked, Content.IsFavorited);
        }

        LikeCount = Content.CommunityInformation.LikeCount ?? 0;
        CommentCount = Content.CommunityInformation.CommentCount ?? 0;
        FavoriteCount = Content.CommunityInformation.FavoriteCount ?? 0;
    }
}
