// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Controls.Common;
using BiliCopilot.UI.ViewModels.View;

namespace BiliCopilot.UI.Controls.Message;

/// <summary>
/// 消息页面控件基类.
/// </summary>
public abstract class MessagePageControlBase : ReattachAwareControlBase<MessagePageViewModel>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MessagePageControlBase"/> class.
    /// </summary>
    protected MessagePageControlBase() => ViewModel = this.Get<MessagePageViewModel>();
}
