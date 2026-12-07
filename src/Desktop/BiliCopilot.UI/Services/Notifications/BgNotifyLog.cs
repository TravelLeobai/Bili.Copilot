// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 后台通知的独立日志（<c>LocalState/Logger/bg-notify.log</c>）.
/// <para>
/// 为什么不复用 Serilog：日志器是在主界面进程的 DI 容器里配的（<c>GlobalDependencies.AddSerilog</c>），
/// 后台 COM 进程不起容器 —— 按硬约束也不能起（那会把 XAML / mpv / RIFE 那一套带进来）。
/// 这里用最小实现：一行一条、超过 512 KiB 清空重写，任何 I/O 异常都吞掉.
/// </para>
/// </summary>
internal static class BgNotifyLog
{
    private const long MaxLogBytes = 512 * 1024;
    private const string FileName = "bg-notify.log";

    private static readonly object SyncRoot = new();

    /// <summary>
    /// 写一行日志.
    /// </summary>
    /// <param name="message">内容（调用方负责不含凭据）. </param>
    public static void Write(string message)
    {
        try
        {
            lock (SyncRoot)
            {
                var directory = ResolveLoggerDirectory();
                if (directory is null)
                {
                    return;
                }

                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, FileName);
                var info = new FileInfo(path);
                if (info.Exists && info.Length > MaxLogBytes)
                {
                    File.WriteAllText(path, string.Empty);
                }

                var line = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [INF] BgNotify | {message}{Environment.NewLine}");
                File.AppendAllText(path, line);
            }
        }
        catch
        {
            // 记不下日志也不能让后台任务失败.
        }
    }

    private static string? ResolveLoggerDirectory()
    {
        try
        {
            var root = Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path;
            return Path.Combine(root, "Logger");
        }
        catch
        {
            // 没有包身份时退回进程目录，至少留个痕迹.
            try
            {
                return Path.Combine(AppContext.BaseDirectory, "Logger");
            }
            catch
            {
                return null;
            }
        }
    }
}