// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 读出当前视频的真实源帧率.
/// <para>
/// mpv 的 container-fps 只能通过 Lua 观察，MpvKernel 没有暴露通用属性读取接口，
/// 所以挂一个常驻小脚本，把 fps / 尺寸写进 video-info.json，C# 侧按需读.
/// </para>
/// </summary>
internal static class VideoFrameRateProbe
{
    private static readonly HashSet<int> LoadedClients = [];
    private static readonly Lock Gate = new();

    internal static string InfoPath => Path.Combine(FrameInterpolationService.ScriptDirectory, "video-info.json");

    /// <summary>给这台播放器挂上常驻探针（同一个 client 只挂一次）.</summary>
    public static async Task EnsureLoadedAsync(MpvClient client, ILogger? logger = null)
    {
        var key = client.GetHashCode();
        lock (Gate)
        {
            if (!LoadedClients.Add(key))
            {
                return;
            }
        }

        try
        {
            var escaped = InfoPath.Replace("\\", "\\\\");
            var lua = $$"""
                -- Bili.Copilot：把当前视频的源帧率写到 info 文件，供 UI 判断补帧档位
                local mp = require 'mp'
                local utils = require 'mp.utils'
                local PATH = '{{escaped}}'
                local function dump()
                    local fps = mp.get_property_number('container-fps')
                    if not fps or fps <= 0 then
                        fps = mp.get_property_number('estimated-vf-fps') or 0
                    end
                    local f = io.open(PATH, 'w')
                    if not f then return end
                    f:write(utils.format_json({
                        fps = fps,
                        w = mp.get_property_number('video-params/w') or 0,
                        h = mp.get_property_number('video-params/h') or 0,
                    }) or '{}')
                    f:close()
                end
                mp.register_event('file-loaded', dump)
                mp.observe_property('container-fps', 'number', function() dump() end)
                mp.observe_property('video-params', 'native', function() dump() end)
                dump()
                """;
            var path = Path.Combine(
                FrameInterpolationService.ScriptDirectory,
                string.Create(CultureInfo.InvariantCulture, $"bili-fpsprobe-{DateTime.UtcNow.Ticks}.lua"));
            await File.WriteAllTextAsync(path, lua, System.Text.Encoding.UTF8).ConfigureAwait(false);
            await client.LoadScriptAsync(path).ConfigureAwait(false);
            logger?.LogInformation("帧率探针：已挂载（{Path}）", InfoPath);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "帧率探针挂载失败，补帧档位将按「未知帧率」处理");
        }
    }

    /// <summary>读源帧率；读不到返回 0.</summary>
    public static double ReadSourceFps()
    {
        try
        {
            if (!File.Exists(InfoPath))
            {
                return 0;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(InfoPath));
            return doc.RootElement.TryGetProperty("fps", out var el) && el.TryGetDouble(out var fps) ? fps : 0;
        }
        catch
        {
            return 0;
        }
    }
}
