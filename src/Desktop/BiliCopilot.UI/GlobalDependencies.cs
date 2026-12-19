// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Extensions;
using BiliCopilot.UI.Resolvers;
using BiliCopilot.UI.Services.Security;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Core;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Richasy.AgentKernel;
using Richasy.BiliKernel;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.WinUIKernel.AI;
using Richasy.WinUIKernel.Share;
using Richasy.WinUIKernel.Share.Toolkits;
using Richasy.WinUIKernel.Share.ViewModels;
using RichasyKernel;
using Serilog;
using System.Diagnostics.CodeAnalysis;

namespace BiliCopilot.UI;

internal static class GlobalDependencies
{
    /// <summary>
    /// 获取服务提供程序.
    /// </summary>
    public static Kernel Kernel { get; private set; }

    public static void Initialize()
    {
        if (Kernel is not null)
        {
            return;
        }

        var builder = Kernel.CreateBuilder()
            .AddSerilog()
            .AddDispatcherQueue()
            .AddShareToolkits()
            .AddConfigManager()
            .AddXamlRootProvider()

            .AddBiliClient()
            .AddBiliAuthenticator()

            // 这里刻意不再挂 BiliKernel 自带的 WinUICookies / WinUIToken 解析器：
            // 那两个把 Cookie 与令牌明文写进 LocalSettings（settings.dat）。
            // 改用下面的 Dpapi*Resolver，接口一模一样，只是落盘换成 DPAPI 密文文件。
            .AddWinUIQRCodeResolver(RenderQRCodeAsync)
            .AddTVAuthenticationService()
            .AddMyProfileService()
            .AddUserService()
            .AddRelationshipService()
            .AddViewLaterService()
            .AddViewHistoryService()
            .AddCommentService()
            .AddVideoDiscoveryService()
            .AddLiveDiscoveryService()
            .AddEntertainmentDiscoveryService()
            .AddArticleDiscoveryService()
            .AddArticleOperationService()
            .AddMomentDiscoveryService()
            .AddMomentOperationService()
            .AddMessageService()
            .AddFavoriteService()
            .AddSearchService()
            .AddDanmakuService()
            .AddSubtitleService()
            .AddPlayerService()

            .AddOpenAIChatService()
            .AddAzureOpenAIChatService()
            .AddAzureAIChatService()
            .AddXAIChatService()
            .AddZhiPuChatService()
            .AddLingYiChatService()
            .AddAnthropicChatService()
            .AddMoonshotChatService()
            .AddGeminiChatService()
            .AddDeepSeekChatService()
            .AddQwenChatService()
            .AddErnieChatService()
            .AddHunyuanChatService()
            .AddSparkChatService()
            .AddDoubaoChatService()
            .AddSiliconFlowChatService()
            .AddOpenRouterChatService()
            .AddTogetherAIChatService()
            .AddGroqChatService()
            .AddOllamaChatService()
            .AddMistralChatService()
            .AddPerplexityChatService()

            .AddTransient<CommentMainViewModel>()
            .AddSingleton<PinnerViewModel>()
            .AddSingleton<AppViewModel>()
            .AddSingleton<EmoteModuleViewModel>()
            .AddSingleton<NavigationViewModel>()
            .AddSingleton<StartupPageViewModel>()
            .AddSingleton<AccountViewModel>()
            .AddSingleton<SearchBoxViewModel>()
            .AddSingleton<PopularPageViewModel>()
            .AddSingleton<MomentPageViewModel>()
            .AddSingleton<VideoPartitionPageViewModel>()
            .AddSingleton<LivePartitionPageViewModel>()
            .AddSingleton<ArticlePartitionPageViewModel>()
            .AddSingleton<AnimePageViewModel>()
            .AddSingleton<CinemaPageViewModel>()
            .AddSingleton<FansPageViewModel>()
            .AddSingleton<FollowsPageViewModel>()
            .AddSingleton<SearchPageViewModel>()
            .AddSingleton<ArticleReaderPageViewModel>()
            .AddSingleton<ViewLaterPageViewModel>()
            .AddSingleton<HistoryPageViewModel>()
            .AddSingleton<FavoritesPageViewModel>()
            .AddSingleton<MessagePageViewModel>()
            .AddSingleton<SettingsPageViewModel>()
            .AddSingleton<UserSpacePageViewModel>()
            .AddSingleton<NotificationViewModel>()
            .AddTransient<SubtitleViewModel>()
            .AddTransient<AIViewModel>()
            .AddTransient<UserMomentDetailViewModel>()
            .AddTransient<DownloadViewModel>()
            .AddTransient<VideoMediaSourceResolver>()
            .AddTransient<VideoMediaHistoryResolver>()
            .AddTransient<PgcMediaSourceResolver>()
            .AddTransient<LiveMediaSourceResolver>()
            .AddTransient<PgcMediaHistoryResolver>()

            // 主动预取：MediaPreResolver 负责「卡片 → cid → playurl」，MediaPrefetchScheduler 负责视口优先级与设置。
            // 两者都是单例（无状态；预取目标挂在调度器按页面分的状态里）.
            .AddSingleton<Services.Media.MediaPreResolver>()
            .AddSingleton<Services.Media.MediaPrefetchScheduler>()
            .AddTransient<PlayerViewModel>()
            .AddTransient<DanmakuSendViewModel>()
            .AddNotificationViewModel();

        // 凭据落盘：DPAPI 加密文件（LocalState\credentials.*.dat），接口保持 IBiliCookiesResolver /
        // IBiliTokenResolver 不变——登录、刷新、注销的业务协议完全不动，只换存储层。
        builder.Services.AddSingleton<IBiliCookiesResolver>(_ => new DpapiCookiesResolver(CredentialRuntime.Store));
        builder.Services.AddSingleton<IBiliTokenResolver>(_ => new DpapiTokenResolver(CredentialRuntime.Store));

        Kernel = builder.Build();

        // BiliKernel 自带的 BiliHttpClient 用的是默认 SocketsHttpHandler（没有 IpV4Connector）。
        // 本机 IPv6 出口不通，.NET 会先试 AAAA 一直挂到 30s 超时，直播 / 动态 / 消息这些走 Kernel
        // 的接口都会失败；这里把它的私有 HttpClient 换成强制 IPv4 的（字段是 readonly，只能反射换）.
        try
        {
            var biliHttp = Kernel.Get<Richasy.BiliKernel.Http.BiliHttpClient>();
            var clientField = typeof(Richasy.BiliKernel.Http.BiliHttpClient).GetField(
                "_client",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (clientField is not null)
            {
                clientField.SetValue(
                    biliHttp,
                    new System.Net.Http.HttpClient(new System.Net.Http.SocketsHttpHandler
                    {
                        ConnectCallback = BiliCopilot.UI.Services.Live.IpV4Connector.ConnectAsync,
                        AutomaticDecompression = System.Net.DecompressionMethods.All,
                    })
                    {
                        Timeout = TimeSpan.FromSeconds(30),
                    });
            }
        }
        catch (Exception ex)
        {
            Kernel.Get<ILogger<App>>().LogWarning(ex, "替换 BiliKernel HttpClient 失败，播放之外的接口可能仍走 IPv6");
        }

        // 到这里 Kernel 才有值，才能安全读设置。补应用用户在设置页保存的「应用日志级别」。
        // 读失败一律退回默认 Information —— 设置项读不出来绝不能阻断启动。
        try
        {
            var savedLevel = SettingsToolkit.ReadLocalSetting(
                Models.Constants.SettingNames.AppLogLevel,
                Models.Constants.AppLogLevel.Information);
            Services.AppLogLevelController.Apply(savedLevel);
        }
        catch (Exception ex)
        {
            Kernel.Get<ILogger<App>>().LogWarning(ex, "读取应用日志级别失败，保持默认 Information");
        }

        Kernel.InitializeShareKernel(Kernel.Get<ILogger<App>>());
        Kernel.InitializeAIKernel();
    }

    public static IKernelBuilder AddDispatcherQueue(this IKernelBuilder builder)
    {
        var queue = DispatcherQueue.GetForCurrentThread();
        builder.Services.AddSingleton(queue);
        return builder;
    }

    public static IKernelBuilder AddNotificationViewModel(this IKernelBuilder builder)
    {
        builder.Services.AddSingleton<INotificationViewModel, NotificationViewModel>();
        // 订阅合集要按需注入到播放器合集面板；以前只有 SeasonDetailPage 自己 new，
        // 容器里没有，this.Get 会抛出未注册异常.
        builder.Services.AddSingleton<Services.SeasonSubscriptionService>();
        builder.Services.AddSingleton<Services.VideoChapterService>();
        builder.Services.AddSingleton<Services.Favorites.IInvalidFavoriteRestoreService, Services.Favorites.InvalidFavoriteRestoreService>();
        return builder;
    }

    public static IKernelBuilder AddShareToolkits(this IKernelBuilder builder)
    {
        builder.Services.AddSingleton<IAppToolkit, AppToolkit>()
            .AddSingleton<ISettingsToolkit, SettingsToolkit>()
            .AddSingleton<IFileToolkit, FileToolkit>()
            .AddSingleton<IResourceToolkit, ResourceToolkit>()
            .AddSingleton<IFontToolkit, SafeFontToolkit>();
        return builder;
    }

    public static IKernelBuilder AddXamlRootProvider(this IKernelBuilder builder)
    {
        builder.Services.AddSingleton<IXamlRootProvider, XamlRootProvider>();
        return builder;
    }

    public static IKernelBuilder AddConfigManager(this IKernelBuilder builder)
    {
        builder.Services
            .AddSingleton<IChatConfigManager, ChatConfigManager>();
        return builder;
    }

    public static IKernelBuilder AddSingleton<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(this IKernelBuilder kernelBuilder)
        where T : class
    {
        kernelBuilder.Services.AddSingleton<T>();
        return kernelBuilder;
    }

    public static IKernelBuilder AddTransient<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(this IKernelBuilder kernelBuilder)
        where T : class
    {
        kernelBuilder.Services.AddTransient<T>();
        return kernelBuilder;
    }

    public static RichasyKernel.IKernelBuilder AddSerilog(this RichasyKernel.IKernelBuilder builder)
    {
        var loggerPath = Path.Combine(Microsoft.Windows.Storage.ApplicationData.GetDefault().LocalFolder.Path, "Logger");
        if (!Directory.Exists(loggerPath))
        {
            Directory.CreateDirectory(loggerPath);
        }

        // Create a logger with current date.
        // MinimumLevel 挂到可切换开关上：设置页改「应用日志级别」时立刻生效，不用重启，
        // 也不会重建 logger（重建会让当前日志文件的 sink 抖动）。默认级别仍是 Information.
        //
        // 【启动安全】这里**绝对不能**读 SettingsToolkit：它内部走
        // GlobalDependencies.Kernel.GetRequiredService<ISettingsToolkit>()，而 Kernel 要到
        // Initialize() 末尾 builder.Build() 之后才有值 —— 在 AddSerilog 里读设置必然 NRE，
        // 表现为「装好的包一启动就消失」（b3fae69 引入，t53/verify-e 抓到的启动崩溃）。
        // 用户保存的级别改在 Kernel 建好之后再应用（见 Initialize 末尾）。
        Services.AppLogLevelController.Apply(Models.Constants.AppLogLevel.Information);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(Services.AppLogLevelController.Switch)
            .WriteTo.File(Path.Combine(loggerPath, $"log-{DateTimeOffset.Now:yyyy-MM-dd}.txt"))
            .CreateLogger();

        builder.Services.AddLogging(b => b.AddSerilog(dispose: true));
        return builder;
    }

    public static T Get<T>(this object ele)
        where T : class
        => Kernel.GetRequiredService<T>();

    private static Task RenderQRCodeAsync(byte[] imageData)
    {
        var vm = Kernel.GetRequiredService<StartupPageViewModel>();
        vm.RenderQRCodeCommand.Execute(imageData);
        return Task.CompletedTask;
    }
}
