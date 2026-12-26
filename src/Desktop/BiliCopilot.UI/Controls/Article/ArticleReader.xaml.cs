// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Richasy.BiliKernel.Models.Article;
using Richasy.WinUIKernel.Share.Base;
using System.Text.Json;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace BiliCopilot.UI.Controls.Article;

/// <summary>
/// 文章阅读器.
/// </summary>
public sealed partial class ArticleReader : LayoutUserControlBase
{
    private string? _selectedText;

    /// <summary>
    /// WebView2 事件是否已经挂过。
    /// <para>
    /// <c>OnControlLoaded</c> 会随控件进出可视树反复执行，而 <c>await EnsureCoreWebView2Async()</c>
    /// 之后每次都会重新 <c>+=</c> 一遍——同一控件加载两次就收到两份 <c>WebMessageReceived</c>，
    /// 文章内的跳转/复制会被执行两次。这里做幂等，卸载时再统一解绑。
    /// </para>
    /// </summary>
    private bool _isHooked;

    /// <summary>
    /// Initializes a new instance of the <see cref="ArticleReader"/> class.
    /// </summary>
    public ArticleReader() => InitializeComponent();

    /// <summary>
    /// 控件加载完成.
    /// </summary>
    public event EventHandler Initialized;

    /// <summary>
    /// 是否已加载好.
    /// </summary>
    public bool IsInitialized { get; private set; }

    /// <summary>
    /// 加载文章内容.
    /// </summary>
    /// <returns><see cref="Task"/>.</returns>
    public async Task LoadContentAsync(
        ArticleDetail article,
        string? fontFamily = null,
        double fontSize = 16,
        double lineHeight = 1.5)
    {
        // 选了光学命名实例也归一到基础字族：WebView2/CSS 的 font-optical-sizing:auto 才能按字号自动匹配 opsz.
        fontFamily ??= BiliCopilot.UI.Services.UiFontService.CurrentFamilyString;
        fontFamily = BiliCopilot.UI.Toolkits.OpticalSizeFont.ResolveBaseFamilyChain(fontFamily);
        var path = Path.Combine(Package.Current.InstalledPath, "Assets/Reader");
        var theme = SettingsToolkit.ReadLocalSetting(Models.Constants.SettingNames.AppTheme, ElementTheme.Default).ToString();
        if (theme == "Default")
        {
            theme = App.Current.RequestedTheme.ToString();
        }

        var localHtml = await File.ReadAllTextAsync(Path.Combine(path, "ShowPage.html"));
        var localCss = await File.ReadAllTextAsync(Path.Combine(path, $"{theme}.css"));
        localCss = localCss.Replace("$FontFamily$", fontFamily)
            .Replace("$FontSize$", $"{fontSize}")
            .Replace("$LineHeight$", $"{lineHeight}");
        var html = localHtml.Replace("$theme$", theme.ToLower())
            .Replace("$style$", localCss)
            .Replace("$title$", article.Identifier.Title)
            .Replace("$author$", article.Author.Profile.User.Name)
            .Replace("$date$", article.PublishTime.ToString("yyyy-MM-dd HH:mm:ss"))
            .Replace("$view$", AppToolkit.FormatCount(article.CommunityInformation.ViewCount ?? 0))
            .Replace("$body$", article.HtmlContent);
        MainView.CoreWebView2.NavigateToString(html);
    }

    /// <summary>
    /// 清除内容.
    /// </summary>
    public void ClearContent()
    {
        // 页面被浮层缓存复用：不要调用 MainView.Close()（会永久销毁 WebView2 实例）.
        if (MainView?.CoreWebView2 is { } core)
        {
            core.NavigateToString(string.Empty);
        }
    }

    /// <inheritdoc/>
    protected override async void OnControlLoaded()
    {
        await MainView.EnsureCoreWebView2Async();
        MainView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        MainView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;
        MainView.CoreWebView2.Settings.IsPinchZoomEnabled = false;
        MainView.CoreWebView2.Settings.IsSwipeNavigationEnabled = false;
        MainView.CoreWebView2.Settings.IsZoomControlEnabled = false;
        MainView.CoreWebView2.Settings.AreDevToolsEnabled = false;

        // 幂等：控件卸载再加载时不重复挂（否则同一事件会收到两份）.
        if (!_isHooked)
        {
            MainView.CoreWebView2.ContextMenuRequested += OnContextMenuRequested;
            MainView.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
            MainView.WebMessageReceived += OnMessageReceivedAsync;
            ScrollToTopButton.Invoking += OnBackToTopInvoking;
            _isHooked = true;
        }

        IsInitialized = true;
        Initialized?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        if (_isHooked && MainView?.CoreWebView2 is { } core)
        {
            core.ContextMenuRequested -= OnContextMenuRequested;
            core.NavigationCompleted -= OnNavigationCompleted;
            MainView.WebMessageReceived -= OnMessageReceivedAsync;
            ScrollToTopButton.Invoking -= OnBackToTopInvoking;
            _isHooked = false;
        }
    }

    private async void OnNavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess || sender is null)
        {
            return;
        }

        try
        {
            const string script = """
                (function () {
                    if (window.__biliScrollHooked) return;
                    window.__biliScrollHooked = true;
                    function report() {
                        var doc = document.documentElement;
                        var scrollTop = window.scrollY || doc.scrollTop || 0;
                        var maxScroll = Math.max(0, (doc.scrollHeight || 0) - window.innerHeight);
                        var ratio = maxScroll > 0 ? Math.min(1, Math.max(0, scrollTop / maxScroll)) : 0;
                        window.chrome.webview.postMessage({ Name: 'ScrollChanged', Data: JSON.stringify({ top: scrollTop, height: doc.scrollHeight || 0, view: window.innerHeight || 0, ratio: ratio }) });
                    }
                    window.addEventListener('scroll', report, { passive: true });
                    window.addEventListener('resize', report, { passive: true });
                    report();
                })();
                """;
            await sender.ExecuteScriptAsync(script);
        }
        catch
        {
            // 忽略文章页面关闭时的脚本注入异常.
        }
    }

    private async void OnBackToTopInvoking(object sender, DevWinUI.BackToTopInvokingEventArgs e)
    {
        e.Cancel = true;
        if (MainView?.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            await MainView.CoreWebView2.ExecuteScriptAsync("window.scrollTo({ top: 0, behavior: 'smooth' });");
        }
        catch
        {
            // 忽略脚本执行异常.
        }
    }

    private void OnContextMenuRequested(CoreWebView2 sender, CoreWebView2ContextMenuRequestedEventArgs args)
    {
        if (args.ContextMenuTarget.HasSelection)
        {
            args.Handled = true;
            if (!string.IsNullOrEmpty(args.ContextMenuTarget.SelectionText))
            {
                _selectedText = args.ContextMenuTarget.SelectionText;
                TextMenuFlyout.ShowAt(MainView, new FlyoutShowOptions { Position = args.Location });
            }
        }
        else if (args.ContextMenuTarget.Kind == CoreWebView2ContextMenuTargetKind.Image)
        {
            for (var i = args.MenuItems.Count - 1; i >= 0; i--)
            {
                if (args.MenuItems[i].Name == "back"
                    || args.MenuItems[i].Name == "forward"
                    || args.MenuItems[i].Name == "reload"
                    || args.MenuItems[i].Name == "saveAs"
                    || args.MenuItems[i].Name == "share"
                    || args.MenuItems[i].Name == "webCapture"
                    || args.MenuItems[i].Name == "copyImageLocation"
                    || (args.MenuItems[i].Name == "other" && !string.IsNullOrEmpty(args.MenuItems[i].Label)))
                {
                    args.MenuItems.RemoveAt(i);
                }
            }
        }
        else
        {
            args.Handled = true;
        }
    }

    private async void OnMessageReceivedAsync(WebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        _ = this;
        var json = args.WebMessageAsJson;
        var jsonEle = JsonDocument.Parse(json).RootElement;
        if (jsonEle.TryGetProperty("Name", out var nameEle))
        {
            var name = nameEle.GetString();
            var data = jsonEle.GetProperty("Data").GetString();
            switch (name)
            {
                case "LinkClick":
                    _ = await Launcher.LaunchUriAsync(new Uri(data)).AsTask();
                    break;
                case "ScrollChanged":
                    if (!string.IsNullOrEmpty(data))
                    {
                        using var doc = JsonDocument.Parse(data);
                        var top = doc.RootElement.TryGetProperty("top", out var topEle) ? topEle.GetDouble() : 0;
                        var height = doc.RootElement.TryGetProperty("height", out var heightEle) ? heightEle.GetDouble() : 0;
                        if (Math.Abs(ScrollProxyContent.Height - height) > 1)
                        {
                            ScrollProxyContent.Height = Math.Max(0, height);
                        }
                        ScrollProxy.ChangeView(null, Math.Max(0, top), null, disableAnimation: true);
                    }
                    break;
            }
        }
    }

    private async void OnSearchItemClickAsync(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedText))
        {
            return;
        }

        var uri = new Uri($"https://cn.bing.com/search?q={Uri.EscapeDataString(_selectedText)}");
        await Launcher.LaunchUriAsync(uri).AsTask();
    }

    private void OnCopyItemClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_selectedText))
        {
            return;
        }

        var dp = new DataPackage();
        dp.SetText(_selectedText);
        Clipboard.SetContent(dp);
        this.Get<AppViewModel>().ShowTipCommand.Execute((ResourceToolkit.GetLocalizedString(StringNames.Copied), InfoType.Success));
    }
}
