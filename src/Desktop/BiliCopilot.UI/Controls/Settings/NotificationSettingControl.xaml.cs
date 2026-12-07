// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Core;

namespace BiliCopilot.UI.Controls.Settings;

/// <summary>
/// 通知设置控件.
/// </summary>
public sealed partial class NotificationSettingControl : SettingsPageControlBase
{
    private Window? _window;
    private bool _windowWasInactive;

    /// <summary>
    /// Initializes a new instance of the <see cref="NotificationSettingControl"/> class.
    /// </summary>
    public NotificationSettingControl()
    {
        InitializeComponent();
        Loaded += OnCardLoaded;
        Unloaded += OnCardUnloaded;
    }

    /// <summary>
    /// 卡片出现时刷一次系统权限状态：用户很可能刚从系统设置回来.
    /// </summary>
    private void OnCardLoaded(object sender, RoutedEventArgs e)
    {
        DetachWindow();
        _window = FindHostWindow();
        if (_window is not null)
        {
            _window.Activated += OnWindowActivated;
        }

        ViewModel?.RefreshNotificationSystemStatusCommand.Execute(default);
    }

    private void OnCardUnloaded(object sender, RoutedEventArgs e) => DetachWindow();

    /// <summary>
    /// 切出去改系统设置、再切回来时重算：后台权限/节能状态只在这时候会变.
    /// </summary>
    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            _windowWasInactive = true;
            return;
        }

        if (!_windowWasInactive)
        {
            return;
        }

        _windowWasInactive = false;
        ViewModel?.RefreshNotificationSystemStatusCommand.Execute(default);
    }

    private void DetachWindow()
    {
        if (_window is not null)
        {
            _window.Activated -= OnWindowActivated;
            _window = null;
        }

        _windowWasInactive = false;
    }

    private Window? FindHostWindow()
    {
        var xamlRoot = XamlRoot;
        if (xamlRoot is null)
        {
            return null;
        }

        return this.Get<AppViewModel>().Windows.Find(w => w.Content?.XamlRoot == xamlRoot);
    }
}