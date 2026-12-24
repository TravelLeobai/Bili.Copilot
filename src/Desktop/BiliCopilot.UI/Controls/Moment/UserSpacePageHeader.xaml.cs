// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models;
using BiliCopilot.UI.ViewModels.Components;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Moment;

/// <summary>
/// 用户空间页面头部.
/// </summary>
public sealed partial class UserSpacePageHeader : UserSpacePageControlBase
{
    private readonly SolidColorBrush _selectedForegroundBrush;
    private readonly Brush _normalForegroundBrush;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSpacePageHeader"/> class.
    /// </summary>
    public UserSpacePageHeader()
    {
        InitializeComponent();
        _selectedForegroundBrush = new SolidColorBrush(GetAccentContrastColor());
        _normalForegroundBrush = (Application.Current.Resources["TextFillColorPrimaryBrush"] as Brush)
            ?? new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        SortTimeButton.Checked += OnSortButtonChecked;
        SortTimeButton.Unchecked += OnSortButtonUnchecked;
        SortHotButton.Checked += OnSortButtonChecked;
        SortHotButton.Unchecked += OnSortButtonUnchecked;
        ActualThemeChanged += OnActualThemeChanged;
        UpdateSortButtonForegrounds();
    }

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        Selector.SelectionChanged += OnSelectorChanged;
        ViewModel.Initialized += OnViewModelInitialized;
        InitializeChildPartitions();
        UpdateSortButtonForegrounds();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        if (ViewModel is not null)
        {
            ViewModel.Initialized -= OnViewModelInitialized;
        }

        Selector.SelectionChanged -= OnSelectorChanged;
    }

    private void OnViewModelInitialized(object? sender, EventArgs e)
    {
        InitializeChildPartitions();
        UpdateSortButtonForegrounds();
    }

    private void OnSortButtonChecked(object sender, RoutedEventArgs e)
        => UpdateSortButtonForegrounds();

    private void OnSortButtonUnchecked(object sender, RoutedEventArgs e)
        => UpdateSortButtonForegrounds();

    private void OnActualThemeChanged(FrameworkElement sender, object args)
        => UpdateSortButtonForegrounds();

    private void UpdateSortButtonForegrounds()
    {
        if (SortTimeButton is null || SortHotButton is null)
        {
            return;
        }

        SortTimeButton.Foreground = SortTimeButton.IsChecked == true ? _selectedForegroundBrush : _normalForegroundBrush;
        SortHotButton.Foreground = SortHotButton.IsChecked == true ? _selectedForegroundBrush : _normalForegroundBrush;
    }

    private static Color GetAccentContrastColor()
    {
        Color accent;
        try
        {
            accent = Application.Current.Resources["AccentFillColorDefaultBrush"] is SolidColorBrush brush
                ? brush.Color
                : Color.FromArgb(255, 0, 120, 212);
        }
        catch
        {
            accent = Color.FromArgb(255, 0, 120, 212);
        }

        var luminance = (0.2126 * Linearize(accent.R))
            + (0.7152 * Linearize(accent.G))
            + (0.0722 * Linearize(accent.B));
        return luminance > 0.55
            ? Color.FromArgb(255, 0, 0, 0)
            : Color.FromArgb(255, 255, 255, 255);
    }

    private static double Linearize(byte channel)
    {
        var value = channel / 255d;
        return value <= 0.03928
            ? value / 12.92
            : Math.Pow((value + 0.055) / 1.055, 2.4);
    }

    private async void OnSortTimeClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try
        {
            await ViewModel.ChangeVideoSortAsync(UserVideoSortMode.Time);
            UpdateSortButtonForegrounds();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "切换视频时间排序失败");
        }
    }

    private async void OnSortHotClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        try
        {
            await ViewModel.ChangeVideoSortAsync(UserVideoSortMode.Hot);
            UpdateSortButtonForegrounds();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "切换视频热度排序失败");
        }
    }

    private void OnSelectorChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem is null)
        {
            return;
        }

        var item = sender.SelectedItem.Tag as UserMomentDetailViewModel;
        if (item is not null && item != ViewModel.SelectedSection)
        {
            ViewModel.SelectSectionCommand.Execute(item);
        }
    }

    private void InitializeChildPartitions()
    {
        Selector.Items.Clear();
        if (ViewModel.Sections is not null)
        {
            foreach (var item in ViewModel.Sections)
            {
                Selector.Items.Add(new SelectorBarItem()
                {
                    Text = item.Title,
                    Tag = item,
                });
            }
        }

        Selector.SelectedItem = Selector.Items.FirstOrDefault(p => p.Tag == ViewModel.SelectedSection);
    }
}
