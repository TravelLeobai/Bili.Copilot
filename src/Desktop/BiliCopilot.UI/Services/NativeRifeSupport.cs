// Copyright (c) Bili Copilot. All rights reserved.

using System.Runtime.InteropServices;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 原生 RIFE（mpv 的 <c>vf_rife</c> 滤镜）可用性探测.
/// <para>
/// 本仓库当前随包发布的 libmpv-2.dll 是 **0.41.0-1421-ga687796d9 / client API 2.6**，
/// 里面没有 rife 滤镜（也搜不到 ONNX/DirectML 依赖）。Richasy/mpv 的 fork 才带
/// <c>vf_rife</c>（ONNX Runtime + DirectML，D3D11 帧直通），但该 fork **没有发布二进制**，
/// 只有 30 天的 Actions artifact，需要自建或等上游给下载地址。
/// </para>
/// <para>
/// 所以这里做成「运行时探测」：把带 rife 的 libmpv-2.dll 换进 Assets\libmpv\x64\ 之后，
/// 应用会自动走原生路径（不再起 VapourSynth/Python），换回去又自动退回 VS 路径。
/// 判据是 libmpv-2.dll 里那条滤镜描述串 "RIFE frame interpolation (DirectML)"，比版本号可靠。
/// </para>
/// </summary>
internal static class NativeRifeSupport
{
    private const string Marker = "RIFE frame interpolation (DirectML)";

    private static bool? _available;
    private static string? _mpvPath;

    /// <summary>
    /// 当前随包的 libmpv 是否带原生 rife 滤镜.
    /// </summary>
    public static bool IsAvailable
    {
        get
        {
            _available ??= Probe();
            return _available.Value;
        }
    }

    /// <summary>
    /// 探测用的 libmpv 路径（日志/面板显示用）.
    /// </summary>
    public static string? MpvLibraryPath => _mpvPath;

    /// <summary>
    /// 重新探测（换了 dll 之后调用）.
    /// </summary>
    public static void Reset() => _available = null;

    private static bool Probe()
    {
        foreach (var candidate in EnumerateCandidates())
        {
            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }

                _mpvPath = candidate;

                // 只读前面一段：滤镜描述串在只读数据段，没必要整块 116MB 读进内存两遍.
                using var stream = File.OpenRead(candidate);
                var length = (int)Math.Min(stream.Length, 64L * 1024 * 1024);
                var buffer = new byte[length];
                var read = 0;
                while (read < length)
                {
                    var n = stream.Read(buffer, read, length - read);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                var text = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
                if (text.Contains(Marker, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch
            {
                // 读不到就算没有，不影响其它路径.
            }
        }

        return false;
    }

    private static IEnumerable<string> EnumerateCandidates()
    {
        // 1. 进程里已经加载的那份（最准：实际用的就是它）.
        foreach (var module in Modules())
        {
            yield return module;
        }

        // 2. 随包的 Assets\libmpv\x64\.
        yield return Path.Combine(AppContext.BaseDirectory, "Assets", "libmpv", "x64", "libmpv-2.dll");
        yield return Path.Combine(AppContext.BaseDirectory, "libmpv-2.dll");
    }

    private static IEnumerable<string> Modules()
    {
        IntPtr snapshot = IntPtr.Zero;
        try
        {
            // 用工具帮助枚举已加载模块：拿不到就安静跳过（这里失败不该影响播放）.
            var process = System.Diagnostics.Process.GetCurrentProcess();
            foreach (System.Diagnostics.ProcessModule module in process.Modules)
            {
                if (module.ModuleName.Contains("libmpv", StringComparison.OrdinalIgnoreCase))
                {
                    yield return module.FileName;
                }
            }
        }
        finally
        {
            _ = snapshot;
        }
    }
}