// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Items;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Bili.Moment;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 综合动态分区详情视图模型.
/// </summary>
public sealed partial class ComprehensiveMomentSectionDetailViewModel : LayoutPageViewModelBase, IMomentSectionDetailViewModel
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ComprehensiveMomentSectionDetailViewModel"/> class.
    /// </summary>
    public ComprehensiveMomentSectionDetailViewModel(
        IMomentDiscoveryService service)
    {
        _service = service;
        _logger = this.Get<ILogger<VideoMomentSectionDetailViewModel>>();
    }

    /// <inheritdoc/>
    protected override string GetPageKey()
        => "ComprehensiveMoment";

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (Upers.Count > 0)
        {
            return;
        }

        IsLoading = true;
        Upers.Add(new MomentUperSectionViewModel(default));
        await LoadUpersAsync();
        IsLoading = false;
        SelectUper(Upers.First());

        Initialized?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 取消全部关注分区下尚未完成的 AI 动态过滤任务.
    /// </summary>
    public void CancelPendingFilters()
    {
        foreach (var uper in Upers)
        {
            uper.CancelPendingFilters();
        }
    }

    [RelayCommand]
    private void Refresh()
    {
        if (SelectedUper is null)
        {
            return;
        }

        if (SelectedUper.IsTotal)
        {
            if (SelectedUper.Items.Count > 0)
            {
                CancelPendingFilters();
                _ = SelectedUper.RefreshInPlaceAsync(ReconcileUpers);
                return;
            }

            CancelPendingFilters();
            Upers.Clear();
            this.Get<DispatcherQueue>().TryEnqueue(DispatcherQueuePriority.Low, async () =>
            {
                SelectedUper?.Items?.Clear();
                SelectedUper = default;
                await InitializeAsync();
            });
        }
        else
        {
            SelectedUper.RefreshCommand.Execute(default);
        }
    }

    private void ReconcileUpers(IReadOnlyList<Richasy.BiliKernel.Models.Moment.MomentProfile>? users)
    {
        if (users is null)
        {
            return;
        }

        this.Get<DispatcherQueue>().TryEnqueue(() =>
        {
            var existingByName = new Dictionary<string, MomentUperSectionViewModel>(StringComparer.Ordinal);
            foreach (var u in Upers)
            {
                if (!u.IsTotal && !string.IsNullOrEmpty(u.Name))
                {
                    existingByName.TryAdd(u.Name, u);
                }
            }

            var total = Upers.FirstOrDefault(static u => u.IsTotal) ?? new MomentUperSectionViewModel(default);
            var desired = new List<MomentUperSectionViewModel>(users.Count + 1) { total };
            foreach (var user in users)
            {
                var name = user?.User?.Name;
                if (!string.IsNullOrEmpty(name) && existingByName.TryGetValue(name, out var existing))
                {
                    existing.HasUnread = user.IsUnread;
                    desired.Add(existing);
                }
                else
                {
                    desired.Add(new MomentUperSectionViewModel(user));
                }
            }

            Toolkits.RefreshShimmerHelper.ReconcileInPlace(Upers, desired);
        });
    }

    [RelayCommand]
    private void SelectUper(MomentUperSectionViewModel item)
    {
        if (item == null)
        {
            return;
        }

        if (SelectedUper is not null && !ReferenceEquals(SelectedUper, item))
        {
            SelectedUper.CancelPendingFilters();
        }

        SelectedUper = item;
        SelectedUper.InitializeCommand.Execute(default);
    }

    private async Task LoadUpersAsync()
    {
        try
        {
            var response = await _service.GetComprehensiveMomentsAsync();
            var upers = response.Users;
            if (upers?.Count > 0)
            {
                foreach (var item in upers)
                {
                    Upers.Add(new MomentUperSectionViewModel(item));
                }
            }

            var total = Upers.First();
            total.InjectFirstPageData(response);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试获取综合动态时发生错误.");
        }
    }
}
