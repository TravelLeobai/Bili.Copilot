// Copyright (c) Bili Copilot. All rights reserved.

using CommunityToolkit.Mvvm.Input;
using DevWinUI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 在 Reactor 中创建尺寸统一的 DevWinUI <see cref="ProgressButton"/>.
/// </summary>
internal static class DevWinUIProgressButton
{
    private const double StandardHeight = 32d;
    private const double StandardMinWidth = 104d;

    /// <summary>
    /// 创建绑定 <see cref="IAsyncRelayCommand"/> 的进度按钮.
    /// </summary>
    public static Element Create(
        string key,
        string content,
        string busyContent,
        IAsyncRelayCommand command,
        double minWidth = StandardMinWidth,
        string? automationName = null)
        => Create(
            key,
            content,
            busyContent,
            async () =>
            {
                await command.ExecuteAsync(null);
            },
            minWidth,
            automationName);

    /// <summary>
    /// 创建绑定异步委托的进度按钮.
    /// </summary>
    public static Element Create(
        string key,
        string content,
        string busyContent,
        Func<Task> action,
        double minWidth = StandardMinWidth,
        string? automationName = null)
        => new XamlHostElement(
            () =>
            {
                var button = new ProgressButton
                {
                    Content = content,
                    CheckedContent = busyContent,
                    IsIndeterminate = true,
                    Height = StandardHeight,
                    MinWidth = minWidth,
                    Padding = new Thickness(12, 0, 12, 0),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };

                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, automationName ?? content);

                var isBusy = false;
                button.Click += async (_, _) =>
                {
                    if (isBusy)
                    {
                        button.IsChecked = true;
                        return;
                    }

                    isBusy = true;
                    button.IsChecked = true;
                    button.IsEnabled = false;
                    try
                    {
                        await action();
                    }
                    finally
                    {
                        isBusy = false;
                        button.IsChecked = false;
                        button.IsEnabled = true;
                    }
                };

                return button;
            },
            element =>
            {
                if (element is ProgressButton button)
                {
                    button.Content = content;
                    button.CheckedContent = busyContent;
                    button.Height = StandardHeight;
                    button.MinWidth = minWidth;
                }
            })
            .WithKey(key);
}
