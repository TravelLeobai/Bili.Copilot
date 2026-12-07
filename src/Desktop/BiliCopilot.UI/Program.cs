// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Notifications;
using Microsoft.UI.Dispatching;
using WinRT;

namespace BiliCopilot.UI;

/// <summary>
/// 自定义入口点：把系统托管后台任务的 COM 激活挡在 WinUI XAML **之前**.
/// <para>
/// 原来这里的 <c>Main</c> 是 XAML 编译器生成的（<c>DISABLE_XAML_GENERATED_MAIN</c> 没定义），
/// 内容就是一句 <c>Application.Start</c>。现在同一个 exe 要承担两种启动：
/// <list type="bullet">
/// <item>用户点图标 / 收到 toast 激活 → 正常起 WinUI（走 <c>App</c>）；</item>
/// <item><c>com:ExeServer Arguments="-RegisterForBGTaskServer"</c> → 系统来要后台任务，
/// 这时**一行 XAML 都不能碰**：起了 <c>Application.Start</c> 就得有消息泵、有 DispatcherQueue，
/// 而这段进程只活几十秒、只跑一个 COM 类厂.</item>
/// </list>
/// 判断放在 <c>Application.Start</c> 之前是硬要求，不是风格问题.
/// </para>
/// </summary>
public static class Program
{
    /// <summary>
    /// 进程入口.
    /// </summary>
    /// <param name="args">命令行参数（清单里的 <c>com:ExeServer Arguments</c> 会原样出现在这里）.</param>
    [STAThread]
    private static void Main(string[] args)
    {
        ComWrappersSupport.InitializeComWrappers();

        if (args is not null
            && args.Any(a => string.Equals(a, BackgroundTaskComServer.ServerArgument, StringComparison.OrdinalIgnoreCase)))
        {
            BackgroundTaskComServer.Run(VideoMomentBackgroundTask.Clsid);
            return;
        }

        Microsoft.UI.Xaml.Application.Start(static p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }
}