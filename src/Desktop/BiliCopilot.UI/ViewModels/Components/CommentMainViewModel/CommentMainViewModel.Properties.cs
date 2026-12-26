// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Comment;
using Richasy.BiliKernel.Models;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 评论主视图模型.
/// </summary>
public sealed partial class CommentMainViewModel
{
    private readonly ICommentService _service;
    private readonly ILogger<CommentMainViewModel> _logger;

    private bool _preventLoadMore;
    private CommentTargetType _targetType;
    private string? _webUrl;
    private long _offset;

    private int _page;
    private CommentItemViewModel? _replyItem;

    private bool _videoVoteChecked;

    /// <summary>
    /// Gets or sets 视频自己的投票（评论区顶部那张独立卡片）；没有时为 null.
    /// </summary>
    [ObservableProperty]
    public partial CommentVoteViewModel? VideoVote { get; set; }

    [ObservableProperty]
    public partial CommentDetailViewModel? TopItem { get; set; }

    [ObservableProperty]
    public partial CommentDetailViewModel? SelectedItem { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial List<CommentSortType> Sorts { get; set; }

    [ObservableProperty]
    public partial CommentSortType SortType { get; set; }

    [ObservableProperty]
    public partial string ReplyTarget { get; set; }

    /// <summary>
    /// 点过回复按钮的计数.
    /// 光改 ReplyTarget 时，如果目标还是同一个人（值没变）不会触发重绘，
    /// 面板看起来就像没反应；用这个计数保证每次都通知一次.
    /// </summary>
    [ObservableProperty]
    public partial int ReplyTargetVersion { get; set; }

    /// <summary>
    /// 需要把焦点丢进输入框（点回复按钮后给个可见反馈）.
    /// </summary>
    [ObservableProperty]
    public partial bool ShouldFocusInput { get; set; }

    [ObservableProperty]
    public partial bool IsReplying { get; set; }

    /// <summary>
    /// 已初始化.
    /// </summary>
    public event EventHandler Initialized;

    /// <summary>
    /// 列表已更新.
    /// </summary>
    public event EventHandler ListUpdated;

    /// <summary>
    /// 评论列表.
    /// </summary>
    public ObservableCollection<CommentDetailViewModel> Comments { get; } = new();

    /// <summary>
    /// 标识符.
    /// </summary>
    public string Id { get; private set; }

    /// <inheritdoc/>
    public string Title { get; } = ResourceToolkit.GetLocalizedString(StringNames.Comments);
}
