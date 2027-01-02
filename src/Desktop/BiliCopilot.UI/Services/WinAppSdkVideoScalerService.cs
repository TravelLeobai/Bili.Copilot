// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Windows.AI;
using Microsoft.Windows.AI.Video;

// 2.7.1-experimental 的 VideoScaler 系列 API 全部标了 [Experimental]（CS8305）。
// 本文件是唯一封装点，按调用点局部关闭该告警；不写进 NoWarn，其它文件误用仍会报警.
#pragma warning disable CS8305

namespace BiliCopilot.UI.Services;

/// <summary>
/// WinAppSDK 2.7.1-experimental 的 <see cref="VideoScaler"/>（VSR）独立实验探针.
/// <para>
/// 实查 2.7.1-experimental 的 <c>Microsoft.Windows.AI.Video.winmd</c>：
/// <list type="bullet">
/// <item>命名空间 <c>Microsoft.Windows.AI.Video</c>；</item>
/// <item><c>VideoScaler.GetReadyState()</c> → <c>AIFeatureReadyState</c>；
/// <c>VideoScaler.CreateAsync(VideoScalerCreationOptions)</c> →
/// <c>IAsyncOperation&lt;VideoScaler&gt;</c>；</item>
/// <item><c>VideoScalerCreationOptions</c>：<c>ExecutionDevice</c>（<c>AIComputeDevice</c>：
/// Default/CPU/NPU/GPU）、<c>Scenario</c>（FaceFocused/TextFocused/Gaming/Stabilization）、
/// <c>QualityPreference</c>（Automatic/FavorPerformance/FavorQuality）；</item>
/// <item><c>VideoScalerOptions</c>：<c>InputColorMatrix</c>（Bt601=2 / Bt709=1）与
/// <c>InputColorRange</c>（Full=1 / Limited=2），仅对 NV12 Surface 输入生效，ScaleImageBuffer 忽略；</item>
/// <item><c>Scale(IDirect3DSurface, IDirect3DSurface, VideoScalerOptions)</c> 返回
/// <c>VideoScalerResult</c>（Status）。</item>
/// </list>
/// </para>
/// <para>
/// 持久化：2.7.1-experimental 没有公开的“编译模型缓存”API（发布说明只写运行时在合格 NPU 路径上
/// 默认启用内部缓存，无公开方法签名）。本服务只持久化最近一次成功的设备/场景/画质选择与耗时
/// （<c>video-scaler-probe.json</c>），下次探测优先尝试该设备并记录“缓存设备命中”，不伪装成模型缓存.
/// </para>
/// <para>
/// 与播放主链路零耦合：本服务不订阅/不替换 libmpv + VSR/RIFE 链路，只在
/// <c>BILICOPILOT_ENABLE_VIDEO_SCALER=1</c> 时于启动后做一次异步探测，或由诊断入口按需调用；
/// 设备/权限/运行时缺失一律返回 Created=false 并写 StartupTrace，不抛给调用方.
/// </para>
/// <para>
/// 环境变量：<c>BILICOPILOT_ENABLE_VIDEO_SCALER=1</c>（启动探测）；
/// <c>BILICOPILOT_VIDEO_SCALER_DEVICE=NPU|GPU|CPU|Default</c>（指定单一设备，默认按 NPU→GPU→CPU→Default 探测）；
/// <c>BILICOPILOT_VIDEO_SCALER_MATRIX=Bt709|Bt601</c>（默认 Bt709）；
/// <c>BILICOPILOT_VIDEO_SCALER_RANGE=Limited|Full</c>（默认 Limited，视频 NV12 常见配置）；
/// <c>BILICOPILOT_VIDEO_SCALER_SCENARIO=FaceFocused|TextFocused|Gaming|Stabilization</c>（默认 FaceFocused）；
/// <c>BILICOPILOT_VIDEO_SCALER_QUALITY=Automatic|FavorPerformance|FavorQuality</c>（默认 Automatic）.
/// </para>
/// </summary>
public static class WinAppSdkVideoScalerService
{
    /// <summary>启动探测开关（默认关闭，按需显式开启）.</summary>
    public const string EnableEnv = "BILICOPILOT_ENABLE_VIDEO_SCALER";

    /// <summary>指定单一计算设备的环境变量.</summary>
    public const string DeviceEnv = "BILICOPILOT_VIDEO_SCALER_DEVICE";

    /// <summary>NV12 输入色彩矩阵环境变量.</summary>
    public const string MatrixEnv = "BILICOPILOT_VIDEO_SCALER_MATRIX";

    /// <summary>NV12 输入色彩范围环境变量.</summary>
    public const string RangeEnv = "BILICOPILOT_VIDEO_SCALER_RANGE";

    /// <summary>场景环境变量.</summary>
    public const string ScenarioEnv = "BILICOPILOT_VIDEO_SCALER_SCENARIO";

    /// <summary>画质偏好环境变量.</summary>
    public const string QualityEnv = "BILICOPILOT_VIDEO_SCALER_QUALITY";

    private const string CacheFileName = "video-scaler-probe.json";

    private static readonly Lock StateLock = new();
    private static readonly SemaphoreSlim ProbeGate = new(1, 1);
    private static VideoScaler? _scaler;
    private static VideoScalerProbeSnapshot? _lastSnapshot;
    private static string _lastConfigKey = string.Empty;

    /// <summary>
    /// 是否允许启动后自动探测（设置项「实验性 VideoScaler 探测」或环境变量 <c>BILICOPILOT_ENABLE_VIDEO_SCALER=1</c>，默认关闭）.
    /// </summary>
    public static bool IsEnabled
        => IsTruthy(EnableEnv)
            || Toolkits.SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.EnableExperimentalVideoScaler, false);

    /// <summary>
    /// 最近一次探测结果；未探测过为 null.
    /// </summary>
    public static VideoScalerProbeSnapshot? LastSnapshot
    {
        get
        {
            lock (StateLock)
            {
                return _lastSnapshot;
            }
        }
    }

    /// <summary>
    /// 当前颜色/场景/画质配置的诊断摘要（不触发创建）.
    /// </summary>
    /// <returns>形如 <c>device=auto matrix=Bt709 range=Limited scenario=FaceFocused quality=Automatic</c> 的文本.</returns>
    public static string DescribeConfiguration()
    {
        var device = Environment.GetEnvironmentVariable(DeviceEnv);
        return $"device={(string.IsNullOrWhiteSpace(device) ? "auto(NPU,GPU,CPU,Default)" : device)} "
            + $"matrix={ParseMatrix().Item2} range={ParseRange().Item2} scenario={ParseScenario().Item2} quality={ParseQuality().Item2}";
    }

    /// <summary>
    /// 构造一份 NV12 缩放选项（BT.601/BT.709 + Full/Limited，取自环境变量）.
    /// </summary>
    /// <returns><see cref="VideoScalerOptions"/>.</returns>
    public static VideoScalerOptions CreateScaleOptions()
    {
        var (matrix, _) = ParseMatrix();
        var (range, _) = ParseRange();
        var options = new VideoScalerOptions
        {
            InputColorMatrix = matrix,
            InputColorRange = range,
        };
        return options;
    }

    /// <summary>
    /// 按需探测可用计算设备并初始化 VideoScaler；成功结果缓存（含持久化），失败自动降级.
    /// </summary>
    /// <param name="force">true 时释放已缓存实例并重新探测.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>探测快照，永不抛异常.</returns>
    public static async Task<VideoScalerProbeSnapshot> ProbeAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        try
        {
            await ProbeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail("video-scaler:gate", ex);
            return new VideoScalerProbeSnapshot(
                false,
                "Unknown",
                string.Empty,
                ParseScenario().Item2,
                ParseQuality().Item2,
                ParseMatrix().Item2,
                ParseRange().Item2,
                0d,
                false,
                string.Empty,
                "unknown",
                $"probe gate failed: {ex.GetType().Name}: {ex.Message}");
        }

        try
        {
            var scenario = ParseScenario().Item1;
            var quality = ParseQuality().Item1;
            var (matrix, matrixName) = ParseMatrix();
            var (range, rangeName) = ParseRange();
            var configKey = $"{scenario}|{quality}|{matrixName}|{rangeName}|{Environment.GetEnvironmentVariable(DeviceEnv) ?? string.Empty}";
            lock (StateLock)
            {
                if (!force && _scaler is not null && _lastSnapshot is not null && string.Equals(_lastConfigKey, configKey, StringComparison.Ordinal))
                {
                    var cached = _lastSnapshot;
                    Services.StartupTrace.Mark("video-scaler:probe", $"result=cached device={cached.Device} initMs={cached.InitMilliseconds:F1}");
                    return cached;
                }
            }

            if (force || !string.Equals(_lastConfigKey, configKey, StringComparison.Ordinal))
            {
                ResetScalerInstance();
            }

            _lastConfigKey = configKey;
            var copilotPlus = ProbeCopilotPlusCapability();
            var cachedRecord = ReadCache();
            var deviceOrder = BuildDeviceOrder(cachedRecord?.Device);
            var stopwatch = Stopwatch.StartNew();
            var attempts = new List<string>();
            var error = string.Empty;
            string readyState;

            try
            {
                var ready = VideoScaler.GetReadyState();
                readyState = ready.ToString();
                Services.StartupTrace.Mark("video-scaler:ready-state", $"{readyState} copilotPlusPc={copilotPlus}");
                if (ready != AIFeatureReadyState.Ready)
                {
                    var snapshot = BuildSnapshot(false, readyState, string.Empty, scenario.ToString(), quality.ToString(), matrixName, rangeName, 0d, false, string.Empty, copilotPlus, $"GetReadyState={ready}");
                    Publish(snapshot);
                    return snapshot;
                }
            }
            catch (Exception ex)
            {
                Services.StartupTrace.Fail("video-scaler:ready-state", ex);
                var snapshot = BuildSnapshot(false, "Exception", string.Empty, scenario.ToString(), quality.ToString(), matrixName, rangeName, 0d, false, string.Empty, copilotPlus, $"{ex.GetType().Name}: {ex.Message}");
                Publish(snapshot);
                return snapshot;
            }

            foreach (var device in deviceOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attemptWatch = Stopwatch.StartNew();
                try
                {
                    var creationOptions = new VideoScalerCreationOptions
                    {
                        ExecutionDevice = device,
                        Scenario = scenario,
                        QualityPreference = quality,
                    };
                    var scaler = await VideoScaler.CreateAsync(creationOptions).AsTask(cancellationToken).ConfigureAwait(false);
                    attemptWatch.Stop();
                    if (scaler is null)
                    {
                        attempts.Add($"{device}:null");
                        continue;
                    }

                    lock (StateLock)
                    {
                        _scaler = scaler;
                    }

                    stopwatch.Stop();
                    var cachedHit = cachedRecord is not null
                        && string.Equals(cachedRecord.Device, device.ToString(), StringComparison.OrdinalIgnoreCase);
                    var ok = BuildSnapshot(
                        true,
                        readyState,
                        device.ToString(),
                        scenario.ToString(),
                        quality.ToString(),
                        matrixName,
                        rangeName,
                        attemptWatch.Elapsed.TotalMilliseconds,
                        cachedHit,
                        string.Join(";", attempts),
                        copilotPlus,
                        string.Empty);
                    Publish(ok);
                    SaveCache(new CacheRecord(device.ToString(), scenario.ToString(), quality.ToString(), attemptWatch.Elapsed.TotalMilliseconds, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    Services.StartupTrace.Mark(
                        "video-scaler:probe",
                        $"result=created device={device} initMs={attemptWatch.Elapsed.TotalMilliseconds:F1} cachedDeviceHit={cachedHit} mode={CreateScaleOptionsSummary(matrix, range)}");
                    return ok;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    attemptWatch.Stop();
                    attempts.Add($"{device}:{ex.GetType().Name}(0x{ex.HResult:X8})");
                    Services.StartupTrace.Fail($"video-scaler:create:{device}", ex);
                }
            }

            stopwatch.Stop();
            error = $"all devices failed: {string.Join(";", attempts)}";
            var failed = BuildSnapshot(false, readyState, string.Empty, scenario.ToString(), quality.ToString(), matrixName, rangeName, stopwatch.Elapsed.TotalMilliseconds, false, string.Join(";", attempts), copilotPlus, error);
            Publish(failed);
            Services.StartupTrace.Mark("video-scaler:probe", $"result=failed attempts={error}");
            return failed;
        }
        catch (OperationCanceledException)
        {
            var cancelled = BuildSnapshot(
                false,
                "Cancelled",
                string.Empty,
                ParseScenario().Item2,
                ParseQuality().Item2,
                ParseMatrix().Item2,
                ParseRange().Item2,
                0d,
                false,
                string.Empty,
                "unknown",
                "cancelled");
            Services.StartupTrace.Mark("video-scaler:probe", "result=cancelled");
            return cancelled;
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail("video-scaler:probe", ex);
            var failed = BuildSnapshot(
                false,
                "Exception",
                string.Empty,
                ParseScenario().Item2,
                ParseQuality().Item2,
                ParseMatrix().Item2,
                ParseRange().Item2,
                0d,
                false,
                string.Empty,
                "unknown",
                $"{ex.GetType().Name}: {ex.Message}");
            Publish(failed);
            return failed;
        }
        finally
        {
            ProbeGate.Release();
        }
    }

    /// <summary>
    /// 启动后探测（仅 <c>BILICOPILOT_ENABLE_VIDEO_SCALER=1</c> 时动作），异常全吞.
    /// </summary>
    /// <returns>探测任务.</returns>
    public static Task RunStartupProbeIfEnabledAsync()
        => IsEnabled ? ProbeAsync() : Task.CompletedTask;

    /// <summary>
    /// 释放缓存的 VideoScaler 实例（不影响正在进行的探测返回结果）.
    /// </summary>
    public static void ResetScalerInstance()
    {
        VideoScaler? scaler;
        lock (StateLock)
        {
            scaler = _scaler;
            _scaler = null;
        }

        try
        {
            scaler?.Dispose();
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail("video-scaler:dispose", ex);
        }
    }

    private static void Publish(VideoScalerProbeSnapshot snapshot)
    {
        lock (StateLock)
        {
            _lastSnapshot = snapshot;
        }

        try
        {
            Services.StartupTrace.Mark(snapshot.Created ? "video-scaler:result" : "video-scaler:degraded", snapshot.ToSummary());
            Serilog.Log.Information("VideoScaler 实验探针：{Summary}", snapshot.ToSummary());
        }
        catch
        {
            // 日志失败不影响主流程.
        }
    }

    private static VideoScalerProbeSnapshot BuildSnapshot(
        bool created,
        string readyState,
        string device,
        string scenario,
        string quality,
        string matrix,
        string range,
        double initMilliseconds,
        bool cachedDeviceHit,
        string attempts,
        string copilotPlusPc,
        string error)
        => new(
            created,
            readyState,
            device,
            scenario,
            quality,
            matrix,
            range,
            initMilliseconds,
            cachedDeviceHit,
            attempts,
            copilotPlusPc,
            error);

    private static string CreateScaleOptionsSummary(VideoColorMatrix matrix, VideoColorRange range)
        => $"nv12Matrix={matrix} nv12Range={range}";

    private static (VideoColorMatrix Value, string Name) ParseMatrix()
    {
        var raw = Environment.GetEnvironmentVariable(MatrixEnv);
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse<VideoColorMatrix>(raw.Trim(), true, out var value) && Enum.IsDefined(value))
        {
            return (value, value.ToString());
        }

        return (VideoColorMatrix.Bt709, nameof(VideoColorMatrix.Bt709));
    }

    private static (VideoColorRange Value, string Name) ParseRange()
    {
        var raw = Environment.GetEnvironmentVariable(RangeEnv);
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse<VideoColorRange>(raw.Trim(), true, out var value) && Enum.IsDefined(value))
        {
            return (value, value.ToString());
        }

        return (VideoColorRange.Limited, nameof(VideoColorRange.Limited));
    }

    private static (VideoScalerScenario Value, string Name) ParseScenario()
    {
        var raw = Environment.GetEnvironmentVariable(ScenarioEnv);
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse<VideoScalerScenario>(raw.Trim(), true, out var value) && Enum.IsDefined(value))
        {
            return (value, value.ToString());
        }

        return (VideoScalerScenario.FaceFocused, nameof(VideoScalerScenario.FaceFocused));
    }

    private static (VideoScalerQualityPreference Value, string Name) ParseQuality()
    {
        var raw = Environment.GetEnvironmentVariable(QualityEnv);
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse<VideoScalerQualityPreference>(raw.Trim(), true, out var value) && Enum.IsDefined(value))
        {
            return (value, value.ToString());
        }

        return (VideoScalerQualityPreference.Automatic, nameof(VideoScalerQualityPreference.Automatic));
    }

    private static string ProbeCopilotPlusCapability()
    {
        try
        {
            return AICapabilities.HasAICapability(AICapabilityCategory.CopilotPlusPC) ? "true" : "false";
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Mark("video-scaler:capability", $"copilotPlusPc=unknown ({ex.GetType().Name})");
            return "unknown";
        }
    }

    private static AIComputeDevice[] BuildDeviceOrder(string? cachedDevice)
    {
        var order = new List<AIComputeDevice>();
        var requestedRaw = Environment.GetEnvironmentVariable(DeviceEnv);
        if (!string.IsNullOrWhiteSpace(requestedRaw)
            && Enum.TryParse<AIComputeDevice>(requestedRaw.Trim(), true, out var requested)
            && Enum.IsDefined(requested))
        {
            order.Add(requested);
            return [.. order];
        }

        if (!string.IsNullOrWhiteSpace(cachedDevice)
            && Enum.TryParse<AIComputeDevice>(cachedDevice, true, out var cached)
            && Enum.IsDefined(cached))
        {
            order.Add(cached);
        }

        foreach (var device in new[] { AIComputeDevice.NPU, AIComputeDevice.GPU, AIComputeDevice.CPU, AIComputeDevice.Default })
        {
            if (!order.Contains(device))
            {
                order.Add(device);
            }
        }

        return [.. order];
    }

    private static string CachePath
    {
        get
        {
            try
            {
                return Path.Combine(Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path, CacheFileName);
            }
            catch
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BiliCopilot", CacheFileName);
            }
        }
    }

    private static CacheRecord? ReadCache()
    {
        try
        {
            var path = CachePath;
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            var record = JsonSerializer.Deserialize<CacheRecord>(json);
            if (record is null || string.IsNullOrWhiteSpace(record.Device))
            {
                return null;
            }

            Services.StartupTrace.Mark("video-scaler:cache-hit", $"device={record.Device} initMs={record.InitMilliseconds:F1} savedAt={record.SavedAtUnixMs}");
            return record;
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Mark("video-scaler:cache-miss", $"{ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static void SaveCache(CacheRecord record)
    {
        try
        {
            var path = CachePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(path, JsonSerializer.Serialize(record));
        }
        catch (Exception ex)
        {
            Services.StartupTrace.Fail("video-scaler:cache-write", ex);
        }
    }

    private static bool IsTruthy(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var value = raw.Trim();
        return string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record CacheRecord(string Device, string Scenario, string Quality, double InitMilliseconds, long SavedAtUnixMs);
}

/// <summary>
/// 一次 VideoScaler 探测的结果快照.
/// </summary>
/// <param name="Created">是否成功创建 VideoScaler 实例.</param>
/// <param name="ReadyState">VideoScaler.GetReadyState() 的结果文本.</param>
/// <param name="Device">实际命中的计算设备（NPU/GPU/CPU/Default），失败为空.</param>
/// <param name="Scenario">场景.</param>
/// <param name="Quality">画质偏好.</param>
/// <param name="Matrix">NV12 输入矩阵.</param>
/// <param name="Range">NV12 输入范围.</param>
/// <param name="InitMilliseconds">本次 CreateAsync 耗时（毫秒）.</param>
/// <param name="CachedDeviceHit">命中的设备是否与上次持久化的设备一致.</param>
/// <param name="Attempts">失败尝试摘要.</param>
/// <param name="CopilotPlusPc">AICapabilities CopilotPlusPC 能力探测结果（true/false/unknown）.</param>
/// <param name="Error">失败原因；成功为空.</param>
public sealed record VideoScalerProbeSnapshot(
    bool Created,
    string ReadyState,
    string Device,
    string Scenario,
    string Quality,
    string Matrix,
    string Range,
    double InitMilliseconds,
    bool CachedDeviceHit,
    string Attempts,
    string CopilotPlusPc,
    string Error)
{
    /// <summary>
    /// 一行诊断摘要.
    /// </summary>
    /// <returns>诊断文本.</returns>
    public string ToSummary()
        => $"created={Created} ready={ReadyState} device={(Device.Length == 0 ? "none" : Device)} scenario={Scenario} quality={Quality} "
            + $"nv12Matrix={Matrix} nv12Range={Range} initMs={InitMilliseconds:F1} cachedDeviceHit={CachedDeviceHit} "
            + $"copilotPlusPc={CopilotPlusPc} attempts={Attempts} error={(Error.Length == 0 ? "none" : Error)}";
}

#pragma warning restore CS8305
