// Copyright (c) Bili Copilot. All rights reserved.

using CommunityToolkit.Mvvm.Input;
using DevWinUI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 在 Reactor 中创建与原生 <see cref="Microsoft.UI.Xaml.Controls.Button"/> 宽高一致、
/// 使用系统强调色动画的 DevWinUI <see cref="ProgressButton"/>.
/// </summary>
internal static class DevWinUIProgressButton
{
    /// <summary>
    /// 创建绑定 <see cref="IAsyncRelayCommand"/> 的进度按钮（执行期间自动播放强调色进度动画）.
    /// </summary>
    public static Element Create(
        string key,
        string content,
        string busyContent,
        IAsyncRelayCommand command,
        string? automationName = null)
        => CreateControlled(
            key,
            content,
            busyContent,
            async setBusy =>
            {
                if (command.IsRunning)
                {
                    return;
                }

                setBusy(true);
                try
                {
                    await command.ExecuteAsync(null);
                }
                finally
                {
                    setBusy(false);
                }
            },
            automationName);

    /// <summary>
    /// 创建由调用方精确控制动画启停（仅在真正发起网络请求时播放）的进度按钮.
    /// </summary>
    public static Element CreateControlled(
        string key,
        string content,
        string busyContent,
        Func<Action<bool>, Task> action,
        string? automationName = null)
        => new XamlHostElement(
            () =>
            {
                var button = new ProgressButton
                {
                    Content = content,
                    CheckedContent = busyContent,
                    IsIndeterminate = true,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Padding = ResolveDefaultButtonPadding(),
                    MinWidth = 0,
                    MinHeight = 0,
                };

                ApplyAccentBrushes(button);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, automationName ?? content);

                void SetBusy(bool busy)
                {
                    if (busy)
                    {
                        ApplyAccentBrushes(button);
                    }

                    button.IsChecked = busy;
                    button.IsEnabled = !busy;
                }

                button.Click += async (_, _) =>
                {
                    // ProgressButton 继承自 ToggleButton，点击本身会翻转 IsChecked；
                    // 这里立即压回 false，仅由真正的网络加载回调控制动画开关.
                    button.IsChecked = false;
                    await action(SetBusy);
                };

                return button;
            },
            element =>
            {
                if (element is ProgressButton button)
                {
                    button.Content = content;
                    button.CheckedContent = busyContent;
                    button.Padding = ResolveDefaultButtonPadding();
                    ApplyAccentBrushes(button);
                }
            })
            .WithKey(key);

    private static Thickness ResolveDefaultButtonPadding()
        => Application.Current.Resources.TryGetValue("ButtonPadding", out var value) && value is Thickness thickness
            ? thickness
            : new Thickness(11, 5, 11, 6);

    private static void ApplyAccentBrushes(ProgressButton button)
    {
        if (Application.Current.Resources.TryGetValue("AccentFillColorDefaultBrush", out var brushObj)
            && brushObj is SolidColorBrush accentBrush)
        {
            button.ProgressForeground = accentBrush;
        }
        else if (Application.Current.Resources.TryGetValue("SystemAccentColor", out var colorObj)
            && colorObj is Color accentColor)
        {
            button.ProgressForeground = new SolidColorBrush(accentColor);
        }

        if (Application.Current.Resources.TryGetValue("SystemAccentColor", out var bgColorObj)
            && bgColorObj is Color bgColor)
        {
            button.ProgressBackground = new SolidColorBrush(Color.FromArgb(0x22, bgColor.R, bgColor.G, bgColor.B));
        }
        else
        {
            button.ProgressBackground = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }
}
