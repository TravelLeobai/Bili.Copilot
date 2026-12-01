// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.View;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls.Search;

/// <summary>
/// 搜索页面控件基类.
/// </summary>
/// <remarks>
/// 继承 <see cref="ReattachAwareControlBase{TViewModel}"/> 而不是直接继承包里的
/// <c>LayoutUserControlBase</c>：那个基类在自己的 <c>OnUnloaded</c> 里把 Loaded/Unloaded 双双退订，
/// 于是控件被 reparent（搜索页在窄/宽断点之间切布局会把侧栏摘下来再挂回去）之后
/// <c>OnControlLoaded</c> 再也不会来，侧栏分区列表（含热搜入口）就永久空白。
/// </remarks>
public abstract class SearchPageControlBase : ReattachAwareControlBase<SearchPageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SearchPageControlBase"/> class.
    /// </summary>
    protected SearchPageControlBase() => ViewModel = this.Get<SearchPageViewModel>();
}