// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Pages;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Windowing;
using Richasy.BiliKernel.Models.Appearance;
using Richasy.WinUIKernel.Share.Base;
using Windows.Graphics;
using WinUIEx;

namespace BiliCopilot.UI.Forms;

/// <summary>
/// 图片浏览窗口.
/// </summary>
public sealed partial class GalleryWindow : WindowBase, ITipWindow
{
    private bool _isActivated;
    private readonly bool _placementPersistenceActive;

    /// <summary>
    /// Initializes a new instance of the <see cref="GalleryWindow"/> class.
    /// </summary>
    public GalleryWindow(BiliImage image, List<BiliImage> list = default)
    {
        InitializeComponent();

        // 2.7.1-experimental：首次 Activate 之前设置 PlacementId，WinUI 负责保存/恢复；
        // 下面的 MoveAndResize 只作首次运行/未打包时的兜底，保存过的 placement 会在 Activate 时覆盖它.
        _placementPersistenceActive = Services.WindowPlacementPersistence.TryApply(this, Services.WindowPlacementPersistence.GalleryWindowId);
        MainFrame.Tag = this;
        Activated += OnActivated;
        Closed += OnClosed;
        Title = ResourceToolkit.GetLocalizedString(StringNames.ImageGallery);
        MinWidth = 500;
        MinHeight = 500;
        SetTitleBar(TitleBar);

        MainFrame.Navigate(typeof(GalleryPage), (image, list));
        this.Get<AppViewModel>().Windows.Add(this);

        if (!_placementPersistenceActive)
        {
            MoveAndResize();
        }
    }

    /// <inheritdoc/>
    public async Task ShowTipAsync(string text, InfoType type = InfoType.Error)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => _ = ShowTipAsync(text, type));
            return;
        }

        if (!AppWindow.IsVisible)
        {
            return;
        }

        TipPopup? popup = null;
        try
        {
            popup = new TipPopup() { Text = text };
            TipContainer.Visibility = Visibility.Visible;
            TipContainer.Children.Add(popup);
            await popup.ShowAsync(type);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "画廊窗口提示显示失败：{Text}", text);
        }
        finally
        {
            try
            {
                if (popup is not null)
                {
                    TipContainer.Children.Remove(popup);
                }

                if (TipContainer.Children.Count == 0)
                {
                    TipContainer.Visibility = Visibility.Collapsed;
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "画廊窗口清理提示失败");
            }
        }
    }

    private static PointInt32 GetSavedWindowPosition()
    {
        var left = SettingsToolkit.ReadLocalSetting(SettingNames.GalleryWindowPositionLeft, 0);
        var top = SettingsToolkit.ReadLocalSetting(SettingNames.GalleryWindowPositionTop, 0);
        return new PointInt32(left, top);
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            this.Get<AppViewModel>().ActivatedWindow = this;
        }

        if (!_isActivated)
        {
            if (!_placementPersistenceActive)
            {
                // 手动回退路径：PlacementId 关闭/未打包时沿用本地设置里的最大化状态.
                // PlacementId 生效时状态已由 WinUI 在本次 Activate 恢复，这里不要再 Maximize 覆盖.
                var isMaximized = SettingsToolkit.ReadLocalSetting(SettingNames.IsGalleryWindowMaximized, false);
                if (isMaximized)
                {
                    (AppWindow.Presenter as OverlappedPresenter).Maximize();
                }
            }

            var localTheme = SettingsToolkit.ReadLocalSetting(SettingNames.AppTheme, ElementTheme.Default);
            this.Get<AppViewModel>().ChangeThemeCommand.Execute(localTheme);
        }

        _isActivated = true;
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        this.Get<AppViewModel>().Windows.Remove(this);
        SaveCurrentWindowStats();
    }

    private RectInt32 GetRenderRect(RectInt32 workArea)
    {
        var scaleFactor = this.GetDpiForWindow() / 96d;
        var previousWidth = SettingsToolkit.ReadLocalSetting(SettingNames.GalleryWindowWidth, 800d);
        var previousHeight = SettingsToolkit.ReadLocalSetting(SettingNames.GalleryWindowHeight, 600d);
        var width = Convert.ToInt32(previousWidth * scaleFactor);
        var height = Convert.ToInt32(previousHeight * scaleFactor);

        // Ensure the window is not larger than the work area.
        if (height > workArea.Height - 20)
        {
            height = workArea.Height - 20;
        }

        var lastPoint = GetSavedWindowPosition();
        var isZeroPoint = lastPoint.X == 0 && lastPoint.Y == 0;
        var isValidPosition = lastPoint.X >= workArea.X && lastPoint.Y >= workArea.Y;
        var left = isZeroPoint || !isValidPosition
            ? (workArea.Width - width) / 2d
            : lastPoint.X;
        var top = isZeroPoint || !isValidPosition
            ? (workArea.Height - height) / 2d
            : lastPoint.Y;
        return new RectInt32(Convert.ToInt32(left), Convert.ToInt32(top), width, height);
    }

    private void MoveAndResize()
    {
        var lastPoint = GetSavedWindowPosition();
        var displayArea = DisplayArea.GetFromPoint(lastPoint, DisplayAreaFallback.Primary)
            ?? DisplayArea.Primary;

        var rect = GetRenderRect(displayArea.WorkArea);
        AppWindow.MoveAndResize(rect);
    }

    private void SaveCurrentWindowStats()
    {
        var left = AppWindow.Position.X;
        var top = AppWindow.Position.Y;
        var isMaximized = PInvoke.IsZoomed(new HWND(this.GetWindowHandle()));
        SettingsToolkit.WriteLocalSetting(SettingNames.IsGalleryWindowMaximized, (bool)isMaximized);

        if (!isMaximized)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.GalleryWindowPositionLeft, left);
            SettingsToolkit.WriteLocalSetting(SettingNames.GalleryWindowPositionTop, top);
            SettingsToolkit.WriteLocalSetting(SettingNames.GalleryWindowHeight, Height < 500 ? 500d : Height);
            SettingsToolkit.WriteLocalSetting(SettingNames.GalleryWindowWidth, Width);
        }
    }
}
