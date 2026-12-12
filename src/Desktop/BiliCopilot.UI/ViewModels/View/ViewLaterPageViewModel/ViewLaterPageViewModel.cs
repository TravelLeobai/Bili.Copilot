// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.User;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.ViewModels;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 稍后再看视图模型.
/// </summary>
public sealed partial class ViewLaterPageViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ViewLaterPageViewModel"/> class.
    /// </summary>
    public ViewLaterPageViewModel(
        IViewLaterService service,
        ILogger<ViewLaterPageViewModel> logger)
    {
        _service = service;
        _logger = logger;
    }

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (Videos.Count > 0 || IsEmpty)
        {
            return;
        }

        await LoadVideosAsync();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsEmpty = false;
        _pageNumber = 0;
        TotalCount = 0;
        Videos.Clear();
        await InitializeAsync();
    }

    [RelayCommand]
    private async Task LoadVideosAsync()
    {
        if (IsLoading || IsEmpty || (Videos.Count >= TotalCount && Videos.Count > 0))
        {
            return;
        }

        IsLoading = true;
        try
        {
            var (videos, totalCount, nextPage) = await _service.GetViewLaterSetAsync(_pageNumber);
            if (Videos.Count == 0 && (videos is null || videos.Count == 0 || totalCount == 0))
            {
                IsEmpty = true;
            }
            else
            {
                _pageNumber = nextPage;
                TotalCount = totalCount;
                foreach (var item in videos)
                {
                    if (Videos.Any(p => p.Data.Identifier.Id == item.Identifier.Id))
                    {
                        continue;
                    }

                    Videos.Add(new VideoItemViewModel(item, Models.Constants.VideoCardStyle.ViewLater, removeAction: RemoveVideo, selectionToggle: ToggleSelection)
                    {
                        // 翻页/刷新发生在新数据上时，多选态要跟着走，否则行会「点了不选中」.
                        IsSelectionMode = IsSelectionMode,
                    });
                }

                ListUpdated?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试加载稍后再看时出现异常");
        }
        finally
        {
            IsLoading = false;
            IsEmpty = Videos.Count == 0;
        }
    }

    [RelayCommand]
    private async Task ClearAllAsync()
    {
        try
        {
            await _service.CleanAsync(Richasy.BiliKernel.Models.ViewLaterCleanType.All);
            await Task.Delay(500);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清除稍后再看时出错");
        }
    }

    /// <summary>
    /// 清除已看：只删掉已经看完的那些，没看完的原样留着.
    /// <para>
    /// 「哪些算看完」由服务端的 <see cref="Richasy.BiliKernel.Models.ViewLaterCleanType.Completed"/>
    /// 判定（它读的就是观看进度），本地不另做过滤 —— 本地只能用「历史记录里有没有这条」去猜，
    /// 猜错的后果是把没看完的也删了。
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task ClearWatchedAsync()
    {
        try
        {
            await _service.CleanAsync(Richasy.BiliKernel.Models.ViewLaterCleanType.Completed);
            await Task.Delay(500);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "清除稍后再看里已观看的视频时出错");
        }
    }

    [RelayCommand]
    private void PlayAll()
    {
        var playlist = Videos.Select(p => p.Data).ToList().ConvertAll(p => new MediaSnapshot(p));
        if (playlist.Count == 0)
        {
            return;
        }

        var snapshot = new MediaSnapshot(Videos.First().Data);
        if (playlist.Count > 1)
        {
            snapshot.Playlist = playlist;
        }

        this.Get<AppViewModel>().OpenPlayerCommand.Execute(snapshot);
    }

    private void RemoveVideo(VideoItemViewModel item)
    {
        Videos.Remove(item);
        IsEmpty = Videos.Count == 0;
    }

    /// <summary>
    /// 进入 / 退出多选态.
    /// </summary>
    [RelayCommand]
    private void ToggleSelectionMode()
        => SetSelectionMode(!IsSelectionMode);

    /// <summary>
    /// 退出多选态（保留列表，只清选中）.
    /// </summary>
    [RelayCommand]
    private void CancelSelection()
        => SetSelectionMode(false);

    /// <summary>
    /// 全选当前已加载的条目.
    /// </summary>
    [RelayCommand]
    private void SelectAll()
    {
        if (!IsSelectionMode)
        {
            return;
        }

        foreach (var item in Videos)
        {
            SelectedItems.Add(item);
            item.IsSelected = true;
        }

        SelectedCount = SelectedItems.Count;
    }

    /// <summary>
    /// 切换一条的选中态。行的点击与键盘 Space 都走这里 —— 选择态只在 VM 里，
    /// 行上的 <see cref="VideoItemViewModel.IsSelected"/> 只是投影.
    /// </summary>
    /// <param name="item">目标条目.</param>
    internal void ToggleSelection(VideoItemViewModel item)
    {
        if (!IsSelectionMode || item is null)
        {
            return;
        }

        if (SelectedItems.Remove(item))
        {
            item.IsSelected = false;
        }
        else
        {
            SelectedItems.Add(item);
            item.IsSelected = true;
        }

        SelectedCount = SelectedItems.Count;
    }

    /// <summary>
    /// 批量移除：逐条调用内核的 <c>RemoveAsync</c>（一次一个 aid），
    /// 失败的条目保留选中并把失败数回报给用户；全部成功才退出多选态.
    /// </summary>
    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedItems.Count == 0)
        {
            return;
        }

        var failed = new List<VideoItemViewModel>();
        foreach (var item in SelectedItems.ToList())
        {
            try
            {
                await _service.RemoveAsync([item.Data.Identifier.Id]);
                Videos.Remove(item);
                item.IsSelected = false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "批量移除稍后再看失败：{VideoId}", item.Data.Identifier.Id);
                failed.Add(item);
            }
        }

        SelectedItems.Clear();
        foreach (var item in failed)
        {
            SelectedItems.Add(item);
            item.IsSelected = true;
        }

        SelectedCount = SelectedItems.Count;
        IsEmpty = Videos.Count == 0;

        if (failed.Count == 0)
        {
            SetSelectionMode(false);
            return;
        }

        // 失败项留在选中态，用户可以直接重试；提示沿用既有的「移除失败」文案.
        this.Get<AppViewModel>().ShowTipCommand.Execute(
            (ResourceToolkit.GetLocalizedString(StringNames.FailedToRemoveVideoFromViewLater), InfoType.Error));
    }

    /// <summary>
    /// 批量播放：从选中集合里列表位置最靠前的一条起播，其余塞进播放列表.
    /// <para>
    /// 起播点沿用现有「播放全部」的语义（列表顺序第一条），不额外排序：服务端返回的顺序
    /// 就是用户在列表里看到的顺序，擅自按时间重排反而不符合直觉.
    /// </para>
    /// </summary>
    [RelayCommand]
    private void PlaySelected()
    {
        var ordered = Videos.Where(SelectedItems.Contains).ToList();
        if (ordered.Count == 0)
        {
            return;
        }

        var playlist = ordered.ConvertAll(p => new MediaSnapshot(p.Data));
        var snapshot = new MediaSnapshot(ordered[0].Data);
        if (playlist.Count > 1)
        {
            snapshot.Playlist = playlist;
        }

        this.Get<AppViewModel>().OpenPlayerCommand.Execute(snapshot);
        SetSelectionMode(false);
    }

    private void SetSelectionMode(bool value)
    {
        if (IsSelectionMode == value)
        {
            return;
        }

        IsSelectionMode = value;
        if (value)
        {
            foreach (var item in Videos)
            {
                item.IsSelectionMode = true;
            }

            return;
        }

        foreach (var item in Videos)
        {
            item.IsSelected = false;
            item.IsSelectionMode = false;
        }

        SelectedItems.Clear();
        SelectedCount = 0;
    }
}
