// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 旧凭据来源的 WinRT 实现：<c>ApplicationData.Current.LocalSettings</c>。
/// <para>
/// Richasy.BiliKernel 的 WinUI 解析器把 Cookie 字典和令牌当成明文 JSON 塞在这里
/// （键名 <c>CookiesKey</c> / <c>TokenKey</c>，落在 LocalState\settings.dat），
/// 迁移读完就把这两个键删掉。
/// </para>
/// </summary>
internal sealed class LegacyLocalSettingsCredentialSource : ILegacyCredentialSource
{
    private readonly Windows.Foundation.Collections.IPropertySet _values;

    /// <summary>
    /// 构造。
    /// </summary>
    /// <exception cref="InvalidOperationException">应用数据容器不可用（非打包环境等）。</exception>
    internal LegacyLocalSettingsCredentialSource()
    {
        var container = Windows.Storage.ApplicationData.Current.LocalSettings;
        _values = container.Values;
    }

    /// <inheritdoc/>
    public bool TryRead(string key, out string? value)
    {
        value = null;
        if (!_values.TryGetValue(key, out var raw) || raw is not string text || text.Length == 0)
        {
            return false;
        }

        value = text;
        return true;
    }

    /// <inheritdoc/>
    public void Remove(string key) => _values.Remove(key);
}