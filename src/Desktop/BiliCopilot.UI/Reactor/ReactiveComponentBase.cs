// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace BiliCopilot.UI.Reactor;

/// <summary>通过 Reactor Context 共享的一组界面字体（避免嵌套组件各自重复订阅字体服务）.</summary>
internal sealed record ReactorFontSet(string Body, string Small, string Display);

/// <summary>界面字体 Context；由外层卡片提供，后代用 UseContext 读取.</summary>
internal static class ReactorFontContext
{
    internal static readonly Context<ReactorFontSet?> UiFonts = new(null, "Bili.UiFonts");
}

/// <summary>
/// 进程级无障碍偏好快照（减少动态效果 + 高对比度）.
/// </summary>
/// <param name="ReducedMotion">系统是否关闭动画或请求减少动态效果.</param>
/// <param name="HighContrast">系统是否处于高对比度（Forced Colors）模式.</param>
public readonly record struct AccessibilityPreferences(bool ReducedMotion, bool HighContrast);

/// <summary>
/// 共享的系统无障碍偏好外部存储：全进程仅持有 1 份 <see cref="UISettings"/> 与
/// <see cref="AccessibilitySettings"/>，避免高基数卡片列表（如推荐流 / 动态流）为每张卡片各建一份 WinRT COM 监听.
/// 低基数单例组件（如设置卡片）可直接调用 <c>UseReducedMotion()</c> / <c>UseHighContrast()</c>.
/// </summary>
internal static class SystemAccessibilityStore
{
    private static readonly Lock Gate = new();
    private static bool _initialized;
    private static UISettings? _uiSettings;
    private static AccessibilitySettings? _a11ySettings;
    private static AccessibilityPreferences _snapshot;
    private static event Action? Changed;

    /// <summary>稳定订阅委托，供 <c>UseExternalStore</c> 复用.</summary>
    internal static readonly Func<Action, Action> Subscribe = static onChanged =>
    {
        EnsureInitialized();
        Changed += onChanged;
        return () => Changed -= onChanged;
    };

    /// <summary>稳定快照读取委托，供 <c>UseExternalStore</c> 复用.</summary>
    internal static readonly Func<AccessibilityPreferences> GetSnapshot = static () =>
    {
        EnsureInitialized();
        using (Gate.EnterScope())
        {
            return _snapshot;
        }
    };

    private static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        using (Gate.EnterScope())
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            try
            {
                _uiSettings = new UISettings();
                _a11ySettings = new AccessibilitySettings();
                _snapshot = ReadCurrentUnsafe();
                _uiSettings.ColorValuesChanged += OnSettingsChanged;
                _uiSettings.AnimationsEnabledChanged += OnSettingsChanged;
            }
            catch
            {
                // 无 UI/WinRT 会话（如单元测试）时静默回落到默认关闭态.
                _uiSettings = null;
                _a11ySettings = null;
                _snapshot = default;
            }
        }
    }

    private static AccessibilityPreferences ReadCurrentUnsafe()
    {
        var reducedMotion = _uiSettings is not null && !_uiSettings.AnimationsEnabled;
        var highContrast = _a11ySettings is not null && _a11ySettings.HighContrast;
        return new AccessibilityPreferences(reducedMotion, highContrast);
    }

    private static void OnSettingsChanged(UISettings sender, object args)
    {
        bool changed;
        using (Gate.EnterScope())
        {
            var next = ReadCurrentUnsafe();
            changed = next != _snapshot;
            if (changed)
            {
                _snapshot = next;
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }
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
    /// 通过 Reactor 原生 <c>UseExternalStore</c> 订阅共享的系统无障碍偏好
    /// （减少动态效果 + 高对比度），适用于视频卡片/动态卡片等高基数列表项.
    /// 低基数单例组件可直接调用 Reactor 内置的 <c>UseReducedMotion()</c> / <c>UseHighContrast()</c>.
    /// </summary>
    /// <returns>当前系统无障碍偏好快照.</returns>
    protected AccessibilityPreferences UseAccessibilityPreferences()
        => UseExternalStore(SystemAccessibilityStore.Subscribe, SystemAccessibilityStore.GetSnapshot);

    /// <summary>
    /// 在高对比度模式下优先返回系统强制配色画刷，否则返回常规画刷.
    /// </summary>
    /// <param name="highContrast">当前是否处于高对比度模式.</param>
    /// <param name="highContrastResourceKey">WinUI 系统高对比度资源键（如 <c>SystemColorWindowTextColorBrush</c>）.</param>
    /// <param name="normalBrush">常规主题下使用的画刷.</param>
    /// <returns>匹配当前对比度模式的画刷.</returns>
    protected static Brush ResolveContrastBrush(bool highContrast, string highContrastResourceKey, Brush normalBrush)
    {
        if (highContrast
            && Application.Current?.Resources.TryGetValue(highContrastResourceKey, out var value) == true
            && value is Brush hcBrush)
        {
            return hcBrush;
        }

        return normalBrush;
    }

    /// <summary>
    /// 手动触发一次组件重渲染（供外部事件钩子调用）.
    /// </summary>
    /// <param name="setVersion">状态更新委托.</param>
    protected void BumpSubscriptionVersion(Action<int> setVersion)
        => setVersion(++_subscriptionVersion);
}
