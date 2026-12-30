// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using System.Diagnostics;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 列表刷新 shimmer 与原地更新工具：保证极快请求也有可见的过渡节奏，避免清空整屏造成闪烁.
/// </summary>
internal static class RefreshShimmerHelper
{
    /// <summary>
    /// 最小 shimmer 展示时长（毫秒），避免接口瞬间返回时闪烁一帧.
    /// </summary>
    internal const int DefaultMinShimmerMs = 340;

    /// <summary>
    /// 判断上游返回的内容里是否有当前列表还不存在的 key；没有就不该继续用 shimmer.
    /// </summary>
    internal static bool HasNewContent<TIncoming>(
        IEnumerable<string> currentIds,
        IEnumerable<TIncoming> incoming,
        Func<TIncoming, string?> keySelector)
    {
        var currentKeys = new HashSet<string>(
            currentIds.Where(static id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var item in incoming)
        {
            var key = keySelector(item);
            if (!string.IsNullOrWhiteSpace(key) && !currentKeys.Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 若请求耗时短于 <paramref name="minMs"/>，补足剩余等待时间.
    /// </summary>
    internal static async Task EnsureMinDurationAsync(Stopwatch stopwatch, int minMs = DefaultMinShimmerMs)
    {
        var remaining = minMs - (int)stopwatch.ElapsedMilliseconds;
        if (remaining > 0)
        {
            await Task.Delay(remaining).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 原地对齐两个集合：重叠索引处直接替换元素，避免 Clear 导致的整屏清空与滚动跳顶.
    /// </summary>
    internal static void ReconcileInPlace<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
    {
        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            if (i < target.Count)
            {
                if (!ReferenceEquals(target[i], item))
                {
                    target[i] = item;
                }
            }
            else
            {
                target.Add(item);
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }
}
