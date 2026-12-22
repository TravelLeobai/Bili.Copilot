// Copyright (c) Bili Copilot. All rights reserved.

using System.ComponentModel;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.Core;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Richasy.WinUIKernel.Share.Toolkits;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// 弹幕显示选项.
/// </summary>
public sealed partial class DanmakuDisplayOptions : DanmakuControlBase
{
    private bool _isSyncingAxis;
    private bool _isSyncingStaticWeight;
    private DanmakuRenderViewModel? _subscribedViewModel;

    /// <summary>
    /// Initializes a new instance of the <see cref="DanmakuDisplayOptions"/> class.
    /// </summary>
    public DanmakuDisplayOptions()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            AttachViewModel(ViewModel);
            SyncAxisSliders();
            SyncStaticWeightSelection();
        };
        Unloaded += (_, _) => DetachViewModel();
    }

    /// <inheritdoc/>
    protected override void OnControlLoaded()
    {
        var renderer = SettingsToolkit.ReadLocalSetting(SettingNames.DanmakuRenderer, DanmakuRendererType.Win2D);
        RendererComboBox.SelectedIndex = renderer == DanmakuRendererType.DirectX ? 0 : 1;
        DanmakuFontComboBox.SelectedItem = ViewModel?.Fonts.FirstOrDefault(p => p.LocalName == ViewModel.DanmakuFontFamily);
        AttachViewModel(ViewModel);
        // 先铺 Min/Max 再回填 Value：Slider 默认 Max=100，先填 Value 会被夹到 100 并 TwoWay 写回 ViewModel，
        // 把上次保存的 wght/wdth（如 720/95）覆盖成 100 —— 这就是字重/字宽调整记不住的原因.
        SyncAxisSliders();
        SyncStaticWeightSelection();
    }

    /// <inheritdoc/>
    protected override void OnViewModelChanged(DanmakuRenderViewModel? oldValue, DanmakuRenderViewModel? newValue)
    {
        if (ReferenceEquals(oldValue, newValue))
        {
            return;
        }

        DetachViewModel();
        AttachViewModel(newValue);
        SyncAxisSliders();
        SyncStaticWeightSelection();
    }

    private void AttachViewModel(DanmakuRenderViewModel? viewModel)
    {
        if (viewModel is null || ReferenceEquals(_subscribedViewModel, viewModel))
        {
            return;
        }

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _subscribedViewModel = viewModel;
        _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void DetachViewModel()
    {
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _subscribedViewModel = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DanmakuRenderViewModel.DanmakuVariationWeight)
            or nameof(DanmakuRenderViewModel.DanmakuVariationWidth)
            or nameof(DanmakuRenderViewModel.DanmakuWeightAxisMin)
            or nameof(DanmakuRenderViewModel.DanmakuWeightAxisMax)
            or nameof(DanmakuRenderViewModel.DanmakuWidthAxisMin)
            or nameof(DanmakuRenderViewModel.DanmakuWidthAxisMax))
        {
            SyncAxisSliders();
        }

        if (e.PropertyName is nameof(DanmakuRenderViewModel.DanmakuStaticWeightOptions)
            or nameof(DanmakuRenderViewModel.DanmakuStaticWeightIndex)
            or nameof(DanmakuRenderViewModel.DanmakuHasStaticWeightVariants))
        {
            // ItemsSource 的 x:Bind 更新可能晚于本回调，排到队列末尾再回填选中项.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ViewModel is not null)
                {
                    SyncStaticWeightSelection();
                }
            });
        }
    }

    private void SyncAxisSliders()
    {
        if (ViewModel is null)
        {
            return;
        }

        _isSyncingAxis = true;
        try
        {
            DanmakuWeightAxisSlider.Minimum = ViewModel.DanmakuWeightAxisMin;
            DanmakuWeightAxisSlider.Maximum = ViewModel.DanmakuWeightAxisMax;
            var weight = Math.Clamp(ViewModel.DanmakuVariationWeight, DanmakuWeightAxisSlider.Minimum, DanmakuWeightAxisSlider.Maximum);
            if (Math.Abs(DanmakuWeightAxisSlider.Value - weight) > 0.001)
            {
                DanmakuWeightAxisSlider.Value = weight;
            }

            DanmakuWidthAxisSlider.Minimum = ViewModel.DanmakuWidthAxisMin;
            DanmakuWidthAxisSlider.Maximum = ViewModel.DanmakuWidthAxisMax;
            var width = Math.Clamp(ViewModel.DanmakuVariationWidth, DanmakuWidthAxisSlider.Minimum, DanmakuWidthAxisSlider.Maximum);
            if (Math.Abs(DanmakuWidthAxisSlider.Value - width) > 0.001)
            {
                DanmakuWidthAxisSlider.Value = width;
            }
        }
        finally
        {
            _isSyncingAxis = false;
        }
    }

    private void SyncStaticWeightSelection()
    {
        if (ViewModel is null)
        {
            return;
        }

        _isSyncingStaticWeight = true;
        try
        {
            var index = ViewModel.DanmakuStaticWeightIndex;
            if (index >= 0
                && index < DanmakuStaticWeightComboBox.Items.Count
                && DanmakuStaticWeightComboBox.SelectedIndex != index)
            {
                DanmakuStaticWeightComboBox.SelectedIndex = index;
            }
        }
        finally
        {
            _isSyncingStaticWeight = false;
        }
    }

    private void OnRendererChanged(object sender, SelectionChangedEventArgs e)
    {
        var index = RendererComboBox.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        var renderer = index == 0 ? DanmakuRendererType.DirectX : DanmakuRendererType.Win2D;
        if (ViewModel.Renderer != renderer)
        {
            ViewModel.Renderer = renderer;
        }
    }

    private void OnDanmakuWeightAxisValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSyncingAxis || ViewModel is null)
        {
            return;
        }

        if (Math.Abs(ViewModel.DanmakuVariationWeight - e.NewValue) > 0.001)
        {
            ViewModel.DanmakuVariationWeight = e.NewValue;
        }
    }

    private void OnDanmakuWidthAxisValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSyncingAxis || ViewModel is null)
        {
            return;
        }

        if (Math.Abs(ViewModel.DanmakuVariationWidth - e.NewValue) > 0.001)
        {
            ViewModel.DanmakuVariationWidth = e.NewValue;
        }
    }

    private void OnDanmakuStaticWeightChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isSyncingStaticWeight || ViewModel is null || DanmakuStaticWeightComboBox.SelectedIndex < 0)
        {
            return;
        }

        ViewModel.DanmakuStaticWeightIndex = DanmakuStaticWeightComboBox.SelectedIndex;
    }

    private void OnDanmakuFontChanged(object sender, SelectionChangedEventArgs e)
    {
        var item = DanmakuFontComboBox.SelectedItem as SystemFont;
        if (item != null && ViewModel.DanmakuFontFamily != item.LocalName)
        {
            ViewModel.DanmakuFontFamily = item.LocalName;
        }
    }
}
