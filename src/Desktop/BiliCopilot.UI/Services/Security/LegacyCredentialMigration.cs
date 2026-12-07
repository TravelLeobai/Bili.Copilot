// Copyright (c) Bili Copilot. All rights reserved.

using System.Security.Cryptography;
using System.Text;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 旧格式凭据的来源。生产实现是 WinRT 的 <c>ApplicationData.Current.LocalSettings</c>，
/// 自检用内存实现，两者行为一致。
/// </summary>
internal interface ILegacyCredentialSource
{
    /// <summary>
    /// 读取一个旧值。
    /// </summary>
    /// <param name="key">键名。</param>
    /// <param name="value">值（不存在时为 null）。</param>
    /// <returns>存在且非空时为 true。</returns>
    bool TryRead(string key, out string? value);

    /// <summary>
    /// 删除一个旧值。
    /// </summary>
    /// <param name="key">键名。</param>
    void Remove(string key);
}

/// <summary>
/// 迁移结果。
/// </summary>
internal sealed class CredentialMigrationReport
{
    /// <summary>
    /// 本次真正迁移的载体数。
    /// </summary>
    internal int Migrated { get; set; }

    /// <summary>
    /// 已经是新格式、顺手清掉遗留明文的载体数。
    /// </summary>
    internal int AlreadyMigrated { get; set; }

    /// <summary>
    /// 没有旧数据的载体数。
    /// </summary>
    internal int Untouched { get; set; }

    /// <summary>
    /// 失败数。失败时旧值保留，应用按未登录处理。
    /// </summary>
    internal int Failed { get; set; }

    /// <inheritdoc/>
    public override string ToString()
        => $"migrated={Migrated} already={AlreadyMigrated} untouched={Untouched} failed={Failed}";
}

/// <summary>
/// 旧格式 → BCPK 的无感迁移。
/// <para>
/// 旧版本的 Cookie 与令牌是明文 JSON 存在 <c>LocalSettings</c> 里的（<c>settings.dat</c>），
/// 键名分别是 <c>CookiesKey</c> / <c>TokenKey</c>（Richasy.BiliKernel 的 WinUI 解析器写进去的）。
/// 迁移流程：读出明文 → 加密写入 BCPK 文件 → 把加密文件复制一份 <c>.bak</c> → 删掉 <c>LocalSettings</c> 里的明文。
/// </para>
/// <para>
/// 幂等：只要新文件已经存在，就不再重写（不会把密文再套一层），只顺手清掉可能残留的明文旧值。
/// 失败不影响启动：记录下来、旧值保留，本次按未登录处理，下次启动再试。
/// </para>
/// </summary>
internal sealed class LegacyCredentialMigration
{
    /// <summary>
    /// 旧版 Cookie 键名（Richasy.BiliKernel.Resolvers.WinUICookies 写死的）。
    /// </summary>
    internal const string LegacyCookiesKey = "CookiesKey";

    /// <summary>
    /// 旧版令牌键名（Richasy.BiliKernel.Resolvers.WinUIToken 写死的）。
    /// </summary>
    internal const string LegacyTokenKey = "TokenKey";

    private readonly CredentialFileStore _store;
    private readonly ILegacyCredentialSource _legacy;
    private readonly Action<string>? _log;

    /// <summary>
    /// 构造。
    /// </summary>
    /// <param name="store">加密存储。</param>
    /// <param name="legacy">旧格式来源。</param>
    /// <param name="log">日志回调（只记长度/状态）。</param>
    internal LegacyCredentialMigration(CredentialFileStore store, ILegacyCredentialSource legacy, Action<string>? log = null)
    {
        _store = store;
        _legacy = legacy;
        _log = log;
    }

    /// <summary>
    /// 执行迁移。可以重复调用。
    /// </summary>
    internal CredentialMigrationReport Run()
    {
        var report = new CredentialMigrationReport();
        MigrateOne(CredentialPayloadKind.Cookies, LegacyCookiesKey, report);
        MigrateOne(CredentialPayloadKind.Token, LegacyTokenKey, report);
        _store.PruneExpiredBackups();
        return report;
    }

    private void MigrateOne(CredentialPayloadKind kind, string legacyKey, CredentialMigrationReport report)
    {
        var hasLegacy = _legacy.TryRead(legacyKey, out var text) && !string.IsNullOrEmpty(text);

        if (_store.HasData(kind))
        {
            if (hasLegacy)
            {
                // 已经是新格式，旧明文没有保留价值，直接抹掉。
                RemoveLegacy(legacyKey);
                report.AlreadyMigrated++;
                _log?.Invoke($"{kind} 已是新格式，清掉遗留明文 key={legacyKey}");
            }
            else
            {
                report.Untouched++;
            }

            return;
        }

        if (!hasLegacy)
        {
            report.Untouched++;
            return;
        }

        var payload = Encoding.UTF8.GetBytes(text!);
        try
        {
            _store.Write(kind, payload);
            _store.WriteBackupCopy(kind);
            RemoveLegacy(legacyKey);
            report.Migrated++;
            _log?.Invoke($"迁移完成 {kind} len={payload.Length} sha256={CredentialFileStore.HashPrefix(payload)}");
        }
        catch (Exception ex)
        {
            // 加密失败 / 磁盘满 / 非 Windows：旧值先留着，本次按未登录处理。
            report.Failed++;
            _log?.Invoke($"迁移失败 {kind}：{ex.GetType().Name}（旧值保留，按未登录处理）");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    private void RemoveLegacy(string key)
    {
        try
        {
            _legacy.Remove(key);
        }
        catch (Exception ex)
        {
            // 删不掉不算迁移失败：新文件已经写成，下次启动还会再清一次。
            _log?.Invoke($"清理旧值失败 key={key}：{ex.GetType().Name}");
        }
    }
}