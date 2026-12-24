// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Danmaku;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 互动弹幕（commandDanmaku）的种类.
/// <para>
/// 值域对照 B 站 <c>DmViewReply.commandDms</c> 里 <c>CommandDm.command</c> 的字符串，
/// 与上游 BiliFluent <c>CommandDanmakuKind</c> 一致；认不出的原样收成 <see cref="Unknown"/>，
/// 不猜语义（渲染层对 Unknown 直接不显示）.
/// </para>
/// </summary>
public enum CommandDanmakuKind
{
    /// <summary>认不出的 command.</summary>
    Unknown,

    /// <summary>#UP#：UP 主头像/引导.</summary>
    Up,

    /// <summary>#LINK#：关联视频卡片.</summary>
    Link,

    /// <summary>#ATTENTION#：关注 / 三连引导.</summary>
    Attention,

    /// <summary>#VOTE#：投票卡片.</summary>
    Vote,

    /// <summary>#GRADE#：评分卡片.</summary>
    Grade,

    /// <summary>#RESERVE#：预约卡片（负载未公开，只保留原文）.</summary>
    Reserve,
}

/// <summary>
/// 一条互动弹幕.
/// </summary>
public sealed class CommandDanmakuItem
{
    /// <summary>弹幕 id（服务端 idstr，缺省时用数字 id）.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>视频 oid（UGC 为 aid）.</summary>
    public string Oid { get; init; } = string.Empty;

    /// <summary>发送者 mid（0 表示没给）.</summary>
    public string? SenderId { get; init; }

    /// <summary>种类.</summary>
    public CommandDanmakuKind Kind { get; init; }

    /// <summary>原始 command 字符串.</summary>
    public string Command { get; init; } = string.Empty;

    /// <summary>卡片正文.</summary>
    public string Content { get; init; } = string.Empty;

    /// <summary>出现时间（毫秒）.</summary>
    public int ProgressMs { get; init; }

    /// <summary>原始 extra 负载（排障用，未解析时保留）.</summary>
    public string? ExtraRaw { get; init; }

    /// <summary>#UP# 负载.</summary>
    public UpCommandPayload? Up { get; init; }

    /// <summary>#LINK# 负载.</summary>
    public LinkCommandPayload? Link { get; init; }

    /// <summary>#ATTENTION# 负载.</summary>
    public AttentionCommandPayload? Attention { get; init; }

    /// <summary>#VOTE# 负载.</summary>
    public VoteCommandPayload? Vote { get; init; }

    /// <summary>#GRADE# 负载.</summary>
    public GradeCommandPayload? Grade { get; init; }

    /// <summary>
    /// 卡片停留时长（毫秒）：优先取负载里的 duration，其次按种类给默认值.
    /// </summary>
    public int GetDurationMs()
    {
        var declared = Kind switch
        {
            CommandDanmakuKind.Attention => Attention?.DurationMs,
            CommandDanmakuKind.Vote => Vote?.DurationMs,
            CommandDanmakuKind.Grade => Grade?.DurationMs,
            _ => null,
        };

        if (declared is { } value && value > 0)
        {
            // 评分卡要做数字/颜色/进度条动画，且要留够阅读时间，最少展示 8 秒.
            return Kind == CommandDanmakuKind.Grade ? Math.Max(value, 8000) : value;
        }

        return Kind switch
        {
            CommandDanmakuKind.Link => 8000,
            CommandDanmakuKind.Up => 6000,
            CommandDanmakuKind.Attention => 6000,
            CommandDanmakuKind.Vote => 10000,
            CommandDanmakuKind.Grade => 8000,
            _ => 6000,
        };
    }

    /// <summary>
    /// 锚点：先看百分比字段（posX_2 / posY_2，0..100），再看参考画布坐标（posX / posY，667×375）.
    /// 没给坐标时返回 (null, null)，交给放置层贴底部（避开字幕带）.
    /// </summary>
    public (double? X, double? Y) GetAnchor()
    {
        if (Attention is not { } attention)
        {
            return (null, null);
        }

        var x = CommandDanmakuPlacement.Normalize(attention.PositionXPercent, attention.PositionX,
            CommandDanmakuPlacement.ReferenceWidth);
        var y = CommandDanmakuPlacement.Normalize(attention.PositionYPercent, attention.PositionY,
            CommandDanmakuPlacement.ReferenceHeight);
        return (x, y);
    }
}

/// <summary>#UP# 负载.</summary>
public sealed class UpCommandPayload
{
    /// <summary>头像地址.</summary>
    public string? IconUrl { get; init; }
}

/// <summary>#LINK# 负载.</summary>
public sealed class LinkCommandPayload
{
    /// <summary>关联视频 aid.</summary>
    public string? Aid { get; init; }

    /// <summary>关联视频 BV 号.</summary>
    public string? Bvid { get; init; }

    /// <summary>关联视频标题.</summary>
    public string? Title { get; init; }

    /// <summary>封面地址.</summary>
    public string? IconUrl { get; init; }
}

/// <summary>#ATTENTION# 负载.</summary>
public sealed class AttentionCommandPayload
{
    /// <summary>停留时长（毫秒）.</summary>
    public int? DurationMs { get; init; }

    /// <summary>参考画布（667×375）上的横坐标.</summary>
    public double? PositionX { get; init; }

    /// <summary>参考画布（667×375）上的纵坐标.</summary>
    public double? PositionY { get; init; }

    /// <summary>占画面宽度的百分比（0..100）.</summary>
    public double? PositionXPercent { get; init; }

    /// <summary>占画面高度的百分比（0..100）.</summary>
    public double? PositionYPercent { get; init; }

    /// <summary>头像/图标地址.</summary>
    public string? IconUrl { get; init; }

    /// <summary>引导类型（服务端原值）.</summary>
    public int? AttentionType { get; init; }
}

/// <summary>#VOTE# 负载.</summary>
public sealed class VoteCommandPayload
{
    /// <summary>投票 id.</summary>
    public string? VoteId { get; init; }

    /// <summary>投票类型（服务端原值）.</summary>
    public int? VoteType { get; init; }

    /// <summary>题目.</summary>
    public string? Question { get; init; }

    /// <summary>选项.</summary>
    public IReadOnlyList<VoteCommandOption> Options { get; init; } = [];

    /// <summary>当前用户已选序号（没投过为 null）.</summary>
    public int? MyVote { get; init; }

    /// <summary>参与人数.</summary>
    public long? ParticipantCount { get; init; }

    /// <summary>停留时长（毫秒）.</summary>
    public int? DurationMs { get; init; }
}

/// <summary>投票选项.</summary>
public sealed class VoteCommandOption
{
    /// <summary>序号.</summary>
    public int? Index { get; init; }

    /// <summary>选项文本.</summary>
    public string? Text { get; init; }

    /// <summary>该选项票数.</summary>
    public long? Count { get; init; }
}

/// <summary>#GRADE# 负载.</summary>
public sealed class GradeCommandPayload
{
    /// <summary>评分 id.</summary>
    public string? GradeId { get; init; }

    /// <summary>提示文案.</summary>
    public string? Message { get; init; }

    /// <summary>停留时长（毫秒）.</summary>
    public int? DurationMs { get; init; }

    /// <summary>评分人数.</summary>
    public long? Count { get; init; }

    /// <summary>平均分.</summary>
    public double? AverageScore { get; init; }

    /// <summary>当前用户已打分（没打为 null）.</summary>
    public int? MyScore { get; init; }
}
