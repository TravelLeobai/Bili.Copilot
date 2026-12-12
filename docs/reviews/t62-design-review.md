# t62 媒体恢复/带宽自适应设计调查 — 报告与队长独立核验（2026-12-12）

## 报告（audit-c，只读，AgentTeams t62 output）
1. 采样点：代理只有字节/请求计数，无 bps/Stopwatch（预取除外）；真正切分点在 MediaBufferProxy.CopyRangeAsync(:1086) socket 写路径。上游 RelayThroughputMeter：写阻塞>25ms 切段、恢复读取 2ms 续段、UpstreamWait 占墙钟一半标 IsNetworkLimited。
2. A/V 两登记（Bridge.cs:328 视频 / :353 音频）一条恢复路：块拿不到 → CopyRangeAsync return(:1095-1100) → 断连接 → mpv 重连同一登记同一 URL。
3. **P1 前置阻塞：换 CDN 丢缓存** — MediaStreamIdentity.Fingerprint 由 URL 算且进 Equals，换 host = 新身份 = 缓存清零；须先拆内容身份/地址身份两级。
4. 续期完全没有：CdnAccelerator.Rewrite 只在解析期跑；403 退避重试同一过期 URL。
5. 上游四条可搬：relay 内换地址（保位置保缓存）、音频独立判定（无音频缓存数据不下结论）、只吃连续交付字节证据、续期优先于换节点（UrlLifetime<60s 先 RefreshPlayUrl）。次数上限 4/2/1。
6. 带宽自适应迟滞参数：起播 ratio 1.5、恢复 1.8/20s、回缓 2 次/8s、冷却 90s/30s、证据 15min；GPU 掉帧不进 CDN 判据（CdnFailoverReason 无帧丢弃原因）。
7. 验收 F1–F8 假节点注入，硬断言 video-pts/audio-pts/file-loaded 计数与登记 id；F7 拒 HTTP 200 冒充恢复；F8 掉帧诱饵零切换。

## 队长独立核验（源码级，非运行时）
- `Services/Media/MediaStreamIdentity.cs`：ComputeFingerprint(string? url) :108；工厂 :147 传入 ComputeFingerprint(url)；Equals :176 含 Fingerprint 比较；GetHashCode :194 含 Fingerprint。**报告第 3 条成立**（换 URL → 新 Fingerprint → 身份不等 → 缓存条目换新）。
- `grep Stopwatch|bps|BytesPerSecond Services/Media`：Stopwatch 仅出现在 MediaPrefetchService.cs（预取测速 :741/:967/:1113-1151）与 NativeRangeMathSelfTest.cs（自检计时）；MediaBufferProxy/代理路径无 Stopwatch。**报告第 1 条「除预取外无秒表」成立**。
- ToDiagnosticString :150-163 明确不含播放地址/签名参数（日志脱敏已做，与 t79 验证项一致）。

## 判定
accepted（设计采纳）。t75 四阶段契约（P0 观测→P1 身份拆分→P2 Retarget+续期优先→P3 音频独立）与 t76 迟滞参数已发 impl-b（消息 4438257d）。

## 边界
- 未做运行时吞吐测量；采样点/阈值的实际效果待 t75 P0 落地后由 verifier 测。
- Bridge.cs/CopyRangeAsync 行号引用未逐行复核（采信报告，风险低：设计阶段，实施时 impl-b 会读实际代码）。