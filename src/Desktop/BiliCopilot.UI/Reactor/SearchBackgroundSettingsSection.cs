// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 「设置 → 主题与背景」里的搜索页背景管理卡片.
/// 布局：上方横排已保存背景预览卡（选中即生效、右上角删除），下方三个导入按钮 + 获取装扮.
/// </summary>
internal sealed class SearchBackgroundSettingsSection : Component
{
    internal const string CardTitle = "搜索页背景";
    internal const string CardDescription = "管理搜索首页的视频、图片与主题装扮背景，选中即生效";

    private bool _busy;
    private int _revision;

    private sealed record BackgroundUiState(string Status, bool Busy, string? HoveredId);

    public override Element Render()
    {
        var (tick, setTick) = UseState(0);
        var (uiState, updateUiState) = UseReducer(new BackgroundUiState(string.Empty, false, null));
        _ = tick;
        var status = uiState.Status;

        var entries = BackgroundLibrary.Load();
        var currentId = BackgroundLibrary.CurrentId;

        void Bump() => setTick(System.Threading.Interlocked.Increment(ref _revision));

        async Task RunImportAsync(string busyText, Func<Task<BackgroundEntry>> importer)
        {
            if (_busy)
            {
                return;
            }

            _busy = true;
            updateUiState(s => s with { Busy = true, Status = busyText });
            try
            {
                var entry = await importer();
                BackgroundLibrary.CurrentId = entry.Id;
                updateUiState(s => s with { Status = $"已导入并选中：{entry.Name}" });
            }
            catch (Exception ex)
            {
                Serilog.Log.Warning(ex, "导入搜索页背景失败");
                updateUiState(s => s with { Status = "导入失败：" + ex.Message });
            }
            finally
            {
                _busy = false;
                updateUiState(s => s with { Busy = false });
                Bump();
            }
        }

        async Task ImportThemeAsync(Action<bool> setProgress)
        {
            var path = await PickFileAsync(".json");
            if (path is not null)
            {
                setProgress(true);
                try
                {
                    await RunImportAsync("正在下载并解析主题包…", () => BackgroundLibrary.ImportThemeAsync(path));
                }
                finally
                {
                    setProgress(false);
                }
            }
        }

        async Task ImportImageAsync()
        {
            var path = await PickFileAsync(".jpg", ".jpeg", ".png", ".webp", ".bmp");
            if (path is not null)
            {
                await RunImportAsync("正在保存图片…", () => Task.FromResult(BackgroundLibrary.ImportImage(path)));
            }
        }

        async Task ImportVideoAsync()
        {
            var path = await PickFileAsync(".mp4", ".webm", ".mkv", ".mov", ".avi");
            if (path is not null)
            {
                await RunImportAsync("正在保存视频…", () => Task.FromResult(BackgroundLibrary.ImportVideo(path)));
            }
        }

        void Select(string id)
        {
            BackgroundLibrary.CurrentId = id;
            updateUiState(s => s with { Status = string.Empty });
            Bump();
        }

        void Delete(string id)
        {
            BackgroundLibrary.Remove(id);
            updateUiState(s => s with { Status = "已删除背景" });
            Bump();
        }

        var cards = new List<Element>();
        foreach (var entry in entries)
        {
            cards.Add(BuildEntryCard(entry, entry.Id == currentId, entry.Id == uiState.HoveredId, id => updateUiState(s => s with { HoveredId = id }), Select, Delete));
        }

        var previewRow = ScrollView(HStack(10, cards.ToArray()).Padding(0, 0, 0, 4))
            .HorizontalScrollMode(ScrollingScrollMode.Enabled)
            .VerticalScrollMode(ScrollingScrollMode.Disabled);

        var header = Grid(
            columns: [GridSize.Auto, GridSize.Star()],
            rows: [GridSize.Auto],
            new XamlHostElement(
                    () => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.ImageAltText },
                    _ => { })
                .Grid(row: 0, column: 0)
                .VAlign(VerticalAlignment.Center)
                .Margin(0, 0, 12, 0),
            VStack(
                    2,
                    TextBlock(CardTitle).FontFamily(BiliCopilot.UI.Services.UiFontService.CurrentFamilyString).FontSize(14).SemiBold(),
                    TextBlock(CardDescription).FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72).TextWrapping(TextWrapping.Wrap))
                .Grid(row: 0, column: 1)
                .VAlign(VerticalAlignment.Center));

        var actions = Grid(
            columns: [GridSize.Auto, GridSize.Auto, GridSize.Auto, GridSize.Star(), GridSize.Auto],
            rows: [GridSize.Auto],
            DevWinUIProgressButton.CreateControlled("btn-import-theme", "导入主题", "导入中...", ImportThemeAsync, automationName: "导入主题背景")
                .Grid(row: 0, column: 0),
            Button("导入图片", () => _ = ImportImageAsync())
                .AutomationName("导入图片背景")
                .Grid(row: 0, column: 1)
                .Margin(8, 0, 0, 0),
            Button("导入视频", () => _ = ImportVideoAsync())
                .AutomationName("导入视频背景")
                .Grid(row: 0, column: 2)
                .Margin(8, 0, 0, 0),
            TextBlock(string.Empty).Grid(row: 0, column: 3),
            Button("获取装扮", () => _ = OpenSkinsAsync())
                .AutomationName("获取装扮")
                .SubtleButton()
                .Grid(row: 0, column: 4));

        var body = VStack(
            10,
            header,
            previewRow,
            actions,
            TextBlock(status).FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString()).FontSize(12).Opacity(0.72).TextWrapping(TextWrapping.Wrap));

        return Border(body)
            .Padding(16, 14, 16, 14)
            .CornerRadius(6)
            .Background(ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .WithBorder(ResolveBrush("CardStrokeColorDefaultBrush"), 1);
    }

    private Element BuildEntryCard(
        BackgroundEntry entry,
        bool isCurrent,
        bool isHovered,
        Action<string?> setHovered,
        Action<string> select,
        Action<string> delete)
    {
        Element preview;
        if (entry.IsTransparent)
        {
            preview = Border(
                    new XamlHostElement(
                            () => new FluentIcons.WinUI.SymbolIcon { Symbol = FluentIcons.Common.Symbol.EyeOff },
                            _ => { })
                        .HAlign(HorizontalAlignment.Center)
                        .VAlign(VerticalAlignment.Center))
                .Height(78)
                .CornerRadius(4)
                .Background(ResolveBrush("ControlFillColorSecondaryBrush"));
        }
        else if (!string.IsNullOrEmpty(entry.PreviewPath) && System.IO.File.Exists(entry.PreviewPath))
        {
            var previewPath = entry.PreviewPath;
            preview = Border(
                    new XamlHostElement(
                        () => new Image
                        {
                            Source = new BitmapImage(new Uri(previewPath)),
                            Stretch = Stretch.UniformToFill,
                        },
                        _ => { }))
                .Height(78)
                .CornerRadius(4)
                .Background(new SolidColorBrush(Microsoft.UI.Colors.Black));
        }
        else
        {
            preview = Border(
                    TextBlock(entry.VideoPath is not null ? "视频" : "图片")
                        .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                        .FontSize(12)
                        .Opacity(0.65)
                        .HAlign(HorizontalAlignment.Center)
                        .VAlign(VerticalAlignment.Center))
                .Height(78)
                .CornerRadius(4)
                .Background(ResolveBrush("ControlFillColorSecondaryBrush"));
        }

        var cardButton = Button(
                VStack(
                        6,
                        preview,
                        TextBlock(entry.Name)
                            .FontFamily(BiliCopilot.UI.Services.UiFontService.ResolveSmallFamilyString())
                            .FontSize(12)
                            .MaxLines(1)
                            .TextTrimming(TextTrimming.CharacterEllipsis))
                    .Padding(0),
                () => select(entry.Id))
            .AutomationName(isCurrent ? $"{entry.Name}（当前背景）" : entry.Name)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .Padding(6)
            .Width(168)
            .Background(isHovered
                ? ResolveBrush("ButtonBackgroundPointerOver")
                : ResolveBrush("CardBackgroundFillColorDefaultBrush"))
            .WithBorder(
                isCurrent
                    ? ResolveBrush("AccentFillColorDefaultBrush")
                    : (isHovered ? ResolveBrush("ButtonBorderBrushPointerOver") : ResolveBrush("CardStrokeColorDefaultBrush")),
                isCurrent ? 2 : 1)
            .CornerRadius(6);

        if (entry.IsTransparent)
        {
            return cardButton.WithKey(entry.Id)
                .OnPointerEntered((_, _) => setHovered(entry.Id))
                .OnPointerExited((_, _) => setHovered(null));
        }

        var dismissIcon = new XamlHostElement(
            () => new FluentIcons.WinUI.SymbolIcon
            {
                Symbol = FluentIcons.Common.Symbol.Dismiss,
                FontSize = 11,
                Foreground = ResolveBrush("TextFillColorPrimaryBrush"),
            },
            _ => { });
        var deleteButton = Button(dismissIcon, () => delete(entry.Id))
            .AutomationName($"删除背景：{entry.Name}")
            .SubtleButton()
            .Padding(0)
            .MinWidth(0)
            .MinHeight(0)
            .Width(26)
            .Height(26)
            .HorizontalContentAlignment(HorizontalAlignment.Center)
            .VerticalContentAlignment(VerticalAlignment.Center)
            .CornerRadius(13)
            .Background(ResolveBrush("ControlFillColorSecondaryBrush"))
            .WithBorder(ResolveBrush("ControlStrokeColorDefaultBrush"), 1)
            .HAlign(HorizontalAlignment.Right)
            .VAlign(VerticalAlignment.Top)
            .Margin(0, 8, 8, 0);

        return Grid(
                columns: [GridSize.Star()],
                rows: [GridSize.Auto],
                cardButton.Grid(row: 0, column: 0),
                deleteButton.Grid(row: 0, column: 0))
            .WithKey(entry.Id)
            .OnPointerEntered((_, _) => setHovered(entry.Id))
            .OnPointerExited((_, _) => setHovered(null));
    }

    private static async Task<string?> PickFileAsync(params string[] extensions)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        foreach (var extension in extensions)
        {
            picker.FileTypeFilter.Add(extension);
        }

        var window = GlobalDependencies.Kernel
            .Get<BiliCopilot.UI.ViewModels.Core.AppViewModel>()
            .Windows
            .OfType<BiliCopilot.UI.Forms.MainWindow>()
            .FirstOrDefault();
        if (window is null)
        {
            return null;
        }

        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private static async Task OpenSkinsAsync()
    {
        try
        {
            await Windows.System.Launcher.LaunchUriAsync(new Uri("https://t.me/Bilibili_skin"));
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "打开获取装扮链接失败");
        }
    }

    private static Brush ResolveBrush(string key)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
}
