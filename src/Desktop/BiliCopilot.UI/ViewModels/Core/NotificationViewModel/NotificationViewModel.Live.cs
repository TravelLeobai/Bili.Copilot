// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Live;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Bili.User;
using Richasy.BiliKernel.Models.User;
using System.Text;
using System.Text.Json;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 关注的主播开播提醒。
/// BiliKernel 没有"关注直播列表"接口，所以这里自己拼：分组拉关注用户 → 批量查开播状态。
/// 每次轮询只和上一次的快照比对，新出现的房间才提醒，避免重复弹通知。
/// </summary>
public sealed partial class NotificationViewModel
{
    // 一次轮询最多看多少个关注用户，防止关注几百人时把接口打爆.
    private const int MaxWatchedUsers = 200;
    private static readonly TimeSpan LiveStatusRateLimitCooldown = TimeSpan.FromMinutes(15);
    private static long _liveStatusCooldownUntilTicks;

    [RelayCommand]
    private async Task TrySendLiveStartNotificationsAsync()
    {
        if (!SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.IsLiveStartNotificationEnabled, true))
        {
            return;
        }

        var cooldownUntil = Interlocked.Read(ref _liveStatusCooldownUntilTicks);
        if (cooldownUntil > DateTimeOffset.UtcNow.UtcTicks)
        {
            return;
        }

        try
        {
            var userIds = await CollectFollowedUserIdsAsync();
            if (userIds.Count == 0)
            {
                return;
            }

            var rooms = await QueryLiveRoomsAsync(userIds);
            if (rooms is null)
            {
                // 拉取失败就别动快照，否则下次会把一堆"新开播"误报出来.
                return;
            }

            var currentIds = rooms.Select(p => p.RoomId.ToString()).ToList();
            var previousRaw = Services.AppStateStore.GetString(Models.Constants.SettingNames.LastLiveRoomIds.ToString());
            var previousIds = string.IsNullOrEmpty(previousRaw)
                ? []
                : previousRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();

            if (previousIds.Count == 0)
            {
                SaveLiveRoomIds(currentIds);
                _logger.LogInformation("开播提醒：首次建立基线，当前在播 {Count} 个", currentIds.Count);
                return;
            }

            var newRooms = rooms
                .Where(p => !previousIds.Contains(p.RoomId.ToString()))
                .Take(3)
                .ToList();

            foreach (var room in newRooms)
            {
                ShowLiveStartToast(room);
                await Task.Delay(800).ConfigureAwait(false);
            }

            if (newRooms.Count > 0)
            {
                _logger.LogInformation("开播提醒：本次新开播 {Count} 个", newRooms.Count);
            }

            SaveLiveRoomIds(currentIds);
        }
        catch (OperationCanceledException ex) when (ex.InnerException is not TimeoutException)
        {
            // 只有「非超时」的取消才走这里：用户退出/切页取消时 HttpClient 抛 TaskCanceledException，
            // 那不是故障，记 ERR 会在每次正常退出时留一条像崩溃的日志。
            // 注意：HttpClient 的超时**也**会抛 TaskCanceledException（内层套 TimeoutException，
            // 见 dotnet/runtime HttpClient.cs），所以必须用 InnerException 把超时排除掉，
            // 否则真超时会被当成正常取消静默掉。
            _logger.LogInformation("检查关注主播开播状态被取消（非超时，属正常退出路径）");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "检查关注主播开播状态失败");
        }
    }

    private void SaveLiveRoomIds(List<string> ids)
        => Services.AppStateStore.Set(Models.Constants.SettingNames.LastLiveRoomIds.ToString(), string.Join(',', ids));

    private static void ShowLiveStartToast(LiveRoomBrief room)
    {
        try
        {
            var builder = new AppNotificationBuilder()
                .AddArgument("page", "live")
                .AddArgument("args", string.Join('|', room.RoomId, room.UserId, room.UserName, room.Face, room.Title))
                .AddText($"{room.UserName} 开播了")
                .AddText(string.IsNullOrEmpty(room.Title) ? "正在直播" : room.Title);

            if (!string.IsNullOrEmpty(room.Face) && Uri.TryCreate(room.Face, UriKind.Absolute, out var faceUri))
            {
                builder = builder.SetAppLogoOverride(faceUri, AppNotificationImageCrop.Circle);
            }

            AppNotificationManager.Default.Show(builder.BuildNotification());
        }
        catch
        {
            // 通知发不出去不影响主流程（用户可能关了系统通知）.
        }
    }

    /// <summary>
    /// 把关注分组里的用户 id 收集起来（每个分组最多翻几页，总量封顶）.
    /// </summary>
    private async Task<List<string>> CollectFollowedUserIdsAsync()
    {
        var ids = new List<string>();
        var service = this.Get<IRelationshipService>();
        var groupsTask = service.GetMyFollowUserGroupsAsync();
        ObserveFault(groupsTask);
        var groups = await groupsTask.WaitAsync(TimeSpan.FromSeconds(15));
        if (groups is null)
        {
            return ids;
        }

        foreach (var group in groups)
        {
            if (ids.Count >= MaxWatchedUsers)
            {
                break;
            }

            var pn = 0;
            // 每组最多翻 3 页，够覆盖大部分人了，也不用把所有人拉一遍.
            for (var page = 0; page < 3 && ids.Count < MaxWatchedUsers; page++)
            {
                var detailTask = service.GetMyFollowUserGroupDetailAsync(group.Id, pn);
                ObserveFault(detailTask);
                var (users, nextOffset) = await detailTask.WaitAsync(TimeSpan.FromSeconds(15));

                if (users is null || users.Count == 0)
                {
                    break;
                }

                foreach (var user in users)
                {
                    var id = user.Profile.User.Id;
                    if (!string.IsNullOrEmpty(id) && !ids.Contains(id))
                    {
                        ids.Add(id);
                    }
                }

                pn = nextOffset;
            }
        }

        _logger.LogInformation("开播提醒：本轮检查 {Count} 个关注用户", ids.Count);
        return ids;
    }

    /// <summary>
    /// 批量查询这些用户里谁在直播.
    /// </summary>
    private async Task<List<LiveRoomBrief>?> QueryLiveRoomsAsync(List<string> userIds)
    {
        var cookie = this.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty;
        if (string.IsNullOrEmpty(cookie))
        {
            _logger.LogDebug("开播提醒：没有登录 Cookie，跳过");
            return null;
        }

        // 每 3 分钟轮询一次，原来每次都新建 HttpClient：最多 4 个批次就是 4 次重新握手.
        // 和关注直播列表共用同一个连接池.
        var client = LiveHttpClient.Instance;
        var rooms = new List<LiveRoomBrief>();
        var seen = new HashSet<long>();

        var batchIndex = 0;
        foreach (var chunk in userIds.Chunk(50))
        {
            var uids = chunk.Select(p => long.TryParse(p, out var value) ? value : 0).Where(p => p > 0).ToList();
            if (uids.Count == 0)
            {
                continue;
            }

            if (batchIndex++ > 0)
            {
                // 批次间留小间隔，降低触发 B 站 412 风控概率.
                await Task.Delay(250).ConfigureAwait(false);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, LiveHttpClient.StatusApi)
            {
                Content = new StringContent(LiveHttpClient.BuildUidsBody(uids), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            request.Headers.TryAddWithoutValidation("Origin", "https://live.bilibili.com");
            request.Headers.TryAddWithoutValidation("Referer", "https://live.bilibili.com/");
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");

            using var response = await client.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                if (statusCode is 412 or 429)
                {
                    var until = DateTimeOffset.UtcNow.Add(LiveStatusRateLimitCooldown);
                    Interlocked.Exchange(ref _liveStatusCooldownUntilTicks, until.UtcTicks);
                    _logger.LogWarning("开播提醒：状态接口返回 {Code}（触发风控/限流），立即中止本轮并冷却至 {Until:HH:mm}", statusCode, until.ToLocalTime());
                    return null;
                }

                _logger.LogWarning("开播提醒：状态接口返回 {Code}", statusCode);
                continue;
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            ParseLiveStatus(json, rooms, seen);
        }

        return rooms;
    }

    private void ParseLiveStatus(string json, List<LiveRoomBrief> rooms, HashSet<long> seen)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (!root.TryGetProperty("code", out var codeElement) || codeElement.GetInt32() != 0)
            {
                _logger.LogWarning("开播提醒：状态接口返回异常 {Json}", Truncate(json));
                return;
            }

            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                _logger.LogWarning("开播提醒：状态接口没有 data {Json}", Truncate(json));
                return;
            }

            foreach (var entry in data.EnumerateObject())
            {
                var item = entry.Value;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var liveStatus = ReadLong(item, "live_status");
                if (liveStatus != 1)
                {
                    continue;
                }

                var roomId = ReadLong(item, "room_id", "roomid");
                if (roomId <= 0 || !seen.Add(roomId))
                {
                    continue;
                }

                rooms.Add(new LiveRoomBrief(
                    roomId,
                    ReadLong(item, "uid"),
                    ReadString(item, "uname") ?? "关注的主播",
                    ReadString(item, "title") ?? string.Empty,
                    ReadString(item, "face", "keyframe", "cover") ?? string.Empty));
            }

            _logger.LogInformation("开播提醒：本批在播 {Live} 个", rooms.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "开播提醒：解析状态失败 {Json}", Truncate(json));
        }
    }

    private static long ReadLong(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number))
            {
                return number;
            }

            if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static string? ReadString(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString();
                if (!string.IsNullOrEmpty(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static string Truncate(string text)
        => text.Length <= 300 ? text : text[..300] + "…";

    private sealed record LiveRoomBrief(long RoomId, long UserId, string UserName, string Title, string Face);
}




