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

    /// <summary>启动时把保存的字体设置写进应用资源.</summary>
    public static void ApplyFromSettings() => Apply(CurrentFamilyString);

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
