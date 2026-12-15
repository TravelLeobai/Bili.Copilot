// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Net;
using System.Xml.Linq;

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

        try
        {
            var document = XDocument.Parse(xml);
            foreach (var element in document.Descendants("d"))
            {
                var attribute = (string?)element.Attribute("p");
                var content = element.Value?.Trim();
                if (string.IsNullOrEmpty(attribute) || string.IsNullOrEmpty(content))
                {
                    continue;
                }

                if (!TryParseAttribute(attribute, out var uid, out var seconds))
                {
                    continue;
                }

                result.Add(new DanmakuListEntry(uid, content, seconds));
            }
        }
        catch (Exception)
        {
            return result;
        }

        return result;
    }

    /// <summary>
    /// 解析弹幕 XML 的 <c>p</c> 属性（逗号分隔）：只取第 0 段时间与第 6 段 uid，
    /// 不再 <c>Split(',')</c> 物化整个 string[] 和 7 个子串.
    /// </summary>
    private static bool TryParseAttribute(string attribute, out string uid, out double seconds)
    {
        uid = string.Empty;
        seconds = 0;
        var span = attribute.AsSpan();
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
        uid = (end < 0 ? rest : rest[..end]).ToString();
        return true;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };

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
internal readonly record struct DanmakuListEntry(string Uid, string Content, double PositionSeconds);
