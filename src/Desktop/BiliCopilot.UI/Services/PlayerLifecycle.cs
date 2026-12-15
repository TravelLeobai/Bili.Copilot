// Copyright (c) Bili Copilot. All rights reserved.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 播放器生命周期追踪.
/// 只记事实：谁创建、谁释放、在哪个线程、谁调用的。不记 Cookie / Token / 账号信息.
/// 目的：把「Reactor 重新渲染」「XAML 控件重造」「mpv 实例重建」这三件事分开看清。
/// </summary>
internal static class PlayerLifecycle
{
    private static readonly Lock SyncRoot = new();
    private static int _sequence;

    /// <summary>
    /// 日志文件位置：跟随应用日志目录，没有就落到临时目录.
    /// </summary>
    private static string LogFile
    {
        get
        {
            var folder = App.LoggerFolder;
            if (string.IsNullOrEmpty(folder))
            {
                folder = Path.Combine(Path.GetTempPath(), "BiliCopilot");
            }

            try
            {
                Directory.CreateDirectory(folder);
            }
            catch
            {
            }

            return Path.Combine(folder, $"player-lifecycle-{DateTime.Now:yyyyMMdd}.log");
        }
    }

    /// <summary>
    /// 生成一个实例编号（进程内单调递增）.
    /// </summary>
    /// <returns>编号.</returns>
    public static int NextId() => Interlocked.Increment(ref _sequence);

    /// <summary>
    /// 记一条生命周期事件.
    /// </summary>
    /// <param name="kind">事件种类：create / attach / detach / dispose / reuse / render.</param>
    /// <param name="owner">所属对象（带实例号）.</param>
    /// <param name="detail">附加信息.</param>
    /// <param name="withStack">是否附调用栈（默认前 6 帧）.</param>
    public static void Log(string kind, string owner, string detail = "", bool withStack = false)
    {
        try
        {
            var builder = new StringBuilder();
            builder.Append(DateTime.Now.ToString("HH:mm:ss.fff"));
            builder.Append(" | ").Append(kind.PadRight(8));
            builder.Append(" | ").Append(owner);
            builder.Append(" | tid=").Append(Environment.CurrentManagedThreadId);
            if (!string.IsNullOrEmpty(detail))
            {
                builder.Append(" | ").Append(detail);
            }

            if (withStack)
            {
                var frames = new StackTrace(1, false).GetFrames();
                var take = Math.Min(frames.Length, 6);
                for (var i = 0; i < take; i++)
                {
                    var frameName = FormatFrame(frames[i]);
                    if (frameName is null)
                    {
                        continue;
                    }

                    builder.Append(Environment.NewLine).Append("        ← ").Append(frameName);
                }
            }

            lock (SyncRoot)
            {
                File.AppendAllText(LogFile, builder.ToString() + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // 追踪本身失败不影响播放.
        }
    }

    /// <summary>
    /// 把一帧格式化成「类型名.方法名」（仅供生命周期诊断日志；方法名不可得时返回 null，调用方跳过该帧）.
    /// </summary>
    /// <param name="frame">调用栈里的一帧.</param>
    /// <returns>格式化后的帧名，或 null.</returns>
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code",
        Justification = "仅用于诊断日志：裁剪/AOT 下方法反射元数据可能被裁掉，此时 GetMethod() 返回 null，调用方跳过该帧，不影响播放.")]
    private static string? FormatFrame(StackFrame frame)
    {
        var method = frame.GetMethod();
        return method is null ? null : $"{method.DeclaringType?.Name}.{method.Name}";
    }

    /// <summary>
    /// 记录一次耗时事件（begin 返回的 Stopwatch 交给 End 使用）.
    /// </summary>
    /// <param name="owner">所属对象.</param>
    /// <param name="action">动作名.</param>
    /// <returns>计时器.</returns>
    public static Stopwatch Begin(string owner, string action)
    {
        Log($"{action}:start", owner);
        return Stopwatch.StartNew();
    }

    /// <summary>
    /// 结束计时并记录耗时.
    /// </summary>
    /// <param name="owner">所属对象.</param>
    /// <param name="action">动作名.</param>
    /// <param name="watch">计时器.</param>
    /// <param name="extra">附加信息.</param>
    public static void End(string owner, string action, Stopwatch watch, string extra = "")
    {
        watch.Stop();
        Log($"{action}:end", owner, $"elapsed={watch.ElapsedMilliseconds}ms {(string.IsNullOrEmpty(extra) ? string.Empty : extra)}");
    }
}
