// Copyright (c) Bili Copilot. All rights reserved.

using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Comment;
using Richasy.BiliKernel.Models.Appearance;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 评论项视图模型.
/// </summary>
public sealed partial class CommentItemViewModel
{
    private readonly ICommentService _service;
    private readonly ILogger<CommentItemViewModel> _logger;
    private readonly Action<CommentItemViewModel> _markReplyTargetAction;

    [ObservableProperty]
    public partial bool IsLiked { get; set; }

    [ObservableProperty]
    public partial int LikeCount { get; set; }

    /// <summary>
    /// 子评论条数.
    /// </summary>
    public int ChildCount { get; init; }

    /// <summary>
    /// 发布的相对时间.
    /// </summary>
    public string RelativeTime { get; init; }

    /// <summary>
    /// 发布的实际时间.
    /// </summary>
    public string ActualTime { get; init; }

    /// <summary>
    /// 用户头像.
    /// </summary>
    public Uri? Avatar { get; init; }

    /// <summary>
    /// 用户名.
    /// </summary>
    public string UserName { get; init; }

    /// <summary>
    /// 是否为大会员.
    /// </summary>
    public bool IsVip { get; init; }

    /// <summary>
    /// 用户等级.
    /// </summary>
    public int Level { get; init; }

    /// <summary>
    /// 评论附图，没有就是空集合.
    /// </summary>
    public IReadOnlyList<Richasy.BiliKernel.Models.Appearance.BiliImage> Pictures { get; init; } = [];

    /// <summary>
    /// 是否有附图.
    /// </summary>
    public bool HasPictures => Pictures.Count > 0;

    /// <summary>
    /// 是否为置顶评论.
    /// </summary>
    public bool IsTop { get; init; }

    /// <summary>
    /// 内容.
    /// </summary>
    public EmoteText Content { get; init; }

    /// <summary>
    /// 渲染用的正文：带投票占位符时是把 <c>{vote:ID}</c> 剥掉之后的那份，否则就是 <see cref="Content"/> 本身.
    /// </summary>
    public EmoteText? DisplayContent { get; init; }

    /// <summary>
    /// 评论附带的投票，没有时为 null.
    /// </summary>
    public CommentVoteViewModel? Vote { get; init; }

    /// <summary>
    /// 评论是否附带投票.
    /// </summary>
    public bool HasVote => Vote is not null;

    /// <summary>
    /// 拉评论时用到的登录态；投票沿用它，不另外再取一次.
    /// </summary>
    public string Cookie { get; set; } = string.Empty;
}
