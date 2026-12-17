// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.WinUIKernel.Share.Toolkits;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 系统字体枚举.
/// <para>
/// 替代 WinUIKernel.Share 的 SharedFontToolkit：那边两个静态列表没有任何同步，启动时
/// AppViewModel.InitializeExternalAsync 与 PlayerViewModel(经由 DanmakuRenderViewModel 构造)会同时进来，
/// 一个线程在 Add/Sort、另一个在遍历 → List.Sort 抛 "Unable to sort ... IComparer.Compare() ...
/// inconsistent results" 或 IndexOutOfRangeException；异常经 AsyncRelayCommand 在 UI 线程重抛 →
/// 未处理异常 → CoreMessagingXP 0xc000027b（2026-12-17 四次启动崩溃的签名）.
/// </para>
/// <para>
/// 这里改成单飞 + 私有列表：全进程只枚举一次，异常自己兜住返回已取到的部分，不让字体列表失败带走进程.
/// </para>
/// </summary>
internal sealed class SafeFontToolkit : IFontToolkit
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static IReadOnlyList<SystemFont>? _cache;

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SystemFont>> GetFontsAsync(bool useWin2D = true)
    {
        if (_cache is { Count: > 0 })
        {
            return _cache;
        }

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cache is { Count: > 0 })
            {
                return _cache;
            }

            var fonts = await Task.Run(EnumerateFonts).ConfigureAwait(false);
            if (fonts.Count > 0)
            {
                _cache = fonts;
            }

            return fonts;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static List<SystemFont> EnumerateFonts()
    {
        var fonts = new List<SystemFont>();
        try
        {
            var cultureName = System.Globalization.CultureInfo.CurrentCulture.TwoLetterISOLanguageName.ToLowerInvariant();
            foreach (var face in Microsoft.Graphics.Canvas.Text.CanvasFontSet.GetSystemFontSet().Fonts)
            {
                if (face.IsSymbolFont)
                {
                    continue;
                }

                var familyNames = face.FamilyNames;
                var enName = familyNames.TryGetValue("en-us", out var en) ? en : string.Empty;
                var localName = familyNames
                    .Where(p => p.Key.StartsWith(cultureName, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Value)
                    .FirstOrDefault() ?? familyNames.Values.FirstOrDefault() ?? string.Empty;
                if (string.IsNullOrEmpty(localName))
                {
                    continue;
                }

                if (fonts.Any(p => p.LocalName == localName || p.EngName == enName))
                {
                    continue;
                }

                fonts.Add(new SystemFont
                {
                    LocalName = localName,
                    EngName = enName,
                });
            }

            fonts.Sort((a, b) => string.Compare(a.LocalName, b.LocalName, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "枚举系统字体失败（已忽略，使用已取到的 {Count} 个）", fonts.Count);
        }

        return fonts;
    }
}
