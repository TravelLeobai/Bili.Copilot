// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>
/// CDN 优选 / 加速的状态广播.
/// 设置页操和播放器都往这里报，播放器收到的消息直接打成一条弹幕.
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是弱引用而不是 <c>public static event</c>：</b>
/// 静态事件的订阅表就是进程级的强引用根。原来的 <c>StatusReported</c> 只有一个订阅者 ——
/// <see cref="ViewModels.Core.PlayerViewModel"/>，而它是 <c>AddTransient</c> 注册的：
/// 每开一个播放器窗口就 new 一个，订阅后没有任何地方摘除。
/// 结果有两层：
/// </para>
/// <list type="number">
/// <item>内存：每个播放过的 VM（连带它的 Connector / Player / Client / 窗口引用）都会被静态事件钉住，永不回收；</item>
/// <item>行为：一条 CDN 状态会把所有历史 VM 全部调用一遍，已销毁的 VM 还在走 <c>Danmaku.AddDanmaku</c>。</item>
/// </list>
/// <para>
/// 改成「弱引用监听者 + 广播时清理」之后，VM 的存活不再依赖它记得退订，
/// 任何一条死亡路径（正常 Dispose、异常、被丢弃）都会在下一次广播时被自动摘掉。
/// </para>
/// </remarks>
internal static class CdnStatusBus
{
    private static readonly object Gate = new();

    private static readonly List<WeakReference<IStatusListener>> Listeners = [];

    /// <summary>
    /// 最近一条状态.
    /// </summary>
    public static string LastStatus { get; private set; } = string.Empty;

    /// <summary>
    /// 登记一个状态监听者. 只持有弱引用，监听者不被别处引用后会在下一次广播时被自动清掉，
    /// 所以调用方不需要（也无法）负责退订.
    /// </summary>
    /// <param name="listener">监听者.</param>
    public static void AddListener(IStatusListener listener)
    {
        lock (Gate)
        {
            // 同一个实例重复登记会被广播多次，先清掉旧的一份再挂新的.
            for (var i = Listeners.Count - 1; i >= 0; i--)
            {
                if (Listeners[i].TryGetTarget(out var existing))
                {
                    if (ReferenceEquals(existing, listener))
                    {
                        Listeners.RemoveAt(i);
                    }
                }
                else
                {
                    Listeners.RemoveAt(i);
                }
            }

            Listeners.Add(new WeakReference<IStatusListener>(listener));
        }
    }

    /// <summary>
    /// 报一条状态.
    /// </summary>
    /// <param name="message">要显示的内容.</param>
    public static void Report(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        LastStatus = message;
        Serilog.Log.Information("[CDN] {Message}", message);

        // 先在锁里把「还活着的监听者」取成快照并顺手清掉死引用，再在锁外回调 ——
        // 回调里可能碰 UI（加弹幕），不能持锁，否则和 UI 线程上的登记/广播互相等.
        List<IStatusListener>? alive = null;
        lock (Gate)
        {
            for (var i = Listeners.Count - 1; i >= 0; i--)
            {
                if (Listeners[i].TryGetTarget(out var target))
                {
                    (alive ??= []).Add(target);
                }
                else
                {
                    Listeners.RemoveAt(i);
                }
            }
        }

        if (alive is null)
        {
            return;
        }

        foreach (var listener in alive)
        {
            try
            {
                listener.OnCdnStatus(message);
            }
            catch (Exception ex)
            {
                // 一个监听者出问题不能把「报状态」这条链带崩（调用方是设置页 / CDN 加速器）.
                Serilog.Log.Warning(ex, "[CDN] 状态监听者处理失败（已忽略）");
            }
        }
    }
}

/// <summary>
/// CDN 状态监听者. 由 <see cref="CdnStatusBus"/> 以弱引用持有.
/// </summary>
public interface IStatusListener
{
    /// <summary>
    /// 收到一条 CDN 状态.
    /// </summary>
    /// <param name="message">状态内容.</param>
    void OnCdnStatus(string message);
}