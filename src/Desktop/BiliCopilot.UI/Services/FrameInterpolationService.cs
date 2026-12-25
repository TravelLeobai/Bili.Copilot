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
/// <item><see cref="FrameInterpolationMode.Rife"/>：原生 <c>vf_rife</c>（ONNX / DirectML + 混合原生着色器）推理补帧.</item>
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
    /// 脚本目录里保留的 lua 文件上限，超出的按修改时间从旧到新删.
    /// </summary>
    private const int KeptScriptFiles = 12;

    /// <summary>
    /// RIFE 模型档位编号（70 = Lite、19 = Fast、68 = Quality），用于日志与属性面板显示.
    /// </summary>
    private const int RifeModelLite = 70;

    private static readonly FrozenDictionary<FrameInterpolationModel, int> RifeModelIds = new Dictionary<FrameInterpolationModel, int>
    {
        [FrameInterpolationModel.LiteFp16] = 70,
        [FrameInterpolationModel.LiteFp16Flow] = 70,
        [FrameInterpolationModel.LiteFp32] = 70,
        [FrameInterpolationModel.QualityFp16] = 68,
        [FrameInterpolationModel.QualityFp32] = 68,
        [FrameInterpolationModel.Lite] = 70,
        [FrameInterpolationModel.Fast] = 19,
        [FrameInterpolationModel.Quality] = 68,
    }.ToFrozenDictionary();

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
    /// 最近一次补帧实际走的引擎（原生 vf_rife / mpv 内置），给「属性」面板显示.
    /// </summary>
    public static string LastEngine { get; private set; } = "未启用";

    /// <summary>
    /// 最近一次补帧选择的推理后端（DirectML / TensorRT-RTX）与回退说明.
    /// </summary>
    public static string LastBackend { get; private set; } = "DirectML";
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

        if (message.Contains("input size changed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("ring size mismatch", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "输入分辨率变化，正在按新尺寸重挂 RIFE…";
            return;
        }

        if (message.Contains("Disabling filter bili-rife", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "滤镜被判死（已从链上摘除，画面回落到原帧率）";
            Note("mpv 禁用了 bili-rife 滤镜");
            return;
        }

        if (message.Contains("Creating filter 'rife' failed", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "原生 vf_rife 滤镜创建失败";
            Note("原生 vf_rife 滤镜创建失败");
            return;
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
    /// 只摘掉 RIFE 滤镜（作废旧世代），不改 video-sync / interpolation.
    /// <para>
    /// 用于「复用 mpv 重载媒体前」的清理：此时不能走 ApplyAsync(Off)，因为 Off 还会把
    /// video-sync 从 display-resample 切回 audio，播放中触发输出链重建，和 vf_rife 的
    /// D3D11/D3D12 共享纹理一起非常容易撞 DXGI_ERROR_DEVICE_RESET.
    /// </para>
    /// </summary>
    public static async Task DetachAsync(MpvClient client, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        var generation = Interlocked.Increment(ref _generation);
        var lua = $$"""
            -- Bili.Copilot 帧插值：只摘滤镜，供重载媒体前清理
            local mp = require 'mp'
            mp.set_property('user-data/bili-rife-gen', tostring({{generation}}))
            pcall(function() mp.commandv('vf', 'remove', '@bili-rife-step') end)
            pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
            """;
        var path = Path.Combine(ScriptDirectory, string.Create(
            CultureInfo.InvariantCulture,
            $"bili-detach-{DateTime.UtcNow.Ticks}.lua"));
        await File.WriteAllTextAsync(path, lua, Encoding.UTF8).ConfigureAwait(false);
        await client.LoadScriptAsync(path).ConfigureAwait(false);
        logger?.LogInformation("帧插值：已摘除 RIFE 滤镜（保留 video-sync，gen={Gen}）", generation);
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

        if (mode == FrameInterpolationMode.Rife)
        {
            if (!NativeRifeSupport.IsAvailable)
            {
                logger?.LogWarning("帧插值：当前 libmpv 未包含原生 vf_rife，本次改用 mpv 内置补帧");
                Note("原生 vf_rife 不可用，已降级内置补帧");
                mode = FrameInterpolationMode.Mpv;
            }
            else
            {
                var onnx = ResolveModelPath(model, preScaleHeight);
                if (string.IsNullOrWhiteSpace(onnx) || !File.Exists(onnx))
                {
                    logger?.LogWarning("帧插值：未找到 .onnx 模型，本次改用 mpv 内置补帧");
                    Note("缺少 .onnx 模型，已降级内置补帧");
                    mode = FrameInterpolationMode.Mpv;
                }
            }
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
            var receipt = await WaitForReceiptAsync(statusPath, TimeSpan.FromSeconds(14), generation, logger).ConfigureAwait(false);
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

                var retryReceipt = await WaitForReceiptAsync(retryStatus, TimeSpan.FromSeconds(14), retryGeneration, logger).ConfigureAwait(false);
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

    private static int ToModelId(FrameInterpolationModel model)
        => RifeModelIds.TryGetValue(model, out var id) ? id : RifeModelLite;

    private static double ToMultiplier(FrameInterpolationFactor factor) => factor switch
    {
        FrameInterpolationFactor.X3 => 3,
        FrameInterpolationFactor.X4 => 4,
        _ => 2,
    };

    /// <summary>
    /// 清掉历史脚本：每切一次参数就留一个 lua，跑一天能攒出上百个文件。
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

        // 原生路径：libmpv 内置 vf_rife（ONNX/DirectML + 混合原生着色器）。
        // 1.5× 不再走 multiplier=3 + framestep=2：vf_rife 的 ×3 要为每对源帧跑两次推理，
        // 再把一半结果丢掉，成本比 ×2 还高，跟不上源帧率时会大面积丢帧/乱闪。
        // 现在按 ×2 只跑一次推理，再用 lavfi fps=<源帧率×1.5> 重采样到 1.5×（丢/补帧），
        // 既保住 1.5× 的平均帧率，又把推理量压到 ×2 的水平。
        var requestedBackend = BiliCopilot.UI.Toolkits.SettingsToolkit.ReadLocalSetting(
            SettingNames.FrameInterpolationBackend,
            FrameInterpolationBackend.DirectMl);
        if (requestedBackend == FrameInterpolationBackend.TensorRtRtx)
        {
            LastBackend = "TensorRT-RTX（已请求，当前 libmpv 仅含 DirectML，已回退 DirectML）";
            logger?.LogWarning("帧插值：用户选择了 TensorRT-RTX（实验），但当前随包 libmpv vf_rife 仅编入 DirectML EP，已回退 DirectML");
            Note("TensorRT-RTX 尚无原生 vf_rife 后端，已回退 DirectML");
        }
        else
        {
            LastBackend = "DirectML";
        }

        var onnx = ResolveModelPath(model, preScaleHeight);
        if (NativeRifeSupport.IsAvailable && !string.IsNullOrWhiteSpace(onnx) && File.Exists(onnx))
        {
            LastUsedNative = true;
            var nativeMult = (int)multiplier;
            LastEngine = "原生 vf_rife（ONNX/DirectML）";
            logger?.LogInformation("帧插值：走原生 vf_rife 路径（{Mode}，后端={Backend}，D3D11 帧直通）", $"×{nativeMult}", LastBackend);
            Note($"原生补帧：{Path.GetFileName(onnx)} ×{multiplier:0.##}");
            return BuildNativeRifeScript(onnx, nativeMult, false, gpuId, preScaleHeight, generation, statusPath, logger);
        }

        LastEngine = "mpv 内置补帧（RIFE 不可用）";
        Note("原生 vf_rife 或 .onnx 模型不可用，已回退 mpv 内置补帧");
        logger?.LogWarning("帧插值：原生 vf_rife 或 .onnx 模型不可用，回退 mpv 内置补帧");
        return BuildMpvInterpolationScript(generation);
    }

    /// <summary>
    /// 原生 vf_rife 的挂载脚本.
    /// <para>
    /// 选项名以 Richasy/mpv 的 <c>video/filter/vf_rife.c</c> 为准（<c>model-path</c> / <c>model-padding</c> /
    /// <c>multiplier</c> / <c>gpu-luid</c> / <c>scale</c> / <c>scene-threshold</c> / <c>static-threshold</c>），
    /// 不是 <c>model=</c> 那种猜测名。vf 参数里冒号和反斜杠都要转义，路径是绝对路径。
    /// </para>
    /// </summary>


    private static async Task<Receipt?> WaitForReceiptAsync(string statusPath, TimeSpan timeout, int generation, ILogger? logger)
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

            // 期间有更新的 ApplyAsync（例如重载媒体先摘滤镜）进来：本次回执已经作废，别等满 14 秒.
            if (Volatile.Read(ref _generation) != generation)
            {
                return null;
            }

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

    /// <summary>
    /// 按档位选模型文件.
    /// <para>
    /// 2026-12-25 实测（1920x1080 源、scale=0.667、RIFE ×2）：5 通道 Flow+Mask 混合模型
    /// 只能跑到 ~12.8 对/秒（等效 ~78ms/对），而标准 FP16 轻量模型 ~31.6 对/秒（22.7ms/对），
    /// 差 2.5 倍；所以预处理缩放时不再自动优先 Flow 模型，只有用户显式配置
    /// <see cref="Models.Constants.SettingNames.FrameInterpolationOnnxModel"/> 时才用它.
    /// </para>
    /// </summary>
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
        _ = preScaleHeight;
        return ResolveModelPathFromDirectory(model, dir, preferHybridFlow: false);
    }

    internal static string ResolveModelPathFromDirectory(FrameInterpolationModel model, string dir, bool preferHybridFlow = false)
    {
        var liteFlow = Path.Combine(dir, "rife_lite_fp16_flow.onnx");
        var liteFp16 = Path.Combine(dir, "rife_lite_fp16.onnx");
        var lite = Path.Combine(dir, "rife_lite.onnx");
        var qualityFp16 = Path.Combine(dir, "rife_fp16.onnx");
        var quality = Path.Combine(dir, "rife.onnx");
        // 每个可选档位都对应具体文件；文件缺失时按「同档其他精度 → 轻量 FP16 → 其他」回退，
        // 但默认永远先走 LiteFp16（rife_lite_fp16.onnx）. preferHybridFlow 仅为旧调用保留.
        string[] candidates = model switch
        {
            FrameInterpolationModel.LiteFp16Flow => [liteFlow, liteFp16, lite, qualityFp16, quality],
            FrameInterpolationModel.LiteFp32 => [lite, liteFp16, liteFlow, qualityFp16, quality],
            FrameInterpolationModel.QualityFp16 => [qualityFp16, quality, liteFp16, lite],
            FrameInterpolationModel.QualityFp32 => [quality, qualityFp16, liteFp16, lite],
            FrameInterpolationModel.Quality => [qualityFp16, quality, liteFp16, lite],
            _ => preferHybridFlow
                ? [liteFp16, liteFlow, lite, qualityFp16, quality]
                : [liteFp16, lite, liteFlow, qualityFp16, quality],
        };
        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return model is FrameInterpolationModel.QualityFp16 or FrameInterpolationModel.QualityFp32 or FrameInterpolationModel.Quality
            ? quality
            : lite;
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
            -- 1.5× 的真实目标帧率：源帧率 × 1.5（由 lavfi fps 过滤器从 ×2 帧流重采样）.
            local SRC_FPS = tonumber(mp.get_property_number('container-fps') or 0)
            if SRC_FPS <= 1 or SRC_FPS >= 60 then SRC_FPS = 30 end
            local TARGET_15_FPS = SRC_FPS * 1.5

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
            -- zerocopy 三件套必须一起开：nv12-input 的前提是 use_zc + use_pack_shader + zerocopy-output，
            -- 少了它们滤镜只会静默退回 GPU→CPU→GPU 的拷贝路径（实测 58ms/对 vs 41ms）.
            -- 1.5× 与 ×2 共用同一套零拷贝规格：libmpv 的 lavfi 桥会以 d3d11va 互操作直接吃
            -- D3D11 BGRA 帧（本地实测 hw_fps 场景下 fps 滤镜 + 零拷贝/解包着色器同时可用）.
            -- 即使解包着色器初始化失败，前面的 zc_out_init 也已经建好 d3d11_dev5，NV12 输入仍有效.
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
                        .. ':zerocopy-output=yes'
                        .. ':pack-shader=yes'
                        .. ':unpack-shader=yes'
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
                    -- 只从 vf_rife 的 ×2 输出重采样到 1.5×（丢 1/4 / 补帧），不再用 framestep=2：
                    -- framestep 会把 ×2 再砍半成 1×；RIFE 一旦 passthrough 更会砍成 0.5× 导致整屏乱闪.
                    pcall(function()
                        mp.commandv('vf', 'add', '@bili-rife-step:lavfi=[fps='
                            .. string.format('%.3f', TARGET_15_FPS) .. ']')
                    end)
                end
                mp.add_timeout(2.0, function()
                    if not alive() then return end
                    local md = mp.get_property_native('vf-metadata/bili-rife')
                    if md then
                        if IS_1_5 then
                            local vfs = mp.get_property_native('vf') or {}
                            local hasStep = false
                            for _, v in ipairs(vfs) do
                                if v.label == 'bili-rife-step' then hasStep = true end
                            end
                            if not hasStep then
                                mp.log('warn', 'bili-rife: 1.5x fps 重采样滤镜未挂上，输出保持 ×2')
                            end
                        end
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
