// Copyright (c) Bili Copilot. All rights reserved.
// Ported from BiliFluent (https://github.com/Better-Native-APPs/BiliFluent, GPL-3.0, commit 5588a3e).

namespace BiliCopilot.UI.Services.Favorites;

/// <summary>
/// 单个收藏夹级别的失效视频还原生命周期协调器（零 WinRT 依赖）.
/// 同一收藏夹内多页并行加载共享同一个 <see cref="CancellationTokenSource"/>，避免第 2 页加载打断第 1 页还原；
/// 仅在主动刷新或切换离开收藏夹时取消在途请求，并在切回时允许未完成项补触发、已完成项不重复轮询.
/// </summary>
public sealed class InvalidFavoriteFolderRestoreScope
{
    private readonly object _lock = new();
    private readonly HashSet<string> _completedAids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inFlightAids = new(StringComparer.Ordinal);
    private CancellationTokenSource? _folderCts;

    /// <summary>
    /// 过滤出本收藏夹会话中尚未完成且未在途的失效视频 ID，并将其登记为在途，返回共享的文件夹取消令牌.
    /// </summary>
    public (IReadOnlyList<string> AcceptedAids, CancellationToken Token) TryBeginBatch(IEnumerable<string> candidateAids)
    {
        var accepted = new List<string>();
        lock (_lock)
        {
            foreach (var rawAid in candidateAids)
            {
                if (!InvalidFavoriteRestoreParser.TryNormalizePositiveAid(rawAid, out var aid))
                {
                    continue;
                }

                if (_completedAids.Contains(aid) || _inFlightAids.Contains(aid))
                {
                    continue;
                }

                _inFlightAids.Add(aid);
                accepted.Add(aid);
            }

            if (accepted.Count == 0)
            {
                return (accepted, CancellationToken.None);
            }

            if (_folderCts is null || _folderCts.IsCancellationRequested)
            {
                _folderCts?.Dispose();
                _folderCts = new CancellationTokenSource();
            }

            return (accepted, _folderCts.Token);
        }
    }

    /// <summary>
    /// 标记一批在途请求结束：若未被取消则记为本轮已尝试（避免无归档项死循环重试）；若被取消则释放回待补扫池.
    /// </summary>
    public void EndBatch(IEnumerable<string> batchAids, bool completedWithoutCancellation)
    {
        lock (_lock)
        {
            foreach (var rawAid in batchAids)
            {
                if (!InvalidFavoriteRestoreParser.TryNormalizePositiveAid(rawAid, out var aid))
                {
                    continue;
                }

                _inFlightAids.Remove(aid);
                if (completedWithoutCancellation)
                {
                    _completedAids.Add(aid);
                }
            }
        }
    }

    /// <summary>
    /// 仅取消当前在途请求（如切走收藏夹），保留已完成记录；未完成项会在切回时通过补扫重新尝试.
    /// </summary>
    public void CancelInFlight()
    {
        CancellationTokenSource? toCancel;
        lock (_lock)
        {
            toCancel = _folderCts;
            _folderCts = null;
            _inFlightAids.Clear();
        }

        CancelAndDispose(toCancel);
    }

    /// <summary>
    /// 取消所有在途请求并清空已完成记录（用于主动刷新整个收藏夹）.
    /// </summary>
    public void Reset()
    {
        CancellationTokenSource? toCancel;
        lock (_lock)
        {
            toCancel = _folderCts;
            _folderCts = null;
            _inFlightAids.Clear();
            _completedAids.Clear();
        }

        CancelAndDispose(toCancel);
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            cts.Dispose();
        }
    }
}
