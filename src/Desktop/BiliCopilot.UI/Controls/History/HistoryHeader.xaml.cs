// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Richasy.BiliKernel.Models;
using System.ComponentModel;

namespace BiliCopilot.UI.Controls.History;

/// <summary>
/// 历史记录页头部.
/// <para>
/// 分区栏是 WinUI 原生 <see cref="SelectorBar"/>：它没有 ItemsSource，
/// 只能手工维护 <c>Items</c>；而「选中项」和视图模型的 <c>SelectedSection</c>
/// 之前是两套各写各的，于是程序化切换时指示器不动、快速连点还会重复发命令。
/// 这里按搜索页那套受控写法收口：
/// <list type="bullet">
/// <item>重建 Items 之后立刻按 <c>SelectedSection</c> 把选中补回去；</item>
/// <item>SelectionChanged 里先比对身份，相同就返回（幂等）；</item>
/// <item>视图模型侧 <c>SelectedSection</c> 变化时同步选中项。</item>
/// </list>
/// </para>
/// </summary>
public sealed partial class HistoryHeader : HistoryPageControlBase
{
    private bool _syncingSelection;

    /// <summary>
    /// Initializes a new instance of the <see cref="HistoryHeader"/> class.
    /// </summary>
    public HistoryHeader() => InitializeComponent();

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        Selector.SelectionChanged += OnSelectorChanged;
        ViewModel.SectionInitialized += OnViewModelSectionInitialized;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        RebuildSelectorItems();
    }

    /// <inheritdoc/>
    protected override void OnControlUnloaded()
    {
        ViewModel.SectionInitialized -= OnViewModelSectionInitialized;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        Selector.SelectionChanged -= OnSelectorChanged;
    }

    private static string GetSectionName(ViewHistoryTabType type)
    {
        return type switch
        {
            ViewHistoryTabType.Video => ResourceToolkit.GetLocalizedString(StringNames.Video),
            ViewHistoryTabType.Article => ResourceToolkit.GetLocalizedString(StringNames.Article),
            ViewHistoryTabType.Live => ResourceToolkit.GetLocalizedString(StringNames.Live),
            _ => string.Empty,
        };
    }

    private void OnViewModelSectionInitialized(object? sender, EventArgs e)
        => RebuildSelectorItems();

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewModel.SelectedSection))
        {
            SyncSelection();
        }
    }

    private void OnSelectorChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSelection)
        {
            return;
        }

        if (sender.SelectedItem?.Tag is not IHistorySectionDetailViewModel item)
        {
            return;
        }

        // 已经是当前分区：不重复下发（否则每点一次都会重新拉一遍数据）。
        if (ReferenceEquals(ViewModel.SelectedSection, item))
        {
            return;
        }

        ViewModel.SelectSectionCommand.Execute(item);
    }

    private void RebuildSelectorItems()
    {
        _syncingSelection = true;
        try
        {
            Selector.Items.Clear();
            if (ViewModel.Sections is not null)
            {
                foreach (var item in ViewModel.Sections)
                {
                    Selector.Items.Add(new SelectorBarItem()
                    {
                        Text = GetSectionName(item.Type),
                        Tag = item,
                    });
                }
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        SyncSelection();
    }

    private void SyncSelection()
    {
        var current = ViewModel.SelectedSection;
        if (current is null)
        {
            return;
        }

        var target = Selector.Items
            .OfType<SelectorBarItem>()
            .FirstOrDefault(p => ReferenceEquals(p.Tag, current));

        if (target is null || ReferenceEquals(Selector.SelectedItem, target))
        {
            return;
        }

        _syncingSelection = true;
        try
        {
            Selector.SelectedItem = target;
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void OnCleanButtonClick(object sender, RoutedEventArgs e)
        => CleanTip.IsOpen = true;
}