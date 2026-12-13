// Copyright (c) Bili Copilot. All rights reserved.

namespace Serilog;

/// <summary>
/// 供无 NuGet 依赖的 MediaCache.Tests 编译链接生产代码（NativeRangeMath）使用的最小日志桩.
/// </summary>
internal static class Log
{
    public static void Warning(string messageTemplate, params object?[] propertyValues)
    {
        _ = messageTemplate;
        _ = propertyValues;
    }
}
