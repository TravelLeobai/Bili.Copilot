// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Reactor;
using BiliCopilot.UI.ViewModels.Items;
using Microsoft.UI.Reactor.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 视频卡片的 Reactor 宿主，模板里只留一行，内容交给 <see cref="VideoCardBody"/> 排.
/// </summary>
public sealed partial class VideoCardReactorHost : UserControl
{
    /// <summary>
    /// 卡片数据.
    /// </summary>
    public static readonly DependencyProperty ViewModelProperty = DependencyProperty.Register(
        nameof(ViewModel), typeof(VideoItemViewModel), typeof(VideoCardReactorHost),
        new PropertyMetadata(null, OnViewModelChanged));

    /// <summary>
    /// 版式.
    /// </summary>
    public static readonly DependencyProperty LayoutProperty = DependencyProperty.Register(
        nameof(Layout), typeof(VideoCardLayout), typeof(VideoCardReactorHost),
        new PropertyMetadata(VideoCardLayout.Recommend, OnViewModelChanged));

    private ReactorHostControl? _host;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoCardReactorHost"/> class.
    /// </summary>
    public VideoCardReactorHost() => InitializeComponent();

    /// <summary>
    /// 卡片数据.
    /// </summary>
    public VideoItemViewModel? ViewModel
    {
        get => (VideoItemViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    /// <summary>
    /// 版式.
    /// </summary>
    public VideoCardLayout Layout
    {
        get => (VideoCardLayout)GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    private static void OnViewModelChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => (sender as VideoCardReactorHost)?.Mount();

    /// <summary>上一次真正 Mount 出去的 VM（用来挡住重复 Mount）。</summary>
    private VideoItemViewModel? _mountedVm;

    /// <summary>上一次真正 Mount 出去的版式。</summary>
    private VideoCardLayout _mountedLayout;

    private void Mount()
    {
        if (ViewModel is null)
        {
            if (_host is not null)
            {
                // 只 Remove 不 Dispose 会让上次的 Reactor 树继续挂在宿主里跑 Render；
                // 卡片被回收时这是实打实的泄漏.
                RootGrid.Children.Remove(_host);
                _host.Dispose();
                _host = null;
            }

            _mountedVm = null;
            return;
        }

        // ViewModel 与 Layout 是两个 DP，各自都会触发一次本方法（构造时 SetValue 两次）。
        // 没有守卫的话每张卡都要整树重建两遍；而且 ReactorHostControl.Mount 本身是「换根」语义，
        // 同一个 body 重复挂也只是白跑.
        if (ReferenceEquals(_mountedVm, ViewModel) && _mountedLayout == Layout)
        {
            return;
        }

        // 视图模型变了（列表筛选 / 容器回收）时不能继续用旧宿主：
        // ReactorHostControl 换根时会复用旧树里的 XAML 宿主，而封面 XamlHostElement 的
        // 更新回调不负责重新赋 Source，结果就是「标题换成新视频、封面还留着上一个」。
        // 这里直接换一个干净宿主，保证每张卡拿到的都是新 VM 的封面和文字。
        if (_host is not null)
        {
            RootGrid.Children.Remove(_host);
            _host.Dispose();
            _host = null;
        }

        _host = new ReactorHostControl();
        RootGrid.Children.Add(_host);
        _host.Mount(new VideoCardBody(ViewModel, Layout));
        _mountedVm = ViewModel;
        _mountedLayout = Layout;
    }
}
