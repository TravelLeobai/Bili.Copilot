# t80 fast-anything 研究 + 直播消息热点审计 — 报告与队长处置（2026-12-12）

## 报告（audit-c，只读，AgentTeams t80 output）
1. fast-anything（EL4CTEO/fast-anything，Apache-2.0）是工具链非库：scan→port（录制≤500次真实调用生成 Rust stub+TASK.md）→人写 Rust→verify（回放证等价）→enable（可逆换入）→bench；C# 走单 C 入口 JSON 桥。**无可抄实现**（无 SIMD kernel/内存池/并行调度）。可借鉴：录制-回放等价验证（NativeRangeMathSelfTest 2000 例差分是其手工版）。**JSON-in/out 桥对本仓是负优化**：range 运算原生 0.52ms vs 托管 1.35ms 净收益 0.83ms，JSON 编解码会吃掉；现有结构体数组 DllImport 正确。判定：不值得改路线。
2. 直播消息：t2 批次（去 root.Clone/切片包体/复用收包缓冲/去解压双拷贝/Split→AsSpan）复核仍在。
   - **H1（值得派）**：PlayerViewModel.Live.cs:447 每条 DANMU_MSG 跑 e.Data.GetRawText()，整棵子树物化 UTF-16（1–2KB）只为两次 Contains 找表情；LiveMessageParser.cs:187-217 已算出 item.EmoteUrl，日志挪过去即可删物化。密集房 50–100 条/秒 → 60–120 KB/s 纯垃圾。约 10 行，日志内容不变。
   - M3（可评估）：DisplayText 计算属性，礼物/SC/舰长每次访问插值，列表重渲染重复分配。
   - M1/M2/L1-L3 不值得（几百字节/条，GC 扛得住）。
   - 劝退：手写 Utf8JsonReader 全量解析、直播解析迁 Rust（墙钟大头在 UI 派发+TextBlock；t5 已把渲染 5641→632.7 B/条）。
   - 测量方案：指定 provider 串 + ≥50条/秒静置60s + counters 交叉校验 + speedscope 叶子帧自聚合；验收线 alloc-rate 降≥15% 且 top 不再有 GetRawText。
3. DASH/SIDX 干净：MediaPrefetchService.cs:1275-1277 SegmentIndex 守卫，SIDX 一媒体一次；DashRange 仅解析期；无 MP4 头重建路径；播放循环无 TryParse。

## 队长处置
- H1+M3 已开 **t86**（impl-a，deps t60；队列 t60→t86→t77，消息 72478de7）。
- fast-anything 判定采纳：不改路线；录制-回放方法论记为后续可升级项（不在本批）。
- 劝退项写入 t86 描述，防止实施者越界。
- 测量归 verifier（t86 描述已注明 provider/场景/验收线）。

## 边界
- 队长未逐行复核 Live.cs:447 / LiveMessageParser.cs:187-217（采信只读审计；t86 实施时 impl-a 会读实际代码，构建+定向自检兜底）。
- alloc-rate ≥15% 是审计给的验收线，非实测；真机测量前不宣称收益。