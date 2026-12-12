// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.ViewModels.Core;

namespace BiliCopilot.UI.Controls.Core;

/// <summary>
/// 画面内互动弹幕（commandDanmaku）的宿主：把「当前该显示哪几条」算出来交给
/// <c>CommandDanmakuLayer</c>，摆放与卡片内容都在 <c>Controls/Danmaku</c> 那边.
/// <para>
/// 与普通滚动弹幕完全分离：这里不碰 <c>VideoDanmakuPanel</c> / <c>DanmakuRenderViewModel</c>
/// 的弹幕列表，只借它的播放进度当时间轴；滚动弹幕关掉时互动弹幕一并收起.
/// </para>
/// </summary>
public sealed partial class PlayerOverlay
{
    /// <summary>顶栏占用的高度（与播放器顶栏一致）.</summary>
    private const double CommandDanmakuHeaderBand = 60;

    /// <summary>底部控制条占用的高度（含缩略图条余量）.</summary>
    private const double CommandDanmakuControlBarBand = 96;

    private readonly List<CommandDanmakuItem> _activeCommandDanmakus = [];
    private IReadOnlyList<CommandDanmakuItem> _commandDanmakus = [];
    private DanmakuRenderViewModel? _observedDanmaku;
    private string _commandDanmakuLoadedKey = string.Empty;
    private bool _commandDanmakuLoading;

    /// <summary>
    /// 跟随 <paramref name="viewModel"/> 的互动弹幕；传 null 停止跟随并清空卡片.
    /// </summary>
    private void AttachCommandDanmaku(PlayerViewModel? viewModel)
    {
        if (_observedDanmaku is not null)
        {
            _observedDanmaku.ProgressChanged -= OnCommandDanmakuProgress;
            _observedDanmaku = null;
        }

        _commandDanmakus = [];
        _activeCommandDanmakus.Clear();
        _commandDanmakuLoadedKey = string.Empty;
        CommandDanmakuLayer?.SetItems(_activeCommandDanmakus);

        if (viewModel?.Danmaku is not { } danmaku)
        {
            return;
        }

        _observedDanmaku = danmaku;
        danmaku.ProgressChanged += OnCommandDanmakuProgress;
        UpdateCommandDanmakuEnvironment();
    }

    private void OnCommandDanmakuProgress(object? sender, int position)
    {
        var viewModel = ViewModel;
        if (viewModel is null || CommandDanmakuLayer is null)
        {
            return;
        }

        // 换媒体时 Danmaku 实例会换：自己补一次挂接，不依赖外部再调 Attach。
        if (viewModel.Danmaku is { } current && !ReferenceEquals(_observedDanmaku, current))
        {
            AttachCommandDanmaku(viewModel);
        }

        UpdateCommandDanmakuEnvironment();
        if (!IsCommandDanmakuVisible(viewModel))
        {
            return;
        }

        EnsureCommandDanmakuLoaded(viewModel);
        RefreshActiveCommandDanmakus(position);
    }

    /// <summary>
    /// 图层可见性：跟着「显示弹幕」开关走，并在连接中/出错时收起.
    /// </summary>
    private bool IsCommandDanmakuVisible(PlayerViewModel viewModel)
        => viewModel.Danmaku?.IsShowDanmaku == true
            && !viewModel.IsConnecting
            && string.IsNullOrEmpty(viewModel.ErrorMessage);

    private void UpdateCommandDanmakuEnvironment()
    {
        var layer = CommandDanmakuLayer;
        if (layer is null)
        {
            return;
        }

        var viewModel = ViewModel;
        var visible = viewModel is not null && IsCommandDanmakuVisible(viewModel);
        layer.Visibility = visible ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        if (!visible)
        {
            if (_activeCommandDanmakus.Count > 0)
            {
                _activeCommandDanmakus.Clear();
                layer.SetItems(_activeCommandDanmakus);
            }

            return;
        }

        // 控制条/顶栏只有显示时才占位置；卡片压在它们下面会被挡住.
        var chromeVisible = viewModel!.IsControlsVisible;
        layer.SetEnvironment(
            chromeVisible ? CommandDanmakuHeaderBand : 0,
            chromeVisible ? CommandDanmakuControlBarBand : 0);
    }

    /// <summary>
    /// 拉一次当前分 P 的互动弹幕。失败也记住这个 key，避免每帧重试（结果未知不重发）.
    /// </summary>
    private async void EnsureCommandDanmakuLoaded(PlayerViewModel viewModel)
    {
        if (_commandDanmakuLoading)
        {
            return;
        }

        var key = viewModel.CommandDanmakuKey;
        if (string.IsNullOrEmpty(key) || string.Equals(key, _commandDanmakuLoadedKey, StringComparison.Ordinal))
        {
            return;
        }

        _commandDanmakuLoading = true;
        try
        {
            var items = await viewModel.GetCommandDanmakusAsync();
            if (!string.Equals(viewModel.CommandDanmakuKey, key, StringComparison.Ordinal))
            {
                // 等待期间换片/换 P 了：这份结果作废，下一次进度回调会按新 key 重拉.
                return;
            }

            _commandDanmakus = items;
            _commandDanmakuLoadedKey = key;
        }
        catch (Exception ex)
        {
            _commandDanmakuLoadedKey = key;
            Serilog.Log.Debug(ex, "互动弹幕：加载失败（{Key}），本片不再重试", key);
        }
        finally
        {
            _commandDanmakuLoading = false;
        }
    }

    /// <summary>
    /// 按播放进度算「这一帧该显示哪些卡片」；集合没变就不碰图层（避免每帧重建）.
    /// </summary>
    private void RefreshActiveCommandDanmakus(int position)
    {
        var layer = CommandDanmakuLayer;
        if (layer is null)
        {
            return;
        }

        var nowMs = position * 1000;
        var changed = false;
        var desired = new List<CommandDanmakuItem>(_activeCommandDanmakus.Count);

        foreach (var item in _commandDanmakus)
        {
            var start = item.ProgressMs;
            if (nowMs < start || nowMs > start + item.GetDurationMs())
            {
                continue;
            }

            desired.Add(item);
        }

        if (desired.Count != _activeCommandDanmakus.Count)
        {
            changed = true;
        }
        else
        {
            for (var index = 0; index < desired.Count; index++)
            {
                if (!ReferenceEquals(desired[index], _activeCommandDanmakus[index]))
                {
                    changed = true;
                    break;
                }
            }
        }

        if (!changed)
        {
            return;
        }

        _activeCommandDanmakus.Clear();
        _activeCommandDanmakus.AddRange(desired);
        layer.SetItems(_activeCommandDanmakus);
    }
}
