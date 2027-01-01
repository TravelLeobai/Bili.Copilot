# System.IO.Pipelines 审计与定向优化报告

- **环境**: `.NET 11.0.0`, Windows `10.0.29728`, `System.IO.Pipelines` 11.0.0.0（`net11.0` 共享框架内置，无额外 NuGet 依赖）
- **基准工程**: `C:\Users\黎翱白Leobai\.gemini\antigravity\brain\167be855-dba0-4951-9395-d0e3ed156c85\scratch\PipelinesBench\`（Release）
- **范围**: `MediaBufferProxy.cs`、`LiveDanmakuClient.cs`、`NativeLiveParser.cs`（只读评估）

## 结论摘要

1. **不在 `MediaBufferProxy` 上游流与块缓存路径引入 `System.IO.Pipelines.Pipe` / `PipeReader`**：实测 16 MiB 分块 DASH 传输（256 × 64 KiB 块，16 KiB 上游读）中，`Pipe` 与 `PipeReader.Create` 比现有 `ArrayPool<byte>` 循环慢 **21%–44%** 且多分配 **54–56 KiB**；整段透传中 `Pipe` 比现有 `Stream.CopyToAsync` 慢 **70%** 且分配高 **13.8×**。根本原因是 `MediaRangeCache.TryWriteBlock` 需要连续的 `ReadOnlySpan<byte>` 并拷贝进独立 `byte[64 KiB]` 块，`Pipe` 只能额外增加分段与异步状态机开销。
2. **修复 `MediaBufferProxy.ReadRequestHeadAsync` 真实热分配**：将 `new List<byte>(1024)` + 逐字节 `for (...) accumulated.Add(buffer[i])` 改为直接读入 `ArrayPool<byte>.Shared` 缓冲并在其 `ReadOnlySpan<byte>` 上执行 SIMD `IndexOf("\r\n\r\n"u8)`。基准中 **5.5× 加速（3.901 ms → 0.706 ms / 10,000 请求）并消除全部 10.8 MB（1,080 B/请求）分配**。
3. **不在 `LiveDanmakuClient` 引入 `Pipe` + `SequenceReader<byte>`，而是落地实测更快的零拷贝/低分配路径**：实测 1,000,000 帧仅协议头解析中，`SequenceReader<byte>` 比 `ReadOnlySpan<byte>` + `BinaryPrimitives` 慢 **4.0×**（16.78 ms vs 4.17 ms），单循环 `Pipe`（仅在 `EndOfMessage` Flush）+ `SequenceReader<byte>` 比池化缓冲 + `Span` + `BinaryPrimitives` 慢 **2.7×**（5.28 ms vs 1.97 ms）。已在 `LiveDanmakuClient.cs` 真实生产路径落地：
   - `ReceiveLoopAsync`：`ArrayPool<byte>.Shared` 租用 64 KiB 接收缓冲，移除每连接常驻 256 KiB **LOH** 数组（`new byte[256 * 1024]`）；升级为 `ReceiveAsync(Memory<byte>, ...)`（`ValueTask<ValueWebSocketReceiveResult>`，避免每次接收分配 `WebSocketReceiveResult`）；单帧消息（`filled == 0 && EndOfMessage`）**零拷贝**直接切片送解析；仅真正跨分片时才懒租拼接缓冲并池化扩容。
   - `ParsePacketsIterative`：移除无条件 `new Stack<...>(4)`（改为仅解压后外层仍有剩余兄弟包时懒创建）；全部大端头与心跳人气解析替换为 `BinaryPrimitives.ReadInt32BigEndian` / `ReadUInt16BigEndian`。
   - `SendAsync`：同步替换为 `BinaryPrimitives.Write*BigEndian`。

## 基准数据（Release，中位数）

### A. 16 MiB 分块 DASH Range 传输（256 × 64 KiB 块，16 KiB 上游读）

| 方案 | 中位耗时 | 总分配（`GC.GetTotalAllocatedBytes`） | 相对结论 |
|---|---:|---:|---|
| A1. `ReadExactAsync`（`ArrayPool` 64 KiB → cache `byte[]`） | **3.029 ms** | **16,795,720 B** | **保留**（16 MiB 为缓存块本身） |
| A2. `Pipe`（默认 4 KiB 段，有界 → cache `byte[]`） | 4.376 ms | 16,851,472 B | +44% 耗时，+55.8 KB |
| A3. `Pipe`（64 KiB 段，有界 → cache `byte[]`） | 3.658 ms | 16,851,184 B | +21% 耗时，+55.5 KB |
| A4. `PipeReader.Create(Stream, 64 KiB)` → cache `byte[]` | 3.730 ms | 16,849,408 B | +23% 耗时，+53.7 KB |
| A5. `Stream.CopyToAsync(64 KiB)` 透传（无缓存拷贝） | **0.755 ms** | **152 B** | **保留**（与既有 t142 结论一致） |
| A6. `Pipe` 透传（64 KiB 段，有界 256 KiB） | 1.280 ms | 2,096 B | +70% 耗时，13.8× 分配 |

### B. 16 MiB 回环 TCP（真实 `NetworkStream`）

| 方案 | 中位耗时 | 总分配 | 备注 |
|---|---:|---:|---|
| B1. `Stream.CopyToAsync(64 KiB)` | 83.464 ms | 4,440 B | socket 受限 |
| B2. `ReadExactAsync`（`ArrayPool` 64 KiB） | 66.954 ms | 4,224 B | 最低分配 |
| B3. `PipeReader.Create(NetworkStream, 64 KiB)` | 63.034 ms | 4,848 B | 噪声区间内，且与 `WatchClientAsync` 直接读 `NetworkStream` 冲突 |

### C. 直播二进制帧头解析（217,370 B / 1,020 包，重复 1,000 次 = 1,000,000 帧，仅成帧）

| 方案 | 中位耗时 | 线程分配 |
|---|---:|---:|
| C1. 原实现（`Memory` + 每次 `new Stack` + 手写移位） | 6.973 ms | 184,000 B（184 B/批） |
| **C2. `Span` + `BinaryPrimitives`（无嵌套不建 `Stack`）** | **4.168 ms** | **0 B** |
| C3. `SequenceReader<byte>`（单段 `ReadOnlySequence`） | 16.780 ms | 0 B |
| C4. `SequenceReader<byte>`（4 KiB 多段，零线性化） | 17.209 ms | 2,592 B |

### D. 直播 WebSocket 分片累积 + 成帧（200 批 × 1,000 包，54 × 4 KiB 分片）

| 方案 | 中位耗时 | 分配 | 备注 |
|---|---:|---:|---|
| D1. 原实现（常驻 256 KiB **LOH** 复用 + `CopyTo` + C1） | 2.372 ms | 36,800 B | 另每连接常驻 320 KiB（256 KiB 在 LOH） |
| **D2. `ArrayPool` 缓冲 + `Span` + `BinaryPrimitives`** | **1.966 ms** | **0 B** | **−17.1% 耗时，稳态 0 分配，无 LOH** |
| D3. `Pipe`（双任务，每 4 KiB `FlushAsync`）+ `SequenceReader` | 6.406 ms | 10,648 B | 3.3× 慢于 D2 |
| D4. `Pipe`（单循环，仅 `EndOfMessage` Flush）+ `SequenceReader` | 5.277 ms | 2,608 B | 2.7× 慢于 D2 |

### E. 嵌套 Brotli + `JsonDocument.Parse` 端到端（同口径对比，20 批 = 20,000 条消息）

| 方案 | 中位耗时 | 线程分配 |
|---|---:|---:|
| E1. 原实现（`Memory` + `new Stack` + 手写移位）+ `JsonDocument` | 26.576 ms | 1,450,080 B |
| **E2. `Span` + `BinaryPrimitives`（懒 `Stack`）+ `JsonDocument`** | **25.017 ms** | **1,446,400 B** |
| E3. `SequenceReader` + `BinaryPrimitives` + `JsonDocument` | 29.276 ms | 1,446,400 B |

### F. HTTP 请求头读取（10,000 次，每请求分 2 块）

| 方案 | 中位耗时 | 线程分配 |
|---|---:|---:|
| F1. 原实现（`List<byte>(1024)` + 逐字节 `Add` + SIMD `IndexOf`） | 3.901 ms | 10,800,000 B（1,080 B/req） |
| **F2. `ArrayPool<byte>` 直接读写 + SIMD `IndexOf`** | **0.706 ms** | **0 B** |
| F3. `SequenceReader<byte>`（2 段 `ReadOnlySequence`） | 3.225 ms | 960,000 B（`Segment` 对象 96 B/req） |

## `NativeLiveParser.cs`（Rust 批处理互操作边界）审计

- `NativeLiveParser.TryParseBatch(ReadOnlySpan<byte> packetBytes, ...)` 通过 `fixed (byte* pInput = packetBytes)` 将**连续内存指针与长度**传给 `bili_live_parse_batch`。
- Rust 侧在一次 FFI 调用内完成多帧切分、Zlib/Deflate 解压、UTF-8 JSON 扫描，并把字段写入调用方从 `ArrayPool<byte>.Shared` / `ArrayPool<LiveParsedMessageNative>.Shared` 租用的输出 Arena。
- Brotli（`protover=3`）由 C# 侧 `LiveMessageParser.TryDecompressBrotliPooled` 解压到连续 `ArrayPool` 缓冲后再送入 `TryParseBatch`。
- **结论**: Rust FFI 要求连续 `ReadOnlySpan<byte>`。若上游使用 `Pipe` / 多段 `ReadOnlySequence<byte>`，在进入 `NativeLiveParser` 之前必须重新线性化拷贝回连续 `byte[]`（否则跨段包头/包体无法一次 FFI 切片）。保持 `LiveDanmakuClient` 的连续池化缓冲路径与 `NativeLiveParser` 边界天然契合，无额外拷贝。
- 注：生产代码 `PlayerViewModel.Live.cs:464` 目前订阅的是 `MessageReceived`（走 `ParsePacketsIterative`），因此本次消除 `new Stack<>` + `BinaryPrimitives` + `ReceiveAsync(Memory<byte>)` + 零拷贝单帧路径直接惠及当前线上直播间；若后续切换为订阅 `BatchParsed` 则可进一步吃满 Rust 批解析。

## 修改清单

- 修改 [MediaBufferProxy.cs](file:///E:/Documents/deepseek-harness/default-workspace/bili-copilot-v2/src/Desktop/BiliCopilot.UI/Services/Media/MediaBufferProxy.cs)：仅优化 `ReadRequestHeadAsync` / `FindHeaderEnd` / `ParseRequestHead`（移除 `List<byte>` 与逐字节拷贝，直接读入 `ArrayPool<byte>` 切片并保留 `MaxHeaderBytes` 上限与零 WinRT 依赖）。`ServeWholeAsync`、`ReadExactAsync`、`CopyRangeAsync` 保持不变。
- 修改 [LiveDanmakuClient.cs](file:///E:/Documents/deepseek-harness/default-workspace/bili-copilot-v2/src/Desktop/BiliCopilot.UI/Services/Live/LiveDanmakuClient.cs)：`ReceiveLoopAsync` 改用 `ArrayPool<byte>.Shared` + `ReceiveAsync(Memory<byte>)` + 单帧零拷贝路径（移除 256 KiB LOH 数组）；`ParsePacketsIterative` 改用 `BinaryPrimitives` + 懒分配 `Stack`；`SendAsync` 改用 `BinaryPrimitives.Write*BigEndian`。
- 未创建 `MediaPipeReader.cs`（基准未证明收益，且会引入无调用方抽象）。
- 未触碰 `MediaRangeCache.cs`、`NativeLiveParser.cs`、`MediaPrefetch*`、`Reactor/*`、`src/Native/*`、`Bili.Copilot.sln`。

## 后续建议

- **DASH / HTTP / Cache**: 保持 `Stream.CopyToAsync` + `ArrayPool<byte>`；不要改为 `Pipe` / `PipeReader`。
- **Rust 批处理缓冲**: 保持连续池化 `byte[]` → `ReadOnlySpan<byte>` → `fixed` 指针模型；未来若将 `PlayerViewModel.Live.cs` 迁至 `BatchParsed` 事件，可直接绕开 `JsonDocument` DOM 分配（参考 E1 的 1.45 MB/20 批）。
- **`ReadRequestHeadAsync` 潜在后续**: 若需进一步压缩单请求分配，可在 `WriteResponseHeadAsync` 用 `ArrayPool<byte>` 替代 `Encoding.ASCII.GetBytes(builder.ToString())`（本次未纳入，避免超出 framing 范围）。
