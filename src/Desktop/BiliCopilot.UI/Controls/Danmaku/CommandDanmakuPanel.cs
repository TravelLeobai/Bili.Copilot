// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 互动弹幕图层：一个卡片对应一条互动弹幕，位置交给
/// <see cref="CommandDanmakuPlacement"/> 算（画面内、避开顶栏与控制条、卡片之间不重叠）.
/// <para>
/// 只负责摆放，不读播放器状态、不做任何视图模型调用 —— 外部把「要显示哪些卡片」和
/// 「顶栏/控制条占多高」推进来就行.
/// </para>
/// </summary>
public sealed partial class CommandDanmakuPanel : Panel
{
    private readonly List<CommandDanmakuCard> _cards = [];

    /// <summary>
    /// Gets or sets 视频信息面板的视图模型：关注/三连引导卡片复用其中的 UP 区与三连按钮.
    /// </summary>
    public VideoConnectorViewModel? VideoConnector { get; set; }

    /// <summary>
    /// Gets or sets 弹幕视图模型：评分卡需要从同时间段的普通弹幕里统计纯数字评分.
    /// </summary>
    public DanmakuRenderViewModel? Danmaku { get; set; }

    /// <summary>
    /// 用户点了某个投票选项（只由真实点击触发）.
    /// </summary>
    public event EventHandler<VoteOptionClickedEventArgs>? VoteOptionClicked;
    private double _topReserved;
    private double _bottomReserved;

    /// <summary>
    /// 更新「顶栏 / 控制条」占掉的带高（单位：像素，已含边距）.
    /// </summary>
    /// <param name="topReserved">顶栏高度.</param>
    /// <param name="bottomReserved">控制条高度.</param>
    public void SetEnvironment(double topReserved, double bottomReserved)
    {
        if (Math.Abs(topReserved - _topReserved) < 0.5 && Math.Abs(bottomReserved - _bottomReserved) < 0.5)
        {
            return;
        }

        _topReserved = topReserved;
        _bottomReserved = bottomReserved;
        InvalidateMeasure();
        InvalidateArrange();
    }

    /// <summary>
    /// 把当前该显示的卡片同步成 <paramref name="items"/>：留着的卡片不重建、不换序，
    /// 这样出现/消失各自只发生一次.
    /// </summary>
    /// <param name="items">当前该显示的互动弹幕.</param>
    public void SetItems(IReadOnlyList<CommandDanmakuItem> items)
    {
        var changed = false;

        for (var index = _cards.Count - 1; index >= 0; index--)
        {
            var card = _cards[index];
            if (!ContainsItem(items, card.Item))
            {
                card.OptionClicked -= OnCardOptionClicked;
                Children.Remove(card);
                _cards.RemoveAt(index);
                changed = true;
            }
        }

        foreach (var item in items)
        {
            if (ContainsCard(item))
            {
                continue;
            }

            var card = new CommandDanmakuCard(item, VideoConnector, Danmaku);
            card.OptionClicked += OnCardOptionClicked;
            _cards.Add(card);
            Children.Add(card);
            changed = true;
        }

        if (changed)
        {
            InvalidateMeasure();
        }
    }

    /// <summary>
    /// 打开/关闭互动卡片的命中（只有可交互卡片才吃点击，其余时间图层整层穿透）.
    /// </summary>
    /// <param name="interactiveItem">当前可交互的那条互动弹幕，null 表示仅保留常驻可交互卡片.</param>
    public void SetInteractive(CommandDanmakuItem? interactiveItem)
    {
        foreach (var card in _cards)
        {
            var alwaysInteractive = card.Item.Kind == CommandDanmakuKind.Attention
                || (card.Item.Kind == CommandDanmakuKind.Vote
                    && (!string.IsNullOrEmpty(card.Item.Vote?.VoteId) || card.Item.Vote?.Options.Count > 0));
            card.SetInteractive(alwaysInteractive
                || card.IsInteractionHeld
                || (interactiveItem is not null && ReferenceEquals(card.Item, interactiveItem)));
        }
    }

    /// <summary>
    /// 返回当前正在展开交互（例如投票弹出面板处于打开态）的互动弹幕，防止播放进度推进时被移除.
    /// </summary>
    public IReadOnlyList<CommandDanmakuItem> GetHeldItems()
    {
        List<CommandDanmakuItem>? held = null;
        foreach (var card in _cards)
        {
            if (!card.IsInteractionHeld)
            {
                continue;
            }

            held ??= [];
            held.Add(card.Item);
        }

        return held ?? [];
    }

    /// <summary>
    /// 把「已参与」回填到对应卡片（投票成功后立刻反映，不用等下一次进度刷新）.
    /// </summary>
    /// <param name="voteId">投票 id.</param>
    /// <param name="optionIndex">已投选项下标.</param>
    public void ApplyParticipated(string voteId, int optionIndex)
    {
        foreach (var card in _cards)
        {
            if (card.Item.Vote?.VoteId is { } id && string.Equals(id, voteId, StringComparison.Ordinal))
            {
                card.ApplyParticipated(optionIndex);
            }
        }
    }

    private void OnCardOptionClicked(object? sender, int optionIndex)
    {
        if (sender is not CommandDanmakuCard { Item.Vote.VoteId: { Length: > 0 } voteId } card)
        {
            return;
        }

        VoteOptionClicked?.Invoke(this, new VoteOptionClickedEventArgs(voteId, optionIndex, card.Item));
    }

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        var area = ResolveArea(availableSize);
        var width = area?.CardWidth ?? CommandDanmakuPlacement.CardMinWidth;
        foreach (var child in Children)
        {
            child.Measure(new Size(width, double.PositiveInfinity));
        }

        // 图层自己不占空间：父级给多大就叠多大，绝不参与撑开父级.
        return default;
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        var area = ResolveArea(finalSize);
        if (area is not { } usable)
        {
            foreach (var child in Children)
            {
                child.Arrange(default);
                child.Opacity = 0;
            }

            return finalSize;
        }

        var occupied = new List<Rect>(Children.Count);
        foreach (var child in Children)
        {
            if (child is not CommandDanmakuCard card)
            {
                child.Arrange(default);
                child.Opacity = 0;
                continue;
            }

            var desired = card.DesiredSize;
            var size = new Size(
                desired.Width > 0 ? desired.Width : usable.CardWidth,
                desired.Height > 0 ? desired.Height : 0);
            var rect = CommandDanmakuPlacement.Place(card.AnchorX, card.AnchorY, size, usable, occupied);
            if (rect is { } placed)
            {
                card.Arrange(placed);
                card.Opacity = 1;
                occupied.Add(placed);
            }
            else
            {
                // 这一帧摆不下：不裁剪也不挤，挪到 0 并透明，等有位置再回来.
                card.Arrange(default);
                card.Opacity = 0;
            }
        }

        return finalSize;
    }

    private CommandDanmakuArea? ResolveArea(Size host)
    {
        if (!(host.Width > 0) || !(host.Height > 0))
        {
            return null;
        }

        var picture = new Rect(0, 0, host.Width, host.Height);
        return CommandDanmakuPlacement.GetArea(host, picture, _topReserved, _bottomReserved);
    }

    private bool ContainsItem(IReadOnlyList<CommandDanmakuItem> items, CommandDanmakuItem item)
    {
        for (var index = 0; index < items.Count; index++)
        {
            if (ReferenceEquals(items[index], item))
            {
                return true;
            }
        }

        return false;
    }

    private bool ContainsCard(CommandDanmakuItem item)
    {
        for (var index = 0; index < _cards.Count; index++)
        {
            if (ReferenceEquals(_cards[index].Item, item))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 投票选项被点击的事件参数.
/// </summary>
public sealed class VoteOptionClickedEventArgs : EventArgs
{
    /// <summary>
    /// Initializes a new instance of the <see cref="VoteOptionClickedEventArgs"/> class.
    /// </summary>
    /// <param name="voteId">投票 id.</param>
    /// <param name="optionIndex">选项下标.</param>
    /// <param name="item">对应的互动弹幕.</param>
    public VoteOptionClickedEventArgs(string voteId, int optionIndex, CommandDanmakuItem item)
    {
        VoteId = voteId;
        OptionIndex = optionIndex;
        Item = item;
    }

    /// <summary>Gets 投票 id.</summary>
    public string VoteId { get; }

    /// <summary>Gets 选项下标.</summary>
    public int OptionIndex { get; }

    /// <summary>Gets 对应的互动弹幕.</summary>
    public CommandDanmakuItem Item { get; }
}
