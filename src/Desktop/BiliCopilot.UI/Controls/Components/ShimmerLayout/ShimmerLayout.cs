// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;
using Richasy.WinUIKernel.Share.Base;
using Windows.UI.ViewManagement;

namespace BiliCopilot.UI.Controls.Components;

/// <summary>
/// 骨架占位图.
/// <para>
/// 这个控件的模板里铺了十几个 <c>Shimmer</c>，每个都会跑 Composition 动画。原来他们的
/// <c>IsActive</c> 直接绑到 <see cref="IsActive"/>，于是出现两种白烧 GPU 的情况：
/// <list type="bullet">
/// <item>控件被 <c>Collapsed</c> 或滚出视口（页面还在树上、<c>IsLoaded</c> 仍为 true）——动画照跑；</item>
/// <item>用户已经在系统里关掉动画效果——动画照跑。</item>
/// </list>
/// 现在统一由 <see cref="IsAnimating"/> 决定：只有「业务上要求动」+「确实在树上且可见」+「系统允许动画」
/// 三者同时成立才启动，任一不成立立刻停。
/// </para>
/// </summary>
public sealed partial class ShimmerLayout : LayoutControlBase
{
    /// <summary>
    /// <see cref="IsActive"/> 的依赖属性.
    /// </summary>
    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(ShimmerLayout), new PropertyMetadata(default, OnAnimationStateInputChanged));

    /// <summary>
    /// 实际驱动模板内 Shimmer 的状态（只读，模板绑它）.
    /// </summary>
    public static readonly DependencyProperty IsAnimatingProperty =
        DependencyProperty.Register(nameof(IsAnimating), typeof(bool), typeof(ShimmerLayout), new PropertyMetadata(default));

    private static readonly UISettings SystemUiSettings = new();

    private static readonly object InstancesLock = new();

    private static readonly List<WeakReference<ShimmerLayout>> LiveInstances = [];

    private static bool _systemAnimationsEnabled = SystemUiSettings.AnimationsEnabled;

    static ShimmerLayout()
    {
        // 系统「动画效果」开关变了就重算所有实例：静态事件只挂一次，别在每个实例构造函数里挂。
        SystemUiSettings.AnimationsEnabledChanged += (_, _) =>
        {
            _systemAnimationsEnabled = SystemUiSettings.AnimationsEnabled;
            RefreshAllInstances();
        };
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShimmerLayout"/> class.
    /// </summary>
    public ShimmerLayout()
    {
        DefaultStyleKey = typeof(ShimmerLayout);

        lock (InstancesLock)
        {
            LiveInstances.Add(new WeakReference<ShimmerLayout>(this));
        }

        Loaded += (_, _) => UpdateIsAnimating();
        Unloaded += (_, _) => UpdateIsAnimating();

        // Collapsed 的元素依旧 IsLoaded，仅靠上面两个事件判断不出来。
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => UpdateIsAnimating());
    }

    /// <summary>
    /// 是否激活.
    /// </summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>
    /// Gets a value indicating whether 模板内的 Shimmer 是否应该真的在跑动画.
    /// </summary>
    public bool IsAnimating
    {
        get => (bool)GetValue(IsAnimatingProperty);
        private set => SetValue(IsAnimatingProperty, value);
    }

    private static void OnAnimationStateInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ShimmerLayout)d).UpdateIsAnimating();

    private static void RefreshAllInstances()
    {
        // 系统设置变化是低频事件：只遍历注册过的实例（弱引用），不遍历整棵可视树。
        lock (InstancesLock)
        {
            for (var i = LiveInstances.Count - 1; i >= 0; i--)
            {
                if (LiveInstances[i].TryGetTarget(out var shimmer))
                {
                    shimmer.UpdateIsAnimating();
                }
                else
                {
                    LiveInstances.RemoveAt(i);
                }
            }
        }
    }
    private void UpdateIsAnimating()
        => IsAnimating = IsActive
            && _systemAnimationsEnabled
            && IsLoaded
            && Visibility == Visibility.Visible
            && ActualWidth > 0
            && ActualHeight > 0;
}