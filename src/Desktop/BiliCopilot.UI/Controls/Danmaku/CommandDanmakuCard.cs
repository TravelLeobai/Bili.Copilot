// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Globalization;
using BiliCopilot.UI.Controls.Comment;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.Services.Kernel;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using Richasy.BiliKernel.Models.Media;
using Microsoft.UI.Dispatching;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Models.Danmaku;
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
    private static readonly SolidColorBrush GradeCardBackground = new(Color.FromArgb(0xE0, 0x18, 0x18, 0x1A));
    private static readonly Color ScoreRed = Color.FromArgb(0xFF, 0xB0, 0x0C, 0x14);
    private static readonly Color ScoreYellow = Color.FromArgb(0xFF, 0xD6, 0xA1, 0x00);
    private static readonly Color ScoreGreen = Color.FromArgb(0xFF, 0x00, 0xCE, 0x7A);
    private static readonly SolidColorBrush CardBorderBrush = new(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BodyBrush = new(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush SecondaryBrush = new(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush AccentBrush = new(Color.FromArgb(0xFF, 0x00, 0xAE, 0xEC));
    private static readonly SolidColorBrush OptionBackground = new(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));

    /// <summary>
    /// 卡片左上角标题色：优先用系统强调色对应的主题资源，取不到时回退到固定青色.
    /// </summary>
    private static Brush HeaderAccentBrush
    {
        get
        {
            if (Application.Current?.Resources is { } resources
                && resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var value)
                && value is Brush brush)
            {
                return brush;
            }

            return AccentBrush;
        }
    }

    private readonly List<Button> _optionButtons = [];

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandDanmakuCard"/> class.
    /// </summary>
    /// <param name="item">要展示的互动弹幕.</param>
    /// <param name="videoConnector">视频信息面板的视图模型；关注/三连引导复用其控件.</param>
    /// <param name="danmaku">弹幕视图模型；评分卡用它统计同时间段的纯数字弹幕.</param>
    public CommandDanmakuCard(CommandDanmakuItem item, VideoConnectorViewModel? videoConnector = null, DanmakuRenderViewModel? danmaku = null)
    {
        Item = item;
        VideoConnector = videoConnector;
        Danmaku = danmaku;
        var (x, y) = item.GetAnchor();
        AnchorX = x;
        AnchorY = y;

        RequestedTheme = ElementTheme.Dark;
        Background = item.Kind is CommandDanmakuKind.Grade or CommandDanmakuKind.Vote
            ? GradeCardBackground
            : CardBackground;
        BorderBrush = null;
        BorderThickness = new Thickness(0);
        CornerRadius = new CornerRadius(8);
        Padding = item.Kind == CommandDanmakuKind.Attention
            ? new Thickness(10, 8, 10, 14)
            : new Thickness(10, 8, 10, 8);
        MaxWidth = CommandDanmakuPlacement.CardMaxWidth;
        IsHitTestVisible = false;

        if (item.Kind == CommandDanmakuKind.Link)
        {
            // 关联视频直接复用视频信息面板的 PlayerRecommendVideoCardStyle：
            // 左封面 + 右信息（UP / 标题 / 播放量 / 弹幕数），不再画成一坨纯文字.
            Background = null;
            Padding = new Thickness(0);
            CornerRadius = new CornerRadius(0);
            var host = new ContentControl
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Content = BuildLinkPlaceholder(item),
            };
            Children.Add(host);
            _ = LoadRelatedVideoCardAsync(item, host);
            return;
        }

        Children.Add(BuildContent(item, index => OptionClicked?.Invoke(this, index)));
    }

    /// <summary>
    /// Gets 视频信息面板的视图模型（关注、三连按钮复用）.
    /// </summary>
    public VideoConnectorViewModel? VideoConnector { get; }

    /// <summary>
    /// Gets 弹幕视图模型（评分卡统计同时段纯数字弹幕）.
    /// </summary>
    public DanmakuRenderViewModel? Danmaku { get; }

    /// <summary>
    /// 选项被**真实点击**（参数是选项下标）。
    /// <para>只有选项按钮的 Click 会走到这里；本类没有任何定时/自动触发路径.</para>
    /// </summary>
    public event EventHandler<int>? OptionClicked;

    /// <summary>
    /// 卡片进入或退出「正在展开交互」状态（如投票弹出面板打开），用于防止播放进度推进时收起卡片.
    /// </summary>
    public event EventHandler<bool>? InteractionHoldChanged;

    /// <summary>Gets a value indicating whether 卡片当前是否处于展开交互保持状态.</summary>
    public bool IsInteractionHeld { get; private set; }

    /// <summary>对应的互动弹幕.</summary>
    public CommandDanmakuItem Item { get; }

    /// <summary>归一化锚点横坐标；null 表示贴底.</summary>
    public double? AnchorX { get; }

    /// <summary>归一化锚点纵坐标；null 表示贴底.</summary>
    public double? AnchorY { get; }

    /// <summary>
    /// 打开/关闭命中：只有可交互卡片在窗口内才允许吃掉鼠标，其余时间与以前一样全穿透.
    /// </summary>
    /// <param name="interactive">是否可交互.</param>
    public void SetInteractive(bool interactive)
    {
        var actionable = Item.Kind == CommandDanmakuKind.Attention
            || (Item.Kind == CommandDanmakuKind.Vote
                && (!string.IsNullOrEmpty(Item.Vote?.VoteId) || Item.Vote?.Options.Count > 0));
        var target = (interactive && actionable) || IsInteractionHeld;
        if (IsHitTestVisible == target)
        {
            return;
        }

        IsHitTestVisible = target;
        Opacity = target ? 1d : 0.92d;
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

    private static UIElement BuildLinkPlaceholder(CommandDanmakuItem item)
    {
        var link = item.Link;
        var title = !string.IsNullOrWhiteSpace(link?.Title) ? link!.Title! : item.Content;
        var root = new Grid
        {
            Height = 104,
            Background = CardBackground,
            CornerRadius = new CornerRadius(8),
            ColumnSpacing = 0,
        };
        // 与 PlayerRecommendVideoCardStyle 保持完全一致的布局度量（左 148 封面 + 右 3 行信息），
        // 避免详情加载完成后从「图标+关联视频」跳变到视频卡片布局.
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var coverHost = new Grid
        {
            Margin = new Thickness(6),
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        var coverBg = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)),
        };
        coverHost.Children.Add(coverBg);
        var durationBadge = new Border
        {
            Margin = new Thickness(2),
            Padding = new Thickness(4, 2, 4, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0x00, 0x00, 0x00)),
            Child = new TextBlock
            {
                Text = "--:--",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
            },
        };
        coverHost.Children.Add(durationBadge);
        root.Children.Add(coverHost);

        var info = new Grid
        {
            Padding = new Thickness(12, 4, 12, 8),
            VerticalAlignment = VerticalAlignment.Stretch,
            RowSpacing = 6,
        };
        info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        info.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var authorPlaceholder = new TextBlock
        {
            Text = !string.IsNullOrWhiteSpace(link?.Bvid) ? link!.Bvid! : "加载中…",
            FontSize = 12,
            Foreground = SecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        Grid.SetRow(authorPlaceholder, 0);
        info.Children.Add(authorPlaceholder);

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 14,
            Foreground = BodyBrush,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetRow(titleText, 1);
        info.Children.Add(titleText);

        var statsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        statsRow.Children.Add(new TextBlock
        {
            Text = "▷ --",
            FontSize = 12,
            Foreground = SecondaryBrush,
            MaxLines = 1,
        });
        statsRow.Children.Add(new TextBlock
        {
            Text = "≡ --",
            FontSize = 12,
            Foreground = SecondaryBrush,
            MaxLines = 1,
        });
        Grid.SetRow(statsRow, 2);
        info.Children.Add(statsRow);

        Grid.SetColumn(info, 1);
        root.Children.Add(info);
        return root;
    }

    private async Task LoadRelatedVideoCardAsync(CommandDanmakuItem item, ContentControl host)
    {
        try
        {
            var link = item.Link;
            if (link is null
                || string.IsNullOrWhiteSpace(link.Aid)
                || !long.TryParse(link.Aid, out var aid)
                || aid <= 0)
            {
                return;
            }

            var cookie = GetCookie();
            var result = await Task.Run(() =>
            {
                var ok = RustKernelBridge.TryGetVideoDetail(cookie, aid, out var view, out var err);
                return (ok, view, err);
            });

            if (!result.ok || result.view is null)
            {
                Serilog.Log.Information(
                    "关联视频卡：详情获取失败 aid={Aid} bvid={Bvid} 原因={Reason}",
                    aid,
                    link.Bvid,
                    result.err);
                return;
            }

            var information = result.view.Information;
            DispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    if (Application.Current.Resources.TryGetValue("PlayerRecommendVideoCardStyle", out var styleObject)
                        && styleObject is Style style)
                    {
                        var vm = new VideoItemViewModel(information, VideoCardStyle.PlayerRecommend);
                        host.Content = new VideoCardControl
                        {
                            Style = style,
                            ViewModel = vm,
                            IsHitTestVisible = false,
                        };
                    }
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "关联视频卡：应用视频卡片样式失败 aid={Aid}", aid);
                }
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "关联视频卡：加载详情异常 aid={Aid}", item.Link?.Aid);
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
            if (!string.IsNullOrWhiteSpace(item.Vote?.VoteId))
            {
                BuildVoteGuide(panel, item);
                return panel;
            }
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
                Foreground = HeaderAccentBrush,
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
        // 投票互动弹幕直接复用评论投票面板：标题、单选/多选、饼图、票数占比和真实提交都在里面.
        // 不再套一层 CommentVoteEntryControl 的按钮 + Flyout，弹出态会和弹幕时间窗打架.
        var votePanel = new CommentVotePanel
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MaxWidth = 360,
            MaxHeight = 420,
            RequestedTheme = ElementTheme.Dark,
            ViewModel = new CommentVoteViewModel(
                new CommentVoteRef(voteId!, title, vote?.ParticipantCount),
                CommentVoteService.Default,
                GetCookie),
        };
        votePanel.PointerEntered += (_, _) => SetInteractionHeld(true);
        votePanel.PointerExited += (_, _) => SetInteractionHeld(false);
        panel.Children.Add(votePanel);
    }

    private void SetInteractionHeld(bool held)
    {
        if (IsInteractionHeld == held)
        {
            return;
        }

        IsInteractionHeld = held;
        SetInteractive(true);
        InteractionHoldChanged?.Invoke(this, held);
    }

    private void BuildGradeGuide(StackPanel panel, CommandDanmakuItem item)
    {
        var grade = item.Grade;
        // B 站评分接口按 10 分制返回，这里统一换算成 5 分制展示与分段.
        var target = Math.Clamp((grade?.AverageScore ?? 0d) / 2d, 0d, 5d);
        var count = grade?.Count ?? 0;

        panel.Children.Add(new TextBlock
        {
            Text = "评分",
            FontSize = 11,
            CharacterSpacing = 100,
            Foreground = SecondaryBrush,
            Margin = new Thickness(0, 0, 0, 6),
        });

        var body = new Grid { ColumnSpacing = 12 };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var textPanel = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        textPanel.Children.Add(new TextBlock
        {
            Text = GetMetacriticVerdict(target),
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Foreground = BodyBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        textPanel.Children.Add(new TextBlock
        {
            Text = count > 0 ? $"基于 {count} 人评分" : "暂无评分",
            FontSize = 12,
            Foreground = SecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(textPanel);

        var scoreBrush = new SolidColorBrush(ScoreRed);
        var currentScoreText = "0.0";
        CanvasTextFormat? scoreFormat = null;
        var scoreCanvas = new CanvasControl
        {
            Width = 78,
            Height = 78,
            ClearColor = Microsoft.UI.Colors.Transparent,
        };
        scoreCanvas.Draw += (_, args) =>
        {
            if (scoreFormat is null)
            {
                // Bricolage Grotesque 打包可变字体：name[16] = "Bricolage Grotesque"，
                // 命名实例全是 opsz=14/wdth=100，必须通过 IDWriteTextFormat3 显式写入 opsz=96/wdth=75/wght=800.
                scoreFormat = new CanvasTextFormat
                {
                    FontFamily = "ms-appx:///Assets/Fonts/BricolageGrotesque-VF.ttf#Bricolage Grotesque",
                    FontSize = 46f,
                    FontWeight = new Windows.UI.Text.FontWeight { Weight = 800 },
                    FontStretch = Windows.UI.Text.FontStretch.Condensed,
                    HorizontalAlignment = CanvasHorizontalAlignment.Center,
                    VerticalAlignment = CanvasVerticalAlignment.Center,
                    WordWrapping = CanvasWordWrapping.NoWrap,
                };
                Toolkits.DirectWriteOpsz.TrySetExactFontAxes(scoreFormat, weight: 800f, widthValue: 75f, opszValue: 96f);
            }

            args.DrawingSession.DrawText(
                currentScoreText,
                new System.Numerics.Vector2(39f, 40f),
                Microsoft.UI.Colors.White,
                scoreFormat);
        };
        scoreCanvas.Unloaded += (_, _) =>
        {
            scoreFormat?.Dispose();
            scoreFormat = null;
        };
        var scoreBox = new Border
        {
            Width = 78,
            Height = 78,
            CornerRadius = new CornerRadius(10),
            Background = scoreBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = scoreCanvas,
        };
        Grid.SetColumn(scoreBox, 1);
        body.Children.Add(scoreBox);
        panel.Children.Add(body);

        var distribution = GetGradeDistribution(item, target);
        var highShare = distribution.High;
        var mediumShare = distribution.Medium;
        var lowShare = distribution.Low;
        var greenSegment = new DevWinUI.MeterSegment
        {
            Label = "好评",
            Value = 0,
            Fill = new SolidColorBrush(ScoreGreen),
        };
        var yellowSegment = new DevWinUI.MeterSegment
        {
            Label = "中评",
            Value = 0,
            Fill = new SolidColorBrush(ScoreYellow),
        };
        var redSegment = new DevWinUI.MeterSegment
        {
            Label = "差评",
            Value = 0,
            Fill = new SolidColorBrush(ScoreRed),
        };
        var bar = new DevWinUI.SegmentedMeter
        {
            Minimum = 0d,
            Maximum = 1d,
            BarThickness = 6d,
            Gap = 4d,
            ShowLegend = false,
            ShowValue = false,
            Animated = false,
            Margin = new Thickness(0, 10, 0, 0),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        bar.Segments.Add(greenSegment);
        bar.Segments.Add(yellowSegment);
        bar.Segments.Add(redSegment);
        panel.Children.Add(bar);

        var lastValue = 0d;
        void UpdateBar(double value)
        {
            var scale = Math.Clamp(value / 5d, 0d, 1d);
            greenSegment.Value = highShare > 0.001d ? highShare * scale : 0d;
            yellowSegment.Value = mediumShare > 0.001d ? mediumShare * scale : 0d;
            redSegment.Value = lowShare > 0.001d ? lowShare * scale : 0d;
        }

        void ApplyDistribution(double high, double medium, double low)
        {
            highShare = high;
            mediumShare = medium;
            lowShare = low;
            UpdateBar(lastValue);
        }

        void Apply(double value)
        {
            var clamped = Math.Clamp(value, 0d, 5d);
            lastValue = clamped;
            currentScoreText = clamped.ToString("0.0", CultureInfo.InvariantCulture);
            scoreBrush.Color = GetMetacriticColor(clamped);
            scoreCanvas.Invalidate();
            UpdateBar(clamped);
        }

        Apply(0);
        if (!distribution.HasNumeric)
        {
            _ = LoadGradeDistributionAsync(item, ApplyDistribution);
        }
        if (target <= 0d)
        {
            return;
        }

        var timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        var started = Stopwatch.GetTimestamp();
        timer.Tick += (_, _) =>
        {
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var progress = Math.Clamp(elapsed / 1100d, 0d, 1d);
            var eased = 1d - Math.Pow(1d - progress, 3d);
            Apply(target * eased);
            if (progress >= 1d)
            {
                timer.Stop();
            }
        };
        Unloaded += (_, _) => timer.Stop();
        timer.Start();
    }

    private static string GetMetacriticVerdict(double score)
    {
        var scaled = score * 20d;
        return scaled >= 81d ? "普遍赞誉"
            : scaled >= 61d ? "普遍好评"
            : scaled >= 40d ? "褒贬不一"
            : scaled >= 20d ? "普遍差评"
            : "差评如潮";
    }

    private static Color GetMetacriticColor(double score)
    {
        if (score <= 2d)
        {
            return ScoreRed;
        }

        if (score <= 3.5d)
        {
            return LerpColor(ScoreRed, ScoreYellow, (score - 2d) / 1.5d);
        }

        if (score <= 4.5d)
        {
            return LerpColor(ScoreYellow, ScoreGreen, (score - 3.5d) / 1d);
        }

        return ScoreGreen;
    }

    private (double High, double Medium, double Low, bool HasNumeric) GetGradeDistribution(CommandDanmakuItem item, double fallbackScore)
    {
        var window = GetGradeWindow(item);
        var danmakus = Danmaku?.GetCachedDanmakus();
        var counts = danmakus is { Count: > 0 }
            ? CountNumericDanmaku(danmakus, window.StartMs, window.EndMs)
            : (High: 0, Medium: 0, Low: 0);
        var total = counts.High + counts.Medium + counts.Low;
        if (total > 0)
        {
            return ((double)counts.High / total, (double)counts.Medium / total, (double)counts.Low / total, true);
        }

        var estimated = EstimateGradeDistribution(fallbackScore);
        return (estimated.High, estimated.Medium, estimated.Low, false);
    }

    private async Task LoadGradeDistributionAsync(CommandDanmakuItem item, Action<double, double, double> apply)
    {
        var aid = VideoConnector?.AvId;
        var cid = item.Oid;
        if (string.IsNullOrWhiteSpace(aid) || string.IsNullOrWhiteSpace(cid))
        {
            return;
        }

        var window = GetGradeWindow(item);
        var high = 0;
        var medium = 0;
        var low = 0;
        try
        {
            for (var segment = window.FirstSegment; segment <= window.LastSegment; segment++)
            {
                var danmakus = await DanmakuSegmentNativeLoader.TryGetAsync(
                    aid,
                    cid,
                    segment,
                    GetCookie(),
                    CancellationToken.None);
                if (danmakus is null)
                {
                    continue;
                }

                var counts = CountNumericDanmaku(danmakus, window.StartMs, window.EndMs);
                high += counts.High;
                medium += counts.Medium;
                low += counts.Low;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "评分弹幕：抓取同时间段弹幕统计分段失败");
            return;
        }

        var total = high + medium + low;
        if (total <= 0 || !IsLoaded)
        {
            return;
        }

        apply((double)high / total, (double)medium / total, (double)low / total);
    }

    private static (double StartMs, double EndMs, int FirstSegment, int LastSegment) GetGradeWindow(CommandDanmakuItem item)
    {
        var startMs = item.ProgressMs;
        var durationMs = item.Grade?.DurationMs is > 0 ? item.Grade.DurationMs.Value : 5000;
        // 评分弹幕出现前后各留 3 秒：纯数字评分弹幕常在评分提示出现前后几百毫秒内发出.
        var windowStartMs = Math.Max(0, startMs - 3000);
        var windowEndMs = startMs + Math.Max(1000, durationMs) + 3000;
        var firstSegment = ((int)(windowStartMs / 360000d)) + 1;
        var lastSegment = ((int)(windowEndMs / 360000d)) + 1;
        return (windowStartMs, windowEndMs, firstSegment, Math.Max(firstSegment, lastSegment));
    }

    private static (int High, int Medium, int Low) CountNumericDanmaku(
        IEnumerable<DanmakuInformation> danmakus,
        double startMs,
        double endMs)
    {
        var high = 0;
        var medium = 0;
        var low = 0;
        foreach (var danmaku in danmakus)
        {
            var timeMs = danmaku.StartPosition * 1000d;
            if (timeMs < startMs || timeMs > endMs)
            {
                continue;
            }

            var text = danmaku.Content?.Trim();
            if (string.IsNullOrEmpty(text)
                || !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var score)
                || score < 0
                || score > 10)
            {
                continue;
            }

            // 5 分制直接取 0-5；兼容历史 10 分制纯数字弹幕，大于 5 时折半.
            var score5 = score > 5 ? score / 2d : score;
            if (score5 > 5d)
            {
                continue;
            }

            if (score5 >= 4d)
            {
                high++;
            }
            else if (score5 >= 2d)
            {
                medium++;
            }
            else
            {
                low++;
            }
        }

        return (high, medium, low);
    }

    private static (double High, double Medium, double Low) EstimateGradeDistribution(double score)
    {
        var high = Math.Clamp((score - 2d) / 3d, 0d, 1d);
        var low = Math.Clamp((3d - score) / 3d, 0d, 1d);
        var medium = Math.Clamp(1d - high - low, 0d, 1d);
        var total = high + medium + low;
        return total <= 0d ? (0d, 0d, 1d) : (high / total, medium / total, low / total);
    }

    private static Color LerpColor(Color from, Color to, double amount)
    {
        var t = Math.Clamp(amount, 0d, 1d);
        return Color.FromArgb(
            0xFF,
            (byte)Math.Round(from.R + ((to.R - from.R) * t)),
            (byte)Math.Round(from.G + ((to.G - from.G) * t)),
            (byte)Math.Round(from.B + ((to.B - from.B) * t)));
    }

    private static Brush CreateGradeGradient()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0),
        };
        brush.GradientStops.Add(new GradientStop { Color = ScoreGreen, Offset = 0d });
        brush.GradientStops.Add(new GradientStop { Color = ScoreYellow, Offset = 0.45d });
        brush.GradientStops.Add(new GradientStop { Color = ScoreRed, Offset = 1d });
        return brush;
    }

    private static (Grid Host, Action<double> Update) BuildGradePie()
    {
        var slice = new XamlPath
        {
            Width = 84,
            Height = 84,
            Fill = AccentBrush,
        };
        var host = new Grid
        {
            Width = 84,
            Height = 84,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        host.Children.Add(new Ellipse
        {
            Width = 84,
            Height = 84,
            Fill = OptionBackground,
        });
        host.Children.Add(slice);
        host.Children.Add(new Ellipse
        {
            Width = 48,
            Height = 48,
            Fill = CardBackground,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var centerScore = new TextBlock
        {
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Foreground = BodyBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, -4, 0, 0),
        };
        var centerLabel = new TextBlock
        {
            FontSize = 11,
            Foreground = SecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 18, 0, 0),
        };
        host.Children.Add(centerScore);
        host.Children.Add(centerLabel);

        void Update(double average)
        {
            var fraction = Math.Clamp(average / 10d, 0d, 1d);
            slice.Data = fraction <= 0d
                ? null
                : fraction >= 0.999d
                    ? new EllipseGeometry { Center = new Point(42, 42), RadiusX = 42, RadiusY = 42 }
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
            StartPoint = new Point(42, 42),
            IsClosed = true,
        };
        figure.Segments.Add(new LineSegment { Point = new Point(42, 0) });
        figure.Segments.Add(new ArcSegment
        {
            Point = new Point(42 + (42 * Math.Cos(angle)), 42 + (42 * Math.Sin(angle))),
            Size = new Size(42, 42),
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
