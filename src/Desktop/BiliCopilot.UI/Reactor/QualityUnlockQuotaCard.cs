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

            QualityUnlockService.QuotaChanged += OnQuotaChanged;
            _ = QualityUnlockService.RefreshQuotaAsync();
            return () => QualityUnlockService.QuotaChanged -= OnQuotaChanged;
        }, []);

        return Grid(
                columns: [GridSize.Auto, GridSize.Star()],
                rows: [GridSize.Auto],
                new XamlHostElement(
                        () => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.ArrowTrending },
                        _ => { })
                    .Grid(row: 0, column: 0)
                    .VAlign(VerticalAlignment.Center)
                    .Margin(0, 0, 16, 0),
                VStack(
                        8,
                        Grid(
                            columns: [GridSize.Star(), GridSize.Auto],
                            rows: [GridSize.Auto],
                            TextBlock("画质解锁额度").FontSize(14).SemiBold().Grid(row: 0, column: 0),
                            BuildRefreshButton().Grid(row: 0, column: 1)),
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
                                    QualityUnlockService.QuotaCoinResetAvailable)
                                .Margin(0, 0, 16, 0)
                                .Grid(row: 0, column: 0),
                            BuildSourceColumn(
                                    "bilihelper.cv",
                                    QualityUnlockService.BackupQuotaTotal,
                                    QualityUnlockService.BackupQuotaUsed,
                                    QualityUnlockService.BackupQuotaUnlimited,
                                    QualityUnlockService.BackupQuotaUpdatedAt,
                                    QualityUnlockService.BackupQuotaAvailable,
                                    coinResetAvailable: false)
                                .Grid(row: 0, column: 1)))
                    .Grid(row: 0, column: 1))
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
        bool coinResetAvailable)
    {
        if (!available)
        {
            return VStack(
                4,
                TextBlock(source).FontSize(13).SemiBold().Opacity(0.72),
                TextBlock("尚未查询").FontSize(20).SemiBold().Opacity(0.7),
                TextBlock("点击右上角刷新获取该来源额度").FontSize(12).Opacity(0.55));
        }

        var safeTotal = Math.Max(1, total);
        var safeUsed = Math.Clamp(used, 0, safeTotal);
        var remaining = Math.Max(0, safeTotal - safeUsed);
        var percent = unlimited ? 0 : Math.Clamp(safeUsed * 100d / safeTotal, 0, 100);
        var title = unlimited ? "不限次数" : $"{safeTotal} 次/日";
        var usedText = unlimited ? "当前账号解析次数不限" : $"已使用 {safeUsed} 次";
        var remainText = unlimited ? "剩余不限" : $"剩余 {remaining} 次";
        var updatedText = updated == DateTimeOffset.MinValue
            ? "尚未同步"
            : $"更新于 {updated:HH:mm}";

        return VStack(
            4,
            TextBlock(source).FontSize(13).SemiBold().Opacity(0.72),
            TextBlock(title).FontSize(20).SemiBold(),
            BuildBar(percent, !unlimited),
            Grid(
                columns: [GridSize.Star(), GridSize.Auto],
                rows: [GridSize.Auto],
                TextBlock(usedText).FontSize(12).Opacity(0.72).Grid(row: 0, column: 0),
                TextBlock(remainText).FontSize(12).Opacity(0.72).Grid(row: 0, column: 1)),
            TextBlock(updatedText + (coinResetAvailable && !unlimited ? " · 用完后投币可重置" : string.Empty))
                .FontSize(11)
                .Opacity(0.52));
    }

    private static Element BuildBar(double percent, bool visible)
    {
        return Grid(
                columns:
                [
                    GridSize.Star(Math.Max(0.001, percent)),
                    GridSize.Star(Math.Max(0.001, 100 - percent)),
                ],
                rows: [GridSize.Px(16)],
                Rectangle()
                    .Fill(new SolidColorBrush(Windows.UI.Color.FromArgb(255, 180, 76, 70)))
                    .Height(16)
                    .Grid(row: 0, column: 0),
                Rectangle()
                    .Fill(new SolidColorBrush(Microsoft.UI.Colors.Transparent))
                    .Height(16)
                    .Grid(row: 0, column: 1))
            .Background(new SolidColorBrush(Windows.UI.Color.FromArgb(255, 226, 228, 232)))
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
}
