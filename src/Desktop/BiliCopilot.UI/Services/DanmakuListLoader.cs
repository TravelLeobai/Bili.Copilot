// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Net;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 弹幕列表加载器.
/// 直接读取 B 站弹幕 XML，以拿到弹幕发送者的 UID（内核模型里没有这个字段）.
/// </summary>
internal sealed class DanmakuListLoader
{
    private static readonly HttpClient HttpClient = CreateHttpClient();

    /// <summary>
    /// 读取指定分P的全部弹幕.
    /// </summary>
    public async Task<IReadOnlyList<DanmakuListEntry>> LoadAsync(string cid, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(cid))
        {
            return [];
        }

        var url = $"https://api.bilibili.com/x/v1/dm/list.so?oid={cid}";
        var xml = await HttpClient.GetStringAsync(url, cancellationToken);
        return Parse(xml);
    }

    private static List<DanmakuListEntry> Parse(string xml)
    {
        var result = new List<DanmakuListEntry>();
        if (string.IsNullOrWhiteSpace(xml))
        {
            return result;
        }

        // t169：不再 XDocument.Parse —— 整份 XML 建 DOM + 每个 <d> 建 XElement/XAttribute 是这条路径的主要开销，
        // 这里改成一次 span 扫描：只认 <d ...>text</d>（B 站弹幕 XML 的实际形状），p 属性就地解析、不回写 DOM.
        // 语义与原实现一致：p 的第 0 段=秒数、第 6 段=uid，属性/文本（实体解码后）为空或 p 不合法则跳过.
        try
        {
            var span = xml.AsSpan();
            var i = 0;
            while (true)
            {
                var open = span[i..].IndexOf("<d", StringComparison.Ordinal);
                if (open < 0)
                {
                    break;
                }

                open += i;
                var after = open + 2;
                if (after >= span.Length || !IsXmlSpace(span[after]))
                {
                    // 不是 <d ...>（例如 <data>），继续往后找.
                    i = after;
                    continue;
                }

                // 扫标签里的属性，定位 p="..."；同时找到标签结束的 '>'（引号内的 '>' 不算）.
                var pStart = -1;
                var pEnd = -1;
                var j = after;
                while (j < span.Length && span[j] != '>')
                {
                    if (IsXmlSpace(span[j]) || span[j] == '/')
                    {
                        j++;
                        continue;
                    }

                    var nameStart = j;
                    while (j < span.Length && span[j] != '=' && !IsXmlSpace(span[j]) && span[j] != '>' && span[j] != '/')
                    {
                        j++;
                    }

                    var name = span[nameStart..j];
                    var nameIsP = name.Length == 1 && name[0] == 'p';
                    while (j < span.Length && IsXmlSpace(span[j]))
                    {
                        j++;
                    }

                    if (j >= span.Length || span[j] != '=')
                    {
                        continue;
                    }

                    j++;
                    while (j < span.Length && IsXmlSpace(span[j]))
                    {
                        j++;
                    }

                    if (j < span.Length && (span[j] == '"' || span[j] == '\''))
                    {
                        var quote = span[j];
                        j++;
                        var valueStart = j;
                        while (j < span.Length && span[j] != quote)
                        {
                            j++;
                        }

                        if (nameIsP)
                        {
                            pStart = valueStart;
                            pEnd = j;
                        }

                        if (j < span.Length)
                        {
                            j++;
                        }
                    }
                    else
                    {
                        // 无引号的值（合法 XML 不允许）：跳过直到空白或标签结束.
                        var valueStart = j;
                        while (j < span.Length && span[j] != '>' && !IsXmlSpace(span[j]))
                        {
                            j++;
                        }

                        if (nameIsP)
                        {
                            pStart = valueStart;
                            pEnd = j;
                        }
                    }
                }

                if (j >= span.Length)
                {
                    // 截断的标签：停止，与 XDocument 抛异常后返回已收集条目等价.
                    break;
                }

                var selfClosing = j > after && span[j - 1] == '/';
                var tagEnd = j;
                i = tagEnd + 1;

                if (selfClosing || pStart < 0)
                {
                    continue;
                }

                var close = span[i..].IndexOf("</d>", StringComparison.Ordinal);
                if (close < 0)
                {
                    continue;
                }

                close += i;
                var contentSpan = span[i..close];
                i = close + 4;

                if (contentSpan.Trim().IsEmpty)
                {
                    continue;
                }

                var attribute = WebUtility.HtmlDecode(span[pStart..pEnd].ToString());
                if (string.IsNullOrEmpty(attribute))
                {
                    continue;
                }

                var content = WebUtility.HtmlDecode(contentSpan.ToString()).Trim();
                if (string.IsNullOrEmpty(content))
                {
                    continue;
                }

                if (!TryParseAttribute(attribute.AsSpan(), out var uid, out var dmid, out var seconds))
                {
                    continue;
                }

                result.Add(new DanmakuListEntry(uid, content, seconds, dmid));
            }
        }
        catch (Exception)
        {
            // 容错口径不变：能解析多少给多少.
            return result;
        }

        return result;
    }

    private static bool IsXmlSpace(char c)
        => c is ' ' or '\t' or '\r' or '\n';

    /// <summary>
    /// 解析弹幕 XML 的 <c>p</c> 属性（逗号分隔）：取第 0 段时间、第 6 段 uid（midHash）以及可选的第 7 段 dmid，
    /// 不再 <c>Split(',')</c> 物化整个 string[] 和 8 个子串.
    /// </summary>
    private static bool TryParseAttribute(ReadOnlySpan<char> span, out string uid, out string dmid, out double seconds)
    {
        uid = string.Empty;
        dmid = string.Empty;
        seconds = 0;
        var comma = span.IndexOf(',');
        if (comma < 0)
        {
            return false;
        }

        if (!double.TryParse(span[..comma], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
        {
            return false;
        }

        // 需要至少 7 段（6 个逗号）：跳过第 1~5 段，定位到第 6 段.
        var pos = comma + 1;
        for (var field = 1; field < 6; field++)
        {
            var next = span[pos..].IndexOf(',');
            if (next < 0)
            {
                return false;
            }

            pos += next + 1;
        }

        var rest = span[pos..];
        var end = rest.IndexOf(',');
        if (end < 0)
        {
            uid = rest.ToString();
            return true;
        }

        uid = rest[..end].ToString();
        var afterUid = rest[(end + 1)..];
        var dmidEnd = afterUid.IndexOf(',');
        dmid = (dmidEnd < 0 ? afterUid : afterUid[..dmidEnd]).ToString();
        return true;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };

        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        Http3Experiment.ApplyClientDefaults(client);

        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        return client;
    }
}

/// <summary>
/// 一条弹幕的原始信息.
/// </summary>
internal readonly record struct DanmakuListEntry(string Uid, string Content, double PositionSeconds, string DmId = "");
