// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.Services;

/// <summary>
/// 界面字体：拉丁字族与中文字体分开设置（都从系统已安装字体里选），
/// 合成形如 "Segoe UI Variable, Microsoft YaHei UI" 的 FontFamily 回退链：
/// 拉丁字母与数字走选中的拉丁字族（Segoe UI Variable 还会按字号套光学尺寸），
/// 缺字形（中文等）时回落到选中的中文字体；任一字族找不到时由系统字体回退兜底.
/// </summary>
internal static class UiFontService
{
    public const string DefaultLatinFamily = "Segoe UI Variable";

    public const string DefaultChineseFamily = "Microsoft YaHei UI";

    public static string LatinFamily => Normalize(
        SettingsToolkit.ReadLocalSetting(SettingNames.UiLatinFontFamily, DefaultLatinFamily),
        DefaultLatinFamily);

    public static string ChineseFamily => Normalize(
        SettingsToolkit.ReadLocalSetting(SettingNames.UiChineseFontFamily, DefaultChineseFamily),
        DefaultChineseFamily);

    public static string CurrentFamilyString => BuildFamilyString(LatinFamily, ChineseFamily);

    /// <summary>把拉丁与中文两段拼成 FontFamily 回退链.</summary>
    public static string BuildFamilyString(string? latin, string? chinese)
    {
        latin = Normalize(latin, DefaultLatinFamily);
        chinese = Normalize(chinese, DefaultChineseFamily);

        // 用户选了某字族的一档光学命名实例（Text/Display/Micro/Small）也归一到基础字族，
        // 让 XAML/DirectWrite 按各处字号自动匹配 opsz.
        latin = OpticalSizeFont.ResolveBaseFamily(latin);
        chinese = OpticalSizeFont.ResolveBaseFamily(chinese);
        return string.Equals(latin, chinese, StringComparison.OrdinalIgnoreCase)
            ? latin
            : $"{latin}, {chinese}";
    }

    /// <summary>字体设置变更事件（界面字体或回退链更新后触发）.</summary>
    public static event EventHandler? FontChanged;

    /// <summary>启动时把保存的字体设置写进应用资源.</summary>
    public static void ApplyFromSettings() => Apply(CurrentFamilyString);

    /// <summary>
    /// 播放器左下角标题用的显示级字族：默认拉丁字族选 Segoe UI Variable Display（opsz 36 档），
    /// 其它带 opsz 轴的可变字体用基族并补中文回退；静态/无 opsz 轴字体回退到当前界面字体链，
    /// 保证非动态字体也能正常显示而不落到缺省字体.
    /// </summary>
    public static string ResolveDisplayFamilyString()
    {
        var latin = Normalize(
            SettingsToolkit.ReadLocalSetting(SettingNames.UiLatinFontFamily, DefaultLatinFamily),
            DefaultLatinFamily);
        var chinese = Normalize(
            SettingsToolkit.ReadLocalSetting(SettingNames.UiChineseFontFamily, DefaultChineseFamily),
            DefaultChineseFamily);
        var baseLatin = OpticalSizeFont.ResolveBaseFamily(latin);
        var baseChinese = OpticalSizeFont.ResolveBaseFamily(chinese);

        if (!string.Equals(baseLatin, OpticalSizeFont.DefaultLatinFamily, StringComparison.OrdinalIgnoreCase)
            && !DirectWriteOpsz.GetOpticalAxisRange(baseLatin).HasValue)
        {
            // 非动态/静态字族：没有 opsz 轴，直接用当前界面字体回退链，保持原字体外观.
            return BuildFamilyString(latin, chinese);
        }

        var displayLatin = string.Equals(baseLatin, OpticalSizeFont.DefaultLatinFamily, StringComparison.OrdinalIgnoreCase)
            ? OpticalSizeFont.DisplayFamily
            : baseLatin;
        var fallbacks = new List<string> { displayLatin };
        if (string.Equals(baseLatin, OpticalSizeFont.DefaultLatinFamily, StringComparison.OrdinalIgnoreCase))
        {
            // Display 命名实例缺失（旧系统）时退回基础可变族，再退回 Segoe UI 静态字体.
            fallbacks.Add(OpticalSizeFont.DefaultLatinFamily);
            fallbacks.Add("Segoe UI");
        }

        if (!fallbacks.Contains(baseChinese, StringComparer.OrdinalIgnoreCase))
        {
            fallbacks.Add(baseChinese);
        }

        return string.Join(", ", fallbacks);
    }

    /// <summary>
    /// 来源名称等小字用的光学字族：默认拉丁字族选 Segoe UI Variable Small（opsz 8，接近 micro/small）；
    /// 其它带 opsz 轴的可变字体用基族；静态/无 opsz 轴字体回退到当前界面字体链，避免落到缺省字体.
    /// </summary>
    public static string ResolveSmallFamilyString()
    {
        var latin = Normalize(
            SettingsToolkit.ReadLocalSetting(SettingNames.UiLatinFontFamily, DefaultLatinFamily),
            DefaultLatinFamily);
        var chinese = Normalize(
            SettingsToolkit.ReadLocalSetting(SettingNames.UiChineseFontFamily, DefaultChineseFamily),
            DefaultChineseFamily);
        var baseLatin = OpticalSizeFont.ResolveBaseFamily(latin);
        var baseChinese = OpticalSizeFont.ResolveBaseFamily(chinese);

        if (!string.Equals(baseLatin, OpticalSizeFont.DefaultLatinFamily, StringComparison.OrdinalIgnoreCase)
            && !DirectWriteOpsz.GetOpticalAxisRange(baseLatin).HasValue)
        {
            return BuildFamilyString(latin, chinese);
        }

        var smallLatin = string.Equals(baseLatin, OpticalSizeFont.DefaultLatinFamily, StringComparison.OrdinalIgnoreCase)
            ? OpticalSizeFont.SmallFamily
            : baseLatin;
        var fallbacks = new List<string> { smallLatin };
        if (string.Equals(baseLatin, OpticalSizeFont.DefaultLatinFamily, StringComparison.OrdinalIgnoreCase))
        {
            fallbacks.Add(OpticalSizeFont.DefaultLatinFamily);
            fallbacks.Add("Segoe UI");
        }

        if (!fallbacks.Contains(baseChinese, StringComparer.OrdinalIgnoreCase))
        {
            fallbacks.Add(baseChinese);
        }

        return string.Join(", ", fallbacks);
    }

    public static void Apply(string familyString)
    {
        try
        {
            var family = new FontFamily(familyString);
            if (Application.Current is not null)
            {
                // 控件默认字族（样式里用 ContentControlThemeFontFamily）；同时覆盖 XamlAutoFontFamily
                // 与 ContentDisplayFontFamily（卡片大标题等用它的样式此前一直停在默认 Segoe UI）.
                Application.Current.Resources["ContentControlThemeFontFamily"] = family;
                Application.Current.Resources["ContentDisplayFontFamily"] = family;
                Application.Current.Resources["XamlAutoFontFamily"] = family;
            }

            Serilog.Log.Information("界面字体：{Family}", familyString);
            FontChanged?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            // 字体名不合法/资源字典不可写：保持默认，不影响其它字体使用.
            Serilog.Log.Warning(ex, "应用界面字体失败，保持默认字体");
        }
    }

    private static string Normalize(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
}
