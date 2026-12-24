// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Comment;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Richasy.BiliKernel.Bili.Authorization;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;
using RichasyKernel;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 一张互动弹幕卡片.
/// <para>
/// 用 <see cref="Grid"/> 而不是 <see cref="Border"/>：WinUI 的 Border 是密封类型，而 Grid 自带
/// BorderBrush / BorderThickness / CornerRadius / Padding，画出来就是同一张卡片，还少一层元素.
/// </para>
/// <para>
/// 命中策略：卡片压在画面上，**默认** <see cref="UIElement.IsHitTestVisible"/> 为 false，绝不抢
/// 播放器的点击/双击/滚轮；只有投票卡片进入可交互时间窗（播放进度落在
/// [progress-2s, progress+8s]）时，由 <see cref="CommandDanmakuPanel.SetInteractive"/> 打开命中，
/// 窗口一过立刻关回去.
/// </para>
/// <para>
/// <b>投票只能由真实点击提交</b>：<see cref="OptionClicked"/> 只从选项按钮的 Click 事件抛出，
/// 这里没有定时器、没有自动触发路径。服务端每投一次都记账，自动提交等于替用户花名额.
/// </para>
/// </summary>
public sealed partial class CommandDanmakuCard : Grid
{
    // 暗色半透明：压住视频时仍能透出画面，不再用近乎实色的底挡住内容.
    private static readonly SolidColorBrush CardBackground = new(Color.FromArgb(0xA8, 0x18, 0x18, 0x1C));
    private static readonly SolidColorBrush CardBorderBrush = new(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BodyBrush = new(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush SecondaryBrush = new(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush AccentBrush = new(Color.FromArgb(0xFF, 0x00, 0xAE, 0xEC));
    private static readonly SolidColorBrush OptionBackground = new(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));

    private readonly List<Button> _optionButtons = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandDanmakuCard"/> class.
    /// </summary>
    /// <param name="item">要展示的互动弹幕.</param>
    /// <param name="videoConnector">视频信息面板的视图模型；关注/三连引导复用其控件.</param>
    public CommandDanmakuCard(CommandDanmakuItem item, VideoConnectorViewModel? videoConnector = null)
    {
        Item = item;
        VideoConnector = videoConnector;
        var (x, y) = item.GetAnchor();
        AnchorX = x;
        AnchorY = y;

        RequestedTheme = ElementTheme.Dark;
        Background = CardBackground;
        BorderBrush = CardBorderBrush;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(10, 8, 10, 8);
        MaxWidth = CommandDanmakuPlacement.CardMaxWidth;
        IsHitTestVisible = false;

        Children.Add(BuildContent(item, index => OptionClicked?.Invoke(this, index)));
    }

    /// <summary>
    /// Gets 视频信息面板的视图模型（关注、三连按钮复用）.
    /// </summary>
    public VideoConnectorViewModel? VideoConnector { get; }

    /// <summary>
    /// 选项被**真实点击**（参数是选项下标）。
    /// <para>只有选项按钮的 Click 会走到这里；本类没有任何定时/自动触发路径.</para>
    /// </summary>
    public event EventHandler<int>? OptionClicked;

    /// <summary>对应的互动弹幕.</summary>
    public CommandDanmakuItem Item { get; }

    /// <summary>归一化锚点横坐标；null 表示贴底.</summary>
    public double? AnchorX { get; }

    /// <summary>归一化锚点纵坐标；null 表示贴底.</summary>
    public double? AnchorY { get; }

    /// <summary>
    /// 打开/关闭命中：只有投票卡片在可交互时间窗内才允许吃掉鼠标，其余时间与以前一样全穿透.
    /// </summary>
    /// <param name="interactive">是否可交互.</param>
    public void SetInteractive(bool interactive)
    {
        var actionable = Item.Kind == CommandDanmakuKind.Attention
            || (Item.Kind == CommandDanmakuKind.Vote && !string.IsNullOrEmpty(Item.Vote?.VoteId))
            || (Item.Kind == CommandDanmakuKind.Grade && !string.IsNullOrEmpty(Item.Grade?.GradeId));
        var target = interactive && actionable;
        if (IsHitTestVisible == target)
        {
            return;
        }

        IsHitTestVisible = target;
        Opacity = target ? 1d : 0.92d;
        BorderBrush = target ? AccentBrush : CardBorderBrush;
    }

    /// <summary>
    /// 回填「已参与」：把投过的选项标出来，其余选项禁用（投票是一次性的）.
    /// </summary>
    /// <param name="optionIndex">已投的选项下标.</param>
    public void ApplyParticipated(int optionIndex)
    {
        foreach (var button in _optionButtons)
        {
            if (button.Tag is not VoteOptionTag tag)
            {
                continue;
            }

            button.IsEnabled = tag.Index == optionIndex;
            button.Background = tag.Index == optionIndex ? AccentBrush : OptionBackground;
        }
    }

    private UIElement BuildContent(CommandDanmakuItem item, Action<int> onOptionClick)
    {
        var panel = new StackPanel { Spacing = 6 };

        if (item.Kind == CommandDanmakuKind.Attention)
        {
            BuildAttentionGuide(panel, item);
            return panel;
        }

        if (item.Kind == CommandDanmakuKind.Vote)
        {
            BuildVoteGuide(panel, item);
            return panel;
        }

        if (item.Kind == CommandDanmakuKind.Grade)
        {
            BuildGradeGuide(panel, item);
            return panel;
        }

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

        // 投票：选项做成可点的按钮（窗口内才可点），票数/占比直接排在按钮右侧.
        if (item.Kind == CommandDanmakuKind.Vote && item.Vote is { Options.Count: > 0 } vote)
        {
            BuildVoteOptions(panel, vote, onOptionClick);
            return panel;
        }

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

    private void BuildVoteOptions(StackPanel panel, VoteCommandPayload vote, Action<int> onOptionClick)
    {
        var total = vote.Options.Sum(static option => option.Count ?? 0);
        var shown = 0;
        foreach (var option in vote.Options)
        {
            if (shown++ >= 4)
            {
                break;
            }

            var index = option.Index ?? (shown - 1);
            var text = option.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var percent = total > 0 && option.Count is { } count ? count * 100.0 / total : (double?)null;
            var button = new Button
            {
                Tag = new VoteOptionTag(index, text),
                Background = OptionBackground,
                BorderBrush = CardBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 4, 8, 4),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = BuildOptionContent(text, percent),
            };

            // 只有真实点击进得来；这里不挂任何自动化入口.
            button.Click += (_, _) => onOptionClick(index);
            _optionButtons.Add(button);
            panel.Children.Add(button);
        }

        var summary = vote.ParticipantCount is { } people && people > 0
            ? $"{people} 人参与"
            : total > 0 ? $"共 {total} 票" : "还没有人投票";
        if (vote.MyVote is { } my && my >= 0)
        {
            summary += " · 你已投票";
            ApplyParticipated(my);
        }

        panel.Children.Add(new TextBlock
        {
            Text = summary,
            FontSize = 11,
            Foreground = SecondaryBrush,
            Margin = new Thickness(0, 2, 0, 0),
        });
    }

    private static UIElement BuildOptionContent(string text, double? percent)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = BodyBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        grid.Children.Add(label);

        if (percent is { } value)
        {
            var badge = new TextBlock
            {
                Text = $"{value:0}%",
                FontSize = 11,
                Foreground = SecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(badge, 1);
            grid.Children.Add(badge);
        }

        return grid;
    }

    private void BuildAttentionGuide(StackPanel panel, CommandDanmakuItem item)
    {
        if (VideoConnector is null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = item.Content,
                FontSize = 13,
                Foreground = BodyBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
            });
            return;
        }

        var type = item.Attention?.AttentionType ?? 0;
        if (type is 0 or 2)
        {
            panel.Children.Add(new FollowGuideControl { ViewModel = VideoConnector });
        }

        if (type is 1 or 2)
        {
            if (panel.Children.Count > 0)
            {
                panel.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 2, 0, 2),
                    Background = CardBorderBrush,
                });
            }

            panel.Children.Add(new TripleGuideControl { ViewModel = VideoConnector });
        }

        if (panel.Children.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = item.Content,
                FontSize = 13,
                Foreground = BodyBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
            });
        }
    }

    private void BuildVoteGuide(StackPanel panel, CommandDanmakuItem item)
    {
        var vote = item.Vote;
        var voteId = vote?.VoteId;
        if (string.IsNullOrWhiteSpace(voteId))
        {
            panel.Children.Add(new TextBlock
            {
                Text = item.Content,
                FontSize = 13,
                Foreground = BodyBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
            });
            return;
        }

        var title = !string.IsNullOrWhiteSpace(vote?.Question) ? vote!.Question! : item.Content;
        panel.Children.Add(new CommentVoteEntryControl
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            ViewModel = new CommentVoteViewModel(
                new CommentVoteRef(voteId!, title, vote?.ParticipantCount),
                CommentVoteService.Default,
                GetCookie),
        });
    }

    private void BuildGradeGuide(StackPanel panel, CommandDanmakuItem item)
    {
        panel.Children.Add(new TextBlock
        {
            Text = "评分",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = AccentBrush,
        });

        var grade = item.Grade;
        panel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(grade?.Message) ? item.Content : grade!.Message!,
            FontSize = 13,
            Foreground = BodyBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 4,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var summary = new TextBlock
        {
            FontSize = 11,
            Foreground = SecondaryBrush,
        };
        UpdateGradeSummary(summary, grade?.AverageScore, grade?.Count);
        panel.Children.Add(summary);

        if (grade?.MyScore is > 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"你已评分：{grade.MyScore} 分",
                FontSize = 11,
                Foreground = SecondaryBrush,
            });
            return;
        }

        var gradeId = grade?.GradeId;
        if (string.IsNullOrWhiteSpace(gradeId))
        {
            return;
        }

        var button = new Button
        {
            Content = "参与评分",
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 5, 12, 5),
            CornerRadius = new CornerRadius(6),
            Background = OptionBackground,
            BorderBrush = CardBorderBrush,
            BorderThickness = new Thickness(1),
            Foreground = BodyBrush,
        };
        button.Flyout = BuildGradeFlyout(item, gradeId!, summary);
        panel.Children.Add(button);
    }

    private Flyout BuildGradeFlyout(CommandDanmakuItem item, string gradeId, TextBlock cardSummary)
    {
        var panel = new StackPanel { Spacing = 10, MinWidth = 280 };
        panel.Children.Add(new TextBlock
        {
            Text = "给这条内容打个分",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        });
        var (gradePie, updateGradePie) = BuildGradePie();
        panel.Children.Add(gradePie);
        var summary = new TextBlock
        {
            FontSize = 12,
            Foreground = SecondaryBrush,
        };
        UpdateGradeSummary(summary, item.Grade?.AverageScore, item.Grade?.Count);
        updateGradePie(item.Grade?.AverageScore ?? 0);
        panel.Children.Add(summary);
        var status = new TextBlock
        {
            FontSize = 12,
            Foreground = SecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
        };
        var buttons = new List<Button>();
        var scoreRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var score in new[] { 2, 4, 6, 8, 10 })
        {
            var scoreButton = new Button
            {
                Content = $"{score} 分",
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(6),
                Background = OptionBackground,
                BorderBrush = CardBorderBrush,
                BorderThickness = new Thickness(1),
                Foreground = BodyBrush,
            };
            scoreButton.Click += async (_, _) =>
            {
                var aid = VideoConnector?.AvId;
                var cid = item.Oid;
                if (string.IsNullOrWhiteSpace(aid) || string.IsNullOrWhiteSpace(cid))
                {
                    status.Text = "没有取到视频信息，暂时不能评分。";
                    return;
                }

                foreach (var candidate in buttons)
                {
                    candidate.IsEnabled = false;
                }

                status.Text = "正在提交评分…";
                try
                {
                    var result = await CommandGradeService.Default.SubmitAsync(
                        aid,
                        cid,
                        item.ProgressMs,
                        gradeId,
                        score,
                        GetCookie());
                    if (!result.Success)
                    {
                        status.Text = result.Message ?? "评分没有提交成功。";
                        foreach (var candidate in buttons)
                        {
                            candidate.IsEnabled = true;
                        }

                        return;
                    }

                    var info = await CommandGradeService.Default.GetInfoAsync(gradeId);
                    if (info is not null)
                    {
                        UpdateGradeSummary(summary, info.TotalScore, info.Count);
                        UpdateGradeSummary(cardSummary, info.TotalScore, info.Count);
                        updateGradePie(info.TotalScore);
                    }
                    else
                    {
                        UpdateGradeSummary(summary, item.Grade?.AverageScore, item.Grade?.Count);
                    }

                    status.Text = $"已评分：{score} 分";
                }
                catch (Exception ex)
                {
                    status.Text = $"评分失败：{ex.Message}";
                    foreach (var candidate in buttons)
                    {
                        candidate.IsEnabled = true;
                    }
                }
            };
            buttons.Add(scoreButton);
            scoreRow.Children.Add(scoreButton);
        }

        panel.Children.Add(scoreRow);
        panel.Children.Add(status);
        return new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            ShouldConstrainToRootBounds = false,
            Content = panel,
        };
    }

    private static (Grid Host, Action<double> Update) BuildGradePie()
    {
        var slice = new XamlPath
        {
            Width = 120,
            Height = 120,
            Fill = AccentBrush,
        };
        var host = new Grid
        {
            Width = 120,
            Height = 120,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        host.Children.Add(new Ellipse
        {
            Width = 120,
            Height = 120,
            Fill = OptionBackground,
        });
        host.Children.Add(slice);
        host.Children.Add(new Ellipse
        {
            Width = 68,
            Height = 68,
            Fill = CardBackground,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var centerScore = new TextBlock
        {
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Foreground = BodyBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -6, 0, 0),
        };
        var centerLabel = new TextBlock
        {
            FontSize = 11,
            Foreground = SecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 26, 0, 0),
        };
        host.Children.Add(centerScore);
        host.Children.Add(centerLabel);

        void Update(double average)
        {
            var fraction = Math.Clamp(average / 10d, 0d, 1d);
            slice.Data = fraction <= 0d
                ? null
                : fraction >= 0.999d
                    ? new EllipseGeometry { Center = new Point(60, 60), RadiusX = 60, RadiusY = 60 }
                    : CreatePieGeometry(fraction);
            centerScore.Text = average > 0d ? average.ToString("0.0") : "--";
            centerLabel.Text = "分";
        }

        Update(0);
        return (host, Update);
    }

    private static Geometry CreatePieGeometry(double fraction)
    {
        var angle = ((fraction * 360d) - 90d) * Math.PI / 180d;
        var figure = new PathFigure
        {
            StartPoint = new Point(60, 60),
            IsClosed = true,
        };
        figure.Segments.Add(new LineSegment { Point = new Point(60, 0) });
        figure.Segments.Add(new ArcSegment
        {
            Point = new Point(60 + (60 * Math.Cos(angle)), 60 + (60 * Math.Sin(angle))),
            Size = new Size(60, 60),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = fraction > 0.5d,
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static void UpdateGradeSummary(TextBlock block, double? average, long? count)
    {
        if (average is { } value && count is > 0)
        {
            block.Text = $"平均 {value:0.0} 分 · {count} 人评分";
        }
        else if (count is > 0)
        {
            block.Text = $"{count} 人评分";
        }
        else
        {
            block.Text = "还没有人评分";
        }
    }

    private static string GetCookie()
        => BiliCopilot.UI.GlobalDependencies.Kernel is { } kernel
            ? kernel.Get<IBiliCookiesResolver>()?.GetCookieString() ?? string.Empty
            : string.Empty;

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

    /// <summary>选项按钮的附加信息：下标 + 文本（回填与重建按钮时用）.</summary>
    private sealed record VoteOptionTag(int Index, string Text);
}
