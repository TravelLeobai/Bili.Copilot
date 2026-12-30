// Copyright (c) Bili Copilot. All rights reserved.

using CommunityToolkit.Mvvm.ComponentModel;
using Richasy.BiliKernel.Models.User;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 动态页「订阅合集」侧栏里的单个筛选项.
/// </summary>
public sealed partial class SubscribedSeasonCollectionViewModel : ObservableObject
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SubscribedSeasonCollectionViewModel"/> class.
    /// </summary>
    public SubscribedSeasonCollectionViewModel(
        string seasonId,
        string title,
        Uri? coverUri,
        string authorName,
        Uri? avatarUri,
        bool isAll = false,
        UserProfile? user = null)
    {
        SeasonId = seasonId;
        Title = string.IsNullOrWhiteSpace(title) ? "未命名合集" : title;
        CoverUri = coverUri;
        AuthorName = authorName;
        AvatarUri = avatarUri;
        IsAll = isAll;
        User = user;
    }

    /// <summary>合集 Id；「全部」为空字符串.</summary>
    public string SeasonId { get; }

    /// <summary>合集名称.</summary>
    public string Title { get; }

    /// <summary>合集封面.</summary>
    public Uri? CoverUri { get; }

    /// <summary>UP 主名称.</summary>
    public string AuthorName { get; }

    /// <summary>UP 主头像.</summary>
    public Uri? AvatarUri { get; }

    /// <summary>UP 主资料（用于打开 UP 主空间）.</summary>
    public UserProfile? User { get; }

    /// <summary>是否为「全部订阅合集」项.</summary>
    public bool IsAll { get; }

    /// <summary>是否有真实封面（用于模板里显示/隐藏封面）.</summary>
    public bool HasCover => !IsAll && CoverUri is not null;

    /// <summary>是否有 UP 主头像.</summary>
    public bool HasAvatar => !IsAll && AvatarUri is not null;

    /// <summary>当前是否选中（选中时模板显示强调色边框）.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>刷新中：在原卡片上叠加 shimmer.</summary>
    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }
}
