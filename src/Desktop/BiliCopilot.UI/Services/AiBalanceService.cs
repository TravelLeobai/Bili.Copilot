// Copyright (c) Bili Copilot. All rights reserved.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;

namespace BiliCopilot.UI.Services;

/// <summary>
/// AI 提供商上游余额查询服务.
/// 根据当前配置的 OpenAI 兼容接口地址自动识别服务商（DeepSeek / OpenRouter / SiliconFlow /
/// Moonshot / OneAPI / OpenAI 兼容 billing 端点），获取剩余余额供设置页顶部卡片展示。
/// </summary>
internal static class AiBalanceService
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };

    private static readonly Lock SyncRoot = new();
    private static bool _isRefreshing;
    private static bool _spendStateLoaded;
    private static decimal _estimatedSpend;
    private static decimal _baselineBalance;
    private static decimal _lastKnownRemaining;
    private static bool _hasLastKnownRemaining;
    private static int _refillAnimationSequence;

    public static event EventHandler? BalanceChanged;

    public static bool HasQueried { get; private set; }
    public static bool IsAvailable { get; private set; }
    public static bool IsRefreshing { get; private set; }
    public static string ProviderLabel { get; private set; } = "未配置";
    public static string Currency { get; private set; } = string.Empty;
    public static decimal Remaining { get; private set; }
    public static decimal Total { get; private set; }
    public static decimal Used { get; private set; }
    public static decimal Granted { get; private set; }
    public static decimal ToppedUp { get; private set; }
    public static bool HasBreakdown { get; private set; }
    public static string StatusMessage { get; private set; } = "尚未查询";
    public static DateTimeOffset UpdatedAt { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>自上次余额增加以来的累计预估消费.</summary>
    public static decimal EstimatedSpend
    {
        get
        {
            EnsureSpendStateLoaded();
            lock (SyncRoot)
            {
                return _estimatedSpend;
            }
        }
    }

    /// <summary>当前进度条基准余额（上次重置时记录的余额）.</summary>
    public static decimal BaselineBalance
    {
        get
        {
            EnsureSpendStateLoaded();
            lock (SyncRoot)
            {
                return _baselineBalance;
            }
        }
    }

    /// <summary>每次刷新发现余额变大并回满时自增，用于触发右侧碰撞动画.</summary>
    public static int RefillAnimationSequence
    {
        get
        {
            lock (SyncRoot)
            {
                return _refillAnimationSequence;
            }
        }
    }

    public static async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        lock (SyncRoot)
        {
            if (_isRefreshing)
            {
                return;
            }

            _isRefreshing = true;
            IsRefreshing = true;
        }

        BalanceChanged?.Invoke(null, EventArgs.Empty);

        try
        {
            var endpoint = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdEndpoint, string.Empty).Trim();
            var key = SettingsToolkit.ReadLocalSetting(SettingNames.AiAdKey, string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key))
            {
                SetUnavailable("未配置", "请先填写 AI 接口地址与密钥");
                return;
            }

            var origin = ExtractBaseUrl(endpoint, out var host);
            if (string.IsNullOrEmpty(origin))
            {
                SetUnavailable("未知服务商", "AI 接口地址格式无效");
                return;
            }

            if (host.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase))
            {
                await QueryDeepSeekAsync(origin, key, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (host.Contains("openrouter.ai", StringComparison.OrdinalIgnoreCase))
            {
                await QueryOpenRouterAsync(origin, key, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (host.Contains("siliconflow.", StringComparison.OrdinalIgnoreCase))
            {
                await QuerySiliconFlowAsync(origin, key, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (host.Contains("moonshot.", StringComparison.OrdinalIgnoreCase))
            {
                await QueryMoonshotAsync(origin, key, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (IsKnownNoBalanceHost(host, out var knownLabel))
            {
                SetUnavailable(knownLabel, "该服务商暂未提供公开 API 余额查询接口，请前往其控制台查看");
                return;
            }

            // 通用 OpenAI / OneAPI / NewAPI / AiHubMix 兼容 billing 端点探测.
            var label = string.IsNullOrWhiteSpace(host) ? "兼容接口" : host;
            var ok = await TryQueryOpenAiBillingAsync(origin, key, label, cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                SetUnavailable(label, "上游未提供兼容的余额查询接口（或密钥权限不足）");
            }
        }
        catch (OperationCanceledException)
        {
            SetUnavailable(ProviderLabel, "查询已取消");
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "AI 余额查询失败");
            SetUnavailable(ProviderLabel, $"查询失败：{ex.Message}");
        }
        finally
        {
            lock (SyncRoot)
            {
                _isRefreshing = false;
                IsRefreshing = false;
            }

            BalanceChanged?.Invoke(null, EventArgs.Empty);
        }
    }

    private static bool IsKnownNoBalanceHost(string host, out string label)
    {
        if (host.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
        {
            label = "Google Gemini";
            return true;
        }

        if (host.Contains("api.anthropic.com", StringComparison.OrdinalIgnoreCase))
        {
            label = "Anthropic Claude";
            return true;
        }

        if (host.Contains("dashscope.aliyuncs.com", StringComparison.OrdinalIgnoreCase))
        {
            label = "阿里云百炼";
            return true;
        }

        if (host.Contains("ark.cn-beijing.volces.com", StringComparison.OrdinalIgnoreCase))
        {
            label = "火山方舟（豆包）";
            return true;
        }

        if (host.Contains("open.bigmodel.cn", StringComparison.OrdinalIgnoreCase))
        {
            label = "智谱 GLM";
            return true;
        }

        if (host.Contains("hunyuan.cloud.tencent.com", StringComparison.OrdinalIgnoreCase))
        {
            label = "腾讯混元";
            return true;
        }

        if (host.Contains("qianfan.baidubce.com", StringComparison.OrdinalIgnoreCase))
        {
            label = "百度千帆";
            return true;
        }

        label = string.Empty;
        return false;
    }

    private static async Task QueryDeepSeekAsync(string origin, string key, CancellationToken ct)
    {
        var url = origin + "/user/balance";
        var (ok, body, status) = await GetJsonAsync(url, key, ct).ConfigureAwait(false);
        if (!ok)
        {
            SetUnavailable("DeepSeek", $"请求失败（HTTP {status}）");
            return;
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("balance_infos", out var infos)
            || infos.ValueKind != JsonValueKind.Array
            || infos.GetArrayLength() == 0)
        {
            SetUnavailable("DeepSeek", "返回数据里没有余额信息");
            return;
        }

        // 优先 CNY，其次 USD，否则取第一项.
        JsonElement picked = infos[0];
        foreach (var item in infos.EnumerateArray())
        {
            var cur = ReadString(item, "currency");
            if (string.Equals(cur, "CNY", StringComparison.OrdinalIgnoreCase))
            {
                picked = item;
                break;
            }
        }

        var currency = ReadString(picked, "currency");
        var totalBalance = ReadDecimal(picked, "total_balance");
        var granted = ReadDecimal(picked, "granted_balance");
        var toppedUp = ReadDecimal(picked, "topped_up_balance");

        SetSuccess(
            "DeepSeek",
            currency,
            remaining: totalBalance,
            total: Math.Max(totalBalance, granted + toppedUp),
            used: 0m,
            granted: granted,
            toppedUp: toppedUp,
            hasBreakdown: true,
            statusMessage: $"赠金 {FormatMoney(currency, granted)} · 充值 {FormatMoney(currency, toppedUp)}");
    }

    private static async Task QueryOpenRouterAsync(string origin, string key, CancellationToken ct)
    {
        var url = origin.EndsWith("/api", StringComparison.OrdinalIgnoreCase)
            ? origin + "/v1/credits"
            : origin + "/api/v1/credits";
        var (ok, body, status) = await GetJsonAsync(url, key, ct).ConfigureAwait(false);
        if (!ok)
        {
            SetUnavailable("OpenRouter", $"请求失败（HTTP {status}）");
            return;
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            SetUnavailable("OpenRouter", "返回数据里没有 credits 字段");
            return;
        }

        var totalCredits = ReadDecimal(data, "total_credits");
        var totalUsage = ReadDecimal(data, "total_usage");
        var remaining = Math.Max(0m, totalCredits - totalUsage);
        SetSuccess(
            "OpenRouter",
            "USD",
            remaining: remaining,
            total: totalCredits,
            used: totalUsage,
            granted: 0m,
            toppedUp: totalCredits,
            hasBreakdown: false,
            statusMessage: $"已用 {FormatMoney("USD", totalUsage)} / 总额 {FormatMoney("USD", totalCredits)}");
    }

    private static async Task QuerySiliconFlowAsync(string origin, string key, CancellationToken ct)
    {
        var url = origin + "/v1/user/info";
        var (ok, body, status) = await GetJsonAsync(url, key, ct).ConfigureAwait(false);
        if (!ok)
        {
            SetUnavailable("SiliconFlow", $"请求失败（HTTP {status}）");
            return;
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            SetUnavailable("SiliconFlow", "返回数据里没有账户信息");
            return;
        }

        var totalBalance = ReadDecimal(data, "totalBalance");
        var balance = ReadDecimal(data, "balance");
        var chargeBalance = ReadDecimal(data, "chargeBalance");
        if (totalBalance == 0m && (balance > 0m || chargeBalance > 0m))
        {
            totalBalance = balance + chargeBalance;
        }

        SetSuccess(
            "SiliconFlow",
            "CNY",
            remaining: totalBalance,
            total: totalBalance,
            used: 0m,
            granted: balance,
            toppedUp: chargeBalance,
            hasBreakdown: true,
            statusMessage: $"赠金 {FormatMoney("CNY", balance)} · 充值 {FormatMoney("CNY", chargeBalance)}");
    }

    private static async Task QueryMoonshotAsync(string origin, string key, CancellationToken ct)
    {
        var url = origin + "/v1/users/me/balance";
        var (ok, body, status) = await GetJsonAsync(url, key, ct).ConfigureAwait(false);
        if (!ok)
        {
            SetUnavailable("Moonshot / Kimi", $"请求失败（HTTP {status}）");
            return;
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            SetUnavailable("Moonshot / Kimi", "返回数据里没有余额信息");
            return;
        }

        var available = ReadDecimal(data, "available_balance");
        var voucher = ReadDecimal(data, "voucher_balance");
        var cash = ReadDecimal(data, "cash_balance");
        SetSuccess(
            "Moonshot / Kimi",
            "CNY",
            remaining: available,
            total: Math.Max(available, voucher + cash),
            used: 0m,
            granted: voucher,
            toppedUp: cash,
            hasBreakdown: true,
            statusMessage: $"代金券 {FormatMoney("CNY", voucher)} · 现金 {FormatMoney("CNY", cash)}");
    }

    private static async Task<bool> TryQueryOpenAiBillingAsync(string origin, string key, string label, CancellationToken ct)
    {
        // 1) credit_grants（老版 OpenAI / AiHubMix / 部分中转站）
        var (grantsOk, grantsBody, _) = await GetJsonAsync(origin + "/dashboard/billing/credit_grants", key, ct).ConfigureAwait(false);
        if (grantsOk)
        {
            try
            {
                using var doc = JsonDocument.Parse(grantsBody);
                var root = doc.RootElement;
                if (root.TryGetProperty("total_available", out _))
                {
                    var totalGranted = ReadDecimal(root, "total_granted");
                    var totalUsed = ReadDecimal(root, "total_used");
                    var totalAvailable = ReadDecimal(root, "total_available");
                    SetSuccess(
                        label,
                        "USD",
                        remaining: totalAvailable,
                        total: Math.Max(totalGranted, totalUsed + totalAvailable),
                        used: totalUsed,
                        granted: 0m,
                        toppedUp: totalGranted,
                        hasBreakdown: false,
                        statusMessage: $"已用 {FormatMoney("USD", totalUsed)} / 总额 {FormatMoney("USD", totalGranted)}");
                    return true;
                }
            }
            catch
            {
                // 非 JSON 结构，继续尝试下一端点.
            }
        }

        // 2) subscription + usage（OneAPI / NewAPI 通用）
        var (subOk, subBody, _) = await GetJsonAsync(origin + "/v1/dashboard/billing/subscription", key, ct).ConfigureAwait(false);
        if (!subOk)
        {
            (subOk, subBody, _) = await GetJsonAsync(origin + "/dashboard/billing/subscription", key, ct).ConfigureAwait(false);
        }

        if (!subOk)
        {
            return false;
        }

        try
        {
            using var subDoc = JsonDocument.Parse(subBody);
            var hardLimit = ReadDecimal(subDoc.RootElement, "hard_limit_usd");
            if (hardLimit <= 0m)
            {
                hardLimit = ReadDecimal(subDoc.RootElement, "system_hard_limit_usd");
            }

            if (hardLimit <= 0m)
            {
                return false;
            }

            var start = DateTime.UtcNow.AddDays(-90).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var end = DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var (usageOk, usageBody, _) = await GetJsonAsync(
                $"{origin}/v1/dashboard/billing/usage?start_date={start}&end_date={end}",
                key,
                ct).ConfigureAwait(false);
            if (!usageOk)
            {
                (usageOk, usageBody, _) = await GetJsonAsync(
                    $"{origin}/dashboard/billing/usage?start_date={start}&end_date={end}",
                    key,
                    ct).ConfigureAwait(false);
            }

            var used = 0m;
            if (usageOk)
            {
                using var usageDoc = JsonDocument.Parse(usageBody);
                // OneAPI 返回的 total_usage 单位为美分（cents）.
                used = ReadDecimal(usageDoc.RootElement, "total_usage") / 100m;
            }

            var unlimited = hardLimit >= 100_000_000m;
            var remaining = unlimited ? hardLimit : Math.Max(0m, hardLimit - used);
            SetSuccess(
                label,
                "USD",
                remaining: remaining,
                total: hardLimit,
                used: used,
                granted: 0m,
                toppedUp: hardLimit,
                hasBreakdown: false,
                statusMessage: unlimited ? $"近 90 天已用 {FormatMoney("USD", used)}（无限额度）" : $"已用 {FormatMoney("USD", used)} / 总额 {FormatMoney("USD", hardLimit)}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(bool Ok, string Body, int Status)> GetJsonAsync(string url, string key, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return (response.IsSuccessStatusCode, body, (int)response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (false, string.Empty, 0);
        }
    }

    private static string ExtractBaseUrl(string endpoint, out string host)
    {
        host = string.Empty;
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        host = uri.Host;
        var origin = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        return origin;
    }

    private static void SetSuccess(
        string provider,
        string currency,
        decimal remaining,
        decimal total,
        decimal used,
        decimal granted,
        decimal toppedUp,
        bool hasBreakdown,
        string statusMessage)
    {
        EnsureSpendStateLoaded();
        lock (SyncRoot)
        {
            if (!_hasLastKnownRemaining)
            {
                _hasLastKnownRemaining = true;
                _lastKnownRemaining = remaining;
                if (_baselineBalance <= 0m)
                {
                    _baselineBalance = remaining > 0m ? remaining : total;
                }
            }
            else if (remaining > _lastKnownRemaining)
            {
                // 刷新发现余额变大：清零预估消费、更新基准余额并触发回满碰撞动画.
                _estimatedSpend = 0m;
                _baselineBalance = remaining > 0m ? remaining : total;
                _lastKnownRemaining = remaining;
                _refillAnimationSequence++;
            }
            else
            {
                _lastKnownRemaining = remaining;
                if (_baselineBalance <= 0m)
                {
                    _baselineBalance = remaining > 0m ? remaining : total;
                }
            }

            SaveSpendStateLocked();
        }

        HasQueried = true;
        IsAvailable = true;
        ProviderLabel = provider;
        Currency = string.IsNullOrWhiteSpace(currency) ? "USD" : currency.ToUpperInvariant();
        Remaining = remaining;
        Total = total;
        Used = used;
        Granted = granted;
        ToppedUp = toppedUp;
        HasBreakdown = hasBreakdown;
        StatusMessage = statusMessage;
        UpdatedAt = DateTimeOffset.Now;
    }

    /// <summary>
    /// 在每次 AI 对话请求返回后调用，预估本次请求花费并累加到本地预估消费.
    /// 优先使用响应中的 usage token 数，缺失时按请求/响应文本估算。
    /// </summary>
    public static void RecordRequestUsage(string? model, string? requestBody, string? responseBody, string feature = "AI 对话")
    {
        try
        {
            EnsureSpendStateLoaded();
            var (promptTokens, cacheHitTokens, completionTokens) = EstimateTokens(requestBody, responseBody);
            if (promptTokens <= 0 && completionTokens <= 0)
            {
                return;
            }

            var currency = string.IsNullOrWhiteSpace(Currency)
                ? SettingsToolkit.ReadLocalSetting(SettingNames.AiSpendCurrency, "CNY")
                : Currency;
            var isUsd = string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase);

            var cost = EstimateCost(model, promptTokens, cacheHitTokens, completionTokens, isUsd);
            if (cost <= 0m)
            {
                return;
            }

            lock (SyncRoot)
            {
                _estimatedSpend += cost;
                SaveSpendStateLocked();
            }

            AiDailyUsageStore.Record(feature, cost, currency);
            BalanceChanged?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "预估 AI 请求消费失败");
        }
    }

    private static (long PromptTokens, long CacheHitTokens, long CompletionTokens) EstimateTokens(
        string? requestBody,
        string? responseBody)
    {
        long prompt = 0;
        long cacheHit = 0;
        long completion = 0;

        if (!string.IsNullOrWhiteSpace(responseBody))
        {
            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                {
                    prompt = ReadInt64(usage, "prompt_tokens");
                    if (prompt <= 0)
                    {
                        prompt = ReadInt64(usage, "input_tokens");
                    }

                    completion = ReadInt64(usage, "completion_tokens");
                    if (completion <= 0)
                    {
                        completion = ReadInt64(usage, "output_tokens");
                    }

                    cacheHit = ReadInt64(usage, "prompt_cache_hit_tokens");
                    if (cacheHit <= 0
                        && usage.TryGetProperty("prompt_tokens_details", out var details)
                        && details.ValueKind == JsonValueKind.Object)
                    {
                        cacheHit = ReadInt64(details, "cached_tokens");
                    }

                    if (prompt > 0 || completion > 0)
                    {
                        return (prompt, Math.Clamp(cacheHit, 0, prompt), completion);
                    }
                }
            }
            catch
            {
                // 非 JSON 或无 usage 字段，退回文本估算.
            }
        }

        prompt = EstimateTextTokens(requestBody);
        completion = EstimateTextTokens(responseBody);
        return (prompt, 0, completion);
    }

    private static long EstimateTextTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        double total = 0;
        foreach (var ch in text)
        {
            total += ch > 127 ? 0.65 : 0.28;
        }

        return Math.Max(1, (long)Math.Ceiling(total));
    }

    private static decimal EstimateCost(
        string? model,
        long promptTokens,
        long cacheHitTokens,
        long completionTokens,
        bool isUsd)
    {
        var m = (model ?? string.Empty).ToLowerInvariant();
        // 单位：每百万 token 价格（inPriceCny, cacheHitCny, outPriceCny）.
        (decimal InCny, decimal CacheCny, decimal OutCny) price = m switch
        {
            _ when m.Contains("deepseek-reasoner") || m.Contains("deepseek-r1") => (4.0m, 1.0m, 16.0m),
            _ when m.Contains("deepseek") => (2.0m, 0.5m, 8.0m),
            _ when m.Contains("gpt-4o-mini") => (1.08m, 0.54m, 4.32m),
            _ when m.Contains("gpt-4o") => (18.0m, 9.0m, 72.0m),
            _ when m.Contains("claude") && m.Contains("haiku") => (5.76m, 0.58m, 28.8m),
            _ when m.Contains("claude") => (21.6m, 2.16m, 108.0m),
            _ when m.Contains("gemini") && m.Contains("pro") => (9.0m, 2.25m, 36.0m),
            _ when m.Contains("gemini") => (1.08m, 0.27m, 4.32m),
            _ when m.Contains("qwen") || m.Contains("glm") || m.Contains("kimi") || m.Contains("moonshot") => (1.5m, 0.5m, 4.0m),
            _ => (2.0m, 0.5m, 8.0m),
        };

        var uncachedPrompt = Math.Max(0, promptTokens - cacheHitTokens);
        var costCny = (uncachedPrompt * price.InCny + cacheHitTokens * price.CacheCny + completionTokens * price.OutCny) / 1_000_000m;
        return isUsd ? costCny / 7.2m : costCny;
    }

    private static void EnsureSpendStateLoaded()
    {
        lock (SyncRoot)
        {
            if (_spendStateLoaded)
            {
                return;
            }

            _spendStateLoaded = true;
            _estimatedSpend = ParseStoredDecimal(SettingNames.AiEstimatedSpend);
            _baselineBalance = ParseStoredDecimal(SettingNames.AiSpendBaselineBalance);
            var lastRaw = SettingsToolkit.ReadLocalSetting(SettingNames.AiLastKnownRemaining, string.Empty);
            if (!string.IsNullOrWhiteSpace(lastRaw)
                && decimal.TryParse(lastRaw, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedLast))
            {
                _hasLastKnownRemaining = true;
                _lastKnownRemaining = parsedLast;
            }
        }
    }

    private static void SaveSpendStateLocked()
    {
        SettingsToolkit.WriteLocalSetting(SettingNames.AiEstimatedSpend, _estimatedSpend.ToString("0.######", CultureInfo.InvariantCulture));
        SettingsToolkit.WriteLocalSetting(SettingNames.AiSpendBaselineBalance, _baselineBalance.ToString("0.######", CultureInfo.InvariantCulture));
        if (_hasLastKnownRemaining)
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.AiLastKnownRemaining, _lastKnownRemaining.ToString("0.######", CultureInfo.InvariantCulture));
        }

        if (!string.IsNullOrWhiteSpace(Currency))
        {
            SettingsToolkit.WriteLocalSetting(SettingNames.AiSpendCurrency, Currency);
        }
    }

    private static decimal ParseStoredDecimal(SettingNames key)
    {
        var raw = SettingsToolkit.ReadLocalSetting(key, string.Empty);
        return decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value >= 0m
            ? value
            : 0m;
    }

    private static long ReadInt64(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return 0;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.Number => prop.TryGetInt64(out var l) ? l : (prop.TryGetDouble(out var d) ? (long)d : 0),
            JsonValueKind.String => long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0,
            _ => 0,
        };
    }

    private static void SetUnavailable(string provider, string message)
    {
        HasQueried = true;
        IsAvailable = false;
        ProviderLabel = provider;
        Currency = string.Empty;
        Remaining = 0m;
        Total = 0m;
        Used = 0m;
        Granted = 0m;
        ToppedUp = 0m;
        HasBreakdown = false;
        StatusMessage = message;
        UpdatedAt = DateTimeOffset.Now;
    }

    public static string FormatMoney(string currency, decimal amount)
    {
        var symbol = currency.ToUpperInvariant() switch
        {
            "CNY" or "RMB" => "¥",
            "USD" => "$",
            "EUR" => "€",
            _ => currency.Length > 0 ? currency + " " : string.Empty,
        };
        return $"{symbol}{amount.ToString("0.####", CultureInfo.InvariantCulture)}";
    }

    private static string ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static decimal ReadDecimal(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return 0m;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.Number => prop.TryGetDecimal(out var d) ? d : 0m,
            JsonValueKind.String => decimal.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : 0m,
            _ => 0m,
        };
    }
}
