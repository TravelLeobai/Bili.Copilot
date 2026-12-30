// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 画质解锁额度卡片：主服务器（MXD）与 bilihelper 两个来源分两列显示已用/剩余额度.
/// </summary>
internal sealed class QualityUnlockQuotaCard : Component
{
    private int _version;

    public override Element Render()
    {
        var (version, setVersion) = UseState(0);
        _ = version;
        UseEffect(() =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            void OnQuotaChanged(object? sender, EventArgs e)
            {
                if (dispatcher is null)
                {
                    setVersion(++_version);
                    return;
                }

                dispatcher.TryEnqueue(() => setVersion(++_version));
            }

            void OnFontChanged(object? sender, EventArgs e)
            {
                if (dispatcher is null)
                {
                    setVersion(++_version);
                    return;
                }

                dispatcher.TryEnqueue(() => setVersion(++_version));
            }

            QualityUnlockService.QuotaChanged += OnQuotaChanged;
            UiFontService.FontChanged += OnFontChanged;
            _ = QualityUnlockService.RefreshQuotaAsync();
            return () =>
            {
                QualityUnlockService.QuotaChanged -= OnQuotaChanged;
                UiFontService.FontChanged -= OnFontChanged;
            };
        }, []);

        var bodyFamily = UiFontService.CurrentFamilyString;
        var sourceFamily = UiFontService.ResolveSmallFamilyString();
        var displayFamily = UiFontService.ResolveDisplayFamilyString();

        return Grid(
                columns: [GridSize.Auto, GridSize.Star()],
                rows: [GridSize.Auto, GridSize.Auto],
                new XamlHostElement(
                        () => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Gauge },
                        _ => { })
                    .Grid(row: 0, column: 0)
                    .VAlign(VerticalAlignment.Center)
                    .Margin(0, 0, 16, 0),
                Grid(
                        columns: [GridSize.Star(), GridSize.Auto],
                        rows: [GridSize.Auto],
                        TextBlock("画质解锁额度").FontSize(14).SemiBold().FontFamily(bodyFamily).Grid(row: 0, column: 0),
                        BuildRefreshButton().Grid(row: 0, column: 1))
                    .Grid(row: 0, column: 1)
                    .VAlign(VerticalAlignment.Center),
                Grid(
                        columns: [GridSize.Star(), GridSize.Star()],
                        rows: [GridSize.Auto],
                        BuildSourceColumn(
                                "MXD",
                                QualityUnlockService.QuotaTotal,
                                QualityUnlockService.QuotaUsed,
                                QualityUnlockService.QuotaUnlimited,
                                QualityUnlockService.QuotaUpdatedAt,
                                available: true,
                                QualityUnlockService.QuotaCoinResetAvailable,
                                sourceFamily,
                                displayFamily,
                                bodyFamily)
                            .Margin(0, 0, 16, 0)
                            .Grid(row: 0, column: 0),
                        BuildSourceColumn(
                                "bilihelper.cv",
                                QualityUnlockService.BackupQuotaTotal,
                                QualityUnlockService.BackupQuotaUsed,
                                QualityUnlockService.BackupQuotaUnlimited,
                                QualityUnlockService.BackupQuotaUpdatedAt,
                                QualityUnlockService.BackupQuotaAvailable,
                                coinResetAvailable: false,
                                sourceFamily,
                                displayFamily,
                                bodyFamily,
                                isBackup: true)
                            .Grid(row: 0, column: 1))
                    .Grid(row: 1, column: 1)
                    .Margin(0, 8, 0, 0))
            .Padding(16, 12, 16, 12)
            .CornerRadius(6)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .AutomationName("画质解锁额度");
    }

    private static Element BuildSourceColumn(
        string source,
        int total,
        int used,
        bool unlimited,
        DateTimeOffset updated,
        bool available,
        bool coinResetAvailable,
        string sourceFamily,
        string displayFamily,
        string bodyFamily,
        bool isBackup = false)
    {
        if (!available)
        {
            return VStack(
                4,
                TextBlock(source).FontSize(13).SemiBold().Opacity(0.72).FontFamily(sourceFamily),
                TextBlock("尚未查询").FontSize(20).SemiBold().Opacity(0.7).FontFamily(displayFamily),
                TextBlock("点击右上角刷新获取该来源额度").FontSize(12).Opacity(0.55).FontFamily(bodyFamily));
        }

        var safeTotal = Math.Max(1, total);
        var safeUsed = Math.Clamp(used, 0, safeTotal);
        var remaining = Math.Max(0, safeTotal - safeUsed);
        var percent = unlimited ? 0 : Math.Clamp(safeUsed * 100d / safeTotal, 0, 100);
        var isFull = !unlimited && safeUsed >= safeTotal;
        var title = unlimited ? "不限次数" : isBackup ? $"{safeTotal} 次" : $"{safeTotal} 次/日";
        var usedText = unlimited ? "当前账号解析次数不限" : $"已使用 {safeUsed} 次";
        var remainText = unlimited ? "剩余不限" : $"剩余 {remaining} 次";
        var updatedText = updated == DateTimeOffset.MinValue
            ? "尚未同步"
            : $"更新于 {updated:HH:mm}";

        return VStack(
            4,
            TextBlock(source).FontSize(13).SemiBold().Opacity(0.72).FontFamily(sourceFamily),
            TextBlock(title).FontSize(20).SemiBold().FontFamily(displayFamily),
            BuildBar(percent, !unlimited, isFull),
            Grid(
                columns: [GridSize.Star(), GridSize.Auto],
                rows: [GridSize.Auto],
                TextBlock(usedText).FontSize(12).Opacity(0.72).FontFamily(bodyFamily).Grid(row: 0, column: 0),
                TextBlock(remainText).FontSize(12).Opacity(0.72).FontFamily(bodyFamily).Grid(row: 0, column: 1)),
            TextBlock(updatedText + (coinResetAvailable && !unlimited ? " · 用完后投币可重置" : string.Empty))
                .FontSize(11)
                .Opacity(0.52)
                .FontFamily(bodyFamily));
    }

    private static Element BuildBar(double percent, bool visible, bool isFull = false)
    {
        var fillBrush = isFull
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 209, 52, 56))
            : ResolveAccentFillBrush();
        return Grid(
                columns:
                [
                    GridSize.Star(Math.Max(0.001, percent)),
                    GridSize.Star(Math.Max(0.001, 100 - percent)),
                ],
                rows: [GridSize.Px(16)],
                Rectangle()
                    .Fill(fillBrush)
                    .Height(16)
                    .Grid(row: 0, column: 0),
                Rectangle()
                    .Fill(new SolidColorBrush(Microsoft.UI.Colors.Transparent))
                    .Height(16)
                    .Grid(row: 0, column: 1))
            .Background(ResolveBarTrackBrush())
            .CornerRadius(4)
            .IsVisible(visible);
    }

    private static Element BuildRefreshButton()
    {
        var icon = new XamlHostElement(
            () =>
            {
                var accent = ResolveAccentBrush();
                return new FluentIcons.WinUI.SymbolIcon
                {
                    Symbol = FluentIcons.Common.Symbol.ArrowSync,
                    FontSize = 16,
                    Foreground = accent,
                };
            },
            _ => { });

        return Button(
                icon,
                () => GlobalDependencies.Kernel.GetRequiredService<SettingsPageViewModel>()
                    .RefreshQualityUnlockQuotaCommand.Execute(null))
            .SubtleButton()
            .Padding(8, 4, 8, 4)
            .MinWidth(0)
            .MinHeight(0)
            .AutomationName("刷新画质解锁额度");
    }

    private static Brush ResolveBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

    private static Brush ResolveAccentBrush()
        => Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var value)
            && value is Brush brush
            ? brush
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 180, 76, 70));

    private static Brush ResolveBarTrackBrush()
    {
        // 用主题刷：亮色模式是浅灰底，暗色模式是比卡片略亮的半透明灰，不再固定成亮灰.
        if (Application.Current.Resources.TryGetValue("ControlFillColorSecondaryBrush", out var value)
            && value is Brush brush)
        {
            return brush;
        }

        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 226, 228, 232));
    }

    private static Brush ResolveAccentFillBrush()
    {
        if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var fill)
            && fill is Brush fillBrush)
        {
            return fillBrush;
        }

        if (Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var text)
            && text is Brush textBrush)
        {
            return textBrush;
        }

        return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0, 120, 212));
    }
}
