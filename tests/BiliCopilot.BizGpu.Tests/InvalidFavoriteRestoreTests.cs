// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Favorites;
using Xunit;

namespace BiliCopilot.BizGpu.Tests;

public sealed class InvalidFavoriteRestoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "BiliCopilot.BizGpu.Tests",
        Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore transient cleanup failures in temp folder.
        }
    }

    [Theory]
    [InlineData("已失效视频", true)]
    [InlineData("已失效", true)]
    [InlineData("视频去哪了呢？", true)]
    [InlineData("该视频或许已经被删除了", true)]
    [InlineData("正常视频标题", false)]
    [InlineData(null, true)]
    public void IsPlaceholderTitle_DetectsInvalidTitles(string? title, bool expected)
    {
        Assert.Equal(expected, InvalidFavoriteRestoreParser.IsPlaceholderTitle(title));
    }

    [Theory]
    [InlineData("http://i0.hdslb.com/bfs/archive/abc.jpg", "https://i0.hdslb.com/bfs/archive/abc.jpg")]
    [InlineData("//i1.hdslb.com/bfs/archive/xyz.png", "https://i1.hdslb.com/bfs/archive/xyz.png")]
    [InlineData("https://i0.hdslb.com/bfs/archive/be27fd62c99036dce67efface486fb0a81ffed06.png", null)]
    [InlineData("https://static.hdslb.com/images/transparent.gif", null)]
    [InlineData("ftp://example.com/a.jpg", null)]
    [InlineData("not a url", null)]
    public void TryNormalizeCoverUri_FiltersPlaceholdersAndUpgradesHdslb(string raw, string? expected)
    {
        var result = InvalidFavoriteRestoreParser.TryNormalizeCoverUri(raw);
        Assert.Equal(expected, result?.AbsoluteUri);
    }

    [Theory]
    [InlineData("12345", true, "12345")]
    [InlineData("av98765", true, "98765")]
    [InlineData("AV42", true, "42")]
    [InlineData("0", false, "")]
    [InlineData("-10", false, "")]
    [InlineData("BV1xx411c7mD", false, "")]
    public void TryNormalizePositiveAid_ValidatesPositiveNumericAid(string raw, bool expectedOk, string expectedAid)
    {
        var ok = InvalidFavoriteRestoreParser.TryNormalizePositiveAid(raw, out var actual);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedAid, actual);
    }

    [Fact]
    public void IsInvalidFavorite_CombinesFlagTitleAndCover()
    {
        Assert.True(InvalidFavoriteRestoreParser.IsInvalidFavorite("正常标题", "https://i0.hdslb.com/bfs/archive/ok.jpg", hasInvalidExtensionFlag: true));
        Assert.True(InvalidFavoriteRestoreParser.IsInvalidFavorite("已失效视频", "https://i0.hdslb.com/bfs/archive/ok.jpg"));
        Assert.True(InvalidFavoriteRestoreParser.IsInvalidFavorite("正常标题", "https://i0.hdslb.com/bfs/archive/be27fd62c99036dce67efface486fb0a81ffed06.png"));
        Assert.False(InvalidFavoriteRestoreParser.IsInvalidFavorite("正常标题", "https://i0.hdslb.com/bfs/archive/ok.jpg"));
    }

    [Fact]
    public void ParseAppFavoriteHints_ExtractsValidFieldsAndIgnoresPlaceholders()
    {
        const string json = """
        {
          "code": 0,
          "data": {
            "medias": [
              {
                "id": 10001,
                "bvid": "BV1xx411c7mD",
                "title": "原标题示例",
                "cover": "http://i0.hdslb.com/bfs/archive/cover1.jpg",
                "intro": "一段真实的简介",
                "upper": { "mid": 55, "name": "某UP主" }
              },
              {
                "id": "10002",
                "title": "已失效视频",
                "cover": "https://static.hdslb.com/images/transparent.gif",
                "intro": "该视频或许已经被删除了"
              }
            ]
          }
        }
        """;

        var hints = InvalidFavoriteRestoreParser.ParseAppFavoriteHints(json);

        Assert.True(hints.TryGetValue("10001", out var item1));
        Assert.Equal("原标题示例", item1.Title);
        Assert.Equal("https://i0.hdslb.com/bfs/archive/cover1.jpg", item1.CoverUri?.AbsoluteUri);
        Assert.Equal("某UP主", item1.Author);
        Assert.Equal("一段真实的简介", item1.Description);
        Assert.Equal("BV1xx411c7mD", item1.BvId);
        Assert.Equal(InvalidFavoriteSource.Official, item1.Source);

        Assert.False(hints.ContainsKey("10002"));
    }

    [Fact]
    public void ParseBiliPlusBatch_HandlesRateLimitAndValidEntries()
    {
        var rateLimited = InvalidFavoriteRestoreParser.ParseBiliPlusBatch("""{"code":-503}""");
        Assert.True(rateLimited.IsRateLimited);
        Assert.Empty(rateLimited.Items);

        const string okJson = """
        {
          "code": 0,
          "data": {
            "20001": {
              "aid": 20001,
              "bvid": "BV1ab411c7xy",
              "title": "BiliPlus标题",
              "pic": "http://i2.hdslb.com/bfs/archive/bp.jpg",
              "author": "归档作者",
              "description": "归档简介"
            }
          }
        }
        """;
        var parsed = InvalidFavoriteRestoreParser.ParseBiliPlusBatch(okJson);
        Assert.False(parsed.IsRateLimited);
        Assert.True(parsed.Items.TryGetValue("20001", out var meta));
        Assert.Equal("BiliPlus标题", meta.Title);
        Assert.Equal("https://i2.hdslb.com/bfs/archive/bp.jpg", meta.CoverUri?.AbsoluteUri);
        Assert.Equal("归档作者", meta.Author);
        Assert.Equal(InvalidFavoriteSource.BiliPlus, meta.Source);
    }

    [Fact]
    public void ParseJijidown_SupportsObjectAndStringUp()
    {
        const string json = """
        {
          "code": 0,
          "data": {
            "id": 30001,
            "title": "唧唧标题",
            "img": "http://i0.hdslb.com/bfs/archive/jj.jpg",
            "desc": "唧唧简介",
            "up": { "name": "唧唧作者" }
          }
        }
        """;

        var meta = InvalidFavoriteRestoreParser.ParseJijidown(json);
        Assert.NotNull(meta);
        Assert.Equal("30001", meta.Aid);
        Assert.Equal("唧唧标题", meta.Title);
        Assert.Equal("https://i0.hdslb.com/bfs/archive/jj.jpg", meta.CoverUri?.AbsoluteUri);
        Assert.Equal("唧唧作者", meta.Author);
        Assert.Equal(InvalidFavoriteSource.Jijidown, meta.Source);
    }

    [Fact]
    public void Merge_RespectsSourcePriorityAndFillsMissingFields()
    {
        var official = new InvalidFavoriteMetadata
        {
            Aid = "40001",
            Title = "官方原标题",
            Source = InvalidFavoriteSource.Official,
        };
        var biliPlus = new InvalidFavoriteMetadata
        {
            Aid = "40001",
            Title = "BiliPlus标题",
            CoverUri = new Uri("https://i0.hdslb.com/bfs/archive/40001.jpg"),
            Author = "原作者",
            Source = InvalidFavoriteSource.BiliPlus,
        };

        var merged = InvalidFavoriteRestoreParser.Merge(
            "40001",
            "BV1zz4y1x7AB",
            "收藏夹自带简介",
            official: official,
            biliPlus: biliPlus);

        Assert.Equal("官方原标题", merged.Title);
        Assert.Equal("https://i0.hdslb.com/bfs/archive/40001.jpg", merged.CoverUri?.AbsoluteUri);
        Assert.Equal("原作者", merged.Author);
        Assert.Equal("收藏夹自带简介", merged.Description);
        Assert.Equal(InvalidFavoriteSource.Official, merged.Source);
        Assert.True(merged.HasTitleAndCover);
    }

    [Fact]
    public void TempCache_PersistsEvictsLruAndClearsCleanly()
    {
        var tick = 100L;
        var cache = new InvalidFavoriteTempCache(_tempDir, maxEntries: 2, () =>
        {
            tick += 10;
            return new DateTimeOffset(tick, TimeSpan.Zero);
        });
        cache.UpsertRange(
        [
            new InvalidFavoriteMetadata { Aid = "1", Title = "One", CoverUri = new Uri("https://i0.hdslb.com/1.jpg"), Source = InvalidFavoriteSource.TempCache },
            new InvalidFavoriteMetadata { Aid = "2", Title = "Two", CoverUri = new Uri("https://i0.hdslb.com/2.jpg"), Source = InvalidFavoriteSource.TempCache },
        ]);

        // Refresh "1" so "2" becomes LRU.
        Assert.True(cache.TryGet("1", out _));

        cache.UpsertRange(
        [
            new InvalidFavoriteMetadata { Aid = "3", Title = "Three", CoverUri = new Uri("https://i0.hdslb.com/3.jpg"), Source = InvalidFavoriteSource.BiliPlus },
        ]);

        Assert.Equal(2, cache.Count);
        Assert.True(cache.GetDiskSizeBytes() > 0);

        // Reload from disk into a fresh cache instance.
        var reloaded = new InvalidFavoriteTempCache(_tempDir, maxEntries: 2);
        Assert.True(reloaded.TryGet("1", out var meta1));
        Assert.Equal("One", meta1.Title);
        Assert.False(reloaded.TryGet("2", out _));
        Assert.True(reloaded.TryGet("3", out var meta3));
        Assert.Equal("Three", meta3.Title);

        reloaded.Clear();
        Assert.Equal(0, reloaded.Count);
        Assert.Equal(0, reloaded.GetDiskSizeBytes());
    }

    [Fact]
    public void FolderRestoreScope_CoordinatesMultiPageAndCancellation()
    {
        var scope = new InvalidFavoriteFolderRestoreScope();

        var (batch1, token1) = scope.TryBeginBatch(["101", "102", "av101"]);
        Assert.Equal(["101", "102"], batch1);
        Assert.True(token1.CanBeCanceled);

        // Second page skips in-flight AIDs and shares the active token.
        var (batch2, token2) = scope.TryBeginBatch(["102", "103"]);
        Assert.Equal(["103"], batch2);
        Assert.Equal(token1, token2);

        // Page 1 completes; Page 2 is canceled on folder switch.
        scope.EndBatch(batch1, completedWithoutCancellation: true);
        scope.CancelInFlight();
        Assert.True(token1.IsCancellationRequested);

        // Returning to the folder retries incomplete 103 but skips completed 101/102.
        var (revisit, token3) = scope.TryBeginBatch(["101", "102", "103"]);
        Assert.Equal(["103"], revisit);
        Assert.False(token3.IsCancellationRequested);

        // Explicit folder refresh resets everything.
        scope.Reset();
        var (afterReset, _) = scope.TryBeginBatch(["101", "103"]);
        Assert.Equal(["101", "103"], afterReset);
    }
}
