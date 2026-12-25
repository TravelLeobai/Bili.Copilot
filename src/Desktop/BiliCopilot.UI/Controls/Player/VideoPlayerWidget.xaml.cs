// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace BiliCopilot.UI.Controls.Player;

public sealed partial class VideoPlayerWidget : VideoPlayerControlBase
{
    public VideoPlayerWidget()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyDisplayFont();
        UiFontService.FontChanged -= OnFontChanged;
        UiFontService.FontChanged += OnFontChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        UiFontService.FontChanged -= OnFontChanged;
    }

    private void OnFontChanged(object? sender, EventArgs e) => ApplyDisplayFont();

    private void OnWidgetButtonLoaded(object sender, RoutedEventArgs e) => ApplyDisplayFont();

    private void ApplyDisplayFont()
    {
        // Button 带 x:Load：加载中（IsLoading=true）时整块内容没有实例化，TitleBlock 为 null.
        // 这里必须判空，等内容真正实例化后由 OnWidgetButtonLoaded 再补一次字体.
        if (TitleBlock is null)
        {
            return;
        }

        // 标题用 Display 级 opsz（默认 Segoe UI Variable Display）；静态/无 opsz 字体回退当前界面字体链.
        TitleBlock.FontFamily = new FontFamily(UiFontService.ResolveDisplayFamilyString());
    }
}
