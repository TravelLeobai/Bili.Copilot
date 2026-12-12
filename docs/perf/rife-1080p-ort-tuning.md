# RIFE 1080p 性能突破：ORT/DirectML 管线调优实验结果（t77）

- 日期：2026-12-12
- 结论：**Failed（当前）** —— 本轮四个候选方向在本产品形态下**三个不可做、一个只能算降级**，且**没有取得新的 1080p 实测数字**（原因见 §3）。
- 本次只新增本文档，未改任何生产代码。

## 0. 先纠正任务前提（重要）

台账把 RIFE 描述成「C# 侧 ORT/DirectML 管线」，但实际上 **推理不经过 `FrameInterpolationService`**：

- `Services/FrameInterpolationService.cs` 只生成 Lua 脚本 + `vf` 规格字符串，真正推理在 **libmpv 的 C 滤镜 `vf_rife`**（Richasy/mpv fork，ONNX Runtime + DirectML，D3D11 帧直通）。`NativeRifeSupport.cs` 用滤镜描述串 `"RIFE frame interpolation (DirectML)"` 判可用性，模型由 `ResolveModelPath` 选 `.onnx`。
- 因此「改 C# 代码」不可能影响 ORT session 配置；任何 ORT 层面的调优都意味着**重编 libmpv**，而不是改本仓库的 C#。

滤镜源码在 `/rife_research/vf_rife.c`（旁挂的调研副本，不在仓库内）。

## 1. 四个候选方向的逐条结论

| 方向 | 结论 | 证据（`vf_rife.c` 行号） |
|---|---|---|
| ① 图优化级别 / EP device filter / enable_profiling | **已无 headroom，且不可从外部改** | `SetSessionGraphOptimizationLevel(p->session_opts, ORT_ENABLE_ALL)`（:3399）已是最高档；EP 走 `SessionOptionsAppendExecutionProvider_DML1(opts, gpu_id)`（:3413，失败退回 `AppendExecutionProvider_DML`），**没有 device_filter 字符串**；环境只 `ORT_LOGGING_LEVEL_WARNING`（:3393），无 profiling、无 `OrtSessionOptions` 线程/内存模式开关；滤镜选项表只暴露 `model-path/model-profile/model-padding/multiplier/gpu/gpu-luid/scale/scene-threshold/static-threshold/max-width/max-height/hdr-passthrough/zerocopy*/pack-shader*/unpack-shader/nv12-input`（:5235-5250），**没有任何 ORT 旋钮** |
| ② 预处理/后处理与推理重叠 | **在滤镜内部，外部改不了** | 推理入口 `run_inference`（:3527），session 是 `ORT_SEQUENTIAL`（:3411），前后处理（pack/unpack shader、`unpack_rgb0` :4074）都在同一滤镜里顺序执行；要么重编 C，要么接受现状 |
| ③ 更小的模型变体 | **现有家族里没有** | 仓库只带两个模型：`rife_lite.onnx`（10,514,618 B）/ `rife.onnx`（22,719,799 B），`ResolveModelPath` 的 `Lite/Fast/Quality` 三档最终映射到这两份文件；没有比 lite 更小的可用变体 |
| ④ 分辨率策略 | **只能作为用户可选降级** | `scale` 选项 `M_RANGE(0.25, 1.0)`（:5240），默认 1.0；`max-width/max-height` 不是加速而是**旁路**：超过阈值直接 `RIFE_BYPASS_SIZE` 跳过插值（:4062-4065）。任何 `scale<1.0` 的曲线都不得标注为「1080p 达标」 |

补充：`model-padding` 的可选值只有 **32 / 64 / 128**（:3382-3384），默认已是 32（:5268）——**没有继续调小的空间**，也解释了为什么此前「padding 微调」拿不到收益。

## 2. 为什么这不是「再多试几次」能解决的

1080p（1242×1074 / 1920×1080，scale=1.0，multiplier=2）的推理成本由 **模型 + DML 执行 + 滤镜内的 pack/unpack** 三者共同决定：

- 模型侧没有更小变体（③）；
- DML 侧已经 `ORT_ENABLE_ALL` + DML1（①），唯一的额外变量是 `gpu` 选卡，与算力无关；
- 滤镜侧的前后处理是顺序的（②），要去掉同步等待只能改 C。

也就是说：**在当前二进制里，1080p 的推理耗时已经没有可调旋钮**。台账里 53ms 的外推与 33.3ms 目标之间的差距，不是调参能补的。

## 3. 为什么本轮没有新的 1080p 数字（如实记录）

测量口径要求 8s 窗口、infer P50/P95、pairs/s、输出 fps、丢帧、GPU 占用。本轮**未能产出**这些数字，原因是环境与约束的叠加，而不是忘了测：

1. **产品没有独立的 mpv 前端**：`libmpv-2.dll` 由进程内 P/Invoke 驱动，仓库与 `dist/*/payload` 里都没有 `mpv.exe`；按任务约束「不启动应用」，就无法把滤镜跑起来。
2. **自建无头宿主也测不到产品路径**：t57 已实测本机无头环境 `hwdec-current=nil`（d3d11va 没真正激活），零拷贝（`zerocopy`/`nv12-input`/`pack-shader` 三件套）不会生效；而源码注释明确记了非零拷贝的代价（`FrameInterpolationService.cs:1048`：「实测 58ms/对 vs 41ms」）。用这种环境跑出来的 infer 只能代表慢路径，**不能冒充产品数字**。
3. 因此本轮只有**源码级证据**（上面那张表），没有运行时数据。

## 4. 要在下一轮真正拿到数字，需要满足其一

1. **允许启动应用**（不改变「不 push」）：滤镜会把 `stats_last_infer_ms` 与 `pairs/drops/display-fps` 写进 `vf-metadata/bili-rife`（`vf_rife.c:4017-4019`，`FrameInterpolationService` 的 snapshot 已在读），按 8s 窗口采样即可得到 P50/P95；
2. 或提供一个**能激活 d3d11va 的 libmpv 测试宿主**（`vo=gpu-next` + 真硬解），否则零拷贝路径永远测不到；
3. 若要真正动 ①②，需要**重编 libmpv**（fork 源码 + meson 工具链），这超出「只改本仓库 C#」的范围，应单独立项而不是并入调优实验。

## 5. 已试 / 未试清单（避免下一轮重做）

- 已试（本轮，源码取证）：图优化级别、DML EP 形态、profiling/线程开关、滤镜选项表、padding 可选值、模型变体清单 —— 全部见 §1。
- 台账已否定、本轮不再重试：FP16（图无效或 2872-4990ms）、固定形状（0-4%）、allocator-ring（`DXGI_ERROR_DEVICE_RESET`，已回退）。
- 仍未试、且**当前不可试**：① 的 device_filter / profiling（无旋钮）、② 的重叠（在 C 里）、③ 更小模型（不存在）。
