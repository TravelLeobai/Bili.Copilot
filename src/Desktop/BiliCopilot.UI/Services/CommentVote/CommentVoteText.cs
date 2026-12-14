// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Globalization;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 评论正文里的投票占位符.
/// <para>
/// 带投票的评论，正文里会留一个 <c>{vote:123}</c>。内核给的是 NuGet 包、没有源码，
/// 拿不到 <c>Content.vote</c>，所以只能从正文里把 id 抠出来，再走 vote_info 补全。
/// </para>
/// <para>
/// 抠不出可用 id 的标记（<c>{vote:}</c>、<c>{vote:abc}</c>、超出 long 的 id）也要从正文里去掉，
/// 否则用户会看到一串原始占位符；只是这种评论不显示投票入口。
/// </para>
/// </summary>
internal static class CommentVoteText
{
    /// <summary>
    /// 从正文里抠出投票 id.
    /// </summary>
    /// <param name="text">评论正文.</param>
    /// <param name="voteId">抠到的投票 id（正规化成十进制字符串），没有时为空串.</param>
    /// <returns>是否抠到一个可用的投票 id.</returns>
    public static bool TryExtractVoteId(string? text, out string voteId)
    {
        voteId = string.Empty;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var span = text.AsSpan();
        if (!TryFindStrictMarker(span, out var numberStart, out var numberLength))
        {
            return false;
        }

        // 只认正整数。超长数字 long 解析不出来，按不可用处理（不抛异常）.
        if (!long.TryParse(span.Slice(numberStart, numberLength), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            return false;
        }

        voteId = id.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>
    /// 判断正文里是否带投票占位符（不管 id 能不能用）.
    /// </summary>
    /// <param name="text">评论正文.</param>
    /// <returns>是否带占位符.</returns>
    public static bool HasVotePlaceholder(string? text)
        => !string.IsNullOrEmpty(text) && TryFindLooseMarker(text.AsSpan(), 0, out _, out _);

    /// <summary>
    /// 去掉正文里所有投票占位符.
    /// <para>
    /// 没有占位符时原样返回（一个字符都不动，也不 Trim）；真的剥掉了才整理首尾空白，
    /// 否则「{vote:123}你好」会以空格开头.
    /// </para>
    /// </summary>
    /// <param name="text">评论正文.</param>
    /// <returns>去掉占位符之后的正文.</returns>
    public static string StripVotePlaceholders(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var span = text.AsSpan();
        if (!TryFindLooseMarker(span, 0, out _, out _))
        {
            return text;
        }

        // 走 span 扫描：把非占位符片段搬进池化缓冲，一次 new string。绝大多数评论没有占位符，
        // 上面的 TryFindLooseMarker 只做一次 IndexOf('{') 就返回，零分配.
        var buffer = ArrayPool<char>.Shared.Rent(span.Length);
        try
        {
            var written = 0;
            var pos = 0;
            while (pos < span.Length)
            {
                if (TryFindLooseMarker(span, pos, out var start, out var end))
                {
                    if (start > pos)
                    {
                        span[pos..start].CopyTo(buffer.AsSpan(written));
                        written += start - pos;
                    }

                    pos = end + 1;
                }
                else
                {
                    span[pos..].CopyTo(buffer.AsSpan(written));
                    written += span.Length - pos;
                    break;
                }
            }

            return new string(buffer.AsSpan(0, written).Trim());
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    // 与原来的两条正则等价（大小写不敏感、\s 语义按 char.IsWhiteSpace）：
    //   StrictMarker = \{\s*vote\s*:\s*([0-9]+)\s*\}
    //   AnyMarker    = \{\s*vote\s*:[^}]*\}
    // 改成 span 扫描后不分配 Match / 字符串切片，并且无占位符的评论只剩一次 IndexOf('{').
    private static bool TryFindStrictMarker(ReadOnlySpan<char> span, out int numberStart, out int numberLength)
    {
        numberStart = 0;
        numberLength = 0;
        var index = 0;
        while (true)
        {
            var brace = span[index..].IndexOf('{');
            if (brace < 0)
            {
                return false;
            }

            brace += index;
            if (TryGetVoteColon(span, brace, out var afterColon))
            {
                var cursor = afterColon;
                while (cursor < span.Length && char.IsWhiteSpace(span[cursor]))
                {
                    cursor++;
                }

                var digitsStart = cursor;
                while (cursor < span.Length && char.IsAsciiDigit(span[cursor]))
                {
                    cursor++;
                }

                if (cursor > digitsStart)
                {
                    var tail = cursor;
                    while (tail < span.Length && char.IsWhiteSpace(span[tail]))
                    {
                        tail++;
                    }

                    if (tail < span.Length && span[tail] == '}')
                    {
                        numberStart = digitsStart;
                        numberLength = cursor - digitsStart;
                        return true;
                    }
                }
            }

            index = brace + 1;
        }
    }

    private static bool TryFindLooseMarker(ReadOnlySpan<char> span, int from, out int start, out int end)
    {
        start = 0;
        end = 0;
        var index = from;
        while (true)
        {
            var brace = span[index..].IndexOf('{');
            if (brace < 0)
            {
                return false;
            }

            brace += index;
            if (TryGetVoteColon(span, brace, out var afterColon))
            {
                var close = span[afterColon..].IndexOf('}');
                if (close >= 0)
                {
                    start = brace;
                    end = afterColon + close;
                    return true;
                }
            }

            index = brace + 1;
        }
    }

    private static bool TryGetVoteColon(ReadOnlySpan<char> span, int brace, out int afterColon)
    {
        afterColon = 0;
        var cursor = brace + 1;
        while (cursor < span.Length && char.IsWhiteSpace(span[cursor]))
        {
            cursor++;
        }

        if (cursor + 4 > span.Length
            || char.ToLowerInvariant(span[cursor]) != 'v'
            || char.ToLowerInvariant(span[cursor + 1]) != 'o'
            || char.ToLowerInvariant(span[cursor + 2]) != 't'
            || char.ToLowerInvariant(span[cursor + 3]) != 'e')
        {
            return false;
        }

        cursor += 4;
        while (cursor < span.Length && char.IsWhiteSpace(span[cursor]))
        {
            cursor++;
        }

        if (cursor >= span.Length || span[cursor] != ':')
        {
            return false;
        }

        afterColon = cursor + 1;
        return true;
    }
}
