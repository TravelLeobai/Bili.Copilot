// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 流行视频页面视图模型.
/// </summary>
public sealed partial class PopularPageViewModel
{
    private async Task LoadRecommendVideosAsync()
    {
        try
        {
            var (videos, nextOffset) = await _service.GetRecommendVideoListAsync(_recommendOffset);
            _recommendOffset = nextOffset;
            if (videos is not null && Services.AiVideoFilterService.IsEnabled)
            {
                videos = await Services.AiVideoFilterService.FilterAsync(videos, _logger);
            }

            TryAddVideos(videos, VideoCardStyle.Recommend);
            ScheduleInterestRerank();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试加载推荐视频时出错.");
        }
    }

    private async Task LoadHotVideosAsync()
    {
        try
        {
            var (videos, nextOffset) = await _service.GetHotVideoListAsync(_hotOffset);
            _hotOffset = nextOffset;
            TryAddVideos(videos, VideoCardStyle.Hot);
            ScheduleInterestRerank();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试加载热门视频时出错.");
        }
    }

    private async Task LoadTotalRankVideosAsync()
    {
        try
        {
            var videos = await _service.GetGlobalRankingListAsync();
            TryAddVideos(videos, VideoCardStyle.Rank);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试加载全站排行榜视频时出错.");
        }
    }

    private async Task LoadPartitionRankVideosAsync(Partition partition)
    {
        try
        {
            var videos = await _service.GetPartitionRankingListAsync(partition);
            TryAddVideos(videos, VideoCardStyle.Rank);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"尝试加载 {partition.Name} 分区排行榜视频时出错.");
        }
    }

    private async Task LoadPartitionsAsync()
    {
        IsPartitionLoading = true;

        try
        {
            var partitions = await _service.GetVideoPartitionsAsync();
            if (partitions != null)
            {
                // 去除资讯分区，因为资讯分区没有排行榜.
                foreach (var item in partitions.Where(p => p.Id != "202"))
                {
                    Sections.Add(new PopularRankPartitionViewModel(item));
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "尝试加载视频分区列表时出错.");
        }

        IsPartitionLoading = false;
    }

    /// <summary>
    /// 列表先显示，再按兴趣日志异步重排；切换分区或刷新后旧结果自动作废.
    /// </summary>
    private void ScheduleInterestRerank()
    {
        if (!Services.AiInterestRecommendationService.IsEnabled || Videos.Count < 2)
        {
            return;
        }

        var snapshot = Videos
            .Select(static p => p.Data)
            .Where(static p => p?.Identifier is not null)
            .ToList();
        if (snapshot.Count < 2)
        {
            return;
        }

        var version = ++_interestRerankVersion;
        var section = SelectedSection;
        _ = RerankVideosAsync(snapshot, section, version);
    }

    private async Task RerankVideosAsync(
        IReadOnlyList<VideoInformation> snapshot,
        IPopularSectionItemViewModel section,
        int version)
    {
        try
        {
            var ordered = await Services.AiInterestRecommendationService.RerankAsync(
                snapshot,
                "popular",
                _logger).ConfigureAwait(false);
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < ordered.Count; i++)
            {
                var id = ordered[i]?.Identifier.Id;
                if (!string.IsNullOrEmpty(id))
                {
                    rank[id] = i;
                }
            }

            if (!ReferenceEquals(SelectedSection, section))
            {
                return;
            }

            this.Get<DispatcherQueue>().TryEnqueue(() =>
            {
                if (!ReferenceEquals(SelectedSection, section))
                {
                    return;
                }

                // 只有最后一次重排才调整顺序；旧的重排结果仍要把 presentation 刷到当前卡片上。
                // 否则用户一边下滑加载新一批，version 每次都被递增，前面已完成的 AI 推荐标签
                // 全部被丢弃，跑马灯就要等最后一次重排完成才会出现（表现为一直不显示）.
                if (version == _interestRerankVersion)
                {
                    var current = Videos.ToList();
                    var reordered = current
                        .Where(p => !Services.AiInterestRecommendationService.IsNotInterested(p.Data?.Identifier.Id))
                        .OrderBy(p => rank.TryGetValue(p.Data.Identifier.Id ?? string.Empty, out var index) ? index : int.MaxValue)
                        .ToList();
                    // 按目标顺序搬动现有卡片，不要 Clear/Add：Clear/Add 会让 ItemsRepeater
                    // 把复用容器按槽位重新绑定，AI 跑马灯这类挂在卡片上的覆盖层会留在原槽位，
                    // 看起来就是「边框不跟着 AI 推荐的视频走」。Move 保留每个容器与 VM 的对应关系.
                    if (!reordered.SequenceEqual(current))
                    {
                        var keep = new HashSet<VideoItemViewModel>(reordered);
                        for (var i = Videos.Count - 1; i >= 0; i--)
                        {
                            if (!keep.Contains(Videos[i]))
                            {
                                Videos.RemoveAt(i);
                            }
                        }

                        for (var targetIndex = 0; targetIndex < reordered.Count; targetIndex++)
                        {
                            var desired = reordered[targetIndex];
                            var currentIndex = Videos.IndexOf(desired);
                            if (currentIndex < 0)
                            {
                                Videos.Insert(targetIndex, desired);
                            }
                            else if (currentIndex != targetIndex)
                            {
                                Videos.Move(currentIndex, targetIndex);
                            }
                        }
                    }
                }

                // 无论这次排序是否已被更新的请求取代，都按当前 presentation 刷新现有卡片；
                // 顺序只在最新一轮调整，但 AI 推荐边框/理由不该被后续翻页请求拖住.
                foreach (var item in Videos)
                {
                    item.RefreshAiRecommendation("popular");
                }

                _logger.LogInformation("流行视频 AI 推荐状态已刷新（{Count} 条）", Videos.Count);
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "流行视频兴趣重排失败");
        }
    }

    private async Task<List<VideoItemViewModel>?> FetchSectionVideosAsync()
    {
        IReadOnlyList<VideoInformation>? videos = null;
        var style = VideoCardStyle.Recommend;
        if (SelectedSection is PopularSectionItemViewModel section)
        {
            if (section.Type == PopularSectionType.Recommend)
            {
                var (list, nextOffset) = await _service.GetRecommendVideoListAsync(_recommendOffset);
                _recommendOffset = nextOffset;
                if (list is not null && Services.AiVideoFilterService.IsEnabled)
                {
                    list = await Services.AiVideoFilterService.FilterAsync(list, _logger);
                }

                videos = list;
                style = VideoCardStyle.Recommend;
            }
            else if (section.Type == PopularSectionType.Hot)
            {
                var (list, nextOffset) = await _service.GetHotVideoListAsync(_hotOffset);
                _hotOffset = nextOffset;
                videos = list;
                style = VideoCardStyle.Hot;
            }
            else if (section.Type == PopularSectionType.Rank)
            {
                videos = await _service.GetGlobalRankingListAsync();
                style = VideoCardStyle.Rank;
            }
        }
        else if (SelectedSection is PopularRankPartitionViewModel partition)
        {
            videos = await _service.GetPartitionRankingListAsync(partition.Data);
            style = VideoCardStyle.Rank;
        }

        return videos?.Select(item => new VideoItemViewModel(item, style, openedAction: MarkVideoOpened, notInterestedAction: RemoveNotInterestedVideo, interestedAction: OnInterestedVideo)
        {
            IsLastOpened = item.Identifier.Id == _lastOpenedVideoId,
            OpenedMarkStyle = _openedMarkStyle,
        }).ToList();
    }

    private void TryAddVideos(IReadOnlyList<VideoInformation> videos, VideoCardStyle style)
    {
        if (videos is not null)
        {
            foreach (var item in videos)
            {
                Videos.Add(new VideoItemViewModel(item, style, openedAction: MarkVideoOpened, notInterestedAction: RemoveNotInterestedVideo, interestedAction: OnInterestedVideo)
                {
                    IsLastOpened = item.Identifier.Id == _lastOpenedVideoId,
                    OpenedMarkStyle = _openedMarkStyle,
                });
            }
        }
    }

    private void OnInterestedVideo(VideoItemViewModel item)
        => ScheduleInterestRerank();

    private void RemoveNotInterestedVideo(VideoItemViewModel item)
    {
        Videos.Remove(item);
        ScheduleInterestRerank();
    }
}
