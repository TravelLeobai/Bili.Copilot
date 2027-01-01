// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Reactor.Core;

namespace BiliCopilot.UI.Reactor;

/// <summary>通过 Reactor Context 共享的一组界面字体（避免嵌套组件各自重复订阅字体服务）.</summary>
internal sealed record ReactorFontSet(string Body, string Small, string Display);

/// <summary>界面字体 Context；由外层卡片提供，后代用 UseContext 读取.</summary>
internal static class ReactorFontContext
{
    internal static readonly Context<ReactorFontSet?> UiFonts = new(null, "Bili.UiFonts");
}

/// <summary>
/// 提供细粒度属性与集合订阅钩子的 Reactor 组件基类，替代会整树遍历订阅的 <c>UseObservableTree</c>.
/// </summary>
public abstract class ReactiveComponentBase : Microsoft.UI.Reactor.Core.Component
{
    private int _subscriptionVersion;

    /// <summary>
    /// 订阅单个属性变更（<see cref="INotifyPropertyChanged"/>）.
    /// </summary>
    /// <param name="source">属性变更源.</param>
    /// <param name="propertyName">触发重渲染的属性名.</param>
    protected void UsePropertySubscription(INotifyPropertyChanged source, string propertyName)
    {
        var (version, setVersion) = UseState(0);
        _ = version;
        UseEffect(
            () =>
            {
                void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.PropertyName)
                        || string.Equals(e.PropertyName, propertyName, StringComparison.Ordinal))
                    {
                        setVersion(++_subscriptionVersion);
                    }
                }

                source.PropertyChanged += OnPropertyChanged;
                return () => source.PropertyChanged -= OnPropertyChanged;
            },
            source);
    }

    /// <summary>
    /// 订阅白名单内的属性变更（<see cref="INotifyPropertyChanged"/>）.
    /// </summary>
    /// <param name="source">属性变更源.</param>
    /// <param name="propertyNames">触发重渲染的属性名集合.</param>
    protected void UsePropertySubscription(INotifyPropertyChanged source, IReadOnlySet<string> propertyNames)
    {
        var (version, setVersion) = UseState(0);
        _ = version;
        UseEffect(
            () =>
            {
                void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.PropertyName) || propertyNames.Contains(e.PropertyName))
                    {
                        setVersion(++_subscriptionVersion);
                    }
                }

                source.PropertyChanged += OnPropertyChanged;
                return () => source.PropertyChanged -= OnPropertyChanged;
            },
            source);
    }

    /// <summary>
    /// 订阅集合增删变更（<see cref="INotifyCollectionChanged"/>）.
    /// </summary>
    /// <param name="collection">可观察集合.</param>
    /// <param name="onChanged">可选附加回调（如队列预取检查）.</param>
    protected void UseCollectionSubscription(INotifyCollectionChanged collection, Action? onChanged = null)
    {
        var (version, setVersion) = UseState(0);
        _ = version;
        UseEffect(
            () =>
            {
                void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
                {
                    onChanged?.Invoke();
                    setVersion(++_subscriptionVersion);
                }

                collection.CollectionChanged += OnCollectionChanged;
                return () => collection.CollectionChanged -= OnCollectionChanged;
            },
            collection);
    }

    /// <summary>
    /// 订阅界面自定义字体变更，并返回当前正文、小字（micro/small opsz）与标题（display opsz）字体链.
    /// 当外层组件已通过 <see cref="ReactorFontContext.UiFonts"/> 提供字体上下文时，不再重复订阅全局事件.
    /// </summary>
    protected (string BodyFamily, string SmallFamily, string DisplayFamily) UseUiFonts()
    {
        var provided = UseContext(ReactorFontContext.UiFonts);
        var hasProvider = provided is not null;
        var (version, setVersion) = UseState(0);
        _ = version;
        UseEffect(
            () =>
            {
                if (hasProvider)
                {
                    return static () => { };
                }

                var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                void OnFontChanged(object? sender, EventArgs e)
                {
                    if (dispatcher is null || dispatcher.HasThreadAccess)
                    {
                        setVersion(++_subscriptionVersion);
                        return;
                    }

                    dispatcher.TryEnqueue(() => setVersion(++_subscriptionVersion));
                }

                Services.UiFontService.FontChanged += OnFontChanged;
                return () => Services.UiFontService.FontChanged -= OnFontChanged;
            },
            hasProvider);

        if (provided is not null)
        {
            return (provided.Body, provided.Small, provided.Display);
        }

        return (
            Services.UiFontService.CurrentFamilyString,
            Services.UiFontService.ResolveSmallFamilyString(),
            Services.UiFontService.ResolveDisplayFamilyString());
    }

    /// <summary>
    /// 手动触发一次组件重渲染（供外部事件钩子调用）.
    /// </summary>
    /// <param name="setVersion">状态更新委托.</param>
    protected void BumpSubscriptionVersion(Action<int> setVersion)
        => setVersion(++_subscriptionVersion);
}
