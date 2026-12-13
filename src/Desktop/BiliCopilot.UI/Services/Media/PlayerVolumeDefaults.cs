// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 播放器起始音量的唯一读取入口.
/// </summary>
/// <remarks>
/// 为什么需要它：<c>PlayerViewModel</c> 在 <c>Player.Volume</c> 变化时会把值写回 <c>PlayerVolume</c> 设置。
/// 音频设备还没就绪时 mpv 报 0，这个 0 就被持久化了；之后每次开播都从 0 开始，
/// 用户看到的现象是「任何视频都没声音，音量条在 0」。
/// 0 在语义上没有保留价值（真要静音有 IsMute），所以读到 0 时直接回填 100 并写回设置，
/// 让设备异常留下的残留不再粘住用户。
/// </remarks>
internal static class PlayerVolumeDefaults
{
    /// <summary>默认音量.</summary>
    public const double DefaultVolume = 100d;

    /// <summary>读取起始音量；读到 0（设备未就绪的残留）时回填默认值.</summary>
    /// <returns>应当下发给播放器的音量.</returns>
    public static double Read()
    {
        var volume = SettingsToolkit.ReadLocalSetting(SettingNames.PlayerVolume, DefaultVolume);
        if (volume > 0)
        {
            return volume;
        }

        SettingsToolkit.WriteLocalSetting(SettingNames.PlayerVolume, DefaultVolume);
        Serilog.Log.Warning("起始音量为 0（疑似音频设备未就绪时回写的残留），已回填为 {Volume}", DefaultVolume);
        return DefaultVolume;
    }
}
