// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Resolvers;
using BiliCopilot.UI.Services;
using BiliCopilot.UI.Toolkits;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Richasy.WinUIKernel.Share.Base;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 当前播放视频的单条处理步骤日志项.
/// </summary>
public sealed record PlayerSessionLogItem(
    string Category,
    string Message,
    string? Detail,
    DateTimeOffset Timestamp,
    bool IsWarning = false,
    bool IsError = false,
    bool IsInProgress = false,
    string? TaskKey = null,
    bool IsSkipped = false)
{
    public string TimeText => Timestamp.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>
/// 播放器视图模型 - 当前视频内处理步骤中心（StatusCenter）.
/// 仅记录本期视频内发生的广告跳过、AI 识别与筛选、画质解锁、CDN/PCDN 选择、RIFE 与滤镜（含 VSR/HDR）步骤；
/// 切换视频或退出播放器后自动清空，不保留历史视频记录.
/// </summary>
public sealed partial class PlayerViewModel : IPlayerSessionStatusListener
{
    public const string SessionCategoryAdSkip = "广告跳过";
    public const string SessionCategoryAi = "AI 识别与筛选";
    public const string SessionCategoryQuality = "画质解锁";
    public const string SessionCategoryCdn = "CDN / PCDN";
    public const string SessionCategoryFilter = "RIFE 与滤镜";

    private const int MaxSessionLogEntries = 300;

    private static readonly Regex SessionCookieRedactRegex = new(
        @"(SESSDATA|bili_jct|DedeUserID|buvid3|buvid4|refresh_token|access_key|cookie|api[_-]?key|authorization|bearer)\s*[=:]\s*[^;\s,""']+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private bool _isSessionLogHooked;
    private decimal _sessionAiSpend;
    private string _sessionCurrency = "CNY";
    private string? _lastQualityLogSignature;

    /// <summary>
    /// 本期视频内发生的处理步骤集合（最新在最前）.
    /// </summary>
    public ObservableCollection<PlayerSessionLogItem> SessionLogs { get; } = [];

    /// <summary>
    /// 当期视频预估 AI 花费文案.
    /// </summary>
    [ObservableProperty]
    public partial string SessionAiSpendText { get; set; } = "¥0.0000";

    /// <summary>
    /// 当期视频记录的步骤总数.
    /// </summary>
    [ObservableProperty]
    public partial int SessionLogCount { get; set; }

    /// <summary>
    /// 当前视频内正在进行中的步骤数（用于驱动右下角 StatusCenter 外圈进度环与计数徽章动画）.
    /// </summary>
    [ObservableProperty]
    public partial int ActiveSessionTaskCount { get; set; }

    /// <summary>
    /// 当前是否开启了 NVIDIA RTX Video HDR.
    /// </summary>
    [ObservableProperty]
    public partial bool IsRtxHdrEnabled { get; set; }

    /// <summary>
    /// 步骤列表发生变化时通知浮层 UI 刷新.
    /// </summary>
    public event EventHandler? SessionLogsChanged;

    /// <inheritdoc/>
    void IPlayerSessionStatusListener.OnSessionStatus(string category, string message, string? detail)
    {
        if (_disposed || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        RecordSessionLog(category, message, detail);
    }

    private void HookSessionLogs()
    {
        if (_isSessionLogHooked)
        {
            return;
        }

        _isSessionLogHooked = true;
        PlayerSessionStatusBus.AddListener(this);
        AiDailyUsageStore.UsageRecorded -= OnSessionAiUsageRecorded;
        AiDailyUsageStore.UsageRecorded += OnSessionAiUsageRecorded;
    }

    private void UnhookSessionLogs()
    {
        if (!_isSessionLogHooked)
        {
            return;
        }

        _isSessionLogHooked = false;
        PlayerSessionStatusBus.RemoveListener(this);
        AiDailyUsageStore.UsageRecorded -= OnSessionAiUsageRecorded;
    }

    private void OnSessionAiUsageRecorded(string feature, decimal cost, string currency)
    {
        if (_disposed || cost <= 0m)
        {
            return;
        }

        // 仅统计当前播放视频窗口内相关的 AI 消费（广告识别、评论筛选、AI 对话等）.
        if (!string.Equals(feature, "广告识别", StringComparison.Ordinal)
            && !string.Equals(feature, "评论筛选", StringComparison.Ordinal)
            && !string.Equals(feature, "字幕广告", StringComparison.Ordinal))
        {
            return;
        }

        queue.TryEnqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            _sessionCurrency = string.IsNullOrWhiteSpace(currency) ? "CNY" : currency;
            _sessionAiSpend += cost;
            SessionAiSpendText = AiBalanceService.FormatMoney(_sessionCurrency, _sessionAiSpend);
            RecordSessionLogInternal(
                SessionCategoryAi,
                $"AI 消费记账：{feature} +{AiBalanceService.FormatMoney(_sessionCurrency, cost)}",
                $"本期累计预估：{SessionAiSpendText}",
                isWarning: false,
                isError: false);
        });
    }

    /// <summary>
    /// 清空本期视频步骤与 AI 花费预估（切视频 / 退出播放器 / 手动点击清除）.
    /// </summary>
    public void ClearSessionLogs()
    {
        _sessionAiSpend = 0m;
        _sessionCurrency = string.IsNullOrWhiteSpace(AiBalanceService.Currency) ? "CNY" : AiBalanceService.Currency;
        _lastQualityLogSignature = null;

        void Apply()
        {
            SessionLogs.Clear();
            SessionLogCount = 0;
            ActiveSessionTaskCount = 0;
            SessionAiSpendText = AiBalanceService.FormatMoney(_sessionCurrency, 0m);
            SessionLogsChanged?.Invoke(this, EventArgs.Empty);
        }

        if (queue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            queue.TryEnqueue(Apply);
        }
    }

    /// <summary>
    /// 从当前视频步骤中心移除单条已完成/已查看的记录.
    /// </summary>
    public void RemoveSessionLog(PlayerSessionLogItem item)
    {
        void Apply()
        {
            if (SessionLogs.Remove(item))
            {
                UpdateSessionCounters();
                SessionLogsChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        if (queue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            queue.TryEnqueue(Apply);
        }
    }

    /// <summary>
    /// 记录或更新一条「进行中」的当期视频步骤（同 taskKey 会在完成时原位更新为已完成态，驱动外圈进度环动画）.
    /// </summary>
    internal void BeginSessionTask(string taskKey, string category, string message, string? detail = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(taskKey))
        {
            return;
        }

        void Apply()
        {
            if (_disposed)
            {
                return;
            }

            RemoveByTaskKeyInternal(taskKey);
            SessionLogs.Insert(0, new PlayerSessionLogItem(
                string.IsNullOrWhiteSpace(category) ? SessionCategoryAdSkip : category,
                message.Trim(),
                string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                DateTimeOffset.Now,
                IsInProgress: true,
                TaskKey: taskKey));
            TrimAndNotify();
        }

        if (queue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            queue.TryEnqueue(Apply);
        }
    }

    /// <summary>
    /// 将指定 taskKey 的进行中步骤原位更新为完成/警告/失败态.
    /// </summary>
    internal void CompleteSessionTask(string taskKey, string category, string message, string? detail = null, bool isWarning = false, bool isError = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(taskKey))
        {
            return;
        }

        void Apply()
        {
            if (_disposed)
            {
                return;
            }

            var idx = -1;
            for (var i = 0; i < SessionLogs.Count; i++)
            {
                if (string.Equals(SessionLogs[i].TaskKey, taskKey, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }

            var next = new PlayerSessionLogItem(
                string.IsNullOrWhiteSpace(category) ? SessionCategoryAdSkip : category,
                message.Trim(),
                string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
                DateTimeOffset.Now,
                isWarning,
                isError,
                IsInProgress: false,
                TaskKey: taskKey);

            if (idx >= 0)
            {
                SessionLogs[idx] = next;
            }
            else
            {
                SessionLogs.Insert(0, next);
            }

            TrimAndNotify();
        }

        if (queue.HasThreadAccess)
        {
            Apply();
        }
        else
        {
            queue.TryEnqueue(Apply);
        }
    }

    private void RemoveByTaskKeyInternal(string taskKey)
    {
        for (var i = SessionLogs.Count - 1; i >= 0; i--)
        {
            if (string.Equals(SessionLogs[i].TaskKey, taskKey, StringComparison.Ordinal))
            {
                SessionLogs.RemoveAt(i);
            }
        }
    }

    private void TrimAndNotify()
    {
        while (SessionLogs.Count > MaxSessionLogEntries)
        {
            SessionLogs.RemoveAt(SessionLogs.Count - 1);
        }

        UpdateSessionCounters();
        SessionLogsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSessionCounters()
    {
        SessionLogCount = SessionLogs.Count;
        var active = 0;
        foreach (var entry in SessionLogs)
        {
            if (entry.IsInProgress)
            {
                active++;
            }
        }

        ActiveSessionTaskCount = active;
    }

    /// <summary>
    /// 追加一条仅属于当前视频的处理步骤.
    /// </summary>
    internal void RecordSessionLog(
        string category,
        string message,
        string? detail = null,
        bool isWarning = false,
        bool isError = false,
        bool isSkipped = false)
    {
        if (_disposed || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        if (queue.HasThreadAccess)
        {
            RecordSessionLogInternal(category, message, detail, isWarning, isError, isSkipped);
        }
        else
        {
            queue.TryEnqueue(() =>
            {
                if (!_disposed)
                {
                    RecordSessionLogInternal(category, message, detail, isWarning, isError, isSkipped);
                }
            });
        }
    }

    private void RecordSessionLogInternal(
        string category,
        string message,
        string? detail,
        bool isWarning,
        bool isError,
        bool isSkipped = false)
    {
        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? SessionCategoryAdSkip : category;
        var item = new PlayerSessionLogItem(
            normalizedCategory,
            message.Trim(),
            string.IsNullOrWhiteSpace(detail) ? null : detail.Trim(),
            DateTimeOffset.Now,
            isWarning,
            isError,
            IsSkipped: isSkipped);

        SessionLogs.Insert(0, item);
        TrimAndNotify();
    }

    private void LogQualityUnlockStep(MediaSourceResolverBase resolver)
    {
        if (resolver is VideoMediaSourceResolver video)
        {
            var summary = string.IsNullOrWhiteSpace(video.LastUnlockSummary) ? "未启用或未触发解锁" : video.LastUnlockSummary;
            var detailParts = new List<string>(3);
            if (video.LastUnlockRequestedQuality > 0)
            {
                detailParts.Add($"请求 {QualityUnlockHistoryService.FormatQuality(video.LastUnlockRequestedQuality)}");
            }

            if (video.ActualQuality > 0)
            {
                detailParts.Add($"实际 {QualityUnlockHistoryService.FormatQuality(video.ActualQuality)}");
            }

            if (!string.IsNullOrWhiteSpace(video.LastUnlockServer))
            {
                detailParts.Add($"节点 {video.LastUnlockServer}");
            }

            if (!string.IsNullOrWhiteSpace(video.LastUnlockDiagnostic))
            {
                detailParts.Add(video.LastUnlockDiagnostic);
            }

            var detail = string.Join(" · ", detailParts);
            var sig = $"{summary}|{detail}";
            if (string.Equals(sig, _lastQualityLogSignature, StringComparison.Ordinal))
            {
                return;
            }

            _lastQualityLogSignature = sig;
            var isError = summary.StartsWith("否", StringComparison.Ordinal)
                || summary.Contains("不可用", StringComparison.Ordinal)
                || summary.Contains("失败", StringComparison.Ordinal)
                || summary.Contains("异常", StringComparison.Ordinal)
                || summary.Contains("错误", StringComparison.Ordinal);
            var isSkipped = !isError
                && (summary.Contains("未启用", StringComparison.Ordinal)
                    || summary.Contains("未触发", StringComparison.Ordinal)
                    || summary.Contains("跳过", StringComparison.Ordinal));
            var isWarn = !isError && !isSkipped
                && (summary.Contains("超时", StringComparison.Ordinal) || video.LastUnlockDowngraded);
            RecordSessionLog(SessionCategoryQuality, $"画质解锁：{summary}", detail, isWarning: isWarn, isError: isError, isSkipped: isSkipped);
        }
        else if (resolver is PgcMediaSourceResolver pgc)
        {
            var qn = pgc.ActualQuality;
            var summary = qn > 0 ? $"实际 {QualityUnlockHistoryService.FormatQuality(qn)}" : "已解析番剧播放地址";
            if (pgc.LastUnlockRequestedQuality > 0)
            {
                var source = pgc.SelectedRoutes?.Unlocked == true ? "解锁源" : "常规源";
                summary = $"请求 {QualityUnlockHistoryService.FormatQuality(pgc.LastUnlockRequestedQuality)} · {summary} · {source}";
            }
            var sig = $"pgc|{summary}";
            if (string.Equals(sig, _lastQualityLogSignature, StringComparison.Ordinal))
            {
                return;
            }

            _lastQualityLogSignature = sig;
            RecordSessionLog(SessionCategoryQuality, $"番剧播放源：{summary}");
        }
    }

    /// <summary>
    /// 在播放期实时开关 NVIDIA RTX Video HDR（通过重载 bili-rtx-hdr.lua），无需重启播放器.
    /// </summary>
    public async Task ApplyRtxHdrAsync(bool enabled)
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.NvidiaRtxHdrEnabled, enabled);
        IsRtxHdrEnabled = enabled;

        if (IsLive)
        {
            RecordSessionLog(SessionCategoryFilter, "RTX HDR：直播场景跳过挂载", null, isWarning: true);
            return;
        }

        if (!HasNvidiaGpu && enabled)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.NvidiaRtxHdrEnabled, false);
            IsRtxHdrEnabled = false;
            Window?.ShowTip("当前设备没有检测到 NVIDIA 显卡，无法开启 RTX Video HDR", InfoType.Warning);
            RecordSessionLog(SessionCategoryFilter, "RTX HDR 开启失败：未检测到 NVIDIA 显卡", null, isWarning: true);
            return;
        }

        if (Client is null || Client.IsDisposed)
        {
            RecordSessionLog(SessionCategoryFilter, $"RTX HDR 偏好已设为{(enabled ? "开启" : "关闭")}（将在播放器就绪后生效）");
            return;
        }

        try
        {
            var rtxHdrPath = Path.Combine(Windows.Storage.ApplicationData.Current.LocalFolder.Path, "scripts", "bili-rtx-hdr.lua");
            Directory.CreateDirectory(Path.GetDirectoryName(rtxHdrPath)!);
            var rtxHdrLua = enabled
                ? "local mp = require 'mp'\npcall(function() mp.commandv('vf', 'remove', '@bili-rtx-hdr') end)\npcall(function() mp.commandv('vf', 'add', '@bili-rtx-hdr:d3d11vpp=nvidia-true-hdr=yes') end)\n"
                : "local mp = require 'mp'\npcall(function() mp.commandv('vf', 'remove', '@bili-rtx-hdr') end)\n";
            await File.WriteAllTextAsync(rtxHdrPath, rtxHdrLua);
            var ok = await TryInvokeClientAsync(c => c.LoadScriptAsync(rtxHdrPath), nameof(Client.LoadScriptAsync));
            RecordSessionLog(
                SessionCategoryFilter,
                enabled ? (ok ? "RTX Video HDR 已开启（d3d11vpp=nvidia-true-hdr=yes）" : "RTX Video HDR 下发失败") : "RTX Video HDR 已关闭",
                isWarning: enabled && !ok);
            logger.LogInformation("播放器右键切换 RTX Video HDR = {Enabled}（ok={Ok}）", enabled, ok);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "切换 RTX Video HDR 失败");
            RecordSessionLog(SessionCategoryFilter, "RTX Video HDR 切换异常", ex.Message, isError: true);
        }
    }

    /// <summary>
    /// 导出当前视频的处理步骤日志到桌面 .log 文件（自动脱敏）并尝试在资源管理器中选中.
    /// </summary>
    public async Task<string?> ExportSessionLogsAsync()
    {
        try
        {
            List<PlayerSessionLogItem> snapshot;
            if (queue.HasThreadAccess)
            {
                snapshot = SessionLogs.Reverse().ToList();
            }
            else
            {
                snapshot = [.. SessionLogs.Reverse()];
            }

            var sb = new StringBuilder(snapshot.Count * 140 + 1024);
            sb.AppendLine("=== Bili.Copilot 当前视频处理步骤日志 ===");
            sb.AppendLine($"标题：{Title}");
            sb.AppendLine($"标识：{_snapshot?.Video?.Identifier.Id ?? _snapshot?.Season?.Identifier.Id ?? "-"}");
            sb.AppendLine($"导出时间：{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"本期 AI 预估消费：{SessionAiSpendText}");
            sb.AppendLine($"步骤条数：{snapshot.Count}");
            sb.AppendLine();

            if (snapshot.Count == 0)
            {
                sb.AppendLine("(当前视频暂无处理步骤记录)");
            }
            else
            {
                foreach (var item in snapshot)
                {
                    var level = item.IsError ? "ERR" : (item.IsWarning ? "WRN" : (item.IsSkipped ? "SKP" : "INF"));
                    sb.AppendLine($"[{item.TimeText}] [{level}] [{item.Category}] {RedactSessionText(item.Message)}");
                    if (!string.IsNullOrWhiteSpace(item.Detail))
                    {
                        sb.AppendLine($"  {RedactSessionText(item.Detail)}");
                    }
                }
            }

            var rawId = (_snapshot?.Video?.Identifier.Id ?? "video").Replace('/', '_').Replace('\\', '_');
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var outDir = string.IsNullOrWhiteSpace(desktop)
                ? Windows.Storage.ApplicationData.Current.LocalFolder.Path
                : desktop;
            var filePath = Path.Combine(outDir, $"BiliCopilot-Steps-{rawId}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            await File.WriteAllTextAsync(filePath, sb.ToString(), new UTF8Encoding(false)).ConfigureAwait(false);
            _ = AppToolkit.OpenAndSelectFileInExplorerAsync(filePath, false);
            return filePath;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "导出当前视频步骤日志失败");
            return null;
        }
    }

    private static string RedactSessionText(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : SessionCookieRedactRegex.Replace(text, "$1=***");
}
