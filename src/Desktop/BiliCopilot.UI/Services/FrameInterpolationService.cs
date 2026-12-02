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
    /// 生成的 vpy 脚本文件名（放在脚本目录下）.
    /// </summary>
    private const string RifeScriptName = "bili-rife.vpy";

    /// <summary>
    /// RIFE 模型编号，取值见 styler00dollar/VapourSynth-RIFE-ncnn-Vulkan 的 plugin.cpp：
    /// 70 = v4.25-lite（显存占用小、实时性最好），19 = v4.4-fast，68 = v4.24-ensemble（质量最高、最慢）.
    /// </summary>
    private const int RifeModelLite = 70;

    /// <summary>
    /// 模型档位到 vs-rife 模型编号的映射（编号定义见 styler00dollar 的 plugin.cpp）：
    /// 19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble.
    /// </summary>
    private static readonly Dictionary<FrameInterpolationModel, int> RifeModelIds = new()
    {
        [FrameInterpolationModel.Lite] = 70,
        [FrameInterpolationModel.Fast] = 19,
        [FrameInterpolationModel.Quality] = 68,
    };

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
    public static int LastMultiplier { get; private set; } = 2;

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

    private static string ScriptDirectory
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

        if (mode == FrameInterpolationMode.Rife && !IsVapourSynthAvailable(out var reason))
        {
            logger?.LogWarning("帧插值：VapourSynth 不可用（{Reason}），本次改用 mpv 内置补帧", reason);
            Note("VapourSynth 不可用，已降级内置补帧：" + reason);
            mode = FrameInterpolationMode.Mpv;
        }

        var lua = mode switch
        {
            FrameInterpolationMode.Off => BuildOffScript(),
            FrameInterpolationMode.Mpv => BuildMpvInterpolationScript(),
            _ => BuildRifeScript(EnsureRifeScript(factor, model, gpuId, preScaleHeight, logger), ToMultiplier(factor)),
        };

        // 每次用不同文件名：mpv 对同一路径的脚本只加载一次，重名会静默不生效.
        var path = Path.Combine(ScriptDirectory, string.Create(
            CultureInfo.InvariantCulture,
            $"bili-interp-{DateTime.UtcNow.Ticks}.lua"));
        await File.WriteAllTextAsync(path, lua, Encoding.UTF8).ConfigureAwait(false);

        await client.LoadScriptAsync(path).ConfigureAwait(false);

        LastMode = mode;
        LastMultiplier = ToMultiplier(factor);
        LastModelId = ToModelId(model);
        LastGpuId = gpuId;
        LastPreScaleHeight = preScaleHeight;
        RuntimeState = mode switch
        {
            FrameInterpolationMode.Off => "已关闭",
            FrameInterpolationMode.Mpv => "mpv 内置补帧（无外部滤镜）",
            _ => "RIFE 已挂载，等待首帧",
        };
        Note($"应用 {mode} ×{LastMultiplier}");

        logger?.LogInformation(
            "帧插值：已应用 {Mode}（倍数 {Factor}，脚本 {File}）",
            mode,
            ToMultiplier(factor),
            Path.GetFileName(path));
        return mode;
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

    private static int ToMultiplier(FrameInterpolationFactor factor) => factor switch
    {
        FrameInterpolationFactor.X3 => 3,
        FrameInterpolationFactor.X4 => 4,
        _ => 2,
    };

    private static string EnsureRifeScript(FrameInterpolationFactor factor, FrameInterpolationModel model, int gpuId, int preScaleHeight, ILogger? logger)
    {
        var path = Path.Combine(ScriptDirectory, RifeScriptName);
        File.WriteAllText(path, BuildRifeVpy(factor, model, gpuId, preScaleHeight), Encoding.UTF8);
        logger?.LogInformation(
            "帧插值：RIFE 脚本已写入 {Path}（倍数 {Factor}，模型 {Model}/{Id}）",
            path,
            ToMultiplier(factor),
            model,
            ToModelId(model));
        return path.Replace("\\", "/", StringComparison.Ordinal);
    }

    private static string BuildOffScript() => """
        -- Bili.Copilot 帧插值：关闭
        local mp = require 'mp'
        pcall(function() mp.set_property('interpolation', 'no') end)
        pcall(function() mp.set_property('video-sync', 'audio') end)
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        mp.osd_message('帧插值：关闭', 2)

        """;

    private static string BuildMpvInterpolationScript() => """
        -- Bili.Copilot 帧插值：mpv 内置补帧
        -- display-resample 让视频按显示刷新率重采样，interpolation=yes 打开时间轴插值，
        -- tscale 决定中间帧怎么算（oversample 最锐、mitchell 最柔）.
        -- 这一档没有「倍数」概念：输出帧率由显示器刷新率决定.
        local mp = require 'mp'
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        pcall(function() mp.set_property('video-sync', 'display-resample') end)
        pcall(function() mp.set_property('interpolation', 'yes') end)
        pcall(function() mp.set_property('tscale', 'oversample') end)
        pcall(function() mp.set_property('video-sync-max-video-change', '5') end)
        pcall(function() mp.set_property('video-sync-max-audio-change', '0.125') end)
        mp.osd_message('帧插值：mpv 内置补帧', 2)

        """;

    private static string BuildRifeScript(string vpyPath, int multiplier) => string.Create(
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
            mp.osd_message('帧插值：RIFE ×{{multiplier}}', 2)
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

        # 倍数在界面上选：2 = 插一倍（帧数 ×2），3 = 插两倍，4 = 插三倍.
        factor = {{ToMultiplier(factor)}}

        # 预处理高度：RIFE 的成本按像素数走 —— 1080p 降到 720p 只剩约 45% 的工作量
        # （HyperMPV 里这个开关叫 H_Pre，卡了就往下调）。0 表示保持原始分辨率.
        pre = {{preScaleHeight}}
        if pre > 0 and clip.height > pre:
            new_w = int(clip.width * pre / clip.height / 2) * 2
            clip = core.resize.Bicubic(clip, width=new_w, height=pre)

        # RIFE 只吃「32 位浮点 RGB」：直接喂 YUV 会报
        #   vapoursynth.Error: RIFE: only constant RGB format 32 bit float input supported
        # 所以先转到 RGBS，补完再转回源格式（色彩矩阵按 B 站常见的 709 处理）.
        src_format = clip.format.id
        clip = core.resize.Bicubic(clip, format=vs.RGBS, matrix_in_s='709')

        # model={{ToModelId(model)}}：19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble；
        # 换模型走「右键 → 帧插值 → 补帧模型」，不用改这里.
        clip = core.rife.RIFE(
            clip,
            model={{ToModelId(model)}},
            fps_num=num * factor,
            fps_den=den,
            sc=True,
            gpu_id={{gpuId}},
            gpu_thread=2)

        clip = core.resize.Bicubic(clip, format=src_format, matrix_s='709')
        clip.set_output()

        """);
}