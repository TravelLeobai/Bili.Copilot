// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Resolvers;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Models;
using Richasy.MpvKernel.Player;
using Richasy.WinUIKernel.Share.Toolkits;
using System.Collections.ObjectModel;
using Windows.Media;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型.
/// </summary>
public sealed partial class PlayerViewModel
{
    private MediaSnapshot _snapshot;
    private PlaybackWatchTracker _watchTracker = new();
    private DateTimeOffset _watchOpenedAt = DateTimeOffset.UtcNow;
    private double _upAffinityRecordedSeconds;
    private double _upAffinityRecordedContentSeconds;
    private bool _watchRecorded;
    private MediaSourceResolverBase? _sourceResolver;
    private IMpvMediaHistoryResolver? _historyResolver;
    private bool _uiElementSetted;
    private bool _isDanmakuInitialized;
    private double _lastSpeed;
    private bool _isCdnRotated;
    private bool _isOpenRecoveryRunning;

    /// <summary>
    /// 上一次真正挂载补帧时的参数签名（mode|factor|model|gpu|prescale|videoId）：
    /// 用来挡掉「初始化恢复 + 载入后重挂」这种同参数重复挂载。
    /// </summary>
    private string? _lastInterpolationSignature;
    private bool _pendingRifeFirstFrame;
    private bool _pendingEnhancementsFirstFrame;
    private MediaSnapshot? _lastCdnResetSnapshot;
    private double? _continuePosition;
    private Windows.Media.Playback.MediaPlayer? _nativeMp;
    private SystemMediaTransportControls? _smtc;
    private double _verticalSubtitlePosition = 100;
    private double _horizontalSubtitlePosition = 100;
    private bool _isRightKeyTripleSpeed;
    private DispatcherQueueTimer? _rightKeyLongPressTimer;
    private DispatcherQueueTimer? _tripleTimer;
    private DateTimeOffset _lastPlayNextOrPrevTime = DateTimeOffset.MinValue;

    private const int RightKeyLongPressDelay = 500;
    private bool _isRightKeyDown;
    private bool _isTlsFailed;
    private DispatcherQueueTimer? _endSettleTimer;

    // 初始化看门狗：任何一步卡住都别让界面永远停在"连接中".
    private DispatcherQueueTimer? _connectWatchdog;

    // 画面输出异常（mpv 丢设备）的恢复状态.
    private bool _isDeviceRecovering;
    private int _deviceRecoverAttempts;
    private double _prevPosition;
    private bool _isBroken;
    private IReadOnlyList<SponsorSegment> _sponsorSegments = Array.Empty<SponsorSegment>();
    private double _lastSponsorSkipPosition = -1;
    private DateTime _lastSponsorSkipTime = DateTime.MinValue;

    /// <summary>
    /// 片段静音状态（是否压过音量 + 原音量）：进出与换集复位都在这里，
    /// 不再用两个裸字段（原来换集只清了片段表，漏清静音标记 → 下一集整集没声音）.
    /// </summary>
    private readonly Services.Sponsor.SponsorMuteState _sponsorMute = new();
    private bool _isSponsorLoading;

    // 应用数据目录只解析一次：LocalFolder 是 WinRT 调用，包在注册/服务被占时会卡死 UI 线程.
    private static readonly Lazy<string?> _localFolderPath = new(ResolveLocalFolderPath, LazyThreadSafetyMode.ExecutionAndPublication);

    // 三个自检开关的快照，每个视频开始时刷一次（见 RefreshAdSkipTestFlags）.
    private bool _wholeVideoAdTest;
    private bool _manualAdSkipTest;
    private bool _forceAutoSkipTest;

    // 跳过提示检查的节流：位置没动够就不重复算.
    private double _lastSponsorCheckPosition = -1;

    public event EventHandler<string> WarningOccurred;
    public event EventHandler ChapterInitialized;
    public event EventHandler<double> ProgressChanged;
    public event EventHandler<MpvCacheStateEventArgs> CacheStateChanged;
    public event EventHandler RequestShowNextTip;
    public event EventHandler RequestHideNextTip;

    public MpvClient? Client { get; private set; }

    /// <summary>
    /// 缓冲实况读取器：数值来自 demuxer-cache-state 事件 + 属性桥现查的两个标量.
    /// 只被统计浮层按 1Hz 读，事件回调里只做一次引用赋值.
    /// </summary>
    private readonly Services.Mpv.MpvCacheStateReader _cacheStateReader = new();

    /// <summary>
    /// mpv 属性桥（内核没给 setter 的那几个缓冲项要走它）；client 换掉时置空重建.
    /// </summary>
    private Services.Mpv.IMpvPropertyBridge? _cacheBridge;

    public PlayerWindow? Window { get; private set; }

    /// <summary>
    /// 是否显示跳过提示（手动模式）
    /// </summary>
    [ObservableProperty]
    public partial bool IsSkipPromptVisible { get; set; }

    /// <summary>
    /// 本次播放是否因设备异常临时回退了着色器/超分（保存的偏好保留）.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEnhancementRecovered { get; set; }

    /// <summary>
    /// 当前提示跳过的片段.
    /// </summary>
    public SponsorSegment? SkipPromptSegment { get; set; }

    /// <summary>
    /// 药丸提示上的文字：剩余时间 + 是哪个来源认出来的 + 广告主.
    /// </summary>
    [ObservableProperty]
    public partial string SkipPromptText { get; set; } = "跳过广告片段";

    public bool IsNextTipShown { get; set; }

    public bool IsNextTipShownInThisMedia { get; set; }

    [ObservableProperty]
    public partial PlayerSurface Player { get; set; }

    [ObservableProperty]
    public partial string? Title { get; set; }

    [ObservableProperty]
    public partial string? PositionText { get; set; }

    [ObservableProperty]
    public partial string? DurationText { get; set; }

    [ObservableProperty]
    public partial bool IsBlackBackgroundVisible { get; set; } = true;

    [ObservableProperty]
    public partial bool IsControlsVisible { get; set; }

    [ObservableProperty]
    public partial bool IsTouchControlsVisible { get; set; }

    [ObservableProperty]
    public partial double CurrentVolume { get; set; }

    [ObservableProperty]
    public partial double PreviewPosition { get; set; }

    [ObservableProperty]
    public partial bool IsProgressChanging { get; set; }

    [ObservableProperty]
    public partial bool IsPreviewProgressChanging { get; set; }

    [ObservableProperty]
    public partial bool IsVolumeChanging { get; set; }

    [ObservableProperty]
    public partial bool IsSpeedChanging { get; set; }

    [ObservableProperty]
    public partial bool IsSourceSelectable { get; set; }

    [ObservableProperty]
    public partial bool IsSubtitleEmpty { get; set; }

    [ObservableProperty]
    public partial string? CacheSpeedText { get; set; }

    [ObservableProperty]
    public partial IPlayerConnectorViewModel? Connector { get; set; }

    [ObservableProperty]
    public partial bool IsPrevButtonEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsNextButtonEnabled { get; set; }

    [ObservableProperty]
    public partial string? PrevButtonToolTip { get; set; }

    [ObservableProperty]
    public partial string? NextButtonToolTip { get; set; }

    [ObservableProperty]
    public partial bool IsVideoNavigationAvailable { get; private set; }

    [ObservableProperty]
    public partial bool IsExtraPanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsHoldingSpeedChanging { get; set; }

    [ObservableProperty]
    public partial bool IsConnecting { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool IsDanmakuEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsDanmakuControlVisible { get; set; }

    [ObservableProperty]
    public partial bool IsDanmakuLoading { get; set; }

    [ObservableProperty]
    public partial SourceItemViewModel? SelectedSource { get; set; }

    /// <summary>
    /// 顶栏显示的实际清晰度文案（跟着真正生效的 qn 走，不跟下拉列表项走）.
    /// </summary>
    [ObservableProperty]
    public partial string ActualQualityText { get; set; } = "自动";

    [ObservableProperty]
    public partial string? BackwardTip { get; set; }

    [ObservableProperty]
    public partial string? ForwardTip { get; set; }

    [ObservableProperty]
    public partial bool UseIntegrationOperation { get; set; }

    [ObservableProperty]
    public partial bool IsSubtitleSettingsVisible { get; set; }

    [ObservableProperty]
    public partial bool IsVerticalScreen { get; set; }

    [ObservableProperty]
    public partial double SubtitlePosition { get; set; }

    [ObservableProperty]
    public partial double SubtitleFontSize { get; set; }

    [ObservableProperty]
    public partial string SubtitleFontFamily { get; set; }

    [ObservableProperty]
    public partial bool IsStatsOverlayShown { get; set; }

    [ObservableProperty]
    public partial double SubtitleDelaySeconds { get; set; }

    [ObservableProperty]
    public partial bool IsBottomProgressBarVisible { get; set; }

    [ObservableProperty]
    public partial bool IsChapterVisible { get; set; }

    [ObservableProperty]
    public partial bool IsSubtitleEnabled { get; set; } = true;

    [ObservableProperty]
    public partial double MaxVolume { get; set; }

    [ObservableProperty]
    public partial bool IsEnd { get; set; }

    [ObservableProperty]
    public partial bool UsingPanscan { get; set; }

    [ObservableProperty]
    public partial bool IsTopMost { get; set; }

    [ObservableProperty]
    public partial bool IsWindowDeactivated { get; set; }

    [ObservableProperty]
    public partial bool IsMute { get; set; }

    [ObservableProperty]
    public partial bool IsDanmakuOptionsVisible { get; set; }

    [ObservableProperty]
    public partial Anime4KMode Anime4KMode { get; set; }

    [ObservableProperty]
    public partial ArtCNNMode ArtCNNMode { get; set; }

    [ObservableProperty]
    public partial Nnedi3Mode Nnedi3Mode { get; set; }

    [ObservableProperty]
    public partial RavuMode RavuMode { get; set; }

    [ObservableProperty]
    public partial VsrScale VsrScale { get; set; }

    /// <summary>
    /// 帧插值（补帧）模式，右键菜单里切换.
    /// </summary>
    [ObservableProperty]
    public partial FrameInterpolationMode FrameInterpolation { get; set; }

    /// <summary>
    /// 补帧倍数（仅 RIFE 生效）：X2 = 插一倍，X3 = 插两倍，X4 = 插三倍.
    /// </summary>
    [ObservableProperty]
    public partial FrameInterpolationFactor FrameInterpolationFactor { get; set; }

    /// <summary>
    /// RIFE 模型档位（Lite=70 / Fast=19 / Quality=68）
    /// </summary>
    [ObservableProperty]
    public partial FrameInterpolationModel FrameInterpolationModel { get; set; }

    /// <summary>
    /// 补帧用的 Vulkan 设备序号（0 = 第一块；多卡机器用它指定 3070）.
    /// </summary>
    [ObservableProperty]
    public partial int FrameInterpolationGpu { get; set; }

    /// <summary>
    /// 补帧预处理高度（0 = 原始分辨率；720 / 540 先缩小再补帧，明显省 GPU）.
    /// </summary>
    [ObservableProperty]
    public partial int FrameInterpolationPreScale { get; set; }

    [ObservableProperty]
    public partial bool HasNvidiaGpu { get; set; }

    [ObservableProperty]
    public partial bool IsClearShaderEnabled { get; set; }

    public bool IsTouching { get; set; }

    public bool IsPopupVisible { get; set; }

    public DateTimeOffset? LastVolumeChangingTime { get; set; }

    public DateTimeOffset? LastProgressChangingTime { get; set; }

    public DateTimeOffset? LastSpeedChangingTime { get; set; }

    public DanmakuRenderViewModel Danmaku { get; } = new();

    public DanmakuSendViewModel DanmakuSend { get; } = GlobalDependencies.Kernel.GetRequiredService<DanmakuSendViewModel>();

    public ObservableCollection<SourceItemViewModel> Sources { get; } = [];

    public ObservableCollection<SubtitleItemViewModel> Subtitles { get; } = [];

    public ObservableCollection<ChapterItemViewModel> Chapters { get; } = [];


    public ObservableCollection<SystemFont> Fonts { get; } = [];
}




