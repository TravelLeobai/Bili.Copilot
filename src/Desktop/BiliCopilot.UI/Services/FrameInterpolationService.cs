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
    private const int RifeModel = 70;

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
    /// 应用指定模式.
    /// </summary>
    /// <param name="client">mpv 客户端.</param>
    /// <param name="mode">目标模式.</param>
    /// <param name="logger">日志.</param>
    /// <returns>实际生效的模式（RIFE 不可用时会被降级成 <see cref="FrameInterpolationMode.Mpv"/>）.</returns>
    public static async Task<FrameInterpolationMode> ApplyAsync(MpvClient client, FrameInterpolationMode mode, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        if (mode == FrameInterpolationMode.Rife && !IsVapourSynthAvailable(out var reason))
        {
            logger?.LogWarning("帧插值：未检测到 VapourSynth（{Reason}），本次改用 mpv 内置补帧", reason);
            mode = FrameInterpolationMode.Mpv;
        }

        var lua = mode switch
        {
            FrameInterpolationMode.Off => BuildOffScript(),
            FrameInterpolationMode.Mpv => BuildMpvInterpolationScript(),
            _ => BuildRifeScript(EnsureRifeScript(logger)),
        };

        // 每次用不同文件名：mpv 对同一路径的脚本只加载一次，重名会静默不生效.
        var path = Path.Combine(ScriptDirectory, string.Create(
            CultureInfo.InvariantCulture,
            $"bili-interp-{DateTime.UtcNow.Ticks}.lua"));
        await File.WriteAllTextAsync(path, lua, Encoding.UTF8).ConfigureAwait(false);

        await client.LoadScriptAsync(path).ConfigureAwait(false);
        logger?.LogInformation("帧插值：已应用 {Mode}（脚本 {File}）", mode, Path.GetFileName(path));
        return mode;
    }

    /// <summary>
    /// 本机是否具备跑 RIFE 的条件（VapourSynth 运行库 + Python）.
    /// <para>
    /// 判据刻意保守：只有真的找到 <c>VapourSynth.dll</c> 且同目录有 <c>python3xx.dll</c> 才算可用，
    /// 找不到就让调用方降级——总比开了之后 mpv 静默黑屏好.
    /// </para>
    /// </summary>
    /// <param name="reason">不可用的原因（可用时为空）.</param>
    /// <returns>是否可用.</returns>
    public static bool IsVapourSynthAvailable(out string reason)
    {
        var candidates = new List<string>();

        var envPath = Environment.GetEnvironmentVariable("VAPOURSYNTH_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            candidates.Add(envPath);
        }

        candidates.Add(AppContext.BaseDirectory);
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "vapoursynth"));

        foreach (var dir in candidates.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            var hasCore = File.Exists(Path.Combine(dir, "VapourSynth.dll"))
                || File.Exists(Path.Combine(dir, "vapoursynth", "VapourSynth.dll"));
            if (!hasCore)
            {
                continue;
            }

            var hasPython = Directory.EnumerateFiles(dir, "python3*.dll", SearchOption.TopDirectoryOnly).Any()
                || Directory.EnumerateFiles(Path.Combine(dir, "vapoursynth"), "python3*.dll", SearchOption.TopDirectoryOnly).Any();
            if (hasPython)
            {
                reason = string.Empty;
                return true;
            }
        }

        reason = "找不到 VapourSynth.dll / python3x.dll（可用 VAPOURSYNTH_PATH 指定安装目录）";
        return false;
    }

    private static string EnsureRifeScript(ILogger? logger)
    {
        var path = Path.Combine(ScriptDirectory, RifeScriptName);
        var content = BuildRifeVpy();
        File.WriteAllText(path, content, Encoding.UTF8);
        logger?.LogInformation("帧插值：RIFE 脚本已写入 {Path}", path);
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
        local mp = require 'mp'
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        pcall(function() mp.set_property('video-sync', 'display-resample') end)
        pcall(function() mp.set_property('interpolation', 'yes') end)
        pcall(function() mp.set_property('tscale', 'oversample') end)
        pcall(function() mp.set_property('video-sync-max-video-change', '5') end)
        pcall(function() mp.set_property('video-sync-max-audio-change', '0.125') end)
        mp.osd_message('帧插值：mpv 内置补帧', 2)

        """;

    private static string BuildRifeScript(string vpyPath) => string.Create(
        CultureInfo.InvariantCulture,
        $$"""
        -- Bili.Copilot 帧插值：RIFE（VapourSynth / core.rife）
        -- vs-rife 会在 GPU 上推理中间帧；这里用 vf 标签 @bili-rife，方便关闭时精确摘掉.
        local mp = require 'mp'
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        pcall(function() mp.set_property('video-sync', 'display-resample') end)
        local ok, err = pcall(function()
            mp.commandv('vf', 'add', '@bili-rife:vapoursynth=file={{vpyPath}}')
        end)
        if ok then
            mp.osd_message('帧插值：RIFE', 2)
        else
            mp.osd_message('帧插值：RIFE 挂载失败，已回退内置补帧', 3)
            pcall(function() mp.set_property('interpolation', 'yes') end)
            pcall(function() mp.set_property('tscale', 'oversample') end)
            mp.log('error', tostring(err))
        end

        """);

    /// <summary>
    /// RIFE 的 VapourSynth 脚本：按目标帧率做整数倍插帧（默认补到 60fps，源已 ≥55fps 就翻倍）.
    /// </summary>
    private static string BuildRifeVpy() => string.Create(
        CultureInfo.InvariantCulture,
        $$"""
        # Bili.Copilot RIFE 补帧脚本（VapourSynth + vs-rife-ncnn-vulkan）
        # 依赖：VapourSynth R55+、core.rife（styler00dollar/VapourSynth-RIFE-ncnn-Vulkan）及其模型目录
        import vapoursynth as vs

        core = vs.core

        clip = video_in
        num = clip.fps_num
        den = clip.fps_den
        if not num or not den or num <= 0 or den <= 0:
            num, den = 30000, 1001

        src_fps = float(num) / float(den)
        target = 60.0 if src_fps < 55.0 else src_fps * 2.0
        factor = max(2, int(round(target / src_fps)))

        # model={{RifeModel}}：v4.25-lite，显存占用小、实时性最好；
        # 想换质量更高的档位把它改成 19（v4.4-fast）或 68（v4.24-ensemble）.
        clip = core.rife.RIFE(
            clip,
            model={{RifeModel}},
            fps_num=num * factor,
            fps_den=den,
            sc=True,
            gpu_thread=2)

        clip.set_output()

        """);
}