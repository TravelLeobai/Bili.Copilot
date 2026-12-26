// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Bili.User;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 视频播放页弹幕列表区块视图模型.
/// </summary>
public sealed partial class VideoPlayerDanmakuSectionDetailViewModel : ViewModelBase, IPlayerSectionDetailViewModel
{
    private const int MaxItems = 400;
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private readonly string _aid;
    private readonly string _cid;
    private readonly DanmakuListLoader _loader = new();
    private readonly HashSet<string> _blockedContents = [];
    private readonly Dictionary<string, ResolvedSenderInfo> _userCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _isInitialized;

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPlayerDanmakuSectionDetailViewModel"/> class.
    /// </summary>
    public VideoPlayerDanmakuSectionDetailViewModel(VideoConnectorViewModel page, string aid, string cid)
    {
        Page = page;
        _aid = aid;
        _cid = cid;
    }

    /// <summary>
    /// 视频播放页视图模型.
    /// </summary>
    public VideoConnectorViewModel Page { get; }

    /// <inheritdoc/>
    public string Title { get; } = "弹幕";

    /// <summary>
    /// 弹幕列表.
    /// </summary>
    public ObservableCollection<DanmakuListItemViewModel> Items { get; } = [];

    /// <summary>
    /// 弹幕发送者昵称与头像异步解析完成.
    /// </summary>
    public event EventHandler? UsersResolved;

    /// <inheritdoc/>
    [RelayCommand]
    private async Task TryFirstLoadAsync()
    {
        if (_isInitialized)
        {
            return;
        }

        _isInitialized = true;
        await LoadItemsAsync();
    }

    /// <summary>
    /// 跳转到弹幕对应的播放时间.
    /// </summary>
    [RelayCommand]
    private async Task SeekAsync(DanmakuListItemViewModel item)
    {
        if (item is null || Page?.Parent is null)
        {
            return;
        }

        await Page.Parent.ChangePositionAsync(item.PositionSeconds);
    }

    /// <summary>
    /// 弹幕点赞 / 屏蔽状态变化，触发列表刷新.
    /// </summary>
    public event EventHandler? ItemStateChanged;

    /// <summary>
    /// 点赞或取消点赞弹幕（调用 B 站 x/v2/dm/thumbup/add）.
    /// </summary>
    [RelayCommand]
    private async Task ToggleLikeAsync(DanmakuListItemViewModel item)
    {
        if (item is null || item.IsLiking)
        {
            return;
        }

        var prevLiked = item.IsLiked;
        var prevCount = item.LikeCount;
        var targetLiked = !prevLiked;

        item.IsLiking = true;
        item.IsLiked = targetLiked;
        item.LikeCount = Math.Max(0, prevCount + (targetLiked ? 1 : -1));
        ItemStateChanged?.Invoke(this, EventArgs.Empty);

        try
        {
            var cookie = GetCookieString();
            var logger = this.Get<ILogger<VideoPlayerDanmakuSectionDetailViewModel>>();
            var (ok, message) = await DanmakuActionService.LikeDanmakuAsync(_cid, item.DmId, targetLiked, cookie, logger);
            if (!ok)
            {
                item.IsLiked = prevLiked;
                item.LikeCount = prevCount;
                TryShowTip(message, InfoType.Warning);
            }
        }
        finally
        {
            item.IsLiking = false;
            ItemStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 屏蔽弹幕：立即从列表移除、持久化写入本地屏蔽规则，并在已登录时同步到 B 站账号屏蔽列表.
    /// </summary>
    [RelayCommand]
    private void Block(DanmakuListItemViewModel item)
    {
        if (item is null)
        {
            return;
        }

        _blockedContents.Add(item.Content);
        item.IsBlocked = true;
        Items.Remove(item);
        foreach (var sameContent in Items.Where(p => p.Content == item.Content).ToList())
        {
            sameContent.IsBlocked = true;
            Items.Remove(sameContent);
        }

        IsEmpty = Items.Count == 0;
        DanmakuAccountFilterService.AddLocalRule(0, item.Content);

        var cookie = GetCookieString();
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            _ = SyncBlockRuleToCloudAsync(item.Content, cookie);
        }
        else
        {
            TryShowTip("已在本地屏蔽该弹幕", InfoType.Success);
        }
    }

    private async Task SyncBlockRuleToCloudAsync(string content, string cookie)
    {
        var logger = this.Get<ILogger<VideoPlayerDanmakuSectionDetailViewModel>>();
        var (ok, message) = await DanmakuActionService.AddCloudFilterRuleAsync(0, content, cookie, logger);
        TryShowTip(message, ok ? InfoType.Success : InfoType.Warning);
    }

    private string? GetCookieString()
    {
        try
        {
            return this.Get<IBiliCookiesResolver>()?.GetCookieString();
        }
        catch
        {
            return null;
        }
    }

    private void TryShowTip(string message, InfoType type)
    {
        try
        {
            this.Get<AppViewModel>()?.ShowTipCommand.Execute((message, type));
        }
        catch
        {
        }
    }

    private async Task LoadItemsAsync()
    {
        IsLoading = true;
        try
        {
            var entries = await _loader.LoadAsync(_cid);
            var filtered = entries
                .Where(p => !_blockedContents.Contains(p.Content) && !DanmakuAccountFilterService.ShouldBlock(p.Content))
                .OrderBy(p => p.PositionSeconds)
                .Take(MaxItems)
                .ToList();

            Items.Clear();
            foreach (var entry in filtered)
            {
                Items.Add(new DanmakuListItemViewModel(entry.Uid, entry.Content, entry.PositionSeconds, entry.DmId));
            }

            IsEmpty = Items.Count == 0;
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoPlayerDanmakuSectionDetailViewModel>>().LogError(ex, "加载弹幕列表失败");
            IsEmpty = Items.Count == 0;
        }
        finally
        {
            IsLoading = false;
        }

        await ResolveUsersAsync();
    }

    private async Task ResolveUsersAsync()
    {
        // B 站弹幕 XML 的 p 属性第 6 段是 midHash（UID 十进制字符串的 IEEE CRC32 十六进制值），
        // 并非原始 UID。直接把纯数字 midHash 当作 UID 去查会命错随机陌生人，因此这里只对
        // 已知参与方（视频 UP 主、当前登录用户）做本地 CRC32 精确比对，避免误认他人与批量风控。
        var knownByHash = BuildKnownSendersByHash();
        if (knownByHash.Count == 0 || Items.Count == 0)
        {
            return;
        }

        var matchedUsers = new Dictionary<string, ResolvedSenderInfo>(StringComparer.OrdinalIgnoreCase);
        var updated = false;

        foreach (var item in Items)
        {
            if (item.IsUserResolved || !TryParseMidHash(item.Uid, out var hash))
            {
                continue;
            }

            if (!knownByHash.TryGetValue(hash, out var known))
            {
                continue;
            }

            if (!matchedUsers.ContainsKey(known.Uid))
            {
                matchedUsers[known.Uid] = known;
            }

            ApplyResolvedInfo(item, known);
            updated = true;
        }

        if (!updated)
        {
            return;
        }

        // 仅对本视频弹幕里确实命中的已知用户补全一次缺失信息（例如 UP 主等级）。
        IUserService? userService = null;
        try
        {
            userService = this.Get<IUserService>();
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoPlayerDanmakuSectionDetailViewModel>>().LogDebug(ex, "弹幕发送者：获取 IUserService 失败");
        }

        if (userService is not null)
        {
            foreach (var (uid, initial) in matchedUsers)
            {
                if (initial.Level > 0 && initial.Avatar is not null)
                {
                    continue;
                }

                try
                {
                    if (!_userCache.TryGetValue(uid, out var enriched))
                    {
                        var card = await userService.GetUserInformationAsync(uid);
                        if (card?.Profile?.User is null)
                        {
                            continue;
                        }

                        enriched = new ResolvedSenderInfo(
                            uid,
                            string.IsNullOrWhiteSpace(card.Profile.User.Name) ? initial.Name : card.Profile.User.Name,
                            NormalizeAvatarUri(card.Profile.User.Avatar?.Uri) ?? initial.Avatar,
                            card.Profile.Level ?? initial.Level,
                            initial.Tag);
                        _userCache[uid] = enriched;
                    }
                    else
                    {
                        enriched = enriched with { Tag = initial.Tag };
                    }

                    var targetHash = ComputeMidHash(uid);
                    foreach (var item in Items)
                    {
                        if (TryParseMidHash(item.Uid, out var itemHash) && itemHash == targetHash)
                        {
                            ApplyResolvedInfo(item, enriched);
                        }
                    }
                }
                catch (Exception ex)
                {
                    this.Get<ILogger<VideoPlayerDanmakuSectionDetailViewModel>>().LogDebug(ex, "弹幕发送者：补全已知用户信息失败（uid={Uid}）", uid);
                }
            }
        }

        UsersResolved?.Invoke(this, EventArgs.Empty);
    }

    private Dictionary<uint, ResolvedSenderInfo> BuildKnownSendersByHash()
    {
        var map = new Dictionary<uint, ResolvedSenderInfo>();

        var publisher = Page?._view?.Information?.Publisher?.User;
        if (publisher is not null && !string.IsNullOrWhiteSpace(publisher.Id))
        {
            var upId = publisher.Id.Trim();
            var upName = string.IsNullOrWhiteSpace(publisher.Name) ? Page?.UpName : publisher.Name;
            var upAvatar = NormalizeAvatarUri(publisher.Avatar?.Uri ?? Page?.UpAvatar);
            if (!string.IsNullOrWhiteSpace(upName))
            {
                map[ComputeMidHash(upId)] = new ResolvedSenderInfo(upId, upName, upAvatar, 0, "UP");
            }
        }

        try
        {
            var myProfile = this.Get<AccountViewModel>()?.MyProfile;
            var myUser = myProfile?.User;
            if (myUser is not null && !string.IsNullOrWhiteSpace(myUser.Id) && !string.IsNullOrWhiteSpace(myUser.Name))
            {
                var myId = myUser.Id.Trim();
                var myHash = ComputeMidHash(myId);
                var myAvatar = NormalizeAvatarUri(myUser.Avatar?.Uri);
                var myLevel = myProfile?.Level ?? 0;
                if (map.TryGetValue(myHash, out var existing) && existing.Uid == myId)
                {
                    map[myHash] = existing with
                    {
                        Avatar = existing.Avatar ?? myAvatar,
                        Level = myLevel > 0 ? myLevel : existing.Level,
                    };
                }
                else
                {
                    map[myHash] = new ResolvedSenderInfo(myId, myUser.Name, myAvatar, myLevel, "我");
                }
            }
        }
        catch (Exception ex)
        {
            this.Get<ILogger<VideoPlayerDanmakuSectionDetailViewModel>>().LogDebug(ex, "弹幕发送者：读取当前登录用户信息失败");
        }

        return map;
    }

    private static void ApplyResolvedInfo(DanmakuListItemViewModel item, ResolvedSenderInfo info)
    {
        item.UserName = info.Name;
        item.Avatar = info.Avatar;
        item.Level = info.Level;
        item.SenderTag = info.Tag;
        item.IsUserResolved = true;
    }

    private static Uri? NormalizeAvatarUri(Uri? uri)
    {
        if (uri is null)
        {
            return null;
        }

        var raw = uri.OriginalString;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (raw.StartsWith("//", StringComparison.Ordinal))
        {
            return Uri.TryCreate($"https:{raw}", UriKind.Absolute, out var httpsUri) ? httpsUri : uri;
        }

        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate($"https://{raw[7..]}", UriKind.Absolute, out var upgradedUri) ? upgradedUri : uri;
        }

        return uri;
    }

    private static bool TryParseMidHash(string? midHash, out uint hash)
    {
        hash = 0;
        if (string.IsNullOrWhiteSpace(midHash))
        {
            return false;
        }

        var trimmed = midHash.Trim();
        if (trimmed.Length is 0 or > 8 || trimmed == "0")
        {
            return false;
        }

        return uint.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out hash) && hash != 0;
    }

    private static uint ComputeMidHash(string uid)
    {
        var bytes = Encoding.ASCII.GetBytes(uid);
        var crc = 0xFFFF_FFFFu;
        foreach (var b in bytes)
        {
            crc = (crc >> 8) ^ Crc32Table[(crc ^ b) & 0xFF];
        }

        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        const uint Poly = 0xEDB8_8320u;
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var j = 0; j < 8; j++)
            {
                c = (c & 1) != 0 ? Poly ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    private readonly record struct ResolvedSenderInfo(string Uid, string Name, Uri? Avatar, int Level, string Tag);
}
