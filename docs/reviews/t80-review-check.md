# 队长独立核验：t80 审计（review evidence，2026-12-12）

区别于报告工件 t80-audit-review.md，本文件只记录队长自己执行的核验与处置。

## 核验动作与结果
1. `grep GetRawText|EmoteUrl|Contains PlayerViewModel.Live.cs`：
   - :447 `var danmakuRaw = e.Data.GetRawText();`
   - :448-449 两次 `danmakuRaw.Contains("\"emoticon_unique\":…")`
   - :457 日志处再一次 `e.Data.GetRawText()`
   - :443 注释自认「原来这里把整段 JSON 物化 2~3 次」。
   → **H1 成立**：每条 DANMU_MSG 为找表情物化整棵子树，且日志又物化一次。审计给的修法（改用 LiveMessageParser 已算出的 EmoteUrl）方向正确。
2. fast-anything 判定（工具链非库、JSON 桥负优化）与劝退项（手写 Utf8JsonReader / 直播迁 Rust）采信只读审计；其「range 原生 0.52ms vs 托管 1.35ms」数字来自 earlier t37/t40 实测记录，未本轮重测。

## 处置
- 开 **t86**（impl-a，deps t60；队列 t60→t86→t77），描述含 H1 必修 + M3 评估 + 劝退清单 + 测量验收线（alloc-rate 降≥15% 且 top 不再有 GetRawText，归 verifier）。
- 消息 72478de7 已送达 impl-a。

## 判定
accepted。

## 覆盖与边界
- 覆盖：H1 热路径源码级核实；处置链（t86+消息）落地核实。
- 未核实：LiveMessageParser.cs:187-217 EmoteUrl 计算细节（t86 实施时 impl-a 读）；alloc-rate 15% 是审计给的验收线非实测。
- 协作模式：队长代登记 read/report/review（cooperative 降级），契约以任务消息送达。