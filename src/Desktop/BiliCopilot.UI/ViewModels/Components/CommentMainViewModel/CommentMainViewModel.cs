// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Comment;
using Richasy.BiliKernel.Models;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 评论主视图模型.
/// </summary>
public sealed partial class CommentMainViewModel : ViewModelBase, IPlayerSectionDetailViewModel
{
    /// <summary>
    /// Initializes a new instance of the <see cref="CommentMainViewModel"/> class.
    /// </summary>
    public CommentMainViewModel(
        ICommentService service,
        ILogger<CommentMainViewModel> logger)
    {
        _service = service;
        _logger = logger;

        Sorts = Enum.GetValues<CommentSortType>().ToList();
    }

    /// <summary>
    /// 重置评论源.
    /// </summary>
    public void Initialize(string sourceId, CommentTargetType targetType, CommentSortType sortType, string? webUrl = null)
    {
        Clear();
        _page = 0;
        Id = sourceId;
        _targetType = targetType;
        _webUrl = webUrl;
        SortType = sortType;
        Initialized?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private async Task TryFirstLoadAsync()
    {
        if (Comments.Count > 0)
        {
            return;
        }

        await LoadItemsAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        var targetId = Id;
        var targetType = _targetType;
        var sortType = SortType;
        Clear();
        _page = 0;
        Id = targetId;
        _targetType = targetType;
        SortType = sortType;
        await LoadItemsAsync();
    }

    [RelayCommand]
    private async Task LoadItemsAsync()
    {
        if (string.IsNullOrEmpty(Id) || IsLoading || _preventLoadMore || IsEmpty)
        {
            return;
        }

        try
        {
            IsLoading = true;
            var view = await _service.GetCommentsAsync(Id, _targetType, SortType, _offset);

            // 先补一页评论原文里的表情映射，装扮表情不在内核表情表里.
            _page++;
            var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
            // 排序必须和列表一致：热门列表取热门前 20，按时间取时间前 20，否则条目对不上号.
            await Services.CommentEmoteEnricher.EnrichAsync(
                Id,
                (int)_targetType,
                _page,
                cookie,
                _logger,
                SortType == CommentSortType.Hot ? 2 : 0);
            _preventLoadMore = view.IsEnd;

            // 「屏蔽低等级用户」开着时才额外拉一次等级：内核的 UserProfile 没有等级字段，
            // 只能按同一页、同一排序取原始 JSON 拿 rpid → current_level。关着时零开销.
            var hiddenRpids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var levelHiddenRpids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var levelHiddenCount = 0;
            if (UserLevelFilter.IsEnabled && !string.IsNullOrEmpty(Id))
            {
                var levels = await Services.CommentLevelEnricher.FetchAsync(
                    Id,
                    (int)_targetType,
                    _page,
                    cookie,
                    _logger,
                    SortType == CommentSortType.Hot ? 2 : 0);
                foreach (var pair in levels)
                {
                    if (UserLevelFilter.ShouldHide(pair.Value))
                    {
                        hiddenRpids.Add(pair.Key);
                        levelHiddenRpids.Add(pair.Key);
                    }
                }
            }

            if (Services.AiCommentFilterService.IsEnabled)
            {
                var candidates = new List<(string Id, string Text)>(view.Comments.Count + 1);
                var commentMeta = new Dictionary<string, (string Text, string Author)>(StringComparer.OrdinalIgnoreCase);
                if (view.TopComment is not null && !hiddenRpids.Contains(view.TopComment.Id))
                {
                    var text = view.TopComment.Content?.Text ?? string.Empty;
                    candidates.Add((view.TopComment.Id, text));
                    commentMeta[view.TopComment.Id] = (text, view.TopComment.User?.User?.Name ?? string.Empty);
                }

                foreach (var item in view.Comments)
                {
                    if (!hiddenRpids.Contains(item.Id))
                    {
                        var text = item.Content?.Text ?? string.Empty;
                        candidates.Add((item.Id, text));
                        commentMeta[item.Id] = (text, item.User?.User?.Name ?? string.Empty);
                    }
                }

                var aiHidden = await Services.AiCommentFilterService.EvaluateBatchDetailedAsync(candidates, _logger);
                foreach (var pair in aiHidden)
                {
                    hiddenRpids.Add(pair.Key);
                    commentMeta.TryGetValue(pair.Key, out var meta);
                    Services.AiBlockedLogService.Record(
                        Services.AiBlockedLogService.KindComment,
                        pair.Key,
                        meta.Text,
                        meta.Author,
                        pair.Value.Reason,
                        pair.Value.Confidence,
                        Services.AiBlockedLogService.BuildCommentUrl(_targetType, Id, pair.Key, _webUrl));
                }

                if (aiHidden.Count > 0)
                {
                    _logger.LogInformation("评论：按「AI/正则低质量评论过滤」隐藏 {Count} 条", aiHidden.Count);
                }

                Services.PlayerSessionStatusBus.Report(
                    Core.PlayerViewModel.SessionCategoryAi,
                    $"评论筛选完成：候选 {candidates.Count} 条，隐藏 {aiHidden.Count} 条");
            }

            // 视频自己的投票（不在任何一条评论里）：只在第一页查一次，之后再翻页不再请求.
            if (!_videoVoteChecked)
            {
                _videoVoteChecked = true;
                await LoadVideoVoteAsync(cookie);
            }

            if (view.TopComment is not null)
            {
                if (hiddenRpids.Contains(view.TopComment.Id))
                {
                    if (levelHiddenRpids.Contains(view.TopComment.Id))
                    {
                        levelHiddenCount++;
                    }
                }
                else
                {
                    TopItem = new CommentDetailViewModel(new CommentItemViewModel(view.TopComment, _service, SetReplyTarget, cookie), ShowMore, _service);
                }
            }

            foreach (var item in view.Comments)
            {
                if (hiddenRpids.Contains(item.Id))
                {
                    if (levelHiddenRpids.Contains(item.Id))
                    {
                        levelHiddenCount++;
                    }

                    continue;
                }

                if (!Comments.Any(p => p.Data.Data.Equals(item)))
                {
                    Comments.Add(new CommentDetailViewModel(new CommentItemViewModel(item, _service, SetReplyTarget, cookie), ShowMore, _service));
                }
            }

            if (levelHiddenCount > 0)
            {
                _logger.LogInformation("评论：按「屏蔽低等级用户」隐藏 {Count} 条（等级 < {Min}）", levelHiddenCount, UserLevelFilter.MinLevel);
            }

            _offset = view.NextOffset;
            ListUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试加载评论时失败");
            _preventLoadMore = true;
        }
        finally
        {
            IsLoading = false;
            IsEmpty = TopItem is null && Comments.Count == 0;
        }
    }

    [RelayCommand]
    private async Task ChangeSortTypeAsync(CommentSortType type)
    {
        SortType = type;
        await RefreshAsync();
    }

    /// <summary>
    /// 视频自己的投票：评论区顶部那张独立卡片。没有就保持 null，卡片不出现.
    /// </summary>
    /// <param name="cookie">登录态.</param>
    /// <returns>任务.</returns>
    private async Task LoadVideoVoteAsync(string cookie)
    {
        try
        {
            var card = await Services.CommentVoteService.Default.GetVideoVoteCardAsync(
                Id,
                (int)_targetType,
                cookie,
                CancellationToken.None);
            VideoVote = card is null
                ? null
                : new CommentVoteViewModel(card, Services.CommentVoteService.Default, () => cookie);
        }
        catch (Exception ex)
        {
            // 卡片拿不到不影响评论本身.
            _logger.LogDebug("视频投票卡片加载失败：{ErrorType}", ex.GetType().Name);
        }
    }

    [RelayCommand]
    private void BackToMain()
        => SelectedItem = default;

    [RelayCommand]
    private async Task SendReplyAsync(string content)
    {
        if (IsReplying || string.IsNullOrEmpty(content))
        {
            return;
        }

        IsReplying = true;
        content = content.Trim();
        var replyCommentId = _replyItem is null ? "0" : _replyItem.Data.Id;
        try
        {
            await _service.SendTextCommentAsync(content, Id, _targetType, "0", replyCommentId);
            this.Get<AppViewModel>().ShowTipCommand.Execute(("评论已发送", InfoType.Success));
            if (SortType == CommentSortType.Time)
            {
                await Task.Delay(500);
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "回复评论时出错");
            this.Get<AppViewModel>().ShowTipCommand.Execute(($"评论发送失败：{ex.Message}", InfoType.Error));
        }
        finally
        {
            IsReplying = false;
        }
    }

    [RelayCommand]
    private void ResetReplyTarget()
    {
        _replyItem = null;
        ReplyTarget = default;
        ShouldFocusInput = false;
    }

    private void SetReplyTarget(CommentItemViewModel item)
    {
        _replyItem = item;

        // 逐级 ?. ：置顶评论有数据缺字段，直接点 User.User.Name 会抛异常，
        // 命令一抛就等于「点了没反应」.
        var name = item?.Data?.User?.User?.Name;
        _logger.LogInformation("点了回复按钮：rpid={Rpid} 用户={Name}", item?.Data.Id, name);
        ReplyTarget = string.IsNullOrEmpty(name) ? "该用户" : name;

        // 同一个人再点一次时 ReplyTarget 值不变，不发通知面板就毫无反应.
        // 版本号强制通知一次，并让输入框抢焦点，给个能看见的反馈.
        ReplyTargetVersion++;
        ShouldFocusInput = true;
    }

    private void ShowMore(CommentDetailViewModel vm)
        => SelectedItem = vm;

    private void Clear()
    {
        TopItem?.ClearCommand.Execute(default);
        if (Comments is not null)
        {
            foreach (var item in Comments)
            {
                item.ClearCommand.Execute(default);
            }
        }

        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, Comments.Clear);
        _offset = 0;
        _preventLoadMore = false;
        Id = default;
        _targetType = default;
        SortType = default;
        IsEmpty = false;
        TopItem = default;
        SelectedItem = default;
        ResetReplyTarget();
    }
}




