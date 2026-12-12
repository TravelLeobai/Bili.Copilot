// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Danmaku;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 一张互动弹幕卡片.
/// <para>
/// 用 <see cref="Grid"/> 而不是 <see cref="Border"/>：WinUI 的 Border 是密封类型，而 Grid 自带
/// BorderBrush / BorderThickness / CornerRadius / Padding，画出来就是同一张卡片，还少一层元素.
/// </para>
/// <para>
/// 纯展示：<see cref="UIElement.IsHitTestVisible"/> 恒为 false —— 卡片压在画面上，绝不能把
/// 播放器的点击/双击/滚轮抢走。投票/评分只显示题目与已有结果，不提供提交入口（写接口一律不接，
/// 见提交说明的边界）；要做交互时在这里挂点击，不用动放置层.
/// </para>
/// </summary>
public sealed class CommandDanmakuCard : Grid
{
    private static readonly SolidColorBrush CardBackground = new(Color.FromArgb(0xE6, 0x1B, 0x1B, 0x1F));
    private static readonly SolidColorBrush CardBorderBrush = new(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BodyBrush = new(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush SecondaryBrush = new(Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush AccentBrush = new(Color.FromArgb(0xFF, 0x00, 0xAE, 0xEC));

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandDanmakuCard"/> class.
    /// </summary>
    /// <param name="item">要展示的互动弹幕.</param>
    public CommandDanmakuCard(CommandDanmakuItem item)
    {
        Item = item;
        var (x, y) = item.GetAnchor();
        AnchorX = x;
        AnchorY = y;

        Background = CardBackground;
        BorderBrush = CardBorderBrush;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(10, 8, 10, 8);
        MaxWidth = CommandDanmakuPlacement.CardMaxWidth;
        IsHitTestVisible = false;

        Children.Add(BuildContent(item));
    }

    /// <summary>对应的互动弹幕.</summary>
    public CommandDanmakuItem Item { get; }

    /// <summary>归一化锚点横坐标；null 表示贴底.</summary>
    public double? AnchorX { get; }

    /// <summary>归一化锚点纵坐标；null 表示贴底.</summary>
    public double? AnchorY { get; }

    private static UIElement BuildContent(CommandDanmakuItem item)
    {
        var panel = new StackPanel { Spacing = 3 };

        if (GetHeader(item) is { } header)
        {
            panel.Children.Add(new TextBlock
            {
                Text = header,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentBrush,
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = item.Content,
            FontSize = 13,
            Foreground = BodyBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        foreach (var line in GetDetailLines(item))
        {
            panel.Children.Add(new TextBlock
            {
                Text = line,
                FontSize = 11,
                Foreground = SecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        return panel;
    }

    private static string? GetHeader(CommandDanmakuItem item) => item.Kind switch
    {
        CommandDanmakuKind.Up => "UP 主",
        CommandDanmakuKind.Link => "关联视频",
        CommandDanmakuKind.Attention => "关注引导",
        CommandDanmakuKind.Vote => "投票",
        CommandDanmakuKind.Grade => "评分",
        CommandDanmakuKind.Reserve => "预约",
        _ => null,
    };

    private static IEnumerable<string> GetDetailLines(CommandDanmakuItem item)
    {
        switch (item.Kind)
        {
            case CommandDanmakuKind.Link when item.Link?.Title is { Length: > 0 } title
                && !string.Equals(title, item.Content, StringComparison.Ordinal):
                yield return title;
                break;
            case CommandDanmakuKind.Vote when item.Vote is { } vote:
                foreach (var option in BuildVoteLines(vote))
                {
                    yield return option;
                }

                if (vote.ParticipantCount is { } joinCount)
                {
                    yield return $"{joinCount} 人参与";
                }

                break;
            case CommandDanmakuKind.Grade when item.Grade is { } grade:
                var score = grade.AverageScore is { } average ? $"平均 {average:0.0} 分" : null;
                var count = grade.Count is { } people ? $"{people} 人评分" : null;
                if (score is not null || count is not null)
                {
                    yield return string.Join(" · ", new[] { score, count }.Where(static part => part is not null));
                }

                break;
        }
    }

    private static IEnumerable<string> BuildVoteLines(VoteCommandPayload vote)
    {
        if (vote.Options.Count == 0)
        {
            yield break;
        }

        var total = vote.Options.Sum(static option => option.Count ?? 0);
        var shown = 0;
        foreach (var option in vote.Options)
        {
            if (shown++ >= 4)
            {
                break;
            }

            var text = option.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (total > 0 && option.Count is { } optionCount)
            {
                yield return $"· {text} {optionCount * 100.0 / total:0}%";
            }
            else
            {
                yield return $"· {text}";
            }
        }
    }
}
