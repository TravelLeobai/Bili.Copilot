// Copyright (c) Bili Copilot. All rights reserved.

using System.Security.Cryptography;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 凭据文件的落盘层：加密、原子替换、损坏隔离、备份清理。
/// <para>
/// 位置固定在本应用的 LocalState 目录下（见 <see cref="CredentialRuntime"/>），
/// 一个载体一个文件：
/// <list type="bullet">
/// <item><c>credentials.cookies.dat</c> — 登录 Cookie 字典</item>
/// <item><c>credentials.token.dat</c> — 访问令牌</item>
/// </list>
/// 两者都是 <see cref="CredentialPackageFormat"/> 的 BCPK 容器，内容为 DPAPI 密文。
/// </para>
/// <para>
/// 写入一律“同目录临时文件 + 刷盘 + 原子替换”：进程在写一半时被杀，旧文件仍然完整，
/// 不会出现半截文件把用户踢下线。
/// </para>
/// </summary>
internal sealed class CredentialFileStore
{
    /// <summary>
    /// Cookie 文件名。
    /// </summary>
    internal const string CookiesFileName = "credentials.cookies.dat";

    /// <summary>
    /// 令牌文件名。
    /// </summary>
    internal const string TokenFileName = "credentials.token.dat";

    /// <summary>
    /// 迁移备份（<c>.bak</c>）保留时长。固定策略，不跟随设置项，避免“关掉设置就被永久留下明文”的歧义。
    /// </summary>
    internal static readonly TimeSpan BackupRetention = TimeSpan.FromDays(7);

    private const string TempSuffix = ".tmp";
    private const string BackupSuffix = ".bak";
    private const string CorruptSuffix = ".corrupt";

    private readonly string _directory;
    private readonly Action<string>? _log;

    /// <summary>
    /// 构造。
    /// </summary>
    /// <param name="directory">存放目录（本应用 LocalState）。</param>
    /// <param name="log">日志回调，只应记录长度 / 哈希前缀，不记录内容。</param>
    internal CredentialFileStore(string directory, Action<string>? log = null)
    {
        _directory = Path.GetFullPath(directory);
        _log = log;
    }

    /// <summary>
    /// 存放目录。
    /// </summary>
    internal string DirectoryPath => _directory;

    /// <summary>
    /// 取某个载体的文件路径。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    internal string GetPath(CredentialPayloadKind kind)
        => Path.Combine(_directory, kind == CredentialPayloadKind.Cookies ? CookiesFileName : TokenFileName);

    /// <summary>
    /// 取备份文件路径（同目录，<c>.bak</c>）。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    internal string GetBackupPath(CredentialPayloadKind kind) => GetPath(kind) + BackupSuffix;

    /// <summary>
    /// 取隔离文件路径（<c>.corrupt</c>）。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    internal string GetCorruptPath(CredentialPayloadKind kind) => GetPath(kind) + CorruptSuffix;

    /// <summary>
    /// 是否已有该载体的加密文件。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    internal bool HasData(CredentialPayloadKind kind) => File.Exists(GetPath(kind));

    /// <summary>
    /// 读取并解密。文件不存在、头部不合法、解密失败都返回 null，并把坏文件挪成 <c>.corrupt</c>。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    /// <returns>明文负载；读不到时为 null。</returns>
    internal byte[]? TryRead(CredentialPayloadKind kind)
    {
        var path = GetPath(kind);
        byte[] file;
        try
        {
            file = File.ReadAllBytes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        catch (IOException ex)
        {
            _log?.Invoke($"读取 {kind} 失败：{ex.GetType().Name}");
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            _log?.Invoke($"读取 {kind} 被拒绝：{ex.GetType().Name}");
            return null;
        }

        if (!CredentialPackageFormat.TryParseHeader(file, kind, out var header, out var headerError))
        {
            Quarantine(kind, path, headerError);
            return null;
        }

        var cipher = file.AsSpan(CredentialPackageFormat.HeaderSize, header.CipherLength);
        if (!DpapiCredentialCipher.TryUnprotect(cipher, out var plaintext, out var cipherError))
        {
            Quarantine(kind, path, cipherError);
            return null;
        }

        _log?.Invoke($"{kind} 已解密 len={plaintext!.Length} sha256={HashPrefix(plaintext)} version={header.Version} alg={header.Algorithm}");
        return plaintext;
    }

    /// <summary>
    /// 加密写入。同目录临时文件 + 刷盘 + 原子替换。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    /// <param name="payload">明文负载。</param>
    internal void Write(CredentialPayloadKind kind, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > CredentialPackageFormat.MaxCipherBytes)
        {
            throw new ArgumentException($"凭据负载过大（{payload.Length} 字节）", nameof(payload));
        }

        var cipher = DpapiCredentialCipher.Protect(payload);
        var file = new byte[CredentialPackageFormat.HeaderSize + cipher.Length];
        try
        {
            CredentialPackageFormat.WriteHeader(file, kind, cipher.Length);
            cipher.CopyTo(file.AsSpan(CredentialPackageFormat.HeaderSize));

            Directory.CreateDirectory(_directory);

            var path = GetPath(kind);
            var temp = path + TempSuffix;
            try
            {
                using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(file);
                    stream.Flush(true);
                }

                if (File.Exists(path))
                {
                    // 同卷 NTFS：Replace 是原子换名，中途崩也只会留下旧文件。
                    File.Replace(temp, path, null, true);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                TryDelete(temp);
            }

            _log?.Invoke($"{kind} 已加密写入 len={payload.Length} cipher={cipher.Length}");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cipher);
            CryptographicOperations.ZeroMemory(file);
        }
    }

    /// <summary>
    /// 把刚写好的加密文件复制一份成 <c>.bak</c>。备份内容与正式文件同格式（同样是密文）。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    internal void WriteBackupCopy(CredentialPayloadKind kind)
    {
        var path = GetPath(kind);
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Copy(path, GetBackupPath(kind), true);
            _log?.Invoke($"{kind} 备份已写入 {BackupSuffix}");
        }
        catch (IOException ex)
        {
            _log?.Invoke($"{kind} 备份失败：{ex.GetType().Name}");
        }
        catch (UnauthorizedAccessException ex)
        {
            _log?.Invoke($"{kind} 备份被拒绝：{ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 删除某个载体的全部落盘痕迹（正式文件、备份、隔离文件、临时文件）。
    /// 注销 / 切换账号走这里。
    /// </summary>
    /// <param name="kind">载体类型。</param>
    /// <returns>删除前是否存在过。</returns>
    internal bool Delete(CredentialPayloadKind kind)
    {
        var path = GetPath(kind);
        var existed = File.Exists(path);
        TryDelete(path);
        TryDelete(GetBackupPath(kind));
        TryDelete(GetCorruptPath(kind));
        TryDelete(path + TempSuffix);
        _log?.Invoke($"{kind} 已清除（此前存在={existed}）");
        return existed;
    }

    /// <summary>
    /// 清理超过保留期的备份文件。
    /// </summary>
    internal void PruneExpiredBackups()
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        var deadline = DateTime.UtcNow - BackupRetention;
        foreach (var kind in new[] { CredentialPayloadKind.Cookies, CredentialPayloadKind.Token })
        {
            var backup = GetBackupPath(kind);
            try
            {
                if (!File.Exists(backup))
                {
                    continue;
                }

                if (File.GetLastWriteTimeUtc(backup) < deadline)
                {
                    File.Delete(backup);
                    _log?.Invoke($"{kind} 备份已过期清除（>{BackupRetention.TotalDays:0} 天）");
                }
            }
            catch (IOException ex)
            {
                _log?.Invoke($"{kind} 备份清理失败：{ex.GetType().Name}");
            }
            catch (UnauthorizedAccessException ex)
            {
                _log?.Invoke($"{kind} 备份清理被拒绝：{ex.GetType().Name}");
            }
        }
    }

    /// <summary>
    /// 只用于日志的哈希前缀：6 字节，够区分“是不是同一份”，不足以还原任何内容。
    /// </summary>
    /// <param name="data">任意字节。</param>
    internal static string HashPrefix(ReadOnlySpan<byte> data)
    {
        var hash = SHA256.HashData(data);
        return Convert.ToHexString(hash, 0, 6);
    }

    private void Quarantine(CredentialPayloadKind kind, string path, string reason)
    {
        _log?.Invoke($"{kind} 文件不可用（{reason}），按未登录处理");
        try
        {
            File.Move(path, GetCorruptPath(kind), true);
        }
        catch (IOException ex)
        {
            _log?.Invoke($"{kind} 隔离失败：{ex.GetType().Name}");
        }
        catch (UnauthorizedAccessException ex)
        {
            _log?.Invoke($"{kind} 隔离被拒绝：{ex.GetType().Name}");
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException ex)
        {
            _log?.Invoke($"删除 {Path.GetFileName(path)} 失败：{ex.GetType().Name}");
        }
        catch (UnauthorizedAccessException ex)
        {
            _log?.Invoke($"删除 {Path.GetFileName(path)} 被拒绝：{ex.GetType().Name}");
        }
    }
}