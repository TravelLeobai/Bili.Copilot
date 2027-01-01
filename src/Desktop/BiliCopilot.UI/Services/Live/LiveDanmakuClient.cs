// Copyright (c) Bili Copilot. All rights reserved.

using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace BiliCopilot.UI.Services.Live;

/// <summary>
/// B 站直播消息客户端.
/// 直接连 broadcastlv 弹幕服务器：认证包、心跳包、brotli 解压、逐包解析，
/// 参考 BiliLite 的 LiveMessage 实现，尽量保留原始字段以满足互动面板的展示需要.
/// </summary>
internal sealed class LiveDanmakuClient : IAsyncDisposable
{
    private const int HeaderLength = 16;
    private const int OperationHeartbeat = 2;
    private const int OperationHeartbeatReply = 3;
    private const int OperationMessage = 5;
    private const int OperationAuth = 7;
    private const int OperationAuthReply = 8;
    private const int MaxNestDepth = 8;

    private readonly HttpClient _httpClient = new(new SocketsHttpHandler()) { Timeout = TimeSpan.FromSeconds(15) };
    private int _loggedPackets;
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _heartbeatTask;

    /// <summary>
    /// 收到消息（cmd 与解析后的 JSON）.
    /// <para>
    /// <c>Data</c> 只在回调期间有效：回调返回后底层的 <see cref="JsonDocument"/> 就会被释放，
    /// 需要留存请自己在回调里 <c>Clone()</c>。这样每条消息不用再复制一整份 JSON 字节
    /// （密集直播间每收一条弹幕就是一次全量拷贝 + 一个数组分配）.
    /// </para>
    /// </summary>
    public event EventHandler<(string Command, JsonElement Data)>? MessageReceived;

    /// <summary>
    /// 批量结构化消息事件（走 Rust 原生批解析 / 池化零流解压路径）.
    /// </summary>
    public event EventHandler<IReadOnlyList<LiveInteractionItem>>? BatchParsed;

    /// <summary>
    /// 连接状态变化.
    /// </summary>
    public event EventHandler<string>? StateChanged;

    /// <summary>
    /// 心跳回复里的直播间人气值更新（op=3 的 4 字节大端数值）.
    /// </summary>
    public event EventHandler<int>? PopularityChanged;

    /// <summary>
    /// 当前是否已连接.
    /// </summary>
    public bool IsConnected => _socket is { State: WebSocketState.Open };

    /// <summary>
    /// 连接到直播间弹幕服务器.
    /// </summary>
    /// <param name="roomId">长房间号.</param>
    /// <param name="cookie">登录 Cookie（可为空，游客也能收弹幕）.</param>
    /// <param name="uid">当前用户 ID.</param>
    /// <param name="logger">日志.</param>
    public async Task ConnectAsync(string roomId, string cookie, long uid, ILogger? logger = null)
    {
        await StopAsync().ConfigureAwait(false);

        logger?.LogInformation("直播弹幕：开始连接房间 {Room}", roomId);
        var info = await GetDanmakuServerAsync(roomId, cookie, logger).ConfigureAwait(false);
        if (info is null)
        {
            StateChanged?.Invoke(this, "获取弹幕服务器失败");
            return;
        }

        var (token, host) = info.Value;
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", "https://live.bilibili.com");
        socket.Options.SetRequestHeader("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            socket.Options.SetRequestHeader("Cookie", cookie);
        }

        var uri = new Uri($"wss://{host}/sub");
        using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            await socket.ConnectAsync(uri, connectCts.Token).ConfigureAwait(false);
        }

        logger?.LogInformation("直播弹幕：已连上 {Host}", host);
        _socket = socket;

        // 裁剪下 JsonSerializer 不可用，手工拼接认证与发弹幕的 JSON.
        var authPayload = $"{{\"uid\":{uid},\"roomid\":{(long.TryParse(roomId, out var rid) ? rid : 0)},\"protover\":3,\"platform\":\"web\",\"type\":2,\"key\":\"{token}\"}}";
        await SendAsync(socket, OperationAuth, Encoding.UTF8.GetBytes(authPayload)).ConfigureAwait(false);

        _cts = new CancellationTokenSource();

        // 直接起 async 方法即可：两个循环上来就 await，不需要再包一层 Task.Run 跳线程池.
        _receiveTask = ReceiveLoopAsync(socket, _cts.Token, logger);
        _heartbeatTask = HeartbeatLoopAsync(socket, _cts.Token, logger);
        StateChanged?.Invoke(this, "弹幕已连接");
    }

    /// <summary>
    /// 发送弹幕（走直播间 WS 的 SEND_MSG 包）.
    /// </summary>
    public async Task<bool> SendDanmakuAsync(string roomId, string text)
    {
        if (_socket is not { State: WebSocketState.Open })
        {
            return false;
        }

        var payload = $"{{\"color\":16777215,\"fontsize\":25,\"mode\":1,\"msg\":\"{text.Replace("\\", "\\\\").Replace("\"", "\\\"")}\",\"rnd\":{DateTimeOffset.Now.ToUnixTimeSeconds()},\"roomid\":{(long.TryParse(roomId, out var rid) ? rid : 0)},\"biz\":0}}";
        await SendAsync(_socket, 5, Encoding.UTF8.GetBytes(payload)).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _httpClient.Dispose();
    }

    private async Task StopAsync()
    {
        try
        {
            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                _ = ex;
            }
        }
        catch (Exception ex)
        {
            _ = ex;
        }

        if (_socket is { State: WebSocketState.Open })
        {
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _ = ex;
            }
        }

        _socket?.Dispose();
        _socket = null;
        _cts?.Dispose();
        _cts = null;
        _receiveTask = null;
        _heartbeatTask = null;
    }

    private async Task<(string Token, string Host)?> GetDanmakuServerAsync(string roomId, string cookie, ILogger? logger)
    {
        try
        {
            // 2025-06 起该接口要求 buvid3 + WBI 签名，否则返回 -352.
            var buvid3 = await BiliWbiSigner.GetBuvid3Async(cookie, logger).ConfigureAwait(false);
            var query = await BiliWbiSigner.SignAsync(
                new Dictionary<string, string> { ["id"] = roomId },
                cookie,
                logger).ConfigureAwait(false);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"https://api.live.bilibili.com/xlive/web-room/v1/index/getDanmuInfo?{query}");
            request.Headers.TryAddWithoutValidation("Referer", $"https://live.bilibili.com/{roomId}");
            request.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            var cookieHeader = string.IsNullOrWhiteSpace(buvid3) ? cookie : $"{cookie}; buvid3={buvid3}";
            if (!string.IsNullOrWhiteSpace(cookieHeader))
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            }

            using var response = await _httpClient.SendAsync(request).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                logger?.LogWarning("获取弹幕服务器失败：HTTP {Status}", (int)response.StatusCode);
                return null;
            }

            logger?.LogInformation("弹幕服务器响应长度 {Length}", body.Length);
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("code", out var codeNode) && codeNode.TryGetInt32(out var code) && code != 0)
            {
                logger?.LogWarning("获取弹幕服务器失败：code={Code}", code);
                return null;
            }

            if (!document.RootElement.TryGetProperty("data", out var data))
            {
                return null;
            }

            var token = data.TryGetProperty("token", out var tokenNode) ? tokenNode.GetString() ?? string.Empty : string.Empty;
            logger?.LogInformation("直播弹幕：拿到 token，长度 {Length}", token.Length);
            var host = "broadcastlv.chat.bilibili.com";
            if (data.TryGetProperty("host_list", out var hosts)
                && hosts.ValueKind == JsonValueKind.Array
                && hosts.GetArrayLength() > 0
                && hosts[0].TryGetProperty("host", out var hostNode))
            {
                host = hostNode.GetString() ?? host;
            }

            return (token, host);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "获取直播弹幕服务器信息失败");
            return null;
        }
    }

    private async Task HeartbeatLoopAsync(ClientWebSocket socket, CancellationToken token, ILogger? logger)
    {
        try
        {
            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false);
                await SendAsync(socket, OperationHeartbeat, Encoding.UTF8.GetBytes("[object Object]")).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "直播心跳发送失败");
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken token, ILogger? logger)
    {
        // 接收缓冲从 ArrayPool 租用，避免每连接固定挂 64 KiB + 256 KiB（后者直进 LOH）。
        // 单帧消息（EndOfMessage=true 且未分片）直接零拷贝交给解析；
        // 只有真正跨分片时才懒租拼接缓冲并在完成后归还池中。
        var pool = ArrayPool<byte>.Shared;
        var buffer = pool.Rent(64 * 1024);
        byte[]? fragmented = null;
        var filled = 0;
        try
        {
            while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var result = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (filled == 0 && result.EndOfMessage)
                {
                    ProcessPackets(buffer.AsMemory(0, result.Count), logger);
                    continue;
                }

                if (fragmented is null)
                {
                    fragmented = pool.Rent(Math.Max(64 * 1024, result.Count));
                }
                else if (filled + result.Count > fragmented.Length)
                {
                    var grown = pool.Rent(Math.Max(fragmented.Length * 2, filled + result.Count));
                    fragmented.AsSpan(0, filled).CopyTo(grown);
                    pool.Return(fragmented);
                    fragmented = grown;
                }

                buffer.AsSpan(0, result.Count).CopyTo(fragmented.AsSpan(filled));
                filled += result.Count;
                if (!result.EndOfMessage)
                {
                    continue;
                }

                ProcessPackets(fragmented.AsMemory(0, filled), logger);
                filled = 0;
                pool.Return(fragmented);
                fragmented = null;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger?.LogDebug(ex, "直播弹幕接收结束");
            StateChanged?.Invoke(this, "弹幕连接断开");
        }
        finally
        {
            if (fragmented is not null)
            {
                pool.Return(fragmented);
            }

            pool.Return(buffer);
        }
    }

    internal void ProcessPackets(ReadOnlyMemory<byte> data, ILogger? logger = null)
    {
        if (BatchParsed is not null && MessageReceived is null)
        {
            ProcessPacketsBatch(data.Span, logger);
            return;
        }

        ParsePacketsIterative(data, logger);
    }

    internal void ProcessPacketsBatch(ReadOnlySpan<byte> data, ILogger? logger = null)
    {
        if (data.IsEmpty)
        {
            return;
        }

        var items = new List<LiveInteractionItem>(16);
        LiveMessageParser.TryParsePackets(data, items, out var sawAuthReply, out var popularity);

        if (sawAuthReply)
        {
            StateChanged?.Invoke(this, "弹幕认证成功");
        }

        if (popularity > 0)
        {
            PopularityChanged?.Invoke(this, popularity);
        }

        if (_loggedPackets < 12 && items.Count > 0)
        {
            for (var i = 0; i < items.Count && _loggedPackets < 12; i++)
            {
                _loggedPackets++;
                logger?.LogInformation("弹幕消息：{Cmd}", items[i].Command);
            }
        }

        if (items.Count > 0)
        {
            BatchParsed?.Invoke(this, items);
        }
    }

    private void ParsePacketsIterative(ReadOnlyMemory<byte> data, ILogger? logger)
    {
        // 非嵌套与单子帧场景不分配 Stack；仅当解压后外层仍有剩余兄弟包时才懒创建.
        Stack<(byte[]? OwnedBuffer, ReadOnlyMemory<byte> Buffer, int Offset, int Depth)>? stack = null;
        byte[]? currentOwned = null;
        var currentBuffer = data;
        var offset = 0;
        var depth = 0;
        var batchSink = BatchParsed is not null ? new List<LiveInteractionItem>(8) : null;
        var popularity = 0;

        try
        {
            while (true)
            {
                var descended = false;
                var span = currentBuffer.Span;
                while (offset + HeaderLength <= span.Length)
                {
                    var header = span.Slice(offset, HeaderLength);
                    var packetLength = BinaryPrimitives.ReadInt32BigEndian(header);
                    var headerLength = BinaryPrimitives.ReadUInt16BigEndian(header[4..]);
                    var protoVersion = BinaryPrimitives.ReadUInt16BigEndian(header[6..]);
                    var operation = BinaryPrimitives.ReadInt32BigEndian(header[8..]);
                    if (packetLength < HeaderLength
                        || headerLength < HeaderLength
                        || headerLength > packetLength
                        || offset + packetLength > span.Length)
                    {
                        break;
                    }

                    var bodyLength = packetLength - headerLength;
                    var bodyOffset = offset + headerLength;
                    var nextOffset = offset + packetLength;

                    if (_loggedPackets++ < 5)
                    {
                        logger?.LogInformation("弹幕包：op={Op} proto={Proto} len={Len}", operation, protoVersion, packetLength);
                    }

                    if (operation == OperationAuthReply)
                    {
                        StateChanged?.Invoke(this, "弹幕认证成功");
                        offset = nextOffset;
                        continue;
                    }

                    if (operation == OperationHeartbeatReply)
                    {
                        if (bodyLength >= 4)
                        {
                            popularity = BinaryPrimitives.ReadInt32BigEndian(span.Slice(bodyOffset, 4));
                        }

                        offset = nextOffset;
                        continue;
                    }

                    if (operation != OperationMessage)
                    {
                        offset = nextOffset;
                        continue;
                    }

                    if (protoVersion is 2 or 3)
                    {
                        if (depth >= MaxNestDepth)
                        {
                            offset = nextOffset;
                            continue;
                        }

                        try
                        {
                            byte[]? childBuf;
                            int childLen;
                            var ok = protoVersion == 3
                                ? LiveMessageParser.TryDecompressBrotliPooled(span.Slice(bodyOffset, bodyLength), out childBuf, out childLen)
                                : LiveMessageParser.TryDecompressZlibPooled(span.Slice(bodyOffset, bodyLength), out childBuf, out childLen);

                            if (ok && childBuf is not null && childLen > 0)
                            {
                                if (nextOffset + HeaderLength <= span.Length)
                                {
                                    stack ??= new Stack<(byte[]?, ReadOnlyMemory<byte>, int, int)>(4);
                                    stack.Push((currentOwned, currentBuffer, nextOffset, depth));
                                    currentOwned = null;
                                }

                                if (currentOwned is not null)
                                {
                                    ArrayPool<byte>.Shared.Return(currentOwned);
                                }

                                currentOwned = childBuf;
                                currentBuffer = childBuf.AsMemory(0, childLen);
                                offset = 0;
                                depth++;
                                descended = true;
                                break;
                            }

                            if (childBuf is not null)
                            {
                                ArrayPool<byte>.Shared.Return(childBuf);
                            }
                        }
                        catch (Exception ex)
                        {
                            logger?.LogDebug(ex, "直播弹幕解压失败");
                        }

                        offset = nextOffset;
                        continue;
                    }

                    try
                    {
                        using var document = JsonDocument.Parse(currentBuffer.Slice(bodyOffset, bodyLength));
                        var root = document.RootElement;
                        if (root.TryGetProperty("cmd", out var cmdNode))
                        {
                            var command = cmdNode.GetString() ?? string.Empty;
                            if (_loggedPackets < 12)
                            {
                                logger?.LogInformation("弹幕消息：{Cmd}", command);
                            }

                            MessageReceived?.Invoke(this, (command, root));
                            if (batchSink is not null)
                            {
                                var parsed = LiveMessageParser.Parse(command, root);
                                if (parsed is not null)
                                {
                                    batchSink.Add(parsed);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger?.LogDebug(ex, "直播弹幕 JSON 解析失败");
                    }

                    offset = nextOffset;
                }

                if (descended)
                {
                    continue;
                }

                if (currentOwned is not null)
                {
                    ArrayPool<byte>.Shared.Return(currentOwned);
                    currentOwned = null;
                }

                if (stack is null || stack.Count == 0)
                {
                    break;
                }

                (currentOwned, currentBuffer, offset, depth) = stack.Pop();
            }

            if (popularity > 0)
            {
                PopularityChanged?.Invoke(this, popularity);
            }

            if (batchSink is { Count: > 0 })
            {
                BatchParsed?.Invoke(this, batchSink);
            }
        }
        finally
        {
            if (currentOwned is not null)
            {
                ArrayPool<byte>.Shared.Return(currentOwned);
            }

            if (stack is not null)
            {
                while (stack.Count > 0)
                {
                    var (leftover, _, _, _) = stack.Pop();
                    if (leftover is not null)
                    {
                        ArrayPool<byte>.Shared.Return(leftover);
                    }
                }
            }
        }
    }

    private static async Task SendAsync(ClientWebSocket socket, int operation, byte[] body)
    {
        var packet = new byte[HeaderLength + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(0, 4), packet.Length);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), HeaderLength);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), 1);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8, 4), operation);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12, 4), 1);
        Buffer.BlockCopy(body, 0, packet, HeaderLength, body.Length);
        await socket.SendAsync(new ArraySegment<byte>(packet), WebSocketMessageType.Binary, true, CancellationToken.None).ConfigureAwait(false);
    }
}

