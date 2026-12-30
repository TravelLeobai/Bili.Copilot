// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Moment;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.Moment;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 动态页面视图模型.
/// </summary>
public sealed partial class MomentPageViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MomentPageViewModel"/> class.
    /// </summary>
    public MomentPageViewModel(
        IMomentDiscoveryService discoveryService,
        CommentMainViewModel comment)
    {
        _momentDiscoveryService = discoveryService;
        CommentModule = comment;
    }

    [RelayCommand]
    private void Initialize()
    {
        if (Sections?.Count > 0)
        {
            return;
        }

        Sections = new List<IMomentSectionDetailViewModel>
        {
            new VideoMomentSectionDetailViewModel(_momentDiscoveryService),
            new ComprehensiveMomentSectionDetailViewModel(_momentDiscoveryService),
            new LiveMomentSectionDetailViewModel(_momentDiscoveryService),
            new SubscribedSeasonMomentSectionDetailViewModel(this.Get<IFavoriteService>()),
        };

        // 记住上次停在哪一段：老设置只有"是不是视频"，用新键存完整的段类型.
        // 直播段（Live）故意不参与恢复：这一段只要出问题，启动就会崩在它里面，
        // 连主界面都进不来 —— 之前就是被这个坑反复挡住.
        var lastType = Services.AppStateStore.GetInt(Models.Constants.SettingNames.LastMomentSectionType.ToString(), -1);
        var isLastVideoSection = Services.AppStateStore.GetBool(Models.Constants.SettingNames.LastMomentSectionIsVideo.ToString(), true);
        var canRestoreLastType = lastType == (int)Models.Constants.MomentSectionType.Video
            || lastType == (int)Models.Constants.MomentSectionType.Comprehensive
            || lastType == (int)Models.Constants.MomentSectionType.SubscribedSeason;
        var section = canRestoreLastType
            ? Sections.FirstOrDefault(p => (int)p.SectionType == lastType)
            : null;
        section ??= isLastVideoSection
            ? Sections.First()
            : Sections.FirstOrDefault(p => p.SectionType != Models.Constants.MomentSectionType.Live) ?? Sections.First();
        SelectSectionCommand.Execute(section ?? Sections.First());
        this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, () => Initialized?.Invoke(this, EventArgs.Empty));
        Services.StartupTrace.Mark("MomentPage:Initialize:exit");
    }

    [RelayCommand]
    private void SelectSection(IMomentSectionDetailViewModel section)
    {
        if (section is null || section == SelectedSection)
        {
            return;
        }

        SelectedSection = section;
        OnPropertyChanged(nameof(IsLiveSectionSelected));
        var isVideo = section is VideoMomentSectionDetailViewModel;
        Services.AppStateStore.Set(Models.Constants.SettingNames.LastMomentSectionIsVideo.ToString(), isVideo);
        Services.AppStateStore.Set(Models.Constants.SettingNames.LastMomentSectionType.ToString(), (int)section.SectionType);
        SelectedSection.InitializeCommand.Execute(default);
    }

    /// <summary>
    /// 当前是不是"直播"分区（头部据此显示"添加切片 UP"）.
    /// </summary>
    public bool IsLiveSectionSelected => SelectedSection is LiveMomentSectionDetailViewModel;

    [RelayCommand]
    private void ShowComment(MomentInformation data)
    {
        // 打开请求用版本号表达，面板自己负责收起，两边不互相覆盖.
        CommentsOpenVersion++;
        if (CommentModule.Id == data.CommentId)
        {
            return;
        }

        CommentModule.Initialize(
            data.CommentId,
            data.CommentType!.Value,
            Richasy.BiliKernel.Models.CommentSortType.Hot,
            Services.AiBlockedLogService.BuildMomentUrl(data.Id));
        CommentModule.RefreshCommand.Execute(default);
    }

    /// <summary>
    /// 更新动态视频最近打开标记样式.
    /// </summary>
    public void SetVideoOpenedMarkStyle(Models.Constants.MomentVideoOpenedMarkStyle style)
        => Sections?.OfType<VideoMomentSectionDetailViewModel>().FirstOrDefault()?.SetOpenedMarkStyle(style);

    /// <summary>
    /// 取消全部动态分区下尚未完成的 AI 动态过滤任务.
    /// </summary>
    public void CancelPendingFilters()
    {
        if (Sections is null)
        {
            return;
        }

        foreach (var section in Sections)
        {
            switch (section)
            {
                case VideoMomentSectionDetailViewModel video:
                    video.CancelPendingFilters();
                    break;
                case ComprehensiveMomentSectionDetailViewModel comp:
                    comp.CancelPendingFilters();
                    break;
            }
        }
    }
}









