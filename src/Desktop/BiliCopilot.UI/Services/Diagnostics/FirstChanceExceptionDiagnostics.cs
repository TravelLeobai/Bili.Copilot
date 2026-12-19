// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace BiliCopilot.UI.Services.Diagnostics;

/// <summary>
/// t210：env 门控的 <see cref="AppDomain.FirstChanceException"/> 诊断钩子（t206 结论：0xc000027b 是 UI 主线程
/// stowed exception，triage dump 里没有 stowed 结构，需要托管异常栈）.
/// <para>
/// 只有设置环境变量 <c>BILICOPILOT_DIAG_FCE=1</c> 才订阅；未设 / 不是 1 → 一行都不做（正常路径零影响）.
/// 只把异常类型 / HRESULT / 消息 / 完整 ToString（含托管栈）追加到 <c>LocalState\Logger\fce-&lt;date&gt;.log</c>，
/// 不吞异常、不弹窗、不中断流程；同一异常（类型+消息+栈长）1 秒内只记一次，防止异常风暴淹没日志.
/// </para>
/// </summary>
internal static class FirstChanceExceptionDiagnostics
{
    private const string EnvName = "BILICOPILOT_DIAG_FCE";

    /// <summary>单条记录上限字符数（栈太长时截断）.</summary>
    private const int MaxEntryChars = 16 * 1024;

    /// <summary>同一条异常指纹的去重窗口（ms）.</summary>
    private const long DedupeWindowMs = 1000;

    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, long> LastSeen = new(StringComparer.Ordinal);
    private static string? _logPath;
    private static bool _installed;

    /// <summary>env 是否打开诊断（BILICOPILOT_DIAG_FCE=1）.</summary>
    internal static bool IsEnabled
        => string.Equals(Environment.GetEnvironmentVariable(EnvName), "1", StringComparison.Ordinal);

    /// <summary>
    /// 若 env 打开则订阅 FirstChanceException 并写一行安装记录；否则直接返回，不创建目录/文件/订阅.
    /// </summary>
    internal static void InstallIfEnabled()
    {
        if (!IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            if (_installed)
            {
                return;
            }

            try
            {
                _logPath = ResolveLogPath();
                Directory.CreateDirectory(Path.GetDirectoryName(_logPath)!);
                AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
                _installed = true;
                Append($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] FCE diag installed pid={Environment.ProcessId} tid={Environment.CurrentManagedThreadId} log={_logPath}\n");
            }
            catch
            {
                // 诊断钩子失败绝不拖累启动.
            }
        }
    }

    private static void OnFirstChance(object? sender, FirstChanceExceptionEventArgs e)
    {
        try
        {
            var ex = e.Exception;
            if (ex is null || _logPath is null)
            {
                return;
            }

            var stack = ex.ToString();
            var key = string.Concat(ex.GetType().FullName, "\u0001", ex.Message, "\u0001", stack.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var now = Environment.TickCount64;
            lock (Gate)
            {
                if (LastSeen.Count > 512)
                {
                    LastSeen.Clear();
                }

                // 一次查找同时拿到值引用：命中查重 + 写入同一条路径，省掉第二次 GetValueRef 的哈希查找.
                ref var last = ref CollectionsMarshal.GetValueRefOrAddDefault(LastSeen, key, out var exists);
                if (exists && now - last < DedupeWindowMs)
                {
                    return;
                }

                last = now;

                if (stack.Length > MaxEntryChars)
                {
                    stack = string.Concat(stack.AsSpan(0, MaxEntryChars), "\n...(truncated)");
                }

                var msg = ex.Message.Length > 300 ? ex.Message[..300] : ex.Message;
                Append(string.Concat(
                    "[", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                    "] FCE ", ex.GetType().FullName,
                    " HR=0x", ex.HResult.ToString("X8", System.Globalization.CultureInfo.InvariantCulture),
                    " tid=", Environment.CurrentManagedThreadId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    " msg=", msg, "\n", stack, "\n\n"));
            }
        }
        catch
        {
            // FirstChanceException 回调里再抛异常会破坏原异常流；静默吞掉.
        }
    }

    private static void Append(string text)
    {
        if (_logPath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(_logPath, text);
        }
        catch
        {
            // 写不进去就算了（不要影响原异常传播）.
        }
    }

    private static string ResolveLogPath()
    {
        string root;
        try
        {
            root = Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path;
        }
        catch
        {
            try
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var family = Windows.ApplicationModel.Package.Current?.Id?.FamilyName;
                root = string.IsNullOrEmpty(family)
                    ? AppContext.BaseDirectory
                    : Path.Combine(local, "Packages", family, "LocalState");
            }
            catch
            {
                root = AppContext.BaseDirectory;
            }
        }

        return Path.Combine(root, "Logger", $"fce-{DateTime.Now:yyyy-MM-dd}.log");
    }
}
