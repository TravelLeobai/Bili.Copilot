// Local test doubles. Neither app storage nor a real network transport is used.
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Richasy.BiliKernel.Models.Media
{
    internal record MediaIdentifier(string Id, string Title, object? Cover);
    internal record EpisodeInformation(MediaIdentifier Identifier);
    internal record VideoInformation(string Id, string Title, string Tags = "", string Description = "")
    {
        public VideoInformation(MediaIdentifier id, User.PublisherProfile? publisher) : this(id.Id, id.Title) { }
        internal VideoInformation Identifier => this;
        internal VideoInformation Publisher => this;
        internal VideoInformation User => this;
        internal string Name => "创作者" + Id;
        internal long? Duration => 510;
        internal DateTimeOffset? PublishTime => null;
        internal T? GetExtensionIfNotNull<T>(string key) =>
            (T?)(object?)(key switch { "SearchTags" => Tags, "Description" => Description, "TagName" => "科技", _ => null });
    }

    internal static class VideoExtensionDataId
    {
        public const string Description = "Description", TagName = "TagName", Subtitle = "Subtitle";
    }
}

namespace Richasy.BiliKernel.Models.Appearance
{
    internal class BiliImage { }
}
namespace Richasy.BiliKernel.Models.User
{
    internal record UserProfile(string Id, string Name, object? Avatar);
    internal class PublisherProfile
    {
        public UserProfile? User { get; set; }
        public string? Role { get; set; }
    }
}
namespace Richasy.BiliKernel.Models.Moment
{
    internal record Description(string Text);
    internal record MomentInformation(string Id, Description? Description, object? Data = null, User.UserProfile? User = null);
}
namespace Richasy.BiliKernel.Models.Article
{
    internal record ArticleInformation(Media.MediaIdentifier Identifier, User.UserProfile? Publisher);
}

namespace Microsoft.Windows.Storage
{
    internal class ApplicationData
    {
        private static readonly ApplicationData Local = new();
        public static ApplicationData GetDefault() => Local;
        public ApplicationData LocalFolder => Local;
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
    }
}

namespace BiliCopilot.UI.Models.Constants
{
    internal enum SettingNames { AiAdKey, AiAdEndpoint, AiAdModel, AiSearchRecommendEnabled, AiSearchFilterEnabled, AiScoringSubtitlesEnabled,
        AiVideoFilterApplyToComprehensiveMoment, AiVideoFilterApplyToPlayerRecommend, AiVideoFilterAutoMonitor, AiVideoFilterConfidenceThreshold, AiVideoFilterDescription, AiVideoFilterEnabled, AiVideoFilterTitleBlacklist, AiVideoFilterTitleWhitelist, AiVideoFilterUpBlacklist, AiVideoFilterUpWhitelist }
}

namespace BiliCopilot.UI.Toolkits
{
    using Models.Constants;
    internal static class SettingsToolkit
    {
        public static readonly Dictionary<SettingNames, object> Values = new()
        {
            [SettingNames.AiAdKey] = "fake-key",
            [SettingNames.AiAdEndpoint] = "https://mock.invalid",
        };
        public static T ReadLocalSetting<T>(SettingNames key, T fallback) =>
            Values.TryGetValue(key, out var val) ? (T)val : fallback;
    }

    internal static class AtomicFile
    {
        public static void WriteAllText(string path, string data) => File.WriteAllText(path, data);
    }
}

namespace Richasy.BiliKernel.Bili.Authorization
{
    internal sealed class IBiliCookiesResolver
    {
        public string GetCookieString() => "mock-session";
    }
}

namespace Serilog
{
    public static class Log
    {
        public static void Information(params object?[] args) { }
        public static void Debug(params object?[] args) { }
    }
}

namespace BiliCopilot.UI.Services
{
    internal static class GlobalDependencies
    {
        public static IServiceProvider Kernel { get; } = new ServiceCollection()
            .AddSingleton(new Richasy.BiliKernel.Bili.Authorization.IBiliCookiesResolver()).BuildServiceProvider();
    }
    internal static class Http3Experiment
    {
        public static HttpMessageHandler WrapHandler(HttpMessageHandler unused) => new MockHandler();
        public static void ApplyClientDefaults(HttpClient client) { }
    }
    internal static class SharedHttp { public static readonly HttpClient Ai = new(new MockHandler()); }
    internal static class AiCommentFilterService
    {
        public static System.Text.RegularExpressions.Regex? TryCompilePattern(string text) => null;
    }
    internal static class AiInterestAnalyzer { public static bool IsEnabled = false, IsConfigured = true; }
    internal static class AiBalanceService { public static void RecordRequestUsage(params object[] args) { } }
    internal static class AiBlockedLogService
    {
        public const string KindVideo = "block", KindVideoRecommend = "recommend";
        public static readonly List<string> Log = [];
        public const string KindArticle = "article", KindMoment = "moment";
        public static string BuildArticleUrl(string id) => id;
        public static string BuildMomentUrl(string id) => id;
        public static string BuildVideoUrl(string id) => id;
        public static void Record(string kind, params object?[] args) => Log.Add(kind);
    }

    internal sealed class MockHandler : HttpMessageHandler
    {
        public static readonly List<string> Prompts = [];
        public static readonly ConcurrentBag<string> SubtitleRequests = [];
        public static bool BadJson, Leaked, UseReasoningOnly;
        public static Action? DuringRequest;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host != "api.bilibili.com" && request.Headers.Contains("Cookie"))
                Leaked = true;
            static HttpResponseMessage Reply(string body) => new() { Content = new StringContent(body) };
            if (uri.Host == "mock.invalid")
            {
                var json = await request.Content!.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var messages = doc.RootElement.GetProperty("messages");
                Prompts.Add(messages[1].GetProperty("content").GetString()!);
                DuringRequest?.Invoke();
                if (BadJson) return Reply("invalid");
                var content = """
                    {"scores":[{"id":"v4","score":0.92,"confidence":0.9,"type":"实地测绘","reason":"野外测量"}],"results":[
                      {"id":"v1","relevance":0.10,"score":1,"confidence":0.9,"block":true},
                      {"id":"v2","relevance":0.10,"score":0,"confidence":0.2,"block":true},
                      {"id":"v3","relevance":0.70,"score":1,"confidence":0.9},
                      {"id":"v4","relevance":0.99,"score":0.6,"confidence":0.95,"type":"实地测绘","reason":"野外测量"},
                      {"id":"v5","relevance":1,"score":1,"confidence":1}
                    ]}
                    """;
                if (Prompts.Last().StartsWith("明确") || Prompts.Last().StartsWith("观看完成度反馈"))
                    content = """{"type":"田野调查","topic":"地质学","features":"现场采集岩石样本"}""";
                else if (Prompts.Last().StartsWith("【"))
                    content = """{"summary":"偏好科普与实地探索内容","traits":[{"dimension":"核心题材偏好","judgment":"喜爱地质与科普记录","confidence":0.84,"evidence":"完播率高且常看新视频 UP"}]}""";
                else if (Prompts.Last().StartsWith("{"))
                    content = """{"results":[{"id":"i1","match":true,"confidence":0.97,"reason":"相似内容"},{"id":"i2","match":true,"confidence":0.2}]}""";
                object messageObj = UseReasoningOnly
                    ? new { content = "", reasoning_content = content }
                    : new { content };
                return Reply(JsonSerializer.Serialize(new { choices = new[] { new { message = messageObj } } }));
            }

            SubtitleRequests.Add(uri.PathAndQuery);
            if (uri.AbsolutePath.EndsWith("/view")) return Reply("""{"data":{"cid":5}}""");
            if (uri.AbsolutePath.EndsWith("/v2"))
            {
                if (uri.Query.Contains("aid=2&")) return Reply("""{"data":{}}""");
                var manual = uri.Query.Contains("aid=1&") ? "manual" : "missing";
                return Reply($$$$"""
                    {"data":{"subtitle":{"subtitles":[
                    {"lan":"ai-zh","weight":99,"subtitle_url":"//aisubtitle.hdslb.com/auto"},
                    {"lan":"zh","subtitle_url":"//i.hdslb.com/{{{{manual}}}}"}
                    ]}}}
                    """);
            }

            return uri.AbsolutePath switch
            {
                "/manual" => Reply("""{"body":[{"content":"作者字幕"}]}"""),
                "/auto" => Reply("""{"body":[{"content":"自动字幕"}]}"""),
                _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound),
            };
        }
    }
}
