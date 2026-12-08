// Copyright (c) Bili Copilot. All rights reserved.

using System.Text;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 凭据存储层自检。
/// <para>
/// 只在 <c>BILICOPILOT_CREDENTIAL_SELFTEST=1</c> 时执行，正常启动零开销；也可以在
/// <c>tests/CredentialStore.Tests</c> 里直接 <c>dotnet run</c> 跑同一份代码。
/// 全部用例只使用 <c>%TEMP%</c> 下的临时目录和 <c>TEST_*_PLACEHOLDER</c> 假数据，
/// 不读、不碰真实账号凭据。
/// </para>
/// <para>
/// 覆盖：加解密往返、迁移幂等（跑两次字节完全一致）、篡改字节后解密失败且不崩、注销后文件不存在。
/// </para>
/// </summary>
internal static class CredentialStoreSelfTest
{
    /// <summary>
    /// 环境变量开关。
    /// </summary>
    internal const string EnvName = "BILICOPILOT_CREDENTIAL_SELFTEST";

    private const string FakeCookieJson =
        "{\"SESSDATA\":\"TEST_TOKEN_PLACEHOLDER\",\"bili_jct\":\"TEST_CSRF_PLACEHOLDER\",\"DedeUserID\":\"10000\"}";

    private const string FakeTokenJson =
        "{\"mid\":10000,\"access_token\":\"TEST_ACCESS_TOKEN_PLACEHOLDER\",\"refresh_token\":\"TEST_REFRESH_TOKEN_PLACEHOLDER\"}";

    /// <summary>
    /// 环境变量打开时执行自检，把结论交给调用方（一行 PASS / FAIL）。
    /// </summary>
    /// <param name="sink">接收结论的回调，可为 null。</param>
    internal static void RunIfRequested(Action<string>? sink = null)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnvName), "1", StringComparison.Ordinal))
        {
            return;
        }

        string line;
        try
        {
            line = Run();
        }
        catch (Exception ex)
        {
            line = $"FAIL 凭据存储自检异常 {ex.GetType().Name}: {ex.Message}";
        }

        Console.WriteLine(line);
        sink?.Invoke(line);
    }

    /// <summary>
    /// 执行全部用例，返回一行结论。
    /// </summary>
    /// <returns><c>PASS ...</c> 或 <c>FAIL ...</c>。</returns>
    internal static string Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "bilicopilot-cred-selftest-" + Guid.NewGuid().ToString("N"));
        var failures = new List<string>();
        var passed = 0;

        void Check(string name, Func<bool> body)
        {
            try
            {
                if (body())
                {
                    passed++;
                }
                else
                {
                    failures.Add(name + "(断言为 false)");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{name}({ex.GetType().Name}: {ex.Message})");
            }
        }

        try
        {
            Directory.CreateDirectory(root);

            // 1. 加解密往返：写进去的字节读出来必须一模一样，且磁盘上不能出现明文。
            Check("roundtrip", () =>
            {
                var dir = Path.Combine(root, "roundtrip");
                var store = new CredentialFileStore(dir);
                var payload = Encoding.UTF8.GetBytes(FakeCookieJson);
                store.Write(CredentialPayloadKind.Cookies, payload);

                var path = store.GetPath(CredentialPayloadKind.Cookies);
                var raw = File.ReadAllBytes(path);
                if (!raw.AsSpan(0, 4).SequenceEqual("BCPK"u8))
                {
                    return false;
                }

                if (ContainsSubsequence(raw, Encoding.UTF8.GetBytes("TEST_TOKEN_PLACEHOLDER")))
                {
                    // 明文泄漏到磁盘 = 直接判失败。
                    return false;
                }

                var back = store.TryRead(CredentialPayloadKind.Cookies);
                return back is not null && back.AsSpan().SequenceEqual(payload);
            });

            // 2. 迁移幂等：连跑两次，第二次不能重写文件（DPAPI 每次加密都不同，字节相同即证明没重写）。
            Check("migration-idempotent", () =>
            {
                var dir = Path.Combine(root, "migration");
                var store = new CredentialFileStore(dir);
                var legacy = new MemoryLegacyCredentialSource();
                legacy.Set(LegacyCredentialMigration.LegacyCookiesKey, FakeCookieJson);
                legacy.Set(LegacyCredentialMigration.LegacyTokenKey, FakeTokenJson);

                var migration = new LegacyCredentialMigration(store, legacy);
                var first = migration.Run();
                if (first.Migrated != 2 || first.Failed != 0)
                {
                    return false;
                }

                if (legacy.Remaining != 0)
                {
                    return false;
                }

                var cookiesPath = store.GetPath(CredentialPayloadKind.Cookies);
                var tokenPath = store.GetPath(CredentialPayloadKind.Token);
                var cookiesBytes = File.ReadAllBytes(cookiesPath);
                var tokenBytes = File.ReadAllBytes(tokenPath);

                var second = migration.Run();
                if (second.Migrated != 0 || second.Failed != 0)
                {
                    return false;
                }

                if (!File.ReadAllBytes(cookiesPath).AsSpan().SequenceEqual(cookiesBytes)
                    || !File.ReadAllBytes(tokenPath).AsSpan().SequenceEqual(tokenBytes))
                {
                    // 第二次把密文又套了一层 / 重写了一遍。
                    return false;
                }

                var cookiesBack = store.TryRead(CredentialPayloadKind.Cookies);
                var tokenBack = store.TryRead(CredentialPayloadKind.Token);
                return cookiesBack is not null
                    && tokenBack is not null
                    && Encoding.UTF8.GetString(cookiesBack) == FakeCookieJson
                    && Encoding.UTF8.GetString(tokenBack) == FakeTokenJson
                    && File.Exists(store.GetBackupPath(CredentialPayloadKind.Cookies));
            });

            // 3. 篡改：改密文 / 改魔数都必须返回 null，且不抛异常、不崩溃。
            Check("tamper-safe", () =>
            {
                var dir = Path.Combine(root, "tamper");
                var store = new CredentialFileStore(dir);
                var payload = Encoding.UTF8.GetBytes(FakeCookieJson);
                store.Write(CredentialPayloadKind.Cookies, payload);

                var path = store.GetPath(CredentialPayloadKind.Cookies);

                // 3a. 翻转最后一个字节（密文尾部）。
                var raw = File.ReadAllBytes(path);
                raw[^1] ^= 0xFF;
                File.WriteAllBytes(path, raw);
                if (store.TryRead(CredentialPayloadKind.Cookies) is not null)
                {
                    return false;
                }

                // 3b. 破坏魔数。
                store.Write(CredentialPayloadKind.Cookies, payload);
                var raw2 = File.ReadAllBytes(path);
                raw2[0] = (byte)'X';
                File.WriteAllBytes(path, raw2);
                if (store.TryRead(CredentialPayloadKind.Cookies) is not null)
                {
                    return false;
                }

                // 3c. 截断成半截文件。
                store.Write(CredentialPayloadKind.Cookies, payload);
                var raw3 = File.ReadAllBytes(path);
                File.WriteAllBytes(path, raw3.AsSpan(0, raw3.Length / 2).ToArray());
                return store.TryRead(CredentialPayloadKind.Cookies) is null;
            });

            // 4. 注销：删完之后正式文件、备份、临时文件都不应该还在。
            Check("signout-cleanup", () =>
            {
                var dir = Path.Combine(root, "signout");
                var store = new CredentialFileStore(dir);
                store.Write(CredentialPayloadKind.Cookies, Encoding.UTF8.GetBytes(FakeCookieJson));
                store.WriteBackupCopy(CredentialPayloadKind.Cookies);
                store.Write(CredentialPayloadKind.Token, Encoding.UTF8.GetBytes(FakeTokenJson));

                if (!store.HasData(CredentialPayloadKind.Cookies) || !File.Exists(store.GetBackupPath(CredentialPayloadKind.Cookies)))
                {
                    return false;
                }

                store.Delete(CredentialPayloadKind.Cookies);
                store.Delete(CredentialPayloadKind.Token);

                return !File.Exists(store.GetPath(CredentialPayloadKind.Cookies))
                    && !File.Exists(store.GetBackupPath(CredentialPayloadKind.Cookies))
                    && !File.Exists(store.GetPath(CredentialPayloadKind.Token))
                    && !store.HasData(CredentialPayloadKind.Cookies)
                    && store.TryRead(CredentialPayloadKind.Cookies) is null;
            });
        }
        catch (Exception ex)
        {
            return $"FAIL 凭据存储自检异常 {ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, true);
                }
            }
            catch (IOException)
            {
                // 临时目录清不掉不影响结论。
            }
            catch (UnauthorizedAccessException)
            {
                // 同上。
            }
        }

        return failures.Count == 0
            ? "PASS 凭据存储自检 4/4（roundtrip / migration-idempotent / tamper-safe / signout-cleanup）"
            : $"FAIL 凭据存储自检 {passed}/4，失败：{string.Join("；", failures)}";
    }

    private static bool ContainsSubsequence(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
        => haystack.IndexOf(needle) >= 0;

    /// <summary>
    /// 自检用的旧格式来源：内存字典，行为和 <c>LocalSettings</c> 一致（键存在 → 读得到 → 删掉就没了）。
    /// </summary>
    private sealed class MemoryLegacyCredentialSource : ILegacyCredentialSource
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        internal int Remaining => _values.Count;

        internal void Set(string key, string value) => _values[key] = value;

        public bool TryRead(string key, out string? value)
            => _values.TryGetValue(key, out value);

        public void Remove(string key) => _values.Remove(key);
    }
}