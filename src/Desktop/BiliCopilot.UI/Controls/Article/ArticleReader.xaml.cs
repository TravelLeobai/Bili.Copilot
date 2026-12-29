// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Web.WebView2.Core;
using Richasy.BiliKernel.Models.Article;
using Richasy.WinUIKernel.Share.Base;
using System.Net;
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
        ArgumentNullException.ThrowIfNull(article);
        ResetToc();

        if (MainView?.CoreWebView2 is null)
        {
            await MainView!.EnsureCoreWebView2Async();
        }

        if (MainView.CoreWebView2 is not { } core)
        {
            throw new InvalidOperationException("文章阅读器 WebView2 尚未就绪。");
        }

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
        var title = WebUtility.HtmlEncode(article.Identifier.Title ?? string.Empty);
        var author = WebUtility.HtmlEncode(article.Author?.Profile?.User?.Name ?? "未知作者");
        var viewCount = article.CommunityInformation?.ViewCount ?? 0;
        var html = localHtml.Replace("$theme$", theme.ToLower())
            .Replace("$style$", localCss)
            .Replace("$title$", title)
            .Replace("$author$", author)
            .Replace("$date$", article.PublishTime.ToString("yyyy-MM-dd HH:mm:ss"))
            .Replace("$view$", AppToolkit.FormatCount(viewCount))
            .Replace("$body$", NormalizeOpusInlineStyle(article.HtmlContent ?? string.Empty));
        core.NavigateToString(html);
    }

    /// <summary>
    /// 修复新版 bili-kernel ArticleAdapter 输出的 <c>style="font-size:'17'"</c> 无单位引号样式，
    /// 避免浏览器忽略字号或干扰章节标题识别.
    /// </summary>
    private static string NormalizeOpusInlineStyle(string html)
        => string.IsNullOrEmpty(html)
            ? string.Empty
            : System.Text.RegularExpressions.Regex.Replace(
                html,
                @"font-size\s*:\s*['""]?(\d+(?:\.\d+)?)['""]?(?!\s*(?:px|em|rem|%))",
                "font-size:$1px",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// 清除内容.
    /// </summary>
    public void ClearContent()
    {
        ResetToc();
        // 页面被浮层缓存复用：不要调用 MainView.Close()（会永久销毁 WebView2 实例）.
        if (MainView?.CoreWebView2 is { } core)
        {
            core.NavigateToString(string.Empty);
        }
    }

    private void ResetToc()
    {
        TocControl.Items.Clear();
        TocControl.SelectedIndex = -1;
        TocContainer.Visibility = Visibility.Collapsed;
    }

    /// <inheritdoc/>
    protected override async void OnControlLoaded()
    {
        try
        {
            await MainView.EnsureCoreWebView2Async();
            if (MainView?.CoreWebView2 is not { } core)
            {
                return;
            }

            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPinchZoomEnabled = false;
            core.Settings.IsSwipeNavigationEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreDevToolsEnabled = false;

            // 幂等：控件卸载再加载时不重复挂（否则同一事件会收到两份）.
            if (!_isHooked)
            {
                core.ContextMenuRequested += OnContextMenuRequested;
                core.NavigationCompleted += OnNavigationCompleted;
                MainView.WebMessageReceived += OnMessageReceivedAsync;
                ScrollToTopButton.Invoking += OnBackToTopInvoking;
                TocControl.ItemInvoked += OnTocItemInvoked;
                _isHooked = true;
            }

            IsInitialized = true;
            Initialized?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "初始化文章阅读器 WebView2 失败");
            IsInitialized = false;
        }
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
            TocControl.ItemInvoked -= OnTocItemInvoked;
            _isHooked = false;
        }
    }

    private async void OnTocItemInvoked(object? sender, int index)
    {
        if (index < 0 || index >= TocControl.Items.Count || MainView?.CoreWebView2 is not { } core)
        {
            return;
        }

        var item = TocControl.Items[index];
        var id = item?.Href?.TrimStart('#');
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        try
        {
            var escaped = JsonSerializer.Serialize(id, GlobalSerializeContext.Default.String);
            await core.ExecuteScriptAsync($"(function(){{var el=document.getElementById({escaped});if(el){{el.scrollIntoView({{behavior:'smooth',block:'start'}});}}}})();");
        }
        catch
        {
            // 忽略页面切换时的脚本异常.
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

                    function collectHeadings() {
                        var body = document.getElementById('bili-article-body') || document.body;
                        if (!body) return [];
                        var nodes = Array.from(body.querySelectorAll('h1,h2,h3,h4'));
                        var candidates = [];
                        if (nodes.length >= 2) {
                            candidates = nodes.map(function (el) {
                                return { el: el, level: parseInt(el.tagName.substring(1), 10) || 2, text: (el.innerText || el.textContent || '').trim() };
                            });
                        } else {
                            // 兼容 B 站专栏/Opus 常用「独占一段的加粗/大字号小标题」写法；跳过包含子 <p> 的外层容器避免目录重复.
                            var paras = Array.from(body.querySelectorAll('p'));
                            for (var i = 0; i < paras.length; i++) {
                                var p = paras[i];
                                if (p.querySelector('p')) continue;
                                var text = (p.innerText || p.textContent || '').trim();
                                if (!text || text.length > 36) continue;
                                var strong = p.querySelector('strong,b');
                                var fontSize = parseFloat(window.getComputedStyle(p).fontSize) || 0;
                                if (strong) {
                                    var strongText = (strong.innerText || strong.textContent || '').trim();
                                    if (strongText.length >= 2 && strongText.length >= text.length * 0.85) {
                                        candidates.push({ el: p, level: fontSize >= 22 ? 1 : 2, text: text });
                                        continue;
                                    }
                                }
                                if (fontSize >= 20 && text.length >= 2) {
                                    candidates.push({ el: p, level: fontSize >= 24 ? 1 : 2, text: text });
                                }
                            }
                        }

                        var filtered = [];
                        for (var j = 0; j < candidates.length; j++) {
                            var c = candidates[j];
                            if (!c.text) continue;
                            if (c.text.length > 60) c.text = c.text.slice(0, 60) + '…';
                            filtered.push(c);
                            if (filtered.length >= 40) break;
                        }

                        if (filtered.length < 2) return [];
                        var minLevel = filtered.reduce(function (m, c) { return Math.min(m, c.level); }, 6);
                        var items = [];
                        window.__biliTocEls = [];
                        for (var k = 0; k < filtered.length; k++) {
                            var item = filtered[k];
                            var id = item.el.id || ('bili-toc-' + k);
                            item.el.id = id;
                            window.__biliTocEls.push(item.el);
                            items.push({
                                label: item.text,
                                depth: Math.max(0, Math.min(2, item.level - minLevel)),
                                href: '#' + id
                            });
                        }
                        return items;
                    }

                    var tocItems = collectHeadings();
                    window.chrome.webview.postMessage({ Name: 'TocReady', Data: JSON.stringify(tocItems) });

                    function currentTocIndex() {
                        var els = window.__biliTocEls;
                        if (!els || els.length === 0) return -1;
                        var active = 0;
                        var threshold = 120;
                        for (var i = 0; i < els.length; i++) {
                            var rect = els[i].getBoundingClientRect();
                            if (rect.top <= threshold) active = i;
                            else break;
                        }
                        return active;
                    }

                    function report() {
                        var doc = document.documentElement;
                        var scrollTop = window.scrollY || doc.scrollTop || 0;
                        var maxScroll = Math.max(0, (doc.scrollHeight || 0) - window.innerHeight);
                        var ratio = maxScroll > 0 ? Math.min(1, Math.max(0, scrollTop / maxScroll)) : 0;
                        window.chrome.webview.postMessage({
                            Name: 'ScrollChanged',
                            Data: JSON.stringify({
                                top: scrollTop,
                                height: doc.scrollHeight || 0,
                                view: window.innerHeight || 0,
                                ratio: ratio,
                                tocIndex: currentTocIndex()
                            })
                        });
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
        try
        {
            var json = args.WebMessageAsJson;
            if (string.IsNullOrEmpty(json))
            {
                return;
            }

            using var jsonDoc = JsonDocument.Parse(json);
            var jsonEle = jsonDoc.RootElement;
            if (!jsonEle.TryGetProperty("Name", out var nameEle))
            {
                return;
            }

            var name = nameEle.GetString();
            var data = jsonEle.TryGetProperty("Data", out var dataEle) ? dataEle.GetString() : null;
            switch (name)
            {
                case "LinkClick":
                    if (Uri.TryCreate(data, UriKind.Absolute, out var uri))
                    {
                        _ = await Launcher.LaunchUriAsync(uri).AsTask();
                    }

                    break;
                case "TocReady":
                    ApplyTocItems(data);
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
                        if (doc.RootElement.TryGetProperty("tocIndex", out var tocEle)
                            && tocEle.TryGetInt32(out var tocIndex)
                            && TocContainer.Visibility == Visibility.Visible
                            && tocIndex >= 0
                            && tocIndex < TocControl.Items.Count
                            && TocControl.SelectedIndex != tocIndex)
                        {
                            TocControl.SelectedIndex = tocIndex;
                        }
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "文章阅读器处理 WebMessage 失败");
        }
    }

    private void ApplyTocItems(string? json)
    {
        TocControl.Items.Clear();
        TocControl.SelectedIndex = -1;
        if (string.IsNullOrWhiteSpace(json))
        {
            TocContainer.Visibility = Visibility.Collapsed;
            return;
        }

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            TocContainer.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var label = el.TryGetProperty("label", out var l) ? l.GetString() : null;
            var href = el.TryGetProperty("href", out var h) ? h.GetString() : null;
            var depth = el.TryGetProperty("depth", out var d) && d.TryGetInt32(out var dv) ? dv : 0;
            if (!string.IsNullOrWhiteSpace(label) && !string.IsNullOrWhiteSpace(href))
            {
                TocControl.Items.Add(new DevWinUI.AnimatedTocItem
                {
                    Label = label,
                    Depth = Math.Clamp(depth, 0, 2),
                    Href = href,
                });
            }
        }

        if (TocControl.Items.Count >= 2)
        {
            TocControl.SelectedIndex = 0;
            TocContainer.Visibility = Visibility.Visible;
        }
        else
        {
            TocControl.Items.Clear();
            TocContainer.Visibility = Visibility.Collapsed;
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
