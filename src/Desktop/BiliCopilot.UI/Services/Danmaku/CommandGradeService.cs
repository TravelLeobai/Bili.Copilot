// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Net;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 互动弹幕里的评分（#GRADE#）：查询评分摘要、提交评分.
/// <para>
/// 评分和投票是两套接口：评分走 <c>x/v2/dm/command/grade/info</c> 与
/// <c>x/v2/dm/command/grade/post</c>，没有 vote_id，也没有可复用的选项列表.
/// </para>
/// </summary>
internal sealed class CommandGradeService
{
    private const string GradeInfoApi = "https://api.bilibili.com/x/v2/dm/command/grade/info";
    private const string GradePostApi = "https://api.bilibili.com/x/v2/dm/command/grade/post";
    private const string UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
        };
        var client = new HttpClient(Http3Experiment.WrapHandler(handler))
        {
            Timeout = TimeSpan.FromSeconds(15),
        };
        Http3Experiment.ApplyClientDefaults(client);
        return client;
    }

    public static CommandGradeService Default { get; } = new();

    /// <summary>
    /// 查询评分摘要.
    /// </summary>
    public async Task<CommandGradeInfo?> GetInfoAsync(string gradeId, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{GradeInfoApi}?grade_id={Uri.EscapeDataString(gradeId)}");
        AddCommonHeaders(request, "https://www.bilibili.com/");
        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if ((int)Number(root, "code") != 0
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new CommandGradeInfo
        {
            Id = Text(data, "id") ?? gradeId,
            Title = Text(data, "title") ?? string.Empty,
            Count = (long)Number(data, "count"),
            TotalScore = Number(data, "total_score"),
            IsLocked = Number(data, "is_lock") != 0,
            LockScore = Number(data, "lock_score"),
        };
    }

    /// <summary>
    /// 提交评分.
    /// </summary>
    public async Task<CommandGradeSubmitResult> SubmitAsync(
        string aid,
        string cid,
        int progressMs,
        string gradeId,
        int score,
        string cookie,
        CancellationToken cancellationToken = default)
    {
        var csrf = ExtractCookieValue(cookie, "bili_jct");
        if (string.IsNullOrEmpty(csrf))
        {
            return new CommandGradeSubmitResult(false, "评分需要先登录。");
        }

        var form = new Dictionary<string, string>
        {
            ["aid"] = aid,
            ["cid"] = cid,
            ["progress"] = progressMs.ToString(CultureInfo.InvariantCulture),
            ["grade_id"] = gradeId,
            ["grade_score"] = score.ToString(CultureInfo.InvariantCulture),
            ["polaris_app_id"] = "100",
            ["polaris_platfrom"] = "5",
            ["spmid"] = "333.788.0.0",
            ["from_spmid"] = "333.788.0.0",
            ["csrf"] = csrf,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, GradePostApi)
        {
            Content = new FormUrlEncodedContent(form),
        };
        AddCommonHeaders(request, "https://www.bilibili.com/", cookie);
        request.Headers.TryAddWithoutValidation("Origin", "https://www.bilibili.com");

        using var response = await Client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return new CommandGradeSubmitResult(false, $"评分请求失败（HTTP {(int)response.StatusCode}）。");
        }

        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var code = (int)Number(root, "code");
        if (code != 0)
        {
            var message = Text(root, "message") ?? Text(root, "msg") ?? $"评分失败（code {code}）";
            return new CommandGradeSubmitResult(false, message);
        }

        return new CommandGradeSubmitResult(true, null);
    }

    private static void AddCommonHeaders(HttpRequestMessage request, string referer, string? cookie = null)
    {
        if (!string.IsNullOrEmpty(cookie))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        request.Headers.TryAddWithoutValidation("Referer", referer);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    private static string? ExtractCookieValue(string cookie, string name)
    {
        foreach (var part in cookie.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith(name + "=", StringComparison.Ordinal))
            {
                return part[(name.Length + 1)..];
            }
        }

        return null;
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

    private static double Number(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }
}

internal sealed class CommandGradeInfo
{
    public string Id { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public long Count { get; init; }

    public double TotalScore { get; init; }

    public bool IsLocked { get; init; }

    public double LockScore { get; init; }
}

internal sealed record CommandGradeSubmitResult(bool Success, string? Message);
