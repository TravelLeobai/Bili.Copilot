// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using BiliCopilot.UI.Controls;
using BiliCopilot.UI.Controls.Comment;
using BiliCopilot.UI.Controls.Components;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.Items;
using BiliCopilot.UI.Extensions;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Richasy.BiliKernel.Models;
using Richasy.WinUIKernel.Share.Toolkits;
using static Microsoft.UI.Reactor.Factories;
using System.Collections.Frozen;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 评论面板.
/// 用 Reactor 重写评论列表与评论卡片，输入框沿用原有控件.
/// </summary>
public sealed class CommentPanel : ReactiveComponentBase
{

    // 和 XAML 版评论卡片保持一致（ControlCornerRadius = 8）
    private const double ControlCornerRadiusValue = 8d;

    /// <summary>
    /// 主评论面板真正渲染到的 <see cref="CommentMainViewModel"/> 属性白名单.
    /// <para>
    /// 原来这里是 <c>UseObservableTree(_viewModel)</c>：整树递归订阅，除本视图模型外还会订上
    /// TopItem / SelectedItem / VideoVote 等嵌套对象上的所有属性（上限 1024 个节点），
    /// 任何一条属性通知都会把整棵评论面板（头栏、投票卡片、VirtualList、输入框宿主）重跑一遍.
    /// 列表增删另有 CollectionChanged 订阅；这里只列 Render 与 updater 真正读到的标量.
    /// </para>
    /// </summary>
    private static readonly FrozenSet<string> MainProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(CommentMainViewModel.SelectedItem),
        nameof(CommentMainViewModel.Sorts),
        nameof(CommentMainViewModel.SortType),
        nameof(CommentMainViewModel.TopItem),
        nameof(CommentMainViewModel.IsLoading),
        nameof(CommentMainViewModel.IsEmpty),
        nameof(CommentMainViewModel.VideoVote),
        nameof(CommentMainViewModel.ReplyTarget),
        nameof(CommentMainViewModel.ReplyTargetVersion),
        nameof(CommentMainViewModel.ShouldFocusInput),
        nameof(CommentMainViewModel.IsReplying),
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// 楼中楼详情面板读取的 <see cref="CommentDetailViewModel"/> 属性白名单.
    /// 列表增删仍走原来的 ListUpdated + Comments.CollectionChanged 两条.
    /// </summary>
    private static readonly FrozenSet<string> DetailProperties = new HashSet<string>(StringComparer.Ordinal)
    {
        nameof(CommentDetailViewModel.IsLoading),
        nameof(CommentDetailViewModel.IsEmpty),
        nameof(CommentDetailViewModel.ReplyTarget),
        nameof(CommentDetailViewModel.IsReplying),
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly CommentMainViewModel _viewModel;
    private readonly bool _hideHeader;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommentPanel"/> class.
    /// </summary>
    /// <param name="viewModel">评论主视图模型.</param>
    /// <param name="hideHeader">是否隐藏内部顶栏（视频播放页侧栏已将排序下拉框挪到顶部 SelectorBar 行）.</param>
    public CommentPanel(CommentMainViewModel viewModel, bool hideHeader = false)
    {
        _viewModel = viewModel;
        _hideHeader = hideHeader;
    }

    /// <inheritdoc/>
    public override Element Render()
    {
        var viewModel = _viewModel;

        // 细粒度订阅替代 UseObservableTree：只认主面板真正读到的标量属性.
        UsePropertySubscription(viewModel, MainProperties);
        var (bodyFamily, smallFamily, _) = UseUiFonts();
        var (version, setVersion) = UseState(0);
        _ = version;

        // 渲染间稳定引用（UseRef，不进字段）：版本号自增与「上次已提示的回复目标版本」.
        // 持有 Ref 实例而不是组件字段，作用域跟着组件 hook cell 走，卸载后不留引用.
        var versionCounter = UseRef(0);
        var lastReplyVersion = UseRef(0);

        // 稳定回调（UseCallback）：卡片工厂/Memo 行都拿同一个委托，不随每次 Render 新生.
        var refresh = UseCallback(
            () => setVersion(++versionCounter.Current),
            setVersion,
            versionCounter);

        // 表情包（含装扮表情）资源加载交给 UseResource：它负责首次拉取、卸载/依赖变化时取消、
        // 出错不抛到渲染线程，完成后自动触发一次重渲染（替代原来的 fire-and-forget Effect + 手动 bump）.
        var emoteResource = UseResource<bool>(LoadEmotesAsync, Array.Empty<object>());
        _ = emoteResource;

        UseEffect(
            () =>
            {
                // 只留 Comments.CollectionChanged：Comments 是固定实例的 ObservableCollection
                // （`public ObservableCollection<...> Comments { get; } = new();`），加评论就是 Add，
                // 这条已经覆盖「一批评论到货」；TopItem / IsLoading / IsEmpty 这些标量由上面的
                // UseObservableTree 覆盖。原来还额外挂了 ListUpdated（每批一次），
                // 和这两条叠在一起，一批评论最多触发 3 次重渲染 —— 去掉它，留一条能覆盖 Items 的路.
                void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => setVersion(++versionCounter.Current);
                viewModel.Comments.CollectionChanged += OnCollectionChanged;
                return () => viewModel.Comments.CollectionChanged -= OnCollectionChanged;
            },
            Array.Empty<object>());

        UseEffect(
            () =>
            {
                var detail = _viewModel.SelectedItem;
                if (detail is null)
                {
                    return () => { };
                }

                void OnChanged(object? sender, EventArgs e) => setVersion(++versionCounter.Current);
                void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => setVersion(++versionCounter.Current);
                void OnDetailProperty(object? sender, PropertyChangedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.PropertyName) || DetailProperties.Contains(e.PropertyName))
                    {
                        setVersion(++versionCounter.Current);
                    }
                }

                detail.ListUpdated += OnChanged;
                detail.Comments.CollectionChanged += OnCollectionChanged;
                detail.PropertyChanged += OnDetailProperty;
                return () =>
                {
                    detail.ListUpdated -= OnChanged;
                    detail.Comments.CollectionChanged -= OnCollectionChanged;
                    detail.PropertyChanged -= OnDetailProperty;
                };
            },
            viewModel.SelectedItem);

        if (viewModel.SelectedItem is { } detail)
        {
            // 回复列表同样走 VirtualList：第一条是主评论，后面是回复
            var replyItems = new List<CommentItemViewModel> { detail.Data };
            foreach (var reply in detail.Comments)
            {
                replyItems.Add(reply);
            }

            var hasDetailStatus = detail.IsLoading || detail.IsEmpty;
            var detailRowCount = replyItems.Count + (hasDetailStatus ? 1 : 0);
            var detailStatusKey = detail.IsLoading ? "detail-status-loading" : "detail-status-empty";

            var detailList = VirtualList(
                detailRowCount,
                index =>
                {
                    // 把加载态/空态作为最后一行放进 VirtualList，保证永远排在主评论卡片下方，不重叠遮挡。
                    if (index == replyItems.Count && hasDetailStatus)
                    {
                        return detail.IsLoading
                            ? LoadingView.Create()
                                .Margin(12, 16, 12, 16)
                                .WithKey(detailStatusKey)
                            : BiliCopilot.UI.Controls.EmptyStateThemeHelper
                                .BuildReactorCard("还没有回复", "reply-empty", fontFamily: bodyFamily)
                                .Margin(12, 20, 12, 16)
                                .WithKey(detailStatusKey);
                    }

                    // 越界保护：VirtualList 的 item 数是渲染时的计数，集合在 realize 前变短时旧索引不能直接取 .
                    if (index < 0 || index >= replyItems.Count)
                    {
                        return Empty();
                    }

                    var item = replyItems[index];
                    var key = index == 0 ? "detail-main" : $"reply-{item.Data.Id}";

                    // Memo(key, factory)：VirtualList 容器回收时按 key 命中 LRU 缓存的旧元素，
                    // 跳过整张卡片的重新构建与 diff（REACTOR 文档的 keyed row cache）.
                    // 修饰符必须写在 factory 返回值上，不能挂在 Memo 外层，否则缓存失效.
                    var memoKey = $"{key}|{bodyFamily}|{smallFamily}";
                    return Memo(memoKey, () => CreateCard(item, null, false, key, refresh, bodyFamily, smallFamily)
                        .Margin(12, index == 0 ? 14 : 4, 12, 4));
                },
                index => index == replyItems.Count && hasDetailStatus
                    ? detailStatusKey
                    : index == 0 ? "detail-main"
                    : index > 0 && index < replyItems.Count ? $"reply-{replyItems[index].Data.Id}"
                    : $"reply-out-{index}",
                estimatedItemHeight: 132,
                spacing: 0,
                onVisibleRangeChanged: (_, last) =>
                {
                    // 快到底部时取下一页回复（不把末尾状态占位行算作评论）
                    var dataLast = Math.Min(last, replyItems.Count - 1);
                    if (!detail.IsLoading && dataLast >= replyItems.Count - 3)
                    {
                        detail.LoadItemsCommand.Execute(default);
                    }
                });

            var detailInput = new XamlHostElement(
                () => new CommentTextBox(),
                element =>
                {
                    var box = (CommentTextBox)element;
                    // 左右 12 = 评论卡片的 Margin(12,4,12,4)，让输入框白底和卡片外缘对齐.
                box.Margin = new Thickness(12, 0, 12, 0);
                    box.SendCommand = detail.SendReplyCommand;
                    box.ResetSelectedCommand = detail.ResetReplyTargetCommand;
                    box.ReplyTip = detail.ReplyTarget;
                    box.IsEnabled = !detail.IsReplying;
                    if (viewModel.ShouldFocusInput)
                    {
                        viewModel.ShouldFocusInput = false;
                        box.Focus(FocusState.Programmatic);
                    }
                });

            // 返回按钮改成箭头图标：文字版在窄面板里会挤掉其它元素.
            var backButton = CreateBackButton(viewModel);

            return Grid(
                columns: new[] { GridSize.Star() },
                rows: new[] { GridSize.Auto, GridSize.Star(), GridSize.Auto },
                // 左边距 12 = 评论卡片的 Margin(12,4,12,4)，让箭头左缘与卡片左缘齐平；顶部再加一点留白.
                // 下边距 7：让"返回按钮 → 第一条回复"的间距和主列表"标题 → 第一条评论"完全一致（实测都是 50px）.
                backButton.Grid(row: 0, column: 0).Margin(12, 12, 0, 7).HAlign(HorizontalAlignment.Left),
                detailList.WithKey("detail-list").Grid(row: 1, column: 0),
                detailInput.WithKey("detail-input").Grid(row: 2, column: 0))
                .Padding(0, 6, 0, 12)
                .WithKey("panel-detail");
        }


        var sorts = viewModel.Sorts ?? new List<CommentSortType>();
        var sortNames = sorts.Select(GetSortName).ToArray();
        var selectedIndex = Math.Max(sorts.IndexOf(viewModel.SortType), 0);

        var header = Grid(
            columns: new[] { GridSize.Star(), GridSize.Auto },
            rows: new[] { GridSize.Auto },
            TextBlock(viewModel.Title)
                .FontFamily(bodyFamily)
                .FontSize(16)
                .SemiBold()
                .VAlign(VerticalAlignment.Center)
                .Grid(row: 0, column: 0),
            ComboBox(
                sortNames,
                selectedIndex,
                index =>
                {
                    if (index >= 0 && index < sorts.Count)
                    {
                        viewModel.ChangeSortTypeCommand.Execute(sorts[index]);
                    }
                })
                .MinWidth(100)
                .Margin(8, 0, 0, 0)
                .Grid(row: 0, column: 1))
            .Padding(16, 2, 16, 2);

        // 置顶 + 普通评论拼成一个序列，交给 VirtualList 做真虚拟化（滚出屏幕的卡片会被回收）
        var listItems = new List<(CommentItemViewModel Data, ICommand? ShowMore)>();
        if (viewModel.TopItem is not null)
        {
            listItems.Add((viewModel.TopItem.Data, viewModel.TopItem.ShowMoreCommand));
        }

        foreach (var comment in viewModel.Comments)
        {
            listItems.Add((comment.Data, comment.ShowMoreCommand));
        }

        // key 用「位置前缀 + 评论 id」：置顶评论通常同时出现在 Comments 里，只按 id 做 key 会撞车，
        // Reactor 会把同一个元素复用给两处，第一张卡片的按钮就失效了。
        // 但带上索引又不行：插进一条新评论、或者切排序，后面所有 key 都会换成新的，整个窗口重挂
        // （滚动位置丢、头像重新解码）。前缀区分「置顶 / 普通」这两个位置，id 保证同一条评论
        // 在前后两次渲染里是同一个 key.
        string KeyOf(int index)
            => index < 0 || index >= listItems.Count ? $"c-out-{index}"
                : index == 0 && viewModel.TopItem is not null
                    ? $"top-{listItems[index].Data.Data.Id}"
                    : $"c-{listItems[index].Data.Data.Id}";

        var list = VirtualList(
            listItems.Count,
            index =>
            {
                // 越界保护（同 reply 列表）：集合在 realize 前变短时旧索引返回空元素，不抛异常.
                if (index < 0 || index >= listItems.Count)
                {
                    return Empty();
                }

                var item = listItems[index];

                // 第一张卡片的上边距 12：和顶栏上方"SelectorBar → 评论列表"那 14 的间距对齐
                // （面板顶 padding 12 + 顶栏自身 2 = 14；这边是顶栏底 padding 2 + 卡片 12）.
                // Memo(key, factory) 让滚出再滚回的卡片直接复用上次构建的元素，不重建 XAML 宿主.
                var key = KeyOf(index);
                var memoKey = $"{key}|{bodyFamily}|{smallFamily}";
                return Memo(memoKey, () => CreateCard(item.Data, item.ShowMore, true, key, refresh, bodyFamily, smallFamily)
                    .Margin(12, index == 0 ? 14 : 4, 12, 4));
            },
            KeyOf,
            estimatedItemHeight: 132,
            spacing: 0,
            onVisibleRangeChanged: (first, last) =>
            {
                // 快到底部时取下一页。IsLoading 守卫是必须的：
                // 数据回来之前每次布局都会再触发一遍，会连续发请求、把 UI 线程刷满.
                if (!viewModel.IsLoading && last >= listItems.Count - 3)
                {
                    viewModel.LoadItemsCommand.Execute(default);
                }
            });


        // 空闲时别留一个空 TextBlock：它仍占一行行高，会把第一张卡片和顶栏的间距撑大一截.
        Element status = viewModel.IsLoading
            ? LoadingView.Create()
            : viewModel.IsEmpty
                ? BiliCopilot.UI.Controls.EmptyStateThemeHelper.BuildReactorCard("还没有评论", "comment-empty", fontFamily: bodyFamily)
                : TextBlock(string.Empty).Height(0);

        var input = new XamlHostElement(
            () => new CommentTextBox(),
            element =>
            {
                var box = (CommentTextBox)element;
                // 左右 12 = 评论卡片的 Margin(12,4,12,4)，让输入框白底和卡片外缘对齐.
                box.Margin = new Thickness(12, 0, 12, 0);
                box.SendCommand = viewModel.SendReplyCommand;
                box.ResetSelectedCommand = viewModel.ResetReplyTargetCommand;
                box.ReplyTip = viewModel.ReplyTarget;
                box.IsEnabled = !viewModel.IsReplying;

                // 每次点回复按钮（版本号 +1）就把「@某人 」直接写进输入框并抢焦点：
                // 只看输入框上方的小字提示太不明显，用户会以为按钮没反应.
                if (viewModel.ReplyTargetVersion != lastReplyVersion.Current)
                {
                    lastReplyVersion.Current = viewModel.ReplyTargetVersion;
                    if (!string.IsNullOrEmpty(viewModel.ReplyTarget))
                    {
                        box.Text = $"@{viewModel.ReplyTarget} ";
                        box.Focus(FocusState.Programmatic);
                    }
                }

                if (viewModel.ShouldFocusInput)
                {
                    viewModel.ShouldFocusInput = false;
                    box.Focus(FocusState.Programmatic);
                }
            });

        // 视频自己的投票：一张独立卡片钉在评论区顶部，外观与评论卡片同一套
        // （CardBackgroundFillColorDefaultBrush + 圆角 4 + padding 12 + 左右 12 的外边距）。
        // 它不属于任何评论，所以不进 VirtualList（否则滚走了就看不到），跟着列表外层一起固定.
        Element videoVoteCard = viewModel.VideoVote is { } videoVote
            ? Border(
                new XamlHostElement(
                    () => new Controls.Comment.CommentVotePanel { MaxHeight = 420 },
                    element => ((Controls.Comment.CommentVotePanel)element).ViewModel = videoVote))
                .Background(ThemeBrush("CardBackgroundFillColorDefaultBrush"))
                .CornerRadius(4)
                .Padding(12)
                .Margin(12, 12, 12, 4)
                .WithKey("video-vote-card")
            : TextBlock(string.Empty).Height(0);

        Element headerElement = _hideHeader
            ? TextBlock(string.Empty).Height(0)
            : header.WithKey("panel-head");

        return Grid(
            columns: new[] { GridSize.Star() },
            rows: new[] { GridSize.Auto, GridSize.Auto, GridSize.Star(), GridSize.Auto },
            headerElement.Grid(row: 0, column: 0),
            videoVoteCard.Grid(row: 1, column: 0),
            list.WithKey("main-list").Grid(row: 2, column: 0),
            status.Grid(row: 2, column: 0),
            input.WithKey("main-input").Grid(row: 3, column: 0))
            .Padding(0, _hideHeader ? 0 : 12, 0, 12)
            .WithKey("panel-main");
    }

    private static string GetSortName(CommentSortType sortType)
        => sortType == CommentSortType.Time ? "最新评论" : "最热评论";

    private static Element CreateCard(CommentItemViewModel comment, ICommand? showMore, bool isMoreEnabled, string key, Action refresh, string bodyFamily, string smallFamily)
    {
        // 头像统一走 BasicCoverImage：解码 80px、磁盘缓存，加载期间自带 Shimmer.
        var avatarImage = new XamlHostElement(
            () => new ShimmerAvatar
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(20),
                DecodeWidth = 80,
                IsShimmerEnabled = true,
                Source = comment.Avatar,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            },
            element =>
            {
                var control = (ShimmerAvatar)element;
                control.Source = comment.Avatar;
            })
            .Size(40, 40)
            .AccessibilityHidden();
        var avatar = Button(
            Border(avatarImage)
                .Size(40, 40)
                .CornerRadius(20),
            () => comment.ShowUserSpaceCommand.Execute(default))
            .AutomationName(comment.UserName)
            .SubtleButton()
            .Padding(0);

        Element topBadge = comment.IsTop
            ? Border(
                TextBlock("置顶")
                    .FontFamily(smallFamily)
                    .FontSize(10)
                    .TextAlignment(TextAlignment.Center)
                    .VAlign(VerticalAlignment.Center)
                    .Foreground(ResolveBrush("AccentTextFillColorPrimaryBrush", Microsoft.UI.Colors.SkyBlue)))
                .CornerRadius(ControlCornerRadiusValue)
                .Padding(6, 1, 6, 2)
                .Margin(0, 12, 0, 0)
                .WithBorder(ThemeBrush("AccentFillColorDefaultBrush"), 1)
            : (Element)TextBlock(string.Empty);
        var nameRow = Grid(
            columns: new[] { GridSize.Star(), GridSize.Auto },
            rows: new[] { GridSize.Auto },
            TextBlock(comment.UserName)
                .FontFamily(bodyFamily)
                .FontSize(14)
                .SemiBold()
                .Grid(row: 0, column: 0),
            TextBlock(comment.RelativeTime)
                .FontFamily(smallFamily)
                .FontSize(11)
                .Opacity(0.6)
                .Margin(8, 0, 0, 0)
                .Grid(row: 0, column: 1));

        Element content = BuildCommentContent(comment.DisplayContent?.Text ?? string.Empty, bodyFamily);

        // 评论附图：数据来自 x/v2/reply 的 content.pictures（见 CommentPictureStore），
        // 内核模型里没有这个字段，所以只能按评论 id 查缓存.
        var pictures = BuildCommentPictures(comment);

        // 投票入口：正文已经剥掉了占位符，这里给一个可点开的面板。详情只在点开时拉.
        var voteEntry = BuildVoteEntry(comment);

        var likeButton = new XamlHostElement(
            () => new CommentLikeButton { VerticalAlignment = VerticalAlignment.Center },
            element => ((CommentLikeButton)element).ViewModel = comment)
            .Height(32);

        Element moreLink = isMoreEnabled && comment.ChildCount > 0 && showMore is not null
            ? HyperlinkButton(
                $"{comment.ChildCount} 条回复",
                onClick: () => showMore.Execute(default))
            : (Element)TextBlock(string.Empty);

        // 图标只有 12px，命中区太小，点在图标边缘会落到卡片上，看起来就是「点了没反应」，
        // 所以命中区放大到 36×32；命令在创建时就绑一次，避免只靠 update 赋值时漏绑.
        var replyButton = new XamlHostElement(
            () =>
            {
                var button = CreateReplyButton();
                button.Width = 36;
                button.Height = 32;
                button.Command = comment.MarkReplyTargetCommand;
                return button;
            },
            element =>
            {
                var button = (Button)element;
                button.Width = 36;
                button.Height = 32;
                button.Command = comment.MarkReplyTargetCommand;
            })
            .Width(36)
            .Height(32);

        var forwardButton = new XamlHostElement(
            () =>
            {
                var button = CreateForwardButton();
                button.Click += async (sender, _) =>
                {
                    if (sender is Button b)
                    {
                        await comment.ForwardAsync(b.XamlRoot);
                    }
                };
                return button;
            },
            _ => { })
            .Width(36)
            .Height(32);

        var actionRow = Grid(
            columns: new[] { GridSize.Auto, GridSize.Star(), GridSize.Auto, GridSize.Auto },
            rows: new[] { GridSize.Auto },
            likeButton.Grid(row: 0, column: 0).VAlign(VerticalAlignment.Center),
            moreLink.Grid(row: 0, column: 1).HAlign(HorizontalAlignment.Left).VAlign(VerticalAlignment.Center).Margin(12, 0, 0, 0),
            forwardButton.Grid(row: 0, column: 2).HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Center).Margin(0, 0, 8, 0),
            replyButton.Grid(row: 0, column: 3).HAlign(HorizontalAlignment.Right).VAlign(VerticalAlignment.Center))
            .Margin(0, 8, 0, 0);

        var body = Grid(
            columns: new[] { GridSize.Star() },
            rows: new[] { GridSize.Auto, GridSize.Auto, GridSize.Auto, GridSize.Auto, GridSize.Auto },
            nameRow.Grid(row: 0, column: 0),
            content.Grid(row: 1, column: 0).Margin(0, 6, 0, 0),
            pictures.Grid(row: 2, column: 0).Margin(0, 6, 0, 0),
            voteEntry.Grid(row: 3, column: 0).Margin(0, 6, 0, 0),
            actionRow.Grid(row: 4, column: 0));

        return Border(
            Grid(
                columns: new[] { GridSize.Auto, GridSize.Star() },
                rows: new[] { GridSize.Auto },
                VStack(0, avatar, topBadge)
                    .Grid(row: 0, column: 0)
                    .VAlign(VerticalAlignment.Top)
                    .Margin(0, 0, 12, 0),
                body.Grid(row: 0, column: 1)))
            .Background(ThemeBrush("CardBackgroundFillColorDefaultBrush"))
            .CornerRadius(4)
            .Padding(12)
            .Margin(0, 0, 0, 8)
            .WithKey(key);
    }

    /// <summary>
    /// 返回上一级：箭头图标按钮.
    /// </summary>
    private static Element CreateBackButton(CommentMainViewModel viewModel)
        => new XamlHostElement(
            () =>
            {
                var animatedIcon = new Microsoft.UI.Xaml.Controls.AnimatedIcon
                {
                    Width = 16,
                    Height = 16,
                    Source = new Microsoft.UI.Xaml.Controls.AnimatedVisuals.AnimatedBackVisualSource(),
                    FallbackIconSource = new SymbolIconSource { Symbol = Symbol.Back },
                };
                Microsoft.UI.Xaml.Controls.AnimatedIcon.SetState(animatedIcon, "Normal");

                var button = new Button
                {
                    Content = animatedIcon,
                    Width = 40,
                    Height = 40,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(8),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AnimatedIconHelper.SetTargetIcon(button, animatedIcon);
                ToolTipService.SetToolTip(button, "返回上一级");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "返回上一级");
                button.Click += (_, _) => viewModel.BackToMainCommand.Execute(default);
                return button;
            },
            _ => { })
            .HAlign(HorizontalAlignment.Left);

    private static Button CreateForwardButton()
    {
        var button = new Button
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FluentIcons.WinUI.SymbolIcon
            {
                Symbol = FluentIcons.Common.Symbol.Share,
                FontSize = 12,
            },
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(button, "转发");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, "转发");
        return button;
    }

    private static Button CreateReplyButton()    {
        var button = new Button
        {
            Style = Application.Current.Resources.TryGetValue("SmallIconButtonStyle", out var style) && style is Style buttonStyle ? buttonStyle : null,
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FluentIcons.WinUI.SymbolIcon
            {
                Symbol = FluentIcons.Common.Symbol.CommentMention,
                FontSize = 12,
            },
        };
        ToolTipService.SetToolTip(button, "回复");
        return button;
    }

    private static Brush ThemeBrush(string name)
        => ResolveBrush(name, Microsoft.UI.Colors.Transparent);

    private static Brush ResolveBrush(string name, Windows.UI.Color fallback)
    {
        if (Application.Current.Resources.TryGetValue(name, out var value) && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
    /// <summary>
    /// 拉一次表情面板；拿到之后触发重绘，把 [名字] 换成图.
    /// </summary>
    private static async Task<bool> LoadEmotesAsync(CancellationToken cancellationToken)
    {
        if (BiliEmoteService.IsReady)
        {
            return true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var cookie = GlobalDependencies.Kernel
                .Get<Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver>()
                ?.GetCookieString() ?? string.Empty;
            var logger = GlobalDependencies.Kernel.Get<Microsoft.Extensions.Logging.ILogger<CommentPanel>>();
            await BiliEmoteService.EnsureLoadedAsync(cookie, logger).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // UseResource 在卸载/依赖变化时取消：让取消保持取消语义，不记成加载失败.
            throw;
        }
        catch (Exception ex)
        {
            // 表情拉不到不影响评论正文显示（UseResource 会以 Error 状态触发一次重渲染，渲染侧仍按 IsReady 判断）.
            Microsoft.Extensions.Logging.LoggerExtensions.LogDebug(
                GlobalDependencies.Kernel.Get<Microsoft.Extensions.Logging.ILogger<CommentPanel>>(),
                ex,
                "评论表情加载失败");
            return false;
        }
    }

    /// <summary>
    /// 评论附带的投票入口：一个自建 XAML 控件（按钮 + 弹出面板），用 XamlHostElement 托管，
    /// 卡片本身的布局、行高、缩进都不动。没有投票时返回零高度占位，不多占一行.
    /// </summary>
    private static Element BuildVoteEntry(CommentItemViewModel comment)
    {
        if (comment.Vote is not { } vote)
        {
            return TextBlock(string.Empty).Height(0);
        }

        return new XamlHostElement(
            () => new CommentVoteEntryControl(),
            element => ((CommentVoteEntryControl)element).ViewModel = vote)
            .HAlign(HorizontalAlignment.Left);
    }

    /// <summary>
    /// 评论正文：有表情占位就渲染富文本，否则用普通 TextBlock.
    /// </summary>
    /// <summary>
    /// 评论附图：最多显示三张，等高排一行；没有附图时返回零高度占位，不占额外行高.
    /// 点开交给系统默认浏览器（B 站图床带防盗链，交给浏览器反而更稳）.
    /// </summary>
    /// <summary>
    /// 评论附图：直接用内核 EmoteText.Pictures（BiliImage），最多显示三张，等高一行.
    /// 圆角与评论卡片一致；点击交给已有的 GalleryWindow 看图.
    /// </summary>
    private static Element BuildCommentPictures(CommentItemViewModel comment)
    {
        var pictures = comment.Pictures;
        if (pictures.Count == 0)
        {
            return TextBlock(string.Empty).Height(0);
        }

        const double PictureHeight = 120d;
        var all = pictures.ToList();
        var shown = all.Take(3).ToList();
        var extra = all.Count - shown.Count;
        // 用 Auto 列：星号列会把有限宽度的子项居中撑开，行宽对不上卡片，看着就是一堆缝.
        var columns = Enumerable.Repeat(GridSize.Auto, shown.Count).ToArray();
        var children = new List<Element>();
        for (var i = 0; i < shown.Count; i++)
        {
            var picture = shown[i];
            var url = picture.Uri?.ToString() ?? picture.SourceUri?.ToString() ?? string.Empty;

            // 评论附图给的是 http:// 地址，打包应用里 WinUI 的图片加载对明文 http 不生效
            // （不报错，就是不画），统一升级成 https.
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                url = string.Concat("https://".AsSpan(), url.AsSpan("http://".Length));
            }
            var ratio = picture.Width > 0 && picture.Height > 0 ? picture.Width / picture.Height : 4d / 3d;
            // 单图按原始比例给宽度（120~240），多图统一 120 宽等高裁切，
            // 这样一行多张时宽高一致，不会一张大一张小.
            var width = shown.Count == 1
                ? Math.Clamp(PictureHeight * ratio, 120d, 240d)
                : PictureHeight;
            var decodeWidth = (int)Math.Max(160, width * 2);

            var badge = (i == shown.Count - 1 && extra > 0)
                ? (Element)Border(
                    TextBlock($"+{extra}")
                        .FontSize(12)
                        .VAlign(VerticalAlignment.Center)
                        .HAlign(HorizontalAlignment.Center)
                        .Set(tb => tb.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.White)))
                    .Background(new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x99, 0, 0, 0)))
                    .CornerRadius(4)
                    .Padding(6, 2, 6, 2)
                    .HAlign(HorizontalAlignment.Right)
                    .VAlign(VerticalAlignment.Bottom)
                    .Margin(0, 0, 6, 6)
                : (Element)TextBlock(string.Empty);

            // 用 ImageBrush 当 Background：Border 会把背景按圆角裁掉，图片自然跟着圆. 
            var pictureHost = new XamlHostElement(
                () => new Border
                {
                    // 尺寸必须写死：Button 的内容默认居中、不拉伸，Border 又没子元素，
                    // 不给宽高就是 0×0，ImageBrush 画了也看不见.
                    Width = width,
                    Height = PictureHeight,
                    CornerRadius = new CornerRadius(ControlCornerRadiusValue),
                },
                element =>
                {
                    var border = (Border)element;
                    try
                    {
                        // DecodePixelWidth 必须在 UriSource 之前设：先 new BitmapImage(uri)
                        // 再设解码宽度会抛异常，被 catch 吞掉后就只剩一个空白圆角框.
                        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                        if (decodeWidth > 0)
                        {
                            bitmap.DecodePixelWidth = decodeWidth;
                        }

                        bitmap.UriSource = new Uri(url);
                        border.Background = new Microsoft.UI.Xaml.Media.ImageBrush
                        {
                            ImageSource = bitmap,
                            Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                        };
                    }
                    catch (Exception ex)
                    {
                        Serilog.Log.Warning(ex, "cmpic 附图渲染失败 {Url}", url);
                    }
                });

            var cell = Button(
                Grid(
                    columns: new[] { GridSize.Star() },
                    rows: new[] { GridSize.Star() },
                    pictureHost.Grid(row: 0, column: 0),
                    badge.Grid(row: 0, column: 0))
                .Height(PictureHeight),
                () => OpenCommentGallery(picture, all))
                .Padding(0)
                .SubtleButton()
                .AutomationName("查看评论图片");

            children.Add(cell.Grid(row: 0, column: i).Width(width).Margin(i == 0 ? 0 : 6, 0, 0, 0));
        }

        return Grid(
            columns: columns,
            rows: new[] { GridSize.Auto },
            children.ToArray())
                .HAlign(HorizontalAlignment.Left);
    }

    private static void OpenCommentGallery(
        Richasy.BiliKernel.Models.Appearance.BiliImage picture,
        List<Richasy.BiliKernel.Models.Appearance.BiliImage> all)
    {
        try
        {
            new BiliCopilot.UI.Forms.GalleryWindow(picture, all).Activate();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    private static Element BuildCommentContent(string text, string bodyFamily)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('['))
        {
            return TextBlock(text).FontFamily(bodyFamily).FontSize(13).TextWrapping(TextWrapping.Wrap);
        }

        return new XamlHostElement(
            () => CreateRichText(text, bodyFamily),
            element =>
            {
                var block = (RichTextBlock)element;
                block.FontFamily = new FontFamily(bodyFamily);
                block.Blocks.Clear();
                block.Blocks.Add(BuildParagraph(text));
            });
    }

    private static RichTextBlock CreateRichText(string text, string bodyFamily)
    {
        var block = new RichTextBlock
        {
            FontFamily = new FontFamily(bodyFamily),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        };
        block.Blocks.Add(BuildParagraph(text));
        return block;
    }

    private static Paragraph BuildParagraph(string text)
    {
        var paragraph = new Paragraph();
        foreach (var (chunk, emote) in SplitEmotes(text))
        {
            if (emote is null)
            {
                paragraph.Inlines.Add(new Run { Text = chunk });
                continue;
            }

            var size = emote.Size >= 2 ? 32d : 22d;
            var image = new Image
            {
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(emote.Url)),
                Width = size,
                Height = size,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(image, emote.Token);
            paragraph.Inlines.Add(new InlineUIContainer { Child = image });
        }

        return paragraph;
    }

    /// <summary>
    /// 把正文按 [名字] 切成文本段和表情段.
    /// </summary>
    private static IEnumerable<(string Chunk, BiliEmote? Emote)> SplitEmotes(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var open = text.IndexOf('[', start);
            var close = open < 0 ? -1 : text.IndexOf(']', open + 1);
            if (open < 0 || close < 0 || close - open > 32)
            {
                yield return (text[start..], null);
                yield break;
            }

            if (open > start)
            {
                yield return (text[start..open], null);
            }

            var token = text[open..(close + 1)];
            var emote = BiliEmoteService.TryGet(token);
            if (emote is null)
            {
                yield return (token, null);
            }
            else
            {
                yield return (token, emote);
            }

            start = close + 1;
        }
    }
}












