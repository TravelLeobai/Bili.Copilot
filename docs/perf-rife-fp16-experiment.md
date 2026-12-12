> 移植来源：perf/rife-fp16 @ 85b1466（原文路径 tools/patches/README-rife-fp16-experiment.md），正文逐字保留，仅加本行注记。

# RIFE 模型精度与形状实验（Layer-1：隔离 ORT + DirectML）

环境：RTX 3070 Laptop，onnxruntime-directml **1.24.4**，Windows Python 3.14，模型取自
`Assets/libmpv/x64/models`（v4.17-lite 10.03MB / v4.25 21.67MB）。

## 一、FP32 基线（输入 [1,11,H,W]，DmlExecutionProvider，12 次取中位数）

| 模型 | 输入 | 动态轴 | 固定形状 | 中位耗时 |
|---|---|---|---|---|
| v4.17-lite | 1088×1920 | ✅ | | 86.6 ms |
| v4.17-lite | 1088×1920 | | ✅ | 87.0 ms |
| v4.17-lite | 1088×1248 | ✅ | | 57.7 ms |
| v4.17-lite | 1088×1248 | | ✅ | 55.8 ms |
| v4.25 | 1088×1920 | ✅ | | 94.3 ms |
| v4.25 | 1088×1920 | | ✅ | 93.5 ms |

**结论**：固定形状（`AddFreeDimensionOverrideByName`）只带来 0–4% 收益，
动态轴不是主要开销（与社区 issue #14550 里 LLM 的情况不同，这个模型的 Shape 链很浅）。

## 二、FP16：两条路都失败

1. `onnxruntime.transformers.float16.convert_float_to_float16(keep_io_types=False)`
   → 生成的图 ORT 拒绝加载（INVALID_GRAPH），输出形状被推成常量 {1,3,32,32}。
2. `onnxconverter_common.float16.convert_float_to_float16(keep_io_types=True)`
   → 能加载能跑，但 DirectML 上 **2872 ms**（1088×1248）/ **4990 ms**（1088×1920），
   比 FP32 慢 33–50 倍。典型原因是插入的 Cast 让算子回退到 CPU 或触发 DML 逐算子拷贝。

**结论**：在这套 ORT+DirectML 版本上，自动转换出来的 FP16 模型不是「略慢」，是**不可用**。
要做 FP16 必须手工重写图（保留 GridSample/Resize 的 fp32 分支、按算子挑精度），
并且需要先改 `vf_rife.c` 的 `validate_model_tensor`（目前硬性只接受 `FLOAT`）。
成本远高于本轮收益，暂不做。

## 三、mpv 内的三档实测（1242×1074 源 ~27.6fps，lite，×2，零拷贝全开，8 秒稳态）

| scale | 推理 | 对/秒 | 输出 fps |
|---|---|---|---|
| 1.000 | 34.1 ms | 21.8 | 48.6 |
| 0.667 | 20.9 ms | 26.8 | 60.0 |
| 0.500 | 12.1 ms | 27.6 | 58.3 |

按像素比 1.55 折算到 1920×1080：scale=1.0 ≈ 53 ms（预算 33.3 ms，**不够**），
0.667 ≈ 32 ms（贴线），0.5 ≈ 19 ms（有余量）。

## 四、结论

1920×1080 + scale=1.0 + 30→60 在这台机器 + 这两个模型上**达不到** A 级；
瓶颈是模型自身的 FP32 计算量（2.07MP / 帧对），不是同步、不是拷贝、不是形状。
要继续推进只能换更轻的模型或手工 FP16 重写图，两者都超出「不新增后端、不改模型语义」的范围。
