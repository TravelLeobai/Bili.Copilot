// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.Services.Favorites;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using CommunityToolkit.Mvvm.Input;
using Humanizer;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.Media;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.ViewModels;
using System.Globalization;
using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.Globalization;
using WinRT;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 视频项视图模型.
/// </summary>
[GeneratedBindableCustomProperty]
public sealed partial class VideoItemViewModel : ViewModelBase<VideoInformation>
{
    private readonly Action<VideoItemViewModel>? _removeAction;
    private readonly VideoFavoriteFolder? _favFolder;
    private readonly Action<VideoItemViewModel>? _playAction;
    private readonly Action<VideoItemViewModel>? _openedAction;

    /// <summary>
    /// 多选态下点行时的回调（由宿主页面注入）。为 null 表示这个列表不支持多选，
    /// 点了照旧播放 —— 其余页面行为完全不变.
    /// </summary>
    private readonly Action<VideoItemViewModel>? _selectionToggle;

    /// <summary>
    /// 标记「不感兴趣」后由列表宿主移除该卡片.
    /// </summary>
    private readonly Action<VideoItemViewModel>? _notInterestedAction;
    private readonly Action<VideoItemViewModel>? _interestedAction;

    private readonly int _favPageNumber;
    private InvalidFavoriteMetadata? _restoredMetadata;

    // 每张卡片构造时都 new CultureInfo 是稳定的分配 + 文化表查找开销（推荐流一屏几十张卡）。
    // zh-CN 是固定常量，主语言按进程首次取值缓存（上游 7c71c1e 的静态文化缓存）；
    // CultureInfo 构造后只读共享是线程安全的，Humanize 仅读取它.
    private static readonly CultureInfo ZhCnCulture = new("zh-CN");
    private static readonly Lazy<CultureInfo> PrimaryLanguageCulture = new(() => new CultureInfo(ApplicationLanguages.Languages[0]));

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoItemViewModel"/> class.
    /// </summary>
    public VideoItemViewModel(
        VideoInformation info,
        VideoCardStyle style,
        Action<VideoItemViewModel> removeAction = default,
        VideoFavoriteFolder? favFolder = default,
        Action<VideoItemViewModel>? playAction = default,
        Action<VideoItemViewModel>? openedAction = default,
        Action<VideoItemViewModel>? selectionToggle = default,
        int favPageNumber = 0,
        bool startAsRestoring = false,
        Action<VideoItemViewModel>? notInterestedAction = default,
        Action<VideoItemViewModel>? interestedAction = default)
        : base(info)
    {
        _removeAction = removeAction;
        _notInterestedAction = notInterestedAction;
        _interestedAction = interestedAction;
        _favFolder = favFolder;
        _playAction = playAction;
        _openedAction = openedAction;
        _selectionToggle = selectionToggle;
        _favPageNumber = favPageNumber;
        Style = style;
        Title = info.Identifier.Title ?? string.Empty;
        Cover = info.Identifier.Cover?.Uri;
        Author = info.Publisher?.User?.Name;
        Avatar = info.Publisher?.User?.Avatar?.Uri;
        Duration = AppToolkit.FormatDuration(TimeSpan.FromSeconds(info.Duration ?? 0));
        PublishRelativeTime = info.PublishTime?.Humanize(culture: PrimaryLanguageCulture.Value);
        PlayCount = info.CommunityInformation?.PlayCount;
        DanmakuCount = info.CommunityInformation?.DanmakuCount;
        LikeCount = info.CommunityInformation?.LikeCount;
        TagName = info.GetExtensionIfNotNull<string?>(VideoExtensionDataId.TagName);
        RecommendReason = info.GetExtensionIfNotNull<string?>(VideoExtensionDataId.RecommendReason);
        Subtitle = info.GetExtensionIfNotNull<string?>(VideoExtensionDataId.Subtitle);
        CollectTime = info.GetExtensionIfNotNull<DateTimeOffset>(VideoExtensionDataId.CollectTime).Humanize(default, ZhCnCulture);
        IsUserValid = info.Publisher?.User is not null;
        // 观看进度直接来自列表接口已经带回来的历史字段（VideoExtensionDataId.Progress，单位秒），
        // 不额外发请求：没有这个字段就是没有观看记录，文本和进度条都保持不显示.
        var progress = info.GetExtensionIfNotNull<int?>(VideoExtensionDataId.Progress);
        var mediaDuration = info.Duration ?? 0;
        if (progress is > 0 && mediaDuration > 0)
        {
            var watched = Math.Min(progress.Value, mediaDuration);
            ProgressText = AppToolkit.FormatDuration(TimeSpan.FromSeconds(watched));
            ProgressRatio = Math.Clamp(watched / mediaDuration, 0, 1);
            IsProgressVisible = true;
        }

        var hasInvalidFlag = info.GetExtensionIfNotNull<bool>(InvalidFavoriteExtensionKeys.IsInvalidFavorite);
        var rawCover = info.Identifier.Cover?.SourceUri?.AbsoluteUri ?? info.Identifier.Cover?.Uri?.AbsoluteUri;
        IsInvalidFavorite = style == VideoCardStyle.Favorite
            && InvalidFavoriteRestoreParser.IsInvalidFavorite(info.Identifier.Title, rawCover, hasInvalidFlag);
        if (IsInvalidFavorite)
        {
            InvalidFavoriteDescription = InvalidFavoriteRestoreParser.NormalizeDescription(
                info.GetExtensionIfNotNull<string?>(VideoExtensionDataId.Description));
            if (startAsRestoring)
            {
                IsRestoringInvalidFavorite = true;
            }
        }

        UpdateInvalidFavoriteVisualState();
        TitleToolTip = BuildTitleToolTip();
        RefreshAiRecommendation(ResolveAiScene(style));
    }

    /// <summary>
    /// 从兴趣推荐服务刷新这张卡片的 AI 推荐理由/置信度（排序完成后调用）.
    /// </summary>
    public void RefreshAiRecommendation(string? scene = null)
    {
        var id = Data?.Identifier.Id;
        Services.AiInterestRecommendationService.TryGetPresentation(id, out var presentation, scene);
        ApplyAiRecommendation(presentation);
    }

    internal void ApplyAiRecommendation(Services.AiInterestRecommendationService.AiRecommendationPresentation? presentation)
    {
        if (presentation?.IsPromoted != true)
        {
            IsAiRecommended = false;
            AiRecommendationText = null;
            return;
        }

        var confidence = (int)Math.Round(Math.Clamp(presentation.Confidence, 0d, 1d) * 100d);
        var reason = (presentation.Reason ?? string.Empty).Trim();
        IsAiRecommended = true;
        AiRecommendationText = string.IsNullOrWhiteSpace(reason)
            ? $"AI 推荐 · 置信度 {confidence}%"
            : $"推荐理由：{reason} · 置信度 {confidence}%";
    }

    private static string? ResolveAiScene(VideoCardStyle style)
        => style switch
        {
            VideoCardStyle.Recommend or VideoCardStyle.Hot => "popular",
            VideoCardStyle.Search => "search",
            VideoCardStyle.PlayerRecommend => "player_recommend",
            _ => null,
        };

    [RelayCommand]
    private void Interested() => SubmitInterestFeedback(true);

    [RelayCommand]
    private void NotInterested() => SubmitInterestFeedback(false);

    private void SubmitInterestFeedback(bool interested)
    {
        if (string.IsNullOrWhiteSpace(Data?.Identifier.Id))
        {
            return;
        }

        _ = Services.AiInterestRecommendationService.SubmitFeedbackAsync(Data, interested);
        IsNotInterested = !interested;
        (interested ? _interestedAction : _notInterestedAction)?.Invoke(this);
        var message = interested ? StringNames.InterestedRecorded : StringNames.NotInterestedRecorded;
        this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(message), InfoType.Information));
    }

    /// <summary>
    /// 来源订阅合集名称（仅动态页「订阅合集」分区使用，显示在视频标题上方）.
    /// </summary>
    public string? CollectionTitle { get; set; }

    internal int FavPageNumber => _favPageNumber;

    internal void SetInvalidFavoriteRestoring(bool isRestoring)
    {
        if (!IsInvalidFavorite)
        {
            return;
        }

        IsRestoringInvalidFavorite = isRestoring;
    }

    internal bool ApplyInvalidFavoriteMetadata(InvalidFavoriteMetadata? metadata)
    {
        if (!IsInvalidFavorite)
        {
            return false;
        }

        if (metadata is not null && metadata.HasRestoredContent)
        {
            _restoredMetadata = metadata;
            if (!string.IsNullOrWhiteSpace(metadata.Title))
            {
                Title = metadata.Title;
            }

            if (metadata.CoverUri is not null)
            {
                Cover = metadata.CoverUri;
            }

            if (!string.IsNullOrWhiteSpace(metadata.Author))
            {
                Author = metadata.Author;
            }

            if (!string.IsNullOrWhiteSpace(metadata.Description))
            {
                InvalidFavoriteDescription = metadata.Description;
            }

            IsInvalidFavoriteRestored = !string.IsNullOrWhiteSpace(metadata.Title) || metadata.CoverUri is not null;
        }

        IsRestoringInvalidFavorite = false;
        TitleToolTip = BuildTitleToolTip();
        return IsInvalidFavoriteRestored;
    }

    partial void OnIsInvalidFavoriteChanged(bool value)
        => UpdateInvalidFavoriteVisualState();

    partial void OnIsRestoringInvalidFavoriteChanged(bool value)
        => UpdateInvalidFavoriteVisualState();

    private void UpdateInvalidFavoriteVisualState()
    {
        OnPropertyChanged(nameof(ShowInvalidFavoriteVisual));
        CoverOpacity = ShowInvalidFavoriteVisual ? 0.60 : 1.0;
        TitleOpacity = ShowInvalidFavoriteVisual ? 0.56 : 1.0;
    }

    [RelayCommand]
    private void Play()
    {
        // 多选态下点行 = 切换选中，不播放。真相在宿主 VM（这里只是转一次手），
        // 没注入回调的列表（收藏/历史/推荐…）行为逐字不变.
        if (IsSelectionMode && _selectionToggle is not null)
        {
            _selectionToggle(this);
            return;
        }

        PlayCore();
    }

    /// <summary>
    /// 跳过「多选态点行 = 选中」的拦截直接播放：宿主用它接键盘 Enter
    /// （多选态下 Enter 仍然是播放，Space 才是选中）.
    /// </summary>
    internal void PlayFromKeyboard() => PlayCore();

    private void PlayCore()
    {
        if (IsInvalidFavorite)
        {
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.InvalidFavoriteCannotPlayTip), InfoType.Warning));
            return;
        }

        _openedAction?.Invoke(this);
        if (_playAction is not null)
        {
            _playAction(this);
            return;
        }

        this.Get<AppViewModel>().OpenPlayerCommand.Execute(new MediaSnapshot(Data));
    }

    [RelayCommand]
    private void PlayInPrivate()
    {
        if (IsInvalidFavorite)
        {
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.InvalidFavoriteCannotPlayTip), InfoType.Warning));
            return;
        }

        _openedAction?.Invoke(this);
        if (_playAction is not null)
        {
            _playAction(this);
            return;
        }

        this.Get<AppViewModel>().OpenPlayerCommand.Execute(new MediaSnapshot(Data, true));
    }

    [RelayCommand]
    private void ShowUserSpace()
    {
        if (Data.Publisher?.User is not null)
        {
            this.Get<NavigationViewModel>().NavigateToOver(typeof(UserSpacePage), Data.Publisher.User);
        }
    }

    [RelayCommand]
    private async Task AddToViewLaterAsync()
    {
        try
        {
            await this.Get<IViewLaterService>().AddAsync(Data.Identifier.Id);
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.AddViewLaterSucceed), InfoType.Success));
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoItemViewModel>>().LogError(ex, "添加稍后再看失败");
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.AddViewLaterFailed), InfoType.Error));
        }
    }

    [RelayCommand]
    private async Task RemoveViewLaterAsync()
    {
        try
        {
            await this.Get<IViewLaterService>().RemoveAsync([Data.Identifier.Id]);
            _removeAction?.Invoke(this);
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoItemViewModel>>().LogError(ex, "移除稍后再看视频失败");
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.FailedToRemoveVideoFromViewLater), InfoType.Error));
        }
    }

    [RelayCommand]
    private async Task RemoveHistoryAsync()
    {
        try
        {
            await this.Get<IViewHistoryService>().RemoveVideoHistoryItemAsync(Data);
            _removeAction?.Invoke(this);
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoItemViewModel>>().LogError(ex, "移除历史记录视频失败");
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.FailedToRemoveVideoFromHistory), InfoType.Error));
        }
    }

    [RelayCommand]
    private async Task RemoveFavoriteAsync()
    {
        try
        {
            await this.Get<IFavoriteService>().RemoveVideoAsync(_favFolder, Data.Identifier);
            _removeAction?.Invoke(this);
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoItemViewModel>>().LogError(ex, "移除收藏视频失败");
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.FailedToRemoveVideoFromFavorite), InfoType.Error));
        }
    }

    [RelayCommand]
    private async Task OpenInBroswerAsync()
    {
        _openedAction?.Invoke(this);
        await Windows.System.Launcher.LaunchUriAsync(GetWebUri()).AsTask();
    }

    [RelayCommand]
    private void CopyUri()
    {
        var dp = new DataPackage();
        dp.SetText(GetWebUri().ToString());
        dp.SetWebLink(GetWebUri());
        Clipboard.SetContent(dp);
        this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.Copied), InfoType.Success));
    }

    [RelayCommand]
    private void Pin()
    {
        var coverText = Data.Identifier.Cover?.Uri?.ToString() ?? Cover?.ToString() ?? string.Empty;
        var pinItem = new PinItem(Data.Identifier.Id, Title, coverText, PinContentType.Video);
        this.Get<PinnerViewModel>().AddItemCommand.Execute(pinItem);
    }

    [RelayCommand]
    private void CopyAvCode()
    {
        var avCode = InvalidFavoriteRestoreParser.TryNormalizePositiveAid(Data.Identifier.Id, out var aid)
            ? $"av{aid}"
            : $"av{Data.Identifier.Id}";
        var dp = new DataPackage();
        dp.SetText(avCode);
        Clipboard.SetContent(dp);
        this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.Copied), InfoType.Success));
    }

    [RelayCommand]
    private void CopyInvalidVideoInfo()
    {
        var metadata = _restoredMetadata ?? new InvalidFavoriteMetadata
        {
            Aid = Data.Identifier.Id,
            BvId = Data.BvId,
            Title = InvalidFavoriteRestoreParser.NormalizeTitle(Title),
            CoverUri = Cover,
            Author = InvalidFavoriteRestoreParser.NormalizeAuthor(Author),
            Description = InvalidFavoriteDescription,
            Source = InvalidFavoriteSource.None,
            ArchiveUri = InvalidFavoriteRestoreParser.BuildArchiveUri(Data.Identifier.Id),
        };

        var formatted = InvalidFavoriteRestoreParser.FormatClipboardInfo(metadata, Title, Author);
        var dp = new DataPackage();
        dp.SetText(formatted);
        Clipboard.SetContent(dp);
        this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.Copied), InfoType.Success));
    }

    [RelayCommand]
    private async Task OpenInBiliPlusAsync()
    {
        var archiveUri = _restoredMetadata?.ArchiveUri
            ?? InvalidFavoriteRestoreParser.BuildArchiveUri(Data.Identifier.Id);
        if (archiveUri is not null)
        {
            await Windows.System.Launcher.LaunchUriAsync(archiveUri).AsTask();
        }
    }

    [RelayCommand]
    private async Task RetryRestoreInvalidFavoriteAsync()
    {
        if (!IsInvalidFavorite || IsRestoringInvalidFavorite)
        {
            return;
        }

        SetInvalidFavoriteRestoring(true);
        try
        {
            var folder = Services.Media.LikedCoinVideoService.IsSyntheticFolder(_favFolder?.Id) ? null : _favFolder;
            var metadata = await this.Get<IInvalidFavoriteRestoreService>()
                .RestoreSingleAsync(folder, _favPageNumber, Data, forceRefresh: true);
            var restored = ApplyInvalidFavoriteMetadata(metadata);
            this.Get<AppViewModel>().ShowTipCommand.Execute(restored
                ? (ResourceToolkit.GetLocalizedString(StringNames.InvalidFavoriteRestoreSuccessTip), InfoType.Success)
                : (ResourceToolkit.GetLocalizedString(StringNames.InvalidFavoriteRestoreNotFoundTip), InfoType.Information));
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoItemViewModel>>().LogWarning(ex, "手动查询失效收藏视频信息失败");
            ApplyInvalidFavoriteMetadata(null);
            this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.InvalidFavoriteRestoreNotFoundTip), InfoType.Warning));
        }
    }

    private string BuildTitleToolTip()
    {
        if (!IsInvalidFavorite)
        {
            return Title;
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(Title))
        {
            sb.AppendLine(Title.Trim());
        }

        var idParts = new List<string>(2);
        if (InvalidFavoriteRestoreParser.TryNormalizePositiveAid(Data.Identifier.Id, out var aid))
        {
            idParts.Add($"av{aid}");
        }

        var bvid = _restoredMetadata?.BvId ?? Data.BvId;
        if (!string.IsNullOrWhiteSpace(bvid))
        {
            idParts.Add(bvid.Trim());
        }

        if (idParts.Count > 0)
        {
            sb.AppendLine(string.Join(" · ", idParts));
        }

        if (!string.IsNullOrWhiteSpace(InvalidFavoriteDescription))
        {
            sb.Append(InvalidFavoriteDescription.Trim());
        }

        var result = sb.ToString().Trim();
        return string.IsNullOrEmpty(result) ? Title : result;
    }

    private Uri GetWebUri()
    {
        var shortLink = Data.GetExtensionIfNotNull<string>(VideoExtensionDataId.ShortLink);
        return string.IsNullOrEmpty(shortLink) ? new Uri($"https://www.bilibili.com/video/av{Data.Identifier.Id}") : new Uri(shortLink);
    }
}
