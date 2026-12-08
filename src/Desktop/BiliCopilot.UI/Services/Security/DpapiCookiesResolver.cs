// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Bili.Authorization;
using System.Text;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 登录 Cookie 的加密存储实现，替换掉 BiliKernel 自带的 <c>WinUIBiliCookiesResolver</c>。
/// <para>
/// 对外行为与旧实现完全一致（同一个 <see cref="IBiliCookiesResolver"/> 接口），
/// 只有“落盘/读取”这一层换成了 DPAPI + BCPK 文件：
/// 旧实现把明文 JSON 塞进 <c>LocalSettings</c>（<c>settings.dat</c>），这里改成
/// <c>LocalState\credentials.cookies.dat</c> 的密文容器。
/// </para>
/// <para>
/// 解密结果是进程内缓存，不做静态持有：<see cref="GetCookieString"/> 处在每个请求的必经路径上，
/// 每次调用都走一遍 DPAPI 会把网络请求变成磁盘 + 加密操作；缓存随实例存活，
/// <see cref="RemoveCookies"/>（注销 / 换号）时立即丢弃并删除文件。
/// </para>
/// </summary>
internal sealed class DpapiCookiesResolver : IBiliCookiesResolver
{
    private readonly CredentialFileStore _store;
    private readonly object _gate = new();

    private Dictionary<string, string>? _cache;
    private bool _loaded;

    /// <summary>
    /// 构造。
    /// </summary>
    /// <param name="store">加密存储。</param>
    internal DpapiCookiesResolver(CredentialFileStore store)
    {
        _store = store;
    }

    /// <inheritdoc/>
    public IDictionary<string, string> GetCookies()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _cache is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(_cache, StringComparer.Ordinal);
        }
    }

    /// <inheritdoc/>
    public string GetCookieString()
    {
        var cookies = GetCookies();
        if (cookies.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();
        foreach (var pair in cookies)
        {
            if (builder.Length > 0)
            {
                builder.Append("; ");
            }

            builder.Append(pair.Key).Append('=').Append(pair.Value);
        }

        return builder.ToString();
    }

    /// <inheritdoc/>
    public void SaveCookies(IDictionary<string, string> cookies)
    {
        if (cookies is null || cookies.Count == 0)
        {
            RemoveCookies();
            return;
        }

        lock (_gate)
        {
            var buffer = JsonSerializer.SerializeToUtf8Bytes(cookies, CredentialJsonContext.Default.DictionaryStringString);
            try
            {
                _store.Write(CredentialPayloadKind.Cookies, buffer);
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(buffer);
            }

            _cache = new Dictionary<string, string>(cookies, StringComparer.Ordinal);
            _loaded = true;
        }
    }

    /// <inheritdoc/>
    public void RemoveCookies()
    {
        lock (_gate)
        {
            _cache = null;
            _loaded = true;
            _store.Delete(CredentialPayloadKind.Cookies);
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        var payload = _store.TryRead(CredentialPayloadKind.Cookies);
        if (payload is null)
        {
            _cache = null;
            return;
        }

        try
        {
            _cache = JsonSerializer.Deserialize(payload, CredentialJsonContext.Default.DictionaryStringString);
        }
        catch (JsonException ex)
        {
            // 内容坏了按未登录处理，不把异常抛给网络层。
            Serilog.Log.Warning("[凭据] Cookie 负载反序列化失败：{Type}", ex.GetType().Name);
            _cache = null;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(payload);
        }
    }
}