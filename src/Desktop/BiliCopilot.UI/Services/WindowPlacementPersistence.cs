// Copyright (c) Bili Copilot. All rights reserved.

using Microsoft.UI.Xaml;

namespace BiliCopilot.UI.Services;

/// <summary>
/// WinAppSDK 2.7.1-experimental 的 <c>Window.PlacementId</c> 窗口位置持久化接入点.
/// <para>
/// 实查 2.7.1-experimental 的 <c>Microsoft.UI.Xaml.winmd</c>：PlacementId 挂在
/// <see cref="Window"/>（<c>IWindowFeature_ExperimentalApi</c>）上，不是 AppWindow；
/// 只对 Overlapped presenter 且非空 ID 生效。WinUI 在窗口关闭时把位置/尺寸/状态存到
/// ApplicationData.GetDefault()，并在首次 <c>Window.Activate()</c> 时应用；
/// 仅支持有包身份的进程（未打包时无 ApplicationData，自动退回手动逻辑）.
/// </para>
/// <para>
/// 与现有手动 <c>MoveAndResize</c>/本地设置读写不互相覆盖：
/// <list type="bullet">
/// <item>PlacementId 生效时，构造函数里仍按旧逻辑摆一次“兜底位置”（首次运行/旧版本升级迁移用），
/// 首次 Activate 时 WinUI 若有已保存的 placement 会覆盖它；</item>
/// <item>首次 Activated 事件里不再调用 MoveAndResize / 手动 Maximize，避免把刚恢复的 placement 盖掉；</item>
/// <item>本地 SettingNames.* 的保存逻辑保留，作为关闭 PlacementId（或未打包运行）时的回退.</item>
/// </list>
/// </para>
/// <para>
/// 一键回退：环境变量 <c>BILICOPILOT_DISABLE_WINDOW_PLACEMENT_ID=1</c>（回到旧的纯手动恢复逻辑）.
/// </para>
/// </summary>
public static class WindowPlacementPersistence
{
    /// <summary>关闭 PlacementId 持久化的环境变量.</summary>
    public const string DisableEnv = "BILICOPILOT_DISABLE_WINDOW_PLACEMENT_ID";

    /// <summary>主窗口的稳定唯一 PlacementId.</summary>
    public const string MainWindowId = "BiliCopilot.MainWindow";

    /// <summary>图片浏览窗口的稳定唯一 PlacementId.</summary>
    public const string GalleryWindowId = "BiliCopilot.GalleryWindow";

    /// <summary>
    /// 当前进程是否可以/应该使用 Window.PlacementId（总开关 + 包身份）.
    /// </summary>
    public static bool IsAvailable
    {
        get
        {
            if (IsTruthy(DisableEnv))
            {
                return false;
            }

            try
            {
                _ = Windows.ApplicationModel.Package.Current.Id.Name;
                return true;
            }
            catch
            {
                // 未打包（例如 dotnet build 直接跑 exe）：没有 ApplicationData，WinUI 也不会持久化 placement.
                return false;
            }
        }
    }

    /// <summary>
    /// 给窗口设置 PlacementId（须在首次 Activate 之前调用）. 失败时降级返回 false，不抛异常.
    /// </summary>
    /// <param name="window">WinUI 窗口.</param>
    /// <param name="placementId">稳定唯一 ID.</param>
    /// <returns>true 表示 PlacementId 已设置，调用方应跳过后续手动恢复；false 表示走旧手动逻辑.</returns>
    public static bool TryApply(Window window, string placementId)
    {
        if (!IsAvailable)
        {
            StartupTrace.Mark("window-placement-id:skipped", $"id={placementId} reason=disabled-or-unpackaged");
            return false;
        }

        try
        {
#pragma warning disable CS8305 // Window.PlacementId 在 2.7.1-experimental 标记为 [Experimental]，只在封装处用一次.
            window.PlacementId = placementId;
#pragma warning restore CS8305
            StartupTrace.Mark("window-placement-id:set", $"id={placementId} window={window.GetType().Name}");
            return true;
        }
        catch (Exception ex)
        {
            StartupTrace.Fail($"window-placement-id:{placementId}", ex);
            return false;
        }
    }

    private static bool IsTruthy(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var value = raw.Trim();
        return string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    }
}
