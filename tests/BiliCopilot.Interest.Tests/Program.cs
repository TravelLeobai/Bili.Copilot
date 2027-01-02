using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using Microsoft.Windows.Storage;
using Richasy.BiliKernel.Models.Media;
using static BiliCopilot.UI.Services.AiInterestRecommendationService;

var directory = ApplicationData.GetDefault().LocalFolder.Path;
var path = Path.Combine(directory, "ai-interest-feedback.json");
int count = 0;
void Check(bool test, string name)
{
    if (!test) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS {++count} {name}");
}
try
{
    File.WriteAllText(path, """[{"id":"99","title":"旧记录"}]""");
    Check(IsNotInterested("99"), "legacy rejection");
    var feedback = new VideoInformation("99", "地质考察", "地质学", "化石采集");
    RecordFeedback(feedback, true);
    Check(FeedbackCounts == (1, 0) && !IsNotInterested("99"), "overwrite negative");
    VideoInformation[] videos = [new("1", "天气"), new("2", "未知"), new("3", "科技"),
        new("4", "野外", "地形图,河流", "测量工具")];
    var result = await EvaluateSearchAsync("测绘", videos);
    var prompt = MockHandler.Prompts.Single();
    Check(prompt.Contains("地形图,河流") && prompt.Contains("测量工具") && prompt.Contains("时长510秒"), "tags description and duration");
    Check(prompt.Contains("地质考察") && prompt.Contains("化石采集") && prompt.Contains("创作者99"), "manual evidence without watch history");
    Check(prompt.Contains("作者字幕") && prompt.Contains("自动字幕") && !MockHandler.Leaked, "manual track preferred and AI fallback, isolated credentials");
    Check(!prompt.Split('\n').Single(p => p.StartsWith("v2.")).Contains("字幕节选"), "no wrong subtitle on missing track");
    Check(result.BlockedIds.SetEquals(["1"]) && result.OrderedVideos[0].Id == "4", "keyword weight, confident block and low confidence retention");
    Check(result.Promotions!.Single().Value.Reason.Contains("实地测绘"), "open type in reason, reject unknown result IDs");
    Check(AiBlockedLogService.Log.Contains("block") && AiBlockedLogService.Log.Contains("recommend"), "block and recommendation logs");
    await EvaluateSearchAsync("测绘", videos);
    Check(MockHandler.Prompts.Count == 1, "cache reuse");
    SettingsToolkit.Values[SettingNames.AiSearchRecommendEnabled] = false;
    var filtered = await EvaluateSearchAsync("测绘", videos);
    Check(!MockHandler.Prompts.Last().Contains("地质考察") && filtered.OrderedVideos[0].Id == "2", "filter only, no profile or reordering");
    SettingsToolkit.Values[SettingNames.AiSearchRecommendEnabled] = true;
    SettingsToolkit.Values[SettingNames.AiSearchFilterEnabled] = false;
    SettingsToolkit.Values[SettingNames.AiScoringSubtitlesEnabled] = false;
    var recommended = await EvaluateSearchAsync("测绘", videos);
    Check(recommended.OrderedVideos.Count == 4 && !MockHandler.Prompts.Last().Contains("字幕节选"), "recommend only, subtitles off");
    RecordFeedback(feedback, false);
    Check(IsNotInterested("99") && FeedbackCounts == (0, 1) && File.ReadAllText(path).Contains("\"interested\":false"), "persist negative reversal");
    var page = Enumerable.Range(101, 40).Select(i => new VideoInformation(i.ToString(), "地形")).ToList();
    await EvaluateSearchAsync("分页", page);
    page.Add(new("888", "下一页"));
    await EvaluateSearchAsync("分页", page);
    Check(MockHandler.Prompts.Last().Contains("下一页"), "page past first 40");
    SettingsToolkit.Values[SettingNames.AiScoringSubtitlesEnabled] = true;
    AiInterestAnalyzer.IsEnabled = true;
    var popular = await RerankAsync(videos, "popular");
    var recommendationPrompt = MockHandler.Prompts.Last();
    Check(popular[0].Id == "4" && recommendationPrompt.Contains("地形图,河流")
        && recommendationPrompt.Contains("自动字幕") && recommendationPrompt.Contains("明确不感兴趣"), "ordinary ranking uses types, captions, and feedback");
    Check(TryGetPresentation("4", out var badge, "popular") && badge.Reason.Contains("实地测绘")
        && !TryGetPresentation("4", out _, "search"), "scene isolation");
    MockHandler.DuringRequest = () => RecordFeedback(videos[3], true);
    var stale = await EvaluateSearchAsync("修改兴趣", videos);
    MockHandler.DuringRequest = null;
    Check(stale.Promotions is null && stale.OrderedVideos.SequenceEqual(videos), "late response after feedback edit");
    MockHandler.BadJson = true;
    var failed = await EvaluateSearchAsync("异常", videos);
    Check(failed.OrderedVideos.SequenceEqual(videos), "invalid JSON fallback");
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    try { await EvaluateSearchAsync("取消", videos, cancellationToken: cts.Token); throw new Exception("not cancelled"); }
    catch (OperationCanceledException) { Check(true, "cancellation"); }
    SettingsToolkit.Values[SettingNames.AiSearchRecommendEnabled] = false;
    var disabledCount = MockHandler.Prompts.Count;
    await EvaluateSearchAsync("全关", videos);
    Check(MockHandler.Prompts.Count == disabledCount, "both search switches off");
    AiInterestAnalyzer.IsConfigured = false;
    var before = MockHandler.Prompts.Count;
    var disabled = await EvaluateSearchAsync("未配置", [feedback, .. videos]);
    Check(MockHandler.Prompts.Count == before && disabled.OrderedVideos.SequenceEqual(videos), "local rejection without AI");
    ClearFeedback();
    Check(FeedbackCounts == (0, 0) && !IsNotInterested("99"), "clear feedback");

    AiInterestAnalyzer.IsConfigured = true;
    MockHandler.BadJson = false;
    SettingsToolkit.Values[SettingNames.AiVideoFilterEnabled] = true;
    SettingsToolkit.Values[SettingNames.AiVideoFilterAutoMonitor] = true;
    SettingsToolkit.Values[SettingNames.AiSearchRecommendEnabled] = true;
    await SubmitFeedbackAsync(feedback, false);
    var disliked = MockHandler.Prompts.Last();
    Check(disliked.StartsWith("明确不感兴趣") && disliked.Contains("自动字幕") && disliked.Contains("化石采集")
        && disliked.Contains("地质学") && !disliked.Contains("mock-session"), "dedicated negative feedback request");
    Check(GetFilterFeedback().HasNegative && GetFilterFeedback().Text.Contains("现场采集岩石样本"), "extract negative content features");
    using (var saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)))
    {
        var entry = saved.RootElement[0];
        Check(entry.GetProperty("analysis").GetString()!.Contains("田野调查") && !entry.ToString().Contains("自动字幕"), "persist analysis, not transcript");
    }
    await EvaluateSearchAsync("野外", videos);
    Check(MockHandler.Prompts.Last().Contains("现场采集岩石样本"), "feedback features reach ranker");
    var kept = await AiVideoFilterService.FilterAsync(videos);
    Check(kept.Count == 3 && kept[0].Id == "2" && MockHandler.Prompts.Last().Contains("现场采集岩石样本"), "negative evidence reaches filter, threshold respected");
    Check(AiVideoFilterService.ShouldHideLocal(videos[0], out _), "filter verdict cached");
    var moments = new[] { new Richasy.BiliKernel.Models.Moment.MomentInformation("12", new("野外地质考察")) };
    Check((await AiVideoFilterService.FilterMomentsAsync(moments)).Count == 0 && MockHandler.Prompts.Last().Contains("野外地质考察"), "moment filtering uses feedback");
    await SubmitFeedbackAsync(feedback, true);
    Check(MockHandler.Prompts.Last().StartsWith("明确感兴趣") && !GetFilterFeedback().HasNegative
        && !AiVideoFilterService.ShouldHideLocal(videos[0], out _), "positive feedback invalidates stale block");
    SettingsToolkit.Values[SettingNames.AiVideoFilterDescription] = "不感兴趣的主题";
    var filteredAfterPositive = await AiVideoFilterService.FilterAsync([feedback, videos[1]]);
    Check(filteredAfterPositive.Contains(feedback) && MockHandler.Prompts.Last().Contains("田野调查"), "protect positive and give filter counterexamples");
    SettingsToolkit.Values[SettingNames.AiScoringSubtitlesEnabled] = false;
    await SubmitFeedbackAsync(feedback, false);
    Check(!MockHandler.Prompts.Last().Contains("字幕节选") && IsNotInterested("99"), "feedback caption switch");
    MockHandler.DuringRequest = ClearFeedback;
    await SubmitFeedbackAsync(feedback, true);
    MockHandler.DuringRequest = null;
    Check(FeedbackCounts == (0, 0) && GetFilterFeedback().Text.Length == 0, "discard in-flight analysis after clear");
    MockHandler.BadJson = true;
    await SubmitFeedbackAsync(feedback, false);
    Check(IsNotInterested("99") && !GetFilterFeedback().Text.Contains("田野调查"), "local vote survives model failure");

    // 观看完成度反馈：不作为硬偏好、不覆盖显式偏好、过滤标签区分显式与观看、支持 reasoning_content 兜底.
    ClearFeedback();
    MockHandler.BadJson = false;
    MockHandler.UseReasoningOnly = true;
    var watchVideo = new VideoInformation("777", "低完播样本", "科普", "测试描述");
    await SubmitWatchFeedbackAsync(watchVideo, 15, 300, false);
    Check(!IsNotInterested("777") && FindPreference("777") is null, "watch negative is soft signal only");
    var watchFilterText = GetFilterFeedback();
    Check(watchFilterText.HasNegative && watchFilterText.Text.Contains("观看完成度低：") && !watchFilterText.Text.Contains("不感兴趣："), "watch feedback labeled separately in filter prompt");
    Check(watchFilterText.Text.Contains("现场采集岩石样本"), "watch feedback parses reasoning_content");
    RecordFeedback(watchVideo, true);
    await SubmitWatchFeedbackAsync(watchVideo, 15, 300, false);
    Check(FindPreference("777") == true, "watch feedback does not overwrite explicit vote");
    MockHandler.UseReasoningOnly = false;

    // 兴趣反馈日志筛选与单条洗白/删除.
    ClearFeedback();
    RecordFeedback(new VideoInformation("101", "手动感兴趣"), true);
    RecordFeedback(new VideoInformation("102", "手动不感兴趣"), false);
    await SubmitWatchFeedbackAsync(new VideoInformation("103", "完播率高"), 280, 300, true);
    Check(GetFeedback(FeedbackFilterAll).Count == 3, "feedback filter all");
    Check(GetFeedback(FeedbackFilterInterested).Count == 2, "feedback filter interested");
    Check(GetFeedback(FeedbackFilterNotInterested).Single().Id == "102", "feedback filter not interested");
    Check(GetFeedback(FeedbackFilterManual).Count == 2, "feedback filter manual");
    Check(GetFeedback(FeedbackFilterWatchRatio).Single().Id == "103", "feedback filter watch ratio");
    Check(GetFeedback(FeedbackFilterOther).Count == 0, "feedback filter other empty");
    Check(RemoveFeedback("102") && !IsNotInterested("102") && GetFeedback(FeedbackFilterAll).Count == 2, "remove single negative feedback whitelists video");
    Check(RemoveFeedback("101") && GetFeedback(FeedbackFilterAll).Count == 1, "remove single positive feedback");

    // UP 主综合亲和度：平均完播比（替代小时数）+ 平均时长展示 + 不同视频数 + 24~48h 速点频次.
    AiUpAffinityService.Clear();
    var now = DateTimeOffset.UtcNow;
    AiUpAffinityService.RecordWatchCore("u_long", "单条超长UP", "vl1", 3600, 3600 * 6, now.AddDays(-30), now);
    AiUpAffinityService.RecordWatchCore("u_multi", "常看新视频UP", "vm1", 160, 180, now.AddHours(-6), now);
    AiUpAffinityService.RecordWatchCore("u_multi", "常看新视频UP", "vm2", 165, 180, now.AddHours(-30), now);
    AiUpAffinityService.RecordWatchCore("u_multi", "常看新视频UP", "vm3", 170, 180, now.AddHours(-12), now);
    var longOnlyScore = AiUpAffinityService.GetAffinityScore("u_long", "单条超长UP");
    var multiFreshScore = AiUpAffinityService.GetAffinityScore("u_multi", "常看新视频UP");
    Check(multiFreshScore > longOnlyScore && longOnlyScore < 0.25, "UP affinity favors avg completion ratio + breadth + fresh clicks over raw hours");
    Check(AiUpAffinityService.GetGeneralBoost("u_multi", "常看新视频UP") > 0 && AiUpAffinityService.GetGeneralBoost("u_multi", "常看新视频UP") <= 0.18, "UP affinity general boost capped");
    Check(AiUpAffinityService.GetSearchInterestBoost("u_multi", "常看新视频UP") <= 0.08, "UP affinity search boost capped");
    var upPrompt = AiUpAffinityService.BuildPromptSummary();
    Check(upPrompt.Contains("常看新视频UP") && upPrompt.Contains("平均时长") && upPrompt.Contains("平均完播") && upPrompt.Contains("24h内速点 2 次"), "UP affinity prompt summary includes avg duration, completion ratio, and fresh clicks");

    // AI 用户画像生成与修正记录.
    AiUserProfileService.Clear();
    RecordFeedback(new VideoInformation("201", "地质记录"), true);
    var (profileOk, _, profileSnap) = await AiUserProfileService.GenerateAsync();
    Check(profileOk && profileSnap.Traits.Count == 1 && profileSnap.Traits[0].Confidence >= 0.8, "user profile generation parses traits and confidence");
    Check(profileSnap.Corrections.Any(static c => c.Source == "手动反馈") && profileSnap.Corrections.Any(static c => c.Source == "画像更新"), "user profile records manual and regenerate corrections");
}
finally
{
    Directory.Delete(directory, true);
}
