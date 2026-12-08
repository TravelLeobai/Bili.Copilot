// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Models.Authorization;
using System.Security.Cryptography;
using System.Text.Json;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 访问令牌的加密存储实现，替换掉 BiliKernel 自带的 <c>WinUIBiliTokenResolver</c>。
/// <para>
/// 旧实现把 <see cref="BiliToken"/>（access_token / refresh_token / mid）明文序列化进
/// <c>LocalSettings</c>；这里改成 <c>LocalState\credentials.token.dat</c> 的 DPAPI 密文容器。
/// </para>
/// <para>
/// 缓存理由同 <see cref="DpapiCookiesResolver"/>：<see cref="GetToken"/> 在每次请求和每处
/// 登录态判断里被调用，不能每次都解一遍 DPAPI。缓存是实例字段，注销时清空。
/// </para>
/// </summary>
internal sealed class DpapiTokenResolver : IBiliTokenResolver
{
    private readonly CredentialFileStore _store;
    private readonly object _gate = new();

    private BiliToken? _cache;
    private bool _loaded;

    /// <summary>
    /// 构造。
    /// </summary>
    /// <param name="store">加密存储。</param>
    internal DpapiTokenResolver(CredentialFileStore store)
    {
        _store = store;
    }

    /// <inheritdoc/>
    public BiliToken GetToken()
    {
        lock (_gate)
        {
            EnsureLoaded();

            // 未登录时返回 null（调用方就是这么判断的，见 AppViewModel / StartupWindow）。
            return _cache!;
        }
    }

    /// <inheritdoc/>
    public void SaveToken(BiliToken token)
    {
        if (token is null || string.IsNullOrEmpty(token.AccessToken))
        {
            RemoveToken();
            return;
        }

        lock (_gate)
        {
            var buffer = JsonSerializer.SerializeToUtf8Bytes(token, CredentialJsonContext.Default.BiliToken);
            try
            {
                _store.Write(CredentialPayloadKind.Token, buffer);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
            }

            _cache = token;
            _loaded = true;
        }
    }

    /// <inheritdoc/>
    public void RemoveToken()
    {
        lock (_gate)
        {
            _cache = null;
            _loaded = true;
            _store.Delete(CredentialPayloadKind.Token);
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        var payload = _store.TryRead(CredentialPayloadKind.Token);
        if (payload is null)
        {
            _cache = null;
            return;
        }

        try
        {
            _cache = JsonSerializer.Deserialize(payload, CredentialJsonContext.Default.BiliToken);
        }
        catch (JsonException ex)
        {
            Serilog.Log.Warning("[凭据] 令牌负载反序列化失败：{Type}", ex.GetType().Name);
            _cache = null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }
}