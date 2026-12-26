// Copyright (c) Bili Copilot. All rights reserved.

using CommunityToolkit.Mvvm.ComponentModel;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 弹幕列表条目视图模型.
/// </summary>
public sealed partial class DanmakuListItemViewModel : ObservableObject
{
    private static long _nextId;

    /// <summary>
    /// 进程内单调递增的条目 ID，用作列表元素的稳定 key.
    /// </summary>
    public long Id { get; } = Interlocked.Increment(ref _nextId);

    [ObservableProperty]
    public partial string UserName { get; set; }

    [ObservableProperty]
    public partial Uri? Avatar { get; set; }

    [ObservableProperty]
    public partial int Level { get; set; }

    [ObservableProperty]
    public partial bool IsBlocked { get; set; }

    [ObservableProperty]
    public partial bool IsLiked { get; set; }

    [ObservableProperty]
    public partial int LikeCount { get; set; }

    [ObservableProperty]
    public partial bool IsLiking { get; set; }

    [ObservableProperty]
    public partial string SenderTag { get; set; } = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="DanmakuListItemViewModel"/> class.
    /// </summary>
    public DanmakuListItemViewModel(string uid, string content, double positionSeconds, string dmId = "")
    {
        Uid = uid;
        Content = content;
        PositionSeconds = positionSeconds;
        DmId = dmId;
        UserName = FormatUnresolvedName(uid);
    }

    private static string FormatUnresolvedName(string? midHash)
    {
        if (string.IsNullOrWhiteSpace(midHash) || midHash == "0")
        {
            return "匿名用户";
        }

        return $"匿名 · {midHash.Trim()}";
    }

    /// <summary>
    /// 发送者 UID.
    /// </summary>
    public string Uid { get; }

    /// <summary>
    /// 弹幕内容.
    /// </summary>
    public string Content { get; }

    /// <summary>
    /// 弹幕唯一 ID（用于点赞接口 dmid）.
    /// </summary>
    public string DmId { get; }

    /// <summary>
    /// 出现时间（秒）.
    /// </summary>
    public double PositionSeconds { get; }

    /// <summary>
    /// 时间戳文本.
    /// </summary>
    public string TimeText => TimeSpan.FromSeconds(PositionSeconds).ToString(@"hh\:mm\:ss");

    /// <summary>
    /// 用户信息是否已经解析出来.
    /// </summary>
    public bool IsUserResolved { get; set; }

    /// <summary>
    /// 等级文本.
    /// </summary>
    public string LevelText => Level > 0 ? $"LV{Level}" : string.Empty;
}
