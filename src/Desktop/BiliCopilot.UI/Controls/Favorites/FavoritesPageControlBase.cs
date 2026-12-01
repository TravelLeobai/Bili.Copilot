// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.View;

namespace BiliCopilot.UI.Controls.Favorites;

/// <summary>
/// 收藏页面控件基类.
/// </summary>
public abstract class FavoritesPageControlBase : ReattachAwareControlBase<FavoritesPageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="FavoritesPageControlBase"/> class.
    /// </summary>
    protected FavoritesPageControlBase() => ViewModel = this.Get<FavoritesPageViewModel>();
}
