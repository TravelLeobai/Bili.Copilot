// Copyright (c) Bili Copilot. All rights reserved.

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Windows.Storage;
using Richasy.BiliKernel.Bili.Media;
using Richasy.BiliKernel.Models.Subtitle;
using Richasy.WinUIKernel.Share.ViewModels;
using System.Net.Http;
using System.Text.Json;

namespace BiliCopilot.UI.ViewModels.Items;

public sealed partial class SubtitleItemViewModel : ViewModelBase<SubtitleMeta>
{
    private readonly Func<SubtitleItemViewModel, Task> _activeFunc;
    private readonly Func<SubtitleItemViewModel, Task> _deactiveFunc;
    private List<SubtitleInformation>? _subtitles;
    internal string? _srtFilePath;

    public SubtitleItemViewModel(SubtitleMeta meta, Func<SubtitleItemViewModel, Task> activeFunc, Func<SubtitleItemViewModel, Task> deactiveFunc)
        : base(meta)
    {
        _activeFunc = activeFunc;
        _deactiveFunc = deactiveFunc;
        Name = meta.LanguageName;
        IsAI = meta.IsAI;

        // AI 字幕标记：B 站把生成字幕的地址放在 ai_subtitle 路径下，BiliKernel 据此置 IsAI.
        this.Get<ILogger<SubtitleItemViewModel>>().LogInformation(
            "AI 字幕标记：语言={Language} IsAI={IsAI} 地址={Url}",
            meta.LanguageName,
            IsAI,
            meta.Url);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AccessibleName))]
    public partial bool IsAI { get; set; }

    /// <summary>
    /// 读屏时念的名字：语言名后面补一句"AI 生成"，因为上传字幕和 AI 字幕可能同叫"中文".
    /// </summary>
    public string AccessibleName
        => IsAI ? $"{Name}{GetAIGeneratedSuffix()}" : Name;

    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    public override bool Equals(object? obj) => obj is SubtitleItemViewModel model && Data.Id == model.Data.Id;

    public override int GetHashCode() => HashCode.Combine(Data.Id);

    [RelayCommand]
    private async Task ActiveAsync()
    {
        if (IsSelected)
        {
            await _deactiveFunc(this);
            return;
        }

        await SelectAsync();
    }

    [RelayCommand]
    private async Task SelectAsync()
    {
        if (_subtitles is null)
        {
            try
            {
                // 先直接拉字幕地址：B 站 AI 字幕的 Url 是 //aisubtitle.hdslb.com/...，
                // BiliKernel 的 GetSubtitleDetailAsync 在这条链上会卡满 30s 超时（实测）。
                // 直连 8s 超时，失败再退回内核服务（并给内核调用也加 12s 上限）.
                List<SubtitleInformation>? subtitles = null;
                try
                {
                    subtitles = await FetchSubtitleFromUrlAsync(Data);
                    if (subtitles is { Count: > 0 })
                    {
                        this.Get<ILogger<SubtitleItemViewModel>>().LogInformation(
                            "字幕直连加载成功：语言={Language} IsAI={IsAI} 条数={Count}",
                            Data.LanguageName,
                            IsAI,
                            subtitles.Count);
                    }
                }
                catch (Exception ex)
                {
                    this.Get<ILogger<SubtitleItemViewModel>>().LogWarning(
                        ex,
                        "字幕直连加载失败，改走 BiliKernel：语言={Language} 地址={Url}",
                        Data.LanguageName,
                        Data.Url);
                }

                if (subtitles is null || subtitles.Count == 0)
                {
                    var fallback = await this.Get<ISubtitleService>()
                        .GetSubtitleDetailAsync(Data)
                        .WaitAsync(TimeSpan.FromSeconds(12));
                    subtitles = [.. fallback];
                }

                _subtitles = subtitles ?? [];
            }
            catch (Exception ex)
            {
                this.Get<ILogger<SubtitleItemViewModel>>().LogError(ex, "加载字幕失败");
                return;
            }
        }

        if (_subtitles?.Count > 0 && string.IsNullOrEmpty(_srtFilePath))
        {
            var srtContent = ConvertToSrt(_subtitles);
            var folderPath = Path.Combine(ApplicationData.GetDefault().TemporaryPath, "Subtitles");
            if (!Directory.Exists(folderPath))
            {
                Directory.CreateDirectory(folderPath);
            }

            _srtFilePath = Path.Combine(folderPath, $"{Data.Id}.srt");
            await File.WriteAllTextAsync(_srtFilePath, srtContent, Encoding.UTF8);
        }

        await _activeFunc(this);
    }

    /// <summary>
    /// 直接请求字幕 JSON 地址并解析 body 数组；支持协议相对地址（//host/...）.
    /// </summary>
    private static async Task<List<SubtitleInformation>?> FetchSubtitleFromUrlAsync(SubtitleMeta meta)
    {
        var rawUrl = meta.Url?.ToString();
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var url = rawUrl.StartsWith("//", StringComparison.Ordinal) ? "https:" + rawUrl : rawUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        request.Headers.TryAddWithoutValidation("Referer", "https://www.bilibili.com/");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var result = new List<SubtitleInformation>();
        foreach (var item in body.EnumerateArray())
        {
            var from = item.TryGetProperty("from", out var fromNode) && fromNode.TryGetDouble(out var fromValue)
                ? fromValue
                : 0;
            var to = item.TryGetProperty("to", out var toNode) && toNode.TryGetDouble(out var toValue)
                ? toValue
                : 0;
            var content = item.TryGetProperty("content", out var contentNode) && contentNode.ValueKind == JsonValueKind.String
                ? contentNode.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(content))
            {
                result.Add(new SubtitleInformation(from, to, content));
            }
        }

        return result;
    }

    /// <summary>
    /// 将一组 SubtitleInformation 转换为标准 SRT 字幕内容（字符串）。
    /// </summary>
    /// <param name="subtitles">字幕信息集合</param>
    /// <returns>符合 .srt 格式的字符串</returns>
    private static string ConvertToSrt(IEnumerable<SubtitleInformation> subtitles)
    {
        var sb = new StringBuilder();
        var index = 1;
        foreach (var subtitle in subtitles)
        {
            sb.AppendLine(index.ToString());

            var start = SecondsToSrtTime(subtitle.StartPosition);
            var end = SecondsToSrtTime(subtitle.EndPosition);

            sb.AppendLine($"{start} --> {end}");
            sb.AppendLine(subtitle.Content ?? string.Empty);
            sb.AppendLine();
            index++;
        }

        return sb.ToString();
    }

    /// <summary>
    /// 将秒数转换为 SRT 格式时间字符串 "hh:mm:ss,fff"。
    /// </summary>
    private static string SecondsToSrtTime(double seconds)
    {
        var hours = (int)(seconds / 3600);
        var minutes = (int)(seconds % 3600 / 60);
        var secs = (int)(seconds % 60);
        var millis = (int)((seconds - (int)seconds) * 1000);

        // 注意格式用逗号和前导零
        return string.Format("{0:D2}:{1:D2}:{2:D2},{3:D3}", hours, minutes, secs, millis);
    }

    /// <summary>
    /// 取本地化的"AI 生成"后缀；资源缺失时退回中文写法.
    /// </summary>
    /// <returns>后缀（带前导逗号）.</returns>
    private static string GetAIGeneratedSuffix()
    {
        try
        {
            var template = Windows.ApplicationModel.Resources.ResourceLoader
                .GetForViewIndependentUse()
                .GetString("SubtitleAIGeneratedTemplate");
            if (!string.IsNullOrWhiteSpace(template))
            {
                // 模板是 "{0}，AI 生成"，这里只要后缀那一段.
                var formatted = string.Format(template, string.Empty);
                return formatted;
            }
        }
        catch
        {
            // 资源取不到就走下面的兜底.
        }

        return "，AI 生成";
    }
}
