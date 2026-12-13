// Copyright (c) Bili Copilot. All rights reserved.
// Ported from BiliFluent (https://github.com/Better-Native-APPs/BiliFluent, GPL-3.0, commit c8a0077).

using Richasy.BiliKernel.Models.Media;

namespace BiliCopilot.UI.Services.Favorites;

/// <summary>
/// 收藏夹失效视频元数据还原服务.
/// </summary>
public interface IInvalidFavoriteRestoreService
{
    /// <summary>
    /// 批量还原失效视频元数据（双层缓存 → BiliPlus 批量 → Jijidown 兜底）.
    /// </summary>
    Task<IReadOnlyDictionary<string, InvalidFavoriteMetadata>> RestoreBatchAsync(
        VideoFavoriteFolder? folder,
        int pageNumber,
        IReadOnlyList<VideoInformation> invalidItems,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 单条还原失效视频元数据（用于右键手动查找/重新查询）.
    /// </summary>
    Task<InvalidFavoriteMetadata?> RestoreSingleAsync(
        VideoFavoriteFolder? folder,
        int pageNumber,
        VideoInformation invalidItem,
        bool forceRefresh = true,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 顺手将浏览收藏夹时看到的有效视频轻量元数据写入可回收临时缓存（仅在功能开关开启时生效）.
    /// </summary>
    void RecordValidFavorites(IEnumerable<VideoInformation> validItems);

    /// <summary>
    /// 清空内存缓存并删除 Windows 系统临时目录中的缓存文件.
    /// </summary>
    void ClearCache();

    /// <summary>
    /// 获取当前系统临时缓存目录占用的字节数.
    /// </summary>
    long GetTempCacheSizeBytes();
}
