// Copyright (c) Bili Copilot. All rights reserved.

using System.Security.Cryptography;
using System.Text;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// DPAPI 加解密。全部凭据（Cookie 字典 / 访问令牌）都走这里，只有一条路径，没有明文降级分支。
/// <para>
/// 使用 <see cref="DataProtectionScope.CurrentUser"/>：密钥绑定到当前 Windows 用户，
/// 换个用户或换台机器都解不开——这是有意为之，凭据不跨机器迁移。
/// </para>
/// <para>
/// 附加熵（entropy）是固定的域分隔串，不是秘密：它的作用是让别的程序即使拿到同一个用户上下文，
/// 也不能把本应用的文件丢给 <c>ProtectedData.Unprotect</c> 直接解出来。
/// </para>
/// </summary>
internal static class DpapiCredentialCipher
{
    /// <summary>
    /// 附加熵。改这个串等于让所有已落盘的凭据作废，非必要不要动。
    /// </summary>
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BiliCopilot.CredentialStore.v1");

    /// <summary>
    /// 非 Windows 平台直接失败。本应用只跑 Windows，这里保留一条显式路径，
    /// 免得哪天有人把存储层挪到别的平台时悄悄退化成明文。
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">当前平台没有 DPAPI。</exception>
    internal static void EnsureSupported()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        throw new PlatformNotSupportedException(
            "登录凭据使用 Windows DPAPI（ProtectedData / CurrentUser）加密，当前平台没有 DPAPI；"
            + "存储层不会降级为明文，请只在 Windows 上运行。");
    }

    /// <summary>
    /// 加密。入参缓冲区在返回前会被清零。
    /// </summary>
    /// <param name="plaintext">明文负载（JSON 字节）。</param>
    /// <returns>DPAPI 密文。</returns>
    /// <exception cref="PlatformNotSupportedException">当前平台没有 DPAPI。</exception>
    internal static byte[] Protect(ReadOnlySpan<byte> plaintext)
    {
        EnsureSupported();

        var buffer = plaintext.ToArray();
        try
        {
            try
            {
                return ProtectedData.Protect(buffer, Entropy, DataProtectionScope.CurrentUser);
            }
            catch (PlatformNotSupportedException ex)
            {
                // ProtectedData 自己也可能在非 Windows 目标上抛这个，统一换成带说明的异常。
                throw new PlatformNotSupportedException(
                    "Windows DPAPI 不可用，凭据无法加密；存储层不会降级为明文。",
                    ex);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>
    /// 解密。任何失败（密文被改、换用户、格式不符）都返回 false，不抛异常——调用方按“未登录”处理。
    /// </summary>
    /// <param name="cipher">DPAPI 密文。</param>
    /// <param name="plaintext">解密结果（失败时为 null）。</param>
    /// <param name="error">失败原因（成功时为空串）。不含明文内容。</param>
    /// <returns>成功为 true。</returns>
    internal static bool TryUnprotect(ReadOnlySpan<byte> cipher, out byte[]? plaintext, out string error)
    {
        plaintext = null;
        error = string.Empty;

        if (!OperatingSystem.IsWindows())
        {
            error = "当前平台不支持 Windows DPAPI";
            return false;
        }

        if (cipher.IsEmpty)
        {
            error = "密文为空";
            return false;
        }

        var buffer = cipher.ToArray();
        try
        {
            plaintext = ProtectedData.Unprotect(buffer, Entropy, DataProtectionScope.CurrentUser);
            return true;
        }
        catch (CryptographicException ex)
        {
            error = "CryptographicException: " + ex.Message;
            return false;
        }
        catch (PlatformNotSupportedException ex)
        {
            error = "PlatformNotSupportedException: " + ex.Message;
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }
}