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
    private string[] _sponsorServerUrls = [string.Empty];
    private bool _isRebuildingSponsorServerOptions;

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
        SponsorServerCustom = NormalizeSponsorServerAddress(saved);
        RebuildSponsorServerOptions();
        RefreshSponsorServerStatus();
    }

    private static string NormalizeSponsorServerAddress(string? raw)
        => SponsorServerRegistry.TryNormalizeServerAddress(raw, out var normalized, out _) && normalized is not null
            ? normalized.AbsoluteUri.TrimEnd('/')
            : string.Empty;

    private static string GetSponsorServerDisplay(Uri address)
        => address.IsAbsoluteUri ? address.Authority : address.OriginalString.TrimEnd('/');

    /// <summary>
    /// 用上游节点清单刷新下拉选项：第一项固定为自动，其余取自注册表当前快照；
    /// 当前已保存但不在新清单里的地址保留为额外一项，避免清单变动后选中项丢失.
    /// </summary>
    private void RebuildSponsorServerOptions()
    {
        var labels = new List<string> { "自动（多节点故障切换）" };
        var urls = new List<string> { string.Empty };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in SponsorServerRegistry.Shared.CurrentSnapshot.Nodes)
        {
            var url = node.Address.GetLeftPart(UriPartial.Authority).TrimEnd('/');
            if (string.IsNullOrEmpty(url) || !seen.Add(url))
            {
                continue;
            }

            labels.Add(GetSponsorServerDisplay(node.Address));
            urls.Add(url);
        }

        var current = NormalizeSponsorServerAddress(SponsorServerCustom);
        if (current.Length > 0 && seen.Add(current))
        {
            labels.Add(Uri.TryCreate(current, UriKind.Absolute, out var currentUri) ? GetSponsorServerDisplay(currentUri) : current);
            urls.Add(current);
        }

        _sponsorServerUrls = [.. urls];
        _isRebuildingSponsorServerOptions = true;
        try
        {
            SponsorServerOptions = [.. labels];
            var index = current.Length == 0
                ? 0
                : urls.FindIndex(u => string.Equals(u, current, StringComparison.OrdinalIgnoreCase));
            SponsorServerIndex = index >= 0 ? index : 0;
        }
        finally
        {
            _isRebuildingSponsorServerOptions = false;
        }
    }

    partial void OnSponsorServerIndexChanged(int value)
    {
        if (_isRebuildingSponsorServerOptions)
        {
            return;
        }

        var server = value >= 0 && value < _sponsorServerUrls.Length
            ? _sponsorServerUrls[value] ?? string.Empty
            : string.Empty;
        SponsorServerCustom = server;
        SettingsToolkit.WriteLocalSetting(SettingNames.SponsorBlockServer, server);
        RefreshSponsorServerStatus();
        SponsorServerFeedbackText = value <= 0 || string.IsNullOrEmpty(server)
            ? "已切换为自动：按健康度与延迟在官方节点间故障切换。"
            : $"已选择节点：{SponsorServerOptions.ElementAtOrDefault(value)}（写入仍走 HTTPS）。";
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
            RebuildSponsorServerOptions();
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

            var dialogItems = results
                .OrderBy(r => r.Success && r.LatencyMs.HasValue ? r.LatencyMs.Value : double.MaxValue)
                .Select(r => new Items.CdnLatencyItem(r.Address.Authority, r.Success && r.LatencyMs.HasValue ? (int)Math.Round(r.LatencyMs.Value) : -1))
                .ToList();
            await ShowLatencyDialogAsync("空降助手节点测速", SponsorServerFeedbackText, dialogItems);
        }
        catch (Exception)
        {
            SponsorServerFeedbackText = "节点测速失败，请检查网络连接后重试。";
            await ShowLatencyDialogAsync("空降助手节点测速", SponsorServerFeedbackText, Array.Empty<Items.CdnLatencyItem>());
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