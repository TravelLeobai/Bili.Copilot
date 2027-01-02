// Copyright (c) Bili Copilot. All rights reserved.

using System.ComponentModel;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Richasy.WinUIKernel.Share.Base;
using Richasy.WinUIKernel.Share.Toolkits;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 视频卡片控件.
/// </summary>
public sealed partial class VideoCardControl : LayoutControlBase<VideoItemViewModel>
{
    private Border? _searchCoverHost;
    private Uri? _searchCoverUri;
    private AiMarqueeBorder? _aiMarqueeBorder;
    private ButtonBase _rootCard;
    private Button _userButton;
    private VideoCardStyle? _flyoutStyle;
    private bool _flyoutIsInvalidFavorite;
    private bool _flyoutIsUserValid;
    private bool _flyoutIsInvalidFavoriteRestored;
    private bool _flyoutIsAiRecommended;
    private VideoItemViewModel? _subscribedViewModel;
    private bool _isLoaded;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoCardControl"/> class.
    /// </summary>
    public VideoCardControl() => DefaultStyleKey = typeof(VideoCardControl);

    /// <inheritdoc/>
    protected override void OnApplyTemplate()
    {
        _searchCoverHost = GetTemplateChild("SearchCoverHost") as Border;
        _searchCoverUri = null;
        UpdateSearchCover(ViewModel);
        _aiMarqueeBorder = GetTemplateChild("AiMarquee") as AiMarqueeBorder;
        UpdateAiMarquee();
        _rootCard = GetTemplateChild("RootCard") as ButtonBase;
        _userButton = GetTemplateChild("UserButton") as Button;
        UpdateAiRecommendationAutomation();
        if (ViewModel is not null)
        {
            if (_rootCard is not null)
            {
                _rootCard.Command = ViewModel.PlayCommand;
            }

            if (_userButton is not null)
            {
                _userButton.Command = ViewModel.ShowUserSpaceCommand;
            }
        }
    }

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        _isLoaded = true;
        ContextRequested += OnContextRequested;
        SubscribeViewModel();
        UpdateSearchCover(ViewModel);
        UpdateNotInterestedVisibility();
        UpdateAiMarquee();
        UpdateAiRecommendationAutomation();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        _isLoaded = false;
        ContextRequested -= OnContextRequested;
        UnsubscribeViewModel();
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(VideoItemViewModel? oldValue, VideoItemViewModel? newValue)
    {
        // 列表重排时不要把一个已展开的反馈菜单改绑给另一条视频。
        if (!ReferenceEquals(oldValue, newValue))
        {
            ContextFlyout?.Hide();
        }

        UnsubscribeViewModel();
        _subscribedViewModel = newValue;
        if (_isLoaded)
        {
            SubscribeViewModel();
        }

        UpdateNotInterestedVisibility();
        UpdateAiMarquee();
        UpdateAiRecommendationAutomation();
        UpdateSearchCover(newValue);

        if (_rootCard is not null)
        {
            _rootCard.Command = newValue?.PlayCommand;
        }

        if (_userButton is not null)
        {
            _userButton.Command = newValue?.ShowUserSpaceCommand;
        }

        if (ContextFlyout is not null
            && (newValue is null
                || _flyoutStyle != newValue.Style
                || _flyoutIsInvalidFavorite != newValue.IsInvalidFavorite
                || _flyoutIsUserValid != newValue.IsUserValid
                || _flyoutIsInvalidFavoriteRestored != newValue.IsInvalidFavoriteRestored
                || _flyoutIsAiRecommended != newValue.IsAiRecommended))
        {
            ContextFlyout = null;
        }

        RelocateCommands();
    }

    // 复用卡片时，旧图片的异步解码只能更新已移除的图片控件。标题、封面和菜单使用同一次绑定。
    private void UpdateSearchCover(VideoItemViewModel? model)
    {
        if (_searchCoverHost is null || Equals(_searchCoverUri, model?.Cover))
        {
            return;
        }

        _searchCoverUri = model?.Cover;
        _searchCoverHost.Child = _searchCoverUri is null ? null : new BasicCoverImage
        {
            CornerRadius = new CornerRadius(4, 4, 0, 0),
            DecodeWidth = 600,
            Source = _searchCoverUri,
        };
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

    private MenuFlyoutItem CreateRemoveViewLaterItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.Remove),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Delete, Foreground = this.Get<IResourceToolkit>().GetThemeBrush("SystemFillColorCriticalBrush") },
            Tag = nameof(ViewModel.RemoveViewLaterCommand),
        };
    }

    private MenuFlyoutItem CreateRemoveHistoryItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.Remove),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Delete, Foreground = this.Get<IResourceToolkit>().GetThemeBrush("SystemFillColorCriticalBrush") },
            Tag = nameof(ViewModel.RemoveHistoryCommand),
        };
    }

    private MenuFlyoutItem CreateRemoveFavoriteItem()
    {
        return new MenuFlyoutItem() { Text = ResourceToolkit.GetLocalizedString(StringNames.Remove), Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Delete, Foreground = this.Get<IResourceToolkit>().GetThemeBrush("SystemFillColorCriticalBrush") }, Tag = nameof(ViewModel.RemoveFavoriteCommand) };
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
            Tag = nameof(ViewModel.CopyUriCommand),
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

    private static MenuFlyoutItem CreateRetryRestoreInvalidFavoriteItem(bool isRestored)
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(isRestored
                ? StringNames.RetryFindInvalidFavoriteInfo
                : StringNames.FindInvalidFavoriteInfo),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.ArrowSync },
            Tag = nameof(ViewModel.RetryRestoreInvalidFavoriteCommand),
        };
    }

    private static MenuFlyoutItem CreateCopyAvCodeItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.CopyAvCode),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Copy },
            Tag = nameof(ViewModel.CopyAvCodeCommand),
        };
    }

    private static MenuFlyoutItem CreateCopyInvalidVideoInfoItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.CopyInvalidVideoInfo),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.DocumentBulletList },
            Tag = nameof(ViewModel.CopyInvalidVideoInfoCommand),
        };
    }

    private static MenuFlyoutItem CreateInterestedItem()
        => new()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.Interested),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.ThumbLike },
            Tag = nameof(ViewModel.InterestedCommand),
        };

    private static MenuFlyoutItem CreateNotInterestedItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.NotInterested),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.ThumbDislike },
            Tag = nameof(ViewModel.NotInterestedCommand),
        };
    }

    private static MenuFlyoutItem CreateOpenInBiliPlusItem()
    {
        return new MenuFlyoutItem()
        {
            Text = ResourceToolkit.GetLocalizedString(StringNames.OpenInBiliPlus),
            Icon = new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Globe },
            Tag = nameof(ViewModel.OpenInBiliPlusCommand),
        };
    }

    private void SubscribeViewModel()
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void UnsubscribeViewModel()
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(VideoItemViewModel.Cover))
        {
            UpdateSearchCover(ViewModel);
        }

        if (string.IsNullOrEmpty(e.PropertyName) || string.Equals(e.PropertyName, nameof(VideoItemViewModel.IsNotInterested), StringComparison.Ordinal))
        {
            UpdateNotInterestedVisibility();
        }

        if (string.IsNullOrEmpty(e.PropertyName)
            || string.Equals(e.PropertyName, nameof(VideoItemViewModel.IsAiRecommended), StringComparison.Ordinal)
            || string.Equals(e.PropertyName, nameof(VideoItemViewModel.AiRecommendationText), StringComparison.Ordinal))
        {
            UpdateAiMarquee();
            UpdateAiRecommendationAutomation();
        }
    }

    private void UpdateAiRecommendationAutomation()
    {
        if (_rootCard is null)
        {
            return;
        }

        // 将 AI 推荐理由暴露到 UIA 的 ItemStatus，便于自动化/读屏确认某张卡确实被 AI 推荐.
        AutomationProperties.SetItemStatus(_rootCard, ViewModel?.AiRecommendationText ?? string.Empty);
    }

    private void UpdateAiMarquee()
    {
        if (_aiMarqueeBorder is null)
        {
            return;
        }

        var isAi = ViewModel?.IsAiRecommended == true;
        _aiMarqueeBorder.Visibility = isAi ? Visibility.Visible : Visibility.Collapsed;
        _aiMarqueeBorder.IsActive = isAi;
    }

    private void UpdateNotInterestedVisibility()
        => Visibility = ViewModel?.IsNotInterested == true ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (ViewModel is null)
        {
            return;
        }

        var needsRebuild = ContextFlyout is null
            || _flyoutStyle != ViewModel.Style
            || _flyoutIsInvalidFavorite != ViewModel.IsInvalidFavorite
            || _flyoutIsUserValid != ViewModel.IsUserValid
            || _flyoutIsInvalidFavoriteRestored != ViewModel.IsInvalidFavoriteRestored
            || _flyoutIsAiRecommended != ViewModel.IsAiRecommended;
        if (needsRebuild)
        {
            CreateContextFlyout();
        }

        RelocateCommands();
        var options = args.TryGetPosition(this, out var point)
            ? new FlyoutShowOptions { Position = point }
            : new FlyoutShowOptions();
        ContextFlyout?.ShowAt(this, options);
        args.Handled = true;
    }

    private void CreateContextFlyout()
    {
        var menuFlyout = new MenuFlyout() { ShouldConstrainToRootBounds = false };
        _flyoutStyle = ViewModel.Style;
        _flyoutIsInvalidFavorite = ViewModel.IsInvalidFavorite;
        _flyoutIsUserValid = ViewModel.IsUserValid;
        _flyoutIsInvalidFavoriteRestored = ViewModel.IsInvalidFavoriteRestored;
        _flyoutIsAiRecommended = ViewModel.IsAiRecommended;

        if (ViewModel.Style == VideoCardStyle.Favorite && ViewModel.IsInvalidFavorite)
        {
            menuFlyout.Items.Add(CreateRetryRestoreInvalidFavoriteItem(ViewModel.IsInvalidFavoriteRestored));
            menuFlyout.Items.Add(new MenuFlyoutSeparator());
            menuFlyout.Items.Add(CreateCopyAvCodeItem());
            menuFlyout.Items.Add(CreateCopyInvalidVideoInfoItem());
            menuFlyout.Items.Add(CreateOpenInBiliPlusItem());
            menuFlyout.Items.Add(new MenuFlyoutSeparator());
            menuFlyout.Items.Add(CreateRemoveFavoriteItem());
            ContextFlyout = menuFlyout;
            return;
        }

        menuFlyout.Items.Add(CreatePrivatePlayItem());
        if (ViewModel.Style != VideoCardStyle.Moment && ViewModel.IsUserValid)
        {
            menuFlyout.Items.Add(CreateUserSpaceItem());
        }

        if (ViewModel.Style != VideoCardStyle.ViewLater)
        {
            menuFlyout.Items.Add(CreateAddViewLaterItem());
        }

        menuFlyout.Items.Add(CreateOpenInBroswerItem());
        menuFlyout.Items.Add(CreateCopyUriItem());
        menuFlyout.Items.Add(CreatePinItem());
        var hasInterestFeedback = ViewModel.IsAiRecommended || ViewModel.Style == VideoCardStyle.Search;
        var hasRemoveAction = ViewModel.Style is VideoCardStyle.ViewLater or VideoCardStyle.History or VideoCardStyle.Favorite;
        if (hasInterestFeedback || hasRemoveAction)
        {
            menuFlyout.Items.Add(new MenuFlyoutSeparator());
        }

        if (hasInterestFeedback)
        {
            menuFlyout.Items.Add(CreateInterestedItem());
            menuFlyout.Items.Add(CreateNotInterestedItem());
        }

        if (ViewModel.Style == VideoCardStyle.ViewLater)
        {
            menuFlyout.Items.Add(CreateRemoveViewLaterItem());
        }
        else if (ViewModel.Style == VideoCardStyle.History)
        {
            menuFlyout.Items.Add(CreateRemoveHistoryItem());
        }
        else if (ViewModel.Style == VideoCardStyle.Favorite)
        {
            menuFlyout.Items.Add(CreateRemoveFavoriteItem());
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
            switch (item.Tag?.ToString())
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
                case nameof(ViewModel.RemoveViewLaterCommand):
                    item.Command = ViewModel.RemoveViewLaterCommand;
                    break;
                case nameof(ViewModel.RemoveHistoryCommand):
                    item.Command = ViewModel.RemoveHistoryCommand;
                    break;
                case nameof(ViewModel.RemoveFavoriteCommand):
                    item.Command = ViewModel.RemoveFavoriteCommand;
                    break;
                case nameof(ViewModel.OpenInBroswerCommand):
                    item.Command = ViewModel.OpenInBroswerCommand;
                    break;
                case nameof(ViewModel.CopyUriCommand):
                    item.Command = ViewModel.CopyUriCommand;
                    break;
                case nameof(ViewModel.PinCommand):
                    item.Command = ViewModel.PinCommand;
                    break;
                case nameof(ViewModel.RetryRestoreInvalidFavoriteCommand):
                    item.Command = ViewModel.RetryRestoreInvalidFavoriteCommand;
                    break;
                case nameof(ViewModel.CopyAvCodeCommand):
                    item.Command = ViewModel.CopyAvCodeCommand;
                    break;
                case nameof(ViewModel.CopyInvalidVideoInfoCommand):
                    item.Command = ViewModel.CopyInvalidVideoInfoCommand;
                    break;
                case nameof(ViewModel.OpenInBiliPlusCommand):
                    item.Command = ViewModel.OpenInBiliPlusCommand;
                    break;
                case nameof(ViewModel.InterestedCommand):
                    item.Command = ViewModel.InterestedCommand;
                    break;
                case nameof(ViewModel.NotInterestedCommand):
                    item.Command = ViewModel.NotInterestedCommand;
                    break;
                default:
                    break;
            }
        }
    }
}
