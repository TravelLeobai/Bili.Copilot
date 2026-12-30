// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using BiliCopilot.UI.Forms;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media.Imaging;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.WinUIKernel.Share.Base;
using System.Text.RegularExpressions;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 表情富文本.
/// </summary>
public sealed partial class EmoteTextBlock : LayoutUserControlBase
{
    /// <summary>
    /// <see cref="MaxLines"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty MaxLinesProperty =
        DependencyProperty.Register(nameof(MaxLines), typeof(int), typeof(EmoteTextBlock), new PropertyMetadata(4));

    /// <summary>
    /// 是否允许文本溢出时显示「点击展开全文」浮层按钮（非纯文本动态关闭）.
    /// </summary>
    public static readonly DependencyProperty AllowOverflowFlyoutProperty =
        DependencyProperty.Register(nameof(AllowOverflowFlyout), typeof(bool), typeof(EmoteTextBlock), new PropertyMetadata(true, OnAllowOverflowFlyoutChanged));

    /// <summary>
    /// <see cref="Text"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.Register(nameof(Text), typeof(EmoteText), typeof(EmoteTextBlock), new PropertyMetadata(default, new PropertyChangedCallback(OnTextChanged)));

    /// <summary>
    /// 正文里的可点片段：完整 URL、裸 BV 号、裸 av 号、裸 cv 号（专栏）.
    /// <para>
    /// 前后加零宽边界（<c>[0-9A-Za-z]</c> 不算），避免把 <c>abcav123</c>、<c>BV1xx</c> 内部的片段切出来。
    /// BV 号固定 12 字符（<c>BV</c> + 10 位 base58），av/cv 后面跟数字。
    /// </para>
    /// </summary>
    private static readonly Regex LinkRegex = new(
        @"(?<url>https?://[^\s]+)|(?<![0-9A-Za-z])(?<bv>BV[0-9A-Za-z]{10})|(?<![0-9A-Za-z])(?<av>[aA][vV]\d+)|(?<![0-9A-Za-z])(?<cv>[cC][vV]\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// <see cref="LinkRegex"/> 的候选前缀集合：任何匹配都必须以这里面某个串开头
    /// （http:// / https:// / BV / a-v 四种大小写 / c-v 四种大小写）.
    /// 绝大多数评论文本没有链接/编号，ContainsAny 一次（SIMD）跳过整趟正则.
    /// </summary>
    private static readonly SearchValues<string> LinkCandidatePrefixes = SearchValues.Create(
        ["http://", "https://", "BV", "av", "aV", "Av", "AV", "cv", "cV", "Cv", "CV"],
        StringComparison.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="EmoteTextBlock"/> class.
    /// </summary>
    public EmoteTextBlock() => InitializeComponent();

    /// <summary>
    /// 最大行数.
    /// </summary>
    public int MaxLines
    {
        get => (int)GetValue(MaxLinesProperty);
        set => SetValue(MaxLinesProperty, value);
    }

    /// <summary>
    /// 是否允许文本溢出时显示全文展开浮层按钮.
    /// </summary>
    public bool AllowOverflowFlyout
    {
        get => (bool)GetValue(AllowOverflowFlyoutProperty);
        set => SetValue(AllowOverflowFlyoutProperty, value);
    }

    private static void OnAllowOverflowFlyoutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is EmoteTextBlock block)
        {
            block.CheckTextTrim();
        }
    }

    /// <summary>
    /// 输入的文本.
    /// </summary>
    public EmoteText Text
    {
        get => (EmoteText)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnControlUnloaded()
        => Gallery?.ItemsSource = default;

    /// <summary>上一次真正渲染进 RichBlock 的文本（用来挡住同内容重绑时的整段重建）。</summary>
    private EmoteText? _renderedSource;

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var instance = d as EmoteTextBlock;
        if (e.NewValue != null)
        {
            instance.InitializeContent();
        }
        else
        {
            // 文本被清空（卡片回收先解绑）：渲染缓存与浮层段落都要随之作废.
            instance._renderedSource = null;
            instance.FlyoutRichBlock?.Blocks?.Clear();
        }
    }

    private void InitializeContent()
    {
        if (RichBlock != null)
        {
            // 同一条评论重绑（点赞数变化等触发重渲染）时正文没变就别拆了重建：
            // ParseText 要跑正则切分、给每个表情建 InlineUIContainer + BitmapImage，
            // 是评论滚动/刷新热路径上实打实的开销（上游 7c71c1e 的同内容跳过）.
            if (_renderedSource is null || !IsSameRenderedText(_renderedSource, Text))
            {
                RichBlock.Blocks.Clear();
                Paragraph para = null;
                if (Text != null)
                {
                    para = ParseText();
                }

                if (para != null)
                {
                    RichBlock.Visibility = Visibility.Visible;
                    RichBlock.Blocks.Add(para);
                }
                else
                {
                    RichBlock.Visibility = Visibility.Collapsed;
                }

                // 正文换了，浮层里缓存的旧段落也要作废，下次展开按新文本重建.
                FlyoutRichBlock?.Blocks?.Clear();
                _renderedSource = Text;
                CheckTextTrim();
            }
        }

        // 画廊与富文本相互独立：只按图片列表引用判断要不要重铺，避免每次重绑都重置 ItemsSource.
        var pictures = Text?.Pictures;
        if (pictures?.Count > 0)
        {
            if (FindName("Gallery") is ItemsRepeater gallery)
            {
                if (!ReferenceEquals(gallery.ItemsSource, pictures))
                {
                    gallery.ItemsSource = pictures;
                }

                gallery.Visibility = Visibility.Visible;
            }
        }
        else if (Gallery is not null)
        {
            Gallery.ItemsSource = default;
            Gallery.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 判断两次渲染的「正文 + 表情」是否等价（图片只影响画廊，不参与富文本判定）.
    /// 表情表按引用比：内核同一条评论复用同一个字典实例；两个不同的空表也视为等价.
    /// </summary>
    private static bool IsSameRenderedText(EmoteText previous, EmoteText current)
    {
        if (ReferenceEquals(previous, current))
        {
            return true;
        }

        if (!string.Equals(previous.Text, current.Text, StringComparison.Ordinal))
        {
            return false;
        }

        var left = previous.Emotes;
        var right = current.Emotes;
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        var leftEmpty = left is null || left.Count == 0;
        var rightEmpty = right is null || right.Count == 0;
        return leftEmpty && rightEmpty;
    }

    private void OnTextTrimChanged(RichTextBlock sender, IsTextTrimmedChangedEventArgs args)
        => CheckTextTrim();

    private Paragraph? ParseText()
    {
        if (string.IsNullOrEmpty(Text.Text))
        {
            return default;
        }

        var text = Text.Text;
        var emotes = Text.Emotes;
        var para = new Paragraph();

        if (emotes != null && emotes.Count > 0)
        {
            // 有表情存在，进行处理.
            // 这条方法是虚拟化列表逐条重绑的热路径（评论 / 动态卡片 / 聊天消息）。
            // 原来用 Regex.Split("(\[.*?\])") 切：每次重绑建结果数组 + 正则匹配状态，
            // 现在直接按同样的语义（最短匹配到 ']'、不跨换行）在 span 上扫，只在物化
            // Run.Text / 查表情表时切字符串.
            var cursor = 0;
            var scan = 0;
            while (scan < text.Length)
            {
                var open = text.IndexOf('[', scan);
                if (open < 0)
                {
                    break;
                }

                var close = open + 1;
                while (close < text.Length && text[close] != ']' && text[close] != '\n')
                {
                    close++;
                }

                if (close < text.Length && text[close] == ']')
                {
                    if (open > cursor)
                    {
                        AddTextInlines(para, text[cursor..open]);
                    }

                    var content = text[open..(close + 1)];
                    _ = emotes.TryGetValue(content, out var emoji);
                    var url = emoji?.Uri;

                    // 内核返回的表情表只有常用表情，装扮表情（xxx表情包_yyy）不在里面，
                    // 这里补一层本地表情面板的兜底，面板里有的直接用它的图.
                    if (url is null && BiliCopilot.UI.Services.BiliEmoteService.TryGet(content) is { } extra
                        && !string.IsNullOrWhiteSpace(extra.Url))
                    {
                        url = new Uri(extra.Url);
                    }

                    if (url is not null)
                    {
                        var inlineCon = new InlineUIContainer();
                        var img = new Image() { Width = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, -4) };
                        var bitmap = new BitmapImage(url) { DecodePixelWidth = 40 };
                        img.Source = bitmap;
                        inlineCon.Child = img;
                        para.Inlines.Add(inlineCon);
                    }
                    else
                    {
                        para.Inlines.Add(new Run { Text = content });
                    }

                    cursor = close + 1;
                    scan = cursor;
                }
                else
                {
                    scan = open + 1;
                }
            }

            if (cursor < text.Length)
            {
                AddTextInlines(para, text[cursor..]);
            }
        }
        else
        {
            AddTextInlines(para, text);
        }

        return para;
    }

    /// <summary>
    /// 把一段纯文本切成「普通文字 + 可点链接」塞进段落.
    /// 完整 URL 原样跳转；裸 BV/av 跳视频页、裸 cv 跳专栏页（都走系统默认浏览器，
    /// 与站内其它外链一致，不在这里自己拼站内导航）.
    /// </summary>
    private static void AddTextInlines(Paragraph para, string text)
    {
        // 评论 / 动态 / 聊天文本绝大多数不含链接或 BV/av/cv 号：先用 SearchValues<string> 做前缀预筛，
        // 未命中直接整段作为一个 Run，不再进正则引擎（正则对无匹配文本也要逐字符扫 + 维护匹配状态）.
        if (text.Length == 0 || !text.AsSpan().ContainsAny(LinkCandidatePrefixes))
        {
            para.Inlines.Add(new Run { Text = text });
            return;
        }

        var cursor = 0;
        foreach (Match match in LinkRegex.Matches(text))
        {
            if (match.Index > cursor)
            {
                para.Inlines.Add(new Run { Text = text[cursor..match.Index] });
            }

            var uri = ResolveLinkUri(match);
            if (uri is null)
            {
                para.Inlines.Add(new Run { Text = match.Value });
            }
            else
            {
                // Hyperlink 只渲染自己的 Inlines，链接文字要显式放进去.
                var link = new Hyperlink { NavigateUri = uri };
                link.Inlines.Add(new Run { Text = match.Value });
                para.Inlines.Add(link);
            }

            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
        {
            para.Inlines.Add(new Run { Text = text[cursor..] });
        }
    }

    private static Uri? ResolveLinkUri(Match match)
    {
        if (match.Groups["url"].Success)
        {
            return Uri.TryCreate(match.Value, UriKind.Absolute, out var url) ? url : null;
        }

        if (match.Groups["bv"].Success)
        {
            return new Uri($"https://www.bilibili.com/video/{match.Value}");
        }

        if (match.Groups["av"].Success)
        {
            return new Uri($"https://www.bilibili.com/video/{match.Value}");
        }

        if (match.Groups["cv"].Success)
        {
            return new Uri($"https://www.bilibili.com/read/{match.Value}");
        }

        return null;
    }

    private void CheckTextTrim()
    {
        if (OverflowButton is null || RichBlock is null)
        {
            return;
        }

        OverflowButton.Visibility = AllowOverflowFlyout && RichBlock.IsTextTrimmed
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnImageTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement element || element.DataContext is not BiliImage image)
        {
            return;
        }

        // 统一复用已有的独立图片浏览窗口（GalleryWindow），不再弹出 ImageLightboxDialog 灯箱.
        var pictures = Text?.Pictures;
        var images = pictures is { Count: > 0 }
            ? pictures.Where(static item => item?.Uri is not null).ToList()
            : [image];
        if (!images.Contains(image))
        {
            var matched = images.FirstOrDefault(item => Equals(item.Uri, image.Uri));
            if (matched is not null)
            {
                image = matched;
            }
            else
            {
                images.Insert(0, image);
            }
        }

        try
        {
            new GalleryWindow(image, images).Activate();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "打开图片浏览窗口失败");
        }
    }

    private void OnOverflowFlyoutOpened(object sender, object e)
    {
        if (FlyoutRichBlock.Blocks.Count > 0)
        {
            return;
        }

        var para = ParseText();
        if (para != null)
        {
            FlyoutRichBlock.Blocks.Add(para);
        }
    }
}
