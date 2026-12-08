// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Moment;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 通知视图模型.
/// </summary>
public sealed partial class NotificationViewModel
{
    private readonly ILogger<NotificationViewModel> _logger;
    private readonly IMomentDiscoveryService _momentService;

    // 三个定时器都在 TryStartAsync/EnsureForegroundTimer 里按需创建：
    // 声明成可空是因为「通知总开关关着」时它们根本不会被创建，写死非空只会造出一堆 null! 断言.
    private DispatcherTimer? _timer;
    private DispatcherTimer? _liveTimer;
    private DispatcherTimer? _seasonTimer;
    private bool _isTileSupport;
}