// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>一次取源使用同一份偏好，确保请求、缓存和实际选轨一致。</summary>
internal readonly record struct UnlockPlaybackPlan(int Audio, bool FullHd)
{
    internal int[] Requests(int current, bool pgc)
    {
        if (FullHd)
        {
            return current > 0 && current is not (116 or 112) ? [116, 112, current] : [116, 112];
        }

        // 保留自动最高原有顺序。番剧只请求一次，普通视频失败后依次退档。
        return pgc ? [Math.Max(current, 127)] : [Math.Max(current, 120), 112, 80];
    }

    internal int PickQuality(IEnumerable<int> available)
        => available.OrderByDescending(Priority).ThenByDescending(qn => qn).FirstOrDefault();

    internal int Priority(int qn) => FullHd ? qn switch { 116 => 2, 112 => 1, _ => 0 } : 0;

    internal async Task<QualityUnlockResult> ResolveAsync(
        int[] requests, Func<int, Task<QualityUnlockResult>> request, CancellationToken token)
    {
        QualityUnlockResult? best = null;
        foreach (var qn in requests.Distinct())
        {
            // 首次只给了其他档位时再试一次 112。只要已经拿到 116 / 112 就不多耗一次额度。
            if (best?.Success == true && qn != 112)
            {
                break;
            }

            QualityUnlockResult result;
            try
            {
                token.ThrowIfCancellationRequested();
                result = await request(qn).WaitAsync(token);
            }
            catch (OperationCanceledException) when (best?.Success == true)
            {
                // 尝试 112 耗完了解锁预算，保留第一份有效地址。外层仍检查换片和关窗。
                return best;
            }

            if (result.Success && (!FullHd || result.Quality is 116 or 112))
            {
                return result;
            }

            if (best?.Success != true || (result.Success && result.Quality > best.Quality))
            {
                best = result;
            }
        }

        return best ?? QualityUnlockResult.Failed("无可请求档位");
    }
}

/// <summary>
/// 解锁响应中的一条音轨及其已按优先级排序的备用地址.
/// </summary>
internal readonly record struct DashAudioTrackCandidate(DashAudioTrack Track, IReadOnlyList<string> BackupUrls);

/// <summary>
/// 画质解锁结果.
/// </summary>
internal sealed class QualityUnlockResult
{
    public bool Success { get; init; }

    public string? Video { get; init; }

    /// <summary>
    /// 同一画质档位下的备选视频地址（含 backupUrl 及同档位其他编码流），主地址验活失败时依次/并行回落.
    /// </summary>
    public IReadOnlyList<string> VideoBackupUrls { get; init; } = [];

    public DashAudioTrack AudioTrack { get; init; }

    /// <summary>
    /// 同一音轨下的备选音频地址（含 backupUrl），主地址验活失败时优先用解锁音轨镜像而非直接回退常规音轨.
    /// </summary>
    public IReadOnlyList<string> AudioBackupUrls { get; init; } = [];

    /// <summary>
    /// 解锁响应中按优先级排序的全部可用音轨（含各自 backupUrl），首选音轨全挂时优先切其他解锁音轨，高于一切常规 PCDN.
    /// </summary>
    public IReadOnlyList<DashAudioTrackCandidate> AudioCandidates { get; init; } = [];

    public string? Audio => AudioTrack.Url;

    public string? AudioId => AudioTrack.Id;

    public int Quality { get; init; }

    /// <summary>
    /// 解锁回来的视频轨实际宽高、码率与编码：统计面板要按这条显示，
    /// 不能再用内核 dash（非会员只有 80 档）的数值.
    /// </summary>
    public int Width { get; init; }

    public int Height { get; init; }

    public long Bandwidth { get; init; }

    public string? Codecs { get; init; }

    public string? Message { get; init; }

    /// <summary>
    /// 诊断用的详细信息：走的哪个服务器、签名和风控标记有没有、卡在哪一步.
    /// </summary>
    public string? Diagnostic { get; init; }

    /// <summary>
    /// 本次请求实际使用的解锁服务器（主服务器或 bilihelper 备用服务器）.
    /// </summary>
    public string? Server { get; init; }

    public static QualityUnlockResult Failed(string message, string? diagnostic = null, string? server = null)
        => new() { Success = false, Message = message, Diagnostic = diagnostic, Server = server };
}
