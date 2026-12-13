// Copyright (c) Bili Copilot. All rights reserved.
// Ported from BiliFluent (GPL-3.0) with Bili.Copilot adaptations.

namespace BiliCopilot.UI.Services.Favorites;

/// <summary>
/// 失效收藏视频在扩展属性字典中的键名常量.
/// </summary>
public static class InvalidFavoriteExtensionKeys
{
    /// <summary>
    /// 标识视频在收藏夹中是否已失效（<see cref="bool"/>）.
    /// </summary>
    public const string IsInvalidFavorite = "IsInvalidFavorite";
}

/// <summary>
/// 失效收藏视频元数据的还原来源.
/// </summary>
public enum InvalidFavoriteSource
{
    /// <summary>
    /// 未命中任何来源.
    /// </summary>
    None = 0,

    /// <summary>
    /// 来自 Windows 系统临时缓存（历史浏览记录或本次运行缓存）.
    /// </summary>
    TempCache = 1,

    /// <summary>
    /// 来自 B 站官方 App 端接口兜底.
    /// </summary>
    Official = 2,

    /// <summary>
    /// 来自 BiliPlus 归档接口.
    /// </summary>
    BiliPlus = 3,

    /// <summary>
    /// 来自 Jijidown 归档接口.
    /// </summary>
    Jijidown = 4,
}

/// <summary>
/// 失效收藏视频的还原元数据.
/// </summary>
public sealed class InvalidFavoriteMetadata
{
    /// <summary>
    /// 视频 AV 号（纯数字字符串）.
    /// </summary>
    public string Aid { get; init; } = string.Empty;

    /// <summary>
    /// 视频 BV 号.
    /// </summary>
    public string? BvId { get; init; }

    /// <summary>
    /// 还原后的有效标题.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// 还原后的有效封面地址.
    /// </summary>
    public Uri? CoverUri { get; init; }

    /// <summary>
    /// UP 主名称.
    /// </summary>
    public string? Author { get; init; }

    /// <summary>
    /// 视频简介.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// 元数据主要来源.
    /// </summary>
    public InvalidFavoriteSource Source { get; init; }

    /// <summary>
    /// BiliPlus 归档查看地址.
    /// </summary>
    public Uri? ArchiveUri { get; init; }

    /// <summary>
    /// 是否包含任何有价值的还原信息.
    /// </summary>
    public bool HasRestoredContent
        => !string.IsNullOrWhiteSpace(Title)
            || CoverUri is not null
            || !string.IsNullOrWhiteSpace(Author)
            || !string.IsNullOrWhiteSpace(Description);

    /// <summary>
    /// 是否同时具备有效标题与有效封面.
    /// </summary>
    public bool HasTitleAndCover
        => !string.IsNullOrWhiteSpace(Title) && CoverUri is not null;
}

/// <summary>
/// BiliPlus 批量接口解析结果.
/// </summary>
public sealed class BiliPlusBatchParseResult
{
    /// <summary>
    /// Initializes a new instance of the <see cref="BiliPlusBatchParseResult"/> class.
    /// </summary>
    public BiliPlusBatchParseResult(
        IReadOnlyDictionary<string, InvalidFavoriteMetadata> items,
        bool isRateLimited,
        int code)
    {
        Items = items;
        IsRateLimited = isRateLimited;
        Code = code;
    }

    /// <summary>
    /// 解析得到的元数据字典（键为 aid）.
    /// </summary>
    public IReadOnlyDictionary<string, InvalidFavoriteMetadata> Items { get; }

    /// <summary>
    /// 是否触发 BiliPlus 限流（code == -503）.
    /// </summary>
    public bool IsRateLimited { get; }

    /// <summary>
    /// 响应状态码.
    /// </summary>
    public int Code { get; }
}
