// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 播放器左下角的「跳过广告片段」药丸按钮（原 PlayerOverlay.xaml:181-199 的 Button）.
/// <para>
/// 保真优先：按钮本体仍是原生 XAML <see cref="Button"/>（AccentButtonStyle / CornerRadius 18 / Padding 16,8 /
/// SymbolIcon(FastForward) / StackPanel Spacing 8 / 13px 文案），经 <see cref="XamlHostElement"/> 挂进 Reactor 树；
/// Reactor 只管挂载、visibility 与 Text 的状态源（ViewModel.IsSkipPromptVisible / SkipPromptText），
/// 不重建控件（XamlHostElement 的工厂只在挂载时跑一次）.
/// </para>
/// </summary>
internal sealed class SkipPromptOverlay : Component
{
    private readonly PlayerViewModel _viewModel;
    private int _version;

    /// <summary>
    /// Initializes a new instance of the <see cref="SkipPromptOverlay"/> class.
    /// </summary>
    /// <param name="viewModel">播放器视图模型.</param>
    public SkipPromptOverlay(PlayerViewModel viewModel)
        => _viewModel = viewModel;

    /// <inheritdoc/>
    public override Element Render()
    {
        var (version, setVersion) = UseState(0);
        _ = version;

        UseEffect(
            () =>
            {
                void OnProperty(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
                {
                    if (e.PropertyName is nameof(PlayerViewModel.IsSkipPromptVisible) or nameof(PlayerViewModel.SkipPromptText))
                    {
                        setVersion(++_version);
                    }
                }

                _viewModel.PropertyChanged += OnProperty;
                return () => _viewModel.PropertyChanged -= OnProperty;
            },
            Array.Empty<object>());

        return new XamlHostElement(
            CreateButton,
            element =>
            {
                var button = (Button)element;
                button.Visibility = GetSkipPromptVisibility(_viewModel.IsSkipPromptVisible);
                if (button.Content is StackPanel panel)
                {
                    foreach (var child in panel.Children)
                    {
                        if (child is TextBlock text)
                        {
                            text.Text = _viewModel.SkipPromptText;
                        }
                    }
                }
            })
            .WithKey("skip-prompt");
    }

    private static Visibility GetSkipPromptVisibility(bool isVisible)
        => isVisible ? Visibility.Visible : Visibility.Collapsed;

    private Button CreateButton()
    {
        var text = new TextBlock
        {
            FontSize = 13,
            Text = _viewModel.SkipPromptText,
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
        };
        panel.Children.Add(new FluentIcons.WinUI.SymbolIcon
        {
            FontSize = 14,
            Symbol = FluentIcons.Common.Symbol.FastForward,
        });
        panel.Children.Add(text);

        var button = new Button
        {
            Padding = new Thickness(16, 8, 16, 8),
            CornerRadius = new CornerRadius(18),
            Content = panel,
            Visibility = GetSkipPromptVisibility(_viewModel.IsSkipPromptVisible),
            Command = _viewModel.SkipPromptSegmentCommand,
        };

        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var style) && style is Style buttonStyle)
        {
            button.Style = buttonStyle;
        }

        return button;
    }
}
