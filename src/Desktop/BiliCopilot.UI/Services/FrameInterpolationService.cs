// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Text;
using BiliCopilot.UI.Models.Constants;
using Microsoft.Extensions.Logging;
using Richasy.MpvKernel.Core;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 帧插值（补帧）的落地实现.
/// <para>
/// mpv 只暴露了少量强类型 setter（见 MpvClient），没有通用的 <c>set property</c>，
/// 但它给了 <c>LoadScriptAsync</c>——所以这里用「生成一小段 Lua 脚本 → 加载」的方式改
/// <c>video-sync</c> / <c>interpolation</c> / <c>vf</c>，不改动内核封装.
/// </para>
/// <para>
/// 三种模式：
/// <list type="bullet">
/// <item><see cref="FrameInterpolationMode.Off"/>：关掉插值并摘掉 RIFE 滤镜.</item>
/// <item><see cref="FrameInterpolationMode.Mpv"/>：mpv 内置补帧（display-resample + tscale），零依赖.</item>
/// <item><see cref="FrameInterpolationMode.Rife"/>：VapourSynth 的 core.rife（vs-rife-ncnn-vulkan）推理补帧.</item>
/// </list>
/// </para>
/// </summary>
internal static class FrameInterpolationService
{
    /// <summary>
    /// 把进程工作目录固定到应用目录.
    /// <para>
    /// 打包应用的 cwd 是 <c>C:\WINDOWS\system32</c>，而 mpv 的滤镜参数不能带盘符冒号
    /// （<c>model-path=E:/…</c> 会把 <c>E</c> 当成前一个参数的值，报 "Invalid parameter for
    /// enabled flag"）。所以模型只能用相对路径，而相对路径要成立，cwd 必须是应用目录.
    /// </para>
    /// </summary>
    static FrameInterpolationService()
    {
        try
        {
            var dir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(dir)
                && !string.Equals(Environment.CurrentDirectory, dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                Directory.SetCurrentDirectory(dir);
            }
        }
        catch
        {
            // 改不了就退到绝对路径（会带冒号，滤镜可能挂不上，但至少不崩）.
        }
    }
    /// <summary>
    /// 生成的 vpy 脚本文件名（放在脚本目录下）.
    /// </summary>
    private const string RifeScriptName = "bili-rife.vpy";

    /// <summary>
    /// 脚本目录里保留的文件上限（lua + vpy 一共），超出的按修改时间从旧到新删.
    /// </summary>
    private const int KeptScriptFiles = 12;

    /// <summary>
    /// RIFE 模型编号，取值见 styler00dollar/VapourSynth-RIFE-ncnn-Vulkan 的 plugin.cpp：
    /// 70 = v4.25-lite（显存占用小、实时性最好），19 = v4.4-fast，68 = v4.24-ensemble（质量最高、最慢）.
    /// </summary>
    private const int RifeModelLite = 70;

    /// <summary>
    /// 模型档位到 vs-rife 模型编号的映射（编号定义见 styler00dollar 的 plugin.cpp）：
    /// 19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble.
    /// </summary>
    private static readonly Dictionary<FrameInterpolationModel, int> RifeModelIds = new()
    {
        [FrameInterpolationModel.Lite] = 70,
        [FrameInterpolationModel.Fast] = 19,
        [FrameInterpolationModel.Quality] = 68,
    };

    /// <summary>
    /// 内置运行库目录名（跟随程序输出目录）.
    /// <para>
    /// 目录结构（由 <c>tools/fetch-vapoursynth.ps1</c> 生成）：
    /// <code>
    /// vapoursynth\
    ///   python.exe / python3xx.dll / VapourSynth.dll   ← VapourSynth 便携版 + 嵌入式 Python
    ///   vs-plugins\librife_windows_x86-64.dll          ← core.rife 插件
    ///   models\rife-v4.25-lite\*                        ← 模型
    /// </code>
    /// </para>
    /// </summary>
    private const string BundledRuntimeFolder = "vapoursynth";

    private static bool _bundledWired;

    /// <summary>
    /// 最近几条补帧相关事件（给「属性」面板显示用，最多留 6 条）.
    /// </summary>
    private static readonly Queue<string> RecentEventQueue = new();

    /// <summary>
    /// 当前运行的简短状态：滤镜是否真的在链上、有没有被判死.
    /// </summary>
    public static string RuntimeState { get; private set; } = "未启用";

    /// <summary>
    /// 最近一次成功应用的模式.
    /// </summary>
    public static FrameInterpolationMode LastMode { get; private set; } = FrameInterpolationMode.Off;

    /// <summary>
    /// 最近一次成功应用的倍数.
    /// </summary>
    public static int LastMultiplier { get; private set; } = 2;

    /// <summary>
    /// 最近一次成功应用的模型编号（19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble）.
    /// </summary>
    public static int LastModelId { get; private set; } = RifeModelLite;

    /// <summary>
    /// 最近一次成功应用时用的 Vulkan 设备序号（ncnn 的 gpu_id）.
    /// </summary>
    public static int LastGpuId { get; private set; }

    /// <summary>
    /// 最近一次补帧用的预处理高度（0 = 原始分辨率）.
    /// </summary>
    public static int LastPreScaleHeight { get; private set; }

    /// <summary>
    /// 最近一次补帧实际走的引擎（原生 vf_rife / VapourSynth），给「属性」面板显示.
    /// </summary>
    public static string LastEngine { get; private set; } = "未启用";
    /// <summary>
    /// 原生 vf_rife 的挂载回执文件路径：Lua 挂完滤镜后把 vf-metadata 写这里，
    /// C# 侧靠它判断「到底挂上了没有」—— 只看 LoadScriptAsync 有没有抛异常是不够的，
    /// mpv 的 vf add 是异步的，失败只会在日志里出现一行，命令本身照样返回成功.
    /// </summary>
    public static string NativeStatusPath { get; } = Path.Combine(ScriptDirectory, "rife-status.txt");

    /// <summary>
    /// 最近几条补帧事件（新的在前）.
    /// </summary>
    public static IReadOnlyList<string> RecentEvents => RecentEventQueue.Reverse().ToArray();

    /// <summary>
    /// 记一条补帧事件（写进「属性」面板的补帧日志，同时进 Serilog）.
    /// </summary>
    /// <param name="message">事件文本.</param>
    public static void Note(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss} {message}");
        RecentEventQueue.Enqueue(line);
        while (RecentEventQueue.Count > 6)
        {
            RecentEventQueue.Dequeue();
        }
    }

    /// <summary>
    /// 观察 mpv 日志里与补帧相关的行，更新运行状态.
    /// <para>
    /// RIFE 是否真的在跑，外部唯一能看到的信号就是 mpv 的这几句：
    /// 滤镜被建起来（无输出）、<c>Creating filter 'vapoursynth' failed</c>、
    /// <c>Disabling filter bili-rife because it has failed</c>、以及 Python 异常。
    /// </para>
    /// </summary>
    /// <param name="message">mpv 日志行.</param>
    public static void NoteMpvLog(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return;
        }

        if (message.Contains("Disabling filter bili-rife", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "滤镜被判死（已从链上摘除，画面回落到原帧率）";
            Note("mpv 禁用了 bili-rife 滤镜");
            return;
        }

        if (message.Contains("Creating filter 'vapoursynth' failed", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "VapourSynth 滤镜创建失败（运行库没被 mpv 找到）";
            Note("vapoursynth 滤镜创建失败");
            return;
        }

        if (message.Contains("Failed to load VapourSynth", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "加载 VSScript 失败（VSSCRIPT_PATH/PATH 未生效）";
            Note("加载 VapourSynth VSScript 失败");
            return;
        }

        if (message.Contains("vapoursynth.Error", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Python exception", StringComparison.OrdinalIgnoreCase))
        {
            RuntimeState = "脚本报错（看补帧日志里的 Python 异常）";
            Note(message.Length > 110 ? message[..110] : message);
        }
    }

    private static string ScriptDirectory
    {
        get
        {
            var dir = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "scripts");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// 内置运行库目录（不存在则为 null）.
    /// </summary>
    public static string? BundledRuntimePath
    {
        get
        {
            var dir = Path.Combine(AppContext.BaseDirectory, BundledRuntimeFolder);
            return Directory.Exists(dir) ? dir : null;
        }
    }

    /// <summary>
    /// 应用指定模式.
    /// </summary>
    /// <param name="client">mpv 客户端.</param>
    /// <param name="mode">目标模式.</param>
    /// <param name="factor">补帧倍数（仅 RIFE 生效）.</param>
    /// <param name="model">RIFE 模型档位（仅 RIFE 生效）.</param>
    /// <param name="gpuId">ncnn 的 Vulkan 设备序号（0 = 第一块，多卡机器用它指定 3070）.</param>
    /// <param name="preScaleHeight">补帧前把画面缩到这个高度（0 = 原始分辨率）.</param>
    /// <param name="logger">日志.</param>
    /// <returns>实际生效的模式（RIFE 不可用时会被降级成 <see cref="FrameInterpolationMode.Mpv"/>）.</returns>
    public static async Task<FrameInterpolationMode> ApplyAsync(
        MpvClient client,
        FrameInterpolationMode mode,
        FrameInterpolationFactor factor,
        FrameInterpolationModel model,
        int gpuId,
        int preScaleHeight,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(client);

        // 原生 vf_rife 在时不依赖 VapourSynth —— 之前这里无条件要求 VS 可用，会在新 dll 上把
        // 「RIFE」静默降级成内置补帧，用户看到勾上了其实没补（假开关之一）.
        if (mode == FrameInterpolationMode.Rife && !NativeRifeSupport.IsAvailable && !IsVapourSynthAvailable(out var reason))
        {
            logger?.LogWarning("帧插值：VapourSynth 不可用（{Reason}），本次改用 mpv 内置补帧", reason);
            Note("VapourSynth 不可用，已降级内置补帧：" + reason);
            mode = FrameInterpolationMode.Mpv;
        }

        var lua = mode switch
        {
            FrameInterpolationMode.Off => BuildOffScript(),
            FrameInterpolationMode.Mpv => BuildMpvInterpolationScript(),
            // 原生优先：libmpv 带 vf_rife（Richasy fork）且有 .onnx 模型时，不再起 VapourSynth/Python.
            // 判据是 dll 里的滤镜描述串，不是版本号 —— 换 dll 即切换路径，换回去自动退回 VS.
            _ => BuildRifeScriptCore(factor, model, gpuId, preScaleHeight, logger),
        };

        var path = Path.Combine(ScriptDirectory, string.Create(
            CultureInfo.InvariantCulture,
            $"bili-interp-{DateTime.UtcNow.Ticks}.lua"));
        await File.WriteAllTextAsync(path, lua, Encoding.UTF8).ConfigureAwait(false);

        await client.LoadScriptAsync(path).ConfigureAwait(false);
        // 回执校验：mpv 的 vf add 是异步的，命令返回成功不代表滤镜真挂上了（模型路径带盘符
        // 冒号时就是「命令成功、滤镜不进链」）。以 Lua 写回的 vf-metadata 为准；挂不上就把
        // 状态退回 Off，让菜单勾选和实际一致，而不是留一个假开关.
        if (mode == FrameInterpolationMode.Rife && NativeRifeSupport.IsAvailable)
        {
            var receipt = await WaitForNativeReceiptAsync(logger).ConfigureAwait(false);
            if (receipt is null || receipt.StartsWith("ok=0", StringComparison.Ordinal))
            {
                var detail = receipt ?? "无回执（Lua 没跑完或脚本没加载）";
                RuntimeState = "原生滤镜未生效：" + detail;
                LastEngine = "原生 vf_rife（未生效）";
                Note("原生补帧未生效：" + detail);
                logger?.LogWarning("帧插值：原生 vf_rife 未生效（{Detail}）", detail);
                return FrameInterpolationMode.Off;
            }

            // 适配器选错很常见：DirectML 的 device_id 是 IDXGIFactory 顺序，0 号通常是被
            // Optimus 接管的集显。这台机器上 gpu=1 落到 AMD Radeon 核显，推理慢到丢帧 700+。
            // 回执里能读到实际 gpu-name，落到集显就换 0 号再试一次.
            var gpuName = ExtractField(receipt, "gpu-name");
            if (gpuId != 0
                && gpuName.Length > 0
                && gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                && gpuName.Contains("Graphics", StringComparison.OrdinalIgnoreCase))
            {
                logger?.LogWarning("帧插值：原生 RIFE 选中了集显（{Gpu}），改用 0 号适配器重挂", gpuName);
                var retryLua = BuildRifeScriptCore(factor, model, 0, preScaleHeight, logger);
                var retryPath = Path.Combine(ScriptDirectory, string.Create(
                    CultureInfo.InvariantCulture,
                    $"bili-interp-{DateTime.UtcNow.Ticks}.lua"));
                await File.WriteAllTextAsync(retryPath, retryLua, Encoding.UTF8).ConfigureAwait(false);
                await client.LoadScriptAsync(retryPath).ConfigureAwait(false);
                var retryReceipt = await WaitForNativeReceiptAsync(logger).ConfigureAwait(false);
                if (retryReceipt is not null && retryReceipt.StartsWith("ok=1", StringComparison.Ordinal))
                {
                    receipt = retryReceipt;
                    gpuName = ExtractField(receipt, "gpu-name");
                    logger?.LogInformation("帧插值：换 0 号适配器后 gpu-name={Gpu}", gpuName);
                }
            }

            var src = ExtractField(receipt, "source-fps");
            var dst = ExtractField(receipt, "output-fps");
            var infer = ExtractField(receipt, "last-infer-ms");
            RuntimeState = (string.IsNullOrEmpty(src) && string.IsNullOrEmpty(dst))
                ? "RIFE 运行中（原生 DirectML）"
                : $"RIFE 运行中：{src} → {dst} fps，推理 {infer} ms";
            logger?.LogInformation("帧插值：原生回执 {Receipt}", receipt);
        }

        LastMode = mode;
        LastMultiplier = ToMultiplier(factor);
        LastModelId = ToModelId(model);
        LastGpuId = gpuId;
        LastPreScaleHeight = preScaleHeight;
        RuntimeState = mode switch
        {
            FrameInterpolationMode.Off => "已关闭",
            FrameInterpolationMode.Mpv => "mpv 内置补帧（无外部滤镜）",
            _ => "RIFE 已挂载，等待首帧",
        };
        Note($"应用 {mode} ×{LastMultiplier}");

        logger?.LogInformation(
            "帧插值：已应用 {Mode}（倍数 {Factor}，脚本 {File}）",
            mode,
            ToMultiplier(factor),
            Path.GetFileName(path));
        return mode;
    }

    /// <summary>
    /// 在程序启动时就要做的事：把内置 VapourSynth 的路径写进进程环境变量.
    /// <para>
    /// 时机很关键——mpv 用 CRT 的 <c>getenv("VSSCRIPT_PATH")</c> 找 vsscript.dll，
    /// 而 CRT 的环境副本在启动时就固定了；等用户点「RIFE」时才设置，mpv 读不到，
    /// 表现是 <c>Failed to load VapourSynth VSScript library: 0x7e</c>（找不到模块），
    /// 哪怕同一个 dll 手动 LoadLibrary 是成功的.
    /// </para>
    /// </summary>
    public static void PrepareBundledRuntime()
    {
        if (BundledRuntimePath is { } bundled)
        {
            IsVapourSynthAvailableCore(bundled, out _);
        }
    }

    /// <summary>
    /// 本机是否具备跑 RIFE 的条件（VapourSynth 运行库 + Python + core.rife 插件）.
    /// </summary>
    /// <param name="reason">不可用的原因（可用时为空）.</param>
    /// <returns>是否可用.</returns>
    public static bool IsVapourSynthAvailable(out string reason)
    {
        var candidates = new List<string>();

        if (BundledRuntimePath is { } bundled)
        {
            candidates.Add(bundled);
        }

        var envPath = Environment.GetEnvironmentVariable("VAPOURSYNTH_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            candidates.Add(envPath);
        }

        candidates.Add(AppContext.BaseDirectory);

        foreach (var dir in candidates.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)))
        {
            if (IsVapourSynthAvailableCore(dir, out reason))
            {
                return true;
            }
        }

        reason = "找不到 VapourSynth（vsscript.dll / python3x.dll）；可跑 tools/fetch-vapoursynth.ps1 或设 VAPOURSYNTH_PATH";
        return false;
    }

    /// <summary>
    /// 在指定目录里检查一套 VapourSynth，并在命中时把它接进环境变量.
    /// </summary>
    /// <param name="dir">候选根目录.</param>
    /// <param name="reason">不可用原因.</param>
    /// <returns>是否可用.</returns>
    private static bool IsVapourSynthAvailableCore(string dir, out string reason)
    {
        // 实际布局（VapourSynth R82 便携包 + wheel 安装后）：
        //   <root>\python.exe, python3xx.dll
        //   <root>\Lib\site-packages\vapoursynth\{libvapoursynth.dll, vsscript.dll, plugins\}
        // mpv 的 vapoursynth 滤镜认的是 vsscript.dll，所以判定以它为准.
        var vsDir = Path.Combine(dir, "Lib", "site-packages", "vapoursynth");
        if (!File.Exists(Path.Combine(vsDir, "vsscript.dll")))
        {
            reason = "缺少 vsscript.dll";
            return false;
        }

        if (!Directory.EnumerateFiles(dir, "python3*.dll", SearchOption.TopDirectoryOnly).Any())
        {
            reason = "缺少 python3x.dll";
            return false;
        }

        WireEnvironment(dir, vsDir);

        var plugin = Path.Combine(vsDir, "plugins", "librife_windows_x86-64.dll");
        if (!File.Exists(plugin))
        {
            reason = "缺少 core.rife 插件（Lib\\site-packages\\vapoursynth\\plugins\\librife_windows_x86-64.dll）";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// 把运行库目录写进进程环境变量，供 libmpv 在同进程里查找.
    /// <para>
    /// mpv 的 vapoursynth 滤镜在 Windows 上按 <c>VSSCRIPT_PATH</c> 找入口 dll，
    /// 找不到就直接判定滤镜不可用（日志里是一句 "VapourSynth not found"）.
    /// 所以这里除了 PATH，还要显式给出 vsscript.dll 的完整路径.
    /// </para>
    /// </summary>
    /// <param name="root">运行库根目录.</param>
    /// <param name="vsDir">vapoursynth 包目录.</param>
    private static void WireEnvironment(string root, string vsDir)
    {
        if (_bundledWired)
        {
            return;
        }

        _bundledWired = true;

        Environment.SetEnvironmentVariable("VAPOURSYNTH_PATH", root);
        Environment.SetEnvironmentVariable("VSSCRIPT_PATH", Path.Combine(vsDir, "vsscript.dll"));
        Environment.SetEnvironmentVariable("PYTHONHOME", root);

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var p in new[] { vsDir, root })
        {
            if (!path.Contains(p, StringComparison.OrdinalIgnoreCase))
            {
                path = p + Path.PathSeparator + path;
            }
        }

        Environment.SetEnvironmentVariable("PATH", path);
    }

    private static int ToModelId(FrameInterpolationModel model)
        => RifeModelIds.TryGetValue(model, out var id) ? id : RifeModelLite;

    private static int ToMultiplier(FrameInterpolationFactor factor) => factor switch
    {
        FrameInterpolationFactor.X3 => 3,
        FrameInterpolationFactor.X4 => 4,
        _ => 2,
    };

    private static string EnsureRifeScript(FrameInterpolationFactor factor, FrameInterpolationModel model, int gpuId, int preScaleHeight, ILogger? logger)
    {
        // 每次挂载用独立的 vpy 文件名：多个播放窗口共用一个 bili-rife.vpy 时，
        // 后写的那个会把前一个窗口正在用的脚本改掉（VS 是启动时读一次，改到一半可能读到半截文件）。
        var name = string.Create(
            CultureInfo.InvariantCulture,
            $"bili-rife-{DateTime.UtcNow.Ticks}.vpy");
        var path = Path.Combine(ScriptDirectory, name);
        File.WriteAllText(path, BuildRifeVpy(factor, model, gpuId, preScaleHeight), Encoding.UTF8);
        CleanupOldScripts();
        logger?.LogInformation(
            "帧插值：RIFE 脚本已写入 {Path}（倍数 {Factor}，模型 {Model}/{Id}）",
            path,
            ToMultiplier(factor),
            model,
            ToModelId(model));
        return path.Replace("\\", "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// 清掉历史脚本：每切一次参数就留一个 lua + 一个 vpy，跑一天能攒出上百个文件。
    /// 只保留最近 <see cref="KeptScriptFiles"/> 个，正在使用的那个在被 mpv 读进内存后就不再需要了。
    /// </summary>
    private static void CleanupOldScripts()
    {
        try
        {
            var dir = new DirectoryInfo(ScriptDirectory);
            var files = dir.GetFiles("bili-*")
                .OrderByDescending(p => p.LastWriteTimeUtc)
                .Skip(KeptScriptFiles)
                .ToList();
            foreach (var file in files)
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                    // 正在被 mpv 读取的文件删不掉，留着下次再清.
                }
            }
        }
        catch
        {
            // 清理失败不影响播放.
        }
    }

    private static string BuildRifeScriptCore(
        FrameInterpolationFactor factor,
        FrameInterpolationModel model,
        int gpuId,
        int preScaleHeight,
        ILogger? logger)
    {
        var multiplier = ToMultiplier(factor);

        // 原生优先：libmpv 里带 vf_rife（Richasy fork）且配好 .onnx 模型时，不再起 VapourSynth/Python ——
        // 解码帧直接留在 D3D11 里，省掉 hwdownload → RGBS → Vulkan → hwupload 这一整圈.
        var onnx = BiliCopilot.UI.Toolkits.SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.FrameInterpolationOnnxModel, string.Empty);
        if (string.IsNullOrWhiteSpace(onnx))
        {
            // 没在设置里指路径时，用随包的模型（Assets\libmpv\x64\models\rife.onnx，vs-mlrt rife/ 11 通道布局）.
            var bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "libmpv", "x64", "models", "rife.onnx");
            if (File.Exists(bundled))
            {
                onnx = bundled;
            }
        }
        // ⚠ 这条分支**没有在真机上验证过**：随包 libmpv 没有 vf_rife（探测恒为 false），
        // 所以它从没被执行过。写在这里是为了「换 dll 即用」，不能当成已完成的迁移。
        if (NativeRifeSupport.IsAvailable)
        {
            if (!string.IsNullOrWhiteSpace(onnx) && File.Exists(onnx))
            {
                LastEngine = "原生 vf_rife（ONNX/DirectML）";
                logger?.LogInformation("帧插值：走原生 vf_rife 路径（D3D11 帧直通，不经 VapourSynth）");
                Note($"原生补帧：{Path.GetFileName(onnx)} ×{multiplier}");
                return BuildNativeRifeScript(onnx, multiplier, gpuId, preScaleHeight, logger, NativeStatusPath);
            }

            LastEngine = "原生可用但缺模型（回退 VapourSynth）";
            Note("libmpv 带 vf_rife，但没配 .onnx 模型，本次仍走 VapourSynth");
            logger?.LogWarning("帧插值：检测到原生 rife 滤镜，但没找到 .onnx 模型（设置里没指、随包 models/rife.onnx 也没有），本次没有补帧");
        }
        else
        {
            LastEngine = "VapourSynth + vs-rife";
        }

        return BuildRifeScript(EnsureRifeScript(factor, model, gpuId, preScaleHeight, logger), multiplier);
    }

    /// <summary>
    /// 原生 vf_rife 的挂载脚本.
    /// <para>
    /// 选项名以 Richasy/mpv 的 <c>video/filter/vf_rife.c</c> 为准（<c>model-path</c> / <c>model-padding</c> /
    /// <c>multiplier</c> / <c>gpu-luid</c> / <c>scale</c> / <c>scene-threshold</c> / <c>static-threshold</c>），
    /// 不是 <c>model=</c> 那种猜测名。vf 参数里冒号和反斜杠都要转义，路径是绝对路径。
    /// </para>
    /// </summary>


    private static async Task<string?> WaitForNativeReceiptAsync(ILogger? logger)
    {
        try
        {
            if (File.Exists(NativeStatusPath))
            {
                File.Delete(NativeStatusPath);
            }

            // 1.5 秒是 Lua 侧的回读时点；再给 2.5 秒余量（首帧解码慢时会晚一些）.
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(150).ConfigureAwait(false);
                if (File.Exists(NativeStatusPath))
                {
                    var text = await File.ReadAllTextAsync(NativeStatusPath).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        return text.Trim();
                    }
                }
            }

            logger?.LogWarning("帧插值：等待原生回执超时（{Path}）", NativeStatusPath);
            return null;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "帧插值：读取原生回执失败");
            return null;
        }
    }

    private static string ExtractField(string receipt, string key)
    {
        foreach (var part in receipt.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith(key + "=", StringComparison.Ordinal))
            {
                return part[(key.Length + 1)..];
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// 把模型放到 mpv 的 ~~home 目录下（%APPDATA%\mpv\models\rife.onnx），返回可直接写进
    /// vf 规格的路径. 这样路径里没有盘符冒号，不需要任何转义 —— 实测带 "E\:" 的规格会被
    /// mpv 静默丢弃，滤镜根本不进链.
    /// </summary>
    private static string StageModelForMpv(string sourcePath)
    {
        // 关键约束（headless 实测）：model-path 里只要出现盘符冒号，整条 vf 规格就被 mpv 丢弃，
        // 滤镜根本不进链；"E\:"、"E\\:"、"file:///E:/..." 全部无效。ORT 也不认 ~~home/ 展开。
        // 唯一可行的是**相对路径**（相对于进程工作目录），里面既没有冒号也没有反斜杠。
        try
        {
            var rel = Path.GetRelativePath(Environment.CurrentDirectory, sourcePath)
                .Replace('\\', '/');
            if (!rel.Contains(':'))
            {
                return rel;
            }
        }
        catch
        {
            // 跨盘等情况下退到拷贝.
        }

        var fallback = Path.Combine(Environment.CurrentDirectory, "rife.onnx");
        try
        {
            if (!File.Exists(fallback) || new FileInfo(fallback).Length != new FileInfo(sourcePath).Length)
            {
                File.Copy(sourcePath, fallback, overwrite: true);
            }

            return "rife.onnx";
        }
        catch
        {
            return sourcePath.Replace("\\", "/");
        }
    }
    private static string BuildNativeRifeScript(string onnxPath, int multiplier, int gpuId, int preScaleHeight, ILogger? logger, string statusPath)
    {
        // 路径不能带盘符冒号：mpv 的滤镜参数用 ':' 分隔，Windows 绝对路径里的 "E:" 无论怎么
        // 转义（"E\:" 也不行，实测滤镜会被静默丢弃）都会让整条 vf 规格解析失败。
        // 走 mpv 自己的 ~~home/ 展开（= %APPDATA%\mpv），路径里既没有冒号也没有反斜杠。
        var staged = StageModelForMpv(onnxPath);
        logger?.LogInformation(
            "帧插值：原生 cwd={Cwd} 源模型={Source} 传给 mpv 的 model-path={Staged}",
            Environment.CurrentDirectory,
            onnxPath,
            staged);
        var escapedModel = staged;
        var escapedStatus = statusPath.Replace("\\", "\\\\");

        var scale = preScaleHeight <= 0 ? 1.0 : 0.5;
        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""
            -- Bili.Copilot 帧插值：原生 vf_rife（ONNX Runtime + DirectML）
            -- 原生路径不解码回内存：帧留在 D3D11 纹理上，由滤镜内部做 pack/unpack.
            local mp = require 'mp'
            pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
            -- 原生路径还在验证期：把 vf 相关的 info 日志放出来，日志里才能看到 'Creating filter' / metadata.
            pcall(function() mp.set_property('msg-level', 'vfilter=info,cplayer=info') end)
            pcall(function() mp.set_property('video-sync', 'display-resample') end)
            pcall(function() mp.set_property('interpolation', 'no') end)
            local spec = '@bili-rife:rife=enabled=yes'
                .. ':model-path={{escapedModel}}'
                .. ':multiplier={{multiplier}}'
                .. ':gpu={{gpuId}}'
                .. ':scale={{scale.ToString("F2", CultureInfo.InvariantCulture)}}'
                .. ':scene-threshold=0.35'
                .. ':static-threshold=0.01'
                .. ':hdr-passthrough=yes'
                .. ':nv12-input=yes'
            local function writeStatus(line)
                local f = io.open('{{escapedStatus}}', 'w')
                if f then f:write(line .. '\n'); f:close() end
            end
            local function vfNames()
                local vfs = mp.get_property_native('vf')
                local names = {}
                if vfs then for _, v in pairs(vfs) do names[#names + 1] = tostring(v.label or v.name) end end
                return table.concat(names, ',')
            end
            local attempts, maxAttempts = 0, 4
            local function tryMount()
                attempts = attempts + 1
                -- 用 append 语义（vf add 就是追加），排在已有滤镜之后：先让 VSR 放大，再补帧.
                pcall(function() mp.commandv('vf', 'add', spec) end)
                -- 2.5 秒再看：太早的话滤镜刚挂上还没吃到帧，metadata 里 src/output-fps 全是 0.
                mp.add_timeout(2.5, function()
                    local md = mp.get_property_native('vf-metadata/bili-rife')
                    if md then
                        local t = {}
                        for k, v in pairs(md) do t[#t + 1] = k .. '=' .. tostring(v) end
                        writeStatus('ok=1 attempts=' .. attempts .. ' ' .. table.concat(t, ' '))
                        mp.osd_message('帧插值：原生 RIFE ×{{multiplier}}', 2)
                        return
                    end
                    if attempts < maxAttempts then
                        -- 常见原因：VSR 之类的滤镜晚一步重设了整条 vf 链，把刚加的滤镜冲掉.
                        tryMount()
                        return
                    end
                    writeStatus('ok=0 attempts=' .. attempts .. ' reason=no-metadata vf=[' .. vfNames() .. ']')
                    mp.osd_message('帧插值：原生 RIFE 未生效', 3)
                end)
            end
            tryMount()
            if ok then
                mp.osd_message('帧插值：原生 RIFE ×{{multiplier}}', 2)
            else
                mp.osd_message('帧插值：原生 RIFE 挂载失败，已回退内置补帧', 3)
                pcall(function() mp.set_property('interpolation', 'yes') end)
                pcall(function() mp.set_property('tscale', 'oversample') end)
                mp.log('error', tostring(err))
            end
            """);
    }
    private static string BuildOffScript() => """
        -- Bili.Copilot 帧插值：关闭
        local mp = require 'mp'
        pcall(function() mp.set_property('interpolation', 'no') end)
        pcall(function() mp.set_property('video-sync', 'audio') end)
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        mp.osd_message('帧插值：关闭', 2)

        """;

    private static string BuildMpvInterpolationScript() => """
        -- Bili.Copilot 帧插值：mpv 内置补帧
        -- display-resample 让视频按显示刷新率重采样，interpolation=yes 打开时间轴插值，
        -- tscale 决定中间帧怎么算（oversample 最锐、mitchell 最柔）.
        -- 这一档没有「倍数」概念：输出帧率由显示器刷新率决定.
        local mp = require 'mp'
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        pcall(function() mp.set_property('video-sync', 'display-resample') end)
        pcall(function() mp.set_property('interpolation', 'yes') end)
        pcall(function() mp.set_property('tscale', 'oversample') end)
        pcall(function() mp.set_property('video-sync-max-video-change', '5') end)
        pcall(function() mp.set_property('video-sync-max-audio-change', '0.125') end)
        mp.osd_message('帧插值：mpv 内置补帧', 2)

        """;

    private static string BuildRifeScript(string vpyPath, int multiplier) => string.Create(
        CultureInfo.InvariantCulture,
        $$"""
        -- Bili.Copilot 帧插值：RIFE（VapourSynth / core.rife）
        -- vs-rife 会在 GPU 上推理中间帧；这里用 vf 标签 @bili-rife，方便关闭时精确摘掉.
        local mp = require 'mp'
        pcall(function() mp.commandv('vf', 'remove', '@bili-rife') end)
        pcall(function() mp.set_property('video-sync', 'display-resample') end)
        -- RIFE 已经负责造中间帧，mpv 自己再来一次插值等于重复劳动：
        -- 两套插值同时开着时 GPU 会先被 mpv 的 tscale 吃掉一截，然后 RIFE 追不上 → 掉帧。
        -- HyperMPV 的 [vsync_auto] profile 也是这个思路（fps > 32 就关掉 mpv 插值）.
        pcall(function() mp.set_property('interpolation', 'no') end)
        local ok, err = pcall(function()
            mp.commandv('vf', 'add', '@bili-rife:vapoursynth=file={{vpyPath}}')
        end)
        if ok then
            mp.osd_message('帧插值：RIFE ×{{multiplier}}', 2)
        else
            mp.osd_message('帧插值：RIFE 挂载失败，已回退内置补帧', 3)
            pcall(function() mp.set_property('interpolation', 'yes') end)
            pcall(function() mp.set_property('tscale', 'oversample') end)
            mp.log('error', tostring(err))
        end

        """);

    /// <summary>
    /// RIFE 的 VapourSynth 脚本：按用户选的倍数插帧.
    /// </summary>
    private static string BuildRifeVpy(FrameInterpolationFactor factor, FrameInterpolationModel model, int gpuId, int preScaleHeight) => string.Create(
        CultureInfo.InvariantCulture,
        $$"""
        # Bili.Copilot RIFE 补帧脚本（VapourSynth + vs-rife-ncnn-vulkan）
        # 依赖：VapourSynth R55+、core.rife（styler00dollar/VapourSynth-RIFE-ncnn-Vulkan）及其模型目录
        import vapoursynth as vs

        core = vs.core

        clip = video_in

        # mpv 喂进来的 video_in 没有帧率（VapourSynth 滤镜是流式源），
        # 直接给 RIFE 传 fps_num/fps_den 会报
        #   RIFE: clip does not have a valid frame rate and hence fps_num and fps_den cannot be used
        # 所以先用 mpv 提供的 container_fps 打上帧率（社区脚本一律这么写），拿不到再按 29.97 兜底.
        fps = container_fps if container_fps and container_fps > 0.1 else 30000.0 / 1001.0
        num = int(fps * 1e8)
        den = int(1e8)
        clip = core.std.AssumeFPS(clip, fpsnum=num, fpsden=den)

        # 倍数在界面上选：2 = 插一倍（帧数 ×2），3 = 插两倍，4 = 插三倍.
        factor = {{ToMultiplier(factor)}}

        # 预处理高度：RIFE 的成本按像素数走 —— 1080p 降到 720p 只剩约 45% 的工作量
        # （HyperMPV 里这个开关叫 H_Pre，卡了就往下调）。0 表示保持原始分辨率.
        orig_w, orig_h = clip.width, clip.height
        pre = {{preScaleHeight}}
        if pre > 0 and clip.height > pre:
            # 只降「推理分辨率」，不降输出：补完再缩回原始尺寸，画质不偷偷变差.
            new_w = int(clip.width * pre / clip.height / 2) * 2
            clip = core.resize.Bicubic(clip, width=new_w, height=pre)

        # RIFE 只吃「32 位浮点 RGB」：直接喂 YUV 会报
        #   vapoursynth.Error: RIFE: only constant RGB format 32 bit float input supported
        # 所以先转到 RGBS，补完再转回源格式.
        #
        # 矩阵不要写死 709：HDR 是 BT.2020（_Matrix=9），SD 常见 BT.601（5/6），
        # 硬按 709 转过去再转回来，颜色会偏（尤其是 HDR 转 RGB 那一步会把 BT.2020 当 709）.
        # mpv 会把源色彩信息作为帧属性传给 VapourSynth，这里读第一帧的 _Matrix 再映射成 VS 的矩阵名.
        src_format = clip.format.id
        matrix = '709'
        try:
            _m = int(clip.get_frame(0).props.get('_Matrix', 1))
            matrix = {1: '709', 5: '470bg', 6: '170m', 9: '2020ncl', 10: '2020cl'}.get(_m, '709')
        except Exception:
            pass
        clip = core.resize.Bicubic(clip, format=vs.RGBS, matrix_in_s=matrix)

        # model={{ToModelId(model)}}：19 = v4.4-fast，70 = v4.25-lite，68 = v4.24-ensemble；
        # 换模型走「右键 → 帧插值 → 补帧模型」，不用改这里.
        clip = core.rife.RIFE(
            clip,
            model={{ToModelId(model)}},
            fps_num=num * factor,
            fps_den=den,
            sc=True,
            gpu_id={{gpuId}},
            gpu_thread=2)

        clip = core.resize.Bicubic(clip, format=src_format, matrix_s=matrix)
        # 推理时缩过就先转回源格式，再缩回原始尺寸（画质归位，补帧只省算力不改分辨率）.
        if pre > 0 and (orig_w != clip.width or orig_h != clip.height):
            clip = core.resize.Bicubic(clip, width=orig_w, height=orig_h, matrix_s=matrix)
        clip.set_output()

        """);
}
