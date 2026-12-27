// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>
/// 当期播放视频内的 AI 筛选/状态事件监听者（弱引用持有，避免泄漏 PlayerViewModel）.
/// </summary>
internal interface IPlayerSessionStatusListener
{
    void OnSessionStatus(string category, string message, string? detail);
}

/// <summary>
/// 弱引用会话事件总线：将评论筛选等外部模块发生的当期视频操作转发给当前播放器步骤中心.
/// </summary>
internal static class PlayerSessionStatusBus
{
    private static readonly Lock Sync = new();
    private static readonly List<WeakReference<IPlayerSessionStatusListener>> Listeners = [];

    public static void AddListener(IPlayerSessionStatusListener listener)
    {
        lock (Sync)
        {
            CleanupDeadLocked();
            foreach (var wr in Listeners)
            {
                if (wr.TryGetTarget(out var target) && ReferenceEquals(target, listener))
                {
                    return;
                }
            }

            Listeners.Add(new WeakReference<IPlayerSessionStatusListener>(listener));
        }
    }

    public static void RemoveListener(IPlayerSessionStatusListener listener)
    {
        lock (Sync)
        {
            for (var i = Listeners.Count - 1; i >= 0; i--)
            {
                if (!Listeners[i].TryGetTarget(out var target) || ReferenceEquals(target, listener))
                {
                    Listeners.RemoveAt(i);
                }
            }
        }
    }

    public static void Report(string category, string message, string? detail = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        List<IPlayerSessionStatusListener>? targets = null;
        lock (Sync)
        {
            for (var i = Listeners.Count - 1; i >= 0; i--)
            {
                if (Listeners[i].TryGetTarget(out var target))
                {
                    targets ??= [];
                    targets.Add(target);
                }
                else
                {
                    Listeners.RemoveAt(i);
                }
            }
        }

        if (targets is null)
        {
            return;
        }

        foreach (var target in targets)
        {
            try
            {
                target.OnSessionStatus(category, message, detail);
            }
            catch
            {
            }
        }
    }

    private static void CleanupDeadLocked()
    {
        for (var i = Listeners.Count - 1; i >= 0; i--)
        {
            if (!Listeners[i].TryGetTarget(out _))
            {
                Listeners.RemoveAt(i);
            }
        }
    }
}
