// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.CompilerServices;

namespace BiliCopilot.UI.Services.Sponsor;

/// <summary>
/// 空降助手清单缓存的路径注入.
/// <para>
/// 为什么要在模块初始化里做：<see cref="SponsorServerRegistry"/> 刻意不引用任何 WinRT 应用数据 API
/// （否则测试工程无法直接编译它），但缓存路径只有包身份下才拿得到。
/// 这里用 <see cref="ModuleInitializerAttribute"/> 在程序集加载时把路径塞进去，
/// 保证第一次访问 <see cref="SponsorServerRegistry.Shared"/> 之前就已经设好.
/// </para>
/// </summary>
internal static class SponsorServerRegistryBootstrap
{
    /// <summary>
    /// 程序集加载时执行.
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize() => SponsorServerRegistry.ConfigureSharedCachePath(ResolveCachePath());

    private static string? ResolveCachePath()
    {
        try
        {
            return Path.Combine(
                Windows.Storage.ApplicationData.Current.LocalFolder.Path,
                "SponsorBlock",
                "ota-servers.json");
        }
        catch
        {
            // 没有包身份（设计器/测试宿主）：不落盘，纯内存清单.
            return null;
        }
    }
}