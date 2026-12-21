using System.Collections.Frozen;
using System.Text.Json;
// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text;
using BiliCopilot.UI.Models.Constants;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 帧插值（补帧）的落地实现.
/// <para>
/// mpv 只暴露了少量强类型 setter（见 MpvClient），没有通用的 <c>set property</c>，
/// 但它给了 <c>LoadScriptAsync</c>——所以这里用「生成一小段 Lua 脚本 → 加载」的方式改
/// <c>video-sync</c> / <c>interpolation</c> / <c>vf</c>，不改动内核封装.
/// </para>
/// <para>
/// 三种模式：
/// <list type="bullet">
/// <item><see cref="FrameInterpolationMode.Off"/>：关掉插值并摘掉 RIFE 滤镜.</item>
/// <item><see cref="FrameInterpolationMode.Mpv"/>：mpv 内置补帧（display-resample + tscale），零依赖.</item>
/// <item><see cref="FrameInterpolationMode.Rife"/>：VapourSynth 的 core.rife（vs-rife-ncnn-vulkan）推理补帧.</item>
/// </list>
/// </para>
/// </summary>
internal static class FrameInterpolationService
{
    /// <summary>
    /// 把进程工作目录固定到应用目录.
    /// <para>
    /// 打包应用的 cwd 是 <c>C:\WINDOWS\system32</c>，而 mpv 的滤镜参数不能带盘符冒号
    /// （<c>model-path=E:/…</c> 会把 <c>E</c> 当成前一个参数的值，报 "Invalid parameter for
    /// enabled flag"）。所以模型只能用相对路径，而相对路径要成立，cwd 必须是应用目录.
    /// </para>
    /// </summary>
    static FrameInterpolationService()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(dir)
                && !string.Equals(Environment.CurrentDirectory, dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                Directory.SetCurrentDirectory(dir);
            }
        }
        catch
        {
            // 改不了就退到绝对路径（会带冒号，滤镜可能挂不上，但至少不崩）.
        }
    }
    /// <summary>
    /// 生成的 vpy 脚本文件名（放在脚本目录下）.
    /// </summary>
    private const string RifeScriptName = "bili-rife.vpy";

    /// <summary>
    /// 脚本目录里保留的文件上限（lua + vpy 一共），超出的按修改时间从旧到新删.
    /// </summary>
    private const int KeptScriptFiles = 12;

    /// <summary>
    /// RIFE 模型编号，取值见 styler00dollar/VapourSynth-RIFE-ncnn-Vulkan 的 plugin.cpp：
    /// 70 = v4.25-lite（显存占用小、实时性最好），19 = v4.4-fast，68 = v4.24-ensemble（质量最高、最慢）.
    /// </summary>
    private const int RifeModelLite = 70;

    /// <summary>
    /// 模型档位到 vs-rife 模型编号的映射（编号定义见 styler00dollar 的 plugin.cpp）：
    /// 19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble.
    /// </summary>
    private static readonly FrozenDictionary<FrameInterpolationModel, int> RifeModelIds = new Dictionary<FrameInterpolationModel, int>
    {
        [FrameInterpolationModel.Lite] = 70,
        [FrameInterpolationModel.Fast] = 19,
        [FrameInterpolationModel.Quality] = 68,
    }.ToFrozenDictionary();

    /// <summary>
    /// 内置运行库目录名（跟随程序输出目录）.
    /// <para>
    /// 目录结构（由 <c>tools/fetch-vapoursynth.ps1</c> 生成）：
    /// <code>
    /// vapoursynth\
    ///   python.exe / python3xx.dll / VapourSynth.dll   ← VapourSynth 便携版 + 嵌入式 Python
    ///   vs-plugins\librife_windows_x86-64.dll          ← core.rife 插件
    ///   models\rife-v4.25-lite\*                        ← 模型
    /// </code>
    /// </para>
    /// </summary>
    private const string BundledRuntimeFolder = "vapoursynth";

    private static bool _bundledWired;

    /// <summary>
    /// 最近几条补帧相关事件（给「属性」面板显示用，最多留 6 条）.
    /// </summary>
    private static readonly Queue<string> RecentEventQueue = new();

    /// <summary>
    /// 当前运行的简短状态：滤镜是否真的在链上、有没有被判死.
    /// </summary>
    public static string RuntimeState { get; private set; } = "未启用";

    /// <summary>
    /// 最近一次成功应用的模式.
    /// </summary>
    public static FrameInterpolationMode LastMode { get; private set; } = FrameInterpolationMode.Off;

    /// <summary>
    /// 最近一次成功应用的倍数.
    /// </summary>
    public static double LastMultiplier { get; private set; } = 2d;

    /// <summary>
    /// 最近一次成功应用的模型编号（19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble）.
    /// </summary>
    public static int LastModelId { get; private set; } = RifeModelLite;

    /// <summary>
    /// 最近一次成功应用时用的 Vulkan 设备序号（ncnn 的 gpu_id）.
    /// </summary>
    public static int LastGpuId { get; private set; }

    /// <summary>
    /// 最近一次补帧用的预处理高度（0 = 原始分辨率）.
    /// </summary>
    public static int LastPreScaleHeight { get; private set; }

    /// <summary>
    /// 最近一次补帧实际走的引擎（原生 vf_rife / VapourSynth），给「属性」面板显示.
    /// </summary>
    public static string LastEngine { get; private set; } = "未启用";
    /// <summary>
    /// 原生 vf_rife 的挂载回执文件路径：Lua 挂完滤镜后把 vf-metadata 写这里，
    /// C# 侧靠它判断「到底挂上了没有」—— 只看 LoadScriptAsync 有没有抛异常是不够的，
    /// mpv 的 vf add 是异步的，失败只会在日志里出现一行，命令本身照样返回成功.
    /// </summary>
    /// <summary>每次应用递增的世代号，用于让旧 Lua 定时器自行失效.</summary>
    private static int _generation;
    private static bool LastUsedNative;
    /// <summary>回执里读到的推理适配器（LUID 与名字），属性面板据此显示真实用的哪块卡.</summary>
    internal static string LastGpuLuid { get; private set; } = string.Empty;
    /// <summary>当前世代回执文件路径，统计面板按它轮询真实推理耗时.</summary>
    internal static string CurrentStatusPath { get; private set; } = string.Empty;
    internal static string LastGpuName { get; private set; } = string.Empty;

    /// <summary>
    /// 最近几条补帧事件（新的在前）.
    /// </summary>
    public static IReadOnlyList<string> RecentEvents => RecentEventQueue.Reverse().ToArray();

    /// <summary>
    /// 记一条补帧事件（写进「属性」面板的补帧日志，同时进 Serilog）.
    /// </summary>
    /// <param name="message">事件文本.</param>
    public static void Note(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss} {message}");
        RecentEventQueue.Enqueue(line);
        while (RecentEventQueue.Count > 6)
        {
            RecentEventQueue.Dequeue();
        }
    }

    /// <summary>
    /// 观察 mpv 日志里与补帧相关的行，更新运行状态.
    /// <para>
    /// RIFE 是否真的在跑，外部唯一能看到的信号就是 mpv 的这几句：
    /// 滤镜被建起来（无输出）、<c>Creating filter 'vapoursynth' failed</c>、
    /// <c>Disabling filter bili-rife because it has failed</c>、以及 Python 异常。
    /// </para>
    /// </summary>
    /// <param name="message">mpv 日志行.</param>
    public static void NoteMpvLog(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        if (message.Contains("Disabling filter bili-rife", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "滤镜被判死（已从链上摘除，画面回落到原帧率）";
            Note("mpv 禁用了 bili-rife 滤镜");
            return;
        }

        if (message.Contains("Creating filter 'vapoursynth' failed", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "VapourSynth 滤镜创建失败（运行库没被 mpv 找到）";
            Note("vapoursynth 滤镜创建失败");
            return;
        }

        if (message.Contains("Failed to load VapourSynth", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "加载 VSScript 失败（VSSCRIPT_PATH/PATH 未生效）";
            Note("加载 VapourSynth VSScript 失败");
            return;
        }

        if (message.Contains("vapoursynth.Error", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Python exception", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "脚本报错（看补帧日志里的 Python 异常）";
            Note(message.Length > 110 ? message[..110] : message);
        }
    }

    internal static string ScriptDirectory
    {
        get
        {
            var dir = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "scripts");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// 内置运行库目录（不存在则为 null）.
    /// </summary>
    public static string? BundledRuntimePath
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, BundledRuntimeFolder);
            return Directory.Exists(dir) ? dir : null;
        }
    }

    /// <summary>
    /// 应用指定模式.
    /// </summary>
    /// <param name="client">mpv 客户端.</param>
    /// <param name="mode">目标模式.</param>
    /// <param name="factor">补帧倍数（仅 RIFE 生效）.</param>
    /// <param name="model">RIFE 模型档位（仅 RIFE 生效）.</param>
    /// <param name="gpuId">ncnn 的 Vulkan 设备序号（0 = 第一块，多卡机器用它指定 3070）.</param>
    /// <param name="preScaleHeight">补帧前把画面缩到这个高度（0 = 原始分辨率）.</param>
    /// <param name="logger">日志.</param>
    /// <returns>实际生效的模式（RIFE 不可用时会被降级成 <see cref="FrameInterpolationMode.Mpv"/>）.</returns>
    public static async Task<FrameInterpolationMode> ApplyAsync(
        MpvClient client,
        FrameInterpolationMode mode,
        FrameInterpolationFactor factor,
        FrameInterpolationModel model,
        int gpuId,
        int preScaleHeight,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        // 每次应用都递增世代号：旧脚本里的定时器靠它认出自己已过期，避免切模式后又被挂回来.
        var generation = Interlocked.Increment(ref _generation);
        var statusPath = Path.Combine(ScriptDirectory, string.Create(
            CultureInfo.InvariantCulture,
            $"rife-status-{generation}.json"));
        CurrentStatusPath = statusPath;

        // 原生 vf_rife 在时不依赖 VapourSynth —— 之前这里无条件要求 VS 可用，会在新 dll 上把
        // 「RIFE」静默降级成内置补帧，用户看到勾上了其实没补（假开关之一）.
        if (mode == FrameInterpolationMode.Rife && !NativeRifeSupport.IsAvailable && !IsVapourSynthAvailable(out var reason))
        {
            logger?.LogWarning("帧插值：VapourSynth 不可用（{Reason}），本次改用 mpv 内置补帧", reason);
            Note("VapourSynth 不可用，已降级内置补帧：" + reason);
            mode = FrameInterpolationMode.Mpv;
        }

        // 状态先落定，回执校验之后只做「补充」，不再整段覆盖 —— 否则刚读到的推理数据会被
        // 下面那句 "RIFE 已挂载，等待首帧" 冲掉.
        LastMode = mode;
        LastMultiplier = ToMultiplier(factor);
        LastModelId = ToModelId(model);
        LastGpuId = gpuId;
        LastPreScaleHeight = preScaleHeight;
        RuntimeState = mode switch
        {
            FrameInterpolationMode.Off => "已关闭",
            FrameInterpolationMode.Mpv => "mpv 内置补帧（无外部滤镜）",
            _ => "RIFE 挂载中…",
        };

        var lua = mode switch
        {
            FrameInterpolationMode.Off => BuildOffScript(generation),
            FrameInterpolationMode.Mpv => BuildMpvInterpolationScript(generation),
            _ => BuildRifeScriptCore(factor, model, gpuId, preScaleHeight, generation, statusPath, logger),
        };

        var path = Path.Combine(ScriptDirectory, string.Create(
            CultureInfo.InvariantCulture,
            $"bili-interp-{DateTime.UtcNow.Ticks}.lua"));
        await File.WriteAllTextAsync(path, lua, Encoding.UTF8).ConfigureAwait(false);
        await client.LoadScriptAsync(path).ConfigureAwait(false);

        if (mode == FrameInterpolationMode.Rife && LastUsedNative)
        {
            var receipt = await WaitForReceiptAsync(statusPath, TimeSpan.FromSeconds(14), logger).ConfigureAwait(false);
            if (receipt is null || !receipt.Ok)
            {
                // 有更新的应用进来了：本次结果作废，别去动别人刚建立的链路和状态.
                if (generation != Volatile.Read(ref _generation))
                {
                    logger?.LogInformation("帧插值：gen={Gen} 的结果已过期（当前 {Cur}），忽略", generation, _generation);
                    return LastMode;
                }

                var detail = receipt?.Reason ?? "无回执（Lua 没跑完或脚本没加载）";
                // 真清理：摘掉滤镜、把帧同步复位，而不是只在 UI 上写 Off.
                await ApplyAsyncCore(client, BuildOffScript(Interlocked.Increment(ref _generation)), logger).ConfigureAwait(false);
                RuntimeState = "原生滤镜未生效：" + detail;
                LastEngine = "原生 vf_rife（未生效）";
                LastMode = FrameInterpolationMode.Off;
                LastMultiplier = 1;
                Note("原生补帧未生效：" + detail);
                logger?.LogWarning("帧插值：原生 vf_rife 未生效（{Detail}），已摘除滤镜", detail);
                return FrameInterpolationMode.Off;
            }

            // 落到集显就换 0 号适配器重来一次（DirectML 的 device_id 是 IDXGI 顺序，0 号未必是独显）.
            if (gpuId != 0 && IsIntegratedGpu(receipt.Meta))
            {
                logger?.LogWarning(
                    "帧插值：原生 RIFE 选中了集显（{Gpu}），改用 0 号适配器重挂",
                    receipt.Meta.GetValueOrDefault("gpu-name"));

                var retryGeneration = Interlocked.Increment(ref _generation);
                var retryStatus = Path.Combine(ScriptDirectory, string.Create(
                    CultureInfo.InvariantCulture,
                    $"rife-status-{retryGeneration}.json"));
                var retryLua = BuildRifeScriptCore(factor, model, 0, preScaleHeight, retryGeneration, retryStatus, logger);
                var retryPath = Path.Combine(ScriptDirectory, string.Create(
                    CultureInfo.InvariantCulture,
                    $"bili-interp-{DateTime.UtcNow.Ticks}.lua"));
                await File.WriteAllTextAsync(retryPath, retryLua, Encoding.UTF8).ConfigureAwait(false);
                await client.LoadScriptAsync(retryPath).ConfigureAwait(false);

                var retryReceipt = await WaitForReceiptAsync(retryStatus, TimeSpan.FromSeconds(14), logger).ConfigureAwait(false);
                if (retryReceipt is { Ok: true })
                {
                    receipt = retryReceipt;
                    gpuId = 0;
                    LastGpuId = 0;
                }
                else
                {
                    // 重挂脚本会先 remove 再 add：失败后链上已经空了，不能继续拿旧回执报成功.
                    await ApplyAsyncCore(client, BuildOffScript(Interlocked.Increment(ref _generation)), logger).ConfigureAwait(false);
                    RuntimeState = "换独显重挂失败：" + (retryReceipt?.Reason ?? "无回执");
                    LastEngine = "原生 vf_rife（未生效）";
                    LastMode = FrameInterpolationMode.Off;
                    logger?.LogWarning("帧插值：换 0 号适配器后仍失败（{Reason}），已摘除滤镜", retryReceipt?.Reason);
                    return FrameInterpolationMode.Off;
                }
            }

            // first 快照是「刚挂上还没吃帧」的读数：再等几秒读 late 快照，拿真实吞吐与推理耗时.
            var late = await TryReadLateAsync(statusPath, TimeSpan.FromSeconds(4.5), logger).ConfigureAwait(false);
            if (late is { Ok: true })
            {
                receipt = late;
            }
            LastGpuLuid = receipt.Meta.GetValueOrDefault("gpu-luid") ?? string.Empty;
            LastGpuName = receipt.Meta.GetValueOrDefault("gpu-name") ?? string.Empty;
            LogAdapterConsistency(receipt, logger);
            RuntimeState = DescribeRuntimeState(receipt);
            LastEngine = "原生 vf_rife（ONNX/DirectML）";
            logger?.LogInformation(
                "帧插值：原生回执 ok 推理={Infer}ms 源={Src}fps 输出={Dst}fps 生成帧={Pairs} 丢帧={Drops} 硬件={Hwdec} vf={Vf}",
                receipt.Meta.GetValueOrDefault("last-infer-ms"),
                receipt.Meta.GetValueOrDefault("source-fps"),
                receipt.Meta.GetValueOrDefault("output-fps"),
                receipt.Meta.GetValueOrDefault("total-pairs"),
                receipt.Drops,
                receipt.Hwdec,
                string.Join(",", receipt.Vf));
        }

        Note($"应用 {mode} ×{LastMultiplier}");

        logger?.LogInformation(
            "帧插值：已应用 {Mode}（倍数 {Factor}，脚本 {File}，gen={Gen}）",
            mode,
            ToMultiplier(factor),
            Path.GetFileName(path),
            generation);
        return mode;
    }

    /// <summary>下发一段一次性 Lua（用于失败清理），不参与回执校验.</summary>
    private static async Task ApplyAsyncCore(MpvClient client, string lua, ILogger? logger)
    {
        try
        {
            var path = Path.Combine(ScriptDirectory, string.Create(
                CultureInfo.InvariantCulture,
                $"bili-cleanup-{DateTime.UtcNow.Ticks}.lua"));
            await File.WriteAllTextAsync(path, lua, Encoding.UTF8).ConfigureAwait(false);
            await client.LoadScriptAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "帧插值：清理脚本下发失败");
        }
    }

    private static bool IsIntegratedGpu(IReadOnlyDictionary<string, string> meta)
    {
        var name = meta.GetValueOrDefault("gpu-name") ?? string.Empty;
        var amd = name.Contains("Radeon", StringComparison.OrdinalIgnoreCase) && name.Contains("Graphics", StringComparison.OrdinalIgnoreCase);
        var intel = name.Contains("Intel", StringComparison.OrdinalIgnoreCase) && name.Contains("Graphics", StringComparison.OrdinalIgnoreCase);
        return amd || intel;
    }

    private static void LogAdapterConsistency(Receipt receipt, ILogger? logger)
    {
        var dmlLuid = receipt.Meta.GetValueOrDefault("gpu-luid") ?? string.Empty;
        var d3dLuid = receipt.Meta.GetValueOrDefault("d3d11-luid") ?? string.Empty;
        if (dmlLuid.Length > 0 && d3dLuid.Length > 0
            && !string.Equals(dmlLuid, d3dLuid, StringComparison.OrdinalIgnoreCase))
        {
            logger?.LogWarning(
                "帧插值：DirectML 适配器与解码/渲染不一致（dml={Dml} d3d11={D3d}）——零拷贝会退化，帧要走一次内存往返",
                dmlLuid,
                d3dLuid);
        }
        else if (dmlLuid.Length > 0)
        {
            logger?.LogInformation("帧插值：适配器一致（{Luid}），nv12-input={Nv12}", dmlLuid, receipt.Meta.GetValueOrDefault("nv12-input"));
        }
    }

    private static string DescribeRuntimeState(Receipt receipt)
    {
        var src = receipt.Meta.GetValueOrDefault("source-fps");
        var dst = receipt.Meta.GetValueOrDefault("output-fps");
        var infer = receipt.Meta.GetValueOrDefault("last-infer-ms");
        var gpu = receipt.Meta.GetValueOrDefault("gpu-name");
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(src) && src != "0.00")
        {
            parts.Add($"{src} → {dst} fps");
        }

        if (!string.IsNullOrEmpty(infer))
        {
            parts.Add($"推理 {infer} ms");
        }

        if (!string.IsNullOrEmpty(gpu))
        {
            parts.Add(gpu);
        }

        // 实时预算：×2 时每对源帧的可用时间是 1000/源帧率，不是 16.7ms.
        // 实测 1080p 原始分辨率约 66ms/对、540p 约 15ms/对，所以这里直接给出「够不够」.
        var hint = BuildBudgetHint(src, infer);
        if (hint is not null)
        {
            parts.Add(hint);
        }

        return parts.Count == 0 ? "RIFE 运行中（原生 DirectML）" : "RIFE 运行中：" + string.Join("，", parts);
    }

    /// <summary>按源帧率算每对预算，超了就说清楚差多少、建议哪个档位.</summary>
    private static string? BuildBudgetHint(string? processedPairs, string? inferMs)
    {
        // ⚠ 口径：receipt 里的 source-fps 是**每秒实际处理的源帧对数**，不是片源帧率.
        // 用它反推预算会得到「越慢预算越宽松」的荒谬结论，所以预算必须用探针读到的真实源帧率.
        if (!double.TryParse(processedPairs, NumberStyles.Float, CultureInfo.InvariantCulture, out var pairs) || pairs <= 0)
        {
            return null;
        }

        if (!double.TryParse(inferMs, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) || ms <= 0)
        {
            return null;
        }

        var sourceFps = VideoFrameRateProbe.ReadSourceFps();
        if (sourceFps < 1)
        {
            return $"处理 {pairs:F1} 对/秒，推理 {ms:F1} ms（源帧率未知，无法判断预算）";
        }

        var budget = 1000d / sourceFps;
        var headroom = pairs / sourceFps;
        if (headroom >= 0.95 && ms <= budget)
        {
            return $"处理 {pairs:F1}/{sourceFps:F1} 对每秒，推理 {ms:F1} ms（预算 {budget:F0} ms/对）够用";
        }

        var suggestion = ms > budget * 1.6 ? "540p" : "720p";
        return $"只处理 {pairs:F1}/{sourceFps:F1} 对每秒，推理 {ms:F1} ms 超预算 {budget:F0} ms，建议把补帧预处理调到 {suggestion}";
    }

    /// <summary>
    /// 在程序启动时就要做的事：把内置 VapourSynth 的路径写进进程环境变量.
    /// <para>
    /// 时机很关键——mpv 用 CRT 的 <c>getenv("VSSCRIPT_PATH")</c> 找 vsscript.dll，
    /// 而 CRT 的环境副本在启动时就固定了；等用户点「RIFE」时才设置，mpv 读不到，
    /// 表现是 <c>Failed to load VapourSynth VSScript library: 0x7e</c>（找不到模块），
    /// 哪怕同一个 dll 手动 LoadLibrary 是成功的.
    /// </para>
    /// </summary>
    public static void PrepareBundledRuntime()
    {
        if (BundledRuntimePath is { } bundled)
        {
            IsVapourSynthAvailableCore(bundled, out _);
        }
    }

    /// <summary>
    /// 本机是否具备跑 RIFE 的条件（VapourSynth 运行库 + Python + core.rife 插件）.
    /// </summary>
    /// <param name="reason">不可用的原因（可用时为空）.</param>
    /// <returns>是否可用.</returns>
    public static bool IsVapourSynthAvailable(out string reason)
    {
        var candidates = new List<string>();

        if (BundledRuntimePath is { } bundled)
        {
            candidates.Add(bundled);
        }

        var envPath = Environment.GetEnvironmentVariable("VAPOURSYNTH_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            candidates.Add(envPath);
        }

        candidates.Add(AppContext.BaseDirectory);

        foreach (var dir in candidates.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)))
        {
            if (IsVapourSynthAvailableCore(dir, out reason))
            {
                return true;
            }
        }

        reason = "找不到 VapourSynth（vsscript.dll / python3x.dll）；可跑 tools/fetch-vapoursynth.ps1 或设 VAPOURSYNTH_PATH";
        return false;
    }

    /// <summary>
    /// 在指定目录里检查一套 VapourSynth，并在命中时把它接进环境变量.
    /// </summary>
    /// <param name="dir">候选根目录.</param>
    /// <param name="reason">不可用原因.</param>
    /// <returns>是否可用.</returns>
    private static bool IsVapourSynthAvailableCore(string dir, out string reason)
    {
        // 实际布局（VapourSynth R82 便携包 + wheel 安装后）：
        //   <root>\python.exe, python3xx.dll
        //   <root>\Lib\site-packages\vapoursynth\{libvapoursynth.dll, vsscript.dll, plugins\}
        // mpv 的 vapoursynth 滤镜认的是 vsscript.dll，所以判定以它为准.
        var vsDir = Path.Combine(dir, "Lib", "site-packages", "vapoursynth");
        if (!File.Exists(Path.Combine(vsDir, "vsscript.dll")))
        {
            reason = "缺少 vsscript.dll";
            return false;
        }

        if (!Directory.EnumerateFiles(dir, "python3*.dll", SearchOption.TopDirectoryOnly).Any())
        {
            reason = "缺少 python3x.dll";
            return false;
        }

        WireEnvironment(dir, vsDir);

        var plugin = Path.Combine(vsDir, "plugins", "librife_windows_x86-64.dll");
        if (!File.Exists(plugin))
        {
            reason = "缺少 core.rife 插件（Lib\\site-packages\\vapoursynth\\plugins\\librife_windows_x86-64.dll）";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// 把运行库目录写进进程环境变量，供 libmpv 在同进程里查找.
    /// <para>
    /// mpv 的 vapoursynth 滤镜在 Windows 上按 <c>VSSCRIPT_PATH</c> 找入口 dll，
    /// 找不到就直接判定滤镜不可用（日志里是一句 "VapourSynth not found"）.
    /// 所以这里除了 PATH，还要显式给出 vsscript.dll 的完整路径.
    /// </para>
    /// </summary>
    /// <param name="root">运行库根目录.</param>
    /// <param name="vsDir">vapoursynth 包目录.</param>
    private static void WireEnvironment(string root, string vsDir)
    {
        if (_bundledWired)
        {
            return;
        }

        _bundledWired = true;

        Environment.SetEnvironmentVariable("VAPOURSYNTH_PATH", root);
        Environment.SetEnvironmentVariable("VSSCRIPT_PATH", Path.Combine(vsDir, "vsscript.dll"));
        Environment.SetEnvironmentVariable("PYTHONHOME", root);

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var p in new[] { vsDir, root })
        {
            if (!path.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                path = p + Path.PathSeparator + path;
            }
        }

        Environment.SetEnvironmentVariable("PATH", path);
    }

    private static int ToModelId(FrameInterpolationModel model)
        => RifeModelIds.TryGetValue(model, out var id) ? id : RifeModelLite;

    private static double ToMultiplier(FrameInterpolationFactor factor) => factor switch
    {
        FrameInterpolationFactor.X1_5 => 1.5,
        FrameInterpolationFactor.X3 => 3,
        FrameInterpolationFactor.X4 => 4,
        _ => 2,
    };

    private static (int Num, int Den) ToRatio(FrameInterpolationFactor factor) => factor switch
    {
        FrameInterpolationFactor.X1_5 => (3, 2),
        FrameInterpolationFactor.X3 => (3, 1),
        FrameInterpolationFactor.X4 => (4, 1),
        _ => (2, 1),
    };

    private static string EnsureRifeScript(FrameInterpolationFactor factor, FrameInterpolationModel model, int gpuId, int preScaleHeight, ILogger? logger)
    {
        // 每次挂载用独立的 vpy 文件名：多个播放窗口共用一个 bili-rife.vpy 时，
        // 后写的那个会把前一个窗口正在用的脚本改掉（VS 是启动时读一次，改到一半可能读到半截文件）。
        var name = string.Create(
            CultureInfo.InvariantCulture,
            $"bili-rife-{DateTime.UtcNow.Ticks}.vpy");
        var path = Path.Combine(ScriptDirectory, name);
        File.WriteAllText(path, BuildRifeVpy(factor, model, gpuId, preScaleHeight), Encoding.UTF8);
        CleanupOldScripts();
        logger?.LogInformation(
            "帧插值：RIFE 脚本已写入 {Path}（倍数 {Factor}，模型 {Model}/{Id}）",
            path,
            ToMultiplier(factor),
            model,
            ToModelId(model));
        return path.Replace("\\", "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// 清掉历史脚本：每切一次参数就留一个 lua + 一个 vpy，跑一天能攒出上百个文件。
    /// 只保留最近 <see cref="KeptScriptFiles"/> 个，正在使用的那个在被 mpv 读进内存后就不再需要了。
    /// </summary>
    private static void CleanupOldScripts()
    {
        try
        {
            var dir = new DirectoryInfo(ScriptDirectory);
            var files = dir.GetFiles("bili-*")
                .OrderByDescending(p => p.LastWriteTimeUtc)
                .Skip(KeptScriptFiles)
                .ToList();
            foreach (var file in files)
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                    // 正在被 mpv 读取的文件删不掉，留着下次再清.
                }
            }
        }
        catch
        {
            // 清理失败不影响播放.
        }
    }

    private static string BuildRifeScriptCore(
        FrameInterpolationFactor factor,
        FrameInterpolationModel model,
        int gpuId,
        int preScaleHeight,
        int generation,
        string statusPath,
        ILogger? logger)
    {
        LastUsedNative = false;
        var multiplier = ToMultiplier(factor);

        // 原生优先：libmpv 里带 vf_rife（Richasy fork）且配好 .onnx 模型时，不再起 VapourSynth/Python ——
        // 解码帧直接留在 D3D11 里，省掉 hwdownload → RGBS → Vulkan → hwupload 这一整圈.
        // 注意：随包 libmpv 未编入 VapourSynth；当选择 1.5× 时，原生 vf_rife 以 multiplier=3 配合
        // lavfi=[framestep=2] 抽掉一半中间帧实现真实 1.5×。
        var onnx = ResolveModelPath(model, preScaleHeight);
        if (NativeRifeSupport.IsAvailable)
        {
            if (!string.IsNullOrWhiteSpace(onnx) && File.Exists(onnx))
            {
                LastUsedNative = true;
                var isOnePointFive = factor == FrameInterpolationFactor.X1_5;
                var nativeMult = isOnePointFive ? 3 : (int)multiplier;
                LastEngine = isOnePointFive
                    ? "原生 vf_rife（ONNX/DirectML + 1.5× 抽帧）"
                    : "原生 vf_rife（ONNX/DirectML）";
                logger?.LogInformation("帧插值：走原生 vf_rife 路径（{Mode}，D3D11 帧直通）", isOnePointFive ? "×3+framestep=2=×1.5" : $"×{nativeMult}");
                Note($"原生补帧：{Path.GetFileName(onnx)} ×{multiplier:0.##}");
                return BuildNativeRifeScript(onnx, nativeMult, isOnePointFive, gpuId, preScaleHeight, generation, statusPath, logger);
            }

            LastEngine = "原生可用但缺模型（回退 VapourSynth）";
            Note("libmpv 带 vf_rife，但没配 .onnx 模型，本次仍走 VapourSynth");
            logger?.LogWarning("帧插值：检测到原生 rife 滤镜，但没找到 .onnx 模型（设置里没指、随包 models/rife.onnx 也没有），本次没有补帧");
        }
        else
        {
            LastEngine = "VapourSynth + vs-rife";
        }

        return BuildRifeScript(EnsureRifeScript(factor, model, gpuId, preScaleHeight, logger), multiplier);
    }

    /// <summary>
    /// 原生 vf_rife 的挂载脚本.
    /// <para>
    /// 选项名以 Richasy/mpv 的 <c>video/filter/vf_rife.c</c> 为准（<c>model-path</c> / <c>model-padding</c> /
    /// <c>multiplier</c> / <c>gpu-luid</c> / <c>scale</c> / <c>scene-threshold</c> / <c>static-threshold</c>），
    /// 不是 <c>model=</c> 那种猜测名。vf 参数里冒号和反斜杠都要转义，路径是绝对路径。
    /// </para>
    /// </summary>


    private static async Task<Receipt?> WaitForReceiptAsync(string statusPath, TimeSpan timeout, ILogger? logger)
    {
        var deadline = DateTime.UtcNow + timeout;
        try
        {
            if (File.Exists(statusPath))
            {
                File.Delete(statusPath);
            }
        }
        catch
        {
            // 删不掉就按内容里的 gen 校验，不影响判断.
        }

        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(200).ConfigureAwait(false);
            try
            {
                if (!File.Exists(statusPath))
                {
                    continue;
                }

                var text = await File.ReadAllTextAsync(statusPath).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (Receipt.TryParse(text, out var receipt) && receipt is not null)
                {
                    return receipt;
                }
            }
            catch (IOException)
            {
                // Lua 正在写，下一轮再读.
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "帧插值：读取回执失败");
                return null;
            }
        }

        logger?.LogWarning("帧插值：等待回执超时（{Path}，{Timeout}s）", statusPath, timeout.TotalSeconds);
        return null;
    }

    /// <summary>等 Lua 的 late 快照（+3 秒那份），拿真实 fps/推理耗时.</summary>
    private static async Task<Receipt?> TryReadLateAsync(string statusPath, TimeSpan timeout, ILogger? logger)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(250).ConfigureAwait(false);
            try
            {
                if (!File.Exists(statusPath))
                {
                    continue;
                }

                var text = await File.ReadAllTextAsync(statusPath).ConfigureAwait(false);
                if (text.Contains("\"late\"", StringComparison.Ordinal)
                    && Receipt.TryParse(text, out var late) && late is { Ok: true })
                {
                    logger?.LogInformation("帧插值：读到 late 快照（{Infer}ms / {Out}fps）", late.Meta.GetValueOrDefault("last-infer-ms"), late.Meta.GetValueOrDefault("output-fps"));
                    return late;
                }
            }
            catch (IOException)
            {
            }
        }

        return null;
    }
    /// <summary>把预处理高度换算成推理缩放比例（之前 720/540 都写死成 0.5）.</summary>

    private static string MapPreScale(int preScaleHeight)
    {
        var scale = preScaleHeight switch
        {
            720 => 0.67,
            540 => 0.50,
            _ => 1.0,
        };
        return scale.ToString("F2", CultureInfo.InvariantCulture);
    }

    /// <summary>按档位与缩放策略选模型文件：预处理缩放（如 720p）时优先走 5 通道 Flow+Mask 混合管线模型（由原生着色器在源分辨率帧上扭曲混合）.</summary>
    private static string ResolveModelPath(FrameInterpolationModel model, int preScaleHeight = 0)
    {
        var configured = BiliCopilot.UI.Toolkits.SettingsToolkit.ReadLocalSetting(
            Models.Constants.SettingNames.FrameInterpolationOnnxModel,
            string.Empty);
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
        {
            return configured;
        }

        var dir = Path.Combine(AppContext.BaseDirectory, "Assets", "libmpv", "x64", "models");
        return ResolveModelPathFromDirectory(model, dir, preferHybridFlow: preScaleHeight > 0);
    }

    internal static string ResolveModelPathFromDirectory(FrameInterpolationModel model, string dir, bool preferHybridFlow = false)
    {
        var liteFlow = Path.Combine(dir, "rife_lite_fp16_flow.onnx");
        var liteFp16 = Path.Combine(dir, "rife_lite_fp16.onnx");
        var lite = Path.Combine(dir, "rife_lite.onnx");
        var qualityFp16 = Path.Combine(dir, "rife_fp16.onnx");
        var quality = Path.Combine(dir, "rife.onnx");
        var preferLite = model is FrameInterpolationModel.Lite or FrameInterpolationModel.Fast;
        string[] candidates = preferLite
            ? (preferHybridFlow ? [liteFlow, liteFp16, lite, qualityFp16, quality] : [liteFp16, lite, qualityFp16, quality])
            : [qualityFp16, quality, liteFp16, lite];
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return preferLite ? lite : quality;
    }

    /// <summary>
    /// 原生滤镜的回执. 用 JSON 解析而不是按空格切字符串 ——
    /// "gpu-name=AMD Radeon(TM) Graphics" 这种带空格的值会被切成三段.
    /// </summary>
    private sealed record Receipt(
        bool Ok,
        string Reason,
        IReadOnlyDictionary<string, string> Meta,
        IReadOnlyList<string> Vf,
        string Hwdec,
        int Drops)
    {
        public static bool TryParse(string json, out Receipt? receipt)
        {
            receipt = null;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
                var reason = root.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String
                    ? rEl.GetString() ?? string.Empty
                    : string.Empty;

                var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (root.TryGetProperty("meta", out var metaEl) && metaEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in metaEl.EnumerateObject())
                    {
                        meta[p.Name] = p.Value.ValueKind switch
                        {
                            JsonValueKind.String => p.Value.GetString() ?? string.Empty,
                            JsonValueKind.Number => p.Value.GetRawText(),
                            JsonValueKind.True => "yes",
                            JsonValueKind.False => "no",
                            _ => p.Value.GetRawText(),
                        };
                    }
                }

                var vf = new List<string>();
                if (root.TryGetProperty("vf", out var vfEl) && vfEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in vfEl.EnumerateArray())
                    {
                        vf.Add(item.GetString() ?? string.Empty);
                    }
                }

                var hwdec = root.TryGetProperty("hwdec", out var hEl) && hEl.ValueKind == JsonValueKind.String
                    ? hEl.GetString() ?? string.Empty
                    : string.Empty;
                var drops = root.TryGetProperty("drops", out var dEl) && dEl.TryGetInt32(out var dv) ? dv : -1;

                receipt = new Receipt(ok, reason, meta, vf, hwdec, drops);
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// 把模型放到 mpv 的 ~~home 目录下（%APPDATA%\mpv\models\rife.onnx），返回可直接写进
    /// vf 规格的路径. 这样路径里没有盘符冒号，不需要任何转义 —— 实测带 "E\:" 的规格会被
    /// mpv 静默丢弃，滤镜根本不进链.
    /// </summary>
    private static string StageModelForMpv(string sourcePath)
    {
        // 关键约束（headless 实测）：model-path 里只要出现盘符冒号，整条 vf 规格就被 mpv 丢弃，
        // 滤镜根本不进链；"E\:"、"E\\:"、"file:///E:/..." 全部无效。ORT 也不认 ~~home/ 展开。
        // 唯一可行的是**相对路径**（相对于进程工作目录），里面既没有冒号也没有反斜杠。
        try
        {
            var rel = Path.GetRelativePath(Environment.CurrentDirectory, sourcePath)
                .Replace('\\', '/');
            if (!rel.Contains(':'))
            {
                return rel;
            }
        }
        catch
        {
            // 跨盘等情况下退到拷贝.
        }

        var fileName = Path.GetFileName(sourcePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "rife.onnx";
        }

        var fallback = Path.Combine(Environment.CurrentDirectory, fileName);
        try
        {
            if (!File.Exists(fallback) || new FileInfo(fallback).Length != new FileInfo(sourcePath).Length)
            {
                File.Copy(sourcePath, fallback, overwrite: true);
            }

            return fileName;
        }
        catch
        {
            return sourcePath.Replace("\\", "/");
        }
    }
    private static string BuildNativeRifeScript(
        string onnxPath,
        int multiplier,
        bool isOnePointFive,
        int gpuId,
        int preScaleHeight,
        int generation,
        string statusPath,
        ILogger? logger)
    {
        // 路径不能带盘符冒号：mpv 的滤镜参数用 ':' 分隔，绝对路径里的 "E:" 会让整条 vf 规格失效.
        var staged = StageModelForMpv(onnxPath);
        var displayMult = isOnePointFive ? "1.5" : multiplier.ToString(CultureInfo.InvariantCulture);
        logger?.LogInformation(
            "帧插值：原生 cwd={Cwd} 源模型={Source} model-path={Staged} gen={Gen} gpu={Gpu} pre={Pre} mult={Mult}",
            Environment.CurrentDirectory,
            onnxPath,
            staged,
            generation,
            gpuId,
            preScaleHeight,
            displayMult);
        var escapedStatus = statusPath.Replace("\\", "\\\\");
        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            -- Bili.Copilot 帧插值：原生 vf_rife（ONNX Runtime + DirectML）
            local mp = require 'mp'
            local utils = require 'mp.utils'
            local GEN = {{generation}}
            local STATUS = '{{escapedStatus}}'
            local TARGET_H = {{preScaleHeight}}
            local GPU_ID = {{gpuId}}
            local MULT = {{multiplier}}
            local IS_1_5 = {{(isOnePointFive ? "true" : "false")}}
            local DISPLAY_MULT = '{{displayMult}}'
            local MODEL = '{{staged}}'

            -- 世代令牌：切模式/切 GPU/切模型/关播放器后，旧脚本的定时器靠它认出自己过期.
            mp.set_property('user-data/bili-rife-gen', tostring(GEN))
            -- 写不进去（老构建可能不支持 user-data）时不能把自己锁死：退化成「不做世代校验」.
            local GUARD = tostring(mp.get_property('user-data/bili-rife-gen')) == tostring(GEN)
            if not GUARD then
                mp.log('warn', 'bili-rife: user-data 不可用，世代校验关闭')
            end
            local function alive()
                if not GUARD then return true end
                return tostring(mp.get_property('user-data/bili-rife-gen')) == tostring(GEN)
            end

            local function vfList()
                local t = {}
                local vfs = mp.get_property_native('vf')
                if vfs then
                    for _, v in ipairs(vfs) do
                        t[#t + 1] = (v.label or '') .. '/' .. (v.name or '')
                    end
                end
                return t
            end

            local function snapshot(kind)
                return {
                    gen = GEN,
                    ok = true,
                    kind = kind,
                    meta = mp.get_property_native('vf-metadata/bili-rife') or {},
                    vf = vfList(),
                    hwdec = mp.get_property('hwdec-current'),
                    vo = mp.get_property('current-vo'),
                    drops = tonumber(mp.get_property('frame-drop-count') or '-1'),
                    display_fps = tonumber(mp.get_property('display-fps') or '0'),
                }
            end

            local function write(obj)
                obj.gen = GEN
                local json = utils.format_json(obj)
                local f = io.open(STATUS, 'w')
                if f then f:write(json or '{}'); f:close() end
            end

            -- 失败时真的把滤镜摘掉、把帧同步恢复，而不是只改 UI 状态.
            local function cleanup()
                pcall(function() mp.commandv('vf', 'remove', '@bili-rife-step') end)
                pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
                pcall(function() mp.set_property('interpolation', 'no') end)
                pcall(function() mp.set_property('video-sync', 'audio') end)
            end

            -- 推理缩放按「目标高度 / 源高度」算，4K 源和 720p 源都能得到正确比例.
            -- zerocopy 三件套必须一起开：nv12-input 的前提是 use_zc + use_pack_shader，
            -- 少了它们滤镜只会静默退回 GPU→CPU→GPU 的拷贝路径（实测 58ms/对 vs 41ms）.
            -- 1.5× 时后面要接 lavfi=[framestep=2]，因此输出关闭 zerocopy-output 以便与 CPU 滤镜衔接.
            local function buildSpec(zc)
                local h = mp.get_property_number('video-params/h') or 0
                local scale = 1.0
                if TARGET_H > 0 and h > TARGET_H then
                    scale = TARGET_H / h
                end
                local spec = '@bili-rife:rife=enabled=yes'
                    .. ':model-path=' .. MODEL
                    .. ':multiplier=' .. MULT
                    .. ':gpu=' .. GPU_ID
                    .. ':scale=' .. string.format('%.3f', scale)
                    .. ':scene-threshold=0.35'
                    .. ':static-threshold=0.01'
                    .. ':hdr-passthrough=yes'
                    .. ':nv12-input=' .. (zc and 'yes' or 'no')
                if zc then
                    spec = spec
                        .. ':zerocopy=yes'
                        .. ':zerocopy-output=' .. (IS_1_5 and 'no' or 'yes')
                        .. ':pack-shader=yes'
                        .. ':unpack-shader=' .. (IS_1_5 and 'no' or 'yes')
                end
                return spec
            end

            pcall(function() mp.commandv('vf', 'remove', '@bili-rife-step') end)
            pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
            pcall(function() mp.set_property('video-sync', 'display-resample') end)
            pcall(function() mp.set_property('interpolation', 'no') end)

            local attempts, maxAttempts = 0, 5
            local function attempt()
                if not alive() then return end
                attempts = attempts + 1
                -- 重试前先摘掉同名滤镜，避免 label 叠加导致一帧被补多次.
                pcall(function() mp.commandv('vf', 'remove', '@bili-rife-step') end)
                pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
                -- 前两次试零拷贝，挂不上就退回保守规格，避免整条链路起不来.
                pcall(function() mp.commandv('vf', 'add', buildSpec(attempts <= 2)) end)
                if IS_1_5 then
                    pcall(function() mp.commandv('vf', 'add', '@bili-rife-step:lavfi=[framestep=2]') end)
                end
                mp.add_timeout(2.0, function()
                    if not alive() then return end
                    local md = mp.get_property_native('vf-metadata/bili-rife')
                    if md then
                        write(snapshot('first'))
                        -- 刚挂上还没吃到帧时 source/output-fps 是 0，3 秒后再补一份真实吞吐.
                        mp.add_timeout(3.0, function()
                            if not alive() then return end
                            if mp.get_property_native('vf-metadata/bili-rife') then
                                write(snapshot('late'))
                            end
                        end)
                        mp.osd_message('帧插值：原生 RIFE ×' .. DISPLAY_MULT, 2)
                        return
                    end
                    if attempts < maxAttempts then
                        attempt()
                        return
                    end
                    cleanup()
                    write({ ok = false, gen = GEN, reason = 'no-metadata', attempts = attempts, vf = vfList() })
                    mp.osd_message('帧插值：原生 RIFE 未生效', 3)
                end)
            end
            attempt()
            """);
    }
    private static string BuildOffScript(int generation) => $$"""
        -- Bili.Copilot 帧插值：关闭
        local mp = require 'mp'
        -- 推进世代：让上一条 RIFE 脚本里还没跑完的重试定时器失效，否则它会把滤镜又挂回来.
        mp.set_property('user-data/bili-rife-gen', tostring({{generation}}))
        pcall(function() mp.set_property('interpolation', 'no') end)
        pcall(function() mp.set_property('video-sync', 'audio') end)
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife-step') end)
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        mp.osd_message('帧插值：关闭', 2)

        """;

    private static string BuildMpvInterpolationScript(int generation) => $$"""
        -- Bili.Copilot 帧插值：mpv 内置补帧
        -- display-resample 让视频按显示刷新率重采样，interpolation=yes 打开时间轴插值，
        -- tscale 决定中间帧怎么算（oversample 最锐、mitchell 最柔）.
        -- 这一档没有「倍数」概念：输出帧率由显示器刷新率决定.
        local mp = require 'mp'
        mp.set_property('user-data/bili-rife-gen', tostring({{generation}}))
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife-step') end)
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        pcall(function() mp.set_property('video-sync', 'display-resample') end)
        pcall(function() mp.set_property('interpolation', 'yes') end)
        pcall(function() mp.set_property('tscale', 'oversample') end)
        pcall(function() mp.set_property('video-sync-max-video-change', '5') end)
        pcall(function() mp.set_property('video-sync-max-audio-change', '0.125') end)
        mp.osd_message('帧插值：mpv 内置补帧', 2)

        """;

    private static string BuildRifeScript(string vpyPath, double multiplier) => string.Create(
        CultureInfo.InvariantCulture,
        $$"""
        -- Bili.Copilot 帧插值：RIFE（VapourSynth / core.rife）
        -- vs-rife 会在 GPU 上推理中间帧；这里用 vf 标签 @bili-rife，方便关闭时精确摘掉.
        local mp = require 'mp'
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        pcall(function() mp.set_property('video-sync', 'display-resample') end)
        -- RIFE 已经负责造中间帧，mpv 自己再来一次插值等于重复劳动：
        -- 两套插值同时开着时 GPU 会先被 mpv 的 tscale 吃掉一截，然后 RIFE 追不上 → 掉帧。
        -- HyperMPV 的 [vsync_auto] profile 也是这个思路（fps > 32 就关掉 mpv 插值）.
        pcall(function() mp.set_property('interpolation', 'no') end)
        local ok, err = pcall(function()
            mp.commandv('vf', 'add', '@bili-rife:vapoursynth=file={{vpyPath}}')
        end)
        if ok then
            mp.osd_message('帧插值：RIFE ×{{multiplier:0.##}}', 2)
        else
            mp.osd_message('帧插值：RIFE 挂载失败，已回退内置补帧', 3)
            pcall(function() mp.set_property('interpolation', 'yes') end)
            pcall(function() mp.set_property('tscale', 'oversample') end)
            mp.log('error', tostring(err))
        end

        """);

    /// <summary>
    /// RIFE 的 VapourSynth 脚本：按用户选的倍数插帧.
    /// </summary>
    private static string BuildRifeVpy(FrameInterpolationFactor factor, FrameInterpolationModel model, int gpuId, int preScaleHeight) => string.Create(
        CultureInfo.InvariantCulture,
        $$"""
        # Bili.Copilot RIFE 补帧脚本（VapourSynth + vs-rife-ncnn-vulkan）
        # 依赖：VapourSynth R55+、core.rife（styler00dollar/VapourSynth-RIFE-ncnn-Vulkan）及其模型目录
        import vapoursynth as vs

        core = vs.core

        clip = video_in

        # mpv 喂进来的 video_in 没有帧率（VapourSynth 滤镜是流式源），
        # 直接给 RIFE 传 fps_num/fps_den 会报
        #   RIFE: clip does not have a valid frame rate and hence fps_num and fps_den cannot be used
        # 所以先用 mpv 提供的 container_fps 打上帧率（社区脚本一律这么写），拿不到再按 29.97 兜底.
        fps = container_fps if container_fps and container_fps > 0.1 else 30000.0 / 1001.0
        num = int(fps * 1e8)
        den = int(1e8)
        clip = core.std.AssumeFPS(clip, fpsnum=num, fpsden=den)

        # 倍数在界面上选：1.5× (3/2)、2×、3×.
        factor_num, factor_den = {{ToRatio(factor).Num}}, {{ToRatio(factor).Den}}

        # 预处理高度：RIFE 的成本按像素数走 —— 1080p 降到 720p 只剩约 45% 的工作量
        # （HyperMPV 里这个开关叫 H_Pre，卡了就往下调）。0 表示保持原始分辨率.
        orig_w, orig_h = clip.width, clip.height
        pre = {{preScaleHeight}}
        if pre > 0 and clip.height > pre:
            # 只降「推理分辨率」，不降输出：补完再缩回原始尺寸，画质不偷偷变差.
            new_w = int(clip.width * pre / clip.height / 2) * 2
            clip = core.resize.Bicubic(clip, width=new_w, height=pre)

        # RIFE 只吃「32 位浮点 RGB」：直接喂 YUV 会报
        #   vapoursynth.Error: RIFE: only constant RGB format 32 bit float input supported
        # 所以先转到 RGBS，补完再转回源格式.
        #
        # 矩阵不要写死 709：HDR 是 BT.2020（_Matrix=9），SD 常见 BT.601（5/6），
        # 硬按 709 转过去再转回来，颜色会偏（尤其是 HDR 转 RGB 那一步会把 BT.2020 当 709）.
        # mpv 会把源色彩信息作为帧属性传给 VapourSynth，这里读第一帧的 _Matrix 再映射成 VS 的矩阵名.
        src_format = clip.format.id
        matrix = '709'
        try:
            _m = int(clip.get_frame(0).props.get('_Matrix', 1))
            matrix = {1: '709', 5: '470bg', 6: '170m', 9: '2020ncl', 10: '2020cl'}.get(_m, '709')
        except Exception:
            pass
        clip = core.resize.Bicubic(clip, format=vs.RGBS, matrix_in_s=matrix)

        # model={{ToModelId(model)}}：19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble；
        # 换模型走「右键 → 帧插值 → 补帧模型」，不用改这里.
        clip = core.rife.RIFE(
            clip,
            model={{ToModelId(model)}},
            fps_num=num * factor_num,
            fps_den=den * factor_den,
            sc=True,
            gpu_id={{gpuId}},
            gpu_thread=2)

        clip = core.resize.Bicubic(clip, format=src_format, matrix_s=matrix)
        # 推理时缩过就先转回源格式，再缩回原始尺寸（画质归位，补帧只省算力不改分辨率）.
        if pre > 0 and (orig_w != clip.width or orig_h != clip.height):
            clip = core.resize.Bicubic(clip, width=orig_w, height=orig_h, matrix_s=matrix)
        clip.set_output()

        """);
    // ----- 性能采样：属性面板每秒读一次回执，攒出 P50/P95/P99 -----
    private static readonly Queue<double> InferSamples = new();
    private static readonly Lock SampleGate = new();

    /// <summary>记录一次真实推理耗时（毫秒），只保留最近 120 个样本.</summary>
    internal static void RecordInferenceSample(double inferMs)
    {
        if (inferMs <= 0 || double.IsNaN(inferMs) || double.IsInfinity(inferMs))
        {
            return;
        }

        lock (SampleGate)
        {
            InferSamples.Enqueue(inferMs);
            while (InferSamples.Count > 120)
            {
                InferSamples.Dequeue();
            }
        }
    }

    /// <summary>取分位数；样本不足时返回 null.</summary>
    internal static (double P50, double P95, double P99, int Count)? GetInferencePercentiles()
    {
        double[] data;
        lock (SampleGate)
        {
            if (InferSamples.Count < 5)
            {
                return null;
            }

            data = InferSamples.ToArray();
        }

        Array.Sort(data);
        static double At(double[] arr, double q)
        {
            var idx = (int)Math.Round((arr.Length - 1) * q, MidpointRounding.AwayFromZero);
            return arr[Math.Clamp(idx, 0, arr.Length - 1)];
        }

        return (At(data, 0.50), At(data, 0.95), At(data, 0.99), data.Length);
    }

    /// <summary>换片/关闭时清空采样，避免跨媒体世代混统计.</summary>
    internal static void ResetInferenceSamples()
    {
        lock (SampleGate)
        {
            InferSamples.Clear();
        }
    }

    /// <summary>从当前世代回执里取一次推理耗时喂给采样器；没有回执就跳过.</summary>
    internal static void PumpInferenceSample()
    {
        var path = CurrentStatusPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(path);
            if (Receipt.TryParse(json, out var receipt) && receipt is { Ok: true }
                && double.TryParse(receipt.Meta.GetValueOrDefault("last-infer-ms"), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms))
            {
                RecordInferenceSample(ms);
            }
        }
        catch (IOException)
        {
        }
    }
}
