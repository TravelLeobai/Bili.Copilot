// Copyright (c) Bili Copilot. All rights reserved.

using System.Text;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 把散落在各服务里的用户偏好数据汇总成 AI 推荐/搜索提示词可用的上下文：
/// AI 用户画像、手动筛选规则（描述、标题/UP 主黑白名单）、近期屏蔽记录.
/// </summary>
internal static class AiRecommendationContextService
{
    /// <summary>
    /// 手动筛选/过滤规则摘要；这些是用户显式设置的偏好，优先于模型从历史行为做的推测.
    /// </summary>
    public static string BuildManualFilterSummary()
    {
        var description = CompactLines(AiVideoFilterService.Description, 400);
        var titleBlack = CompactLines(AiVideoFilterService.TitleBlacklist, 400);
        var titleWhite = CompactLines(AiVideoFilterService.TitleWhitelist, 400);
        var upBlack = CompactLines(AiVideoFilterService.UpBlacklist, 400);
        var upWhite = CompactLines(AiVideoFilterService.UpWhitelist, 400);
        if (description.Length == 0 && titleBlack.Length == 0 && titleWhite.Length == 0
            && upBlack.Length == 0 && upWhite.Length == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.AppendLine("【用户手动筛选规则（显式设置，优先级高于历史推测；黑名单/不喜欢的描述必须作为强负面倾向，白名单/喜欢的描述作为正面倾向）】");
        if (description.Length > 0)
        {
            builder.Append("自定义过滤描述：").AppendLine(description);
        }

        if (titleBlack.Length > 0)
        {
            builder.Append("标题黑名单：").AppendLine(titleBlack);
        }

        if (titleWhite.Length > 0)
        {
            builder.Append("标题白名单：").AppendLine(titleWhite);
        }

        if (upBlack.Length > 0)
        {
            builder.Append("UP 主黑名单：").AppendLine(upBlack);
        }

        if (upWhite.Length > 0)
        {
            builder.Append("UP 主白名单：").AppendLine(upWhite);
        }

        builder.AppendLine();
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// 提取 AI 用户画像的总结、判断维度与近期修正记录；画像尚未生成时只输出已有修正记录.
    /// </summary>
    public static string BuildUserProfileSummary(int maxTraits = 8, int maxCorrections = 6)
    {
        var snapshot = AiUserProfileService.GetSnapshot();
        if (snapshot.GeneratedAtUnix <= 0 && snapshot.Corrections.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.AppendLine("【AI 用户画像（由历史全部信号归纳，仅作参考；明确的手动规则和单条正负反馈优先）】");
        if (snapshot.GeneratedAtUnix > 0)
        {
            if (!string.IsNullOrWhiteSpace(snapshot.Summary))
            {
                builder.Append("总体画像：").AppendLine(Compact(snapshot.Summary, 300));
            }

            foreach (var trait in snapshot.Traits.Take(Math.Clamp(maxTraits, 1, 16)))
            {
                builder.Append("- ").Append(Compact(trait.Dimension, 30)).Append("：")
                    .Append(Compact(trait.Judgment, 140));
                if (trait.Confidence > 0d)
                {
                    builder.Append("（置信度 ").Append((trait.Confidence * 100d).ToString("F0")).Append("%）");
                }

                if (!string.IsNullOrWhiteSpace(trait.Evidence))
                {
                    builder.Append(" 依据：").Append(Compact(trait.Evidence, 120));
                }

                builder.AppendLine();
            }
        }

        var corrections = snapshot.Corrections
            .Where(static c => !string.Equals(c.Source, "画像更新", StringComparison.Ordinal))
            .Take(Math.Clamp(maxCorrections, 0, 20))
            .ToList();
        if (corrections.Count > 0)
        {
            builder.AppendLine("近期偏好修正：");
            foreach (var correction in corrections)
            {
                builder.Append("- [").Append(Compact(correction.Source, 20)).Append("] ")
                    .AppendLine(Compact(correction.Summary, 160));
            }
        }

        builder.AppendLine();
        return builder.ToString().TrimEnd();
    }

    /// <summary>
    /// 近期被 AI 或手动规则屏蔽的视频摘要；搜索关键词低匹配的屏蔽带有“搜索「”前缀，
    /// 属于关键词检索场景的临时判断，不当作全局内容偏好.
    /// </summary>
    public static string BuildBlockedHistorySummary(int maxCount = 10)
    {
        var items = AiBlockedLogService.GetAll(AiBlockedLogService.KindVideo)
            .Where(static p => !p.Reason.StartsWith("搜索「", StringComparison.Ordinal))
            .Take(Math.Clamp(maxCount, 1, 30))
            .ToList();
        if (items.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        builder.AppendLine("【近期屏蔽记录（AI 过滤或手动规则判定不喜欢/无关的内容；推荐时降低同类内容的优先级，避免重复出现）】");
        foreach (var item in items)
        {
            builder.Append("- ").Append(Compact(item.Title, 80));
            if (!string.IsNullOrWhiteSpace(item.Author))
            {
                builder.Append("（UP 主：").Append(Compact(item.Author, 30)).Append('）');
            }

            builder.Append(" 原因：").Append(Compact(item.Reason, 80));
            if (item.Confidence > 0d)
            {
                builder.Append("（置信度 ").Append((item.Confidence * 100d).ToString("F0")).Append("%）");
            }

            builder.AppendLine();
        }

        builder.AppendLine();
        return builder.ToString().TrimEnd();
    }

    private static string Compact(string? value, int limit)
    {
        var text = (value ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return text.Length <= limit ? text : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
    }

    private static string CompactLines(string? value, int limit)
    {
        var lines = (value ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => line.Length > 0);
        var text = string.Join("；", lines);
        return text.Length <= limit ? text : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)];
    }
}
