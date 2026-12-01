// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.View;

namespace BiliCopilot.UI.Controls.History;

/// <summary>
/// 历史记录页头部基类.
/// </summary>
public abstract class HistoryPageControlBase : ReattachAwareControlBase<HistoryPageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryPageControlBase"/> class.
    /// </summary>
    protected HistoryPageControlBase() => ViewModel = this.Get<HistoryPageViewModel>();
}
