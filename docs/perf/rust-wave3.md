# Rust wave3：独占环境采样（本轮**未采样**，只交了环境自检）

- 时间：2026-12-13 01:27–01:31
- 结论先行：**独占窗口不满足，按任务第一步的规则退出等待，没有硬跑**。因此本文件**没有** A/A 噪声基线、**没有** Top20、**没有** A/B/C/D 对照数字——不编。

## 一、环境自检（任务要求的三条 + 电源）

| 检查项 | 实测 | 判定 |
|---|---|---|
| `MSBuild = 0` | 01:27:59 采样 = 0；01:31 复采 = 0 | ✅ |
| `dotnet` 进程 CPU 20 秒增量 < 3s | 增量 = **0.00s**，`dotnet` 进程数 = 0 | ✅ |
| 无并发 `BiliCopilot.UI` 实例 | 01:27:59 一次采样到 **2 个** `*BiliCopilot*` 进程；01:29–01:31 复采为 **0**（前一轮 t108 验证的残留，已自行退出） | ⚠️ 采样时刻不干净 |
| 电源非节能 | 方案 = `Bitsum Highest Performance`（GUID d4eb50ad…），`PowerOnline=True`（插电） | ✅ |

额外观测（任务没要求，但影响可信度）：
- `Win32_Processor.LoadPercentage`：首采 **99%**，随后 3 次为 **71 / 68 / 66** —— 机器上仍有非 dotnet 的重负载进程在跑（`DeepSeek Harness` 累计 CPU 16 123s、`RazerAppEngine` 13 829s、`WINWORD` 12 166s 等），不是满载构建，但也谈不上「独占」。

**判定：一次采样里存在 2 个应用实例 + 系统负载 66–99%，不满足「独占窗口」，故未启动 dotnet-trace / dotnet-counters。**

## 二、为什么不再用 t100 那组数
t100 的采样条件实测为 `MSBuild×6 + dotnet build/publish×3 + CPU 99%`，同档两次跑差 80%（parser-only 4,759 ns → 8,561 ns）、B/op 低一个量级，已判为「不可引用」。本轮不再引用，也不拿它凑结论。

## 三、下一轮要跑之前必须先满足（可直接照抄执行）
1. 关掉机器上除被测应用外的一切重负载（`DeepSeek Harness` 自身也在列表里——采样时应避免同机跑其他 agent 的构建/分析任务）；
2. `Get-Process BiliCopilot.UI` 必须为 0，且不允许任何 agent 并发注册/启动包；
3. 连续 3 次 `LoadPercentage` < 20%，`dotnet` CPU 增量 < 3s/20s；
4. 满足后按任务第二步跑三个场景各 30s（弹幕密集 / 直播 / 动态页滚动），`dotnet-trace collect -p <pid> --duration 00:00:00:30` + `dotnet-counters collect --counters System.Runtime --format csv`，再 `dotnet-trace report <trace> topN -n 20` 出「自身耗时」排名的 Top20（区分 `BiliCopilot.UI` 内 / NuGet + 运行时）；
5. A/A 噪声：同一场景连跑 5 次，报中位数 / 极差 / 标准差；任何 A/B 差异不超过极差一律写「在噪声内，无结论」。

## 四、边界
- 本轮未改任何生产代码；未注册任何包；未新增 crate。
- 未引入 `dotnet-trace`/`dotnet-counters` 之外的任何工具；`TEMP/TMP` 未参与（没有采样）。
