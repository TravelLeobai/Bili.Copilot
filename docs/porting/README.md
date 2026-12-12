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

## 分发说明

- 并行上限：同时最多 3 个 lane 构建（本机内存紧张，`-m:1 -nodeReuse:false`，并发构建会触发 `WMC9999 OutOfMemoryException` 与 `resources.pri` 锁）。
- 每个 lane 独立 worktree + 独立分支；合并顺序按「先无冲突、后继依赖」。
- 独占资源（启动应用 / UIA / 截图 / 性能采样）同一时刻只允许一个 lane 使用；主 Agent 负责串行发放。