// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Notifications;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Models.Moment;
using Richasy.WinUIKernel.Share;
using System.Security;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 通知视图模型.
/// </summary>
public sealed partial class NotificationViewModel
{
    [RelayCommand]
    private async Task TrySendVideoMomentNotificationsAsync()
    {
        var isNotifyEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsNotificationEnabled, true);
        var isVideoNotifyEnabled = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsVideoMomentNotificationEnabled, true);
        if (!isNotifyEnabled || !isVideoNotifyEnabled)
        {
            return;
        }

        try
        {
            // 去重 / 冷启动 / 一次最多三条 全在引擎和纯策略里，这里只负责「调一次 + 刷磁贴」.
            // 动态列表走 Web 接口，避免后台/前台共用 gRPC 动态服务时无谓的超时.
            var cookie = this.Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
            var outcome = await VideoMomentNotificationEngine.CheckAndNotifyAsync(
                token => VideoMomentWebFetcher.FetchAsync(cookie, token),
                ensureManagerRegistered: false,
                CancellationToken.None);

            if (outcome.LatestMoments.Count > 0)
            {
                UpdateMomentTiles([.. outcome.LatestMoments.Take(5)]);
            }

            _logger.LogDebug(
                "视频动态通知：{Reason}，发出 {Notified} 条，基线 {Seen} 条，冷启动={Seed}",
                outcome.Reason,
                outcome.NotifiedCount,
                outcome.SeenCount,
                outcome.WasColdSeed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试发送视频动态通知时发生错误.");
        }
    }

    private void UpdateMomentTiles(List<MomentInformation> moments)
    {
        if (!_isTileSupport)
        {
            return;
        }

        foreach (var d in moments)
        {
            var title = string.Empty;
            var cover = string.Empty;
            if (d.Data is VideoInformation videoInfo)
            {
                title = videoInfo.Identifier.Title;
                cover = videoInfo.Identifier.Cover.SourceUri.ToString();
            }
            else if (d.Data is EpisodeInformation episodeInfo)
            {
                title = episodeInfo.Identifier.Title;
                cover = episodeInfo.Identifier.Cover.SourceUri.ToString();
            }

            var avatar = d.User.Avatar.Uri;
            var publisher = d.User.Name;

            var xmlContent = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <tile>
                    <visual>
                        <binding template="TileMedium" branding="name">
                            <image src="{cover}" placement="background" hint-overlay="60" />
                            <image src="{avatar}" placement="peek" hint-crop="circle" />
                            <text hint-style="caption" hint-wrap="true">{SecurityElement.Escape(title)}</text>
                        </binding>
                        <binding template="TileWide" branding="nameAndLogo">
                            <image src="{cover}" placement="background" hint-overlay="60" />
                            <text hint-maxLines="2" hint-style="base" hint-wrap="true">{SecurityElement.Escape(title)}</text>
                            <text hint-style="caption">{SecurityElement.Escape(publisher)}</text>
                        </binding>
                        <binding template="TileLarge" branding="nameAndLogo">
                            <image src="{cover}" placement="background" hint-overlay="60" />
                            <text hint-style="subtitle" hint-wrap="true">{SecurityElement.Escape(title)}</text>
                            <text hint-style="base"></text>
                            <text hint-style="base">{SecurityElement.Escape(publisher)}</text>
                        </binding>
                    </visual>
                </tile>
                """;
            var xml = new XmlDocument();
            xml.LoadXml(xmlContent);
            TileUpdateManager.CreateTileUpdaterForApplication().Update(new TileNotification(xml) { Tag = d.Id });
        }
    }
}