// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Danmaku;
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
public sealed class CommandDanmakuPanel : Panel
{
    private readonly List<CommandDanmakuCard> _cards = [];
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

            var card = new CommandDanmakuCard(item);
            _cards.Add(card);
            Children.Add(card);
            changed = true;
        }

        if (changed)
        {
            InvalidateMeasure();
        }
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
