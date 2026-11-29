// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BiliCopilot.UI.ViewModels.Items;
using Richasy.WinUIKernel.Share.ViewModels;
using System.Collections.ObjectModel;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 播放器侧栏的「章节」分区（视频内 UP 划好的分段）.
/// </summary>
public sealed partial class VideoPlayerChapterSectionDetailViewModel : ViewModelBase, IPlayerSectionDetailViewModel
{
    private readonly Func<double, Task>? _seekAsync;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoPlayerChapterSectionDetailViewModel"/> class.
    /// </summary>
    /// <param name="seekAsync">跳到某个秒数的回调（由播放器提供）.</param>
    public VideoPlayerChapterSectionDetailViewModel(Func<double, Task>? seekAsync = null)
        => _seekAsync = seekAsync;

    /// <summary>
    /// 章节列表.
    /// </summary>
    public ObservableCollection<VideoChapter> Items { get; } = [];

    /// <inheritdoc/>
    public string Title => ResourceToolkit.GetLocalizedString(StringNames.VideoChapters);

    /// <summary>
    /// 换上新的章节列表.
    /// </summary>
    /// <param name="chapters">章节.</param>
    public void Update(IEnumerable<VideoChapter> chapters)
    {
        Items.Clear();
        foreach (var chapter in chapters)
        {
            Items.Add(chapter);
        }
    }

    /// <inheritdoc/>
    [RelayCommand]
    private static Task TryFirstLoadAsync() => Task.CompletedTask;

    /// <summary>
    /// 跳到这一章的开头.
    /// </summary>
    /// <param name="chapter">章节.</param>
    /// <returns>任务.</returns>
    [RelayCommand]
    private async Task SeekAsync(VideoChapter? chapter)
    {
        if (chapter is null || _seekAsync is null)
        {
            return;
        }

        Serilog.Log.Information("章节：跳到 {Index} 《{Title}》 {From}s", chapter.Index, chapter.Title, chapter.From);
        await _seekAsync(chapter.From).ConfigureAwait(true);
    }
}
