// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Components;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 账户卡片.
/// </summary>
public sealed partial class AccountCard : HeaderAccountControlBase
{
    private Uri? _avatarUri;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccountCard"/> class.
    /// </summary>
    public AccountCard()
    {
        InitializeComponent();
        ViewModel.PropertyChanged += OnAccountPropertyChanged;
        Loaded += (_, _) => SyncAvatar();
    }

    private void OnAccountPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccountViewModel.MyProfile))
        {
            SyncAvatar();
        }
    }

    private void SyncAvatar()
    {
        if (AvatarImage is null)
        {
            return;
        }

        var uri = ViewModel?.MyProfile?.User?.Avatar?.Uri;
        if (uri is null)
        {
            _avatarUri = null;
            AvatarImage.Source = null;
            return;
        }

        if (Equals(_avatarUri, uri))
        {
            return;
        }

        _avatarUri = uri;
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
        bitmap.DecodePixelWidth = 100;
        // 先挂进可视树再设置 UriSource，否则 BitmapImage 在离树状态设源可能不触发下载.
        AvatarImage.Source = bitmap;
        bitmap.UriSource = uri;
    }
}
