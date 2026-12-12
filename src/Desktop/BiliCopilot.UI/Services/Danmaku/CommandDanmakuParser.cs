// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 互动弹幕的 protobuf 解析.
/// <para>
/// 为什么要自己解：本仓的 <c>Richasy.BiliKernel.Services.Media</c>（0.0.2-preview2）只带
/// <c>DmSegMobileReply</c>/<c>DanmakuElem</c> 这一套生成类型，没有 <c>DmViewReply</c>/<c>CommandDm</c>，
/// 也拿不到更新的包（本地缓存只有这一版）。所以这里按公开 proto 手写一段最小的 wire-format 解析：
/// 只取 <c>DmViewReply.commandDms = 9</c>，其余字段按 wire type 跳过。
/// </para>
/// <para>
/// 安全性靠「宁可少显示，不出错数据」：字段号/编码对不上时，解出来的 command 不会是
/// <c>#XXX#</c> 形状、正文也不会是可打印文本，于是被这里丢掉 —— 界面拿到的是空列表，不是脏卡片.
/// </para>
/// </summary>
internal static class CommandDanmakuParser
{
    /// <summary>DmViewReply 里 command_dms 的字段号.</summary>
    private const int CommandDmsField = 9;

    /// <summary>正文最大保留长度（防止畸形负载把 UI 撑爆）.</summary>
    private const int MaxContentLength = 200;

    /// <summary>一条弹幕最多保留几个选项.</summary>
    private const int MaxVoteOptions = 8;

    /// <summary>
    /// 解一份 <c>DmViewReply</c>，返回认得出的互动弹幕（按出现时间升序）.
    /// </summary>
    internal static IReadOnlyList<CommandDanmakuItem> ParseDmView(ReadOnlySpan<byte> payload)
    {
        if (payload.Length == 0)
        {
            return [];
        }

        var result = new List<CommandDanmakuItem>();
        var reader = new WireReader(payload);
        while (reader.TryReadTag(out var field, out var wireType))
        {
            if (field == CommandDmsField && wireType == 2 && reader.TryReadLengthDelimited(out var message))
            {
                if (ParseCommandDm(message) is { } item)
                {
                    result.Add(item);
                }

                continue;
            }

            if (!reader.TrySkip(wireType))
            {
                // 截断/畸形：已经解出来的留着，剩下的不猜.
                break;
            }
        }

        result.Sort(static (left, right) => left.ProgressMs.CompareTo(right.ProgressMs));
        return result;
    }

    /// <summary>
    /// 解一条 <c>CommandDm</c>；认不出 command 时返回 null（不生成卡片）.
    /// </summary>
    internal static CommandDanmakuItem? ParseCommandDm(ReadOnlySpan<byte> message)
    {
        long id = 0;
        long oid = 0;
        long mid = 0;
        string? idStr = null;
        string? command = null;
        string? content = null;
        string? extra = null;
        var progress = 0;

        var reader = new WireReader(message);
        while (reader.TryReadTag(out var field, out var wireType))
        {
            switch (field)
            {
                case 1 when wireType == 0:
                    id = reader.ReadVarint();
                    break;
                case 2 when wireType == 0:
                    oid = reader.ReadVarint();
                    break;
                case 3 when wireType == 0:
                    mid = reader.ReadVarint();
                    break;
                case 4 when wireType == 2:
                    command = reader.ReadString();
                    break;
                case 5 when wireType == 2:
                    content = reader.ReadString();
                    break;
                case 6 when wireType == 0:
                    progress = (int)Math.Min(reader.ReadVarint(), int.MaxValue);
                    break;
                // CommandDm 的字段号以官方 dm.proto 为准：
                // id=1 oid=2 mid=3 command=4 content=5 progress=6 **ctime=7 mtime=8 extra=9 idStr=10**。
                // 早先这里把 extra/idStr 写成 7/8（= ctime/mtime），结果解析器拿日期串当 JSON 解、
                // 全部静默返回 null：投票没选项、链接没标题、UP 没头像、评分没均分、关注卡没坐标。
                // 改字段号时请对着 proto 改，不要按“看起来像”的位置改。
                case 9 when wireType == 2:
                    extra = reader.ReadString();
                    break;
                case 10 when wireType == 2:
                    idStr = reader.ReadString();
                    break;
                default:
                    if (!reader.TrySkip(wireType))
                    {
                        return null;
                    }

                    break;
            }
        }

        var kind = Classify(command);
        if (kind == CommandDanmakuKind.Unknown)
        {
            return null;
        }

        return Build(kind, command!, content, extra, progress, id, oid, mid, idStr);
    }

    /// <summary>
    /// command 字符串 → 种类. 只认公开文档里出现过的值，其余一律 Unknown.
    /// </summary>
    internal static CommandDanmakuKind Classify(string? command) => command switch
    {
        "#UP#" => CommandDanmakuKind.Up,
        "#LINK#" => CommandDanmakuKind.Link,
        "#ATTENTION#" => CommandDanmakuKind.Attention,
        "#VOTE#" => CommandDanmakuKind.Vote,
        "#GRADE#" => CommandDanmakuKind.Grade,
        "#RESERVE#" => CommandDanmakuKind.Reserve,
        _ => CommandDanmakuKind.Unknown,
    };

    private static CommandDanmakuItem? Build(
        CommandDanmakuKind kind,
        string command,
        string? content,
        string? extra,
        int progress,
        long id,
        long oid,
        long mid,
        string? idStr)
    {
        var text = Clean(content);
        if (string.IsNullOrEmpty(text))
        {
            // 没有正文的互动弹幕画不出卡片.
            return null;
        }

        var (up, link, attention, vote, grade) = ParseExtra(kind, extra);

        return new CommandDanmakuItem
        {
            Id = string.IsNullOrEmpty(idStr)
                ? id.ToString(CultureInfo.InvariantCulture)
                : idStr,
            Oid = oid.ToString(CultureInfo.InvariantCulture),
            SenderId = mid == 0 ? null : mid.ToString(CultureInfo.InvariantCulture),
            Kind = kind,
            Command = command,
            Content = text,
            ProgressMs = progress,
            ExtraRaw = extra,
            Up = up,
            Link = link,
            Attention = attention,
            Vote = vote,
            Grade = grade,
        };
    }

    private static (UpCommandPayload?, LinkCommandPayload?, AttentionCommandPayload?, VoteCommandPayload?, GradeCommandPayload?)
        ParseExtra(CommandDanmakuKind kind, string? extra)
    {
        if (string.IsNullOrWhiteSpace(extra))
        {
            return (null, null, null, null, null);
        }

        try
        {
            using var document = JsonDocument.Parse(extra);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null, null, null);
            }

            return kind switch
            {
                CommandDanmakuKind.Up => (new UpCommandPayload { IconUrl = Text(root, "icon") }, null, null, null, null),
                CommandDanmakuKind.Link => (null, new LinkCommandPayload
                {
                    Aid = Text(root, "aid"),
                    Bvid = Text(root, "bvid"),
                    Title = Text(root, "title"),
                    IconUrl = Text(root, "icon"),
                }, null, null, null),
                CommandDanmakuKind.Attention => (null, null, new AttentionCommandPayload
                {
                    DurationMs = Int32(root, "duration"),
                    PositionX = Double(root, "posX"),
                    PositionY = Double(root, "posY"),
                    PositionXPercent = Double(root, "posX_2"),
                    PositionYPercent = Double(root, "posY_2"),
                    IconUrl = Text(root, "icon"),
                    AttentionType = Int32(root, "type"),
                }, null, null),
                CommandDanmakuKind.Vote => (null, null, null, new VoteCommandPayload
                {
                    VoteId = Text(root, "vote_id"),
                    VoteType = Int32(root, "vote_type"),
                    Question = Text(root, "question"),
                    Options = VoteOptions(root),
                    MyVote = Int32(root, "my_vote"),
                    ParticipantCount = Int64(root, "join_num"),
                    DurationMs = Int32(root, "duration"),
                }, null),
                CommandDanmakuKind.Grade => (null, null, null, null, new GradeCommandPayload
                {
                    GradeId = Text(root, "grade_id"),
                    Message = Text(root, "msg"),
                    DurationMs = Int32(root, "duration"),
                    Count = Int64(root, "count"),
                    AverageScore = Double(root, "avg_score"),
                    MyScore = Int32(root, "mid_score"),
                }),
                _ => (null, null, null, null, null),
            };
        }
        catch (JsonException)
        {
            // 负载不是合法 JSON：种类与正文照旧保留，只是没有细节.
            return (null, null, null, null, null);
        }
    }

    private static IReadOnlyList<VoteCommandOption> VoteOptions(JsonElement root)
    {
        if (!root.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<VoteCommandOption>();
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            result.Add(new VoteCommandOption
            {
                Index = Int32(option, "idx"),
                Text = Text(option, "desc"),
                Count = Int64(option, "cnt"),
            });

            if (result.Count >= MaxVoteOptions)
            {
                break;
            }
        }

        return result;
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        var length = Math.Min(trimmed.Length, MaxContentLength);
        var text = trimmed[..length];

        // 只留可打印文本：解错字段时这里通常是一串控制字符，直接判废.
        foreach (var ch in text)
        {
            if (char.IsControl(ch) && ch is not '\n' and not '\r' and not '\t')
            {
                return null;
            }
        }

        return text;
    }

    private static string? Text(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }

    private static int? Int32(JsonElement root, string name)
        => int.TryParse(Text(root, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static long? Int64(JsonElement root, string name)
        => long.TryParse(Text(root, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private static double? Double(JsonElement root, string name)
        => double.TryParse(Text(root, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && double.IsFinite(value)
            ? value
            : null;

    /// <summary>
    /// 最小 protobuf wire-format 读取器：只做 varint / length-delimited / 跳过未知字段.
    /// </summary>
    private ref struct WireReader(ReadOnlySpan<byte> span)
    {
        private readonly ReadOnlySpan<byte> _span = span;
        private int _position;

        internal bool TryReadTag(out int field, out int wireType)
        {
            field = 0;
            wireType = 0;
            if (_position >= _span.Length)
            {
                return false;
            }

            var tag = ReadVarint();
            if (tag <= 0)
            {
                return false;
            }

            field = (int)(tag >> 3);
            wireType = (int)(tag & 0x7);
            return field > 0;
        }

        internal long ReadVarint()
        {
            long result = 0;
            var shift = 0;
            while (_position < _span.Length && shift < 64)
            {
                var b = _span[_position++];
                result |= (long)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return result;
                }

                shift += 7;
            }

            // 越界/超长 varint：把游标推到末尾，让外层停下.
            _position = _span.Length;
            return 0;
        }

        internal bool TryReadLengthDelimited(out ReadOnlySpan<byte> value)
        {
            value = default;
            var length = ReadVarint();

            // length == 0 在 protobuf 里是合法的（空嵌入消息 / 空字符串），必须当成“成功但内容为空”。
            // 早先写成 length <= 0 就 return false：那时长度 varint 已经被消费掉，
            // 调用方随后会把它后面的数据当成新的长度去读 —— 整条消息从此错位。
            // 只有负数（varint 溢出到符号位）和超出剩余长度才判废。
            if (length < 0 || length > _span.Length - _position)
            {
                return false;
            }

            value = _span.Slice(_position, (int)length);
            _position += (int)length;
            return true;
        }

        internal string? ReadString()
            => TryReadLengthDelimited(out var value) ? System.Text.Encoding.UTF8.GetString(value) : null;

        internal bool TrySkip(int wireType)
        {
            switch (wireType)
            {
                case 0:
                    ReadVarint();
                    return _position <= _span.Length;
                case 1:
                    return Advance(8);
                case 2:
                    return TryReadLengthDelimited(out _);
                case 5:
                    return Advance(4);
                default:
                    // 3/4 是已废弃的 group，解不动就停.
                    return false;
            }
        }

        private bool Advance(int count)
        {
            if (count < 0 || count > _span.Length - _position)
            {
                return false;
            }

            _position += count;
            return true;
        }
    }
}
