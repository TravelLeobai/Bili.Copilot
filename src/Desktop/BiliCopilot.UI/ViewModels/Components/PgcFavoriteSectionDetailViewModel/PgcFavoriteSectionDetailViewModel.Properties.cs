// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 追番分区详情视图模型.
/// </summary>
public sealed partial class PgcFavoriteSectionDetailViewModel
{
    private readonly IFavoriteService _service;
    private readonly ILogger<PgcFavoriteSectionDetailViewModel> _logger;
    private readonly Dictionary<PgcFavoriteStatus, List<SeasonItemViewModel>> _cache = new();
    private readonly Dictionary<PgcFavoriteStatus, (int, bool)> _offsetCache = new();

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private PgcFavoriteStatus _currentStatus;

    [ObservableProperty]
    private List<PgcFavoriteStatus> _statusList;

    /// <summary>
    /// 分区稳定标识.
    /// 追番/追剧这两个分区没有业务 Id，身份就是它们的 <see cref="Type"/>（枚举，前端固定两个），
    /// 同样不依赖集合索引.
    /// </summary>
    public string SectionKey => $"pgc:{Type}";

    /// <summary>
    /// 分区标题（与侧栏条目上显示的文字同一个来源）.
    /// </summary>
    public string SectionTitle
        => Type == PgcFavoriteType.Cinema
            ? ResourceToolkit.GetLocalizedString(StringNames.MyFavoriteFilm)
            : ResourceToolkit.GetLocalizedString(StringNames.MyFavoriteAnime);

    /// <summary>
    /// 列表已完成更新.
    /// </summary>
    public event EventHandler ListUpdated;

    /// <summary>
    /// 条目列表.
    /// </summary>
    public ObservableCollection<SeasonItemViewModel> Items { get; } = new();

    /// <summary>
    /// 类型.
    /// </summary>
    public PgcFavoriteType Type { get; }
}
