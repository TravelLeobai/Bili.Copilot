# BiliFluent → Bili.Copilot 选择性移植台账

- 上游：<https://github.com/Better-Native-APPs/BiliFluent>（本地只读克隆 `E:\build-temp-dsh\bilifluent`）
- 目标：本仓 `master`，起点 HEAD `fdba799`
- 许可证：两仓同为 **GPL-3.0**，同源分叉。移植必须保留原版权头与来源说明；本文件即为来源台账。
- 原则：只搬「机制 + 已验证的收益」，不搬框架；凡是本仓已有等价实现的条目，先证明它不存在再动手。

## 状态表

| 优先级 | 上游 commit | 一句话机制 | 本仓是否已有 | 负责 | 状态 | 提交 |
|---|---|---|---|---|---|---|
| P0 | 0c55695 | Shimmer / LoadingWidget 隐藏时停 Composition 动画 | 部分（ShimmerLayout 自研，LoadingWidget 在 NuGet 包内） | Agent B | 进行中 | — |
| P0 | 7c71c1e | 滚动事件合并 + 卡片绑定热路径 | 无统一合并 | Agent C | 进行中 | — |
| P0 | 22a752f | 8 个分页列表统一到滚动控件 + ItemsRepeater | **已有** `IncrementVerticalScrollControl`（29 处 XAML 在用，t58 实测；此前「无该控件」记录有误） | Agent C | 只核未覆盖机制 | — |
| P1 | 2504c18 | 移除 ImageExBase + BlurCoverImage 重写 | ImageExBase 是 NuGet 依赖 | Agent D | 进行中 | — |
| P1 | 55faaad | 保留失效收藏标记 + 兜底 | 未知 | Agent D | 进行中 | — |
| P1 | c8a0077 | 失效恢复服务 + 临时缓存 | 无 | Agent D | 进行中 | — |
| P1 | 2fa3391 | 设置开关 + 卡片 UX | 无 | Agent D | 进行中 | — |
| P1 | 5588a3e | 默认开启 + 取消逻辑 | 无 | Agent D | 进行中 | — |
| P1 | 7ad2c80 | 收藏滚动掉帧 + 遮罩 | 无 | Agent D | 进行中 | — |
| P1 | c4aac93 | 收藏列表滚动统一 + 遮罩加深 | 部分（3e2a38d 收口过选中态） | Agent D | 进行中 | — |
| P2 | f123830 | 共享通知策略与引擎 | **已有等价**（t59：NotificationPolicy 齐备） | req-verifier | 真机验收 t78 | — |
| P2 | f793b38 | MSIX 进程外 COM 后台任务 | **已有等价**（t59：BackgroundTaskComServer 齐备） | req-verifier | 真机验收 t78 | — |
| P2 | be33f47 | 通知设置页与系统状态 | **已有等价**（t59） | req-verifier | 真机验收 t78 | — |
| P2 | 3067130 | 源生成 COM 互操作 | **已有等价**（t59） | req-verifier | 真机验收 t78 | — |
| P2 | a911826 | 空降助手多节点 / OTA | 机制齐全，**节点清单与 OTA 源落后**（t61 实测旧站全死；上游真迁移是 c794038） | impl-c | t72 迁移中 | — |
| P2 | 332b5a9 | mpv GPU 适配器选择 | 部分（已有 DXGI 枚举 + RIFE/VSR 路径） | 待派 | 未开始 | — |

## 自动画质相关上游 commit（用户取消，Out of Scope）

> 用户 2026-12-12 指令 §4 明确取消自动画质功能，不属于最终产品交付范围。以下上游 ABR commit **不再以完整移植其自动升降档策略为目标**，只提取与真实网络吞吐量、媒体传输状态、缓存可用性、手动画质切换、CDN 故障恢复相关的有价值实现；**不引入自动升档/降档/带宽约束画质选择/自动音质升降**。台账状态记 Cancelled / Out of Scope，不得标为已实现。

| 上游 commit | 原 ABR 机制 | 处置 |
|---|---|---|
| a077920 | 带宽自适应画质 | Out of Scope；仅提取吞吐采样/传输状态部分供 t88 P0 |
| d7a9342 | 带宽自适应画质 | 同上 |
| d5d9c4f | 带宽自适应画质 | 同上 |
| 490cc7f | 带宽自适应画质 | 同上 |
| 1c26893 | 带宽自适应画质 | 同上 |
| d7e901e | 带宽自适应画质 | 同上 |
| 21d2cf2 | 带宽自适应画质 | 同上 |

保留不受影响：画质解锁、手动选画质/音质/编码、用户默认画质音质（含 `UnlockQualityPreference`「自动选择最高画质」=用户偏好，非带宽 ABR）、真实带宽评估（用途限 §5.8）、CDN 测速/健康/视频音频独立自动故障恢复、地址续期、媒体缓存、手动无缝切换。RIFE 自动推理分辨率≠视频自动画质，不受本取消影响。详见 `docs/TASK-LEDGER.md` 2.G 与 t87/t88。

## 分发说明

- 并行上限：同时最多 3 个 lane 构建（本机内存紧张，`-m:1 -nodeReuse:false`，并发构建会触发 `WMC9999 OutOfMemoryException` 与 `resources.pri` 锁）。
- 每个 lane 独立 worktree + 独立分支；合并顺序按「先无冲突、后继依赖」。
- 独占资源（启动应用 / UIA / 截图 / 性能采样）同一时刻只允许一个 lane 使用；主 Agent 负责串行发放。