// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>
/// 供纯控制台测试工程 <c>MediaCache.Tests</c> 独立编译 <c>MediaBufferProxy</c>/<c>MediaPrefetchService</c> 使用的最小占位实现.
/// </summary>
internal static class Http3Experiment
{
    public static HttpMessageHandler WrapHandler(HttpMessageHandler inner) => inner;

    public static void ApplyClientDefaults(HttpClient client)
    {
    }
}
