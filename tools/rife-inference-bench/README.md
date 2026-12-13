# rife-inference-bench

RIFE 模型独立推理分段测量与 Mixed-FP16 优化工装（不依赖产品路径，不加新 NuGet 依赖）。

## 为什么存在

`vf_rife` 在 libmpv 内部，本仓库没有它的源码（见台账 t113 阶段 0）。要判断 33.3ms 目标差在哪，
只能先把「DML 跑这个图本身要多久」测出来，再谈滤镜层优化。

## 用法

```powershell
# 1. 生成 DirectML 兼容的 Mixed-FP16 模型（并校验精度与 DML 推理）
python optimize_fp16.py <src_fp32.onnx> <dst_fp16.onnx> --verify

# 2. 构建并运行 C# 基准（默认启用 OrtIoBinding）
dotnet build -c Release
dotnet bin/Release/net11.0/rife-lab.dll <model.onnx> [H=1088] [W=1920] [--dml-out] [--compare <fp32.onnx>]
# 其他选项: --no-iobind | --cpu | --gpu <id> | --warmup <N> | --iters <N>
```

引用的是仓库产物目录里的 `Microsoft.ML.OnnxRuntime.dll`，运行时需要把
`Assets/libmpv/x64/{onnxruntime.dll, DirectML.dll, onnxruntime_providers_shared.dll}` 放到输出目录旁。

## 根因诊断：为什么 `to_fp16.py` 之前在 DirectML 初始化失败

`onnxconverter_common.float16.convert_float_to_float16(m, keep_io_types=True)` 在本图上会踩三个坑：
1. **DirectML 会话初始化 `0x80070057` (`E_INVALIDARG`, `MLOperatorAuthorImpl.cpp(2818)`)**：
   自动转换器向动态尺寸图写入了含 `dim_value=0` / 类型不一致的 `graph.value_info`。清空 `graph.value_info` 后 DirectML 即可正常推导并初始化。
2. **Opset 16 `Resize` 图校验失败 (`INVALID_GRAPH`)**：
   `Resize` 的 `scales` 输入（第 2 号输入）在 opset 16 中只接受 `tensor(float)`，被转成 `float16` 会直接拒载。
3. **1080p `GridSample` 网格坐标精度崩塌**：
   归一化采样网格在 `[-1, 1]` 区间，FP16 在 `1.0` 附近的 ULP 为 `2^-10 ≈ 0.000977`，已接近 1920 宽度下单像素步长（`2/1919 ≈ 0.001042`），导致 `GridSample` 坐标出现整像素级量化抖动（PSNR 跌到 ~29–33 dB）。

`optimize_fp16.py` 通过以下方式构造可运行的 **Mixed-FP16** 模型（`keep_io_types=True`，与 `vf_rife` 零改造兼容）：
- 折叠 `convblock/*/Conv * beta` 常数乘法到卷积权重与偏置（`rife_lite` 消掉 32 个 `Mul`，`rife` 消掉 40 个 `Mul`）；
- 所有 CNN 计算节点（`Conv`、`LeakyRelu`、`ConvTranspose`、残差 `Add`、`DepthToSpace`、`Resize` 数据流、`Concat` 等）转 FP16；
- 输入/输出、采样网格坐标算术、`GridSample`、`Resize` `scales` 与最终融合保留 FP32；
- 清空 `graph.value_info` 并通过 `onnx.checker.check_model`。

## 实测结论（2026-12-13，RTX 3070 Laptop，DirectML EP）

### 1. 纯模型推理（1088×1920，对齐要求：`H/W` 须为 16 的倍数，`1080` 直接 `E_INVALIDARG`，`vf_rife` 内置 `model-padding=32` 会补成 `1088`）

| 模型 | 体积 | 模式 | 推理 P50 | 推理 P95 | 最小 | 相对 FP32 精度（1088×1920） |
|---|---|---|---|---|---|---|
| `rife_lite` FP32 | 10.03 MB | Python DML IO-Bind (GPU→GPU) | 47.78 ms | 49.73 ms | 47.19 ms | 基线 |
| `rife_lite` Mixed-FP16 | 5.03 MB | Python DML IO-Bind (GPU→GPU) | **38.18 ms** | **39.91 ms** | **37.60 ms** | MAE=0.000180, MaxAbs=0.009971, **PSNR=67.01 dB** |
| `rife` FP32 | 21.67 MB | Python DML IO-Bind (GPU→GPU) | 55.16 ms | 56.83 ms | 54.26 ms | 基线 |
| `rife` Mixed-FP16 | 10.85 MB | Python DML IO-Bind (GPU→GPU) | **50.98 ms** | **54.34 ms** | **49.33 ms** | MAE=0.000179, MaxAbs=0.010475, **PSNR=67.49 dB** |
| `rife_lite` Mixed-FP16 | 5.03 MB | C# `rife-lab --dml-out` (含 92MB H2D) | 43.83 ms | 61.67 ms | 37.14 ms | MAE=0.000180, MaxAbs=0.010869, **PSNR=66.99 dB** |
| `rife` Mixed-FP16 | 10.85 MB | C# `rife-lab --dml-out` (含 92MB H2D) | 48.57 ms | 51.97 ms | 46.36 ms | MAE=0.000182, MaxAbs=0.014389, **PSNR=67.35 dB** |

### 2. 无头 `mpv.exe` 端到端实测（`1920×1080`，`bench-1080p.mp4`，`vf_rife` + DirectML 1.24.4）

| 用例 | `scale` | 路径 | infer P50 | infer P95 | 输出 fps |
|---|---|---|---|---|---|
| `rife_lite` FP32 | 1.0 (1080p) | zerocopy | 崩溃 `0xC0000005` (3/3) | — | — |
| `rife_lite` FP32 | 1.0 (1080p) | 保守 (nozc) | 83.40 ms | 141.39 ms | 9.94 fps |
| `rife_lite` Mixed-FP16 | 1.0 (1080p) | 保守 (nozc) | 66.51 ms | 79.83 ms | 19.17 fps |
| **`rife_lite` Mixed-FP16** | **1.0 (1080p)** | **zerocopy** | **42.49 ms** | **50.42 ms** | **46.40 fps**（无崩溃） |
| **`rife` Mixed-FP16** | **1.0 (1080p)** | **zerocopy** | **56.44 ms** | **71.34 ms** | **35.06 fps**（无崩溃） |
| `rife_lite` FP32 | 0.666 (720p) | zerocopy | 35.84 ms | 39.45 ms | 54.51 fps |
| **`rife_lite` Mixed-FP16** | **0.667 (720p)** | **zerocopy** | **26.54 ms** | **30.10 ms** | **60.05 fps**（≤ 33.3ms 达标） |

## 结论与硬件天花板

- **Mixed-FP16 显著收益**：体积减半（10.03→5.03 MB / 21.67→10.85 MB），精度与 FP32 几乎无损（PSNR ~67 dB），在 `vf_rife` 1080p `zerocopy` 下不再崩溃且达到 **42.49 ms**（比 FP32 保守路径提速 ~2x），在 720p 预处理档达到 **26.54 ms / 60.05 fps**（P95=30.10 ms < 33.3 ms）。
- **1080p `scale=1.0` 距 33.3 ms 的差距**：GPU 驻留纯算力已压到 ~38.18 ms（含 `vf_rife` 帧前后处理约 42.49 ms），在 RTX 3070 Laptop + DirectML 上仅靠无损精度转换已触及硬件带宽/内核上限；要进一步压进 33.3 ms 需要更低 FLOPs 的模型结构（减少全分辨率/半分辨率残差块深度或通道数）。

`to_fp16.py` 保留了原始自动转换脚本，用于对照复现旧问题。
