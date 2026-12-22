// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Resolvers;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器视图模型 - 统计信息浮层.
/// 右键菜单里的「属性」打开，浮层可以拖动、可以关掉，播放不受影响.
/// </summary>
public sealed partial class PlayerViewModel
{
    private DispatcherQueueTimer? _statisticsTimer;
    private bool _statsProbeReady;
    private bool _isExportingDiagnostics;

    /// <summary>
    /// 统计浮层是否显示.
    /// </summary>
    [ObservableProperty]
    public partial bool IsStatisticsVisible { get; set; }

    /// <summary>
    /// 统计浮层里的行.
    /// </summary>
    public ObservableCollection<PlayerStatisticItem> StatisticsLines { get; } = new();

    /// <summary>
    /// 统计浮层的分组视图：每个分组自带标题，面板按组摆成两列.
    /// </summary>
    public ObservableCollection<PlayerStatisticSection> StatisticsSections { get; } = new();

    /// <summary>左列分组（按行数均衡后的一半）.</summary>
    public ObservableCollection<PlayerStatisticSection> StatisticsLeft { get; } = new();

    /// <summary>右列分组.</summary>
    public ObservableCollection<PlayerStatisticSection> StatisticsRight { get; } = new();

    /// <summary>
    /// 诊断区下面那行提示：导出结果或目录情况.
    /// </summary>
    [ObservableProperty]
    public partial string DiagnosticsNote { get; set; } = string.Empty;

    /// <summary>
    /// 打开播放停滞 dump 目录.
    /// </summary>
    [RelayCommand]
    private async Task OpenDumpFolderAsync()
    {
        var folder = Services.Diagnostics.DiagnosticsReport.DumpFolder;
        if (!Directory.Exists(folder))
        {
            DiagnosticsNote = "还没有 dump 目录：Debug 下判据命中后才会创建。";
            return;
        }

        await Services.Diagnostics.DiagnosticsReport.RevealAsync(folder);
        DiagnosticsNote = $"已打开 {folder}";
    }

    /// <summary>
    /// 打开日志目录.
    /// </summary>
    [RelayCommand]
    private async Task OpenLoggerFolderAsync()
    {
        var folder = Services.Diagnostics.DiagnosticsReport.LoggerFolder;
        if (!Directory.Exists(folder))
        {
            DiagnosticsNote = "还没有日志目录。";
            return;
        }

        await Services.Diagnostics.DiagnosticsReport.RevealAsync(folder);
        DiagnosticsNote = $"已打开 {folder}";
    }

    /// <summary>
    /// 把近几天的日志与停滞 dump 打成一个 zip 放到桌面，并在资源管理器里定位它.
    /// </summary>
    [RelayCommand]
    private async Task ExportDiagnosticsAsync()
    {
        if (_isExportingDiagnostics)
        {
            return;
        }

        _isExportingDiagnostics = true;
        DiagnosticsNote = "正在打包…";
        try
        {
            var result = await Services.Diagnostics.DiagnosticsReport.ExportAsync(CancellationToken.None);
            var skipped = result.SkippedCount > 0 ? $"，跳过 {result.SkippedCount} 个占用中的文件" : string.Empty;
            DiagnosticsNote = $"已导出到桌面：{Path.GetFileName(result.Path)}（日志 {result.LogCount} 个、dump {result.DumpCount} 个，{FormatBytes(result.Bytes)}{skipped}）";
            await Services.Diagnostics.DiagnosticsReport.RevealAsync(result.Path);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning("导出诊断包失败：{Type} {Message}", ex.GetType().Name, ex.Message);
            DiagnosticsNote = $"导出失败（{ex.GetType().Name}）。可以先用「打开日志目录」手动取。";
        }
        finally
        {
            _isExportingDiagnostics = false;
        }
    }

    /// <summary>
    /// 打开 / 收起统计浮层.
    /// </summary>
    [RelayCommand]
    private async Task ToggleStatisticsAsync()
    {
        IsStatisticsVisible = !IsStatisticsVisible;
        // 诊断：右键菜单「属性」这条链路一直是「点了没反应」的怀疑对象。
        // 有了这一行就能一次真机点击分辨两种情况：
        //   ① 没有这条日志 → 命令根本没被执行（右键面板的 ViewModel 没接上 / 绑定路径断了）；
        //   ② 有日志且 Visible=True 但画面看不到 → 浮层显示了但被推出可视区或被裁剪。
        Serilog.Log.Information("属性浮层：命令已执行，IsStatisticsVisible={Visible}", IsStatisticsVisible);
        if (!IsStatisticsVisible)
        {
            StopStatisticsTimer();
            return;
        }

        try
        {
            await RefreshStatisticsAsync();
            StartStatisticsTimer();
        }
        catch (Exception ex)
        {
            // 原来是裸 await：取统计数据一抛就把整个命令打成"静默失败"，
            // 界面看起来就是「点了属性什么都不发生」。这里吞掉异常并留痕，浮层至少能显示出来。
            Serilog.Log.Warning("属性浮层：刷新统计失败 {Type}: {Message}", ex.GetType().Name, ex.Message);
            DiagnosticsNote = $"统计读取失败（{ex.GetType().Name}），浮层仍可用。";
        }
    }

    /// <summary>
    /// 统计浮层第一次打开时把 mpv 探针脚本挂上，之后每秒读一次它写出来的值.
    /// </summary>
    private async Task EnsureStatsProbeAsync()
    {
        if (_statsProbeReady)
        {
            return;
        }

        _statsProbeReady = await Services.MpvStatsProbe.EnsureLoadedAsync(Client);
    }

    /// <summary>
    /// 关掉统计浮层.
    /// </summary>
    [RelayCommand]
    private void CloseStatistics()
    {
        IsStatisticsVisible = false;
        StopStatisticsTimer();
    }

    private async Task RefreshStatisticsAsync()
    {
        var lines = new List<PlayerStatisticItem>();
        try
        {
            await EnsureStatsProbeAsync();

            if (_sourceResolver is VideoMediaSourceResolver videoResolver)
            {
                lines.AddRange(videoResolver.BuildStatistics());
            }
            else
            {
                lines.Add(new("状态", _sourceResolver is null ? "还没有开始播放" : "统计信息目前只对点播视频有效"));
            }

            AppendEnhancementStatistics(lines);
            AppendDanmakuStatistics(lines);

            // 缓冲实况：面板上要的是「实际」而不是设置里的上限，所以单独一组.
            AppendCacheStatistics(lines);

            // Lua 探针写出来的实时值：码率、丢帧、帧率.
            var probe = Services.MpvStatsProbe.Read();
            if (probe is { } stats)
            {
                lines.Add(new("视频码率（实时）", stats.VideoBitrate > 0 ? $"{stats.VideoBitrate / 1000d:F0} Kbps" : "—"));
                lines.Add(new("音频码率（实时）", stats.AudioBitrate > 0 ? $"{stats.AudioBitrate / 1000d:F0} Kbps" : "—"));
                lines.Add(new("丢帧", stats.Dropped >= 0 ? $"{stats.Dropped:F0}" : "—"));
                lines.Add(new("帧率", stats.Fps > 0 ? $"{stats.Fps:F2} fps" : "—"));
            }
            else
            {
                lines.Add(new("mpv 实时统计", "还没读到（打开面板后约 1 秒出数）"));
            }

            // 网络活动直接用播放器已经在跟踪的缓存速度，实时且不额外发请求.
            var cacheSpeed = Player?.CacheSpeed ?? 0;
            lines.Add(new("网络活动", cacheSpeed < 1 ? "—" : $"{cacheSpeed / 1024d:F0} KB/s"));

            AppendGpuStatistics(lines);
            AppendSponsorStatistics(lines);
            AppendFrameInterpolationStatistics(lines);
            AppendDiagnosticsStatistics(lines);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "刷新统计信息失败");
            lines.Add(new("状态", "读取统计信息失败"));
        }

        // 分好组再落到 UI：面板按组摆两列，组内顺序保持不变.
        lines = lines.Select(x => x with { Section = SectionFor(x.Label) }).ToList();

        StatisticsLines.Clear();
        foreach (var line in lines)
        {
            StatisticsLines.Add(line);
        }

        RebuildStatisticsSections(lines);
    }

    private void StartStatisticsTimer()
    {
        if (_statisticsTimer is null)
        {
            _statisticsTimer = this.Get<DispatcherQueue>().CreateTimer();
            _statisticsTimer.Interval = TimeSpan.FromSeconds(1);
            _statisticsTimer.IsRepeating = true;
            _statisticsTimer.Tick += async (_, _) => await RefreshStatisticsAsync();
        }

        _statisticsTimer.Start();
    }

    private void StopStatisticsTimer()
    {
        _statisticsTimer?.Stop();
    }

    /// <summary>
    /// 缓冲实况.
    /// <para>
    /// 数字来源：前向/磁盘字节、可跳区间、bof/eof 来自 <c>demuxer-cache-state</c>（内核解析后通过
    /// CacheStateChanged 送过来），缓存时长与缓冲进度走属性桥现查.
    /// 读不到的项明确写「不支持」，<b>不拿设置里的上限顶替</b> —— 面板要能看出
    /// 「配置 300MiB、实际只有 12MiB」这种差别.
    /// </para>
    /// <para>刷新由统计浮层的 1 秒定时器驱动（≤2Hz），这里只做一次快照读取.</para>
    /// </summary>
    /// <param name="lines">统计行.</param>
    private void AppendCacheStatistics(List<PlayerStatisticItem> lines)
    {
        Services.Mpv.MpvCacheSnapshot snapshot;
        try
        {
            snapshot = _cacheStateReader.Read(_cacheBridge);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "读取缓冲实况失败");
            lines.Add(new("缓冲实况", "读取失败"));
            return;
        }

        if (!snapshot.HasEventData)
        {
            lines.Add(new("缓冲实况", "还没收到 demuxer-cache-state（未开始播放，或 mpv 没有推送）"));
        }
        else
        {
            lines.Add(new("前向缓存（实际）", FormatBytes(snapshot.ForwardBytes)));
            lines.Add(new("磁盘缓存（实际）", snapshot.FileCacheBytes > 0 ? FormatBytes(snapshot.FileCacheBytes) : "未使用"));

            if (snapshot.SeekableRanges.Count == 0)
            {
                // 本地文件整段可跳，mpv 不上报区间；网络流才有可跳片段.
                lines.Add(new("可跳区间", "未上报（本地文件通常整段可跳）"));
            }
            else
            {
                var shown = string.Join(
                    "、",
                    snapshot.SeekableRanges.Take(3).Select(range => $"{FormatSkipStamp(range.Start)}–{FormatSkipStamp(range.End)}"));
                if (snapshot.SeekableRanges.Count > 3)
                {
                    shown += $"…共 {snapshot.SeekableRanges.Count} 段";
                }

                lines.Add(new("可跳区间", shown));
            }

            lines.Add(new(
                "已缓到两端",
                snapshot.BofCached && snapshot.EofCached
                    ? "是（整段已缓冲）"
                    : $"开头 {(snapshot.BofCached ? "是" : "否")} / 结尾 {(snapshot.EofCached ? "是" : "否")}"));
        }

        lines.Add(new(
            "缓冲中",
            snapshot.BufferingPercent is { } percent
                ? (percent < 100 ? $"是（{percent}%）" : "否")
                : "不支持（cache-buffering-state 读不到）"));

        lines.Add(new(
            "缓存时长（实际）",
            snapshot.CacheDurationSeconds is { } duration ? $"{duration:0.0} 秒" : "不支持（demuxer-cache-duration 读不到）"));
    }

    /// <summary>
    /// 着色器与英伟达超分的当前状态.
    /// 状态取自播放器上的这几个枚举，和右键菜单里勾着的一致.
    /// </summary>
    private void AppendEnhancementStatistics(List<PlayerStatisticItem> lines)
    {
        if (IsLive)
        {
            lines.Add(new("着色器", "不适用（直播）"));
            lines.Add(new("英伟达超分", "不适用（直播）"));
            return;
        }

        var shaders = new List<string>();
        AddShader(shaders, "Anime4K", Anime4KMode.ToString());
        AddShader(shaders, "ArtCNN", ArtCNNMode.ToString());
        AddShader(shaders, "NNEDI3", Nnedi3Mode.ToString());
        AddShader(shaders, "RAVU", RavuMode.ToString());

        var shaderText = shaders.Count == 0 ? "未启用" : string.Join(" + ", shaders);
        if (IsEnhancementRecovered)
        {
            shaderText += "（本次已回退）";
        }

        lines.Add(new("着色器", shaderText));
        lines.Add(new("英伟达超分", DescribeVsr(Models.Constants.VsrScale.None == VsrScale ? "None" : VsrScale.ToString(), IsEnhancementRecovered)));
    }

    private static void AddShader(List<string> target, string name, string? value)
    {
        if (string.IsNullOrEmpty(value) || string.Equals(value, "None", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        target.Add($"{name}={value}");
    }

    private static string DescribeVsr(string? value, bool rolledBack)
    {
        if (string.IsNullOrEmpty(value) || string.Equals(value, "None", StringComparison.OrdinalIgnoreCase))
        {
            return rolledBack ? "未启用（本次已回退）" : "未启用";
        }

        var label = value.ToLowerInvariant() switch
        {
            "x1_5" => "1.5x",
            "x2_0" => "2x",
            "x3_0" => "3x",
            "x4_0" => "4x",
            _ => value,
        };
        return rolledBack ? $"{label}（本次已回退）" : label;
    }

    /// <summary>
    /// 帧插值的开关状态、运行情况与最近几条事件。数据由 <see cref="Services.FrameInterpolationService"/> 维护。
    /// <para>
    /// 为什么要放进「属性」：RIFE 是否真的在补帧，界面上一眼看不出——滤镜被判死时播放照样继续，
    /// 只是帧率退回原样。这里把「选了哪档 / 倍数多少 / 滤镜在不在链上 / 最近报了什么」一次列清楚，
    /// 出问题不用翻日志。
    /// </para>
    /// </summary>
    private void AppendFrameInterpolationStatistics(List<PlayerStatisticItem> lines)
    {
        var mode = Services.FrameInterpolationService.LastMode;
        var modeText = mode switch
        {
            Models.Constants.FrameInterpolationMode.Off => "关闭",
            Models.Constants.FrameInterpolationMode.Mpv => $"mpv 内置补帧（屏幕刷新率决定输出帧率）",
            _ => $"RIFE 神经网络补帧 ×{Services.FrameInterpolationService.LastMultiplier:0.##}（模型 {Services.FrameInterpolationService.LastModelId}）",
        };

        lines.Add(new("帧插值", modeText));
        lines.Add(new("补帧运行", Services.FrameInterpolationService.RuntimeState));
        lines.Add(new("补帧引擎", Services.FrameInterpolationService.LastEngine));

        // GPU 与实时表现：这三项只有 mpv 侧给得出，走属性桥现查（每秒刷新一次，成本可忽略）.
        // estimated-vf-fps 是**输出**帧率（含补帧），和上面那一行的「帧率」（解码帧率）不是一回事——
        // RIFE ×2 时一个 25fps 的片源，这里应该看到 ~50。
        lines.Add(new("补帧 GPU", $"设备 {Services.FrameInterpolationService.LastGpuId}（0 = 第一块；多卡机器可切）"));

        var vfFps = "—";
        if (Player is not null && _cacheBridge is not null
            && _cacheBridge.TryGetDouble("estimated-vf-fps", out var fps) && fps > 0)
        {
            vfFps = $"{fps:F2} fps";
        }

        lines.Add(new("输出帧率", vfFps));

        var drops = "—";
        if (Player is not null && _cacheBridge is not null
            && _cacheBridge.TryGetInt64("frame-drop-count", out var dropCount) && dropCount >= 0)
        {
            drops = dropCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        lines.Add(new("丢帧（vo）", drops));

        // 推理耗时分布：每秒从回执里取一次，攒出 P50/P95/P99。
        // 单个 last-infer-ms 只说明「最后一次」，判断稳定性要看分位数。
        Services.FrameInterpolationService.PumpInferenceSample();
        var pct = Services.FrameInterpolationService.GetInferencePercentiles();
        if (pct is not null)
        {
            lines.Add(new("推理分位", string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"P50 {pct.Value.P50:F1} / P95 {pct.Value.P95:F1} / P99 {pct.Value.P99:F1} ms（{pct.Value.Count} 样本）")));
        }

        var runtime = Services.NativeRifeSupport.IsAvailable
            ? "原生 vf_rife（ONNX/DirectML）"
            : "不可用（缺少原生 vf_rife 滤镜）";
        lines.Add(new("补帧运行库", runtime));

        var events = Services.FrameInterpolationService.RecentEvents;
        if (events.Count == 0)
        {
            lines.Add(new("补帧日志", "还没有事件"));
        }
        else
        {
            for (var i = 0; i < events.Count; i++)
            {
                lines.Add(new(i == 0 ? "补帧日志" : string.Empty, events[i]));
            }
        }
    }

    /// <summary>
    /// 停滞 dump 与日志的概况。这两项只读文件、不发请求，放进来是为了让「属性」能直接看到诊断材料在哪。
    /// </summary>
    private static void AppendDiagnosticsStatistics(List<PlayerStatisticItem> lines)
    {
        var dumps = Services.Diagnostics.DiagnosticsReport.GetDumps();
        if (dumps.Count == 0)
        {
            lines.Add(new("播放停滞 dump", "无（Release 不采集；Debug 下命中判据才写）"));
        }
        else
        {
            var bytes = dumps.Sum(file => file.Length);
            var newest = dumps[0].LastWriteTime.ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            lines.Add(new("播放停滞 dump", $"{dumps.Count} 个 · {FormatBytes(bytes)} · 最近 {newest}"));
        }

        lines.Add(new("dump 目录", Services.Diagnostics.DiagnosticsReport.DumpFolder));

        var logs = Services.Diagnostics.DiagnosticsReport.GetRecentLogs();
        var logBytes = logs.Sum(file => file.Length);
        lines.Add(new(
            "日志",
            logs.Count == 0
                ? $"近 {Services.Diagnostics.DiagnosticsReport.LogWindow.TotalDays:0} 天没有日志"
                : $"近 {Services.Diagnostics.DiagnosticsReport.LogWindow.TotalDays:0} 天 {logs.Count} 个 · {FormatBytes(logBytes)}"));
    }

    /// <summary>
    /// 把字节数变成人看的大小.
    /// </summary>
    /// <param name="bytes">字节数.</param>
    /// <returns>带单位的字符串.</returns>
    private static string FormatBytes(long bytes)
        => bytes >= 1024L * 1024L ? $"{bytes / 1024d / 1024d:0.0} MB" : $"{bytes / 1024d:0.0} KB";

    /// <summary>
    /// 把广告片段的三个字段接到统计面板后面：有没有、时间戳、识别方式.
    /// </summary>
    private void AppendSponsorStatistics(List<PlayerStatisticItem> lines)
    {
        var segments = _sponsorSegments ?? [];
        if (segments.Count == 0)
        {
            lines.Add(new("广告片段", "没有"));
            return;
        }

        lines.Add(new("广告片段", $"有 {segments.Count} 段"));

        var ordered = segments.OrderBy(p => p.Start).ToList();
        const int maxShow = 6;
        var stamps = string.Join(
            "、",
            ordered.Take(maxShow).Select(p => $"{FormatSkipStamp(p.Start)}–{FormatSkipStamp(p.End)}"));
        if (ordered.Count > maxShow)
        {
            stamps += $"…共 {ordered.Count} 段";
        }

        lines.Add(new("广告时间戳", stamps));
        lines.Add(new(
            "识别方式",
            string.Join(" + ", ordered.Select(p => DescribeSponsorSource(p.Source)).Distinct())));
    }

    /// <summary>
    /// 片段来源转成人能看懂的说法：来自空降助手服务器，还是本地 AI 识别.
    /// </summary>
    private static string DescribeSponsorSource(string? source)
        => (source ?? string.Empty).ToLowerInvariant() switch
        {
            "sponsorblock" => "空降助手服务器（SponsorBlock）",
            "cloud" => "云端广告数据",
            "ai" => "AI 识别（字幕 / 音频）",
            "test" => "测试数据",
            "" => "未知来源",
            _ => source!,
        };
    /// <summary>
    /// 弹幕引擎与数量：当前实际走的渲染路径 + 弹幕总数 + 重复合并统计.
    /// </summary>
    private void AppendDanmakuStatistics(List<PlayerStatisticItem> lines)
    {
        lines.Add(new("弹幕引擎", DescribeDanmakuEngine()));
        var total = Danmaku.DanmakuTotalCount;
        lines.Add(new("弹幕总数", total > 0 ? $"{total:N0} 条" : "0 条"));
        if (Danmaku.DanmakuMergedGroupCount > 0)
        {
            lines.Add(new(
                "合并弹幕数量",
                $"{Danmaku.DanmakuMergedGroupCount:N0} 组（合并掉 {Danmaku.DanmakuMergedItemCount:N0} 条）"));
        }
        else
        {
            lines.Add(new("合并弹幕数量", "0"));
        }
    }

    private static string DescribeDanmakuEngine()
    {
        if (NativeDanmakuEngine.Available)
        {
            var useReactor = !string.Equals(
                Environment.GetEnvironmentVariable("BILICOPILOT_DANMAKU_REACTOR_CANVAS"),
                "0",
                StringComparison.Ordinal);
            return useReactor
                ? "Rust 原生 DanmakuEngine + Win2D（Reactor 画布）"
                : "Rust 原生 DanmakuEngine + Win2D（CanvasAnimatedControl）";
        }

        var renderer = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuRenderer, DanmakuRendererType.Win2D);
        return renderer == DanmakuRendererType.DirectX
            ? "DirectX 旧渲染器（原生引擎不可用，回退）"
            : "Win2D 旧渲染器（原生引擎不可用，回退）";
    }

    /// <summary>
    /// 显卡与占用：名字来自 DXGI（LUID 与解码/DirectML 对齐），占用来 PDH 的 GPU Engine 计数器.
    /// 补帧在跑时优先显示补帧真正用的那块卡，否则显示全系统最忙的那块.
    /// </summary>
    private void AppendGpuStatistics(List<PlayerStatisticItem> lines)
    {
        var sample = Services.GpuMonitor.Sample(Services.FrameInterpolationService.LastGpuLuid);
        if (sample is null)
        {
            lines.Add(new("GPU", "读取失败（PDH 计数器不可用）"));
            return;
        }

        var adapter = Services.GpuMonitor.FindByLuid(sample.Luid);
        var name = adapter?.Name ?? sample.AdapterName;
        lines.Add(new("GPU", string.IsNullOrEmpty(name) ? "未知适配器" : name));

        if (adapter is not null)
        {
            lines.Add(new("GPU 显存", $"{adapter.MemoryText}（{adapter.VendorName}）"));
            lines.Add(new("GPU LUID", adapter.LuidText));
        }

        lines.Add(new("GPU 占用", $"{sample.Busiest:F1}%（{sample.BusiestEngine}）"));

        foreach (var engine in new[] { "3D", "Compute", "VideoDecode", "VideoEncode", "VideoProcessing", "Copy" })
        {
            if (sample.Engines.TryGetValue(engine, out var value) && value > 0.05)
            {
                lines.Add(new($"　{engine}", $"{value:F1}%"));
            }
        }
    }

    /// <summary>按标签归类到面板分组.</summary>
    private static string SectionFor(string label)
    {
        if (label.Contains("弹幕"))
        {
            return "弹幕";
        }

        if (label.Contains("补帧") || label.Contains("RIFE") || label.Contains("输出帧率") || label.Contains("丢帧") || label.Contains("帧插值"))
        {
            return "补帧";
        }

        if (label.Contains("GPU"))
        {
            return "显卡";
        }

        if (label.Contains("缓存") || label.Contains("网络") || label.Contains("缓冲") || label.Contains("下载"))
        {
            return "网络与缓存";
        }

        if (label.Contains("分辨率") || label.Contains("编码") || label.Contains("色") || label.Contains("HDR") || label.Contains("帧率") || label.Contains("视频"))
        {
            return "视频";
        }

        if (label.Contains("dump") || label.Contains("日志") || label.Contains("诊断"))
        {
            return "诊断";
        }

        return "播放";
    }
    /// <summary>
    /// 按 Section 分组，并左右均衡（两侧行数尽量接近），供两列面板绑定.
    /// </summary>
    private void RebuildStatisticsSections(IReadOnlyList<PlayerStatisticItem> lines)
    {
        StatisticsSections.Clear();
        StatisticsLeft.Clear();
        StatisticsRight.Clear();

        var order = new List<string>();
        var buckets = new Dictionary<string, List<PlayerStatisticItem>>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            var key = string.IsNullOrEmpty(line.Section) ? "其它" : line.Section;
            if (!buckets.TryGetValue(key, out var bucket))
            {
                bucket = new List<PlayerStatisticItem>();
                buckets[key] = bucket;
                order.Add(key);
            }

            bucket.Add(line);
        }

        var sections = new List<PlayerStatisticSection>();
        foreach (var key in order)
        {
            sections.Add(new PlayerStatisticSection(key, buckets[key]));
            StatisticsSections.Add(new PlayerStatisticSection(key, buckets[key]));
        }

        // 左右按行数贪心均衡：每个分组放进「当前行数较少」的一列。
        // 原写法是 `leftCount < total / 2 || StatisticsRight.Count == 0` ——
        // 右列一旦为空，后半截条件恒为真，于是所有分组都塞进左列、右列永远是空的：
        // 面板看着是单列、右半边整片浪费（t55 真机实测，t66 修）。
        var leftItems = 0;
        var rightItems = 0;
        foreach (var section in sections)
        {
            if (leftItems <= rightItems)
            {
                StatisticsLeft.Add(section);
                leftItems += section.Items.Count;
            }
            else
            {
                StatisticsRight.Add(section);
                rightItems += section.Items.Count;
            }
        }

        // 全塞在左列时（只有一个分组）也要把右列留空，不能重复显示.
    }

}
