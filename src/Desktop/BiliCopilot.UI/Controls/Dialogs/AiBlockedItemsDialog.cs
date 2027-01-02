// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Dialogs;

/// <summary>
/// AI 功能日志浮窗：屏蔽记录（视频/动态/文章/评论/字幕广告）与视频推荐记录（复用 <see cref="FloatingLogTableDialog"/>）.
/// </summary>
internal static class AiBlockedItemsDialogFactory
{
    private static readonly string[] FilterKinds =
    [
        "全部",
        AiBlockedLogService.KindVideo,
        AiBlockedLogService.KindVideoRecommend,
        AiBlockedLogService.KindMoment,
        AiBlockedLogService.KindArticle,
        AiBlockedLogService.KindComment,
        AiBlockedLogService.KindSubtitleAd,
    ];

    public static ContentDialog Create(XamlRoot xamlRoot)
        => new FloatingLogTableDialog(
            xamlRoot,
            new FloatingLogTableOptions(
                Title: "AI 功能日志",
                FilterKinds: FilterKinds,
                ContentHeader: "标题 / 内容",
                AuthorHeader: "作者",
                DetailHeader: "屏蔽原因 / 推荐理由 / 置信度",
                SearchPlaceholder: "搜索标题 / 作者 / 原因 / 关键词",
                EmptyText: "暂无记录\n开启 AI 视频屏蔽、搜索关键词推荐、评论过滤或 AI 字幕广告跳过后，命中与分析记录会自动保存在这里。",
                LoadRows: static kind => AiBlockedLogService.GetAll(kind)
                    .Select(static item =>
                    {
                        var detail = item.Confidence > 0d
                            ? $"{item.Reason}（置信度 {item.Confidence * 100d:0}%）"
                            : item.Reason;
                        return new FloatingLogTableRow(
                            BadgeText: item.Kind,
                            BadgeColor: GetBadgeColor(item.Kind),
                            Title: item.Title,
                            Subtitle: string.IsNullOrEmpty(item.Id) ? null : $"ID: {item.Id}",
                            CoverUrl: null,
                            Author: item.Author,
                            Detail: detail,
                            DetailTooltip: detail,
                            TimestampUnix: item.BlockedAtUnix,
                            Url: item.Url,
                            SearchBlob: $"{item.Title} {item.Author} {item.Reason} {item.Id}");
                    })
                    .ToList(),
                ClearRows: AiBlockedLogService.Clear));

    private static readonly string[] QualityFilterKinds =
    [
        "全部",
        QualityUnlockHistoryService.FilterSuccess,
        QualityUnlockHistoryService.FilterFailure,
    ];

    public static ContentDialog CreateQualityUnlockHistory(XamlRoot xamlRoot)
        => new FloatingLogTableDialog(
            xamlRoot,
            new FloatingLogTableOptions(
                Title: "画质解锁历史日志",
                FilterKinds: QualityFilterKinds,
                ContentHeader: "视频 / BV 号",
                AuthorHeader: "UP 主",
                DetailHeader: "解锁结果 / 失败原因",
                SearchPlaceholder: "搜索标题 / UP 主 / BV 号 / 原因",
                EmptyText: "暂无画质解锁记录\n播放视频或番剧并触发画质解锁后，无论成功或失败都会记录在这里。",
                LoadRows: static kind => QualityUnlockHistoryService.GetAll(kind)
                    .Select(static item =>
                    {
                        var targetText = QualityUnlockHistoryService.FormatQuality(item.RequestedQuality);
                        var detail = item.Success
                            ? $"目标 {targetText} → {QualityUnlockHistoryService.FormatQuality(item.UnlockedQuality)}"
                              + (string.IsNullOrEmpty(item.Server) ? string.Empty : $" · {item.Server}")
                            : $"目标 {targetText} · {(string.IsNullOrEmpty(item.FailureReason) ? "解锁失败" : item.FailureReason)}";
                        var tooltip = detail + (string.IsNullOrEmpty(item.Diagnostic) ? string.Empty : $"\n诊断：{item.Diagnostic}");
                        var badge = (item.IsPgc, item.Success) switch
                        {
                            (true, true) => "番剧成功",
                            (true, false) => "番剧失败",
                            (false, true) => "成功",
                            _ => "失败",
                        };
                        var color = item.Success
                            ? Color.FromArgb(255, 16, 124, 65)
                            : Color.FromArgb(255, 196, 43, 28);
                        return new FloatingLogTableRow(
                            BadgeText: badge,
                            BadgeColor: color,
                            Title: item.Title,
                            Subtitle: string.IsNullOrEmpty(item.Bvid) ? null : item.Bvid,
                            CoverUrl: item.CoverUrl,
                            Author: item.Author,
                            Detail: detail,
                            DetailTooltip: tooltip,
                            TimestampUnix: item.TimestampUnix,
                            Url: item.Url,
                            SearchBlob: $"{item.Title} {item.Author} {item.Bvid} {item.Server} {item.FailureReason} {item.Diagnostic}");
                    })
                    .ToList(),
                ClearRows: QualityUnlockHistoryService.Clear,
                ExportAsync: QualityUnlockHistoryService.ExportReportAsync,
                BackfillAsync: static () => QualityUnlockHistoryService.BackfillMissingEntriesAsync()));

    private static readonly string[] InterestFeedbackFilterKinds =
    [
        AiInterestRecommendationService.FeedbackFilterAll,
        AiInterestRecommendationService.FeedbackFilterInterested,
        AiInterestRecommendationService.FeedbackFilterNotInterested,
        AiInterestRecommendationService.FeedbackFilterWatchRatio,
        AiInterestRecommendationService.FeedbackFilterManual,
        AiInterestRecommendationService.FeedbackFilterOther,
    ];

    public static ContentDialog CreateInterestFeedback(XamlRoot xamlRoot)
        => new FloatingLogTableDialog(
            xamlRoot,
            new FloatingLogTableOptions(
                Title: "兴趣反馈日志",
                FilterKinds: InterestFeedbackFilterKinds,
                ContentHeader: "视频 / 判定方式",
                AuthorHeader: "UP 主",
                DetailHeader: "判断原因 / 内容特征",
                SearchPlaceholder: "搜索标题 / UP 主 / 原因 / ID / 来源",
                EmptyText: "暂无兴趣反馈记录\n右键点击视频选择「感兴趣 / 不感兴趣」，或开启按实际观看时长反馈后，判定结果与原因会显示在这里。",
                LoadRows: static kind => AiInterestRecommendationService.GetFeedback(kind)
                    .Select(static item =>
                    {
                        var originLabel = AiInterestRecommendationService.GetFeedbackOriginLabel(item.Origin);
                        var displayTitle = string.IsNullOrWhiteSpace(item.Title) ? $"视频 {item.Id}" : item.Title;
                        var detail = !string.IsNullOrWhiteSpace(item.Analysis)
                            ? item.Analysis
                            : (string.IsNullOrWhiteSpace(item.Context) ? originLabel : item.Context);
                        var tooltipParts = new List<string> { $"判定来源：{originLabel}" };
                        if (!string.IsNullOrWhiteSpace(item.Analysis))
                        {
                            tooltipParts.Add($"内容特征：{item.Analysis}");
                        }

                        if (!string.IsNullOrWhiteSpace(item.Context))
                        {
                            tooltipParts.Add($"判断依据：{item.Context}");
                        }

                        var id = item.Id;
                        var action = item.Interested
                            ? new FloatingLogRowAction(
                                Label: "删除",
                                BackgroundColor: Color.FromArgb(255, 196, 43, 28),
                                ConfirmTitle: "确认删除该兴趣反馈？",
                                ConfirmMessage: $"将删除「{displayTitle}」的感兴趣判定（{originLabel}），该视频不再作为正面偏好样本。",
                                ConfirmButtonText: "确认删除",
                                OnConfirmed: () => AiInterestRecommendationService.RemoveFeedback(id),
                                Icon: Symbol.Delete)
                            : new FloatingLogRowAction(
                                Label: "洗白",
                                BackgroundColor: Color.FromArgb(255, 16, 124, 65),
                                ConfirmTitle: "确认洗白该视频？",
                                ConfirmMessage: $"将移除「{displayTitle}」的不感兴趣判定（{originLabel}），该视频将被洗白并恢复正常推荐与过滤判断。",
                                ConfirmButtonText: "确认洗白",
                                OnConfirmed: () => AiInterestRecommendationService.RemoveFeedback(id),
                                Icon: Symbol.Undo);

                        return new FloatingLogTableRow(
                            BadgeText: item.Interested ? "感兴趣" : "不感兴趣",
                            BadgeColor: item.Interested
                                ? Color.FromArgb(255, 16, 124, 65)
                                : Color.FromArgb(255, 196, 43, 28),
                            Title: displayTitle,
                            Subtitle: $"ID: {item.Id} · {originLabel}",
                            CoverUrl: null,
                            Author: item.Author,
                            Detail: detail,
                            DetailTooltip: string.Join("\n", tooltipParts),
                            TimestampUnix: item.RecordedAtUnix,
                            Url: AiBlockedLogService.BuildVideoUrl(item.Id),
                            SearchBlob: $"{displayTitle} {item.Author} {item.Id} {originLabel} {item.Analysis} {item.Context}",
                            RowAction: action);
                    })
                    .ToList(),
                ClearRows: AiInterestRecommendationService.ClearFeedback,
                ShowActionColumn: true));

    private static Color GetBadgeColor(string kind) => kind switch
    {
        AiBlockedLogService.KindVideo => Color.FromArgb(255, 0, 120, 212),
        AiBlockedLogService.KindVideoRecommend => Color.FromArgb(255, 200, 60, 120),
        AiBlockedLogService.KindMoment => Color.FromArgb(255, 16, 137, 118),
        AiBlockedLogService.KindArticle => Color.FromArgb(255, 198, 105, 0),
        AiBlockedLogService.KindComment => Color.FromArgb(255, 135, 100, 184),
        AiBlockedLogService.KindSubtitleAd => Color.FromArgb(255, 0, 150, 136),
        _ => Color.FromArgb(255, 96, 96, 96),
    };
}
