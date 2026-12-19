// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 在 Reactor 页面复用 XAML 的加载提示和全局样式.
/// </summary>
internal static class LoadingView
{
    public static Element Create()
        => new XamlHostElement(
            () => new LoadingWidget { Text = ResourceToolkit.GetLocalizedString(StringNames.LoadingAndWait) },
            _ => { })
            .HAlign(HorizontalAlignment.Left)
            .VAlign(VerticalAlignment.Bottom);
}
