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
