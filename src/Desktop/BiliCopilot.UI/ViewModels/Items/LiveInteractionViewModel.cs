// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Live;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 直播间互动消息条目（弹幕 / 礼物 / 醒目留言 / 上舰 / 进场）.
/// </summary>
public sealed partial class LiveInteractionViewModel : ObservableObject
{
    private static long _nextId;

    /// <summary>
    /// 进程内单调递增的条目 ID，用作列表元素的稳定 key.
    /// </summary>
    public long Id { get; } = Interlocked.Increment(ref _nextId);

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveInteractionViewModel"/> class.
    /// </summary>
    public LiveInteractionViewModel(LiveInteractionItem item)
    {
        Kind = item.Kind;
        UserName = string.IsNullOrEmpty(item.UserName) ? "匿名" : item.UserName;
        Text = item.Text;
        UserLevel = item.UserLevel;
        MedalLevel = item.MedalLevel;
        MedalName = item.MedalName;
        GiftName = item.GiftName;
        GiftCount = item.GiftCount;
        GiftPrice = item.GiftPrice;
        GuardLevel = item.GuardLevel;
        Avatar = item.Avatar;
        BackgroundColor = item.BackgroundColor;
        EmoteUrl = item.EmoteUrl;
        TitleIconUrl = item.TitleIconUrl;
        MedalGuardIcon = item.MedalGuardIcon;
        MedalColorStart = item.MedalColorStart;
        MedalColorEnd = item.MedalColorEnd;
        MedalTextColor = item.MedalTextColor;
        NameColor = item.NameColor;
        IsAdmin = item.IsAdmin;
        IsHistory = item.IsHistory;
        Time = item.Time;

        // 这几个文本原来是计算属性，列表每次重渲染、每条属性的每次绑定求值都会重新插值一遍
        // （密集房 200 条 × 每次重渲染 = 几千个临时字符串）。输入全部来自构造函数参数且之后不再变，
        // 这里算一次存下来即可；属性本身改成只读，绑定行为不变.
        UserLevelText = $"UL{UserLevel}";
        MedalText = $"{MedalName} {MedalLevel}";
        GiftDescription = string.IsNullOrEmpty(GiftName) ? string.Empty : $"{GiftName} × {GiftCount}";
        PriceText = GiftPrice > 0 ? $"¥{GiftPrice}" : string.Empty;
        TimeText = Time.ToString("HH:mm:ss");
    }

    /// <summary>
    /// 消息类型.
    /// </summary>
    public LiveInteractionKind Kind { get; }

    /// <summary>
    /// 用户名.
    /// </summary>
    public string UserName { get; }

    /// <summary>
    /// 正文.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// 用户等级.
    /// </summary>
    public int UserLevel { get; }

    /// <summary>
    /// 粉丝勋章等级.
    /// </summary>
    public int MedalLevel { get; }

    /// <summary>
    /// 粉丝勋章名称.
    /// </summary>
    public string MedalName { get; }

    /// <summary>
    /// 礼物名.
    /// </summary>
    public string GiftName { get; }

    /// <summary>
    /// 礼物数量.
    /// </summary>
    public int GiftCount { get; }

    /// <summary>
    /// 礼物 / 醒目留言价格（元）.
    /// </summary>
    public int GiftPrice { get; }

    /// <summary>
    /// 舰长等级（1 舰长 / 2 提督 / 3 总督）.
    /// </summary>
    public int GuardLevel { get; }

    /// <summary>
    /// 头像地址.
    /// </summary>
    public string Avatar { get; }

    /// <summary>
    /// 醒目留言背景色.
    /// </summary>
    public string BackgroundColor { get; }

    /// <summary>
    /// 表情弹幕的图片地址（普通弹幕为空）.
    /// </summary>
    public string EmoteUrl { get; } = string.Empty;

    /// <summary>
    /// 是否表情弹幕.
    /// </summary>
    public bool HasEmote => !string.IsNullOrEmpty(EmoteUrl);

    /// <summary>直播头衔图标地址.</summary>
    public string TitleIconUrl { get; } = string.Empty;

    /// <summary>是否有头衔图标.</summary>
    public bool HasTitleIcon => Uri.TryCreate(TitleIconUrl, UriKind.Absolute, out _);

    /// <summary>头衔图标 URI.</summary>
    public Uri? TitleIconUri => Uri.TryCreate(TitleIconUrl, UriKind.Absolute, out var uri) ? uri : null;

    /// <summary>舰长船锚图标地址.</summary>
    public string MedalGuardIcon { get; } = string.Empty;

    /// <summary>是否有舰长船锚图标.</summary>
    public bool HasMedalGuardIcon => Uri.TryCreate(MedalGuardIcon, UriKind.Absolute, out _);

    /// <summary>舰长船锚图标 URI.</summary>
    public Uri? MedalGuardIconUri => Uri.TryCreate(MedalGuardIcon, UriKind.Absolute, out var uri) ? uri : null;

    /// <summary>勋章渐变起点色.</summary>
    public string MedalColorStart { get; } = string.Empty;

    /// <summary>勋章渐变终点色.</summary>
    public string MedalColorEnd { get; } = string.Empty;

    /// <summary>勋章文字颜色.</summary>
    public string MedalTextColor { get; } = string.Empty;

    /// <summary>装扮昵称颜色.</summary>
    public string NameColor { get; } = string.Empty;

    /// <summary>是否有自定义昵称颜色.</summary>
    public bool HasCustomNameColor => !string.IsNullOrEmpty(NameColor) && TryParseColor(NameColor, out _);

    /// <summary>是否房管.</summary>
    public bool IsAdmin { get; }

    /// <summary>是否进房历史补屏.</summary>
    public bool IsHistory { get; }

    /// <summary>自定义昵称画刷（仅在 <see cref="HasCustomNameColor"/> 为 true 时使用）.</summary>
    public Brush NameForeground => _nameForeground ??= TryParseColor(NameColor, out var color)
        ? new SolidColorBrush(color)
        : new SolidColorBrush(Colors.White);

    private Brush? _nameForeground;

    /// <summary>勋章渐变背景画刷.</summary>
    public Brush MedalBackground => _medalBackground ??= BuildMedalBackground();

    private Brush? _medalBackground;

    /// <summary>勋章前景画刷（仅在 <see cref="HasCustomMedalColor"/> 为 true 时使用）.</summary>
    public Brush MedalForeground => _medalForeground ??= TryParseColor(MedalTextColor, out var color)
        ? new SolidColorBrush(color)
        : new SolidColorBrush(Colors.White);

    private Brush? _medalForeground;

    /// <summary>是否有自定义勋章渐变色.</summary>
    public bool HasCustomMedalColor => TryParseColor(MedalColorStart, out _);

    /// <summary>是否显示自定义勋章（带渐变背景/文字色）.</summary>
    public bool ShowCustomMedal => HasMedal && HasCustomMedalColor;

    /// <summary>是否显示普通主题勋章.</summary>
    public bool ShowDefaultMedal => HasMedal && !HasCustomMedalColor;

    /// <summary>
    /// 收到时间.
    /// </summary>
    public DateTimeOffset Time { get; }

    /// <summary>
    /// 是否显示用户等级徽章.
    /// </summary>
    public bool HasUserLevel => UserLevel > 0;

    /// <summary>
    /// 是否显示粉丝勋章.
    /// </summary>
    public bool HasMedal => MedalLevel > 0 && !string.IsNullOrEmpty(MedalName);

    /// <summary>
    /// 是否礼物类消息.
    /// </summary>
    public bool IsGift => Kind == LiveInteractionKind.Gift;

    /// <summary>
    /// 是否醒目留言.
    /// </summary>
    public bool IsSuperChat => Kind == LiveInteractionKind.SuperChat;

    /// <summary>
    /// 是否上舰.
    /// </summary>
    public bool IsGuardBuy => Kind == LiveInteractionKind.Guard;

    /// <summary>
    /// 是否进场类消息.
    /// </summary>
    public bool IsEnter => Kind == LiveInteractionKind.Enter;

    /// <summary>
    /// 用户等级文本.
    /// </summary>
    public string UserLevelText { get; }

    /// <summary>
    /// 勋章文本.
    /// </summary>
    public string MedalText { get; }

    /// <summary>
    /// 礼物描述.
    /// </summary>
    public string GiftDescription { get; }

    /// <summary>
    /// 价格文本.
    /// </summary>
    public string PriceText { get; }

    /// <summary>
    /// 时间文本.
    /// </summary>
    public string TimeText { get; }

    /// <summary>
    /// 醒目留言背景画刷.
    /// <para>
    /// 原来是计算属性：每次绑定求值都要 <c>TrimStart/Substring</c> 切三段十六进制、
    /// <c>Convert.ToByte</c> 解析、再 <c>new SolidColorBrush</c> 一支新画刷。醒目留言在列表里会反复
    /// 求值（滚动/重渲染），等于每帧都造新画刷。背景色来自构造函数参数且不再变，所以懒算一次存住；
    /// 画刷本身是不可变的共享对象，多条消息共用同一实例没有问题.
    /// </para>
    /// </summary>
    public Brush SuperChatBackground => _superChatBackground ??= BuildSuperChatBackground();

    private Brush? _superChatBackground;

    private Brush BuildSuperChatBackground()
        => string.IsNullOrEmpty(BackgroundColor) || !TryParseColor(BackgroundColor, out var color)
            ? new SolidColorBrush(Colors.DarkOrange)
            : new SolidColorBrush(color);

    private Brush BuildMedalBackground()
    {
        if (TryParseColor(MedalColorStart, out var start))
        {
            if (TryParseColor(MedalColorEnd, out var end) && start != end)
            {
                return new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0.5),
                    EndPoint = new Windows.Foundation.Point(1, 0.5),
                    GradientStops =
                    {
                        new GradientStop { Color = start, Offset = 0 },
                        new GradientStop { Color = end, Offset = 1 },
                    },
                };
            }

            return new SolidColorBrush(start);
        }

        return new SolidColorBrush(Windows.UI.Color.FromArgb(40, 255, 193, 7));
    }

    private static bool TryParseColor(string hex, out Windows.UI.Color color)
    {
        color = Colors.Transparent;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var value = hex.AsSpan().Trim().TrimStart('#');
        if (value.Length is not (6 or 8))
        {
            return false;
        }

        try
        {
            if (value.Length == 8)
            {
                var a = byte.Parse(value[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var r = byte.Parse(value.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var g = byte.Parse(value.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var b = byte.Parse(value.Slice(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                color = Windows.UI.Color.FromArgb(a, r, g, b);
            }
            else
            {
                var r = byte.Parse(value[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var g = byte.Parse(value.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                var b = byte.Parse(value.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                color = Windows.UI.Color.FromArgb(255, r, g, b);
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// 礼物榜条目.
/// </summary>
public sealed partial class LiveRankItemViewModel : ObservableObject
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LiveRankItemViewModel"/> class.
    /// </summary>
    public LiveRankItemViewModel(LiveRankItem item)
    {
        Rank = item.Rank;
        UserName = item.UserName;
        Avatar = item.Avatar;
        Score = item.Score;
        IsGuard = item.IsGuard;
    }

    /// <summary>
    /// 名次.
    /// </summary>
    public int Rank { get; }

    /// <summary>
    /// 用户名.
    /// </summary>
    public string UserName { get; }

    /// <summary>
    /// 头像.
    /// </summary>
    public string Avatar { get; }

    /// <summary>
    /// 贡献值.
    /// </summary>
    public long Score { get; }

    /// <summary>
    /// 是否舰长.
    /// </summary>
    public bool IsGuard { get; }

    /// <summary>
    /// 名次文本.
    /// </summary>
    public string RankText => Rank.ToString();

    /// <summary>
    /// 贡献文本.
    /// </summary>
    public string ScoreText => Score >= 10000 ? $"{Score / 10000d:F1} 万" : Score.ToString();
}

/// <summary>
/// 大航海条目.
/// </summary>
public sealed partial class LiveGuardItemViewModel : ObservableObject
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LiveGuardItemViewModel"/> class.
    /// </summary>
    public LiveGuardItemViewModel(LiveGuardItem item)
    {
        UserName = item.UserName;
        Avatar = item.Avatar;
        GuardLevel = item.GuardLevel;
        TotalWealth = item.TotalWealth;
    }

    /// <summary>
    /// 用户名.
    /// </summary>
    public string UserName { get; }

    /// <summary>
    /// 头像.
    /// </summary>
    public string Avatar { get; }

    /// <summary>
    /// 舰长等级.
    /// </summary>
    public int GuardLevel { get; }

    /// <summary>
    /// 总财富值.
    /// </summary>
    public long TotalWealth { get; }

    /// <summary>
    /// 等级文本.
    /// </summary>
    public string GuardText => GuardLevel switch
    {
        3 => "总督",
        2 => "提督",
        1 => "舰长",
        _ => "船员",
    };
}

/// <summary>
/// 直播流选项（画质 + 线路）.
/// </summary>
public sealed partial class LiveStreamOptionViewModel : ObservableObject
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LiveStreamOptionViewModel"/> class.
    /// </summary>
    public LiveStreamOptionViewModel(LiveStreamOption option)
    {
        Option = option;
    }

    /// <summary>
    /// 原始选项.
    /// </summary>
    public LiveStreamOption Option { get; }

    /// <summary>
    /// 画质数值.
    /// </summary>
    public int Quality => Option.Quality;

    /// <summary>
    /// 线路序号.
    /// </summary>
    public int LineIndex => Option.LineIndex;

    /// <summary>
    /// 播放地址.
    /// </summary>
    public string Url => Option.Url;

    /// <summary>
    /// 是否为当前选中的清晰度与线路.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// 选中态对应的左侧系统强调色 pill 可见性.
    /// </summary>
    public Microsoft.UI.Xaml.Visibility SelectedPillVisibility
        => IsSelected ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    partial void OnIsSelectedChanged(bool value)
        => OnPropertyChanged(nameof(SelectedPillVisibility));

    /// <summary>
    /// 展示文本（画质 + 线路）.
    /// </summary>
    public string DisplayText
        => $"{GetQualityName(Option.Quality)} · 线路{Option.LineIndex + 1}";

    /// <summary>
    /// 画质名.
    /// </summary>
    public string QualityText => GetQualityName(Option.Quality);

    /// <summary>
    /// 线路文本.
    /// </summary>
    public string LineText => $"线路{Option.LineIndex + 1}";

    /// <summary>
    /// 画质数值转名称.
    /// </summary>
    public static string GetQualityName(int quality)
        => quality switch
        {
            30000 => "杜比",
            20000 => "4K",
            10000 => "原画",
            400 => "蓝光",
            250 => "超清",
            150 => "高清",
            80 => "流畅",
            _ => quality > 0 ? $"Q{quality}" : "默认",
        };
}