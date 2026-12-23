// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Pages;
using BiliCopilot.UI.Pages.Overlay;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Bili.User;
using BiliCopilot.UI.Services.Kernel;
using BiliCopilot.UI.Services.Live;
using Richasy.WinUIKernel.Share.ViewModels;
using Windows.System;

namespace BiliCopilot.UI.ViewModels.Components;

/// <summary>
/// 账户视图模型.
/// </summary>
public sealed partial class AccountViewModel : ViewModelBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AccountViewModel"/> class.
    /// </summary>
    public AccountViewModel(
        IMyProfileService myProfileService,
        IMessageService messageService,
        NavigationViewModel navService,
        IBiliCookiesResolver cookiesResolver,
        ILogger<AccountViewModel> logger)
    {
        _navService = navService;
        _cookiesResolver = cookiesResolver;
        _messageService = messageService;
        _myProfileService = myProfileService;
        _logger = logger;
    
    }

    private readonly IBiliCookiesResolver _cookiesResolver;

    [RelayCommand]
    private async Task InitializeAsync()
    {
        if (MyProfile is not null || IsInitializing)
        {
            return;
        }

        IsInitializing = true;
        try
        {
            // 统一三层路由：当前用户资料优先走 Rust BiliKernel（myinfo）；失败/未登录回退原版 BiliKernel.
            var cookie = _cookiesResolver?.GetCookieString() ?? string.Empty;
            _ = BiliWbiSigner.WarmUpAsync(cookie, _logger);
            var rustProfile = await Task.Run(() =>
            {
                var ok = RustKernelBridge.TryGetMyProfile(cookie, out var p, out var e);
                return (ok, p, e);
            });
            if (rustProfile.ok && rustProfile.p is not null)
            {
                MyProfile = rustProfile.p;
                _logger.LogInformation(
                    "Kernel 路由：my_profile → rust（mid={Mid}，avatar={Avatar}，signLen={SignLen}，level={Level}）",
                    MyProfile.User.Id,
                    MyProfile.User.Avatar?.Uri?.ToString() ?? "(null)",
                    MyProfile.Introduce?.Length ?? 0,
                    MyProfile.Level);
            }
            else
            {
                _logger.LogWarning("Kernel 路由：my_profile → legacy（rust 不可用：{Reason}）", rustProfile.e);
                MyProfile = await _myProfileService.GetMyProfileAsync();
            }
            Introduce = string.IsNullOrEmpty(MyProfile.Introduce)
                ? ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.NoSelfIntroduce)
                : MyProfile.Introduce;
            this.Get<AppViewModel>().IsInitialLoading = false;
            this.Get<AppViewModel>().CheckUpateCommand.Execute(default);
            UpdateUnreadCommand.Execute(default);
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "无法获取登录用户的资料");

            // 用户可能更改了密码，提醒用户是否需要重新登录.
            var dialog = new ContentDialog()
            {
                Title = ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.LoginExpiredTitle),
                Content = ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.LoginExpiredDescription),
                PrimaryButtonText = ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.ReSignIn),
                CloseButtonText = ResourceToolkit.GetLocalizedString(Models.Constants.StringNames.Exit),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.Get<AppViewModel>().ActivatedWindow.Content.XamlRoot,
            };

            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                await SignOutAsync();
            }
            else
            {
                App.Current.Exit();
            }
        }

        IsInitializing = false;
    }

    [RelayCommand]
    private async Task UpdateCommunityInformationAsync()
    {
        if (MyProfile is null)
        {
            return;
        }

        try
        {
            var communityInformation = await _myProfileService.GetMyCommunityInformationAsync();
            MomentCount = communityInformation.MomentCount ?? 0;
            FollowCount = communityInformation.FollowCount ?? 0;
            FansCount = communityInformation.FansCount ?? 0;
            UpdateUnreadCommand.Execute(default);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "已登录用户的社区信息获取失败");
        }
    }

    [RelayCommand]
    private async Task SignOutAsync()
    {
        // 先撤掉系统里的后台任务：登出之后没有「关注的 UP 主」可查，
        // 留着注册会让系统继续按时唤醒一个必然空转的进程（还会被用户当成"退不干净"）.
        Services.Notifications.BackgroundNotificationRegistrar.Unregister("sign-out");
        await this.Get<IAuthenticationService>().SignOutAsync().ConfigureAwait(false);
        MyProfile = null;
        this.Get<AppViewModel>().RestartCommand.Execute(default);
    }

    [RelayCommand]
    private async Task OpenPersonalWebsiteAsync()
    {
        if (MyProfile is null)
        {
            return;
        }

        await Launcher.LaunchUriAsync(new Uri($"https://space.bilibili.com/{MyProfile.User.Id}"));
    }

    [RelayCommand]
    private void ShowFans()
        => _navService.NavigateToOver(typeof(FansPage), MyProfile.User.Id);

    [RelayCommand]
    private void ShowFollows()
        => _navService.NavigateToOver(typeof(FollowsPage), MyProfile.User.Id);

    [RelayCommand]
    private void ShowMoments()
        => _navService.NavigateToOver(typeof(UserSpacePage), MyProfile.User);

    [RelayCommand]
    private void ShowViewLater()
        => _navService.NavigateToOver(typeof(ViewLaterPage));

    [RelayCommand]
    private void ShowHistory()
        => _navService.NavigateToOver(typeof(HistoryPage));

    [RelayCommand]
    private void ShowFavorites()
        => _navService.NavigateToOver(typeof(FavoritesPage));

    [RelayCommand]
    private async Task UpdateUnreadAsync()
    {
        try
        {
            var unreadInfo = await _messageService.GetUnreadInformationAsync();
            _navService.FooterItems.First(p => p.PageKey == typeof(MessagePage).FullName).ShowUnread = unreadInfo.Total > 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "未读消息获取失败");
        }
    }
}
