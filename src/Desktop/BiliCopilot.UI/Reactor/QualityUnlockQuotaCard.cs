// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 画质解锁额度卡片：标题 + 进度条 + 已用/剩余，排版照系统存储卡片.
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

        var unlimited = QualityUnlockService.QuotaUnlimited;
        var total = Math.Max(1, QualityUnlockService.QuotaTotal);
        var used = Math.Clamp(QualityUnlockService.QuotaUsed, 0, total);
        var remaining = Math.Max(0, total - used);
        var percent = unlimited ? 0 : Math.Clamp(used * 100d / total, 0, 100);
        var title = unlimited ? "画质解锁 - 不限次数" : $"画质解锁 - {total} 次/日";
        var usedText = unlimited ? "当前账号解析次数不限" : $"已使用 {used} 次";
        var remainText = unlimited ? "剩余不限" : $"剩余 {remaining} 次";
        var updated = QualityUnlockService.QuotaUpdatedAt;
        var updatedText = updated == DateTimeOffset.MinValue
            ? "额度尚未同步"
            : $"更新于 {updated:HH:mm}";

        return VStack(
                6,
                Grid(
                    columns: [GridSize.Star(), GridSize.Auto],
                    rows: [GridSize.Auto],
                    TextBlock(title).FontSize(20).SemiBold().Grid(row: 0, column: 0),
                    Button("刷新", () => GlobalDependencies.Kernel.GetRequiredService<SettingsPageViewModel>().RefreshQualityUnlockQuotaCommand.Execute(null))
                        .SubtleButton()
                        .Padding(8, 2, 8, 2)
                        .MinWidth(0)
                        .MinHeight(0)
                        .AutomationName("刷新画质解锁额度")
                        .Grid(row: 0, column: 1)),
                Grid(
                        columns:
                        [
                            GridSize.Star(Math.Max(0.001, percent)),
                            GridSize.Star(Math.Max(0.001, 100 - percent)),
                        ],
                        rows: [GridSize.Px(18)],
                        Rectangle()
                            .Fill(new SolidColorBrush(Windows.UI.Color.FromArgb(255, 180, 76, 70)))
                            .Height(18)
                            .Grid(row: 0, column: 0),
                        Rectangle()
                            .Fill(new SolidColorBrush(Microsoft.UI.Colors.Transparent))
                            .Height(18)
                            .Grid(row: 0, column: 1))
                    .Background(new SolidColorBrush(Windows.UI.Color.FromArgb(255, 226, 228, 232)))
                    .CornerRadius(4)
                    .IsVisible(!unlimited),
                Grid(
                    columns: [GridSize.Star(), GridSize.Auto],
                    rows: [GridSize.Auto],
                    TextBlock(usedText).FontSize(12).Opacity(0.72).Grid(row: 0, column: 0),
                    TextBlock(remainText).FontSize(12).Opacity(0.72).Grid(row: 0, column: 1)),
                TextBlock(updatedText + (QualityUnlockService.QuotaCoinResetAvailable && !unlimited ? " · 用完后投币可重置" : string.Empty))
                    .FontSize(11)
                    .Opacity(0.52))
            .Padding(16, 14, 16, 14)
            .CornerRadius(6)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .AutomationName("画质解锁额度");
    }

    private static Brush ResolveBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
}
