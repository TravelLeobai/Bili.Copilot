// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;

namespace BiliCopilot.UI.Services.Danmaku;

/// <summary>
/// 互动弹幕投票的提交结果状态.
/// </summary>
internal enum VoteSubmitStatus
{
    /// <summary>提交成功（含 mock 模拟）.</summary>
    Submitted,

    /// <summary>本进程里已经投过，直接返回成功态.</summary>
    AlreadyVoted,

    /// <summary>协议缺口：拿不到可信的提交接口，本次没有发出任何请求.</summary>
    Unsupported,

    /// <summary>网络/风控/已结束等失败.</summary>
    Failed,
}

/// <summary>
/// 一次投票提交的结果.
/// </summary>
/// <param name="Status">状态.</param>
/// <param name="OptionIndex">投的选项下标（未成功时为 -1）.</param>
/// <param name="Message">给用户看的一句话.</param>
internal readonly record struct VoteSubmitResult(VoteSubmitStatus Status, int OptionIndex, string Message)
{
    /// <summary>Gets 是否算「已参与」（成功或本来就已经投过）.</summary>
    public bool IsParticipated => Status is VoteSubmitStatus.Submitted or VoteSubmitStatus.AlreadyVoted;
}

/// <summary>
/// 互动弹幕投票的提交入口.
/// <para>
/// <b>无人值守安全（写死在这里）</b>：<see cref="SubmitAsync"/> 只能由卡片上的**真实点击**调用，
/// 不允许任何定时器、进度回调、加载完成回调或重连逻辑直接调用它 —— 服务端每投一次都记一次账，
/// 自动提交等于替用户花钱花名额。新增调用点前先确认它挂在点击事件上。
/// </para>
/// </summary>
internal interface IVoteService
{
    /// <summary>本进程内该投票是否已参与（含 mock）.</summary>
    /// <param name="voteId">投票 id.</param>
    /// <param name="optionIndex">已投的选项下标，未投为 -1.</param>
    /// <returns>是否已参与.</returns>
    bool TryGetVoted(string voteId, out int optionIndex);

    /// <summary>提交一票；只允许由真实点击调用.</summary>
    /// <param name="voteId">投票 id.</param>
    /// <param name="optionIndex">选项下标.</param>
    /// <param name="cid">当前分 P 的 cid（换集清缓存用）.</param>
    /// <param name="cancellationToken">跟随播放进度窗口的取消令牌.</param>
    /// <returns>提交结果.</returns>
    Task<VoteSubmitResult> SubmitAsync(string voteId, int optionIndex, string cid, CancellationToken cancellationToken);

    /// <summary>同一 cid 换集 / 重新加载后清空已投缓存.</summary>
    /// <param name="cid">新的 cid.</param>
    void ResetForCid(string cid);

    /// <summary>账号切换后清空所有已投状态缓存（别人的票不能算在你头上）.</summary>
    void ResetForAccountChange();
}

/// <summary>
/// 默认实现：本地状态机 + 明确标注协议缺口.
/// <para>
/// 为什么不发请求：B 站**没有公开**视频互动弹幕 <c>#VOTE#</c> 的投票提交接口。能查到的只有
/// 直播投票（<c>api.live.bilibili.com/xlive/app-room/v1/dm/interaction/votePanel</c>，只读面板）
/// 和动态投票（<c>api.vc.bilibili.com/vote_svr/…</c>，形态完全不同），都不能拿来投视频内嵌投票。
/// 按任务边界「拿不到可靠协议就不写提交逻辑」，这里不猜 endpoint、不发请求，
/// 只做本地「已参与」回填，并把缺口如实回报给 UI。
/// </para>
/// <para>
/// 调试用 <c>BILICOPILOT_VOTE_MOCK=1</c>：走内存实现，模拟 150ms 成功，用来验 UI/去重/取消，
/// 绝不发网络请求，也就绝不会动真实账号的票。
/// </para>
/// </summary>
internal sealed class VoteService : IVoteService
{
    /// <summary>打开 mock 的环境变量名.</summary>
    private const string MockEnvName = "BILICOPILOT_VOTE_MOCK";

    private static readonly Lazy<VoteService> LazyInstance = new(() => new VoteService());

    /// <summary>
    /// 已参与的投票：<c>cid|voteId</c> → 选项下标.
    /// <para>
    /// 键里带 cid 是**故意的**：B 站 voteId 是否跨稿件全局唯一没法证实（拿不到官方文档），
    /// 万一不同视频复用同一个 id，只按 voteId 记会让「A 视频投过的票」把 B 视频的卡片也标成已投。
    /// 带上 cid 之后最坏情况只是多存几个键，不会串号.
    /// </para>
    /// </summary>
    private readonly ConcurrentDictionary<string, int> _voted = new(StringComparer.Ordinal);

    /// <summary>在途提交：voteId → 那条任务（同 voteId 并发只发一次）.</summary>
    private readonly ConcurrentDictionary<string, Task<VoteSubmitResult>> _inFlight = new(StringComparer.Ordinal);

    private string _cid = string.Empty;

    private VoteService()
    {
        IsMock = string.Equals(Environment.GetEnvironmentVariable(MockEnvName), "1", StringComparison.Ordinal);
        // 注意：AppX 激活的进程只继承**用户级**环境变量，进程级设置拿不到。
        // 这一行日志是唯一能一眼确认「走的是 mock 还是真实路径」的地方。
        Serilog.Log.Information("互动弹幕投票：mock={IsMock}（环境变量 {Env}）", IsMock, MockEnvName);
    }

    /// <summary>Gets 默认实例.</summary>
    public static VoteService Instance => LazyInstance.Value;

    /// <summary>Gets a value indicating whether 是否走内存 mock（不发任何网络请求）.</summary>
    public bool IsMock { get; }

    /// <inheritdoc/>
    public bool TryGetVoted(string voteId, out int optionIndex)
        => _voted.TryGetValue(KeyOf(voteId), out optionIndex);

    /// <inheritdoc/>
    public Task<VoteSubmitResult> SubmitAsync(string voteId, int optionIndex, string cid, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(voteId) || optionIndex < 0)
        {
            return Task.FromResult(new VoteSubmitResult(VoteSubmitStatus.Failed, -1, "投票参数无效"));
        }

        if (_voted.TryGetValue(KeyOf(voteId), out var votedOption))
        {
            // 已投：直接回成功态，不发第二次请求（服务端每投一次都记账）.
            return Task.FromResult(new VoteSubmitResult(VoteSubmitStatus.AlreadyVoted, votedOption, "你已经投过这一票了"));
        }

        // 在途互斥（single-flight）：同 voteId 并发点击只会有一次真实调用.
        // 关键：共享任务**不接调用方的 CancellationToken** —— Seek 离开窗口只该放弃「等待」，
        // 不该取消「已经发出的提交」。否则服务端可能已经记账、本地却当失败，UI 变回可投，
        // 用户再点一次就是真的两票。
        var shared = _inFlight.GetOrAdd(voteId, _ => RunAsync(voteId, optionIndex, cid));
        return WaitAsync(shared, cancellationToken);
    }

    /// <inheritdoc/>
    public void ResetForCid(string cid)
    {
        if (string.Equals(_cid, cid, StringComparison.Ordinal))
        {
            return;
        }

        _cid = cid ?? string.Empty;
        _voted.Clear();
    }

    /// <inheritdoc/>
    public void ResetForAccountChange()
    {
        _voted.Clear();
        _inFlight.Clear();
    }

    // VSTHRD003：这里的共享任务**故意**不是本上下文里启动的（single-flight 共享给多个点击方）。
    // 我们只在其中 await 它的结果、不阻塞线程，死锁风险不存在；关掉这条分析器是有意的.
    // 注意：本项目 TreatWarningsAsErrors + AnalysisMode=AllEnabledByDefault，VSTHRD003 被提升为 error，
    // 而 #pragma warning 只对 warning 生效、压不住 error —— 所以这里必须用 SuppressMessage 特性。
#pragma warning disable VSTHRD003
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage",
        "VSTHRD003:Avoid awaiting foreign Tasks",
        Justification = "single-flight 共享任务由首位点击方启动，这里只等待其结果且不阻塞线程，无死锁风险。")]
    private static async Task<VoteSubmitResult> WaitAsync(Task<VoteSubmitResult> shared, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return await shared.ConfigureAwait(false);
        }

        try
        {
            return await shared.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 只是这个等待方不看了；共享任务继续跑完并把结果写回本地状态.
            return new VoteSubmitResult(VoteSubmitStatus.Failed, -1, "已取消等待（提交仍在后台完成）");
        }
    }

#pragma warning restore VSTHRD003

    /// <summary>已投缓存的键：cid|voteId（见 <c>_voted</c> 的注释）.</summary>
    private string KeyOf(string voteId) => string.Concat(_cid, "|", voteId);

    private async Task<VoteSubmitResult> RunAsync(string voteId, int optionIndex, string cid)
    {
        try
        {
            if (IsMock)
            {
                // 模拟一次提交：不发网络请求、不动真实账号的票.
                await Task.Delay(150).ConfigureAwait(false);
                // 用调用时传进来的 cid 拼 key，不读可变的 _cid 字段：
                // ResetForCid 会在 await 期间把它改成新视频的 cid（切视频/切集），
                // 那样旧视频这次提交就会记到新视频的 key 下，界面会误显示「已投」.
                _voted[string.Concat(cid, "|", voteId)] = optionIndex;
                return new VoteSubmitResult(VoteSubmitStatus.Submitted, optionIndex, "已投票（mock）");
            }

            // 协议缺口：不猜 endpoint、不发请求.
            Serilog.Log.Warning(
                "互动弹幕投票：提交被拦下（协议缺口，未发请求）vote_id={VoteId} option={Option} cid={Cid}",
                voteId,
                optionIndex,
                cid);
            return new VoteSubmitResult(
                VoteSubmitStatus.Unsupported,
                -1,
                "暂时无法提交投票：B 站没有公开视频互动投票的提交接口");
        }
        catch (Exception ex)
        {
            // 失败不留已投状态：允许用户再点一次.
            Serilog.Log.Warning(ex, "互动弹幕投票：提交失败 vote_id={VoteId}", voteId);
            return new VoteSubmitResult(VoteSubmitStatus.Failed, -1, "提交失败，请稍后再试");
        }
        finally
        {
            // 按值匹配移除：只在这条 entry 仍指向本次任务时删。
            // 盲删的坑是「取消 → 重建新任务 → 旧任务的 finally 把新任务删掉」，
            // 于是同一 voteId 又能并发发第二次请求，正好破坏防重复提交.
            if (_inFlight.TryGetValue(voteId, out var current) && current is Task<VoteSubmitResult> task
                && task.IsCompleted)
            {
                ((ICollection<KeyValuePair<string, Task<VoteSubmitResult>>>)_inFlight)
                    .Remove(new KeyValuePair<string, Task<VoteSubmitResult>>(voteId, task));
            }
        }
    }
}
