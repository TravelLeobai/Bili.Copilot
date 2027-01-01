// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace BiliCopilot.UI.Services.Media;

/// <summary>
/// 代理日志级别（这个文件不依赖 Microsoft.Extensions.Logging，方便单独单测；
/// 应用侧用 <c>MediaBufferProxyBridge</c> 把 ILogger 适配进来）.
/// </summary>
public enum MediaProxyLogLevel
{
    /// <summary>调试.</summary>
    Debug,

    /// <summary>信息.</summary>
    Information,

    /// <summary>警告.</summary>
    Warning,

    /// <summary>错误.</summary>
    Error,
}

/// <summary>
/// 代理日志回调.
/// </summary>
/// <param name="level">级别.</param>
/// <param name="message">文本（调用方保证其中不含 Cookie / token / 完整签名 URL）.</param>
public delegate void MediaProxyLogHandler(MediaProxyLogLevel level, string message);

/// <summary>
/// 登记给代理的一条媒体源：播放地址 + 鉴权头 + 逻辑身份.
/// <para>
/// 代理只按内部 id 取源，绝不接受外部传进来的 URL —— 这是防 SSRF / 本地文件读取的关键，
/// 所以 URL 只能通过这个描述对象登记进来.
/// </para>
/// </summary>
public sealed class MediaStreamSourceDescriptor
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MediaStreamSourceDescriptor"/> class.
    /// </summary>
    /// <param name="url">真实播放地址（带 CDN 签名，只在本进程内使用）.</param>
    /// <param name="identity">逻辑媒体身份，决定缓存 key.</param>
    public MediaStreamSourceDescriptor(string url, MediaStreamIdentity identity)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentNullException.ThrowIfNull(identity);
        Address = new MediaUpstreamAddress(url);
        Identity = identity;
    }

    /// <summary>
    /// 真实播放地址（绝不出现在日志里）.
    /// <para>
    /// 这是<b>当前</b>地址：换节点 / 续期会改 <see cref="Address"/>，这里跟着变，
    /// 缓存 key（<see cref="Identity"/>）不变 —— 两级身份就是为此拆开的.
    /// </para>
    /// </summary>
    public string Url => Address.Url;

    /// <summary>
    /// 地址身份：host / 路径 / 签名到期时间 / 轮换代次.
    /// </summary>
    public MediaUpstreamAddress Address { get; }

    /// <summary>
    /// 逻辑媒体身份.
    /// </summary>
    public MediaStreamIdentity Identity { get; }

    /// <summary>
    /// 上游 Cookie（B 站 CDN 需要）. 仅本进程内使用.
    /// </summary>
    public string? Cookie { get; set; }

    /// <summary>
    /// 上游 Referer.
    /// </summary>
    public string? Referer { get; set; }

    /// <summary>
    /// 上游 User-Agent.
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// 显示名（日志用，建议写成「标题 + 分P + 画质」，不要放 URL）.
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 归属键：同一个键的登记会被一起释放（例如同一个视频的不同分 P）.
    /// 换集 / 换视频时用它做批量清理，避免缓存条目一直被租约钉住.
    /// </summary>
    public string OwnerKey { get; set; } = string.Empty;

    /// <summary>
    /// 同一媒体实体的备用地址（服务端给的 backup url，或同一路径换节点的地址）.
    /// <para>
    /// 换地址时只接受路径与当前地址相同的候选（见 <see cref="MediaUpstreamAddress.TryReplace"/>）：
    /// 路径不同就不是同一份字节，拼起来会毁掉缓存正确性（§5.6）.
    /// </para>
    /// </summary>
    public IReadOnlyList<string> BackupUrls { get; set; } = [];

    /// <summary>
    /// 续期回调：签名到期后请上层重新要一个同实体的新地址；返回 null 表示续期不可用.
    /// <para>
    /// 由解析器/门面注入。<b>续期只换地址，不许换画质/音轨</b>（§5.3）：
    /// 实现方必须按当前 BVID/CID/画质/编码去取，不能顺手改档.
    /// </para>
    /// </summary>
    public Func<CancellationToken, Task<string?>>? RefreshAddressAsync { get; set; }
}

/// <summary>
/// 代理可调参数.
/// </summary>
public sealed class MediaProxyOptions
{
    /// <summary>
    /// 缓存容量上限（字节），默认 256 MiB.
    /// </summary>
    public long CapacityBytes { get; set; } = MediaRangeCache.GetRecommendedCapacityBytes();

    /// <summary>
    /// 块大小（字节），默认 256 KiB.
    /// </summary>
    public int BlockSize { get; set; } = MediaRangeCache.DefaultBlockSize;

    /// <summary>
    /// 会话 token；为 null 时自动生成. 测试里可以传固定值.
    /// </summary>
    public string? SessionToken { get; set; }

    /// <summary>
    /// 单次上游请求超时.
    /// </summary>
    public TimeSpan UpstreamTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 读请求头的超时（防慢速连接占着不放）.
    /// </summary>
    public TimeSpan RequestHeaderTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 登记空闲多久后自动释放（默认 3 分钟）.
    /// <para>
    /// 登记持有缓存租约，而带租约的条目不允许被淘汰；空闲回收窗口过长（原本是 45 分钟）会让
    /// 连播多个视频后缓存写不进去、内存一直顶在容量上限。现在降到 3 分钟：换集 / 关播放器时
    /// 还会主动释放，这是最后的兜底。
    /// </para>
    /// </summary>
    public TimeSpan RegistrationIdleTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// 空闲登记回收的扫描间隔（默认 1 分钟；测试里可以调小）.
    /// </summary>
    public TimeSpan JanitorInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// 时钟（测试里可以注入可控时钟来验证空闲回收，生产环境保持 <see cref="TimeProvider.System"/>）.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;

    /// <summary>
    /// 上游 403 / 412 / 429 的最大重试次数（指数退避），默认 2.
    /// </summary>
    public int MaxUpstreamRetries { get; set; } = 2;

    /// <summary>
    /// 上游异常恢复策略（换地址 / 续期 / 退避的次数与阈值，见 <see cref="MediaUpstreamRecoveryOptions"/>）.
    /// </summary>
    public MediaUpstreamRecoveryOptions Recovery { get; set; } = new();
}

/// <summary>
/// 一条登记：把内部 id 映射到一个媒体源，并持有缓存租约.
/// 用 <see cref="Dispose"/>（或 <see cref="MediaBufferProxy.Release"/>）结束它.
/// </summary>
public sealed class MediaProxyRegistration : IDisposable
{
    private readonly MediaBufferProxy _proxy;
    private int _disposed;
    private long _lastAccessTicks;
    private int _addressRotations;
    private int _addressRefreshes;
    private int _lastRecoveryAttempts = 1;
    private int _recoveryLogged;
    private int _lastFailureKind;
    private int _upstreamSuccesses;

    internal MediaProxyRegistration(MediaBufferProxy proxy, string id, string proxyUrl, MediaStreamSourceDescriptor source, MediaCacheLease lease)
    {
        _proxy = proxy;
        Id = id;
        ProxyUrl = proxyUrl;
        Source = source;
        Lease = lease;
        _lastAccessTicks = proxy.NowTicks;
    }

    /// <summary>
    /// 内部 id（密码学随机，32 位十六进制）.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// 给播放器用的代理地址：<c>http://127.0.0.1:{port}/m/{token}/{id}</c>.
    /// </summary>
    public string ProxyUrl { get; }

    /// <summary>
    /// 登记的源.
    /// </summary>
    public MediaStreamSourceDescriptor Source { get; }

    /// <summary>
    /// 访问上游时不带 Cookie（探测发现带 Cookie 会 403 时自动置位）.
    /// </summary>
    internal bool SuppressCookie { get; set; }

    /// <summary>
    /// 访问上游时不带 Referer（探测发现带 Referer 反而被拒时自动置位）.
    /// </summary>
    internal bool SuppressReferer { get; set; }

    /// <summary>
    /// 已经做过一次「换请求头」诊断，避免每次 403 都重来.
    /// </summary>
    internal bool HeaderDiagnosed { get; set; }

    /// <summary>
    /// 媒体身份.
    /// </summary>
    public MediaStreamIdentity Identity => Source.Identity;

    /// <summary>
    /// 上游是否支持 Range（探测后才有意义）.
    /// </summary>
    internal bool SupportsRange { get; set; } = true;

    /// <summary>
    /// 上游资源总长度；null 表示还没探测到.
    /// </summary>
    internal long? Length => Lease.Length;

    /// <summary>
    /// 长度探测任务（同一登记只探测一次）.
    /// </summary>
    internal Task<bool>? ProbeTask { get; set; }

    /// <summary>
    /// 探测任务的锁.
    /// </summary>
    internal Lock ProbeGate { get; } = new();

    internal MediaCacheLease Lease { get; }

    /// <summary>
    /// 这条登记的传输采样器（只观测，不参与任何决策）.
    /// <para>
    /// 视频与音频各自一条登记，所以采样也天然分开：谁慢只影响谁自己的样本.
    /// </para>
    /// </summary>
    public RelayThroughputMeter Throughput { get; } = new();

    /// <summary>
    /// 这条登记换过几次地址（诊断用；只换地址，不换画质/音轨）.
    /// </summary>
    public int AddressRotations => Volatile.Read(ref _addressRotations);

    /// <summary>
    /// 这条登记续期过几次.
    /// </summary>
    public int AddressRefreshes => Volatile.Read(ref _addressRefreshes);

    /// <summary>
    /// 最近一次成功取块用了几次尝试（1 = 一次就成，没有触发恢复）.
    /// </summary>
    public int LastRecoveryAttempts => Volatile.Read(ref _lastRecoveryAttempts);

    /// <summary>
    /// 这条登记是不是音频轨（按内容身份的 MimeType 判，不靠调用方标）.
    /// </summary>
    public bool IsAudioTrack
        => Identity.MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 最近一次上游失败分类（诊断用；没失败过为 <see cref="MediaUpstreamFailureKind.None"/>）.
    /// </summary>
    public MediaUpstreamFailureKind LastFailureKind
        => (MediaUpstreamFailureKind)Volatile.Read(ref _lastFailureKind);

    /// <summary>
    /// 这条登记到底有没有「上游样本」：成功取过块，或真的打过上游并失败过.
    /// <para>
    /// §5.5 的判定纪律：「没有音频缓存数据不下结论」—— 一条登记如果既没取到过字节、
    /// 也没发生过上游失败，那就<b>没有证据</b>说它好坏，任何「音频有问题」的结论都不能从它得出.
    /// 视频与音频是两条独立登记，这个判据天然分开，不会因为视频慢就判音频坏.
    /// </para>
    /// </summary>
    public bool HasUpstreamEvidence
        => Volatile.Read(ref _upstreamSuccesses) > 0 || LastFailureKind != MediaUpstreamFailureKind.None;

    /// <summary>
    /// 下次从哪个备用地址开始试（换地址的轮换游标，避免在两个节点之间来回跳）.
    /// </summary>
    internal int AlternateCursor { get; set; }

    internal void NoteAddressRotation() => Interlocked.Increment(ref _addressRotations);

    internal void NoteAddressRefresh() => Interlocked.Increment(ref _addressRefreshes);

    /// <summary>
    /// 记一次上游失败（只记在这条轨道自己的登记上，绝不跨轨道）.
    /// </summary>
    /// <param name="kind">失败分类.</param>
    internal void NoteUpstreamFailure(MediaUpstreamFailureKind kind)
        => Volatile.Write(ref _lastFailureKind, (int)kind);

    /// <summary>
    /// 一条轨道的一句话恢复状态（日志/诊断用）：每行只讲自己这一路，不聚合另一路.
    /// </summary>
    /// <returns>形如 <c>audio attempts=2 rot=1 refresh=0 last=Retryable evidence=yes</c>.</returns>
    public string DescribeRecovery()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{(IsAudioTrack ? "audio" : "video")} attempts={LastRecoveryAttempts} rot={AddressRotations} refresh={AddressRefreshes} last={LastFailureKind} evidence={(HasUpstreamEvidence ? "yes" : "none")} addr={Source.Address.ToDiagnosticString()}");

    /// <summary>
    /// 记一次「取块最终成功」：把这次用到的尝试次数与恢复动作留下来，供诊断判断
    /// 「这次成功是恢复换来的，还是本来就好」.
    /// </summary>
    /// <param name="recovery">这一块的恢复状态.</param>
    internal void NoteUpstreamRecovered(MediaUpstreamRecoveryState recovery)
    {
        Volatile.Write(ref _lastRecoveryAttempts, recovery.Attempts);
        _ = Interlocked.Increment(ref _upstreamSuccesses);
        if ((recovery.Rotations > 0 || recovery.Refreshes > 0) && _recoveryLogged == 0)
        {
            Volatile.Write(ref _recoveryLogged, 1);
            _proxy.LogMessage(
                MediaProxyLogLevel.Information,
                $"上游恢复成功（{Id[..6]}）：{recovery} → {Source.Address.ToDiagnosticString()}");
        }
    }

    internal long LastAccessTicks => Volatile.Read(ref _lastAccessTicks);

    internal void Touch() => Volatile.Write(ref _lastAccessTicks, _proxy.NowTicks);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _proxy.Release(Id);
    }
}

/// <summary>
/// 代理统计快照.
/// </summary>
/// <param name="Port">监听端口.</param>
/// <param name="ActiveRegistrations">当前登记数.</param>
/// <param name="Requests">收到的请求数.</param>
/// <param name="RangeRequests">返回过 206 的请求数.</param>
/// <param name="UpstreamRequests">打到上游的请求数（含探测与重试）.</param>
/// <param name="UpstreamRetries">上游重试次数（只记走退避的那条路）.</param>
/// <param name="DiagnoseAttempts">上游 403 换请求头/换 Range 的诊断尝试次数（与退避重试分开记）.</param>
/// <param name="UpstreamBytes">从上游拉取的字节数.</param>
/// <param name="Cache">缓存统计.</param>
public readonly record struct MediaProxyStatistics(
    int Port,
    int ActiveRegistrations,
    long Requests,
    long RangeRequests,
    long UpstreamRequests,
    long UpstreamRetries,
    long DiagnoseAttempts,
    long UpstreamBytes,
    MediaCacheStatistics Cache)
{
    /// <inheritdoc/>
    public override string ToString()
        => string.Create(
            CultureInfo.InvariantCulture,
            $"port={Port} regs={ActiveRegistrations} reqs={Requests} 206={RangeRequests} upstream={UpstreamRequests} retries={UpstreamRetries} diag={DiagnoseAttempts} upBytes={UpstreamBytes / 1024}KiB | {Cache}");
}

/// <summary>
/// 仅回环的媒体字节范围代理（HTTP/1.1，GET / HEAD + Range）.
/// <para>
/// 为什么是它：mpv 那边没有可用的自定义流回调（<c>mpv_stream_cb_add_ro</c> 在
/// Richasy.MpvKernel 里没有绑定，且禁止改原生封装），所以只能让 mpv 从本机 HTTP 取流，
/// 代理在中间做「缓存 + 合并并发请求 + 补缺失块」.
/// </para>
/// <para>
/// 安全边界：
/// <list type="bullet">
/// <item>只绑 <see cref="IPAddress.Loopback"/>，端口由系统分配（0）.</item>
/// <item>路径固定为 <c>/m/{会话token}/{登记id}</c>；token 不对、id 不对一律 404.</item>
/// <item>不接受任何 URL 参数，也不做通用转发 —— 只按内部登记的源头取，杜绝 SSRF 与本地文件读取.</item>
/// <item>日志不打印 Cookie / token / 完整签名 URL，只打 host + path 前若干字符或登记 id.</item>
/// </list>
/// </para>
/// </summary>
public sealed class MediaBufferProxy : IDisposable
{
    /// <summary>
    /// 路径前缀.
    /// </summary>
    public const string PathRoot = "/m/";

    private const int MaxHeaderBytes = 32 * 1024;

    private readonly MediaProxyOptions _options;
    private readonly MediaRangeCache _cache;
    private readonly ConcurrentDictionary<string, MediaProxyRegistration> _registrations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BlockFlight> _blockFlights = new(StringComparer.Ordinal);
    private readonly HttpClient _upstream;
    private readonly TimeProvider _time;

    // 监听与取消源都在 Stop() 里按「先停监听、等后台循环退出、再释放 CTS」的顺序处理，
    // 分析器看不到这条间接路径，所以这里显式说明（否则 CA2213 会当成泄漏）.
#pragma warning disable CA2213 // Disposable fields should be disposed
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
#pragma warning restore CA2213
    private Task? _acceptTask;
    private Task? _janitorTask;
    private string _sessionToken = string.Empty;
    private int _started;
    private int _disposed;
    private long _requestCount;
    private long _rangeRequestCount;
    private long _upstreamRequests;
    private long _upstreamRetries;
    private long _upstreamDiagnoseAttempts;
    private long _upstreamBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="MediaBufferProxy"/> class.
    /// </summary>
    /// <param name="options">可调参数.</param>
    public MediaBufferProxy(MediaProxyOptions? options = null)
    {
        _options = options ?? new MediaProxyOptions();
        _time = _options.TimeProvider ?? TimeProvider.System;
        _cache = new MediaRangeCache(_options.CapacityBytes, _options.BlockSize);
        var handler = new SocketsHttpHandler
        {
            // 媒体流绝不能被解压：一旦传输层解压，字节偏移就和原始文件对不上了.
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            MaxConnectionsPerServer = 4,
        };
        _upstream = new HttpClient(Http3Experiment.WrapHandler(handler), disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        Http3Experiment.ApplyClientDefaults(_upstream);
    }

    /// <summary>
    /// 日志回调；为 null 时不记日志.
    /// </summary>
    public MediaProxyLogHandler? Log { get; set; }

    /// <summary>
    /// 监听端口（未启动时为 0）.
    /// </summary>
    public int Port { get; private set; }

    /// <summary>
    /// 缓存.
    /// </summary>
    public MediaRangeCache Cache => _cache;

    /// <summary>
    /// 是否在监听.
    /// </summary>
    public bool IsRunning => Volatile.Read(ref _started) != 0 && _acceptTask is { IsCompleted: false };

    /// <summary>
    /// 会话 token（只在进程内用，给 <see cref="MediaProxyRegistration.ProxyUrl"/> 拼路径）.
    /// </summary>
    public string SessionToken => _sessionToken;

    /// <summary>
    /// 当前时钟的 UTC ticks（空闲回收用；测试可以注入可控时钟）.
    /// </summary>
    internal long NowTicks => _time.GetUtcNow().UtcTicks;

    /// <summary>
    /// 代理自身的取消令牌；停止后给出一个已取消的令牌（任何残留循环立即退出）.
    /// </summary>
    private CancellationToken ProxyToken => _cts?.Token ?? new CancellationToken(canceled: true);

    /// <summary>
    /// 判断一个地址是不是本代理给出的地址（避免重复包装）.
    /// </summary>
    /// <param name="url">播放地址.</param>
    /// <returns>是否本代理地址.</returns>
    public static bool IsProxyUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return uri.IsLoopback
            && (string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            && uri.AbsolutePath.StartsWith(PathRoot, StringComparison.Ordinal);
    }

    /// <summary>
    /// 启动监听（只绑回环，端口由系统分配）.
    /// </summary>
    /// <exception cref="InvalidOperationException">重复调用或绑定失败.</exception>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        try
        {
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start(16);
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _sessionToken = _options.SessionToken ?? CreateToken();
            _listener = listener;
            _acceptTask = Task.Run(() => AcceptLoopAsync(listener, token));
            _janitorTask = Task.Run(() => JanitorLoopAsync(token));
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            LogMessage(MediaProxyLogLevel.Information, string.Create(CultureInfo.InvariantCulture, $"媒体代理已启动：127.0.0.1:{Port}（块 {_cache.BlockSize / 1024} KiB，上限 {_cache.CapacityBytes / 1024 / 1024} MiB）"));
        }
        catch (Exception)
        {
            Stop();
            throw;
        }
    }

    /// <summary>
    /// 停止监听：释放全部登记（连带缓存租约）、断开在飞的上游下载、清空缓存、等后台循环退出.
    /// 幂等，且停止后可以再次 <see cref="Start"/>（应用退出时由 <see cref="Dispose"/> 调用）.
    /// </summary>
    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        var listener = Interlocked.Exchange(ref _listener, null);
        if (cts is null && listener is null && Volatile.Read(ref _started) == 0)
        {
            return;
        }

        Interlocked.Exchange(ref _started, 0);
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            listener?.Stop();
            listener?.Dispose();
        }
        catch
        {
        }

        // 等后台循环真的退出：留着它们就是在退出阶段留后台线程.
        WaitQuietly(Interlocked.Exchange(ref _acceptTask, null));
        WaitQuietly(Interlocked.Exchange(ref _janitorTask, null));

        // 在飞的块下载一律断掉（取消后不写缓存），再释放登记与缓存.
        foreach (var flight in _blockFlights.Values)
        {
            flight.Cancel();
        }

        foreach (var id in _registrations.Keys.ToArray())
        {
            Release(id);
        }

        _blockFlights.Clear();

        // 登记全释放后缓存里已经没有租约保护的块：整表清掉，别让下一次播放接着背这份内存.
        _cache.Clear();

        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        Port = 0;
        try
        {
            cts?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        LogMessage(MediaProxyLogLevel.Information, "媒体代理已停止");
    }

    private static void WaitQuietly(Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            task.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 后台循环的异常不影响停止流程.
        }
    }

    /// <summary>
    /// 登记一个媒体源，拿到播放器可用的代理地址.
    /// </summary>
    /// <param name="descriptor">源描述.</param>
    /// <returns>登记（Dispose 即释放）.</returns>
    public MediaProxyRegistration Register(MediaStreamSourceDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!IsRunning)
        {
            throw new InvalidOperationException("媒体代理还没启动.");
        }

        // 同一次播放里 GetSourceAsync 可能被调两次（mpv 与网页回落各一次）：
        // 归属键 + 身份 + URL 都一样时复用原登记，避免给同一份缓存叠多个租约.
        foreach (var existing in _registrations.Values)
        {
            if (!string.IsNullOrEmpty(descriptor.OwnerKey)
                && string.Equals(existing.Source.OwnerKey, descriptor.OwnerKey, StringComparison.Ordinal)
                && string.Equals(existing.Source.Url, descriptor.Url, StringComparison.Ordinal)
                && existing.Identity.Equals(descriptor.Identity))
            {
                existing.Touch();
                return existing;
            }
        }

        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        // 路径尾巴带个假扩展名：mpv 会按扩展名猜容器，没有扩展名时它只能靠内容探测，
        // 在「没有 moov 的 DASH 分片」上容易判错；扩展名只是给播放器的提示，代理不读它.
        var url = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}{PathRoot}{_sessionToken}/{id}{GetUrlExtension(descriptor.Identity)}");
        var lease = _cache.AcquireLease(descriptor.Identity);
        var committed = false;
        try
        {
            var registration = new MediaProxyRegistration(this, id, url, descriptor, lease);
            _registrations[id] = registration;
            committed = true;
            LogMessage(MediaProxyLogLevel.Debug, $"登记媒体源 {id}：{Describe(descriptor)}");
            return registration;
        }
        finally
        {
            // 登记没建成时租约必须还回去：漏一个租约就会把整个缓存条目永久钉住（不可淘汰）.
            if (!committed)
            {
                lease.Dispose();
            }
        }
    }

    /// <summary>
    /// 释放一条登记.
    /// </summary>
    /// <param name="id">登记 id.</param>
    public void Release(string id)
    {
        if (string.IsNullOrEmpty(id) || !_registrations.TryRemove(id, out var registration))
        {
            return;
        }

        registration.Lease.Dispose();
        LogMessage(MediaProxyLogLevel.Debug, $"释放媒体源 {id}");
    }

    /// <summary>
    /// 释放某个归属键下的全部登记（换集 / 换视频时用）.
    /// </summary>
    /// <param name="ownerKey">归属键.</param>
    /// <returns>释放条数.</returns>
    public int ReleaseAllOwnedBy(string ownerKey) => ReleaseAllOwnedBy(ownerKey, null);

    /// <summary>
    /// 释放某个归属键下的登记，可以排除若干「刚登记、正在用」的 id.
    /// <para>
    /// 同一个归属键重复包装（换画质 / 换播放地址）时，旧的那些登记已经没有播放器在用，
    /// 用排除表留住新登记、把旧的立刻放掉，避免同一集攒下多份租约.
    /// </para>
    /// </summary>
    /// <param name="ownerKey">归属键.</param>
    /// <param name="exceptIds">要保留的登记 id；为 null 表示不排除.</param>
    /// <returns>释放条数.</returns>
    public int ReleaseAllOwnedBy(string ownerKey, IReadOnlyCollection<string>? exceptIds)
        => ReleaseAllOwnedBy(ownerKey, exceptIds, null);

    /// <summary>
    /// 释放归属键下的登记，但保留「最近还在被读」的那些.
    /// <para>
    /// 用途是「换集 / 换源时清理上一路」这个动作：同一个 bvid 可能同时被两个播放窗口在用
    /// （应用允许多窗口），而归属键 <c>player:{bvid}:{cid}</c> 里没有窗口身份，
    /// 无条件按归属键释放会把另一个正在播放的窗口的登记一起摘掉（症状：切窗口后那一路 Range 直接 404）。
    /// 这里以「最近是否被读过」区分：还在播的那一路最后一次读取就在秒级以内，被保下来；
    /// 真正没人用的旧路由等 Janitor（RegistrationIdleTimeout，默认 3 分钟）回收，租约也不会漏.
    /// </para>
    /// </summary>
    /// <param name="ownerKey">归属键.</param>
    /// <param name="exceptIds">要保留的登记 id；为 null 表示不排除.</param>
    /// <param name="preserveRecent">最近这么久内被读过的登记保留；为 null 表示不按时间过滤.</param>
    /// <returns>释放条数.</returns>
    public int ReleaseAllOwnedBy(string ownerKey, IReadOnlyCollection<string>? exceptIds, TimeSpan? preserveRecent)
    {
        if (string.IsNullOrEmpty(ownerKey))
        {
            return 0;
        }

        var keep = exceptIds is { Count: > 0 } ? new HashSet<string>(exceptIds, StringComparer.Ordinal) : null;
        var preserveTicks = preserveRecent is { Ticks: > 0 } window ? window.Ticks : 0L;
        var now = NowTicks;
        var count = 0;
        var preserved = 0;
        foreach (var pair in _registrations)
        {
            if (!string.Equals(pair.Value.Source.OwnerKey, ownerKey, StringComparison.Ordinal))
            {
                continue;
            }

            if (keep is not null && keep.Contains(pair.Key))
            {
                continue;
            }

            if (preserveTicks > 0 && now - pair.Value.LastAccessTicks < preserveTicks)
            {
                // 另一个窗口正在读这条：留着，别把活着的播放打断.
                preserved++;
                continue;
            }

            Release(pair.Key);
            count++;
        }

        if (count > 0 || preserved > 0)
        {
            LogMessage(MediaProxyLogLevel.Debug, $"按归属键释放 {count} 条登记（保留活跃 {preserved} 条）");
        }

        return count;
    }

    /// <summary>
    /// 归属键下是否有「最近还在被读」的登记（诊断 / 判定另一个窗口是否在播时用）.
    /// </summary>
    /// <param name="ownerKey">归属键.</param>
    /// <param name="window">时间窗口.</param>
    internal bool HasRecentAccess(string ownerKey, TimeSpan window)
    {
        if (string.IsNullOrEmpty(ownerKey) || window <= TimeSpan.Zero)
        {
            return false;
        }

        var now = NowTicks;
        foreach (var pair in _registrations)
        {
            if (string.Equals(pair.Value.Source.OwnerKey, ownerKey, StringComparison.Ordinal)
                && now - pair.Value.LastAccessTicks < window.Ticks)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 释放归属键以 <paramref name="prefix"/> 开头的全部登记（拿不到 cid 时按 bvid 前缀释放）.
    /// </summary>
    /// <param name="prefix">归属键前缀，例如 <c>player:BV1xx:</c>.</param>
    /// <returns>释放条数.</returns>
    public int ReleaseAllOwnedByPrefix(string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return 0;
        }

        var count = 0;
        foreach (var pair in _registrations)
        {
            if (pair.Value.Source.OwnerKey.StartsWith(prefix, StringComparison.Ordinal))
            {
                Release(pair.Key);
                count++;
            }
        }

        if (count > 0)
        {
            LogMessage(MediaProxyLogLevel.Debug, $"按归属键前缀释放 {count} 条登记");
        }

        return count;
    }

    /// <summary>
    /// 统计快照.
    /// </summary>
    /// <returns>统计.</returns>
    public MediaProxyStatistics GetStatistics()
        => new(
            Port,
            _registrations.Count,
            Interlocked.Read(ref _requestCount),
            Interlocked.Read(ref _rangeRequestCount),
            Interlocked.Read(ref _upstreamRequests),
            Interlocked.Read(ref _upstreamRetries),
            Interlocked.Read(ref _upstreamDiagnoseAttempts),
            Interlocked.Read(ref _upstreamBytes),
            _cache.GetStatistics());

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // 停止 = 释放全部登记（连带缓存租约）、断开在飞下载、清空缓存、等后台循环退出.
        Stop();
        _upstream.Dispose();
    }

    /// <summary>
    /// 按 MimeType 给播放器一个扩展名提示（只影响 URL 外观，代理解析时会被剥掉）.
    /// </summary>
    private static string GetUrlExtension(MediaStreamIdentity identity)
    {
        var mime = identity.MimeType;
        if (mime.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase))
        {
            return ".m4s";
        }

        if (mime.StartsWith("audio/mp4", StringComparison.OrdinalIgnoreCase))
        {
            return ".m4a";
        }

        return string.Empty;
    }

    /// <summary>
    /// 剥掉登记 id 后面的扩展名提示.
    /// </summary>
    private static string StripExtension(string segment)
    {
        var dot = segment.IndexOf('.', StringComparison.Ordinal);
        return dot > 0 ? segment[..dot] : segment;
    }

    private static string CreateToken()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string Describe(MediaStreamSourceDescriptor descriptor)
    {
        var name = string.IsNullOrEmpty(descriptor.DisplayName) ? "-" : descriptor.DisplayName;
        return string.Create(CultureInfo.InvariantCulture, $"{name} [{descriptor.Identity.ToDiagnosticString()}] → {DescribeHost(descriptor.Url)}");
    }

    /// <summary>
    /// 只留 host + path 前 24 字符：足够定位问题，又不泄露签名参数.
    /// </summary>
    private static string DescribeHost(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "?";
        }

        var path = uri.AbsolutePath;
        var shortPath = path.Length <= 24 ? path : path[..24] + "…";
        return uri.Host + shortPath;
    }

    internal void LogMessage(MediaProxyLogLevel level, string message)
    {
        try
        {
            Log?.Invoke(level, message);
        }
        catch
        {
        }
    }

    private void OnProcessExit(object? sender, EventArgs e) => Dispose();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                LogMessage(MediaProxyLogLevel.Warning, "接受连接失败：" + ex.SocketErrorCode);
                await Task.Delay(20, CancellationToken.None);
                continue;
            }

            _ = HandleConnectionAsync(client);
        }
    }

    private async Task JanitorLoopAsync(CancellationToken token)
    {
        var interval = _options.JanitorInterval > TimeSpan.Zero ? _options.JanitorInterval : TimeSpan.FromMinutes(1);
        var idleLimit = _options.RegistrationIdleTimeout > TimeSpan.Zero ? _options.RegistrationIdleTimeout : TimeSpan.FromMinutes(3);
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                var now = NowTicks;
                var idleTicks = idleLimit.Ticks;
                foreach (var pair in _registrations)
                {
                    // 只回收「空闲超时」的登记；租约本身由登记持有，释放登记就把租约一起还回去了.
                    if (now - pair.Value.LastAccessTicks > idleTicks)
                    {
                        Release(pair.Key);
                        LogMessage(MediaProxyLogLevel.Debug, $"回收空闲登记 {pair.Key}");
                    }
                }

                // 所有登记都已回收（换页/停止播放后再过 RegistrationIdleTimeout）时把块缓存清空，
                // 不让 64KiB 块在后台长期占着几十到 256MiB；下次播放重新按需填充.
                if (_registrations.IsEmpty)
                {
                    var stats = _cache.GetStatistics();
                    if (stats.CurrentBytes > 0)
                    {
                        _cache.Clear();
                        LogMessage(MediaProxyLogLevel.Information, $"媒体代理空闲：释放块缓存 {stats.CurrentBytes / 1024} KiB");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            LogMessage(MediaProxyLogLevel.Warning, "登记回收循环异常：" + ex.Message);
        }
    }

    private async Task HandleConnectionAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                RequestHead? head;
                using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ProxyToken))
                {
                    headerCts.CancelAfter(_options.RequestHeaderTimeout);
                    head = await ReadRequestHeadAsync(stream, headerCts.Token);
                }

                if (head is null)
                {
                    return;
                }

                Interlocked.Increment(ref _requestCount);

                // 请求方（播放器）中途断开时，在飞的上游块下载也要跟着断：
                // 挂一个「读等 FIN」的哨兵，读到 0 字节就把本次请求的 token 取消掉，
                // 于是块下载不会再把没人要的数据写进缓存.
                using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ProxyToken);
                var watcher = WatchClientAsync(stream, connectionCts);
                try
                {
                    await DispatchAsync(stream, head, connectionCts.Token);
                }
                finally
                {
                    try
                    {
                        await connectionCts.CancelAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    try
                    {
                        await watcher;
                    }
                    catch
                    {
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (Exception ex)
            {
                LogMessage(MediaProxyLogLevel.Warning, "处理请求异常：" + ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// 请求方断连哨兵：连接是全双工的，客户端在这条连接上不会再发任何数据，
    /// 所以这里有数据可读只有两种可能 —— 对端关闭（读到 0 字节）或非预期的管线化请求.
    /// 读到 0 就把本次请求的 token 取消，让在飞的块下载立刻停下（取消后不写缓存）.
    /// </summary>
    private static async Task WatchClientAsync(NetworkStream stream, CancellationTokenSource connectionCts)
    {
        var buffer = new byte[1];
        try
        {
            while (!connectionCts.IsCancellationRequested)
            {
                var read = await stream.ReadAsync(buffer, connectionCts.Token);
                if (read <= 0)
                {
                    try
                    {
                        await connectionCts.CancelAsync();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task DispatchAsync(NetworkStream stream, RequestHead head, CancellationToken ct)
    {
        if (!string.Equals(head.Method, "GET", StringComparison.Ordinal)
            && !string.Equals(head.Method, "HEAD", StringComparison.Ordinal))
        {
            await WriteResponseHeadAsync(stream, 405, "Method Not Allowed", null, 0, null, ct);
            return;
        }

        var path = ExtractPath(head.Target);
        if (!path.StartsWith(PathRoot, StringComparison.Ordinal))
        {
            await WriteResponseHeadAsync(stream, 404, "Not Found", null, 0, null, ct);
            return;
        }

        var rest = path[PathRoot.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
        {
            await WriteResponseHeadAsync(stream, 404, "Not Found", null, 0, null, ct);
            return;
        }

        var token = rest[..slash];
        var id = StripExtension(rest[(slash + 1)..]);
        if (!IsTokenValid(token) || string.IsNullOrEmpty(id) || !_registrations.TryGetValue(id, out var registration))
        {
            // 未知 token / 未知 id：一律 404，不透露任何信息.
            await WriteResponseHeadAsync(stream, 404, "Not Found", null, 0, null, ct);
            return;
        }

        registration.Touch();
        if (string.Equals(head.Method, "HEAD", StringComparison.Ordinal))
        {
            await ServeHeadAsync(stream, registration, ct);
            return;
        }

        await ServeGetAsync(stream, head, registration, ct);
    }

    private bool IsTokenValid(string token)
    {
        var expected = Encoding.ASCII.GetBytes(_sessionToken);
        var actual = Encoding.ASCII.GetBytes(token);
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static string ExtractPath(string target)
    {
        if (string.IsNullOrEmpty(target))
        {
            return "/";
        }

        if (Uri.TryCreate(target, UriKind.Absolute, out var absolute) && !absolute.Scheme.Equals("mailto", StringComparison.OrdinalIgnoreCase))
        {
            return absolute.AbsolutePath;
        }

        var query = target.IndexOf('?', StringComparison.Ordinal);
        return query >= 0 ? target[..query] : target;
    }

    private async Task ServeHeadAsync(NetworkStream stream, MediaProxyRegistration registration, CancellationToken ct)
    {
        var probe = await EnsureProbeAsync(registration, ct);
        if (probe is null)
        {
            await WriteResponseHeadAsync(stream, 502, "Bad Gateway", null, 0, null, ct);
            return;
        }

        await WriteResponseHeadAsync(
            stream,
            probe.Value.SupportsRange ? 206 : 200,
            probe.Value.SupportsRange ? "Partial Content" : "OK",
            GetContentType(registration),
            probe.Value.Length,
            probe.Value.SupportsRange ? string.Create(CultureInfo.InvariantCulture, $"bytes 0-{Math.Max(0, probe.Value.Length - 1)}/{probe.Value.Length}") : null,
            ct);
    }

    private async Task ServeGetAsync(NetworkStream stream, RequestHead head, MediaProxyRegistration registration, CancellationToken ct)
    {
        var probe = await EnsureProbeAsync(registration, ct);
        if (probe is null)
        {
            await WriteResponseHeadAsync(stream, 502, "Bad Gateway", null, 0, null, ct);
            return;
        }

        var (total, supportsRange) = probe.Value;
        if (!supportsRange)
        {
            // 上游不支持 Range：整段透传（不缓存），语义上等价于把原地址交给播放器.
            await ServeWholeAsync(stream, registration, total, ct);
            return;
        }

        var parse = MediaByteRanges.TryParse(head.GetHeader("Range"), total, out var range);
        if (parse == MediaRangeParseResult.Unsatisfiable)
        {
            await WriteResponseHeadAsync(stream, 416, "Range Not Satisfiable", null, 0, string.Create(CultureInfo.InvariantCulture, $"bytes */{total}"), ct);
            return;
        }

        if (range.IsEmpty)
        {
            // 没带 Range（或无解的多段 Range）：整段 200，这是 RFC 7233 允许的行为.
            range = MediaByteRange.FromBounds(0, total);
            if (total == 0)
            {
                await WriteResponseHeadAsync(stream, 200, "OK", GetContentType(registration), 0, null, ct);
                return;
            }
        }
        else
        {
            Interlocked.Increment(ref _rangeRequestCount);
        }

        var status = range.Length == total && range.Start == 0 ? 200 : 206;
        var contentRange = status == 206
            ? string.Create(CultureInfo.InvariantCulture, $"bytes {range.Start}-{range.EndInclusive}/{total}")
            : null;
        await WriteResponseHeadAsync(stream, status, status == 206 ? "Partial Content" : "OK", GetContentType(registration), range.Length, contentRange, ct);
        await CopyRangeAsync(stream, registration, range, ct);
    }

    private async Task ServeWholeAsync(NetworkStream stream, MediaProxyRegistration registration, long total, CancellationToken ct)
    {
        await WriteResponseHeadAsync(stream, 200, "OK", GetContentType(registration), total, null, ct);
        using var request = CreateUpstreamRequest(registration, null);
        using var timeout = CreateUpstreamTimeout(ct);
        using var response = await _upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        Interlocked.Increment(ref _upstreamRequests);
        if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
        {
            LogMessage(MediaProxyLogLevel.Warning, "整段透传上游状态异常：" + (int)response.StatusCode);
            return;
        }

        await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);

        // t142 A/B（64MB 回环，三次取中位）：手写 64KB ArrayPool 循环 453ms、System.IO.Pipelines
        // （Pipe + 逐段写 socket）1526ms、Stream.CopyToAsync 16.8ms —— BCL 的池化复制路径最快，
        // Pipelines 在这里反而多一次缓冲拷贝，不采用。用 CopyToAsync 并保留 _upstreamBytes 统计.
        var counting = new CountingWriteStream(stream, written => Interlocked.Add(ref _upstreamBytes, written));
        await body.CopyToAsync(counting, 64 * 1024, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 只写的计数包装流：把每次写入的字节数回调出去（透传路径用 CopyToAsync 后仍能统计 _upstreamBytes）.
    /// </summary>
    private sealed class CountingWriteStream(Stream inner, Action<int> onWritten) : Stream
    {
        /// <inheritdoc/>
        public override bool CanRead => false;

        /// <inheritdoc/>
        public override bool CanSeek => false;

        /// <inheritdoc/>
        public override bool CanWrite => true;

        /// <inheritdoc/>
        public override long Length => throw new NotSupportedException();

        /// <inheritdoc/>
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <inheritdoc/>
        public override void Flush() => inner.Flush();

        /// <inheritdoc/>
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        /// <inheritdoc/>
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            onWritten(count);
        }

        /// <inheritdoc/>
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            onWritten(buffer.Length);
        }

        /// <inheritdoc/>
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            onWritten(count);
            return inner.WriteAsync(buffer, offset, count, cancellationToken);
        }

        /// <inheritdoc/>
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onWritten(buffer.Length);
            return inner.WriteAsync(buffer, cancellationToken);
        }
    }

    private async Task CopyRangeAsync(NetworkStream stream, MediaProxyRegistration registration, MediaByteRange range, CancellationToken ct)
    {
        var blockSize = _cache.BlockSize;
        var position = range.Start;
        while (position < range.EndExclusive)
        {
            var blockIndex = (int)(position / blockSize);
            var offsetInBlock = (int)(position % blockSize);

            // 采样：把「等上游出块」和「写进播放器 socket」分开计时。
            // 只有分开，才能区分「CDN 慢」与「播放器不读」（下游背压）——这两类慢的处置完全不同.
            var waitStarted = Stopwatch.GetTimestamp();
            var (block, fromCache) = await GetBlockAsync(registration, blockIndex, ct);
            var upstreamWait = Stopwatch.GetElapsedTime(waitStarted);
            if (block is null)
            {
                // 拿不到就断开：让播放器自己重试（mpv 对断流会重连），不在这里编造数据.
                LogMessage(MediaProxyLogLevel.Warning, $"上游取块失败，断开连接（block={blockIndex}）");
                return;
            }

            var take = (int)Math.Min((long)block.Length - offsetInBlock, range.EndExclusive - position);
            if (take <= 0)
            {
                return;
            }

            var writeStarted = Stopwatch.GetTimestamp();
            await stream.WriteAsync(block.AsMemory(offsetInBlock, take), ct);
            var writeDuration = Stopwatch.GetElapsedTime(writeStarted);

            registration.Throughput.RecordBlock(take, fromCache, upstreamWait, writeDuration);
            if (!fromCache && registration.Throughput.TryBeginReport())
            {
                ReportThroughput(registration);
            }

            position += take;
        }

        await stream.FlushAsync(ct);
    }

    /// <summary>
    /// 每取若干块核一次采样结论，只在「刚变成上游受限」时记一条，不刷屏.
    /// </summary>
    private void ReportThroughput(MediaProxyRegistration registration)
    {
        var snapshot = registration.Throughput.Snapshot();
        if (snapshot.Segments == 0)
        {
            return;
        }

        var transitioned = registration.Throughput.NoteNetworkLimitedTransition(snapshot);
        LogMessage(
            transitioned ? MediaProxyLogLevel.Information : MediaProxyLogLevel.Debug,
            string.Create(CultureInfo.InvariantCulture, $"传输采样（{registration.Id[..6]}）：{snapshot}"));
    }

    /// <summary>
    /// 取一个完整的块：内存命中直接给；否则走「同一块只下一次 flight」.
    /// <para>
    /// <paramref name="ct"/> 是请求方（播放器）的取消令牌：它一取消，这个等待者立刻退出，
    /// 而且如果它是这条 flight 的最后一个等待者，上游下载会被一起取消 —— 半截块不会被写进缓存，
    /// 下一次同一 range 的请求会重新开一条 flight 重新拉.
    /// </para>
    /// </summary>
    /// <returns>块数据（拿不到为 null）与「是否来自本地缓存」.</returns>
    private async Task<(byte[]? Block, bool FromCache)> GetBlockAsync(MediaProxyRegistration registration, int blockIndex, CancellationToken ct)
    {
        if (registration.Lease.TryGetBlock(blockIndex, out var cached))
        {
            registration.Lease.MarkServedFromCache(cached.Length);
            return (cached, true);
        }

        var key = string.Concat(registration.Id, "#", blockIndex.ToString(CultureInfo.InvariantCulture));
        var flight = JoinFlight(key, registration, blockIndex);
        try
        {
            return (await flight.Task.WaitAsync(ct), false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogMessage(MediaProxyLogLevel.Warning, "取块异常：" + ex.GetType().Name);
            return (null, false);
        }
        finally
        {
            var canceled = flight.Leave();
            // flight 结束（取消或完成）就从表里摘掉：摘掉后同 range 的新请求会重新开一条，
            // 不会挂到一条已经作废的 flight 上.
            if (canceled || flight.Task.IsCompleted)
            {
                RemoveFlight(key, flight);
            }

            if (canceled)
            {
                LogMessage(
                    MediaProxyLogLevel.Debug,
                    string.Create(CultureInfo.InvariantCulture, $"请求方已取消，断开在飞的上游下载（block={blockIndex}，不写缓存）"));
            }
        }
    }

    /// <summary>
    /// 加入（或新开）一条块下载 flight；撞上一条正在收尾（已取消）的 flight 时摘掉它重开.
    /// </summary>
    private BlockFlight JoinFlight(string key, MediaProxyRegistration registration, int blockIndex)
    {
        while (true)
        {
            var flight = _blockFlights.GetOrAdd(
                key,
                _ => new BlockFlight(flightToken => FetchBlockAsync(registration, blockIndex, flightToken), ProxyToken));
            if (flight.TryJoin())
            {
                return flight;
            }

            RemoveFlight(key, flight);
        }
    }

    /// <summary>
    /// 只摘掉「表里这条 key 上正好是这个实例」的 flight，别误删后来新开的.
    /// </summary>
    private void RemoveFlight(string key, BlockFlight flight)
        => ((ICollection<KeyValuePair<string, BlockFlight>>)_blockFlights).Remove(new KeyValuePair<string, BlockFlight>(key, flight));

    private async Task<byte[]?> FetchBlockAsync(MediaProxyRegistration registration, int blockIndex, CancellationToken ct)
    {
        if (registration.Length is not { } total)
        {
            return null;
        }

        var blockSize = _cache.BlockSize;
        var blockStart = (long)blockIndex * blockSize;
        if (blockStart >= total)
        {
            return null;
        }

        var blockLength = (int)Math.Min(blockSize, total - blockStart);
        var rented = await DownloadRangeAsync(registration, blockStart, blockLength, ct);
        if (rented is null)
        {
            return null;
        }

        try
        {
            // 取消与写入之间不能再有窗口：请求方已经走了就不许把数据写进缓存.
            ct.ThrowIfCancellationRequested();

            var span = rented.AsSpan(0, blockLength);
            // 写缓存可能因为超预算失败；失败也照常返回数据，只是这次不缓存.
            var written = registration.Lease.TryWriteBlock(blockIndex, span);
            registration.Lease.MarkFetchedFromUpstream(blockLength);
            if (written && registration.Lease.TryGetBlock(blockIndex, out var cached) && cached.Length == blockLength)
            {
                return cached;
            }

            return span.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async Task<byte[]?> DownloadRangeAsync(MediaProxyRegistration registration, long start, int length, CancellationToken ct)
    {
        var rangeValue = string.Create(CultureInfo.InvariantCulture, $"bytes={start}-{start + length - 1}");
        var recovery = new MediaUpstreamRecoveryState(_options.Recovery);
        while (true)
        {
            if (recovery.Attempts > 0)
            {
                // 只有「原地重试」这一段才退避；换地址 / 续期之后立刻再打，
                // 别把恢复时间浪费在等待上（播放器那边正在等这一块）.
                var delay = recovery.NextDelay();
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct);
                }
            }

            recovery.NoteAttempt();
            var failure = MediaUpstreamFailureKind.None;
            try
            {
                using var request = CreateUpstreamRequest(registration, rangeValue);
                using var timeout = CreateUpstreamTimeout(ct);
                Interlocked.Increment(ref _upstreamRequests);
                using var response = await _upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (IsRetryable(response.StatusCode))
                {
                    failure = MediaUpstreamFailureKind.Retryable;
                    LogMessage(
                        MediaProxyLogLevel.Warning,
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"上游 {(int)response.StatusCode}（{MediaUrlFingerprint.Describe(registration.Source.Url)}），按恢复策略处置"));
                }
                else if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var payload = await ReadExactAsync(response, length, timeout.Token);
                    if (payload is not null)
                    {
                        Interlocked.Add(ref _upstreamBytes, length);
                        registration.NoteUpstreamRecovered(recovery);
                    }

                    return payload;
                }
                else if (response.StatusCode == HttpStatusCode.OK)
                {
                    // 上游忽略了 Range：如果请求的就是文件开头，可以读前 length 字节；否则不能用.
                    if (start == 0)
                    {
                        var payload = await ReadExactAsync(response, length, timeout.Token);
                        if (payload is not null)
                        {
                            Interlocked.Add(ref _upstreamBytes, length);
                            registration.NoteUpstreamRecovered(recovery);
                        }

                        return payload;
                    }

                    // 忽略 Range 又不在开头 = 这块字节拿不到：这是确定性错误，换地址也没用（§5.4 不伪造）.
                    LogMessage(MediaProxyLogLevel.Warning, "上游忽略了 Range 请求，放弃该块");
                    return null;
                }
                else
                {
                    LogMessage(MediaProxyLogLevel.Warning, "上游返回非预期状态：" + (int)response.StatusCode);
                    return null;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // 单次上游超时：算一次短时故障，按恢复策略处置.
                failure = MediaUpstreamFailureKind.Transient;
                LogMessage(MediaProxyLogLevel.Warning, "上游请求超时");
            }
            catch (HttpRequestException ex)
            {
                failure = MediaUpstreamFailureKind.Transient;
                LogMessage(MediaProxyLogLevel.Warning, "上游请求失败：" + ex.HttpRequestError);
            }
            catch (IOException ex)
            {
                failure = MediaUpstreamFailureKind.Transient;
                LogMessage(MediaProxyLogLevel.Warning, "上游读取中断：" + ex.GetType().Name);
            }

            if (failure == MediaUpstreamFailureKind.None)
            {
                return null;
            }

            // 失败只记在这条轨道自己的登记上（视频/音频各一条），跨轨判定在这里不可能发生.
            registration.NoteUpstreamFailure(failure);

            var action = recovery.NoteFailure(
                failure,
                registration.Source.Address,
                HasSameEntityAlternate(registration),
                registration.Source.RefreshAddressAsync is not null);

            switch (action)
            {
                case MediaUpstreamRecoveryAction.RetrySameAddress:
                    Interlocked.Increment(ref _upstreamRetries);
                    continue;
                case MediaUpstreamRecoveryAction.RotateAddress:
                    if (!TryRotateAddress(registration))
                    {
                        LogMessage(MediaProxyLogLevel.Warning, $"没有可用的同实体备用地址，放弃该块（{recovery}）");
                        return null;
                    }

                    continue;
                case MediaUpstreamRecoveryAction.RefreshAddress:
                    if (!await TryRefreshAddressAsync(registration, ct))
                    {
                        LogMessage(MediaProxyLogLevel.Warning, $"续期没有拿到可用地址，放弃该块（{recovery}）");
                        return null;
                    }

                    continue;
                default:
                    LogMessage(MediaProxyLogLevel.Warning, $"上游恢复已用尽（{recovery}），放弃该块");
                    return null;
            }
        }
    }

    /// <summary>
    /// 判断这条登记有没有「同一媒体实体」的备用地址可换（只比路径，见 <see cref="MediaUpstreamAddress.IsSameEntityAs"/>）.
    /// </summary>
    private static bool HasSameEntityAlternate(MediaProxyRegistration registration)
    {
        var candidates = registration.Source.BackupUrls;
        if (candidates is null || candidates.Count == 0)
        {
            return false;
        }

        var current = registration.Source.Address;
        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)
                || string.Equals(candidate, current.Url, StringComparison.Ordinal))
            {
                continue;
            }

            var parsedCandidate = new MediaUpstreamAddress(candidate);
            if (parsedCandidate.IsSameEntityAs(current) && !IsStaleCandidate(parsedCandidate, current))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 换成同一实体的备用地址（换节点/换镜像）。缓存按内容身份走，所以换地址不丢缓存.
    /// </summary>
    private bool TryRotateAddress(MediaProxyRegistration registration)
    {
        var candidates = registration.Source.BackupUrls;
        if (candidates is null || candidates.Count == 0)
        {
            return false;
        }

        var current = registration.Source.Address;
        for (var i = 0; i < candidates.Count; i++)
        {
            var index = (registration.AlternateCursor + i) % candidates.Count;
            var candidate = candidates[index];
            if (string.IsNullOrWhiteSpace(candidate)
                || string.Equals(candidate, current.Url, StringComparison.Ordinal))
            {
                continue;
            }

            var parsedCandidate = new MediaUpstreamAddress(candidate);
            if (!parsedCandidate.IsSameEntityAs(current))
            {
                // 路径不同就不是同一份字节：拒绝拼接，继续看下一个候选.
                LogMessage(MediaProxyLogLevel.Warning, "备用地址与当前地址不是同一媒体实体（路径不同），拒绝使用");
                continue;
            }

            if (IsStaleCandidate(parsedCandidate, current))
            {
                continue;
            }

            if (!current.TryReplace(candidate))
            {
                continue;
            }

            registration.AlternateCursor = (index + 1) % candidates.Count;
            registration.NoteAddressRotation();
            LogMessage(MediaProxyLogLevel.Information, $"上游换地址：{current.ToDiagnosticString()}");
            return true;
        }

        return false;
    }

    /// <summary>
    /// 续期：让上层重新要一个同实体的地址（签名到期时的正解）。
    /// 没有续期能力、续期失败、或拿回来的不是同一实体，都按失败处置 —— 不硬凑.
    /// </summary>
    private async Task<bool> TryRefreshAddressAsync(MediaProxyRegistration registration, CancellationToken ct)
    {
        var refresh = registration.Source.RefreshAddressAsync;
        if (refresh is null)
        {
            return false;
        }

        string? url;
        try
        {
            url = await refresh(ct).WaitAsync(_options.UpstreamTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            LogMessage(MediaProxyLogLevel.Warning, "地址续期超时");
            return false;
        }
        catch (Exception ex)
        {
            LogMessage(MediaProxyLogLevel.Warning, "地址续期失败：" + ex.GetType().Name);
            return false;
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            LogMessage(MediaProxyLogLevel.Information, "地址续期没有拿到新地址（上层暂无续期能力）");
            return false;
        }

        if (!registration.Source.Address.TryReplace(url))
        {
            LogMessage(MediaProxyLogLevel.Warning, "续期返回的地址不是同一媒体实体（路径不同），拒绝使用");
            return false;
        }

        registration.AlternateCursor = 0;
        registration.NoteAddressRefresh();
        LogMessage(MediaProxyLogLevel.Information, $"上游地址已续期：{registration.Source.Address.ToDiagnosticString()}");
        return true;
    }

    private static bool IsStaleCandidate(MediaUpstreamAddress candidate, MediaUpstreamAddress current)
    {
        if (candidate.IsNearExpiry(TimeSpan.Zero))
        {
            return true;
        }

        return current.SignedDeadlineUnixSeconds is { } currentDeadline
            && candidate.SignedDeadlineUnixSeconds is { } candidateDeadline
            && candidateDeadline < currentDeadline;
    }

    private static bool IsRetryable(HttpStatusCode status)
        => status is HttpStatusCode.Forbidden or HttpStatusCode.PreconditionFailed or (HttpStatusCode)429;

    private static async Task<byte[]?> ReadExactAsync(HttpResponseMessage response, int length, CancellationToken ct)
    {
        if (length <= 0)
        {
            return Array.Empty<byte>();
        }

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        var succeed = false;
        try
        {
            var filled = 0;
            while (filled < length)
            {
                var read = await body.ReadAsync(buffer.AsMemory(filled, length - filled), ct);
                if (read <= 0)
                {
                    break;
                }

                filled += read;
            }

            if (filled != length)
            {
                return null;
            }

            succeed = true;
            return buffer;
        }
        finally
        {
            if (!succeed)
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private HttpRequestMessage CreateUpstreamRequest(MediaProxyRegistration registration, string? rangeValue)
    {
        var source = registration.Source;
        var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
        if (rangeValue is not null)
        {
            request.Headers.TryAddWithoutValidation("Range", rangeValue);
        }

        if (!string.IsNullOrEmpty(source.UserAgent))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", source.UserAgent);
        }

        if (!string.IsNullOrEmpty(source.Referer) && !registration.SuppressReferer)
        {
            request.Headers.TryAddWithoutValidation("Referer", source.Referer);
        }

        if (!string.IsNullOrEmpty(source.Cookie) && !registration.SuppressCookie)
        {
            request.Headers.TryAddWithoutValidation("Cookie", source.Cookie);
        }

        return request;
    }

    private CancellationTokenSource CreateUpstreamTimeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(_options.UpstreamTimeout);
        return cts;
    }

    /// <summary>
    /// 探测总长度与上游是否支持 Range；同一登记只探一次.
    /// </summary>
    private async Task<(long Length, bool SupportsRange)?> EnsureProbeAsync(MediaProxyRegistration registration, CancellationToken ct)
    {
        Task<bool> task;
        lock (registration.ProbeGate)
        {
            task = registration.ProbeTask ??= ProbeAsync(registration);
        }

        bool ok;
        try
        {
            ok = await task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            ok = false;
        }

        if (!ok || registration.Length is not { } length)
        {
            // 失败不保留探测结论，否则一次瞬时失败会让这条登记永远 502；
            // 下一个请求重新探测即可.
            lock (registration.ProbeGate)
            {
                if (registration.ProbeTask is { IsCompleted: true })
                {
                    registration.ProbeTask = null;
                }
            }

            return null;
        }

        return (length, registration.SupportsRange);
    }

    private async Task<bool> ProbeAsync(MediaProxyRegistration registration)
    {
        if (registration.Length is not null)
        {
            return true;
        }

        // 探测本身也要扛得住偶发 403/429：否则一次瞬时失败就会让整条播放链回落到原地址.
        var maxAttempts = Math.Max(0, _options.MaxUpstreamRetries) + 1;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (attempt > 0)
            {
                Interlocked.Increment(ref _upstreamRetries);
                await Task.Delay(TimeSpan.FromMilliseconds(200 * (1 << (attempt - 1))), ProxyToken);
            }

            var result = await ProbeOnceAsync(registration);
            if (result is { } value)
            {
                return value;
            }
        }

        return false;
    }

    /// <summary>
    /// 上游 403 时换请求头试一次：先去掉 Cookie，再连 Referer 一起去掉。
    /// 找到能用的组合就记到登记上，后续块下载沿用同一套头，避免每块都撞 403。
    /// </summary>
    /// <param name="registration">登记.</param>
    /// <param name="firstStatus">第一次失败的状态码.</param>
    /// <returns>探测结果；都不通返回 <see langword="null"/>（交给外层重试）.</returns>
    private async Task<bool?> DiagnoseHeaderVariantAsync(MediaProxyRegistration registration, int firstStatus)
    {
        var host = TryGetHost(registration.Source.Url);

        for (var variant = 0; variant < 4; variant++)
        {
            if (variant == 0)
            {
                registration.SuppressCookie = true;
            }
            else if (variant == 1)
            {
                registration.SuppressReferer = true;
            }

            // 第 3、4 轮换 Range 形状：有的 CDN 边沿对 bytes=0-0（1 字节）判异常，对 1KiB 探测放行.
            var range = variant switch
            {
                2 => "bytes=0-1023",
                3 => null,
                _ => "bytes=0-0",
            };

            try
            {
                using var request = CreateUpstreamRequest(registration, range);
                using var timeout = CreateUpstreamTimeout(ProxyToken);

                // 诊断换头也是一次「打上游的重试」，但它不是退避重试：两条路分开计数，
                // 才能看出这次 403 是被换头救回来的，还是被退避救回来的。
                Interlocked.Increment(ref _upstreamDiagnoseAttempts);
                Interlocked.Increment(ref _upstreamRequests);
                using var response = await _upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                var status = (int)response.StatusCode;
                if (status is 200 or 206 or 416)
                {
                    var label = variant switch
                    {
                        0 => "去掉 Cookie",
                        1 => "去掉 Cookie 与 Referer",
                        2 => "改用 bytes=0-1023 探测",
                        _ => "不带 Range 探测",
                    };
                    LogMessage(
                        MediaProxyLogLevel.Information,
                        string.Create(CultureInfo.InvariantCulture, $"探测 {firstStatus} 后改为{label}即可用（{host}），后续沿用这套请求头"));
                    return await ApplyProbeResponseAsync(registration, response, status);
                }

                LogMessage(
                    MediaProxyLogLevel.Information,
                    string.Create(CultureInfo.InvariantCulture, $"探测换头重试：{host} 仍返回 {status}（{MediaUrlFingerprint.Describe(registration.Source.Url)}）"));
            }
            catch (Exception ex)
            {
                LogMessage(MediaProxyLogLevel.Warning, "探测换头重试异常：" + ex.GetType().Name);
            }
        }

        return null;
    }

    private static string TryGetHost(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "?";

    private async Task<bool?> ApplyProbeResponseAsync(MediaProxyRegistration registration, HttpResponseMessage response, int status)
    {
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            var rangeHeader = response.Content.Headers.ContentRange;
            if (rangeHeader is { Length: { } total })
            {
                registration.Lease.Length = total;
                registration.SupportsRange = true;
                return true;
            }

            return false;
        }

        if (response.StatusCode == (HttpStatusCode)416)
        {
            registration.Lease.Length = 0;
            registration.SupportsRange = true;
            return true;
        }

        if (response.StatusCode == HttpStatusCode.OK)
        {
            if (response.Content.Headers.ContentLength is { } value && value >= 0)
            {
                registration.Lease.Length = value;
                registration.SupportsRange = false;
                LogMessage(MediaProxyLogLevel.Information, "上游不支持 Range，降级为整段透传");
                return true;
            }
        }

        LogMessage(MediaProxyLogLevel.Warning, string.Create(CultureInfo.InvariantCulture, $"长度探测失败，上游状态：{status}"));
        return false;
    }

    /// <summary>
    /// 接管前先探一次上游能不能真取到数据.
    /// <para>
    /// 为什么需要：代理只要登记成功就会把播放地址换成 <c>http://127.0.0.1:port/m/...</c>，
    /// 而上游能不能连是另一回事。上游连不上时，请求路径会走 502（见 <c>ServeGetAsync</c>），
    /// mpv 只看到「HTTP error 502 / Failed to open」就直接放弃，用户侧表现是
    /// **点开视频转两下就报错**。改造前这条 502 只能事后从日志里看到，
    /// 现在调用方可以先用本方法探一次，失败就回退直连地址，别把 502 丢给 mpv.
    /// </para>
    /// <para>
    /// 返回值语义：<c>true</c> 只代表「这一次探测拿到了可用响应」（206/200/416），
    /// <c>false</c> 表示上游此刻不可用或探测超时——两种情况调用方都应当回退直连。
    /// </para>
    /// </summary>
    /// <param name="registration">已登记的媒体源.</param>
    /// <param name="ct">取消令牌（探测自身另有超时，这里只用于提前中止）.</param>
    /// <returns>上游是否可用.</returns>
    public async Task<bool> CanServeUpstreamAsync(MediaProxyRegistration registration, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (ct.IsCancellationRequested)
        {
            return false;
        }

        try
        {
            var result = await ProbeOnceAsync(registration).ConfigureAwait(false);
            return result == true;
        }
        catch (Exception ex)
        {
            LogMessage(MediaProxyLogLevel.Warning, "接管前探测异常：" + ex.GetType().Name);
            return false;
        }
    }

    private async Task<bool?> ProbeOnceAsync(MediaProxyRegistration registration)
    {
        try
        {
            using var request = CreateUpstreamRequest(registration, "bytes=0-0");
            using var timeout = CreateUpstreamTimeout(ProxyToken);
            Interlocked.Increment(ref _upstreamRequests);
            using var response = await _upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (IsRetryable(response.StatusCode))
            {
                var status = (int)response.StatusCode;
                LogMessage(MediaProxyLogLevel.Warning, string.Create(CultureInfo.InvariantCulture, $"探测遇到上游 {status}，将退避重试（{MediaUrlFingerprint.Describe(registration.Source.Url)}）"));

                // B 站 CDN 对请求头挑食：常见的是「带 Cookie 被拒」或「要 www 域名的 Referer」。
                // 与其空转重试，不如换一次请求头试出来，并把结论记到登记上（后续块下载沿用）.
                if (!registration.HeaderDiagnosed)
                {
                    registration.HeaderDiagnosed = true;
                    return await DiagnoseHeaderVariantAsync(registration, status);
                }

                return null;
            }

            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                var rangeHeader = response.Content.Headers.ContentRange;
                if (rangeHeader is { Length: { } total })
                {
                    registration.Lease.Length = total;
                    registration.SupportsRange = true;
                    return true;
                }

                return false;
            }

            if (response.StatusCode == (HttpStatusCode)416)
            {
                registration.Lease.Length = 0;
                registration.SupportsRange = true;
                return true;
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var total = response.Content.Headers.ContentLength;
                if (total is { } value && value >= 0)
                {
                    registration.Lease.Length = value;
                    registration.SupportsRange = false;
                    LogMessage(MediaProxyLogLevel.Information, "上游不支持 Range，降级为整段透传");
                    return true;
                }
            }

            LogMessage(MediaProxyLogLevel.Warning, "长度探测失败，上游状态：" + (int)response.StatusCode);
            return false;
        }
        catch (OperationCanceledException) when (ProxyToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            LogMessage(MediaProxyLogLevel.Warning, "长度探测超时");
            return null;
        }
        catch (Exception ex)
        {
            LogMessage(MediaProxyLogLevel.Warning, "长度探测异常：" + ex.GetType().Name);
            return null;
        }
    }

    private static readonly ConcurrentBag<StringBuilder> HeadBuilderPool = new();

    private static string GetContentType(MediaProxyRegistration registration)
        => string.IsNullOrEmpty(registration.Identity.MimeType) ? "application/octet-stream" : registration.Identity.MimeType;

    private async Task WriteResponseHeadAsync(
        NetworkStream stream,
        int status,
        string reason,
        string? contentType,
        long? contentLength,
        string? contentRange,
        CancellationToken ct)
    {
        var builder = HeadBuilderPool.TryTake(out var pooled) ? pooled : new StringBuilder(256);
        builder.Clear();
        builder.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
        builder.Append("Server: BiliCopilot-MediaProxy\r\n");
        builder.Append("Accept-Ranges: bytes\r\n");
        builder.Append("Cache-Control: no-store\r\n");
        builder.Append("Connection: close\r\n");
        if (contentType is not null)
        {
            builder.Append("Content-Type: ").Append(contentType).Append("\r\n");
        }

        if (contentRange is not null)
        {
            builder.Append("Content-Range: ").Append(contentRange).Append("\r\n");
        }

        if (contentLength is { } length)
        {
            builder.Append("Content-Length: ").Append(length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        builder.Append("\r\n");
        var bytes = Encoding.ASCII.GetBytes(builder.ToString());
        await stream.WriteAsync(bytes, ct);
        await stream.FlushAsync(ct);
        if (builder.Capacity <= 1024)
        {
            builder.Clear();
            HeadBuilderPool.Add(builder);
        }
    }

    private static async Task<RequestHead?> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        var filled = 0;
        try
        {
            while (filled <= MaxHeaderBytes)
            {
                if (filled == buffer.Length)
                {
                    if (filled >= MaxHeaderBytes)
                    {
                        return null;
                    }

                    var grown = ArrayPool<byte>.Shared.Rent(Math.Min(buffer.Length * 2, MaxHeaderBytes + 1));
                    buffer.AsSpan(0, filled).CopyTo(grown);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = grown;
                }

                var maxRead = Math.Min(buffer.Length - filled, MaxHeaderBytes + 1 - filled);
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(filled, maxRead), ct);
                }
                catch (IOException)
                {
                    return null;
                }

                if (read <= 0)
                {
                    return null;
                }

                filled += read;
                var span = buffer.AsSpan(0, filled);
                var end = FindHeaderEnd(span);
                if (end >= 0)
                {
                    return ParseRequestHead(span, end);
                }
            }

            return null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data)
        // t156 A/B：List 索引器逐字节扫（每读一块重扫）170.3ms vs span.IndexOf(SIMD) 44.3ms（×3.84，0 分配）.
        => data.IndexOf("\r\n\r\n"u8);

    private static RequestHead? ParseRequestHead(ReadOnlySpan<byte> span, int headerEnd)
    {
        // 每来一个 HTTP 请求都会走这里（Range 代理最热的路径之一）：原来
        // List<byte>(1024) 逐字节 Add 再转 span，每次请求额外分配 1,080 B；
        // 现在直接从 ArrayPool<byte> 接收缓冲切片做 ASCII 解码与 ReadOnlySpan<char> 切分.
        var text = Encoding.ASCII.GetString(span[..Math.Min(headerEnd, span.Length)]);
        var chars = text.AsSpan();
        if (chars.IsEmpty)
        {
            return null;
        }

        var lineEnd = chars.IndexOf('\n');
        var requestLine = (lineEnd < 0 ? chars : chars[..lineEnd]).TrimEnd('\r');
        var firstSpace = requestLine.IndexOf(' ');
        if (firstSpace <= 0)
        {
            return null;
        }

        var method = requestLine[..firstSpace].ToString();
        var rest = requestLine[(firstSpace + 1)..].TrimStart(' ');
        if (rest.IsEmpty)
        {
            return null;
        }

        var secondSpace = rest.IndexOf(' ');
        var target = (secondSpace < 0 ? rest : rest[..secondSpace]).ToString();
        var version = secondSpace < 0 ? "HTTP/1.1" : rest[(secondSpace + 1)..].TrimStart(' ').ToString();
        if (version.Length == 0)
        {
            version = "HTTP/1.1";
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var cursor = lineEnd < 0 ? chars.Length : lineEnd + 1;
        while (cursor < chars.Length)
        {
            var next = chars[cursor..].IndexOf('\n');
            var lineSpan = (next < 0 ? chars[cursor..] : chars[cursor..(cursor + next)]).TrimEnd('\r');
            cursor = next < 0 ? chars.Length : cursor + next + 1;
            if (lineSpan.IsEmpty)
            {
                continue;
            }

            var colon = lineSpan.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            headers[lineSpan[..colon].Trim().ToString()] = lineSpan[(colon + 1)..].Trim().ToString();
        }

        return new RequestHead(method, target, version, headers);
    }

    /// <summary>
    /// 一个块的在飞下载：多个请求共享同一条 flight；最后一个等待者离开时取消上游下载
    /// （取消后不写缓存，下一次同一 range 的请求会重开一条 flight 重新拉）.
    /// </summary>
    private sealed class BlockFlight
    {
        private readonly CancellationTokenSource _cts;
        private readonly Lock _gate = new();

        private int _waiters;
        private bool _closed;

        public BlockFlight(Func<CancellationToken, Task<byte[]?>> body, CancellationToken proxyToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(proxyToken);
            Task = body(_cts.Token);
        }

        public Task<byte[]?> Task { get; }

        /// <summary>
        /// 加一个等待者；这条 flight 已经在收尾（被取消）时返回 false，调用方应重开一条.
        /// </summary>
        public bool TryJoin()
        {
            lock (_gate)
            {
                if (_closed)
                {
                    return false;
                }

                _waiters++;
                return true;
            }
        }

        /// <summary>
        /// 一个等待者离开；返回 true 表示它是最后一个走的，并且上游下载因此被取消.
        /// </summary>
        public bool Leave()
        {
            lock (_gate)
            {
                if (_waiters > 0)
                {
                    _waiters--;
                }

                // 还有人等、已经收尾、或者已经跑完（成功失败都算）→ 都不用取消.
                if (_waiters > 0 || _closed || Task.IsCompleted)
                {
                    return false;
                }

                _closed = true;
            }

            Cancel();
            return true;
        }

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>
    /// 一次请求的头（只取代理需要的部分）.
    /// </summary>
    private sealed class RequestHead(string method, string target, string version, Dictionary<string, string> headers)
    {
        public string Method { get; } = method;

        public string Target { get; } = target;

        public string Version { get; } = version;

        private Dictionary<string, string> Headers { get; } = headers;

        public string GetHeader(string name) => Headers.TryGetValue(name, out var value) ? value : string.Empty;
    }
}
