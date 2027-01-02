// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using CommunityToolkit.Mvvm.ComponentModel;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core.Enums;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 设置页面视图模型.
/// </summary>
public sealed partial class SettingsPageViewModel
{
    private bool _isInitialized;
    private string? _initialCustomLibMpvPath;
    private bool _cdnLatencyTestRunning;
    private bool _cdnLatencyDialogOpen;

    [ObservableProperty]
    public partial bool IsRestartTipShown { get; set; }

    [ObservableProperty]
    public partial ElementTheme AppTheme { get; set; }

    /// <summary>系统已安装字体名列表（设置在「字体」页）.</summary>
    [ObservableProperty]
    public partial string[] UiFontFamilyOptions { get; set; }

    [ObservableProperty]
    public partial int UiLatinFontIndex { get; set; }

    [ObservableProperty]
    public partial int UiChineseFontIndex { get; set; }

    [ObservableProperty]
    public partial string AppThemeText { get; set; }


    [ObservableProperty]
    public partial bool IsAcrylicBackdropEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsSponsorBlockEnabled { get; set; }

    /// <summary>实验性 HTTP/3（QUIC）开关；关闭时保持默认 HTTP/2.</summary>
    [ObservableProperty]
    public partial bool IsExperimentalHttp3Enabled { get; set; }

    [ObservableProperty]
    public partial int MomentVideoLayoutPreset { get; set; }

    [ObservableProperty]
    public partial MomentVideoOpenedMarkStyle MomentVideoOpenedMarkStyle { get; set; }

    [ObservableProperty]
    public partial List<MomentVideoOpenedMarkStyle> MomentVideoOpenedMarkStyleCollection { get; set; }

    [ObservableProperty]
    public partial bool MomentDetailAutoLoop { get; set; }

    [ObservableProperty]
    public partial bool IsAutoPlayNextRecommendVideo { get; set; }

    [ObservableProperty]
    public partial PlayerDisplayMode DefaultPlayerDisplayMode { get; set; }

    [ObservableProperty]
    public partial bool PlayNextWithoutTip { get; set; }

    [ObservableProperty]
    public partial bool EndWithPlaylist { get; set; }

    [ObservableProperty]
    public partial bool IsMpvCustomOptionVisible { get; set; }

    [ObservableProperty]
    public partial PreferCodecType PreferCodec { get; set; }

    [ObservableProperty]
    public partial PreferQualityType PreferQuality { get; set; }

    [ObservableProperty]
    public partial PreferDecodeType PreferDecode { get; set; }

    [ObservableProperty]
    public partial MTCBehavior MTCBehavior { get; set; }

    [ObservableProperty]
    public partial bool GlobalPlayerSpeed { get; set; }

    [ObservableProperty]
    public partial string PackageVersion { get; set; }

    [ObservableProperty]
    public partial string Copyright { get; set; }

    [ObservableProperty]
    public partial bool HideWhenCloseWindow { get; set; }

    [ObservableProperty]
    public partial bool RestoreInvalidFavoriteVideos { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackgroundNotificationToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(IsBackgroundNotificationDetailEnabled))]
    public partial bool IsNotificationEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBackgroundNotificationToggleEnabled))]
    [NotifyPropertyChangedFor(nameof(IsBackgroundNotificationDetailEnabled))]
    public partial bool IsVideoMomentNotificationEnabled { get; set; }


    [ObservableProperty]
    public partial bool IsSeasonUpdateNotificationEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsLiveStartNotificationEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsReplyNotificationEnabled { get; set; }

    [ObservableProperty]
    public partial bool BottomProgressVisible { get; set; }

    [ObservableProperty]
    public partial bool NoP2P { get; set; }

    [ObservableProperty]
    public partial string CdnServer { get; set; }

    [ObservableProperty]
    public partial bool QualityUnlockEnabled { get; set; }

    [ObservableProperty]
    public partial int PlaybackAudioPreference { get; set; }

    [ObservableProperty]
    public partial UnlockQualityPreference UnlockQualityPreference { get; set; } = UnlockQualityPreference.AutoHighest;


    [ObservableProperty]
    public partial string QualityUnlockServer { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool QualityUnlockShareToBackup { get; set; }

    /// <summary>
    /// 是否启用 bilihelper 备用源（默认关闭；开启前需先在 Telegram 群绑定 B 站 UID）.
    /// </summary>
    [ObservableProperty]
    public partial bool QualityUnlockAllowBackupSource { get; set; }

    [ObservableProperty]
    public partial string QualityUnlockHomePage { get; set; } = string.Empty;


    [ObservableProperty]
    public partial string QualityUnlockStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QualityUnlockHistorySummaryText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsQualityUnlockExpanded { get; set; }
    [ObservableProperty]
    public partial bool RememberPlaybackEnhancements { get; set; } = true;

    [ObservableProperty]
    public partial bool PreferWebEngine { get; set; }

    [ObservableProperty]
    public partial bool AutoFallbackToWeb { get; set; }
    [ObservableProperty]
    public partial bool ProxyEnabled { get; set; }

    [ObservableProperty]
    public partial string ProxyServer { get; set; }

    [ObservableProperty]
    public partial string ProxyServerHk { get; set; }

    [ObservableProperty]
    public partial string ProxyServerTw { get; set; }

    [ObservableProperty]
    public partial string ProxyServerCn { get; set; }

    /// <summary>
    /// 媒体字节范围代理（本机回环 Range 代理 + 字节缓存），默认关闭.
    /// </summary>
    [ObservableProperty]
    public partial bool PrefetchProxyEnabled { get; set; }

    /// <summary>
    /// 主动预取（实验性），默认关闭。需要同时打开「媒体字节缓存代理」.
    /// </summary>
    [ObservableProperty]
    public partial bool PrefetchEnabled { get; set; }

    /// <summary>
    /// 预取目标秒数（5 / 10 / 30）.
    /// </summary>
    [ObservableProperty]
    public partial int PrefetchSeconds { get; set; } = 5;

    /// <summary>
    /// 预取秒数下拉框的选中项（0=5s，1=10s，2=30s）.
    /// </summary>
    [ObservableProperty]
    public partial int PrefetchSecondsIndex { get; set; }

    /// <summary>
    /// 预取全局并发上限.
    /// </summary>
    [ObservableProperty]
    public partial int PrefetchMaxConcurrent { get; set; } = 2;

    /// <summary>
    /// 预取账本预算（MiB）.
    /// </summary>
    [ObservableProperty]
    public partial int PrefetchBudgetMiB { get; set; } = 256;

    /// <summary>
    /// 卡片滚出视口后的保留时间（秒）.
    /// </summary>
    [ObservableProperty]
    public partial int PrefetchRetentionSeconds { get; set; } = 30;

    /// <summary>
    /// 计量网络下是否预取.
    /// </summary>
    [ObservableProperty]
    public partial bool PrefetchOnMeteredNetwork { get; set; }

    /// <summary>
    /// 播放中是否暂停其它卡片的预取.
    /// </summary>
    [ObservableProperty]
    public partial bool PrefetchPauseDuringPlayback { get; set; } = true;

    /// <summary>
    /// 画质解锁开着时是否也做预取（默认关：解锁档位可能与本地不一致，预取会白拉）.
    /// </summary>
    [ObservableProperty]
    public partial bool PrefetchWhenQualityUnlocked { get; set; }

    /// <summary>
    /// 预取统计摘要（诊断用）.
    /// </summary>
    [ObservableProperty]
    public partial string PrefetchStatusText { get; set; } = "点右侧「刷新统计」查看当前预取状态";

    [ObservableProperty]
    public partial bool ReplaceCdnEnabled { get; set; }

    [ObservableProperty]
    public partial CdnReplaceMode CdnReplaceMode { get; set; }

    [ObservableProperty]
    public partial bool CdnFilterPort { get; set; }

    [ObservableProperty]
    public partial bool CdnRewriteAkamai { get; set; }

    [ObservableProperty]
    public partial bool CdnStallSwitch { get; set; }

    [ObservableProperty]
    public partial int CdnReplaceModeIndex { get; set; }

    [ObservableProperty]
    public partial int CdnServerIndex { get; set; }

    [ObservableProperty]
    public partial int SponsorServerIndex { get; set; }

    /// <summary>片段数据服务器下拉列表（第一项为自动，其余来自上游节点清单）.</summary>
    [ObservableProperty]
    public partial string[] SponsorServerOptions { get; set; } = [];

    [ObservableProperty]
    public partial string SponsorServerCustom { get; set; }

    [ObservableProperty]
    public partial bool SponsorManualMode { get; set; }

    [ObservableProperty]
    public partial double SponsorMinDuration { get; set; }

    [ObservableProperty]
    public partial bool SponsorIncludeSelfPromo { get; set; }

    [ObservableProperty]
    public partial bool SponsorIncludeIntro { get; set; }

    [ObservableProperty]
    public partial bool SponsorIncludeOutro { get; set; }

    [ObservableProperty]
    public partial bool AdCloudEnabled { get; set; }

    [ObservableProperty]
    public partial string AdCloudUrl { get; set; }

    [ObservableProperty]
    public partial bool AiAdEnabled { get; set; }

    [ObservableProperty]
    public partial bool AiInterestEnabled { get; set; } = true;


    /// <summary>
    /// AI 分析正文的字数上限（20~200）.
    /// </summary>
    [ObservableProperty]
    public partial int AiInterestMaxLength { get; set; } = 120;

    [ObservableProperty]
    public partial bool AiAutoSave { get; set; } = true;

    [ObservableProperty]
    public partial string AiTestStatusText { get; set; }

    [ObservableProperty]
    public partial string AiAdEndpoint { get; set; }

    [ObservableProperty]
    public partial string AiAdKey { get; set; }

    [ObservableProperty]
    public partial string AiAdModel { get; set; }

    /// <summary>
    /// 联网查到的可用模型列表（点「检测可用模型」后填充）.
    /// </summary>
    public ObservableCollection<string> AiModelOptions { get; } = [];

    /// <summary>
    /// 下拉里选中的模型，选中即写回 <see cref="AiAdModel"/>.
    /// </summary>
    [ObservableProperty]
    public partial string AiModelPicked { get; set; }

    /// <summary>可用模型下拉的选中下标；-1 表示未选中.</summary>
    [ObservableProperty]
    public partial int AiModelPickedIndex { get; set; }

    /// <summary>
    /// 检测模型列表的过程状态.
    /// </summary>
    [ObservableProperty]
    public partial string AiModelDetectStatusText { get; set; }

    [ObservableProperty]
    public partial string AiAdPrompt { get; set; }

    [ObservableProperty]
    public partial bool AudioAdEnabled { get; set; }

    [ObservableProperty]
    public partial string DashScopeKey { get; set; }

    [ObservableProperty]
    public partial string DashScopeModel { get; set; }

    [ObservableProperty]
    public partial string AdSkipStatusText { get; set; }

    [ObservableProperty]
    public partial string CdnLatencyText { get; set; }
    [ObservableProperty]
    public partial string CdnPoolStatusText { get; set; }

    /// <summary>
    /// CDN 替换模式可选项.
    /// </summary>
    public List<CdnReplaceMode> CdnReplaceModeCollection { get; set; } = new();

    /// <summary>
    /// 候选 CDN 服务器.
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<string> CdnServerCollection { get; } = new();

    /// <summary>
    /// CDN 节点延迟测试结果（按延迟升序，不可用的排最后）.
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<ViewModels.Items.CdnLatencyItem> CdnLatencyItems { get; } = new();

    [ObservableProperty]
    public partial string DefaultDownloadPath { get; set; }

    [ObservableProperty]
    public partial bool DownloadWithDanmaku { get; set; }

    [ObservableProperty]
    public partial bool OpenFolderAfterDownload { get; set; }

    [ObservableProperty]
    public partial bool UseExternalBBDown { get; set; }

    [ObservableProperty]
    public partial bool OnlyCopyCommandWhenDownload { get; set; }

    [ObservableProperty]
    public partial bool WithoutCredentialWhenGenDownloadCommand { get; set; }

    [ObservableProperty]
    public partial bool FilterAISubtitle { get; set; }

    [ObservableProperty]
    public partial bool IsAIStreamingResponse { get; set; }

    [ObservableProperty]
    public partial bool IsWebDavEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsWebDavEmpty { get; set; }

    [ObservableProperty]
    public partial List<PlayerDisplayMode> PlayerDisplayModeCollection { get; set; }

    [ObservableProperty]
    public partial List<PreferCodecType> PreferCodecCollection { get; set; }

    [ObservableProperty]
    public partial List<PreferQualityType> PreferQualityCollection { get; set; }

    /// <summary>
    /// 画质偏好的可选项（自动最高 / 1080P 60 帧优先，缺少时退高码率）.
    /// </summary>
    [ObservableProperty]
    public partial List<UnlockQualityPreference> UnlockQualityPreferenceCollection { get; set; } = [];

    [ObservableProperty]
    public partial List<PreferDecodeType> PreferDecodeCollection { get; set; }

    [ObservableProperty]
    public partial List<ExternalPlayerType> ExternalPlayerTypeCollection { get; set; }

    [ObservableProperty]
    public partial List<MTCBehavior> MTCBehaviorCollection { get; set; }

    [ObservableProperty]
    public partial bool ShowSearchRecommend { get; set; }

    [ObservableProperty]
    public partial bool IsPopularNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsMomentNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsVideoNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsLiveNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsSearchHomeNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsAnimeNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsCinemaNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsArticleNavVisible { get; set; }

    [ObservableProperty]
    public partial bool IsTopNavShown { get; set; }

    [ObservableProperty]
    public partial ScreenshotAction ScreenshotAction { get; set; }

    [ObservableProperty]
    public partial string? ScreenshotFolderPath { get; set; }

    [ObservableProperty]
    public partial double TempPlaybackRate { get; set; }

    [ObservableProperty]
    public partial bool ScrollAccelerate { get; set; }

    [ObservableProperty]
    public partial bool CacheOnDisk { get; set; }

    [ObservableProperty]
    public partial string? CacheDirDescription { get; set; }

    [ObservableProperty]
    public partial bool HasCustomCacheDir { get; set; }

    [ObservableProperty]
    public partial bool AudioExclusiveEnabled { get; set; }

    [ObservableProperty]
    public partial string AudioPassthroughFormats { get; set; }

    [ObservableProperty]
    public partial bool NvidiaRtxHdrEnabled { get; set; }

    [ObservableProperty]
    public partial bool EnableExperimentalVideoScaler { get; set; }

    [ObservableProperty]
    public partial string VideoScalerStatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? CustomLibMpvPath { get; set; }

    [ObservableProperty]
    public partial bool CanResetLibMpvPath { get; set; }

    [ObservableProperty]
    public partial bool IsMpvExtraSettingExpanded { get; set; }

    [ObservableProperty]
    public partial double MaxVolume { get; set; }

    [ObservableProperty]
    public partial HrSeekType HrSeek { get; set; }

    [ObservableProperty]
    public partial double MaxCacheSize { get; set; }

    [ObservableProperty]
    public partial double MaxBackCacheSize { get; set; }

    [ObservableProperty]
    public partial double MaxCacheSeconds { get; set; }

    /// <summary>
    /// 「网络缓存」是否跟随 mpv 默认（打开后不下发前向缓存与预读秒数）.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCacheManualMode))]
    public partial bool CacheAutoMode { get; set; }

    /// <summary>
    /// 前向缓存 / 预读秒数是否可以手动填（跟着 <see cref="CacheAutoMode"/> 取反）.
    /// </summary>
    public bool IsCacheManualMode => !CacheAutoMode;

    /// <summary>
    /// cache-secs 上限（秒）；0 表示不限制、不下发.
    /// </summary>
    [ObservableProperty]
    public partial double CacheSecsLimit { get; set; }

    /// <summary>
    /// 前后向缓存互相借用（demuxer-donate-buffer）.
    /// </summary>
    [ObservableProperty]
    public partial bool DemuxerDonateBuffer { get; set; }

    /// <summary>
    /// 允许在已缓存范围内直接跳（demuxer-seekable-cache）.
    /// </summary>
    [ObservableProperty]
    public partial bool DemuxerSeekableCache { get; set; }

    /// <summary>
    /// 「缓冲与缓存」这一块是否展开.
    /// </summary>
    [ObservableProperty]
    public partial bool IsCacheAdvancedExpanded { get; set; }

    [ObservableProperty]
    public partial bool UseIntegrationWhenSinglePlayWindow { get; set; }

    [ObservableProperty]
    public partial MpvBuiltInProfile MpvBuiltInProfile { get; set; }

    [ObservableProperty]
    public partial string TotalImageCacheSize { get; set; }

    [ObservableProperty]
    public partial AudioChannelLayoutType PreferAudioChannelLayout { get; set; }

    [ObservableProperty]
    public partial bool IsTotalImageCacheClearEnabled { get; set; }

    [ObservableProperty]
    public partial double StepForwardSecond { get; set; }

    [ObservableProperty]
    public partial double StepBackwardSecond { get; set; }

    [ObservableProperty]
    public partial MpvLogLevel LogLevel { get; set; }

    /// <summary>
    /// 应用日志级别（Serilog 管道，可在运行时切换；与只影响播放器内核的 <see cref="LogLevel"/> 分开）.
    /// </summary>
    [ObservableProperty]
    public partial BiliCopilot.UI.Models.Constants.AppLogLevel AppLogLevel { get; set; }

    [ObservableProperty]
    public partial bool HideMainWindowOnPlay { get; set; }

    /// <summary>
    /// 屏蔽 B 站等级小于 3 的用户的评论与直播弹幕.
    /// </summary>
    [ObservableProperty]
    public partial bool BlockLowLevelUsers { get; set; }

    /// <summary>
    /// 弹幕时间戳跳转提示.
    /// </summary>
    [ObservableProperty]
    public partial bool DanmakuJumpEnabled { get; set; }

    /// <summary>
    /// 弹幕时间戳自动跳过（无需手动点击）.
    /// </summary>
    [ObservableProperty]
    public partial bool DanmakuJumpAutoSkip { get; set; }

    /// <summary>
    /// 是否识别不带前缀的纯时间戳弹幕（如 12:34）.
    /// </summary>
    [ObservableProperty]
    public partial bool DanmakuJumpAllowBareTimestamp { get; set; }

    /// <summary>
    /// 弹幕时间戳最小跳转跨度（秒）.
    /// </summary>
    [ObservableProperty]
    public partial double DanmakuJumpMinDeltaSeconds { get; set; }

    /// <summary>
    /// 弹幕时间戳提示按钮停留时长（秒）.
    /// </summary>
    [ObservableProperty]
    public partial double DanmakuJumpPromptDurationSeconds { get; set; }

    [ObservableProperty]
    public partial string D3D11AdapterName { get; set; }

    [ObservableProperty]
    public partial string VulkanDeviceName { get; set; }

    /// <summary>
    /// GPU设备列表.
    /// </summary>
    public ObservableCollection<string> GpuDevices { get; } = [];

    [ObservableProperty]
    public partial FrameInterpolationMode FrameInterpolationMode { get; set; }

    [ObservableProperty]
    public partial FrameInterpolationFactor FrameInterpolationFactor { get; set; }

    [ObservableProperty]
    public partial FrameInterpolationModel FrameInterpolationModel { get; set; }

    [ObservableProperty]
    public partial int FrameInterpolationPreScale { get; set; }

    [ObservableProperty]
    public partial int FrameInterpolationGpu { get; set; }

    [ObservableProperty]
    public partial string FrameInterpolationOnnxModel { get; set; }

    /// <summary>
    /// 帧插值可选 GPU 名称列表（按真实 DXGI 适配器顺序）.
    /// </summary>
    public ObservableCollection<string> FrameInterpolationGpuOptions { get; } = [];

    // ---------- 弹幕与字幕 ----------

    [ObservableProperty]
    public partial bool IsDanmakuEnabled { get; set; } = true;

    [ObservableProperty]
    public partial double DanmakuOpacity { get; set; } = 0.8;

    [ObservableProperty]
    public partial double DanmakuFontSize { get; set; } = 1.2;

    [ObservableProperty]
    public partial double DanmakuSpeed { get; set; } = 1.2;

    [ObservableProperty]
    public partial double DanmakuArea { get; set; } = 1.0;

    [ObservableProperty]
    public partial double DanmakuOutlineSize { get; set; } = 1.0;

    [ObservableProperty]
    public partial bool IsRollingDanmakuEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool IsTopDanmakuEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool IsBottomDanmakuEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool DanmakuTopToBottom { get; set; } = true;

    [ObservableProperty]
    public partial bool DanmakuTopToRolling { get; set; } = true;

    [ObservableProperty]
    public partial bool DanmakuMergeSimilar { get; set; }

    [ObservableProperty]
    public partial double DanmakuSimilarThreshold { get; set; } = 0.85;

    [ObservableProperty]
    public partial bool DanmakuMergeBadge { get; set; } = true;

    [ObservableProperty]
    public partial bool DanmakuSimilarSameType { get; set; } = true;

    [ObservableProperty]
    public partial double DanmakuMaxVisibleDensity { get; set; }

    [ObservableProperty]
    public partial bool LiveDanmakuLevelFilter { get; set; }

    [ObservableProperty]
    public partial bool LiveDanmakuMedalFilter { get; set; }

    [ObservableProperty]
    public partial bool DanmakuAccountFilterEnabled { get; set; } = true;

    [ObservableProperty]
    public partial bool DanmakuSmartMaskEnabled { get; set; } = true;

    [ObservableProperty]
    public partial string DanmakuAccountFilterStatusText { get; set; } = "尚未同步账号屏蔽规则";

    [ObservableProperty]
    public partial int DanmakuFilterRuleTypeIndex { get; set; }

    [ObservableProperty]
    public partial string NewDanmakuFilterText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string[] DanmakuFilterRuleDisplayItems { get; set; } = [];

    [ObservableProperty]
    public partial int DanmakuFontFamilyIndex { get; set; }

    [ObservableProperty]
    public partial string DanmakuFontFamily { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double DanmakuVariationWeight { get; set; }

    [ObservableProperty]
    public partial double DanmakuVariationWidth { get; set; }

    [ObservableProperty]
    public partial int DanmakuStaticWeight { get; set; }

    [ObservableProperty]
    public partial bool DanmakuHasWeightAxis { get; set; }

    [ObservableProperty]
    public partial bool DanmakuHasWidthAxis { get; set; }

    [ObservableProperty]
    public partial bool DanmakuHasStaticWeightVariants { get; set; }

    [ObservableProperty]
    public partial bool IsSubtitleEnabled { get; set; } = true;

    [ObservableProperty]
    public partial double SubtitleFontSize { get; set; } = 24;

    [ObservableProperty]
    public partial string SubtitleFontFamily { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int SubtitleFontFamilyIndex { get; set; }

    [ObservableProperty]
    public partial string[] SubtitleFontFamilyOptions { get; set; } = ["跟随界面字体"];

}

