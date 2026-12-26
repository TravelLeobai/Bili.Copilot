// Copyright (c) Bili Copilot. All rights reserved.
using System.Diagnostics.CodeAnalysis;

using BiliCopilot.UI.Pages;
using BiliCopilot.UI.ViewModels.View;
using CommunityToolkit.WinUI.Animations;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.Controls;

public sealed partial class OverlayFrame : LayoutUserControlBase
{
    private bool _hasOverlay;

    public OverlayFrame()
    {
        InitializeComponent();
    }

    // 浮层底色的唯一依据是「RootGrid 里有没有子元素」，而子元素只在这个类里增删
    // （NavigateTo / GoBack / ClearBackStack）。原先挂 RootGrid.LayoutUpdated 去轮询，
    // 每次布局扫描都会调一次，而实际上只有这三处会改变结果.
    private void SyncOverlayBackground()
    {
        var hasOverlay = RootGrid.Children.Count > 0;
        var isTransparentTop = hasOverlay && RootGrid.Children[^1] is Pages.Overlay.MomentDetailPage;
        _hasOverlay = hasOverlay && !isTransparentTop;
        RootGrid.Background = _hasOverlay ? ResolveOverlayBackground() : null;
    }

    private Microsoft.UI.Xaml.Media.Brush ResolveOverlayBackground()
    {
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue("SolidBackgroundFillColorBaseBrush", out var value)
            && value is Microsoft.UI.Xaml.Media.Brush brush)
        {
            return brush;
        }

        var isDark = RootGrid.ActualTheme != Microsoft.UI.Xaml.ElementTheme.Light;
        return new Microsoft.UI.Xaml.Media.SolidColorBrush(
            isDark ? Windows.UI.Color.FromArgb(255, 32, 32, 32) : Windows.UI.Color.FromArgb(255, 243, 243, 243));
    }

    /// <summary>
    /// 显隐整块浮层：主页面切回来时必须收起，否则浮层内容会盖住主框架.
    /// </summary>
    public void SetOpen(bool isOpen)
        => Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;

    public List<object> GetBackStack()
        => [.. RootGrid.Children];

    public void ClearBackStack()
    {
        RootGrid.Children.Clear();
        SyncOverlayBackground();
    }

    public void GoBack()
    {
        if (RootGrid.Children.Count > 0)
        {
            RootGrid.Children.RemoveAt(RootGrid.Children.Count - 1);
        }

        SyncOverlayBackground();

        // �������Ԫ�أ������һ��Ԫ������Ϊ�ɼ�
        if (RootGrid.Children.Count > 0)
        {
            foreach (var child in RootGrid.Children)
            {
                child.Visibility = Visibility.Collapsed;
            }

            RootGrid.Children[^1].Visibility = Visibility.Visible;
        }
    }

    public void NavigateTo(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] Type pageType,
        object? parameter = null)
    {
        if (pageType is null)
        {
            return;
        }

        UIElement? targetElement = null;

        // �����Ƿ��Ѵ��ڸ����͵Ŀؼ�
        foreach (var item in RootGrid.Children)
        {
            if (item.GetType() == pageType)
            {
                targetElement = item;
                // ���ʵ���� IMainFramePage������� SetParameter
                if (item is IParameterPage mainFramePage)
                {
                    mainFramePage.SetParameter(parameter);
                }
            }
        }

        if (targetElement == null)
        {
            // δ�ҵ���������ʵ��
            var instance = Activator.CreateInstance(pageType);
            if (instance is UIElement element)
            {
                if (element is Microsoft.UI.Xaml.Controls.Page page)
                {
                    page.Background = null;
                }

                targetElement = element;
                // ���ʵ���� IMainFramePage������� SetParameter
                if (element is IParameterPage mainFramePage)
                {
                    mainFramePage.SetParameter(parameter);
                }

                var showOpacityAnimation = new OpacityAnimation
                {
                    Duration = TimeSpan.FromMilliseconds(200),
                    From = 0,
                    To = 1,
                };
                var hideOpacityAnimation = new OpacityAnimation
                {
                    Duration = TimeSpan.FromMilliseconds(100),
                    From = 1,
                    To = 0,
                };
                var showSet = new ImplicitAnimationSet
                {
                    showOpacityAnimation
                };
                var hideSet = new ImplicitAnimationSet
                {
                    hideOpacityAnimation
                };
                Implicit.SetShowAnimations(element, showSet);
                Implicit.SetHideAnimations(element, hideSet);

                RootGrid.Children.Add(element);
                SyncOverlayBackground();
            }
            else
            {
                // ���Ͳ��� UIElement��ֱ�ӷ���
                return;
            }
        }
        else if (RootGrid.Children.Count > 1)
        {
            // �� targetElement �ƶ������
            RootGrid.Children.Move(Convert.ToUInt32(RootGrid.Children.IndexOf(targetElement)), Convert.ToUInt32(RootGrid.Children.Count - 1));
        }

        SyncOverlayBackground();

        // ���ÿɼ���
        foreach (var child in RootGrid.Children)
        {
            child.Visibility = child == targetElement ? Visibility.Visible : Visibility.Collapsed;
            if (child.Visibility == Visibility.Collapsed && child is ICancelPageViewModel cancelPageViewModel)
            {
                cancelPageViewModel.CancelLoading();
            }
        }
    }

    public object? GetCurrentContent()
    {
        if (RootGrid.Children.Count > 0)
        {
            return RootGrid.Children[^1];
        }

        return default;
    }
}
