# Rust 热路径第二波：直播二进制/弹幕计算 采样与结论（t100）

- 日期：2026-12-12
- 结论：**不做 Rust 迁移**（结构性原因见 §4），但本轮的「实测对照」**没有拿到可信数字**——采样期间机器上有 6 个 MSBuild + 3 个 `dotnet build/publish`、CPU 99%，测得值噪声 ±80%，不能当结论用（§3）。按任务要求，未测就是未测。

## 1. 采样方法（可复跑，已跑通）

生产代码里的 `LiveMessageParser` 是 `BiliCopilot.UI`（WinUI 工程）里的 `public static` 类，只依赖 `System.Text.Json` + `LiveProtobufHelper`。仓库已有「把源码编进测试工程」的先例（`tests/BiliCopilot.Diagnostics.Tests` 用 `<Compile Include="../../src/...">`），照此建了一个一次性 harness：

- 工程：`_tmp/parse-bench/parse-bench.csproj`（net11.0，`EnableDefaultCompileItems=false`，链接 `Services/Live/LiveMessageParser.cs` + `Services/Live/LiveProtobufHelper.cs`）
- 负载：贴近真实的 `DANMU_MSG`（`info[0]` 16 项含 `[15].user.base.face`、`info[1]` 文本、`info[2][1]` 用户名），50,000 次迭代 + 5,000 次预热，`Stopwatch` 计 ns/op、`GC.GetAllocatedBytesForCurrentThread` 计 B/op
- 三档隔离：① `JsonDocument.Parse` + `LiveMessageParser.Parse`（生产路径）；② 只 `Parse`（预解析 root）；③ 只 `JsonDocument.Parse`

复跑：

```powershell
cd _tmp\parse-bench
D:\dotnet\dotnet.exe run -c Release -p:SrcRoot="<repo>\src\Desktop\BiliCopilot.UI\"
```

## 2. 本轮原始数字（**仅供看形状，不可引用为结论**）

| 档 | ns/op（第一次） | ns/op（第二次） | B/op |
|---|---|---|---|
| ① Parse + LiveMessageParser | 19,561.7 | 20,636.4 | 288 |
| ② LiveMessageParser only | 4,759.0 | 8,561.6 | 216 |
| ③ JsonDocument.Parse only | 4,795.3 | 4,213.3 | 72 |

同一档两次跑差 80%（② 4.7µs → 8.6µs），且 ① ≠ ②+③ 的差额也不稳定 —— 这是调度噪声，不是算法差异。**采信它就会得出错误结论。**

B/op 也只有 72–288 B/条，明显低于 `JsonDocument.Parse` 常见的 KB 级分配，说明连分配计数都被噪声/池化影响，同样不可用。

## 3. 为什么这轮拿不到可信数字（阻塞原因）

- 采样期间 `MSBuild`×6、`dotnet build/publish`×3 同时在跑，`Win32_Processor.LoadPercentage` = **99**；本机是共享构建机，队内约定构建窗口优先。
- 直播链路里真正的大头在 `LiveDanmakuClient`（`internal sealed`，无 `InternalsVisibleTo`），它拉 Brotli（原生 `libbrotli`）+ WebSocket + 日志，链接进 console 工程要额外剥依赖；本轮只做了解析段，**收包/Brotli/UI 派发三项仍未测**。
- 任务禁止启动应用，所以「真机 dotnet-counters / dotnet-trace」这条路本次也没走。

## 4. 结论：不做 Rust（结构性理由，与数字无关）

1. **弹幕解析不是可移植纯函数**：成本主体是 `System.Text.Json` 的 `JsonElement` 遍历 + 每条一个 `LiveInteractionItem` 分配（`LiveMessageParser.cs:145`）。Rust 侧要拿到同样的 DOM 语义，只能自己写一个 JSON 解析器或走 JSON 桥 —— 后者已被台账 2.C 证否（JSON 编解码吃掉全部收益）。
2. **Brotli 解压已经在原生代码里**（`libbrotli`），Rust 换不来收益；t80 复核过接收路径已做过缓冲复用/去 `ToArray`（`LiveDanmakuClient.cs:247/307/365/379/392`）。
3. **弹幕计算的既有实测是 4.24ms / 20k 条（最坏）**，占一帧预算的 1/4 都不到，且上轮改二分后行为不等价已回退（台账 2.C）。**没有新证据不得重复该实验**——本轮没有产生新证据。
4. **DASH/SIDX**：t80 静态结论是干净的（无重复解析）；本轮没有复测，如实记为「未复测，沿用 t80 结论」→ **不做**。

## 5. 下一轮（如果还要数字）

1. 在**空闲机**上复跑 §1 的 harness（同一 payload、50k 迭代、取 3 次中位数）；
2. 收包/Brotli 段：给 `LiveDanmakuClient` 加 `InternalsVisibleTo`（或抽一个 `ReceiveBuffer` 小类），再链接进 harness，用 50k 条合成的 protobuf 帧回放；
3. 有疑似热点再上 `dotnet-counters collect --counters System.Runtime`（alloc-rate / gen0）与 `dotnet-trace --profile gc-verbose`，**不要用 `--profile` 组合**（会产出空 profile，t80 已踩）。
