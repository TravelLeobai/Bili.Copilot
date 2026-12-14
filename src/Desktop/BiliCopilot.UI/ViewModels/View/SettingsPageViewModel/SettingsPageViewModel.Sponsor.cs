// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Services.Sponsor;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BiliCopilot.UI.ViewModels.View;

/// <summary>
/// 设置页面视图模型：空降助手服务器节点部分（多节点 / 冷却 / OTA 清单 / 自定义地址）.
/// </summary>
public sealed partial class SettingsPageViewModel
{
    /// <summary>
    /// 是否允许只读回退官方明文 HTTP 镜像（默认关）.
    /// </summary>
    [ObservableProperty]
    public partial bool AllowHttpMirrorFallback { get; set; }

    /// <summary>
    /// 空降助手当前节点链摘要.
    /// </summary>
    [ObservableProperty]
    public partial string SponsorServerStatusText { get; set; }

    /// <summary>
    /// 应用自定义地址 / 更新清单之后的一句回显.
    /// </summary>
    [ObservableProperty]
    public partial string SponsorServerFeedbackText { get; set; }

    /// <summary>
    /// 是否正在更新节点清单.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshSponsorServers))]
    public partial bool IsRefreshingSponsorServers { get; set; }

    /// <summary>
    /// 「更新节点清单」按钮是否可点（初始化完成且没有正在刷新）.
    /// </summary>
    public bool CanRefreshSponsorServers => _isInitialized && !IsRefreshingSponsorServers;

    /// <summary>
    /// 初始化时读一次空降助手服务器设置（由主文件的 <c>InitializeAsync</c> 调用）.
    /// </summary>
    private void LoadSponsorSettings()
    {
        // 之前这块只写不读：重启回来下拉框永远停在「自动」，自定义地址看着像丢了。
        // 现在按存下来的地址反推下标，并把只读 HTTP 回退开关一起读回来.
        AllowHttpMirrorFallback = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockAllowHttpMirror, false);
        var saved = SettingsToolkit.ReadLocalSetting(SettingNames.SponsorBlockServer, string.Empty);
        SponsorServerCustom = SponsorServerRegistry.TryNormalizeServerAddress(saved, out var normalized, out _)
            && normalized is not null
            ? normalized.AbsoluteUri.TrimEnd('/')
            : string.Empty;
        SponsorServerIndex = ResolveSponsorServerIndex(SponsorServerCustom);
        RefreshSponsorServerStatus();
    }

    private static int ResolveSponsorServerIndex(string server)
        => (server ?? string.Empty).TrimEnd('/') switch
        {
            "" => 0,
            "https://sponsor.ajay.app" => 1,
            "https://bsbsb.top" or "https://bsbsb.top/api" => 2,
            _ => 3,
        };

    partial void OnSponsorServerIndexChanged(int value)
    {
        var server = value switch
        {
            // 0 = 「自动」：把自定义项清空，让注册表按官方多节点 + 健康/冷却自己排.
            0 => string.Empty,
            1 => "https://sponsor.ajay.app",
            2 => "https://bsbsb.top",
            _ => SponsorServerCustom,
        };

        SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockServer, server);
        RefreshSponsorServerStatus();
    }

    partial void OnSponsorServerCustomChanged(string value)
    {
        if (SponsorServerIndex == 3)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockServer, value);
            RefreshSponsorServerStatus();
        }
    }

    partial void OnAllowHttpMirrorFallbackChanged(bool value)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockAllowHttpMirror, value);
        RefreshSponsorServerStatus();
        SponsorServerFeedbackText = value
            ? "已允许只读回退到官方明文镜像；写入（提交/投票）仍只走 HTTPS。"
            : "已关闭明文镜像回退，只读请求也只走 HTTPS 节点。";
    }

    /// <summary>
    /// 校验并应用自定义服务器地址（留空 = 恢复官方自动）.
    /// </summary>
    [RelayCommand]
    private void ApplyCustomSponsorServer()
    {
        if (!SponsorServerRegistry.TryNormalizeServerAddress(SponsorServerCustom, out var normalized, out var isHttps))
        {
            SponsorServerFeedbackText = "地址格式无效：请填完整的 http:// 或 https:// 服务器地址（不能带账号信息、查询参数或片段），或留空恢复默认。";
            return;
        }

        var persisted = normalized?.AbsoluteUri.TrimEnd('/') ?? string.Empty;
        SponsorServerCustom = persisted;
        SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockServer, normalized?.AbsoluteUri ?? string.Empty);
        SponsorServerIndex = ResolveSponsorServerIndex(persisted);
        RefreshSponsorServerStatus();

        SponsorServerFeedbackText = normalized is null
            ? "已恢复自动使用官方节点。"
            : isHttps
                ? "已切换到自定义 HTTPS 服务器。"
                : "已切换到自定义明文 HTTP 服务器：只读可用，写入仍会自动改走官方 HTTPS 节点。";
    }

    /// <summary>
    /// 恢复官方自动节点.
    /// </summary>
    [RelayCommand]
    private void ResetCustomSponsorServer()
    {
        SponsorServerCustom = string.Empty;
        SponsorServerIndex = 0;
        SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockServer, string.Empty);
        RefreshSponsorServerStatus();
        SponsorServerFeedbackText = "已恢复自动使用官方节点。";
    }

    /// <summary>
    /// 手动更新节点清单（有 15 秒限流）.
    /// </summary>
    /// <returns>任务.</returns>
    [RelayCommand]
    private async Task RefreshSponsorServerListAsync()
    {
        if (!CanRefreshSponsorServers)
        {
            return;
        }

        IsRefreshingSponsorServers = true;
        SponsorServerFeedbackText = "正在检查最新官方服务器清单…";
        try
        {
            var result = await SponsorServerRegistry.RefreshSharedManuallyAsync(CancellationToken.None);
            RefreshSponsorServerStatus();
            SponsorServerFeedbackText = result.Reason switch
            {
                "Updated" => $"已更新官方节点清单至 v{result.Version}（来源：{(result.SourceKind == "server-list" ? "BilibiliSponsorBlock server_list" : result.SourceKind == "official-ota" ? "官方 OTA" : "上游仓库快照")}，共 {SponsorServerRegistry.Shared.CurrentSnapshot.Nodes.Count} 个节点）。",
                "UpToDate" => $"当前已是最新官方节点清单（v{result.Version}，共 {SponsorServerRegistry.Shared.CurrentSnapshot.Nodes.Count} 个节点）。",
                "RateLimited" => "刚检查过清单，请 15 秒后再试。",
                _ => "暂时无法获取服务器清单，继续使用当前节点。",
            };
        }
        catch (Exception)
        {
            SponsorServerFeedbackText = "检查服务器清单时失败，请稍后重试。";
        }
        finally
        {
            IsRefreshingSponsorServers = false;
        }
    }

    /// <summary>
    /// 并发测速当前清单中的所有 HTTPS 节点，并按延迟重新排序.
    /// </summary>
    [RelayCommand]
    private async Task BenchmarkSponsorServersAsync()
    {
        if (!CanRefreshSponsorServers)
        {
            return;
        }

        IsRefreshingSponsorServers = true;
        SponsorServerFeedbackText = "正在并发测速全部空降助手节点…";
        try
        {
            var results = await SponsorServerRegistry.BenchmarkSharedAsync(CancellationToken.None);
            RefreshSponsorServerStatus();
            var ok = results.Where(r => r.Success).ToArray();
            if (ok.Length > 0)
            {
                var fastest = ok[0];
                SponsorServerFeedbackText = $"测速完成：{ok.Length}/{results.Count} 个节点可用，最快为 {fastest.Address.Authority}（{fastest.LatencyMs:F0} ms），后续将按延迟优先并发查询与容灾。";
            }
            else
            {
                SponsorServerFeedbackText = $"测速完成：{results.Count} 个节点均未响应，已进入冷却。";
            }
        }
        catch (Exception)
        {
            SponsorServerFeedbackText = "节点测速失败，请检查网络连接后重试。";
        }
        finally
        {
            IsRefreshingSponsorServers = false;
        }
    }

    private void RefreshSponsorServerStatus()
        => SponsorServerStatusText = SponsorServerRegistry.Shared.FormatStatusSummary(
            string.IsNullOrWhiteSpace(SponsorServerCustom) ? null : SponsorServerCustom,
            AllowHttpMirrorFallback);
}