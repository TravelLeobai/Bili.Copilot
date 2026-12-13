# rife-inference-bench

RIFE 模型独立推理分段测量工装（不依赖产品路径，不加新 NuGet 依赖）。

## 为什么存在

`vf_rife` 在 libmpv 内部，本仓库没有它的源码（见台账 t113 阶段 0）。要判断 33.3ms 目标差在哪，
只能先把「DML 跑这个图本身要多久」测出来，再谈滤镜层优化。

## 用法

```powershell
dotnet build -c Release
dotnet bin/Release/net11.0/rife-lab.dll <model.onnx> [H=1080] [W=1920]
# 强制 CPU：=1
```

引用的是仓库产物目录里的 `Microsoft.ML.OnnxRuntime.dll`，运行时需要把
`Assets/libmpv/x64/{onnxruntime.dll, DirectML.dll, onnxruntime_providers_shared.dll}` 放到输出目录旁。

## 实测结论（2026-12-13，本机，负载约 70% 仅作相对比较）

| 输入 | DML 推理 | 说明 |
|---|---|---|
| rife_lite 512×512 | **13.46ms** | 基线 |
| rife_lite 1088×960 | 40.45ms | 半宽 |
| rife_lite 1088×1280 | 51.34ms | |
| **rife_lite 1088×1920** | **78.23ms** | ≈ 产品路径 79–83ms |
| **rife 1088×1920（完整版）** | **83.89ms** | 只比 lite 慢 7% |
| rife 1088×960 | 45.51ms | 完整版半宽 |
| rife_lite 1080×1920 | **失败** E_INVALIDARG | H 必须是 16 的倍数 |
| rife_lite_fp16 1088×1920 | **失败**（会话初始化阶段） | 自动 FP16 转换被 DML 拒绝 |

## 三条硬结论

1. **H 必须 16 对齐**：1080 直接 `E_INVALIDARG`（Mul 节点），1088 正常。这是形状约束，不是性能问题。
2. **推理耗时随像素线性**：960→40.45、1280→51.34、1920→78.23，比值接近 1:1.27:1.93。**拆块推理无收益**（两块 960 合计 ≈ 80.9ms ≈ 单块 78.23ms）。
3. **产品 79–83ms ≈ 纯 DML 推理 78.23ms** ⇒ `vf_rife` 的 C++ 开销几乎为零，瓶颈全在 DML 执行这个图。

## 对 33.3ms 目标的含义

现有 FP32 ONNX 模型 + DML 在本机的地板约 78–84ms；**完整版与 lite 在 1080p 上只差 7%（83.89 vs 78.23）**，说明换轻量模型同样救不了。要达标只能：
- 真正原生 FP16 导出的模型（**不是** `convert_float_to_float16` 自动转换——它在本图被 DML 拒绝）；
- 或更轻的模型结构 / 更少的输入通道（当前 11 通道 = 双帧 6 + 掩码/时间步等）。

`to_fp16.py` 保留了自动转换脚本，用于验证「自动转换不可行」这条结论。
