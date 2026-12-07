# Bili.Copilot 统一任务台账

> 唯一台账。所有专项、子任务、缺陷的状态都记在这里，任何 Agent 接力先读本文件。
> 状态定义：Pending / In Progress / Blocked / Implemented（代码完但未验） / Validating / Failed / Accepted / Integrated / Deferred
> 最后更新：2026-12-07 22:10（Tech Lead）

## 0. 基线

- 仓库：`E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`，分支 `master`
- HEAD：`fdba799 docs(ui): 引入 Tobia Donadon 设计方法论 + 收藏侧栏改细线分隔`
- 工作区：干净
- 上游参考：`E:\build-temp-dsh\bilifluent`（GPL-3.0，与本源同源）
- 构建：`cd src; D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false`
- 部署：`pwsh -File tools\register-app.ps1 -BinDir <bin> -NewVersion x.y.z.0`（**禁止**手写 manifest 版本替换）
- 启动：`shell:AppsFolder\Richasy.BiliCopilot.Dev_g7ew4fxhv1f46!App`

## 1. 专项状态总览

| 专项 | 状态 | 关键阻塞 | 负责人 / lane |
|---|---|---|---|
| A. Reactor 页面重构 | **Implemented（部分）** | 收藏侧栏「React 行组件」方案因 `Border.set_Child` 崩溃已回退，改为受控同步 | 已完成 4 条，见 2.A |
| B. AnimatedIcon | **Implemented（3 处）** | 播放器返回键未真机确认 | 见 2.B |
| C. Rust 原生计算 | **Implemented（1 条路径）** | 只有字节区间运算；弹幕/直播热点未做 | 见 2.C |
| D. RIFE 实时性能 | **Blocked（性能）** | 1080p scale=1.0 实测约 53ms，目标 33.3ms；需原生侧突破 | 未派 |
| E. 媒体缓冲 / 播放器生命周期 | **Implemented（部分）** | VSR+RIFE 同开仍未解决（t57 曾派未回） | 未派 |
| F. BiliFluent 移植 | **In Progress** | 5 个 lane 已派，全部尚无提交 | A–F 六个 Agent |
| G. 登录安全 / 互动弹幕 / 网络恢复 | **Pending** | DPAPI 未开始；互动弹幕未开始；CDN 恢复未开始 | 见 2.G |

## 2. 分项明细

### 2.A Reactor 页面重构

| 子任务 | 状态 | 证据 |
|---|---|---|
| 搜索页 Reactor 化（保留 XAML 搜索框/热榜/历史弹层） | Integrated | 提交 `bc56a0e`、`0d7c4c1`、`5dc339e`；D 审查 t23 needs_revision 后由 t40/t41 修复 |
| 搜索页 SelectorBar 受控 | Integrated | `7badc4e`；边界核对 t56 五条结论（连点不覆盖/空集合/无回环/返回保留），遗留「换词时栏闪一次」未修 |
| 收藏页 Reactor 化（左侧分类栏） | **Deferred（方案回退）** | 尝试 `FavoritesSectionList` 后真机 `Render error: ArgumentException 0x80070057 @ Border.set_Child`，已 `67a0452` revert；改为 `3e2a38d` 受控同步（ItemsView + 身份 IndexOf + `_syncingSelection`），功能可用但**不是** Reactor 结构 |
| 历史页 Reactor 化（分类栏） | Implemented | `3e2a38d` 幂等同步 + 真机截图（三栏渲染正常）；Reactor 版本尝试后回退，原因同上 |
| 稍后再看 Reactor 化 | Pending | 未开始 |
| 页面重挂 / 控件复用 / 生命周期 | Implemented（部分） | `ReattachAwareControlBase` 20 个基类 + `40ea8b3` 13 个页面壳（在 `fix/reattach-rest` 分支，**未合并**） |
| 视觉一致性验收 | Validating | 标题字号 18/SemiBold 已统一（`a61e200`）；收藏/历史已截图；播放器返回键动效未确认 |

### 2.B AnimatedIcon

| 子任务 | 状态 | 证据 |
|---|---|---|
| 收藏按钮（Accept 源 NormalOff/NormalOn） | Implemented | `9ae8601` + merge `40913b8`；构建 0 error；**未真机确认动画** |
| Moment 角标状态名修正（`Normal` → 真实 marker） | Implemented | 同上级提交 |
| 播放器返回键（Back 源 + PointerOver） | Implemented | `63af88b`；构建 0 error；**未真机确认** |
| 隐藏控件/不可见页面停动画 | **Implemented**（主 Agent 亲自做） | `e77eb13`：`ShimmerLayout` 模板 19 处改绑只读 `IsAnimating`（IsActive + 系统动画 + IsLoaded + Visible + 实际尺寸），`UISettings.AnimationsEnabledChanged` 静态订阅 + 弱引用实例表；播放器两个 widget 补 `IsActive` 绑定。`LoadingWidget` 在 NuGet 包里改不到，已记录 |
| 动画性能回归验证 | Pending | 需 G 验收；`ShimmerLayout` 未真机确认 |

### 2.C Rust 原生计算

| 子任务 | 状态 | 证据 |
|---|---|---|
| fast-anything 研究 | Pending | 未读该仓库 |
| 全仓真实热点定位 | Implemented（部分） | dotnet-trace 已建立可用采样方式；滚动路径 99.99% 在原生层（无 C# 热点） |
| 弹幕计算热点 | **Deferred** | 实测最坏 4.24ms（20k 条），改二分后行为不等价 → 已回退 |
| 直播二进制/JSON 处理 | Pending | `LiveDanmakuClient` 429 行 + `LiveMessageParser` 305 行，未采样 |
| 媒体索引 / 缓存区间计算 | **Integrated** | `d4eee3a`：Rust cdylib `bili_range_merge/subtract`，差分自检 2000 例 0 差异，原生 0.52ms vs 托管 1.35ms |
| Rust DLL 构建与部署 | Implemented | `tools/build-native.ps1`，DLL 不入库，119 KB |
| 无收益回退机制 | Implemented | `BILICOPILOT_DISABLE_NATIVE_ACCELERATION=1` 一键回退 |

### 2.D RIFE 实时性能

| 子任务 | 状态 | 事实 |
|---|---|---|
| 1080p scale=1.0 30→60fps ≤33.3ms | **Failed（当前）** | 1242×1074 实测 34.1ms；外推 1080p ≈53ms。P95 20–25ms 无证据 |
| scale=0.667 / 0.5 降级档 | Implemented | 32ms / 19ms（外推）；**不得**用降级档冒充原始分辨率 |
| FP16 / 固定形状 / 图优化 | **Deferred** | FP16 图无效或 2872–4990ms；固定形状仅 0–4%；allocator-ring 补丁导致 `DXGI_ERROR_DEVICE_RESET` 已回退 |
| RIFE + VSR 联合运行 | **Blocked** | 日志证据：RIFE 回执 `vf=bili-rife/rife` 中无 NVvsr，且 `丢帧=155`；内核命令顺序未验证 |
| GPU 监视 / 统计修复 | Implemented | `58f48e5` 修正预算口径 + 推理分位数采样 |

### 2.E 媒体缓冲与播放器生命周期

| 子任务 | 状态 | 证据 |
|---|---|---|
| mpv client 释放后线程池仍下发调用（原生 AV） | Integrated | `a9b4455` + `ede36da` 计数日志；t16 五轮复现 5/5 存活 |
| VSR 判死关键字（scaler 路径） | Integrated | `8ae78c7` |
| VSR 默认开启设备丢失循环 | Implemented | `0e0b313`；未真机确认 |
| 媒体缓存身份 / 租约 / Range 完整性 | Implemented（部分） | `MediaBufferProxy` 1627 行 + `MediaRangeCache` 477 行；区间运算已下沉 Rust；**租约/身份未做专项验证** |
| 动态预缓冲 / 空降助手位置预缓冲 | Implemented（部分） | 预取链 t10 已真跑（R1–R4 PASS）；空降位置预缓冲未验 |
| CDN 恢复与媒体源切换 | Pending | 未开始 |
| GPU Device Lost 恢复 | Implemented（部分） | VSR 侧有恢复逻辑；RIFE 侧未验 |

### 2.F BiliFluent 移植（详见 `docs/porting/README.md`）

| lane | Agent | 状态 | 提交 |
|---|---|---|---|
| `wt-anim-lane` | B | In Progress | — |
| `wt-scroll-lane` | C | In Progress | — |
| `wt-image-lane` | D | In Progress | — |
| `wt-notify-lane` | E | In Progress | — |
| `wt-gpu-lane` | F | In Progress | — |
| 上游底稿 | A | In Progress | — |
| `wt-cred-lane` | G(安全) | In Progress，已有 5 个文件改动 | — |

**重要更正（2026-12-07 22:15，Tech Lead 自查）**：本仓**已经存在** `Controls/IncrementVerticalScrollControl.xaml(.cs)`，并且**约 30 个列表已在用**（收藏三个 Body、历史四个 Section、搜索六个 Section、动态、直播、热门、消息、评论区、稍后再看、分区页…）。
因此上游 `22a752f`「把 8 个分页列表统一到 IncrementVerticalScrollControl」在本仓**基本已经完成**，Agent C 的任务重心应转为 `7c71c1e`（滚动事件合并 + 卡片绑定热路径）与七类分页缺陷，而不是再造控件。此结论待 C 返回后复核。

另外主 Agent 已独立修掉一条已知缺陷：搜索页换关键词时整条 SelectorBar 消失一帧 → 提交 `5357dce`（保留上一轮分区，结果到达后原子替换；失败时清空）。

### 2.G 登录安全 / 互动弹幕 / 网络恢复

| 子任务 | 状态 | 备注 |
|---|---|---|
| DPAPI 登录凭据加密 | Pending | 未开始；影响后台通知能否安全落地 |
| 旧版凭据无感迁移 | Pending | 依赖上一条 |
| Cookie / Token 安全存储 | Pending | 同上 |
| 视频画面内互动弹幕 | Pending | 完全未开始 |
| 投票 / 评分等互动 | Pending | 完全未开始 |
| 真实上游吞吐量采集 + 带宽估算 | Pending | 未开始 |
| 自适应画质（按带宽） | Pending | 未开始 |
| 视频 / 音频 CDN 独立切换 | Pending | 未开始 |
| 媒体地址续期 + 缓冲连续性 | Pending | 未开始 |
| 网络故障注入与真实播放验收 | Pending | 未开始 |

## 3. 未合并但有效的分支

| 分支 | 内容 | 状态 |
|---|---|---|
| `fix/reattach-rest` (`40ea8b3`) | 13 个页面壳迁到 `ReattachAwareControlBase` + 4 处 ItemsSource 回填 | 待审 |
| `feat/t43-page-release` (`c91cc5b`,`95eb4ba`) | 页面宿主释放试点 | 待审 |
| `fix/animated-icon` (`9ae8601`) | 已 merge（`40913b8`） | Integrated |
| `fix/media-player-stability` (`59b4cba`) | 早期稳定化研究分支 | 待判定是否仍有价值 |

## 4. 已知缺陷清单（未修）

1. 搜索页换关键词时，`Sections = default` 导致整条 SelectorBar 被替换成空 TextBlock（t56 结论，视觉闪烁，未修）。
2. 收藏页侧栏在卸载重挂后是否仍空，只在「恢复上次分区」路径上验过，冷启动未见分类时未验。
3. `E:build-temp-dshwt-t32` 是历史误建目录（129.8 MB），位于仓库根下，未清理。
4. 播放器返回键 AnimatedIcon 未真机确认。
5. 历史页 tab 点击切换未真机点击验证（只验了渲染）。

## 5. 下一步队列（按优先级）

1. 等 A–F 六个 Agent 返回，逐个核验：代码是否在生产路径、是否构建、是否提交。
2. 派 Agent G：独立审查 + Release 基线性能对照。
3. 派 DPAPI lane（专项 G 第一段）。
4. 派 RIFE lane（等 F 的 GPU 适配器结论，避免两套设备选择）。
5. 合并 `fix/reattach-rest` 前先独立审查。