// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml.Input;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 动态卡片展示器.
/// </summary>
public abstract class MomentCardPresenter : LayoutUserControlBase<MomentItemViewModel>;

/// <summary>
/// 动态卡片控件.
/// </summary>
public sealed partial class MomentCardControl : LayoutControlBase<MomentItemViewModel>
{
    /// <summary>
    /// 是否按标准视频比例显示封面.
    /// </summary>
    public static readonly DependencyProperty PreserveCoverAspectRatioProperty = DependencyProperty.Register(
        nameof(PreserveCoverAspectRatio), typeof(bool), typeof(MomentCardControl), new PropertyMetadata(false));

    /// <summary>
    /// 预取角标的文字（空字符串时角标不显示）.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeTextProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeText), typeof(string), typeof(MomentCardControl), new PropertyMetadata(string.Empty));

    /// <summary>
    /// 预取角标是否显示.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeVisibilityProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeVisibility), typeof(Visibility), typeof(MomentCardControl), new PropertyMetadata(Visibility.Collapsed));

    /// <summary>
    /// 预取是否还在进行（决定转圈是否转）.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeIsBusyProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeIsBusy), typeof(bool), typeof(MomentCardControl), new PropertyMetadata(false));

    /// <summary>
    /// 预取角标末尾的图标：check / cross / 空字符串.
    /// </summary>
    public static readonly DependencyProperty PrefetchBadgeIconProperty = DependencyProperty.Register(
        nameof(PrefetchBadgeIcon), typeof(string), typeof(MomentCardControl), new PropertyMetadata(string.Empty));

    private CardControl _rootCard;

    /// <summary>
    /// 是否保持 16:9 封面比例，并由内容决定卡片高度.
    /// </summary>
    public bool PreserveCoverAspectRatio
    {
        get => (bool)GetValue(PreserveCoverAspectRatioProperty);
        set => SetValue(PreserveCoverAspectRatioProperty, value);
    }

    /// <summary>
    /// 预取角标文字（「预取 42%」/「已预取」/「预取失败」）.
    /// </summary>
    public string PrefetchBadgeText
    {
        get => (string)GetValue(PrefetchBadgeTextProperty);
        set => SetValue(PrefetchBadgeTextProperty, value);
    }

    /// <summary>
    /// 预取角标的显示状态.
    /// </summary>
    public Visibility PrefetchBadgeVisibility
    {
        get => (Visibility)GetValue(PrefetchBadgeVisibilityProperty);
        set => SetValue(PrefetchBadgeVisibilityProperty, value);
    }

    /// <summary>
    /// 预取是否仍在进行.
    /// </summary>
    public bool PrefetchBadgeIsBusy
    {
        get => (bool)GetValue(PrefetchBadgeIsBusyProperty);
        set => SetValue(PrefetchBadgeIsBusyProperty, value);
    }

    /// <summary>
    /// 预取角标末尾的图标（check / cross / 空）.
    /// </summary>
    public string PrefetchBadgeIcon
    {
        get => (string)GetValue(PrefetchBadgeIconProperty);
        set => SetValue(PrefetchBadgeIconProperty, value);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MomentCardControl"/> class.
    /// </summary>
    public MomentCardControl() => DefaultStyleKey = typeof(MomentCardControl);

    /// <inheritdoc/>
    protected override void OnApplyTemplate()
    {
        _rootCard = GetTemplateChild("RootCard") as CardControl;
        if (ViewModel is not null)
        {
            if (_rootCard is not null)
            {
                _rootCard.Command = ViewModel.ActivateCommand;
            }
        }
    }

    /// <inheritdoc/>
    protected override void OnControlLoaded()
        => ContextRequested += OnContextRequested;

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
        => ContextRequested -= OnContextRequested;

    /// <inheritdoc/>
    protected override void OnViewModelChanged(MomentItemViewModel? oldValue, MomentItemViewModel? newValue)
    {
        if (_rootCard is not null)
        {
            _rootCard.Command = newValue?.ActivateCommand;
        }

        RelocateCommands();
    }

    private static MenuFlyoutItem CreatePrivatePlayItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.PlayInPrivate),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.EyeOff },
            Tag = nameof(ViewModel.PlayInPrivateCommand),
        };
    }

    private static MenuFlyoutItem CreateUserSpaceItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.EnterUserSpace),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Person },
            Tag = nameof(ViewModel.ShowUserSpaceCommand),
        };
    }

    private static MenuFlyoutItem CreateAddViewLaterItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.AddToViewLater),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.CalendarAdd },
            Tag = nameof(ViewModel.AddToViewLaterCommand),
        };
    }

    private static MenuFlyoutItem CreateOpenInBroswerItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.OpenInBrowser),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Globe },
            Tag = nameof(ViewModel.OpenInBroswerCommand),
        };
    }

    private static MenuFlyoutItem CreateCopyUriItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.CopyVideoUrl),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Copy },
            Tag = nameof(ViewModel.CopyUrlCommand),
        };
    }

    private static MenuFlyoutItem CreatePinItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.FixContent),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Pin },
            Tag = nameof(ViewModel.PinCommand),
        };
    }

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (ContextFlyout is null)
        {
            CreateContextFlyout();
            RelocateCommands();
            args.TryGetPosition(this, out var point);
            ContextFlyout.ShowAt(this, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        }
        else
        {
            RelocateCommands();
        }
        args.Handled = true;
    }

    private void CreateContextFlyout()
    {
        var menuFlyout = new MenuFlyout() { ShouldConstrainToRootBounds = false };
        if (ViewModel.Style == MomentCardStyle.Video)
        {
            menuFlyout.Items.Add(CreatePrivatePlayItem());
            menuFlyout.Items.Add(CreateOpenInBroswerItem());
            menuFlyout.Items.Add(CreateUserSpaceItem());
            menuFlyout.Items.Add(CreateAddViewLaterItem());
            menuFlyout.Items.Add(CreateCopyUriItem());
            menuFlyout.Items.Add(CreatePinItem());
        }
        else
        {
            menuFlyout.Items.Add(CreateOpenInBroswerItem());
        }

        ContextFlyout = menuFlyout;
    }

    private void RelocateCommands()
    {
        if (ViewModel is null || ContextFlyout is not MenuFlyout flyout)
        {
            return;
        }

        foreach (var item in flyout.Items.OfType<MenuFlyoutItem>())
        {
            switch (item.Tag.ToString())
            {
                case nameof(ViewModel.PlayInPrivateCommand):
                    item.Command = ViewModel.PlayInPrivateCommand;
                    break;
                case nameof(ViewModel.ShowUserSpaceCommand):
                    item.Command = ViewModel.ShowUserSpaceCommand;
                    break;
                case nameof(ViewModel.AddToViewLaterCommand):
                    item.Command = ViewModel.AddToViewLaterCommand;
                    break;
                case nameof(ViewModel.OpenInBroswerCommand):
                    item.Command = ViewModel.OpenInBroswerCommand;
                    break;
                case nameof(ViewModel.CopyUrlCommand):
                    item.Command = ViewModel.CopyUrlCommand;
                    break;
                case nameof(ViewModel.PinCommand):
                    item.Command = ViewModel.PinCommand;
                    break;
                default:
                    break;
            }
        }
    }
}
