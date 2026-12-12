# 队长独立核验：t62 设计调查（review evidence，2026-12-12）

区别于报告工件 t62-design-review.md，本文件只记录队长自己执行的核验。

## 核验动作与结果
1. `read src/Desktop/BiliCopilot.UI/Services/Media/MediaStreamIdentity.cs:150-184`：Equals 第 176 行含 `string.Equals(Fingerprint, other.Fingerprint, Ordinal)`；ToDiagnosticString(:153-163) 只含 bvid/cid/qn/codec/mime/bw，不含地址。
2. `grep Fingerprint MediaStreamIdentity.cs`：ComputeFingerprint(string? url) :108；工厂 :147 `ComputeFingerprint(url)`；GetHashCode :194 `hash.Add(Fingerprint, Ordinal)`。→ **换 URL 必换身份**，报告「换 CDN 丢缓存是 P1 前置阻塞」成立。
3. `grep Stopwatch|bps|BytesPerSecond Services/Media/`：Stopwatch 仅在 MediaPrefetchService.cs(:741/:967/:1113-1151) 与 NativeRangeMathSelfTest.cs(:133/:147)；MediaBufferProxy 及代理路径零命中。→ 报告「除预取外无秒表」成立。

## 判定
accepted。设计采纳，t75 四阶段契约（P0 观测→P1 身份两级拆分→P2 Retarget+续期优先→P3 音频独立）与 t76 迟滞参数已发 impl-b（消息 4438257d）。

## 覆盖与边界
- 覆盖：两条承重结论（身份指纹含 URL、代理无吞吐计时）源码级核实；其余行号引用（Bridge.cs:328/353、CopyRangeAsync:1086/1095-1100）未逐行复核，采信只读审计，实施时 impl-b 会读实际代码。
- 未做运行时测量；阈值效果待 t75 P0 落地后 verifier 测。
- 协作模式说明：成员经 AgentTeams 运行，不直接调用 control.py；队长代为登记 read/report/review（AGENTS.md 记载的 cooperative 降级模式），契约以任务消息送达成员。