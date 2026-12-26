// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.ViewModels.Core;
using Richasy.WinUIKernel.Share.Base;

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

    /// <summary>投票交互窗口的半宽（毫秒）：卡片从出现前 2 秒起可点.</summary>
    private const int VoteWindowLeadMs = 2000;

    /// <summary>投票交互窗口的尾长（毫秒）：出现后 8 秒内可点.</summary>
    private const int VoteWindowTailMs = 8000;

    private CancellationTokenSource? _voteCts;
    private string _voteInteractiveVoteId = string.Empty;
    private string _voteAccountKey = string.Empty;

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

        CancelVoteRequest();
        _voteInteractiveVoteId = string.Empty;
        _commandDanmakus = [];
        _activeCommandDanmakus.Clear();
        _commandDanmakuLoadedKey = string.Empty;
        if (CommandDanmakuLayer is { } commandLayer)
        {
            commandLayer.VideoConnector = viewModel?.Connector as VideoConnectorViewModel;
            commandLayer.Danmaku = viewModel?.Danmaku;
            commandLayer.SetItems(_activeCommandDanmakus);
        }

        if (viewModel?.Danmaku is not { } danmaku)
        {
            return;
        }

        _observedDanmaku = danmaku;
        danmaku.ProgressChanged += OnCommandDanmakuProgress;
        if (CommandDanmakuLayer is { } layer)
        {
            layer.VoteOptionClicked -= OnVoteOptionClicked;
            layer.VoteOptionClicked += OnVoteOptionClicked;
        }
        UpdateCommandDanmakuEnvironment();
    }

    private void OnCommandDanmakuProgress(object? sender, double position)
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

        InvalidateVotesOnAccountChange(viewModel);
        EnsureCommandDanmakuLoaded(viewModel);
        VoteService.Instance.ResetForCid(viewModel.CommandDanmakuKey);
        // 互动弹幕图层仍是整秒粒度（卡片按秒出现），这里显式截断；弹幕面板走的是毫秒时钟.
        var positionSeconds = (int)position;
        RefreshActiveCommandDanmakus(positionSeconds);
        UpdateVoteInteractionWindow(viewModel, (int)(position * 1000));
    }

    /// <summary>
    /// 投票卡片的可交互时间窗：只有播放进度落在 [progress-2s, progress+8s] 的那一张能点，
    /// 其余时间图层整层穿透（播放器的点击/双击/滚轮不受影响）。离开窗口即取消在途请求.
    /// </summary>
    private void UpdateVoteInteractionWindow(PlayerViewModel viewModel, int nowMs)
    {
        var layer = CommandDanmakuLayer;
        if (layer is null)
        {
            return;
        }

        CommandDanmakuItem? interactive = null;
        foreach (var item in _activeCommandDanmakus)
        {
            var hasVoteTarget = !string.IsNullOrEmpty(item.Vote?.VoteId) || item.Vote?.Options.Count > 0;
            if (item.Kind != CommandDanmakuKind.Vote || !hasVoteTarget)
            {
                continue;
            }

            interactive = item;
            var start = item.ProgressMs;
            if (nowMs >= start - VoteWindowLeadMs && nowMs <= start + VoteWindowTailMs)
            {
                break;
            }
        }

        var voteId = interactive?.Vote?.VoteId ?? string.Empty;
        if (!string.Equals(voteId, _voteInteractiveVoteId, StringComparison.Ordinal))
        {
            // 窗口换了（或者干脆离开窗口）：上一张的在途请求作废.
            CancelVoteRequest();
            _voteInteractiveVoteId = voteId;
        }

        layer.SetInteractive(interactive);

        // 已经投过的（本进程内）：把状态回填到卡片，别让用户再点一次.
        if (interactive?.Vote?.VoteId is { Length: > 0 } current
            && VoteService.Instance.TryGetVoted(current, out var votedOption))
        {
            layer.ApplyParticipated(current, votedOption);
        }

        _ = viewModel;
    }

    /// <summary>
    /// 账号切换后清空已投缓存：别人的票不能算在你头上.
    /// </summary>
    private void InvalidateVotesOnAccountChange(PlayerViewModel viewModel)
    {
        var key = this.Get<BiliCopilot.UI.ViewModels.Components.AccountViewModel>().MyProfile?.User?.Id ?? string.Empty;
        if (string.Equals(key, _voteAccountKey, StringComparison.Ordinal))
        {
            return;
        }

        _voteAccountKey = key;
        VoteService.Instance.ResetForAccountChange();
        CancelVoteRequest();
    }

    private void CancelVoteRequest()
    {
        try
        {
            _voteCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已经释放：忽略.
        }
        finally
        {
            _voteCts?.Dispose();
            _voteCts = null;
        }
    }

    /// <summary>
    /// 真实点击 → 提交一票。**这是唯一的提交入口**：没有任何定时器/进度回调会走到这里，
    /// 服务端每投一次都记账，自动提交等于替用户花名额.
    /// </summary>
    private async void OnVoteOptionClicked(object? sender, VoteOptionClickedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

        // 只认窗口内那一张卡片的点击（窗口外已经不允许命中，这里是第二道）.
        if (!string.Equals(e.VoteId, _voteInteractiveVoteId, StringComparison.Ordinal))
        {
            return;
        }

        CancelVoteRequest();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _voteCts = cts;
        try
        {
            var cid = viewModel.CommandDanmakuKey;
            var result = await VoteService.Instance.SubmitAsync(e.VoteId, e.OptionIndex, cid, cts.Token);
            Serilog.Log.Information(
                "互动弹幕投票：提交 vote_id={VoteId} option={Option} result={Result}",
                e.VoteId,
                e.OptionIndex,
                result.Status);

            if (result.IsParticipated)
            {
                CommandDanmakuLayer?.ApplyParticipated(e.VoteId, result.OptionIndex);
            }
            else if (!string.IsNullOrEmpty(result.Message))
            {
                this.Get<AppViewModel>().ShowTipCommand.Execute((result.Message, InfoType.Warning));
            }
        }
        catch (OperationCanceledException)
        {
            Serilog.Log.Information("互动弹幕投票：已取消 vote_id={VoteId}（播放进度离开窗口）", e.VoteId);
        }
        finally
        {
            if (ReferenceEquals(_voteCts, cts))
            {
                _voteCts = null;
            }

            cts.Dispose();
        }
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

        // 正在展开交互（如投票弹出面板打开）的卡片不能被播放进度推进时强行移除.
        foreach (var held in layer.GetHeldItems())
        {
            if (!desired.Any(item => ReferenceEquals(item, held)))
            {
                desired.Add(held);
            }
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
