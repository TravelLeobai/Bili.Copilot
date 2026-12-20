// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.Services.Media;
using System.Runtime.Intrinsics;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// .NET 11 向量化改写的差分自检（<c>BILICOPILOT_VECTOR_SELFTEST=1</c> 时跑，正常启动零开销）。
/// <para>
/// 对 <see cref="DanmakuDensityCurveToolkit.MaxCount"/>（<c>Vector256.Unzip</c> 水平归约）与
/// <see cref="MediaSegmentIndex.BuildCumulativeBytes"/>（<c>Vector256.ConcatUpperLower</c> 块内前缀和）
/// 用固定种子生成随机输入，逐例与标量实现对比；任何一例不一致都以 <c>FAIL</c> 写入启动轨迹。
/// </para>
/// </summary>
internal static class VectorApiSelfTest
{
    private const string EnvName = "BILICOPILOT_VECTOR_SELFTEST";
    private const int Cases = 2000;

    /// <summary>
    /// 环境变量打开时执行自检并写启动轨迹.
    /// </summary>
    internal static void RunIfRequested()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(EnvName), "1", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            StartupTrace.Mark("vector-api-selftest", Run());
        }
        catch (Exception ex)
        {
            StartupTrace.Mark("vector-api-selftest", $"FAIL thrown {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 执行两项差分比较，返回一行结论.
    /// </summary>
    internal static string Run()
    {
        var random = new Random(20261220);
        for (var c = 0; c < Cases; c++)
        {
            var length = random.Next(0, 400);
            var values = new int[length];
            for (var i = 0; i < length; i++)
            {
                values[i] = random.Next(-1000, 100_000);
            }

            var expected = 0;
            foreach (var value in values)
            {
                if (value > expected)
                {
                    expected = value;
                }
            }

            var actual = DanmakuDensityCurveToolkit.MaxCount(values);
            if (actual != expected)
            {
                return $"FAIL max case #{c}: length={length} expected={expected} actual={actual} vector256={Vector256.IsHardwareAccelerated}";
            }
        }

        for (var c = 0; c < Cases; c++)
        {
            var length = random.Next(0, 400);
            var sizes = new long[length];
            var actual = new long[length];
            for (var i = 0; i < length; i++)
            {
                sizes[i] = random.NextInt64(0, 1_000_000_000);
            }

            MediaSegmentIndex.BuildCumulativeBytes(sizes, actual);
            var running = 0L;
            for (var i = 0; i < length; i++)
            {
                running += sizes[i];
                if (actual[i] != running)
                {
                    return $"FAIL prefix case #{c}: length={length} index={i} expected={running} actual={actual[i]} vector256={Vector256.IsHardwareAccelerated}";
                }
            }
        }

        return $"PASS max+prefix cases={Cases} vector256={Vector256.IsHardwareAccelerated}";
    }
}
