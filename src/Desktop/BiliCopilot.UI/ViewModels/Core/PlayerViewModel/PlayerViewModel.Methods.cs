// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Forms;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Resolvers;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Mpv;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;
using Humanizer;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Richasy.BiliKernel.Bili.Media;
using Richasy.BiliKernel.Models.Media;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core;
using Richasy.MpvKernel.Core.Enums;
using Richasy.MpvKernel.Core.Models;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.Media;
using Windows.Storage.Streams;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型.
/// </summary>
public sealed partial class PlayerViewModel
{
    /// <summary>
    /// 初始化播放器.
    /// </summary>
    /// <returns><see cref="Task"/>.</returns>
    private async Task InitializeInternalAsync()
    {
        // 每个视频的开始都会走到这里（InitializeCoreAsync 里调用）：把位置回调链要用的设置与
        // 缓存刷一遍。位置回调每秒跑几十次，那里只允许读字段，不能再碰 WinRT.
        RefreshTickPathCache();
        StopMpvEventPump(cancelPending: false);

        if (Connector is null)
        {
            Connector = _snapshot.Type switch
            {
                BiliMediaType.Video => new VideoConnectorViewModel(this),
                BiliMediaType.Pgc => new PgcConnectorViewModel(this),
                _ => default,
            };

            if (Connector != null)
            {
                Connector.PlaylistInitialized += OnConnectorPlaylistInitialized;
                Connector.NewMediaRequest += OnConnectorNewMediaRequest;
                Connector.RequestOpenExtraPanel += OnRequestOpenExtraPanel;
                Connector.PropertiesUpdated += OnConnectorPropertiesUpdated;
            }
        }

        Subtitles.Clear();
        IsSubtitleEmpty = true;
        // 性能探针（三级）：检查点，进 PERFWM3:layout 的 detail 时间线（连接器已就绪）.
        Services.PerfWidgetMountTrace.Mark("connector-ready");

        if (Client?.IsDisposed != false)
        {
            // 隔离中的超时实例已达上限：不能安全新建 mpv，改用独立网页播放器（由 InitializeCoreAsync 的回落分支接住）.
            if (!CanCreateNewMpvClient())
            {
                Services.PlayerLifecycle.Log(
                    "mpv-isolate",
                    $"PlayerVM#{LifecycleId}",
                    $"cannot-create-new isolated={IsolatedMpvCount()}/{MaxIsolatedMpvInstances} → web fallback");
                throw new InvalidOperationException("隔离的 mpv 实例已达上限，无法安全新建，改用独立网页播放器");
            }

            // 性能探针（三级）：检查点，用来量 Windows.Media.Playback.MediaPlayer + SMTC 这段同步开销.
            Services.PerfWidgetMountTrace.Mark("native-mp-create");

            // 这段在「重建 client」时会再跑一遍（拆 surface 连带销毁 client 后的重建，见 InitializeCoreAsync）。
            // 旧 MediaPlayer 不先摘掉的话：
            //   · 旧实例仍挂在系统媒体控制（SMTC）上，两个实例同时响应播放键；
            //   · 旧实例的 ButtonPressed 仍指着本 VM，对象图不出栈。
            // 所以先解绑再换新，保证「重入时每个事件只挂一次」。
            // t199：与 DisposeAsync 共用同一条摘除路径（先摘 SMTC 再释放 MediaPlayer）.
            DetachSmtcAndDisposeMediaPlayer("reinit");

            _nativeMp = new Windows.Media.Playback.MediaPlayer();
            _nativeMp.CommandManager.IsEnabled = false; // 禁用原生播放器的命令管理器.
            _smtc = _nativeMp.SystemMediaTransportControls;
            _smtc.IsEnabled = true; // 启用系统媒体控制.
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.ButtonPressed += OnSmtcButtonPressed;
            Services.PerfWidgetMountTrace.Mark("native-mp-ready");

            // 性能探针（三级）：检查点，用来量 DXGI 适配器枚举这段同步开销.
            Services.PerfWidgetMountTrace.Mark("gpu-names-start");
            var gpuNames = AppToolkit.GetGpuNames();
            Services.PerfWidgetMountTrace.Mark("gpu-names-ready");
            HasNvidiaGpu = gpuNames.Any(p => p.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
            var mpvPath = SettingsToolkit.ReadLocalSetting(SettingNames.CustomLibmpvPath, string.Empty);
            if (string.IsNullOrEmpty(mpvPath) || !File.Exists(mpvPath))
            {
                var architecture = RuntimeInformation.ProcessArchitecture;
                var identifier = architecture == Architecture.Arm64 ? "arm64" : "x64";
                mpvPath = Path.Combine(Package.Current.InstalledPath, "Assets", "libmpv", identifier, "libmpv-2.dll");
            }

            var configPath = string.Empty;
            var decodeType = SettingsToolkit.ReadLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto);
            if (decodeType == PreferDecodeType.Custom)
            {
                configPath = await AppToolkit.EnsureMpvConfigExistAsync();
            }

            // 适配器必须在 client 起来之前定下来：--d3d11-adapter / --vulkan-device 属于 gpu-context 选项，
            // 等 gpu-api 定完再改就是重建输出链（和「运行期改 hwdec 掀掉 VSR」是同一个坑）.
            // 解析只走 GpuMonitor 的 LUID 枚举，不另建一套设备选择；没指定或没命中就跟随 mpv 默认.
            var gpuAdapterPlan = MpvGpuAdapterPolicy.Resolve(
                decodeType,
                !string.IsNullOrEmpty(configPath),
                SettingsToolkit.ReadLocalSetting(SettingNames.D3D11AdapterName, "Auto"),
                SettingsToolkit.ReadLocalSetting(SettingNames.VulkanDeviceName, "Auto"));

            var options = new MpvInitializeOptions
            {
                UseConfig = false,
                LoadScripts = true,
            };

            // 故障注入：用于验证「回落到网页播放器」链路（仅测试时设置环境变量）.
            var forceFail = Environment.GetEnvironmentVariable("BILICOPILOT_FORCE_MPV_FAIL") == "1"
                || File.Exists(Path.Combine(AppContext.BaseDirectory, "force_mpv_fail.flag"));
            if (forceFail)
            {
                throw new InvalidOperationException("已按测试开关模拟 mpv 初始化失败");
            }

            // mpv 的 "Device lost / DXGI_ERROR_DEVICE_RESET" 是 Client 这一层打出来的（不是 MpvPlayer），
            // 所以 client 的 logger 也得包上，否则恢复逻辑收不到信号.
            var clientWatch = Services.PlayerLifecycle.Begin($"PlayerVM#{LifecycleId}", "create-mpv-client");
            // 性能探针（三级）：检查点，进 PERFWM3:layout 的 detail 时间线（client 创建之前的同步活到此为止）.
            Services.PerfWidgetMountTrace.Mark("mpv-client-create-start");
            Client = await MpvClient.CreateAsync(mpvPath, options, logger: new MpvLogWatcher(logger, OnMpvSuspectLog, OnRifeResizeLog));

            // 新 client = 新一代：旧的（已排队/在飞的）调用全部失效，新的调用用新代号.
            BumpClientGeneration("新建 mpv client");
            Services.PlayerLifecycle.End($"PlayerVM#{LifecycleId}", "create-mpv-client", clientWatch);

            // 真实适配器身份下发：值是 DXGI 枚举里读到的描述名（不是用户原始输入），
            // mpv 用同一个名字就能落到同一块卡；未命中时 Effective* 为 null，保持 mpv 默认.
            // 这一步只钉渲染/解码设备，gpu-api/hwdec 仍在下面按解码模式下发，两者互不覆盖.
            // 下发失败只降级成「跟随默认」并留日志：适配器选错不该把整个播放链带崩.
            try
            {
                if (gpuAdapterPlan.EffectiveD3D11Adapter is { Length: > 0 } d3d11Adapter)
                {
                    await Client.SetD3D11AdapterAsync(d3d11Adapter);
                }
                else if (gpuAdapterPlan.EffectiveVulkanDevice is { Length: > 0 } vulkanDevice)
                {
                    await Client.SetVulkanDeviceAsync(vulkanDevice);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "播放器：下发 GPU 适配器失败，本次跟随 mpv 默认");
            }

            logger.LogInformation(
                "播放器：GPU 适配器 gpu-api={Api} requested={Requested} matched={Matched} applied={Applied} name={Name} luid={Luid}",
                gpuAdapterPlan.GpuApi?.ToString().ToLowerInvariant() ?? "custom-config",
                gpuAdapterPlan.WasPreferredRequested ? "true" : "false",
                gpuAdapterPlan.AdapterMatched ? "true" : "false",
                gpuAdapterPlan.AppliedTarget,
                gpuAdapterPlan.Adapter?.Name ?? "system-default",
                gpuAdapterPlan.Adapter?.LuidText ?? "-");

            if (gpuAdapterPlan.WasPreferredRequested && !gpuAdapterPlan.AdapterMatched)
            {
                logger.LogWarning("播放器：设置里指定的 GPU 适配器没在 DXGI 枚举里找到，本次跟随 mpv 默认（不硬塞名字）");
            }

            // 性能探针（三级）：检查点，进 PERFWM3:layout 的 detail 时间线（区分 mpv client 创建与后面建实例）.
            Services.PerfWidgetMountTrace.Mark("mpv-client-ready");
            Client.ErrorOccurred += OnClientErrorOccurred;
            Client.CacheStateChanged += OnClientCacheStateChanged;

            // 这个分支会再跑一次就说明 client 是新建的（旧的被释放过），
            // 属性桥里存的是旧 handle，必须作废重建，否则后面拿失效句柄去读属性.
            _cacheBridge = null;

            // 新 mpv 实例的滤镜链是空的，之前记录的超分「已生效」状态作废.
            // 两个标志必须一起清：只清 _vsrFilterLive 而留着 _appliedVsrScale，
            // 会让载入后的守卫在「档位相同」时误判命中，跳过本该做的挂载.
            _vsrFilterLive = false;
            _appliedVsrScale = VsrScale.None;
            _vsrMountedTick = 0;
            _vsrRemountAttempts = 0;
            _mpvDeviceLost = false;
            logger.LogInformation("mpv 客户端重建：超分滤镜标志已复位（live=false applied=None），本实例需要重新挂载");

            SetSubtitleDelaySecondsCommand.Execute(SubtitleDelaySeconds);

            // 不再按「记住的 VSR」在创建期预置 d3d11va 解码链：先按用户解码模式正常加载视频，
            // 载入完成后再按每个视频单独应用记住的着色器与超分；预置解码链会让部分片源一开就起不来.
            _vsrDecodePinnedGeneration = -1;

            if (decodeType == PreferDecodeType.Auto)
            {
                await Client.SetVideoOutputAsync(VideoOutputType.GpuNext);
                await Client.SetGpuApiAsync(GpuApiType.D3D11);
                await Client.SetGpuContextAsync(GpuContextType.Auto);
                await Client.SetHardwareDecodeAsync(HardwareDecodeType.Auto);
            }
            else if (decodeType == PreferDecodeType.D3D11)
            {
                await Client.SetVideoOutputAsync(VideoOutputType.GpuNext);
                await Client.SetGpuApiAsync(GpuApiType.D3D11);
                await Client.SetGpuContextAsync(GpuContextType.D3D11);
                await Client.SetHardwareDecodeAsync(HardwareDecodeType.D3D11va);
            }
            else if (decodeType == PreferDecodeType.D3D12)
            {
                await Client.SetVideoOutputAsync(VideoOutputType.GpuNext);
                await Client.SetGpuApiAsync(GpuApiType.D3D11);
                await Client.SetGpuContextAsync(GpuContextType.D3D11);
                await Client.SetHardwareDecodeAsync(HardwareDecodeType.D3D12vaCopy);
            }
            else if (decodeType == PreferDecodeType.NVDEC)
            {
                await Client.SetVideoOutputAsync(VideoOutputType.GpuNext);
                await Client.SetGpuApiAsync(GpuApiType.D3D11);
                await Client.SetGpuContextAsync(GpuContextType.D3D11);
                await Client.SetHardwareDecodeAsync(HardwareDecodeType.Nvdec);
            }
            else if (decodeType == PreferDecodeType.Vulkan)
            {
                await Client.SetVideoOutputAsync(VideoOutputType.GpuNext);
                await Client.SetGpuApiAsync(GpuApiType.Vulkan);
                await Client.SetGpuContextAsync(GpuContextType.WindowsVulkan);
                await Client.SetHardwareDecodeAsync(HardwareDecodeType.Vulkan);
            }
            else if (decodeType == PreferDecodeType.Software)
            {
                await Client.SetHardwareDecodeAsync(HardwareDecodeType.None);
            }

            await Client.SetMuteAsync(IsMute);

            if (!string.IsNullOrEmpty(configPath))
            {
                var configLines = await File.ReadAllLinesAsync(configPath);
                MaxVolume = 130;

                // 查找以 volume-max 开头的行，获取等号后面的数字值.
                var volumeMaxLine = Array.Find(configLines, line => line.TrimStart().StartsWith("volume-max", StringComparison.OrdinalIgnoreCase));
                if (volumeMaxLine != null)
                {
                    // 提取等号后的数字值（等号后可能跟着空格）.
                    var match = Regex.Match(volumeMaxLine, @"=\s*(\d+(\.\d+)?)");
                    if (match.Success && double.TryParse(match.Groups[1].Value, out var maxVolume))
                    {
                        MaxVolume = maxVolume;
                    }
                }

                await Client.SetConfigFileAsync(configPath);
            }
            else
            {
                // 未使用自定义配置文件时，使用附加设置.
                var preferAudioChannelLayout = SettingsToolkit.ReadLocalSetting(SettingNames.PreferAudioChannelLayout, Richasy.MpvKernel.Core.Enums.AudioChannelLayoutType.Auto);
                if (preferAudioChannelLayout != AudioChannelLayoutType.Auto)
                {
                    if (preferAudioChannelLayout == AudioChannelLayoutType.Custom)
                    {
                        await Client.SetAudioChannelLayoutAsync(AudioChannelLayoutType.Custom, ["7.1", "5.1", "stereo"]);
                    }
                    else
                    {
                        await Client.SetAudioChannelLayoutAsync(preferAudioChannelLayout);
                    }
                }

                // 缓冲参数不在这里下发：它现在由 ApplyCacheOptionsAsync 统一处理，
                // 因为这一整段被「只有第一次创建 client」的 if 包着，同窗口换集复用播放器时根本不会重跑，
                // 而且自定义 mpv.conf 的分支会把这一整段跳过。见 ApplyCacheOptionsAsync 的注释.

                var profile = SettingsToolkit.ReadLocalSetting(SettingNames.MpvBuiltInProfile, MpvBuiltInProfile.HighQuality);
                var adapterInfo = MpvRenderProfilePolicy.ResolveAdapterInfo(gpuAdapterPlan, GpuMonitor.Adapters);
                var renderProfile = MpvRenderProfilePolicy.Decide(profile, adapterInfo, hasCustomConfig: false);

                if (renderProfile.UseFast)
                {
                    await Client.SetLoadAutoProfilesAsync(true);
                    await Client.SetBuiltInProfileAsync(nameof(MpvBuiltInProfile.Fast).ToLowerInvariant());
                }

                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Playback | render-profile setting={Setting} applied={Applied} vendor=0x{Vendor:x4} dedicated-mb={DedicatedMb} reason={Reason} adapter-requested={AdapterRequested} adapter-matched={AdapterMatched} adapter-applied={AdapterApplied}",
                        profile.ToString().ToLowerInvariant(),
                        renderProfile.UseFast ? "fast" : "default",
                        adapterInfo.VendorId,
                        adapterInfo.DedicatedMebibytes,
                        renderProfile.Reason,
                        gpuAdapterPlan.WasPreferredRequested ? "true" : "false",
                        gpuAdapterPlan.AdapterMatched ? "true" : "false",
                        gpuAdapterPlan.AppliedTarget);
                }

                var hrSeek = SettingsToolkit.ReadLocalSetting(SettingNames.HrSeek, HrSeekType.Default);
                await Client.SetHrSeekAsync(hrSeek);

                MaxVolume = SettingsToolkit.ReadLocalSetting(SettingNames.MaxVolume, 100d);
                await Client.SetMaxVolumeAsync(Convert.ToInt32(MaxVolume));

                var audioExclusive = SettingsToolkit.ReadLocalSetting(SettingNames.AudioExclusiveEnabled, false);
                await Client.SetAudioExclusiveAsync(audioExclusive);

                var audioSpdif = SettingsToolkit.ReadLocalSetting(SettingNames.AudioPassthroughFormats, string.Empty);
                if (!string.IsNullOrWhiteSpace(audioSpdif))
                {
                    var spdifPath = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "scripts", "bili-audio-spdif.lua");
                    Directory.CreateDirectory(Path.GetDirectoryName(spdifPath)!);
                    var escaped = audioSpdif.Trim().Replace("\\", string.Empty, StringComparison.Ordinal).Replace("'", string.Empty, StringComparison.Ordinal);
                    await File.WriteAllTextAsync(spdifPath, $"local mp = require 'mp'\npcall(function() mp.set_property('audio-spdif', '{escaped}') end)\n");
                    await Client.LoadScriptAsync(spdifPath);
                }

                var rtxHdr = SettingsToolkit.ReadLocalSetting(SettingNames.NvidiaRtxHdrEnabled, false);
                var rtxHdrPath = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "scripts", "bili-rtx-hdr.lua");
                Directory.CreateDirectory(Path.GetDirectoryName(rtxHdrPath)!);
                var rtxHdrLua = rtxHdr && !IsLive
                    ? "local mp = require 'mp'\npcall(function() mp.commandv('vf', 'remove', '@bili-rtx-hdr') end)\npcall(function() mp.commandv('vf', 'add', '@bili-rtx-hdr:d3d11vpp=nvidia-true-hdr=yes') end)\n"
                    : "local mp = require 'mp'\npcall(function() mp.commandv('vf', 'remove', '@bili-rtx-hdr') end)\n";
                await File.WriteAllTextAsync(rtxHdrPath, rtxHdrLua);
                await Client.LoadScriptAsync(rtxHdrPath);
            }

            // 直播临时开 Info，方便看视频轨为什么起不来.
            var logLevel = IsLive ? MpvLogLevel.Info : SettingsToolkit.ReadLocalSetting(SettingNames.MpvLogLevel, MpvLogLevel.Warn);
            await Client.SetLogLevelAsync(logLevel);
            await Client.UseIdleAsync(true);
            await Client.UseKeepOpenAsync(true);
            await Client.SetTlsVerifyAsync(false);
            await Client.SetAutoCreatePlaylistAsync(AutoCreatePlaylistKind.No);

            if (IsLive)
            {
                // 直播流用着色器/超分容易出现设备丢失，这里跳过。
                logger.LogDebug("直播跳过播放增强（着色器/超分）");
            }
            else
            {
                await RestorePlaybackEnhancementsAsync();
            }
        }

        // 缓冲参数在 if 外面：不管这次是刚建 client，还是同窗口换集复用现有播放器
        // （PlayerViewModel.InitializeCoreAsync 里那条 reusePlayer 分支），都会重新下发一遍。
        // 旧实现在 if 里面，换集时完全不重读设置.
        await ApplyCacheOptionsAsync();
        ApplyPlaybackDiagnosticOptions();

        if (_rightKeyLongPressTimer == null)
        {
            _rightKeyLongPressTimer = queue.CreateTimer();
            _rightKeyLongPressTimer.Interval = TimeSpan.FromMilliseconds(RightKeyLongPressDelay);
            _rightKeyLongPressTimer.Tick += OnRightKeyLongPressTimerTick;
        }

        if (_tripleTimer == null)
        {
            _tripleTimer = queue.CreateTimer();
            _tripleTimer.Interval = TimeSpan.FromSeconds(0.2);
            _tripleTimer.Tick += OnTripleTimerTick;
        }
    }

    private void OnRightKeyLongPressTimerTick(DispatcherQueueTimer sender, object args)
    {
        if (_isRightKeyDown && !_isRightKeyTripleSpeed)
        {
            _isRightKeyTripleSpeed = true;
            TripleSpeedCommand.Execute(default);
        }

        _rightKeyLongPressTimer?.Stop();
    }

    private void OnTripleTimerTick(DispatcherQueueTimer sender, object args)
    {
        // 检查鼠标左键是否在按，同时检查键盘右方向键是否在按.
        var isLeftMouseClick = (PInvoke.GetAsyncKeyState(0x01) & 0x8000) != 0;
        var isRightArrowKeyPressed = (PInvoke.GetAsyncKeyState(0x27) & 0x8000) != 0;
        if (IsHoldingSpeedChanging && !isLeftMouseClick && !isRightArrowKeyPressed && !IsTouching)
        {
            RestoreSpeedCommand.Execute(default);
        }
    }

    private void OnConnectorPropertiesUpdated(object? sender, PlayerInformationUpdatedEventArgs e)
    {
        var smtc = _smtc;
        if (smtc is null)
        {
            return;
        }

        var updater = smtc.DisplayUpdater;
        //updater.AppMediaId = GetSnapshotItemId();
        updater.Type = MediaPlaybackType.Video;
        updater.VideoProperties.Title = e.Title;
        updater.VideoProperties.Subtitle = e.Subtitle;
        if (e.Cover is RandomAccessStreamReference streamRef)
        {
            updater.Thumbnail = streamRef;
        }
        else if (e.Cover is Uri uri)
        {
            updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(uri);
        }
        else
        {
            updater.Thumbnail = null;
        }

        updater.Update();

        // 关注/点赞/投币/收藏状态变了，结束页上的按钮要跟着刷新.
        RaiseEndScreenProperties();
    }

    private void OnSmtcButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        queue.TryEnqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (args.Button is SystemMediaTransportControlsButton.Play or SystemMediaTransportControlsButton.Pause)
            {
                PlayPauseCommand.Execute(default);
            }
            else if (args.Button == SystemMediaTransportControlsButton.Next && IsNextButtonEnabled)
            {
                PlayNextCommand.Execute(default);
            }
            else if (args.Button == SystemMediaTransportControlsButton.Previous && IsPrevButtonEnabled)
            {
                PlayPreviousCommand.Execute(default);
            }
        });
    }

    private async Task RestorePlaybackEnhancementsAsync()
    {
        if (Client is null)
        {
            return;
        }

        // 直播不恢复着色器/超分：Anime4K、NNEDI3、VSR 压在直播流上会让视频轨起不来（只剩声音、画面一片白）.
        if (IsLive)
        {
            logger.LogInformation("直播不恢复播放增强（着色器/超分只对点播生效）");
            return;
        }

        var remember = SettingsToolkit.ReadLocalSetting(SettingNames.RememberPlaybackEnhancements, true);
        if (!remember)
        {
            // 关闭「记住」后一律从零开始，并清掉旧值，避免下次打开又冒出来.
            Anime4KMode = Anime4KMode.None;
            ArtCNNMode = ArtCNNMode.None;
            Nnedi3Mode = Nnedi3Mode.None;
            RavuMode = RavuMode.None;
            VsrScale = VsrScale.None;
            SettingsToolkit.WriteLocalSetting(SettingNames.Anime4KMode, Anime4KMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.ArtCNNMode, ArtCNNMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.Nnedi3Mode, Nnedi3Mode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.RavuMode, RavuMode.None);
            SettingsToolkit.WriteLocalSetting(SettingNames.NvidiaVsrScale, VsrScale.None);
            logger.LogInformation("已关闭播放增强记忆，本次不恢复着色器与超分");
            return;
        }

        // 这一段全是「读设置 + 立刻应用」。任何一项读失败都不能让整条恢复流程炸掉：
        // 它在 InitializeInternalAsync 里，抛出去 = mpv 初始化被判失败 = 整场播放回落到网页引擎，
        // 连带画质解锁、空降助手、着色器全部失效（2026-12-02 的 InvalidCastException 就是这么来的）。
        try
        {
            Anime4KMode = ReadEnhancement(SettingNames.Anime4KMode, Anime4KMode.None);
            ArtCNNMode = ReadEnhancement(SettingNames.ArtCNNMode, ArtCNNMode.None);
            Nnedi3Mode = ReadEnhancement(SettingNames.Nnedi3Mode, Nnedi3Mode.None);
            RavuMode = ReadEnhancement(SettingNames.RavuMode, RavuMode.None);
            VsrScale = ReadEnhancement(SettingNames.NvidiaVsrScale, VsrScale.None);
            FrameInterpolation = ReadEnhancement(SettingNames.FrameInterpolation, FrameInterpolationMode.Off);
            FrameInterpolationFactor = ReadEnhancement(SettingNames.FrameInterpolationFactor, FrameInterpolationFactor.X2);
            FrameInterpolationModel = NormalizeFrameInterpolationModel(
                ReadEnhancement(SettingNames.FrameInterpolationModel, FrameInterpolationModel.LiteFp16));
            FrameInterpolationGpu = ReadEnhancementInt(SettingNames.FrameInterpolationGpu, 0);
            FrameInterpolationPreScale = ReadEnhancementInt(SettingNames.FrameInterpolationPreScale, 0);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "读取播放增强设置失败，本次按默认值继续（不影响播放）");
        }

        if (FrameInterpolation != FrameInterpolationMode.Off)
        {
            // 这里只记状态，不真挂：此刻媒体还没载入（Player=false），挂了也是空挂，
            // 载入后会再来一次完整重挂，结果是同一次播放白拆一次链（vf remove/add + vpy 重写 + 模型重载）.
            logger.LogDebug("帧插值：初始化阶段仅恢复状态 {Mode}，等媒体载入后再挂载", FrameInterpolation);
        }

        logger.LogInformation(
            "恢复播放增强：Anime4K={Anime4K} ArtCNN={ArtCNN} NNEDI3={Nnedi3} RAVU={Ravu} VSR={Vsr}",
            Anime4KMode,
            ArtCNNMode,
            Nnedi3Mode,
            RavuMode,
            VsrScale);

        // 这里只恢复记忆状态；不在 client 创建期/视频未加载时碰 mpv 滤镜链.
        // 着色器、VSR、RIFE 都在媒体真正出帧后由 ReapplyRememberedEnhancementsAsync 按视频单独应用.
        CheckClearShaderEnabled();
        logger.LogInformation("播放增强记忆仅恢复状态，等视频加载完成后再按视频应用着色器与超分");
    }
    /// <summary>
    /// 视频真正出帧后，按当前视频单独应用记住的着色器、超分与补帧.
    /// 每次加载/换视频都会重新注册一次首帧回调；开关关掉时不动作.
    /// </summary>
    /// <returns>任务.</returns>
    /// <summary>当前已生效的超分档位（None 表示没开）.</summary>
    private VsrScale _appliedVsrScale = VsrScale.None;

    /// <summary>mpv 里是否已经挂着 NVvsr 滤镜（新实例或换视频后可能丢失）.</summary>
    private bool _vsrFilterLive;

    /// <summary>超分滤镜挂上的时刻（<see cref="Environment.TickCount64"/>），用来区分「首挂失败」和「运行中被判死」.</summary>
    private long _vsrMountedTick;

    /// <summary>本场（同一 mpv 客户端）已经重挂过几次超分；到 1 就不再重试.</summary>
    private int _vsrRemountAttempts;

    /// <summary>挂上多久内被判死算「首挂失败」.</summary>
    private const int VsrFirstMountWindowMs = 5000;

    /// <summary>本场是否已经出现过画面输出设备丢失（设备丢失期间不重挂超分）.</summary>
    private bool _mpvDeviceLost;

    /// <summary>本次媒体加载是否已经因「读不出数据」重载过一次（只做一次，避免重载风暴）.</summary>
    private bool _mediaReadRecovered;

    /// <summary>上一次「读不出数据」的时刻，用来节流（一条错误会连打十几遍）.</summary>
    private long _lastMediaReadFailureTick;

    /// <summary>「读不出数据」自动重载的最小间隔.</summary>
    private const int MediaReadFailureThrottleMs = 2000;

    /// <summary>
    /// 同一场次里最多做几次「先续期、再重载」的恢复（t116 P1）.
    /// <para>
    /// 为什么要有上限：续期成功会把这个闸还给下一次故障（否则第二次故障不再自救），
    /// 但若上游持续坏，「续期成功 → 重载 → 再失败 → 再续期」会变成循环。
    /// 三次足够覆盖「签名过期 + 换集边界」这类真实场景，再坏就该如实报错而不是原地打转。
    /// </para>
    /// </summary>
    private const int MediaRefreshRecoveryLimit = 3;

    /// <summary>本次媒体加载已经用掉几次「续期 + 重载」的恢复额度.</summary>
    private int _mediaRefreshRecoveryCount;

    /// <summary>错误页上是否已经用 Esc 重试过一次（第二次 Esc 才退出播放器）.</summary>
    private bool _errorEscRetried;

    /// <summary>
    /// 解码链是在哪一代 client 上「创建期预置」成超分可用的（hwdec=d3d11va）。
    /// 等于 <see cref="_clientGeneration"/> 时，运行期绝不再下发 gpu-api/hwdec——
    /// 播放中改这两项会让 mpv 重配输出链，把刚挂上的 NVvsr 连同 GPU 上下文一起掀掉（设备丢失）。
    /// </summary>
    private int _vsrDecodePinnedGeneration = -1;

    /// <summary>本场（同一个视频）因超分而发生的设备丢失次数；换视频清零.</summary>
    private int _vsrDeviceLostCount;

    /// <summary>本场是否已因设备丢失暂停超分（≥2 次后置位，换视频才恢复）.</summary>
    private bool _vsrSuspendedForSession;

    /// <summary>本场设备丢失达到这么多次就不再挂超分，断掉「重建 surface → 重挂 → 再丢」的循环.</summary>
    private const int VsrDeviceLostSuspendThreshold = 2;

    internal async Task ReapplyRememberedEnhancementsAsync()
    {
        if (Client is null || IsLive || Player is null || Player.IsWebEngine)
        {
            return;
        }

        if (!SettingsToolkit.ReadLocalSetting(SettingNames.RememberPlaybackEnhancements, true))
        {
            return;
        }

        try
        {
            Anime4KMode = ReadEnhancement(SettingNames.Anime4KMode, Anime4KMode.None);
            ArtCNNMode = ReadEnhancement(SettingNames.ArtCNNMode, ArtCNNMode.None);
            Nnedi3Mode = ReadEnhancement(SettingNames.Nnedi3Mode, Nnedi3Mode.None);
            RavuMode = ReadEnhancement(SettingNames.RavuMode, RavuMode.None);
            VsrScale = ReadEnhancement(SettingNames.NvidiaVsrScale, VsrScale.None);
            FrameInterpolation = ReadEnhancement(SettingNames.FrameInterpolation, FrameInterpolationMode.Off);
            FrameInterpolationFactor = ReadEnhancement(SettingNames.FrameInterpolationFactor, FrameInterpolationFactor.X2);
            FrameInterpolationModel = NormalizeFrameInterpolationModel(
                ReadEnhancement(SettingNames.FrameInterpolationModel, FrameInterpolationModel.LiteFp16));
            FrameInterpolationGpu = ReadEnhancementInt(SettingNames.FrameInterpolationGpu, 0);
            FrameInterpolationPreScale = ReadEnhancementInt(SettingNames.FrameInterpolationPreScale, 0);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "读取播放增强设置失败（重挂路径），本次按默认值继续");
        }

        Interlocked.Exchange(ref _rifeResizeRecoverAttempts, 0);

        // VSR / 着色器 / RIFE 都必须等这次视频真的出帧再挂：加载阶段还没拿到帧流就改滤镜链，
        // 既会拖慢/搞坏起播，也会在空链上初始化 RIFE/VSR 共享纹理导致设备丢失.
        // 每次加载新视频都重新在这里等首帧，出帧后再单独给当前视频应用记住的着色器与超分.
        var mediaReady = _firstFrameLoggedGeneration == _mediaGeneration
            || _firstPositionLoggedGeneration == _mediaGeneration;
        if (!mediaReady)
        {
            _pendingEnhancementsFirstFrame = true;
            _pendingRifeFirstFrame = FrameInterpolation == FrameInterpolationMode.Rife;
            logger.LogInformation(
                "载入后重放：视频尚未真正出帧，暂缓应用记住的着色器/超分（gen={Gen}，VSR={Vsr}，RIFE={Rife}）",
                _mediaGeneration,
                VsrScale,
                FrameInterpolation);
            return;
        }

        _pendingEnhancementsFirstFrame = false;
        if (FrameInterpolation != FrameInterpolationMode.Off)
        {
            _pendingRifeFirstFrame = false;
            await ApplyFrameInterpolationAsync(FrameInterpolation);
        }
        else
        {
            _pendingRifeFirstFrame = false;
        }

        try
        {
            var shaders = GetCombinedShaders();
            if (shaders.Length > 0)
            {
                await TryInvokeClientAsync(c => c.SetShadersAsync(shaders), nameof(MpvClient.SetShadersAsync));
            }

            CheckClearShaderEnabled();

            if (VsrScale != VsrScale.None && FrameInterpolation == FrameInterpolationMode.Rife)
            {
                // RIFE 生效时暂不挂 VSR；ApplyFrameInterpolationAsync 已移除旧 VSR 并置了让路标记.
                _vsrSuppressedForRife = true;
                logger.LogInformation(
                    "载入后重放：RIFE 补帧生效中，暂不挂载 @NVvsr（{Vsr}）；关闭补帧后恢复",
                    VsrScale);
            }
            else if (VsrScale != VsrScale.None)
            {
                // 本场已经因为「被 mpv 判死」重挂过一次：每次载入都再挂一遍，等于每次载入
                // 都往输出链里加删一次滤镜，只会更快把设备搞挂，而且结果还是被判死。
                // 这里停手，日志说明白；用户重新选一次档位（会清掉这个额度）才会再试.
                if (_vsrRemountAttempts >= 1 && !_vsrFilterLive)
                {
                    logger.LogWarning(
                        "载入后重放：超分本场已重挂过一次且再次失效，跳过自动挂载（用户重选档位才会重试），当前 {Vsr}",
                        VsrScale);
                }
                // 超分已经在生效就别再动一遍滤镜链：每次 vf 增删都要重建输出链，
                // 而 d3d11vpp 在重建窗口期最容易把 D3D11 设备搞成 DEVICE_REMOVED/RESET，
                // 一旦 lp/驱动报 device lost，mpv 会直接把 NVvsr 标记失败并摘掉，用户看到的就是「不生效」.
                else if (_vsrFilterLive && _appliedVsrScale == VsrScale)
                {
                    logger.LogInformation(
                        "载入后重放：超分已在生效（{Vsr}，applied={Applied} live={Live}），命中守卫，跳过滤镜增删",
                        VsrScale,
                        _appliedVsrScale,
                        _vsrFilterLive);
                }
                else
                {
                    await ApplyVsrAsync(VsrScale);
                }
            }

            logger.LogInformation(
                "载入后重放着色器/超分：Anime4K={Anime4K} ArtCNN={ArtCNN} NNEDI3={Nnedi3} RAVU={Ravu} VSR={Vsr}",
                Anime4KMode,
                ArtCNNMode,
                Nnedi3Mode,
                RavuMode,
                VsrScale);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "载入后重放着色器/超分失败");
        }
    }

    private void OnClientCacheStateChanged(object? sender, MpvCacheStateEventArgs e)
    {
#if DEBUG
        // 缓冲欠载 / 恢复也算稳定期：这段时间的「停滞」不是要抓的那一种.
        NotifyPlaybackStallSettling();
#endif
        // 事件在 mpv 的事件线程上：这里只把数值记到 reading（一次引用赋值，不加锁），
        // 统计浮层按 1Hz 自己来读，不能在这里刷 UI，也不能每帧刷.
        IReadOnlyList<Services.Mpv.MpvSeekableRangeSnapshot> ranges = e.SeekableRanges is null
            ? Array.Empty<Services.Mpv.MpvSeekableRangeSnapshot>()
            : e.SeekableRanges.Select(range => new Services.Mpv.MpvSeekableRangeSnapshot(range.Start, range.End)).ToList();
        _cacheStateReader.RecordEvent(e.FwBytes, e.FileCacheBytes, e.BofCached, e.EofCached, ranges);
        CacheStateChanged?.Invoke(this, e);
    }

    /// <summary>
    /// 下一场异常播放的定位开关：关闭 mpv 的内置 ytdl hook（B站直链不需要它，避免误触发外部解析），
    /// 同时把 ao 日志级别临时调到 verbose，确认音频 underrun 是否来自 WASAPI 设备缓冲.
    /// </summary>
    private void ApplyPlaybackDiagnosticOptions()
    {
        var bridge = _cacheBridge;
        if (bridge is null)
        {
            logger.LogDebug("跳过播放诊断选项下发：mpv 属性桥不可用");
            return;
        }

        var ytdlOk = bridge.TrySetString("ytdl", "no", out var ytdlError);
        logger.LogInformation(
            "mpv 诊断：ytdl=no {Result}",
            ytdlOk ? "已下发" : $"下发失败（{ytdlError}）");

        var msgOk = bridge.TrySetString("msg-level", "ao=v", out var msgError);
        logger.LogInformation(
            "mpv 诊断：msg-level=ao=v {Result}",
            msgOk ? "已下发" : $"下发失败（{msgError}）");
    }

    /// <summary>
    /// 记录异常播放瞬间的 mpv 状态：audio-buffer / ao / hwdec / VSR 与当时帧率.
    /// 每次媒体代次只记第一条，避免 underrun 连续刷屏；用于判断问题在 WASAPI 缓冲、解码链还是渲染链.
    /// </summary>
    private void LogPlaybackDiagnostics(string reason, string? detail = null)
    {
        var generation = _mediaGeneration;
        if (_lastDiagnosticGeneration == generation)
        {
            return;
        }

        _lastDiagnosticGeneration = generation;
        var bridge = _cacheBridge;
        string audioBuffer;
        if (bridge is not null && bridge.TryGetDouble("audio-buffer", out var bufferSeconds))
        {
            audioBuffer = $"{bufferSeconds:F2}s";
        }
        else if (bridge is not null && bridge.TryGetString("audio-buffer", out var bufferText) && !string.IsNullOrWhiteSpace(bufferText))
        {
            audioBuffer = bufferText;
        }
        else
        {
            audioBuffer = "unknown";
        }

        string ao;
        if (bridge is not null && bridge.TryGetString("current-ao", out var currentAo) && !string.IsNullOrWhiteSpace(currentAo))
        {
            ao = currentAo;
        }
        else if (bridge is not null && bridge.TryGetString("ao", out var aoOption) && !string.IsNullOrWhiteSpace(aoOption))
        {
            ao = aoOption;
        }
        else
        {
            ao = "unknown";
        }

        string hwdec;
        if (bridge is not null && bridge.TryGetString("hwdec", out var hwdecValue) && !string.IsNullOrWhiteSpace(hwdecValue))
        {
            hwdec = hwdecValue;
        }
        else
        {
            hwdec = SettingsToolkit.ReadLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto).ToString();
        }

        string fps;
        if (bridge is not null && bridge.TryGetDouble("estimated-vf-fps", out var estimatedFps) && estimatedFps > 0)
        {
            fps = $"{estimatedFps:F2}";
        }
        else if (bridge is not null && bridge.TryGetDouble("container-fps", out var containerFps) && containerFps > 0)
        {
            fps = $"{containerFps:F2}(container)";
        }
        else
        {
            fps = "unknown";
        }

        logger.LogWarning(
            "播放异常诊断：gen={Gen} reason={Reason} audio-buffer={AudioBuffer} ao={Ao} hwdec={Hwdec} vsr={Vsr} vsrLive={VsrLive} fps={Fps} detail={Detail}",
            generation,
            reason,
            audioBuffer,
            ao,
            hwdec,
            VsrScale,
            _vsrFilterLive,
            fps,
            detail ?? "-");
    }

    /// <summary>
    /// 把「缓冲」这一组 mpv 属性按当前设置下发一遍.
    /// <para>
    /// 与改动之前的区别（三个缺陷）：<br/>
    /// 1. 不再被外层那个 <c>Client?.IsDisposed != false</c>（只有第一次创建 client 才成立）包住：
    ///    每次初始化都调用，同窗口换集复用播放器时也会重新下发，改了设置换一集就生效；<br/>
    /// 2. 三态语义：自动（不下发）/ 显式 0（下发 "0"）/ 用户值。旧实现把 0 当「没设置」跳过，
    ///    于是用户关掉后向缓存也仍在用 mpv 默认的 50MiB；<br/>
    /// 3. 用自定义 mpv.conf 时也会下发：本方法在 <c>SetConfigFileAsync</c> 之后执行，
    ///    同名项以这里下发的值为准（旧实现整段被 else 跳过，内置缓冲设置对自定义用户完全失效）.
    /// </para>
    /// <para>
    /// 下发通道是 <see cref="BiliCopilot.UI.Services.Mpv.MpvPropertyBridge"/>：内核的 MpvClient 没有
    /// <c>cache-secs</c> / <c>demuxer-donate-buffer</c> / <c>demuxer-seekable-cache</c> 的 setter，
    /// 只有直接按属性名下发才能让这几项生效。每一条成功/失败都会写日志（带属性名与值），验收时对日志即可.
    /// </para>
    /// </summary>
    /// <returns><see cref="Task"/>.</returns>
    internal Task ApplyCacheOptionsAsync()
    {
        var client = Client;
        if (client is null || client.IsDisposed)
        {
            logger.LogDebug("跳过缓冲参数下发：mpv client 不可用");
            return Task.CompletedTask;
        }

        _cacheBridge ??= Services.Mpv.MpvPropertyBridge.TryCreate(client, logger);
        if (_cacheBridge is null)
        {
            logger.LogWarning("跳过缓冲参数下发：拿不到可用的 mpv 句柄（MpvClient.Handle）");
            return Task.CompletedTask;
        }

        var decodeType = SettingsToolkit.ReadLocalSetting(SettingNames.PreferDecode, PreferDecodeType.Auto);
        var configSource = decodeType == PreferDecodeType.Custom
            ? Services.Mpv.MpvCacheConfigSource.CustomMpvConf
            : Services.Mpv.MpvCacheConfigSource.BuiltIn;
        var settings = Services.Mpv.MpvCacheSettingsFactory.Create(IsLive, configSource);

        // 换集时先把上一条的缓冲实况清掉，别让统计面板继续显示上一集的数字.
        _cacheStateReader.Reset();

        var result = new Services.Mpv.MpvCacheOptionApplier(_cacheBridge).Apply(settings);

        foreach (var property in result.SkippedAuto)
        {
            logger.LogInformation("缓冲参数按「自动」跳过：{Property}（不下发，跟随 mpv 默认）", property);
        }

        foreach (var attempt in result.Attempts)
        {
            if (attempt.State == Services.Mpv.MpvCacheAttemptState.Sent)
            {
                logger.LogInformation(
                    "缓冲参数已下发：{Property}={Value}（配置来源={Source}）",
                    attempt.Property,
                    attempt.Value,
                    configSource);
            }
            else
            {
                logger.LogWarning(
                    "缓冲参数下发失败：{Property}={Value}，mpv 返回 {Error}（配置来源={Source}）",
                    attempt.Property,
                    attempt.Value,
                    attempt.Error,
                    configSource);
            }
        }

        logger.LogInformation(
            "缓冲参数下发完成：成功 {Sent} 项、失败 {Failed} 项、按自动跳过 {Skipped} 项（配置来源={Source}，直播={IsLive}）",
            result.SentCount,
            result.FailedCount,
            result.SkippedAuto.Count,
            configSource,
            IsLive);

        LogCacheStateReadability();

        return Task.CompletedTask;
    }

    /// <summary>
    /// 探一下 <c>demuxer-cache-state</c> 到底能不能直接读字段，并写一行日志.
    /// t131 起字段值可直接读（本地补了 <c>mpv_free_node_contents</c>），这里把「能读」如实写进日志.
    /// </summary>
    private void LogCacheStateReadability()
    {
        if (_cacheBridge is null)
        {
            return;
        }

        var ok = _cacheBridge.TryProbeNode(Services.Mpv.MpvCachePropertyNames.DemuxerCacheState, out var entries);
        if (ok)
        {
            logger.LogInformation(
                "demuxer-cache-state 可读（NodeMap，{Count} 项）；字段值可直接读（CanReadNodeFields={CanRead}），缓冲明细优先 CacheStateChanged 事件、未到时按需读节点兜底",
                entries,
                _cacheBridge.CanReadNodeFields);
        }
        else
        {
            logger.LogWarning("demuxer-cache-state 读不到；缓冲明细只能等 CacheStateChanged 事件，实际值将显示为「不支持」");
        }
    }

    private async void OnClientErrorOccurred(object? sender, MpvError e)
    {
        // mpv 的错误回调可能比 Player 实例活得久：重建路径里中间有 Player = null 的窗口期，
        // 这期间抛上来的错误会让下面的 Player.Duration 直接空引用（表现为 c0000005 闪退）.
        var player = Player;
        if (player is null || _disposed)
        {
            Services.PlayerLifecycle.Log("error", $"PlayerVM#{LifecycleId}", $"mpv error {e} ignored (no player)");
            return;
        }

        if (e == MpvError.TlsError)
        {
            if (!_isTlsFailed)
            {
                _isTlsFailed = true;
                return;
            }

            return;
        }
        else if (e == MpvError.VoInitFailed)
        {
            // VoInitFailed 也可能是「媒体根本没打开」导致的输出链初始化失败（Failed to open / HTTP error）；
            // 这类不是设备丢失，不能拿去重建着色器/超分（会把问题误判成设备异常并多绕一轮）.
            var lastError = MpvLogWatcher.LastErrorLine;
            if (IsMediaOpenFailure(lastError))
            {
                LogPlaybackDiagnostics("vo-init-media-open", lastError);
                await HandleMediaOpenFailureAsync(lastError ?? "VoInitFailed");
                return;
            }

            LogPlaybackDiagnostics("vo-init-failed", lastError);
            // 视频输出初始化失败时，先回退着色器/超分并重建输出，避免一直白屏.
            await RecoverPlaybackEnhancementsAsync();
        }
        else if (player.Duration < 1)
        {
            if (!_isBroken)
            {
                _isBroken = true;

                // 首次打开失败：先做一次「CDN 重新实测 + 重载」，而不是在原地重放同一条 URL.
                // 原来这里只 RotateHost() 再 ReplayAsync()：RotateHost 只挪了游标，已经解析好的
                // 播放地址没跟着换，重放还是打到同一台坏节点（实测 2026-12-01：upos-sz-mirrorhw
                // 不可用，每次重放都失败）。强制重新实测后重载，才会换到能用的节点.
                if (CanSwitchCdn && CdnAccelerator.StallRecovery && !_isCdnRotated)
                {
                    await SwitchCdnAsync(automatic: true);
                    return;
                }

                // 同 ReplayClientAsync：内核错误回调里发起的重放也要走守卫，否则回落网页播放器
                // 销毁句柄时它还在跑（t94 / t81 21:42 的 SetCurrentPositionAsync AV 就在这条链上）。
                await ReplayClientAsync("首次播放失败重放");
                return;
            }

            // 重试仍然失败，回落到网页播放器（Shaka）.
            if (await TryFallbackToWebEngineAsync(player.Position))
            {
                return;
            }
        }

        queue.TryEnqueue(() =>
        {
            var errorContent = e switch
            {
                MpvError.Nomem => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorNoMemory),
                MpvError.Uninitialized => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorUninitialized),
                MpvError.LoadingFailed => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorLoadingFailed),
                MpvError.AoInitFailed => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorAudioFailed),
                MpvError.VoInitFailed => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorVideoFailed),
                MpvError.NothingToPlay => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorNotingToPlay),
                MpvError.UnknownFormat => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorUnknownFormat),
                MpvError.Unsupported => ResourceToolkit.GetLocalizedString(StringNames.MpvErrorUnsupported),
                _ => default,
            };

            if (!string.IsNullOrEmpty(errorContent) && (player.Duration < 1 || e == MpvError.PassthroughFormatUnsupported))
            {
                // 错误页上除了通用文案，再补上「为什么失败」：mpv 的原始错误行（可能是
                // Could not resolve hostname / HTTP error 502 / Device lost）加上出错时正在用的主机。
                // 原来只有一句「播放失败」，排查得靠翻日志，用户也说不清是什么问题.
                ErrorMessage = BuildPlaybackFailureMessage(errorContent);
            }
            else
            {
                WarningOccurred?.Invoke(this, ResourceToolkit.GetLocalizedString(StringNames.MpvErrorGeneric));
            }

            CheckBlackBackgroundVisible();
        });
    }

    /// <summary>
    /// 处理「媒体打不开」（mpv 报 Failed to open / Could not resolve hostname / 本地代理 502）：
    /// 换一台 CDN 节点重载一次；再失败就把原因写进错误页.
    /// <para>
    /// 为什么要单独一条路：这类失败**不会**触发 MpvError 回调，只能在日志层接住。
    /// 而原来的重试逻辑（RotateHost + ReplayAsync）即使跑起来也没用——它只挪了游标，
    /// 已经解析好的 URL 没变，重放还是打到同一台坏节点。这里改成「强制重新实测排名 + 重载」，
    /// 重载时解析器会按新排名拿到另一个主机.
    /// </para>
    /// </summary>
    /// <param name="message">mpv 的原始错误行.</param>
    /// <returns>任务.</returns>
    private async Task HandleMediaOpenFailureAsync(string message)
    {
        if (_disposed || _isOpenRecoveryRunning)
        {
            return;
        }

        LogPlaybackDiagnostics("media-open-failure", message);

        // 已经换过一次节点还是打不开：先回落网页播放器，别把用户停在错误页上。
        // mpv 报 Could not resolve hostname 这类失败是「这条 CDN 地址在 mpv 侧根本连不上」，
        // 换节点也不一定救得回来（签名绑节点的地址不能换 host），网页播放器走的是另一条链路，能起来就先让它起.
        if (_isCdnRotated)
        {
            logger.LogError("媒体打开失败且换节点后仍失败：{Message}", message);
            if (await TryFallbackToWebEngineAsync())
            {
                logger.LogInformation("媒体打不开，已回落到网页播放器");
                return;
            }

            ErrorMessage = BuildPlaybackFailureMessage(
                ResourceToolkit.GetLocalizedString(StringNames.MpvErrorLoadingFailed));
            return;
        }

        _isOpenRecoveryRunning = true;
        try
        {
            var routes = _sourceResolver?.SelectedRoutes;
            if (CanSwitchCdnForRecovery && (CdnAccelerator.StallRecovery || routes?.Unlocked == true))
            {
                await SwitchCdnAsync(automatic: true);
                return;
            }

            _isCdnRotated = true;
            logger.LogWarning("媒体打开失败（{Detail}）：重新解析并重载播放器", message);
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "媒体打开失败后的重载出错");
        }
        finally
        {
            _isOpenRecoveryRunning = false;
        }
    }

    /// <summary>
    /// 判断 mpv 错误行是不是「媒体根本没打开」，用于把 VoInitFailed 从设备异常里分流出来.
    /// </summary>
    private static bool IsMediaOpenFailure(string? message)
        => !string.IsNullOrWhiteSpace(message)
            && (message.Contains("Failed to open", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Could not resolve hostname", StringComparison.OrdinalIgnoreCase)
                || message.Contains("HTTP error", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
                || message.Contains("No route to host", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Error opening", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 拼出「播放失败」错误页要显示的文字：通用文案 + mpv 原始错误 + 出错主机.
    /// <para>
    /// 只有一句通用文案时，用户和排查的人都看不出是 DNS、TLS、502 还是节点本身坏了；
    /// mpv 的原始错误行（例如 <c>Could not resolve hostname</c>、<c>HTTP error 502</c>）
    /// 才是真线索，这里把它和主机名一起带到界面上.
    /// </para>
    /// </summary>
    /// <param name="headline">本地化的通用错误文案.</param>
    /// <returns>可直接显示的失败说明.</returns>
    private static string BuildPlaybackFailureMessage(string headline)
    {
        var detail = MpvLogWatcher.LastErrorLine;
        if (string.IsNullOrWhiteSpace(detail))
        {
            return headline;
        }

        var reason = detail.Trim();
        const string prefix = "error -";
        if (reason.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            reason = reason[prefix.Length..].Trim();
        }

        if (reason.Length == 0)
        {
            return headline;
        }

        var host = TryExtractMediaHost(reason);
        return string.IsNullOrEmpty(host)
            ? headline + "\n原因：" + reason
            : headline + "\n原因：" + reason + "\n节点：" + host;
    }

    /// <summary>
    /// 从 mpv 错误行里抠出媒体主机名（<c>Failed to open https://host/…</c> 这种形态）.
    /// </summary>
    /// <param name="reason">错误行.</param>
    /// <returns>主机名；拿不到时返回空串.</returns>
    private static string TryExtractMediaHost(string reason)
    {
        var index = reason.IndexOf("http", StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return string.Empty;
        }

        var tail = reason[index..];
        var end = tail.IndexOfAny(['/', ' '], 8);
        var url = end > 0 ? tail[..end] : tail;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
    }

    private async Task ResetPlayerPresenterModeAsync()
    {
        if (Window is null || Window.GetWindow() == null || Window.IsClosed)
        {
            return;
        }

        var currentWindowPresenter = Window!.GetWindow().Presenter.Kind;
        if (currentWindowPresenter == AppWindowPresenterKind.FullScreen)
        {
            await ApplyFullScreenAsync(true);
        }
        else if (currentWindowPresenter == AppWindowPresenterKind.CompactOverlay)
        {
            await ApplyCompactOverlayAsync(true);
        }
    }

    private void CheckFullScreen()
    {
        if (Window is null || Client is null || Window.IsClosed)
        {
            return;
        }

        if (Player.IsFullScreen && Window.GetWindow().Presenter.Kind != AppWindowPresenterKind.FullScreen)
        {
            Window.EnterFullScreen();
        }
        else if (!Player.IsFullScreen && Window.GetWindow().Presenter.Kind == AppWindowPresenterKind.FullScreen)
        {
            Window.ExitFullScreen();
        }
    }

    private void CheckCompactOverlay()
    {
        if (Window is null || Window.IsClosed)
        {
            return;
        }

        if (Player.IsCompactOverlay && Window.GetWindow().Presenter.Kind != AppWindowPresenterKind.CompactOverlay)
        {
            Window.EnterCompactOverlay();
        }
        else if (!Player.IsCompactOverlay && Window.GetWindow().Presenter.Kind == AppWindowPresenterKind.CompactOverlay)
        {
            Window.ExitCompactOverlay();
        }
    }

    private void ShowMainWindow()
    {
        var mainWnd = this.Get<Core.AppViewModel>().Windows.Find(p => p is MainWindow);
        if (!this.Get<Core.AppViewModel>().IsClosed && mainWnd is not null)
        {
            var isMax = PInvoke.IsZoomed(new(Window!.Handle));
            if (!isMax)
            {
                var currentPos = Window!.GetWindow().Position;
                var currentSize = Window.GetWindow().Size;
                if (Window.GetWindow().Presenter.Kind == AppWindowPresenterKind.Overlapped)
                {
                    mainWnd.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(currentPos.X, currentPos.Y, currentSize.Width, currentSize.Height));
                }
            }

            mainWnd.Activate();
        }
    }

    private void CheckBlackBackgroundVisible()
        => IsBlackBackgroundVisible = Player?.IsPlaybackInitialized != true || !string.IsNullOrEmpty(ErrorMessage);

    private void OnWindowSizeChanged(object? sender, Size e)
    {
        queue.TryEnqueue(() =>
        {
            var isVertical = e.Height > e.Width;
            if (isVertical != IsVerticalScreen)
            {
                IsVerticalScreen = isVertical;
                ResetSubtitlePositionCommand.Execute(default);
            }
        });
    }

    private async void OnWindowDestroying(AppWindow sender, object args)
    {
        try
        {
            await HandleWindowDestroyingAsync();
        }
        catch (Exception ex)
        {
            // async void 里抛出去就是未处理异常，直接结束进程：必须自己兜.
            Services.PlayerLifecycle.Log("dispose", $"PlayerVM#{LifecycleId}", $"window destroying failed: {ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 关闭播放窗口的收尾顺序（对照 BiliFluent 的 PlayerWindow / 播放会话定的）：
    /// 1. 先把主窗口还回来（用户看到的应该是主窗口，不是一块黑屏）；
    /// 2. 再取消在飞的初始化并拆播放器；
    /// 3. 集成模式下最后才关主窗口。
    /// 这里不复制它「每次关闭都销毁 mpv 实例」的策略：本项目切视频要靠复用实例才不崩，
    /// 只有窗口真的没了才拆.
    /// </summary>
    /// <returns>任务.</returns>
    private async Task HandleWindowDestroyingAsync()
    {
        var appVM = this.Get<AppViewModel>();
        var hideMainWindowOnPlay = SettingsToolkit.ReadLocalSetting(SettingNames.HideMainWindowOnPlay, true);
        if (hideMainWindowOnPlay && !UseIntegrationOperation)
        {
            ShowMainWindow();
        }
        else if (appVM.Players.Count <= 1 && !appVM.IsMainWindowVisible() && !appVM.IsClosed && !(hideMainWindowOnPlay && UseIntegrationOperation))
        {
            ShowMainWindow();
        }

        StopMpvEventPump(cancelPending: true);
        await DisposeAsync();
        if (UseIntegrationOperation)
        {
            var mainWnd = this.Get<Core.AppViewModel>().Windows.Find(p => p is MainWindow);
            mainWnd?.Close();
        }
    }

    private void TrackWatchedVideo()
    {
        // Player 可能是 null：初始化 20 秒超时那条路会把 Player 置空却**故意不 Dispose** 卡住的
        // surface（见 InitializeCoreAsync 的 TimeoutException 分支），而那个 surface 还连着 mpv，
        // 会继续以 ~60Hz 抛 Position/PlaybackState。2026-11-24 21:31:31 那次实测：超时后旧 surface
        // 继续推事件，116 秒里这里空引用了 6,438 次，把日志整个冲掉。
        var player = Player;
        if (player is null || IsConnecting || _snapshot is null || _snapshot.IsPrivate)
        {
            return;
        }

        // 即使已经超过一分钟并记录了「已看过」，仍要继续累计实际观看秒数，
        // 供 AI 按完成度（实际观看 / 总时长）判断推荐倾向.
        var overOneMinute = _watchTracker.Observe(player.Position, System.Diagnostics.Stopwatch.GetElapsedTime(0),
            player.PlaybackState == MpvPlayerState.Playing, player.PlaybackRate);
        if (!overOneMinute || _watchRecorded)
        {
            return;
        }

        var key = _snapshot.Type switch
        {
            BiliMediaType.Video => $"video_{_snapshot.Video!.Identifier.Id}",
            // _episode 是 EpisodeInformation?（PgcConnectorViewModel.Properties.cs:22），
            // 构造期虽然一定会赋值，但 FindInitialEpisode 可能返回 null，所以这里按可空处理.
            BiliMediaType.Pgc when Connector is PgcConnectorViewModel pgc && pgc._episode is not null
                => $"episode_{pgc._episode.Identifier.Id}",
            _ => null,
        };
        if (key is not null)
        {
            _watchRecorded = true;
            queue.TryEnqueue(() => MomentWatchHistoryToolkit.MarkWatched(key));
        }
    }

    /// <summary>
    /// 把当前视频的实际观看时长 / 总时长交给 AI 兴趣反馈服务（高完成度强化推荐，低完成度供过滤参考）.
    /// 只在切换视频、播放结束或关闭播放器时调用一次，重复调用由服务层去重.
    /// </summary>
    private void FlushAiWatchFeedback(string reason)
    {
        try
        {
            var snapshot = _snapshot;
            var video = snapshot?.Video;
            if (snapshot is null || snapshot.IsPrivate || snapshot.Type != BiliMediaType.Video || video?.Identifier is null)
            {
                return;
            }

            if (Connector is VideoConnectorViewModel videoConnector
                && videoConnector._view?.Information is { Identifier.Id: { } loadedId } loadedVideo
                && string.Equals(loadedId, video.Identifier.Id, StringComparison.OrdinalIgnoreCase))
            {
                // 从链接/BV 启动时 _snapshot.Video 往往只有裸 ID，标题/作者/简介都在详情对象上.
                video = loadedVideo;
            }

            var watched = _watchTracker.WatchedSeconds;
            var contentWatched = _watchTracker.WatchedContentSeconds;
            var duration = Player?.Duration > 0 ? Player.Duration : video.Duration ?? 0;
            if (watched <= 0 || duration <= 0)
            {
                return;
            }

            var watchedDelta = Math.Max(0d, watched - _upAffinityRecordedSeconds);
            _upAffinityRecordedSeconds += watchedDelta;
            var contentWatchedDelta = Math.Max(0d, contentWatched - _upAffinityRecordedContentSeconds);
            _upAffinityRecordedContentSeconds += contentWatchedDelta;
            BiliCopilot.UI.Services.AiUpAffinityService.RecordWatch(video, watchedDelta, duration, _watchOpenedAt, contentWatchedDelta);
            var watchedStart = _watchTracker.WatchedStartSeconds ?? 0d;
            var watchedEnd = _watchTracker.WatchedEndSeconds ?? Math.Min(duration, watchedStart + contentWatched);
            var exitPosition = Player?.Position > 0 ? Player.Position : watchedEnd;
            BiliCopilot.UI.Services.AiWatchFeedbackService.Evaluate(
                video,
                watched,
                duration,
                reason,
                contentWatched,
                watchedStart,
                exitPosition);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "提交观看时长反馈失败");
        }
    }

    private void TryApplyPendingEnhancements()
    {
        if (!queue.HasThreadAccess)
        {
            // PropertyChanged 来自 mpv 事件线程；着色器/VSR 会改 ViewModel 绑定属性，
            // 必须在 UI 线程执行，否则 x:Bind 更新控件会抛 RPC_E_WRONG_THREAD.
            queue.TryEnqueue(TryApplyPendingEnhancements);
            return;
        }

        var applyRemembered = _pendingEnhancementsFirstFrame;
        var applyRife = _pendingRifeFirstFrame;
        if (!applyRemembered && !applyRife)
        {
            return;
        }

        _pendingEnhancementsFirstFrame = false;
        _pendingRifeFirstFrame = false;
        if (Client is null)
        {
            return;
        }

        if (applyRemembered)
        {
            logger.LogInformation("视频已真正出帧，开始按当前视频应用记住的着色器/超分（gen={Gen}）", _mediaGeneration);
            _ = ReapplyRememberedEnhancementsAsync();
            return;
        }

        if (applyRife && FrameInterpolation == FrameInterpolationMode.Rife)
        {
            logger.LogInformation("帧插值：媒体已真正起播，开始挂载 RIFE（gen={Gen}）", _mediaGeneration);
            _ = ApplyFrameInterpolationAsync(FrameInterpolationMode.Rife);
        }
    }

    private static readonly PropertyChangedEventArgs PositionChangedArgs = new(nameof(PlayerSurface.Position));
    private static readonly PropertyChangedEventArgs CacheSpeedChangedArgs = new(nameof(PlayerSurface.CacheSpeed));

    private readonly Lock _mpvPumpLock = new();
    private MpvEventPump? _mpvEventPump;
    private Action? _cancelMpvEventPump;
    private long _mpvEventPumpGeneration = -1;
    private long _mpvEventSequence;

    private MpvEventPump? EnsureMpvEventPump(long generation)
    {
        if (_disposed)
        {
            return null;
        }

        MpvEventPump? retiredPump = null;
        MpvEventPump? activePump;
        CancellationTokenSource? startCts = null;

        lock (_mpvPumpLock)
        {
            if (_disposed)
            {
                return null;
            }

            if (_mpvEventPump is not null && _mpvEventPumpGeneration == generation)
            {
                return _mpvEventPump;
            }

            retiredPump = _mpvEventPump;
            _mpvEventPump = new MpvEventPump(
                criticalCapacity: 256,
                telemetryCapacity: 64,
                singleWriter: false);
            _mpvEventPumpGeneration = generation;
            startCts = new CancellationTokenSource();
            var localCts = startCts;
            _cancelMpvEventPump = () =>
            {
                try
                {
                    localCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Drain loop already exited and disposed the CTS.
                }
            };
            activePump = _mpvEventPump;
        }

        if (retiredPump is not null)
        {
            CompleteAndLogMpvEventPump(retiredPump);
        }

        var token = startCts.Token;
        _ = Task.Run(() => PumpMpvEventsAsync(activePump, generation, startCts, token));
        return activePump;
    }

    private void StopMpvEventPump(bool cancelPending)
    {
        MpvEventPump? retiredPump;
        Action? cancelPump;

        lock (_mpvPumpLock)
        {
            retiredPump = _mpvEventPump;
            cancelPump = _cancelMpvEventPump;
            _mpvEventPump = null;
            _cancelMpvEventPump = null;
            _mpvEventPumpGeneration = -1;
        }

        if (retiredPump is not null)
        {
            CompleteAndLogMpvEventPump(retiredPump);
        }

        if (cancelPending)
        {
            cancelPump?.Invoke();
        }
    }

    private void CompleteAndLogMpvEventPump(MpvEventPump pump)
    {
        pump.Complete();
        var metrics = pump.Snapshot();
        if (metrics.Telemetry.Dropped > 0 || metrics.Critical.BackpressureWaits > 0)
        {
            logger.LogDebug(
                "MPV 双通道统计：critical={CritEnq}(waits={Waits},dropped={CritDrop}) telemetry={TelEnq}(dropped={TelDrop})",
                metrics.Critical.Enqueued,
                metrics.Critical.BackpressureWaits,
                metrics.Critical.Dropped,
                metrics.Telemetry.Enqueued,
                metrics.Telemetry.Dropped);
        }
    }

    private async Task PumpMpvEventsAsync(
        MpvEventPump pump,
        long generation,
        CancellationTokenSource cts,
        CancellationToken token)
    {
        try
        {
            await pump.DrainAsync(
                onCritical: evt => DispatchMpvPropertyChangedAsync(evt.Detail, generation, evt.Snapshot, serializeAsync: true),
                onTelemetry: evt => DispatchMpvPropertyChangedAsync(
                    evt.Kind switch
                    {
                        MpvTelemetryEventKind.Position => nameof(PlayerSurface.Position),
                        MpvTelemetryEventKind.CacheState => nameof(PlayerSurface.CacheSpeed),
                        _ => null,
                    },
                    generation,
                    snapshot: null,
                    serializeAsync: false),
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on window close / disposal.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "MPV 双通道事件泵异常结束（gen={Gen}）", generation);
        }
        finally
        {
            cts.Dispose();
        }
    }

    private ValueTask DispatchMpvPropertyChangedAsync(
        string? propertyName,
        long generation,
        MpvPlayerSnapshot? snapshot,
        bool serializeAsync)
    {
        if (string.IsNullOrEmpty(propertyName) || _disposed || generation != _mediaGeneration)
        {
            return ValueTask.CompletedTask;
        }

        var args = propertyName switch
        {
            nameof(PlayerSurface.Position) => PositionChangedArgs,
            nameof(PlayerSurface.CacheSpeed) => CacheSpeedChangedArgs,
            _ => new PropertyChangedEventArgs(propertyName),
        };

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enqueued = queue.TryEnqueue(() =>
        {
            try
            {
                var currentPlayer = Player;
                if (currentPlayer is null || _disposed || generation != _mediaGeneration)
                {
                    tcs.TrySetResult();
                    return;
                }

                // 关键状态事件严格串行等待完成（不让后续 Paused 穿插到前一个 Playing 的 await 期间），
                // 高频遥测事件则在首次 await 即释放泵，避免慢 I/O 拖住播放进度刷新.
                var task = HandlePlayerPropertyChangedAsync(currentPlayer, args, snapshot);
                if (!serializeAsync)
                {
                    tcs.TrySetResult();
                    _ = task.ContinueWith(
                        (faulted, state) =>
                        {
                            if (faulted.Exception is { } agg)
                            {
                                var name = (string?)state ?? string.Empty;
                                logger.LogWarning(agg.GetBaseException(), "处理播放器属性变更时出错：{Property}", name);
                            }
                        },
                        propertyName,
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    return;
                }

                _ = task.ContinueWith(
                    (completed, state) =>
                    {
                        var (completion, name) = ((TaskCompletionSource, string))state!;
                        if (completed.Exception is { } agg)
                        {
                            logger.LogWarning(agg.GetBaseException(), "处理播放器属性变更时出错：{Property}", name);
                        }

                        completion.TrySetResult();
                    },
                    (tcs, propertyName),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                tcs.TrySetResult();
                logger.LogWarning(ex, "处理播放器属性变更时出错：{Property}", propertyName);
            }
        });

        if (!enqueued)
        {
            tcs.TrySetResult();
            return ValueTask.CompletedTask;
        }

        return new ValueTask(tcs.Task);
    }

    private async void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // async void 里漏出去的异常没有任何人接，直接杀掉进程——而 mpv 是独立线程/HWND，
        // 它还会继续播，看起来就像"UI 崩了但视频正常". 这里兜一层，至少留下日志.
        try
        {
            var currentPlayer = Player;
            if (currentPlayer is null || _disposed || (sender is not null && !ReferenceEquals(sender, currentPlayer)))
            {
                return;
            }

            var generation = _mediaGeneration;
            var pump = EnsureMpvEventPump(generation);
            if (pump is null)
            {
                return;
            }

            var seq = Interlocked.Increment(ref _mpvEventSequence);
            var propName = e.PropertyName;
            if (propName == nameof(currentPlayer.Position))
            {
                pump.TryEnqueueTelemetry(new MpvTelemetryEvent(MpvTelemetryEventKind.Position, seq, generation, currentPlayer.Position));
                return;
            }

            if (propName == nameof(currentPlayer.CacheSpeed))
            {
                pump.TryEnqueueTelemetry(new MpvTelemetryEvent(MpvTelemetryEventKind.CacheState, seq, generation, currentPlayer.CacheSpeed));
                return;
            }

            // 在事件发生瞬间捕获不可变状态快照，避免队列消费时读取到已被后续状态覆盖的值.
            var snapshot = new MpvPlayerSnapshot(
                PlaybackStateCode: (int)currentPlayer.PlaybackState,
                Position: currentPlayer.Position,
                Duration: currentPlayer.Duration,
                PlaybackRate: currentPlayer.PlaybackRate,
                Volume: currentPlayer.Volume,
                CacheSpeed: currentPlayer.CacheSpeed,
                IsPlaybackInitialized: currentPlayer.IsPlaybackInitialized,
                IsFullScreen: currentPlayer.IsFullScreen,
                IsCompactOverlay: currentPlayer.IsCompactOverlay,
                Title: currentPlayer.Title);

            var kind = propName == nameof(currentPlayer.PlaybackState)
                ? MpvCriticalEventKind.PlaybackStateChanged
                : MpvCriticalEventKind.Control;
            var criticalEvent = new MpvCriticalEvent(kind, seq, generation, propName, snapshot);
            if (!pump.TryEnqueueCriticalStrict(criticalEvent))
            {
                await pump.EnqueueCriticalAsync(criticalEvent);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "处理播放器属性变更时出错：{Property}", e.PropertyName);
        }
    }

    private async Task HandlePlayerPropertyChangedAsync(object? sender, PropertyChangedEventArgs e, MpvPlayerSnapshot? snapshot = null)
    {
        // 这个方法里的每条分支都作用于 Player，而 Player 确实会是 null：
        //   ① 重建窗口期——InitializeCoreAsync 先 Dispose 旧 surface 再把 Player 置空，之后才建新的；
        //   ② 初始化 20 秒超时——catch 里 `Player = null` 但**故意不 Dispose** 那个卡住的 surface
        //      （同时 Dispose 会撞原生层），而它仍然连着 mpv，会继续以 ~60Hz 抛 Position/PlaybackState。
        // ② 的旧事件会一直发下去（surface 没人 Dispose），所以必须在入口丢掉：
        // 没有 Player 就没有任何可更新的状态，继续往下走只会是另一个空引用.
        if (Player is null || _disposed || (sender is not null && !ReferenceEquals(sender, Player)))
        {
            // 旧代次 surface 的迟到回调：不能改当前代次的 UI/状态.
            return;
        }

        // 若携带事件发生瞬间的快照，优先使用快照值恢复中间状态（例如快速 Playing -> Buffering -> Paused）.
        var eventState = snapshot.HasValue ? (MpvPlayerState)snapshot.Value.PlaybackStateCode : Player.PlaybackState;
        var eventPosition = snapshot?.Position ?? Player.Position;
        var eventDuration = snapshot?.Duration ?? Player.Duration;
        var eventRate = snapshot?.PlaybackRate ?? Player.PlaybackRate;
        var eventVolume = snapshot?.Volume ?? Player.Volume;
        var eventInitialized = snapshot?.IsPlaybackInitialized ?? Player.IsPlaybackInitialized;
        var eventTitle = snapshot?.Title ?? Player.Title;

        // 诊断（Debug）：只消费既有通知，不做任何新的 mpv 查询.
#if DEBUG
        ObservePlaybackForStall(e.PropertyName);
#endif

        if (e.PropertyName == nameof(Player.PlaybackState))
        {
            _ = CheckCdnBufferingAsync();
        }

        if (e.PropertyName is nameof(Player.Position) or nameof(Player.PlaybackState))
        {
            TrackWatchedVideo();
        }

        // mpv 的属性变更不保证在 UI 线程上抛，而 IsConnecting 绑着 XAML 的 Visibility，
        // 跨线程直接改会碰 UI（实测闪退：事件日志 coreclr / Xaml.Controls + c0000005），
        // 所以统一回 UI 线程处理.
        if (e.PropertyName == nameof(Player.PlaybackState)
            && IsConnecting
            && Player is not null
            && eventDuration > 1
            && eventState is MpvPlayerState.Playing or MpvPlayerState.Paused)
        {
            var dispatcher = this.Get<Microsoft.UI.Dispatching.DispatcherQueue>();
            if (dispatcher.HasThreadAccess)
            {
                StopConnectWatchdog();
                IsConnecting = false;
            }
            else
            {
                dispatcher.TryEnqueue(() =>
                {
                    if (IsConnecting)
                    {
                        StopConnectWatchdog();
                        IsConnecting = false;
                    }
                });
            }
        }

        if (e.PropertyName == nameof(Player.Position))
        {
            // 这条分支每个 tick（约 20~60 次/秒）都跑：下面只做字段读取与内存比较，
            // 不再碰 WinRT（设置读的是 RefreshTickPathCache 缓存下来的字段），
            // 也不再每 tick 格式化一次时间字符串.
            var position = Player.Position;
            if (position > 0.05 && _firstPositionLoggedGeneration != _mediaGeneration)
            {
                _firstPositionLoggedGeneration = _mediaGeneration;
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_mediaInitStartTimestamp).TotalMilliseconds;
                Services.PlayerLifecycle.Log("first-position", $"PlayerVM#{LifecycleId}", $"gen={_mediaGeneration} elapsed={elapsed:F0}ms");
                logger.LogInformation("首个有效 position：gen={Gen} elapsed={Elapsed}ms position={Position:F2}", _mediaGeneration, elapsed, position);
                TryApplyPendingEnhancements();
            }
            IsPreviewProgressChanging = false;
            var wholeSecond = (int)position;
            if (wholeSecond != _positionTextSecond)
            {
                // PositionText 只在整秒变化时更新：原来每 tick 一次 TimeSpan.FromSeconds +
                // ToString 会白扔一个字符串，而显示粒度本来就只有秒.
                _positionTextSecond = wholeSecond;
                PositionText = TimeSpan.FromSeconds(wholeSecond).ToString(@"hh\:mm\:ss");
            }

            ProgressChanged?.Invoke(this, position);
            CheckSponsorBlock();
            CheckDanmakuJump();
#if DEBUG
            // Debug：这一段顺便量「一次状态读取 + 消费」的耗时，供停滞监视器判定.
            UpdateDanmakuPositionForStall(position);
#else
            Danmaku.UpdatePosition(position);
#endif
            UpdateChapterPlaybackState(position);

            if (Player.Duration > 5)
            {
                IsEnd = false;
                var isShowTip = !_isPlayNextWithoutTip;
                var endSec = isShowTip ? 2 : 0.1;
                if (Math.Abs(Player.Position - Player.Duration) < endSec)
                {
                    // 到底了：先把速度、自动连播这些处理掉.
                    // 结束页不在这里出现——这里最多提前 2 秒就会进，要等播放器真的停下
                    // （Paused / Stopped）再切界面，见下面按 PlaybackState 的判断.
                    IsHoldingSpeedChanging = false;
                    if (Math.Abs(_lastSpeed - Player.PlaybackRate) > 0.01)
                    {
                        await ApplySpeedAsync(_lastSpeed);
                    }

                    if (_isTlsFailed)
                    {
                        // 如果 TLS 失败了，可能会导致播放器无法正确获取位置，所以这里不处理跳过逻辑.
                        ErrorMessage = ResourceToolkit.GetLocalizedString(StringNames.SeekFailed);
                        CheckBlackBackgroundVisible();
                        return;
                    }

                    // 因为使用了 keep-open，所以视作播放结束.
                    var autoPlayNext = _isAutoPlayNext;
                    if (autoPlayNext && IsNextButtonEnabled && !IsConnecting)
                    {
                        if (isShowTip)
                        {
                            if (!IsNextTipShown && !IsNextTipShownInThisMedia)
                            {
                                IsNextTipShownInThisMedia = true;
                                RequestShowNextTip?.Invoke(this, EventArgs.Empty);
                            }
                        }
                        else
                        {
                            PlayNextCommand.Execute(default);
                            _isTlsFailed = false;
                            return;
                        }
                    }
                    else
                    {
                        IsEnd = true;
                        IsControlsVisible = true;
                    }

                    // 切结束页的时机：位置真的到片尾（最后 0.3 秒），
                    // 或者位置已经不再推进（用防抖定时器判断，见 ScheduleEndSettleCheck）.
                    // 只靠 PlaybackState 不行——片尾那一刻 mpv 上报的仍是 Playing.
                    if (Player.Position >= Player.Duration - 0.3
                        || Player.PlaybackState is MpvPlayerState.Paused or MpvPlayerState.Idle)
                    {
                        if (!IsPlaybackEnded)
                        {
                            logger.LogInformation(
                                "播放到片尾，切结束页：position={Position:F2} duration={Duration:F2} state={State}",
                                Player.Position,
                                Player.Duration,
                                Player.PlaybackState);
                        }

                        MarkPlaybackEnded();
                    }
                    else
                    {
                        // 还在最后一两秒里、位置仍在推进：起个防抖，等它停下来再切.
                        ScheduleEndSettleCheck();
                    }
                }
                else if (Math.Abs(Player.Position - Player.Duration) > 2 && IsNextTipShown)
                {
                    RequestHideNextTip?.Invoke(this, EventArgs.Empty);
                }

                if (Player.PlaybackState == MpvPlayerState.Playing && _isTlsFailed)
                {
                    _isTlsFailed = false;
                }

                // 位置已经离开片尾（用户往回拖了），退出结束状态.
                if (Math.Abs(Player.Position - Player.Duration) > 2)
                {
                    ClearPlaybackEnded();
                }

                _prevPosition = Player.Position;            }
            else if (Player.Duration < 5)
            {
                return;
            }
        }
        else if (e.PropertyName == nameof(Player.PlaybackState))
        {
            // 状态变成暂停/空闲、并且就停在片尾，这时切结束页.
            // 注意：不要在这里用"状态回到 Playing 就退出结束状态"——实测片尾时 mpv 仍会上报
            // Playing，那条规则会把刚出现的结束页立刻清掉（上一版结束页不出现的原因）。
            // 退出结束状态只走位置判断（往回拖超过 2 秒）或重新加载.
            if (!IsLive
                && eventDuration > 5
                && Math.Abs(eventPosition - eventDuration) < 1
                && eventState is MpvPlayerState.Paused or MpvPlayerState.Idle)
            {
                MarkPlaybackEnded();
            }

            if (IsDanmakuControlVisible && Danmaku.IsShowDanmaku)
            {
                if (eventState == MpvPlayerState.Playing)
                {
                    Danmaku.Resume();
                }
                else
                {
                    Danmaku.Pause();
                }
            }

            if (eventState is MpvPlayerState.Buffering or MpvPlayerState.Seeking && !string.IsNullOrEmpty(ErrorMessage))
            {
                ErrorMessage = default;
                CheckBlackBackgroundVisible();
            }

            _smtc?.PlaybackStatus = eventState switch
            {
                MpvPlayerState.Playing => MediaPlaybackStatus.Playing,
                MpvPlayerState.Paused => MediaPlaybackStatus.Paused,
                MpvPlayerState.Buffering or MpvPlayerState.Seeking => MediaPlaybackStatus.Changing,
                _ => MediaPlaybackStatus.Stopped,
            };
        }
        else if (e.PropertyName == nameof(Player.Duration))
        {
            DurationText = TimeSpan.FromSeconds(eventDuration).ToString(@"hh\:mm\:ss");
            ChapterInitialized?.Invoke(this, EventArgs.Empty);
        }
        else if (e.PropertyName == nameof(Player.IsFullScreen))
        {
            CheckFullScreen();
        }
        else if (e.PropertyName == nameof(Player.IsCompactOverlay))
        {
            CheckCompactOverlay();
        }
        else if (e.PropertyName == nameof(Player.Title))
        {
            Window!.GetWindow().Title = eventTitle;
        }
        else if (e.PropertyName == nameof(Player.Volume) && eventInitialized)
        {
            if (IsVolumeChanging)
            {
                if (DateTimeOffset.Now - LastVolumeChangingTime < TimeSpan.FromMilliseconds(500))
                {
                    return;
                } 

                IsVolumeChanging = false;
            }

            CurrentVolume = eventVolume;
            SettingsToolkit.WriteLocalSetting(SettingNames.PlayerVolume, eventVolume);
        }
        else if (e.PropertyName == nameof(Player.PlaybackRate) && eventInitialized)
        {
            // 入口/写回都拒绝非有限或非正倍速；异常回到 1.0，保留合法用户倍速（0.25/1.5/3 等）.
            var rawRate = eventRate;
            var safeRate = NormalizePlaybackRate(rawRate);
            if (!double.IsFinite(rawRate) || rawRate <= 0)
            {
                logger.LogWarning("播放器上报无效倍速 {Raw}，写回/应用时回到 1.0", rawRate);
                _ = ApplySpeedAsync(safeRate);
            }

            Danmaku.ExtraSpeed = safeRate;
            if (SettingsToolkit.ReadLocalSetting(SettingNames.IsPlayerSpeedShare, true))
            {
                SettingsToolkit.WriteLocalSetting(SettingNames.PlayerSpeed, safeRate);
            }
        }
        else if (e.PropertyName == nameof(Player.IsPlaybackInitialized) && eventInitialized && !(Window?.IsClosed ?? true))
        {
            if (_firstFrameLoggedGeneration != _mediaGeneration)
            {
                _firstFrameLoggedGeneration = _mediaGeneration;
                Volatile.Read(ref _firstFrameWait)?.TrySetResult(true);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_mediaInitStartTimestamp).TotalMilliseconds;
                var segments = _sourceResolver?.LastResolveTiming ?? default;
                var mpvLoadMs = _mpvLoadStartTimestamp > 0
                    ? System.Diagnostics.Stopwatch.GetElapsedTime(_mpvLoadStartTimestamp).TotalMilliseconds
                    : 0;
                Services.PlayerLifecycle.Log(
                    "first-frame",
                    $"PlayerVM#{LifecycleId}",
                    $"gen={_mediaGeneration} elapsed={elapsed:F0}ms detail-api={segments.DetailApiMs:F0}ms unlock-api={segments.UnlockApiMs:F0}ms probe={segments.ProbeMs:F0}ms mpv-load={mpvLoadMs:F0}ms");
                logger.LogInformation("首帧就绪：gen={Gen} elapsed={Elapsed}ms", _mediaGeneration, elapsed);
                logger.LogInformation(
                    "首帧分段：gen={Gen} detail-api={DetailApi}ms unlock-api={UnlockApi}ms probe={Probe}ms mpv-load={MpvLoad}ms total={Elapsed}ms",
                    _mediaGeneration,
                    segments.DetailApiMs,
                    segments.UnlockApiMs,
                    segments.ProbeMs,
                    mpvLoadMs,
                    elapsed);
                TryApplyPendingEnhancements();
            }

            ErrorMessage = default;
            _prevPosition = 0;
            CheckBlackBackgroundVisible();
            CheckBottomProgressBarVisible();
            ResetSubtitlePositionCommand.Execute(default);
            ReloadFontsCommand.Execute(default);
            ChangeSubtitleFontSizeCommand.Execute(Math.Max(1, _subtitleFontSize));
            if (_continuePosition > 0)
            {
                await ApplySeekAsync(_continuePosition!.Value);
                _continuePosition = null;
            }

            // 强制关闭可能开启的统计信息覆盖层.
            await TryInvokeClientAsync(c => c.SendKeyPressAsync("ESC"), nameof(MpvClient.SendKeyPressAsync));
            IsStatsOverlayShown = false;

            // Make sure playing.
            if (Player.PlaybackState != MpvPlayerState.Playing)
            {
                await ApplyResumeAsync();
            }

            await VerifyChaptersAsync();

            if (!_isDanmakuInitialized)
            {
                InitializeDanmakuCommand.Execute(default);
                _isDanmakuInitialized = true;
            }
        }
        else if (e.PropertyName == nameof(Player.CacheSpeed))
        {
            CacheSpeedText = Player.CacheSpeed < 1 ? default : Player.CacheSpeed.Bytes().Humanize() + "/s";
        }
    }

    // ---- 播放位置回调链的缓存 ----
    // 下面这些全是纯内存字段：位置回调（每秒 20~60 次）只读它们，不再做 WinRT 读取、
    // 也不再做周期性字符串格式化。设置在 RefreshTickPathCache 里每个视频刷新一次.

    /// <summary>
    /// 上一次写进 <see cref="PositionText"/> 的整秒值；<see cref="int.MinValue"/> 表示还没写过.
    /// </summary>
    private int _positionTextSecond = int.MinValue;

    /// <summary>
    /// 当前章节索引（最后一个 Position ≤ 播放位置的章节），-1 表示第一个章节还没开始.
    /// </summary>
    private int _chapterPlayedIndex = -1;

    /// <summary>
    /// 上一次被点亮 IsPlaying 的章节索引，-1 表示没有.
    /// </summary>
    private int _chapterPlayingIndex = -1;

    private bool _isPlayNextWithoutTip;
    private bool _isAutoPlayNext;
    private double _subtitleFontSize = 32d;

    /// <summary>
    /// 每个视频开始时刷一次位置回调链要用的设置与缓存.
    /// </summary>
    /// <remarks>
    /// <see cref="SettingsToolkit.ReadLocalSetting{T}"/> 是「服务定位器 + WinRT 本地设置容器」，
    /// 中间没有缓存层（Toolkits/SettingsToolkit.cs:22 → GlobalDependencies.Kernel.GetRequiredService），
    /// 位置回调用的设置每个视频读取一次。倍速共享只在倍速变化时读取，避免旧窗口覆盖新设置。
    /// </remarks>
    private void RefreshTickPathCache()
    {
        _positionTextSecond = int.MinValue;
        _chapterPlayedIndex = -1;
        _chapterPlayingIndex = -1;
        _isPlayNextWithoutTip = SettingsToolkit.ReadLocalSetting(SettingNames.PlayNextWithoutTip, false);
        _isAutoPlayNext = SettingsToolkit.ReadLocalSetting(SettingNames.AutoPlayNext, true);
        _subtitleFontSize = SettingsToolkit.ReadLocalSetting(SettingNames.SubtitleFontSize, 32d);
    }

    /// <summary>
    /// 倍速兜底：非有限或非正值一律回到 1.0，合法用户倍速原样保留.
    /// </summary>
    private static double NormalizePlaybackRate(double value)
        => double.IsFinite(value) && value > 0 ? value : 1d;

    /// <summary>
    /// 按当前位置更新章节的「已播放 / 正在播放」标记.
    /// </summary>
    /// <param name="position">当前播放位置（秒）.</param>
    /// <remarks>
    /// 原来的实现每个 tick 都全量遍历 <see cref="Chapters"/>、并给每个章节写两个属性
    /// （每次写都会发一次属性通知），章节多的视频里这是位置回调链上最贵的一段。
    /// 这里改成：从上一次命中的章节出发挪到当前章节（正常播放只走 0~1 步，跳转时才走一段），
    /// 并且只写真正需要变的属性。判定条件与原实现完全一致：
    /// <c>IsPlayed = Position ≤ 播放位置</c>、<c>IsPlaying = |Position - 播放位置| &lt; 2</c>。
    /// </remarks>
    private void UpdateChapterPlaybackState(double position)
    {
        var chapters = Chapters;
        var count = chapters.Count;
        if (count == 0)
        {
            return;
        }

        // 当前章节 = 最后一个 Position ≤ position 的章节；-1 表示第一个章节还没开始.
        var played = Math.Clamp(_chapterPlayedIndex, -1, count - 1);
        while (played + 1 < count && chapters[played + 1].Position <= position)
        {
            played++;
        }

        while (played >= 0 && chapters[played].Position > position)
        {
            played--;
        }

        if (played != _chapterPlayedIndex)
        {
            if (played > _chapterPlayedIndex)
            {
                for (var i = Math.Max(0, _chapterPlayedIndex); i <= played; i++)
                {
                    if (!chapters[i].IsPlayed)
                    {
                        chapters[i].IsPlayed = true;
                    }
                }
            }
            else
            {
                // 往回拖：跳过的章节要褪回未播放.
                for (var i = Math.Max(0, played + 1); i <= _chapterPlayedIndex && i < count; i++)
                {
                    if (chapters[i].IsPlayed)
                    {
                        chapters[i].IsPlayed = false;
                    }
                }

                if (played >= 0 && !chapters[played].IsPlayed)
                {
                    chapters[played].IsPlayed = true;
                }
            }

            _chapterPlayedIndex = played;
        }

        // 高亮窗口与原逻辑一致（±2 秒），命中的可能是当前章节，也可能是下一个.
        var nextIndex = played + 1;
        var isPlayingCurrent = played >= 0 && Math.Abs(chapters[played].Position - position) < 2;
        var isPlayingNext = nextIndex < count && Math.Abs(chapters[nextIndex].Position - position) < 2;

        if (_chapterPlayingIndex >= 0
            && _chapterPlayingIndex < count
            && _chapterPlayingIndex != played
            && _chapterPlayingIndex != nextIndex)
        {
            chapters[_chapterPlayingIndex].IsPlaying = false;
        }

        if (played >= 0 && chapters[played].IsPlaying != isPlayingCurrent)
        {
            chapters[played].IsPlaying = isPlayingCurrent;
        }

        if (nextIndex < count && chapters[nextIndex].IsPlaying != isPlayingNext)
        {
            chapters[nextIndex].IsPlaying = isPlayingNext;
        }

        _chapterPlayingIndex = isPlayingCurrent ? played : (isPlayingNext ? nextIndex : -1);
    }

    private async void OnConnectorNewMediaRequest(object? sender, MediaSnapshot e)
    {
        if (_snapshot == e)
        {
            return;
        }

        await ApplyPauseAsync();
        await TryInvokeClientAsync(c => c.StopAsync(), nameof(MpvClient.StopAsync));
        await InitializeAsync(e);
    }

    private void OnConnectorPlaylistInitialized(object? sender, PlaylistInitializedEventArgs e)
    {
        IsPrevButtonEnabled = e.CanPrev;
        IsNextButtonEnabled = e.CanNext;
        PrevButtonToolTip = string.Format(ResourceToolkit.GetLocalizedString(StringNames.PrevVideoTemplate), e.PrevTitle);
        NextButtonToolTip = string.Format(ResourceToolkit.GetLocalizedString(StringNames.NextVideoTemplate), e.NextTitle);
        IsVideoNavigationAvailable = e.CanPrev || e.CanNext;
        if (_smtc != null)
        {
            _smtc.IsNextEnabled = IsNextButtonEnabled;
            _smtc.IsPreviousEnabled = IsPrevButtonEnabled;
        }
    }

    private void OnRequestOpenExtraPanel(object? sender, EventArgs e)
    {
        if (IsControlsVisible)
        {
            IsControlsVisible = false;
        }

        IsExtraPanelVisible = true;
    }

    private void OnWindowPointerReleased(InputPointerSource sender, PointerEventArgs args)
    {
        if ((args.CurrentPoint.Properties.PointerUpdateKind is PointerUpdateKind.XButton1Released or PointerUpdateKind.XButton2Released) && UseIntegrationOperation)
        {
            BackCommand.Execute(default);
            args.Handled = true;
        }
    }

    private void OnWindowKeyDown(InputKeyboardSource sender, KeyEventArgs args)
    {
        if (IsControlsVisible || IsPopupVisible || IsExtraPanelVisible)
        {
            return;
        }

        if (Player is null || Player.PlaybackState == MpvPlayerState.Idle || Player.PlaybackState == MpvPlayerState.End)
        {
            return;
        }

        if (args.VirtualKey == Windows.System.VirtualKey.Right && !_isRightKeyDown && AppToolkit.NotModifierKeyPressed())
        {
            _isRightKeyDown = true;
            _isRightKeyTripleSpeed = false;
            _rightKeyLongPressTimer?.Start();
        }
    }

    private async void OnWindowKeyUp(InputKeyboardSource sender, KeyEventArgs args)
    {
        if (IsPopupVisible || IsExtraPanelVisible)
        {
            return;
        }

        if (args.VirtualKey == Windows.System.VirtualKey.Escape)
        {
            // 卡在错误页时，Esc 以前只走 BackToDefaultMode（退出全屏/紧凑），看起来就是"按了没反应"。
            // 这里让 Esc 直接重试；重试还失败再按 Esc 走 Back（退出播放器），不逼用户去杀进程.
            if (!string.IsNullOrEmpty(ErrorMessage))
            {
                if (!_errorEscRetried)
                {
                    _errorEscRetried = true;
                    logger.LogInformation("错误页：Esc 触发重试（第二次 Esc 会退出播放器）");
                    RetryPlaybackCommand.Execute(default);
                }
                else
                {
                    logger.LogInformation("错误页：Esc 退出播放器（重试过一次仍失败）");
                    BackCommand.Execute(default);
                }

                return;
            }

            BackToDefaultModeCommand.Execute(default);
        }

        if (Player is null || Player.PlaybackState == MpvPlayerState.Idle || Player.PlaybackState == MpvPlayerState.End)
        {
            return;
        }

        if (IsStatsOverlayShown)
        {
            if (args.VirtualKey is Windows.System.VirtualKey.Up or
                Windows.System.VirtualKey.Down or
                Windows.System.VirtualKey.Number1 or
                Windows.System.VirtualKey.Number2 or
                Windows.System.VirtualKey.Number3 or
                Windows.System.VirtualKey.Number4 or
                Windows.System.VirtualKey.Number5)
            {
                await TryInvokeClientAsync(c => c.SendKeyPressAsync(args.VirtualKey.ToString().Replace("Number", string.Empty, StringComparison.Ordinal).ToLowerInvariant()), nameof(MpvClient.SendKeyPressAsync));
                return;
            }
        }

        if (args.VirtualKey == Windows.System.VirtualKey.Space)
        {
            PlayPauseCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Right)
        {
            _rightKeyLongPressTimer?.Stop();
            if (_isRightKeyTripleSpeed)
            {
                _isRightKeyTripleSpeed = false;
                await ApplySpeedAsync(_lastSpeed);
                LastSpeedChangingTime = DateTimeOffset.Now;
                IsSpeedChanging = true;
            }
            else
            {
                if (AppToolkit.IsOnlyCtrlPressed())
                {
                    IncreaseSpeedCommand.Execute(default);
                }
                else if (AppToolkit.IsOnlyShiftPressed())
                {
                    if (IsNextButtonEnabled)
                    {
                        PlayNextCommand.Execute(default);
                    }
                }
                else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
                {
                    SkipForwardCommand.Execute(default);
                }
            }

            _isRightKeyDown = false;
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Left)
        {
            if (AppToolkit.IsOnlyCtrlPressed())
            {
                DecreaseSpeedCommand.Execute(default);
            }
            else if (AppToolkit.IsOnlyShiftPressed())
            {
                if (IsPrevButtonEnabled)
                {
                    PlayPreviousCommand.Execute(default);
                }
            }
            else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
            {
                SkipBackwardCommand.Execute(default);
            }
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Up)
        {
            if (AppToolkit.IsOnlyCtrlPressed())
            {
                IncreaseSpeedCommand.Execute(default);
            }
            else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
            {
                IncreaseVolumeCommand.Execute(default);
            }
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.Down)
        {
            if (AppToolkit.IsOnlyCtrlPressed())
            {
                DecreaseSpeedCommand.Execute(default);
            }
            else if (!IsControlsVisible && AppToolkit.NotModifierKeyPressed())
            {
                DecreaseVolumeCommand.Execute(default);
            }
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.F11)
        {
            ToggleFullScreenCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.M && AppToolkit.IsOnlyCtrlPressed())
        {
            ToggleCompactOverlayCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.PageUp)
        {
            SwitchToPreviousChapterCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.PageDown)
        {
            SwitchToNextChapterCommand.Execute(default);
        }
        else if (args.VirtualKey == Windows.System.VirtualKey.I)
        {
            ToggleStatsOverlayCommand.Execute(default);
        }
    }

    private async Task VerifyChaptersAsync()
    {
        if (Client is null || Player is null)
        {
            return;
        }

        var chaptersResult = await TryInvokeClientAsync(c => c.GetChaptersAsync(), nameof(MpvClient.GetChaptersAsync));
        if (chaptersResult is not { IsSuccess: true } chapters)
        {
            return;
        }

        if (chapters.Value.Count > 1 && Chapters.Count == 0)
        {
            var index = 0;
            foreach (var chapter in chapters.Value)
            {
                Chapters.Add(new ChapterItemViewModel(index, chapter.Title, chapter.Time));
                index++;
            }

            ChapterInitialized?.Invoke(this, EventArgs.Empty);
        }

        await LoadPlatformChaptersAsync();
    }

    /// <summary>
    /// 拉 B 站视频自带的章节（view_points），喂给进度条上的章节点和侧栏「章节」分区.
    /// </summary>
    /// <returns>任务.</returns>
    private async Task LoadPlatformChaptersAsync()
    {
        if (_snapshot is null || IsLive)
        {
            return;
        }

        if (Connector is not VideoConnectorViewModel videoConnector)
        {
            return;
        }

        try
        {
            var mediaId = _snapshot.Video?.Identifier.Id ?? string.Empty;
            var cid = videoConnector._part?.Identifier.Id ?? string.Empty;
            if (string.IsNullOrEmpty(mediaId) || string.IsNullOrEmpty(cid))
            {
                return;
            }

            var service = this.Get<Services.VideoChapterService>();
            var chapters = await service.GetChaptersAsync(mediaId, cid);
            Serilog.Log.Information(
                "章节：平台章节 {Count} 条（{MediaId}/{Cid}）",
                chapters.Count,
                mediaId,
                cid);

            if (chapters.Count == 0)
            {
                return;
            }

            // 进度条上的章节点（ChapterPanel 会据此画点、点击跳转）.
            // 侧栏「章节」页签由 VideoConnectorViewModel 在建分区时就建好了（页签只建一次，事后插不进去），
            // 这里只负责进度条这一侧.
            Chapters.Clear();
            foreach (var chapter in chapters)
            {
                Chapters.Add(new ChapterItemViewModel(chapter.Index, chapter.Title, chapter.From));
            }

            ChapterInitialized?.Invoke(this, EventArgs.Empty);
            Serilog.Log.Information(
                "章节：进度条章节点 {Dots} 个，侧栏页签={Tab}（{Total} 个分区）",
                Chapters.Count,
                videoConnector.ChapterSection is null ? "无" : "有",
                videoConnector.Sections?.Count ?? 0);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "章节：加载平台章节失败");
        }
    }

    private async Task LoadSourcesAsync()
    {
        try
        {
            if (_sourceResolver is VideoMediaSourceResolver videoResolver)
            {
                logger.LogInformation("重载诊断：开始解析视频源");
                var sources = await videoResolver.GetSourcesAsync().WaitAsync(TimeSpan.FromSeconds(45));
                logger.LogInformation("重载诊断：视频源解析完成，共 {Count} 个", sources?.Count ?? 0);
                IsSourceSelectable = sources?.Count > 1;
                Sources.Clear();
                if (sources != null)
                {
                    var currentQuality = videoResolver.ActualQuality;
                    foreach (var source in sources)
                    {
                        var vm = new SourceItemViewModel(source, SelectSourceAsync);
                        vm.IsSelected = currentQuality > 0 && source.Quality == currentQuality;

                        Sources.Add(vm);
                    }

                    SelectedSource = Sources.FirstOrDefault(p => p.IsSelected);
                    UpdateActualQualityText();
                }

                var c = ((VideoConnectorViewModel)Connector);
                DanmakuSend.ResetData(c._view.Information.Identifier.Id, c._part.Identifier.Id);
                logger.LogInformation("重载诊断：开始初始化下载器");
                c.InitializeDownloader(sources);
                logger.LogInformation("重载诊断：下载器初始化完成");
            }
            else if (_sourceResolver is PgcMediaSourceResolver pgcResolver)
            {
                var sources = await pgcResolver.GetSourcesAsync().WaitAsync(TimeSpan.FromSeconds(45));
                IsSourceSelectable = sources?.Count > 1;
                Sources.Clear();
                if (sources != null)
                {
                    var currentQuality = pgcResolver.ActualQuality;
                    foreach (var source in sources)
                    {
                        var vm = new SourceItemViewModel(source, SelectSourceAsync);
                        vm.IsSelected = currentQuality > 0 && source.Quality == currentQuality;

                        Sources.Add(vm);
                    }

                    SelectedSource = Sources.FirstOrDefault(p => p.IsSelected);
                    UpdateActualQualityText();
                }

                var c = ((PgcConnectorViewModel)Connector);
                var aid = c._episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Aid).ToString();
                var cid = c._episode.GetExtensionIfNotNull<long>(EpisodeExtensionDataId.Cid).ToString();
                DanmakuSend.ResetData(aid.ToString(), cid.ToString());
                c.InitializeDownloader(sources);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载清晰度列表失败");
        }
    }

    private async Task LoadSubtitlesAsync()
    {
        try
        {
            if (!IsSubtitleEnabled)
            {
                return;
            }

            var service = this.Get<ISubtitleService>();
            if (Connector is VideoConnectorViewModel videoVM)
            {
                var aid = videoVM._view.Information.Identifier.Id;
                var cid = videoVM._part.Identifier.Id;
                // 字幕元数据这一步原来没超时：B 站 player/v2 偶发不返回时 InitializeAsync 会一直等，
                // 界面就永远停在"连接中"（从结束页切新视频时实测过）。给个上限，超时按没有字幕处理.
                logger.LogInformation("开始加载字幕元数据：aid={Aid} cid={Cid}", aid, cid);
                var metas = await service.GetSubtitleMetasAsync(aid, cid).WaitAsync(TimeSpan.FromSeconds(10));
                logger.LogInformation("字幕元数据返回 {Count} 条", metas?.Count ?? 0);
                Subtitles.Clear();
                if (metas?.Count > 0)
                {
                    foreach (var item in metas)
                    {
                        var vm = new SubtitleItemViewModel(item, SelectSubtitleAsync, DeselectSubtitleAsync);
                        Subtitles.Add(vm);
                    }
                }

                if (Subtitles.Count > 0)
                {
                    // 有上传字幕优先上传字幕；只有 AI 字幕时也自动选上，别让用户以为「字幕打不开」.
                    var initialSubtitle = Subtitles.FirstOrDefault(p => !p.IsAI) ?? Subtitles[0];
                    initialSubtitle.SelectCommand.Execute(default);
                }

                IsSubtitleEmpty = Subtitles.Count == 0;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "加载字幕列表失败");
        }
    }

    private async Task SelectSubtitleAsync(SubtitleItemViewModel vm)
    {
        foreach (var item in Subtitles)
        {
            item.IsSelected = item.Data.Equals(vm.Data);
        }

        if (string.IsNullOrEmpty(vm._srtFilePath))
        {
            return;
        }

        await TryInvokeClientAsync(c => c.SetExternalSubtitleTrackAsync(vm._srtFilePath), nameof(MpvClient.SetExternalSubtitleTrackAsync));
    }

    private async Task DeselectSubtitleAsync(SubtitleItemViewModel vm)
    {
        foreach (var item in Subtitles)
        {
            item.IsSelected = false;
        }

        await TryInvokeClientAsync(c => c.SetSubtitleTrackAsync(default), nameof(MpvClient.SetSubtitleTrackAsync));
    }

    private static string[] FindAnime4KShaders(Anime4KMode mode)
    {
        if (mode == Anime4KMode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "Anime4K");
        if (mode == Anime4KMode.LowA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowC)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowAA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_Restore_CNN_S.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowBB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_S.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.LowCA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_S.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_S.glsl")];
        }
        else if (mode == Anime4KMode.HighA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighC)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighAA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighBB)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_VL.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_Soft_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }
        else if (mode == Anime4KMode.HighCA)
        {
            return [GetShaderPath("Anime4K_Clamp_Highlights.glsl"), GetShaderPath("Anime4K_Upscale_Denoise_CNN_x2_VL.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x2.glsl"), GetShaderPath("Anime4K_AutoDownscalePre_x4.glsl"), GetShaderPath("Anime4K_Restore_CNN_M.glsl"), GetShaderPath("Anime4K_Upscale_CNN_x2_M.glsl")];
        }

        return [];

        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
    }

    private static string[] FindArtCNNShaders(ArtCNNMode mode)
    {
        if (mode == ArtCNNMode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "ArtCNN");
        if (mode == ArtCNNMode.C4F16)
        {
            return [GetShaderPath("ArtCNN_C4F16.glsl")];
        }
        else if (mode == ArtCNNMode.C4F16DN)
        {
            return [GetShaderPath("ArtCNN_C4F16_DN.glsl")];
        }
        else if (mode == ArtCNNMode.C4F16DS)
        {
            return [GetShaderPath("ArtCNN_C4F16_DS.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32)
        {
            return [GetShaderPath("ArtCNN_C4F32.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32DN)
        {
            return [GetShaderPath("ArtCNN_C4F32_DN.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32DS)
        {
            return [GetShaderPath("ArtCNN_C4F32_DS.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32Ani4KI2)
        {
            return [GetShaderPath("Ani4Kv2_ArtCNN_C4F32_i2.glsl")];
        }
        else if (mode == ArtCNNMode.C4F32AniSDI4)
        {
            return [GetShaderPath("AniSD_ArtCNN_C4F32_i4.glsl")];
        }

        return [];
        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
    }

    private static string[] FindNnedi3Shaders(Nnedi3Mode mode)
    {
        if (mode == Nnedi3Mode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "nnedi3");
        var igvFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "igv");

        if (mode == Nnedi3Mode.Basic)
        {
            return [GetShaderPath("nnedi3-nns32-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }
        else if (mode == Nnedi3Mode.Plus)
        {
            return [GetShaderPath("nnedi3-nns64-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }
        else if (mode == Nnedi3Mode.Pro)
        {
            return [GetShaderPath("nnedi3-nns128-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }
        else if (mode == Nnedi3Mode.ProMax)
        {
            return [GetShaderPath("nnedi3-nns256-win8x4.glsl"), GetIgvShaderPath("adaptive-sharpen_luma.glsl")];
        }

        return [];

        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
        string GetIgvShaderPath(string shaderName) => Path.Combine(igvFolder, shaderName);
    }

    private static string[] FindRavuShaders(RavuMode mode)
    {
        if (mode == RavuMode.None)
        {
            return [];
        }

        var assetsFolder = Path.Combine(Package.Current.InstalledPath, "Assets", "Ravu");

        if (mode == RavuMode.LiteArR2)
        {
            return [GetShaderPath("ravu-lite-ar-r2.hook")];
        }
        else if (mode == RavuMode.LiteArR3)
        {
            return [GetShaderPath("ravu-lite-ar-r2.hook")];
        }
        else if (mode == RavuMode.LiteArR4)
        {
            return [GetShaderPath("ravu-lite-ar-r4.hook")];
        }
        else if (mode == RavuMode.LiteR2)
        {
            return [GetShaderPath("ravu-lite-r2.hook")];
        }
        else if (mode == RavuMode.LiteR3)
        {
            return [GetShaderPath("ravu-lite-r3.hook")];
        }
        else if (mode == RavuMode.LiteR4)
        {
            return [GetShaderPath("ravu-lite-r4.hook")];
        }

        return [];

        string GetShaderPath(string shaderName) => Path.Combine(assetsFolder, shaderName);
    }

    private string[] GetCombinedShaders()
    {
        var shaders = new List<string>();
        shaders.AddRange(FindAnime4KShaders(Anime4KMode));
        shaders.AddRange(FindArtCNNShaders(ArtCNNMode));
        shaders.AddRange(FindRavuShaders(RavuMode));
        shaders.AddRange(FindNnedi3Shaders(Nnedi3Mode));
        return [.. shaders.Distinct()];
    }

    private void CheckClearShaderEnabled()
    {
        IsClearShaderEnabled = Anime4KMode != Anime4KMode.None ||
                                 ArtCNNMode != ArtCNNMode.None ||
                                 RavuMode != RavuMode.None ||
                                 Nnedi3Mode != Nnedi3Mode.None;
    }
}











