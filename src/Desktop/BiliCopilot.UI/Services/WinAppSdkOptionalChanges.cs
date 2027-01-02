// Copyright (c) Bili Copilot. All rights reserved.

using System.Text;
using Microsoft.UI.Xaml.Settings;

namespace BiliCopilot.UI.Services;

/// <summary>
/// WinAppSDK 2.7.1-experimental 的 XAML 可选变更（<see cref="XamlOptionalChanges"/>）接入点.
/// <para>
/// 必须在 <c>Microsoft.UI.Xaml.Application.Start</c> 之前、且只在主线程调用一次：
/// XamlOptionalChanges 是进程级状态，XAML 初始化时会自动锁定（之后再调会抛
/// <see cref="InvalidOperationException"/>）。因此本类在 <c>Program.Main</c> 里调用，
/// 不在 App 构造函数里调用.
/// </para>
/// <para>
/// 每个变更都先 <see cref="XamlOptionalChanges.EnableChange"/> 再回读
/// <see cref="XamlOptionalChanges.IsChangeEnabled"/>，两项结果都写 StartupTrace；
/// Serilog 在启动早期还没配好，所以由 App.OnLaunched 在依赖注入初始化后调
/// <see cref="LogSummary"/> 补写启动日志.
/// </para>
/// <para>
/// 环境变量总开关：<c>BILICOPILOT_DISABLE_XAML_OPTIONAL_CHANGES=1</c>（全部不启用，
/// 回退到 WinUI 默认行为）. 单项关闭（值 1/true/yes/on）：
/// <list type="bullet">
/// <item><c>BILICOPILOT_DISABLE_XAML_DEFAULT_STYLE_OPTIMIZATIONS</c> — DefaultStyleOptimizations</item>
/// <item><c>BILICOPILOT_DISABLE_XAML_OPTIMIZE_APPLY_STYLES</c> — OptimizeApplyStyles</item>
/// <item><c>BILICOPILOT_DISABLE_XAML_DEFER_CONTEXT_FLYOUT_INIT</c> — DeferContextFlyoutInit（兼容旧变量 <c>BILI_DEFER_CONTEXT_FLYOUT=0</c>）</item>
/// <item><c>BILICOPILOT_DISABLE_XAML_ICON_NO_GRID_OPTIMIZATION</c> — IconNoGridOptimization</item>
/// </list>
/// </para>
/// </summary>
public static class WinAppSdkOptionalChanges
{
    /// <summary>总开关：设为 1 时一个实验变更都不启用.</summary>
    public const string MasterDisableEnv = "BILICOPILOT_DISABLE_XAML_OPTIONAL_CHANGES";

    /// <summary>关闭 DefaultStyleOptimizations 的环境变量.</summary>
    public const string DefaultStyleDisableEnv = "BILICOPILOT_DISABLE_XAML_DEFAULT_STYLE_OPTIMIZATIONS";

    /// <summary>关闭 OptimizeApplyStyles 的环境变量.</summary>
    public const string OptimizeApplyStylesDisableEnv = "BILICOPILOT_DISABLE_XAML_OPTIMIZE_APPLY_STYLES";

    /// <summary>关闭 DeferContextFlyoutInit 的环境变量.</summary>
    public const string DeferContextFlyoutDisableEnv = "BILICOPILOT_DISABLE_XAML_DEFER_CONTEXT_FLYOUT_INIT";

    /// <summary>关闭 IconNoGridOptimization 的环境变量.</summary>
    public const string IconNoGridDisableEnv = "BILICOPILOT_DISABLE_XAML_ICON_NO_GRID_OPTIMIZATION";

    private const string LegacyDeferContextFlyoutEnv = "BILI_DEFER_CONTEXT_FLYOUT";

    private static readonly Lock SyncRoot = new();
    private static readonly List<ChangeState> States = [];
    private static bool _applied;

    /// <summary>
    /// 是否已执行过 <see cref="Apply"/>.
    /// </summary>
    public static bool Applied => _applied;

    /// <summary>
    /// 是否被总开关整体禁用.
    /// </summary>
    public static bool DisabledByEnvironment { get; private set; }

    /// <summary>DefaultStyleOptimizations 当前是否生效（供设置/诊断读取）.</summary>
    public static bool DefaultStyleOptimizationsEnabled { get; private set; }

    /// <summary>OptimizeApplyStyles 当前是否生效.</summary>
    public static bool OptimizeApplyStylesEnabled { get; private set; }

    /// <summary>DeferContextFlyoutInit 当前是否生效.</summary>
    public static bool DeferContextFlyoutInitEnabled { get; private set; }

    /// <summary>IconNoGridOptimization 当前是否生效.</summary>
    public static bool IconNoGridOptimizationEnabled { get; private set; }

    /// <summary>
    /// 所有变更的实查结果快照（用于诊断/日志）.
    /// </summary>
    public static IReadOnlyList<ChangeState> Snapshot
    {
        get
        {
            lock (SyncRoot)
            {
                return States.ToArray();
            }
        }
    }

    /// <summary>
    /// 在 <c>Application.Start</c> 之前应用全部 XAML 可选变更. 重复调用是空操作.
    /// </summary>
    public static void Apply()
    {
        lock (SyncRoot)
        {
            if (_applied)
            {
                return;
            }

            _applied = true;
            DisabledByEnvironment = IsTruthy(MasterDisableEnv);

            // 实查 2.7.1-experimental 的 Microsoft.UI.Xaml.winmd：XamlChangeId 只有这 4 个成员。
            // 枚举数值是 WinUI 内部跟踪 ID，不是顺序值，照实查写进日志便于比对.
            var specs = new (string Name, XamlChangeId Id, string DisableEnv, bool LegacyDisable)[]
            {
                (nameof(XamlChangeId.DefaultStyleOptimizations), XamlChangeId.DefaultStyleOptimizations, DefaultStyleDisableEnv, false),
                (nameof(XamlChangeId.OptimizeApplyStyles), XamlChangeId.OptimizeApplyStyles, OptimizeApplyStylesDisableEnv, false),
                (nameof(XamlChangeId.DeferContextFlyoutInit), XamlChangeId.DeferContextFlyoutInit, DeferContextFlyoutDisableEnv, IsLegacyDeferDisabled()),
                (nameof(XamlChangeId.IconNoGridOptimization), XamlChangeId.IconNoGridOptimization, IconNoGridDisableEnv, false),
            };

            foreach (var spec in specs)
            {
                var requested = !DisabledByEnvironment && !IsTruthy(spec.DisableEnv) && !spec.LegacyDisable;
                ApplyOne(spec.Name, spec.Id, requested);
            }

            StartupTrace.Mark(
                "xaml-optional-changes:summary",
                $"masterDisable={DisabledByEnvironment} isLocked={ReadIsLocked()} | " + string.Join(" | ", Snapshot.Select(s => $"{s.Name}={s.Enabled}(requested={s.Requested},id={s.Id})")));
        }
    }

    /// <summary>
    /// 当前 <see cref="XamlOptionalChanges"/> 是否已锁定（XAML 初始化后自动锁定）.
    /// </summary>
    public static bool IsLocked => ReadIsLocked();

    private static bool ReadIsLocked()
    {
        try
        {
            return XamlOptionalChanges.IsLocked();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把已应用的结果写入 Serilog 启动日志（须在 Serilog 配置完成后调用）.
    /// </summary>
    public static void LogSummary()
    {
        try
        {
            Serilog.Log.Information(
                "WinAppSDK XAML 可选变更：总开关禁用={Disabled}，已锁定={Locked}，已启用={Enabled}",
                DisabledByEnvironment,
                ReadIsLocked(),
                string.Join(",", Snapshot.Where(s => s.Enabled).Select(s => s.Name)));
            foreach (var state in Snapshot)
            {
                Serilog.Log.Information(
                    "WinAppSDK XAML 可选变更：{Name} id={Id} requested={Requested} enabled={Enabled} {Detail}",
                    state.Name,
                    state.Id,
                    state.Requested,
                    state.Enabled,
                    state.Detail);
            }
        }
        catch
        {
            // 日志失败不能影响启动.
        }
    }

    /// <summary>
    /// 生成一行人类可读的诊断文本.
    /// </summary>
    /// <returns>形如 <c>DefaultStyleOptimizations=True;...</c> 的摘要.</returns>
    public static string Describe()
    {
        var builder = new StringBuilder();
        foreach (var state in Snapshot)
        {
            builder.Append(state.Name).Append('=').Append(state.Enabled).Append(';');
        }

        return builder.ToString();
    }

    private static void ApplyOne(string name, XamlChangeId id, bool requested)
    {
        var enabled = false;
        var enableResult = false;
        var detail = requested ? "requested" : "skipped-by-env";
        try
        {
            if (requested)
            {
                // EnableChange 返回 false 表示此 SDK 版本不认识该枚举值（变更不存在），不是异常.
                enableResult = XamlOptionalChanges.EnableChange(id);
                detail = $"EnableChange={enableResult}";
            }
            else
            {
                // 被总开关/单项开关禁用时显式调用 DisableChange，避免某项将来变为默认开启时仍生效.
                var disableResult = XamlOptionalChanges.DisableChange(id);
                detail = $"skipped-by-env DisableChange={disableResult}";
            }

            // IsChangeEnabled 任何时刻都可调用、不会抛；把默认/实际状态照实记下来.
            enabled = XamlOptionalChanges.IsChangeEnabled(id);
        }
        catch (Exception ex)
        {
            detail = $"exception={ex.GetType().Name}:{ex.Message}";
            StartupTrace.Fail($"xaml-optional-change:{name}", ex);
        }

        var state = new ChangeState(name, (int)id, requested, enableResult, enabled, detail);
        States.Add(state);

        switch (name)
        {
            case nameof(XamlChangeId.DefaultStyleOptimizations):
                DefaultStyleOptimizationsEnabled = enabled;
                break;
            case nameof(XamlChangeId.OptimizeApplyStyles):
                OptimizeApplyStylesEnabled = enabled;
                break;
            case nameof(XamlChangeId.DeferContextFlyoutInit):
                DeferContextFlyoutInitEnabled = enabled;
                break;
            case nameof(XamlChangeId.IconNoGridOptimization):
                IconNoGridOptimizationEnabled = enabled;
                break;
        }

        StartupTrace.Mark(
            "xaml-optional-changes:item",
            $"{name} id={(int)id} requested={requested} enableResult={enableResult} enabled={enabled} {detail}");
    }

    private static bool IsLegacyDeferDisabled()
    {
        var raw = Environment.GetEnvironmentVariable(LegacyDeferContextFlyoutEnv);
        return !string.IsNullOrWhiteSpace(raw) && !IsTrueValue(raw);
    }

    private static bool IsTruthy(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(raw) && IsTrueValue(raw);
    }

    private static bool IsTrueValue(string raw)
    {
        var value = raw.Trim();
        return string.Equals(value, "1", StringComparison.Ordinal)
            || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 单个 XAML 可选变更的实查结果.
    /// </summary>
    /// <param name="Name">枚举成员名.</param>
    /// <param name="Id">枚举数值.</param>
    /// <param name="Requested">本次是否尝试启用（false 表示被环境变量跳过）.</param>
    /// <param name="EnableResult">EnableChange 的返回值.</param>
    /// <param name="Enabled">回读 IsChangeEnabled 的最终结果.</param>
    /// <param name="Detail">附加诊断信息.</param>
    public sealed record ChangeState(string Name, int Id, bool Requested, bool EnableResult, bool Enabled, string Detail);
}
