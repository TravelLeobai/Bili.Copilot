// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers.Binary;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 凭据载体的类型。写进文件头，解密时必须和调用方期望的类型一致，
/// 防止把 token 文件当成 cookie 文件读出来（反过来也一样）。
/// </summary>
internal enum CredentialPayloadKind : byte
{
    /// <summary>
    /// 登录 Cookie 字典（SESSDATA / bili_jct / DedeUserID 等）。
    /// </summary>
    Cookies = 1,

    /// <summary>
    /// 访问令牌（access_token / refresh_token / mid）。
    /// </summary>
    Token = 2,
}

/// <summary>
/// 凭据落盘文件的包头。
/// <para>
/// 布局（共 <see cref="HeaderSize"/> 字节，全部小端）：
/// <list type="table">
/// <item><term>0..3</term><description>魔数 <c>BCPK</c>（Bili Copilot 凭据）</description></item>
/// <item><term>4</term><description>格式版本，当前 <see cref="CurrentVersion"/></description></item>
/// <item><term>5</term><description>算法标识，<see cref="AlgorithmDpapiCurrentUser"/> = Windows DPAPI 当前用户</description></item>
/// <item><term>6</term><description>载体类型，见 <see cref="CredentialPayloadKind"/></description></item>
/// <item><term>7</term><description>标志位，当前恒为 0</description></item>
/// <item><term>8..11</term><description>密文长度（UInt32）</description></item>
/// <item><term>12..15</term><description>写入时间（Unix 秒，UInt32，仅供诊断）</description></item>
/// </list>
/// 头部之后紧接密文，密文由 DPAPI 直接保护，不含任何自定义叠加层。
/// </para>
/// <para>
/// 换算法（例如以后换 AES-GCM + 机器绑定密钥）时新增一个算法标识，读取端按标识分派，
/// 老文件仍然可读；换布局时抬版本号即可。
/// </para>
/// </summary>
internal static class CredentialPackageFormat
{
    /// <summary>
    /// 头部长度。
    /// </summary>
    internal const int HeaderSize = 16;

    /// <summary>
    /// 当前写入的格式版本。
    /// </summary>
    internal const byte CurrentVersion = 1;

    /// <summary>
    /// 算法标识：Windows DPAPI（<c>DataProtectionScope.CurrentUser</c>）。
    /// </summary>
    internal const byte AlgorithmDpapiCurrentUser = 1;

    /// <summary>
    /// 密文长度上限，防止读到损坏的头部后按天文数字分配内存。
    /// </summary>
    internal const int MaxCipherBytes = 1024 * 1024;

    private static ReadOnlySpan<byte> Magic => "BCPK"u8;

    /// <summary>
    /// 写头部。
    /// </summary>
    /// <param name="destination">至少 <see cref="HeaderSize"/> 字节。</param>
    /// <param name="kind">载体类型。</param>
    /// <param name="cipherLength">随后的密文长度。</param>
    internal static void WriteHeader(Span<byte> destination, CredentialPayloadKind kind, int cipherLength)
    {
        Magic.CopyTo(destination);
        destination[4] = CurrentVersion;
        destination[5] = AlgorithmDpapiCurrentUser;
        destination[6] = (byte)kind;
        destination[7] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], (uint)cipherLength);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    /// <summary>
    /// 解析头部。任何一项不合法都返回 false，并把原因写进 <paramref name="error"/>。
    /// </summary>
    /// <param name="file">整个文件内容。</param>
    /// <param name="expected">调用方期望的载体类型。</param>
    /// <param name="header">解析结果。</param>
    /// <param name="error">失败原因（成功时为空串）。</param>
    /// <returns>头部合法且与文件长度自洽时为 true。</returns>
    internal static bool TryParseHeader(
        ReadOnlySpan<byte> file,
        CredentialPayloadKind expected,
        out CredentialPackageHeader header,
        out string error)
    {
        header = default;
        error = string.Empty;

        if (file.Length < HeaderSize)
        {
            error = $"文件长度 {file.Length} 不足头部 {HeaderSize} 字节";
            return false;
        }

        if (!file[..4].SequenceEqual(Magic))
        {
            error = "魔数不匹配（不是 BCPK 文件）";
            return false;
        }

        var version = file[4];
        if (version != CurrentVersion)
        {
            error = $"格式版本 {version} 不认识（当前只支持 {CurrentVersion}）";
            return false;
        }

        var algorithm = file[5];
        if (algorithm != AlgorithmDpapiCurrentUser)
        {
            error = $"算法标识 {algorithm} 不认识（当前只支持 {AlgorithmDpapiCurrentUser}）";
            return false;
        }

        var kind = (CredentialPayloadKind)file[6];
        if (kind != expected)
        {
            error = $"载体类型 {file[6]} 与期望 {expected} 不符";
            return false;
        }

        if (file[7] != 0)
        {
            error = $"保留字节非零（{file[7]}）";
            return false;
        }

        var cipherLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(file[8..]);
        if (cipherLength <= 0 || cipherLength > MaxCipherBytes)
        {
            error = $"密文长度 {cipherLength} 越界";
            return false;
        }

        if (file.Length != HeaderSize + cipherLength)
        {
            error = $"文件长度 {file.Length} 与头部声明不一致（应为 {HeaderSize + cipherLength}）";
            return false;
        }

        var created = BinaryPrimitives.ReadUInt32LittleEndian(file[12..]);
        header = new CredentialPackageHeader(version, algorithm, cipherLength, created);
        return true;
    }
}

/// <summary>
/// 解析出来的包头。
/// </summary>
internal readonly struct CredentialPackageHeader
{
    internal CredentialPackageHeader(byte version, byte algorithm, int cipherLength, long createdUnixSeconds)
    {
        Version = version;
        Algorithm = algorithm;
        CipherLength = cipherLength;
        CreatedUnixSeconds = createdUnixSeconds;
    }

    /// <summary>
    /// 格式版本。
    /// </summary>
    internal byte Version { get; }

    /// <summary>
    /// 算法标识。
    /// </summary>
    internal byte Algorithm { get; }

    /// <summary>
    /// 密文长度。
    /// </summary>
    internal int CipherLength { get; }

    /// <summary>
    /// 写入时间（Unix 秒）。
    /// </summary>
    internal long CreatedUnixSeconds { get; }
}