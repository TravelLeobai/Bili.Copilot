// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 凭据存储的进程级入口：决定文件放哪、什么时候做一次迁移、日志往哪写。
/// <para>
/// 目录仍然是本应用自己的 LocalState（<c>ApplicationData.Current.LocalFolder</c>），
/// 不换地方——换了等于所有已登录用户被踢下线，而且会留下两份状态。
/// </para>
/// <para>
/// 迁移在第一次真正取凭据时执行（登录态恢复就在这个时机），失败只记日志、不抛给启动流程。
/// </para>
/// </summary>
internal static class CredentialRuntime
{
    private static readonly Lock Gate = new();

    private static CredentialFileStore? _store;

    /// <summary>
    /// 共享的加密存储实例。
    /// </summary>
    internal static CredentialFileStore Store
    {
        get
        {
            lock (Gate)
            {
                return _store ??= CreateStore();
            }
        }
    }

    /// <summary>
    /// 存储目录（LocalState）。测试与诊断用。
    /// </summary>
    internal static string DirectoryPath => Store.DirectoryPath;

    private static CredentialFileStore CreateStore()
    {
        var store = new CredentialFileStore(ResolveDirectory(), Log);
        try
        {
            var migration = new LegacyCredentialMigration(store, new LegacyLocalSettingsCredentialSource(), Log);
            var report = migration.Run();
            Log("迁移检查完成 " + report);
        }
        catch (Exception ex)
        {
            // 旧值保留、按未登录处理；下次启动再试。
            Log($"迁移不可用（{ex.GetType().Name}），按未登录处理");
        }

        return store;
    }

    private static string ResolveDirectory()
    {
        try
        {
            // 后台 COM 宿主没有 XAML，但 WinAppSDK 的 ApplicationData 仍能拿到与前台一致的 LocalState.
            return Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path;
        }
        catch (Exception ex)
        {
            try
            {
                return Windows.Storage.ApplicationData.Current.LocalFolder.Path;
            }
            catch
            {
                // 非打包环境没有应用数据容器。退到同一语义的目录，避免整条登录链路直接崩掉。
                Log($"应用数据容器不可用（{ex.GetType().Name}），回落到用户目录");
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "BiliCopilot",
                    "LocalState");
            }
        }
    }

    private static void Log(string message) => Serilog.Log.Information("[凭据] {Message}", message);
}