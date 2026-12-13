# RIFE 1080p 性能实验（t77）—— 结论：Failed（当前实现达不到 33.3ms）

> 目标：1080p（1920×1080）、`scale=1.0`、`multiplier=2`，单对推理 **≤ 33.3ms**（30→60fps 的预算）。
> 结论：**未达到**。原生 1080p 实测/外推都在 79–83ms 量级；把推理输入降到 720p（scale=0.666）才到 35.8ms，仍差 2.5ms，而且丢帧明显。
> 本文件只记录测量与判定，不改任何生产代码。

## 1. 测量装置（无头 mpv，可复跑）

- `mpv.exe` v0.42.0-dev（`E:\build-temp-dsh`），`vo=gpu-next`、`gpu-api=d3d11`、`hwdec=d3d11va`、`ao=null`、`loop-file=inf`
- 滤镜：应用同款 `vf_rife`（ONNX Runtime 1.24.4 + DirectML，onnxruntime.dll 随 mpv 加载）
- 采样：lua 每 100ms 读一次 `vf-metadata/bili-rife`（`last-infer-ms` / `total-pairs` / `output-fps`），写 CSV；**8s 采样窗口**（跳过前 3s warmup）
- GPU：采样期间每 300ms 起一次 `nvidia-smi --query-gpu=utilization.gpu` 取均值（RTX 3070 Laptop）
- 片源：① `head_myself_mp4_bg.mp4` 1242×1074 @30fps；② 由 ① 转出的 `bench-1080p.mp4` 1920×1080 @30fps

应用侧实际下发的滤镜参数（`Services/FrameInterpolationService.cs` 生成）：
```
@bili-rife:rife=enabled=yes:model-path=<onnx>:multiplier=<N>:gpu=<id>:scale=<目标高/源高>
  :scene-threshold=0.35:static-threshold=0.01:hdr-passthrough=yes
  [:nv12-input=yes:zerocopy=yes:zerocopy-output=yes:pack-shader=yes:unpack-shader=yes]
```

## 2. 测量结果（8s 窗口，30fps 源）

| 用例 | 源 | scale（推理输入） | 路径 | infer P50 | infer P95 | 输出 fps | 丢帧 | GPU |
|---|---|---|---|---|---|---|---|---|
| A  | 1242×1074 | 1.0（1242×1074） | zerocopy | **50.85 ms** | 57.52 | 35.44 | 5 | 69% |
| A2 | 1242×1074 | 1.0 | 保守（无 zerocopy） | 58.62 ms | 82.63 | 21.31 | 171 | — |
| B  | 1920×1080 | 1.0（1920×1080） | zerocopy | **崩溃 0xC0000005（3/3）** | — | — | — | — |
| B2 | 1920×1080 | 1.0 | 保守（无 zerocopy） | **83.40 ms** | 141.39 | 9.94 | 47 | — |
| C  | 1920×1080 | 0.666（1280×720） | zerocopy | **35.84 ms** | 39.45 | 54.51 | 364 | 62% |
| D  | 1920×1080 | 0.5（960×540） | zerocopy | 崩溃 0xC0000005（3/3） | — | — | — | — |
| E  | 1920×1080 | 0.333（640×360） | zerocopy | 崩溃 0xC0000005（1/1） | — | — | — | — |
| F  | 1920×1080 | 0.5 保守 | 保守 | 47.03 ms | 52.94 | 24.14 | 166 | — |
| G  | 1242×1074 | 1.0 | zerocopy + `rife.onnx`（完整模型） | 崩溃 0xC0000005（1/1） | — | — | — | — |

像素量换算：1920×1080 = 2.07 Mpx，是 1242×1074（1.33 Mpx）的 1.56 倍。A 的 50.85ms × 1.56 ≈ **79ms**，与 B2 实测 83.4ms 同一量级，说明 zerocopy 与保守路径在 1080p 上都不会逼近 33.3ms。

## 3. 逐条判定（本轮允许的四个方向）

1. **ORT 图优化 / 执行提供者调优 —— 在我们这层不可达。**
   ORT session 建在 mpv 的 `vf_rife` 里（onnxruntime 1.24.4 + DirectML 由滤镜自己加载），应用只下发上表那串滤镜参数；
   可用参数里没有 EP / graph-optimization-level / device-filter / enable-profiling 这类旋钮（`bogus-opt` 探测直接被拒：
   `Error parsing option bogus-opt (option not found)`）。要做只能改 mpv 的滤镜二进制 —— 不在本任务边界，也不推荐。
2. **预处理/后处理与推理重叠 —— 同样在滤镜内部。** 零拷贝三件套（`nv12-input` + `zerocopy` + `zerocopy-output` + `pack/unpack-shader`）
   已经是应用侧能给的极限配置；C# 侧没有第二个可重叠的同步点。对比 A/A2 可见零拷贝本身已经把中位数从 58.6 拉到 50.9ms。
3. **更小的模型变体 —— 仓库里没有。** 应用 `Assets/libmpv/x64/models` 只有 `rife.onnx`（22.7MB）与 `rife_lite.onnx`（10.5MB），
   lite 已经是最小的；完整模型在 1242×1074 上直接崩（G 例），不可能更快。更小的模型只能来自训练/转换，不在本轮范围。
4. **分辨率策略 —— 只能作为「用户可选降级」，且当前仍不达标。** `FrameInterpolationPreScale` 已经是用户设置：
   0.666（720p 推理）P50 35.84ms（差 2.5ms，且 8s 内丢 364 帧、输出 54.5fps 不足 60）；0.5 / 0.333 在 zerocopy 下直接崩（D/E），
   保守路径 47ms。**因此不能把它写成「1080p 达标」**，最多写成「720p 推理档在部分内容上接近 60fps」。

### 3.5 顺手排除的一条「看起来最像」的方向：opset / GridSample 掉到 CPU EP

社区里 RIFE+DirectML 慢到离谱的典型根因是：模型按 opset 20 导出，而 DirectML EP 只注册了 GridSample 的
opset 16–19 内核，于是整张图的 warp 掉到 CPU EP（外部实测 1080p 508ms/帧 vs 15ms；改为 opset 16 导出后
`rife4.6` 1080p fp16 73.8 → 38.3ms）。参考：
[NevermindNilas/TheAnimeScripter@6fe1fcf](https://github.com/NevermindNilas/TheAnimeScripter/commit/6fe1fcf0243b78cf7ca3ce4db9349ff41d78c140)、
[Veyra-NRVideo/RIFE_DIRECTML.md](https://github.com/Likely7/Veyra-NRVideo/blob/main/docs/RIFE_DIRECTML.md)。

**本仓库的模型已经在这条快路径上**，所以这个方向不成立：
```
python3 -c "import onnx; m=onnx.load('<Assets>/libmpv/x64/models/rife_lite.onnx'); print([(o.domain,o.version) for o in m.opset_import])"
→ [('', 16)]；GridSample 节点 4 个，整图 248 个节点
```
opset 16 + GridSample 原生注册 = 不会整段掉 CPU。也就是说「换个导出就能 3 倍」这条路在我们这里是关着的。

## 4. 附带发现（对播放器稳定性有意义）

- **1080p 源 + zerocopy 在本机无头环境里随机崩（0xC0000005，崩在 `vf_rife` 初始化后 1–2s 内）**：
  B/D/E/G 共 8 次尝试里 7 次崩，唯一成功的 C 用的是 1280×720 推理输入。
  同一份片源去掉 zerocopy 就稳定跑完（B2/F）。这与 t29/t33 记的「播放中增删滤镜/设备丢失」是同一类现象，
  建议 verifier 在真机上专门看「1080p 源 + 零拷贝 RIFE」是否也会整进程崩。
- 保守路径（无 zerocopy）的 P95 抖动极大（A2 82.6ms / B2 141.4ms），不适合做补帧。

## 5. 复跑方式

```powershell
# 工作目录 E:\build-temp-dsh；cfgbench/mpv.conf 里是 vo=gpu-next 等设置；bench.lua 每 100ms 采样写 CSV
$spec = "@bili-rife:rife=enabled=yes:model-path=models/rife_lite.onnx:multiplier=2:gpu=0:scale=1.000:scene-threshold=0.35:static-threshold=0.01:hdr-passthrough=yes:nv12-input=yes:zerocopy=yes:zerocopy-output=yes:pack-shader=yes:unpack-shader=yes"
Start-Process .\mpv.exe -ArgumentList "--config-dir=$PWD\cfgbench","--script=$PWD\bench.lua","--script-opts=out=$PWD\out.csv,spec=$spec,t0=3.0,dur=8.0","$PWD\bench-1080p.mp4"
# 采样窗口结束后 out.csv 为 t,infer,pairs,outfps,drops,srcfps；P50/P95 直接对 infer 列排序取分位
```

## 6. 判定

**Failed（当前）**：1080p、`scale=1.0`、`multiplier=2` 下，单对推理最快也是 79–83ms 量级，是 33.3ms 预算的 2.4 倍；
四个方向里 1/2 在我们这层不可达、3 没有更小模型可测、4 只能算用户可选降级且 720p 档仍差 2.5ms。
不造假：本轮没有达到目标，也没有引入任何生产代码改动。

---

## 7. 后续更新：Mixed-FP16 模型层攻坚结果（2026-12-13，`perf/rife-fp16-dml`）

通过 `tools/rife-inference-bench/optimize_fp16.py` 构造 **Mixed-FP16** 模型（折叠 `convblock` 的 `Conv*beta`、CNN 主体走 FP16、`GridSample`/网格坐标/融合保留 FP32、清空失效 `graph.value_info` 消除 DirectML `0x80070057`），在同机 RTX 3070 Laptop + 无头 `mpv.exe`（`vf_rife` + ORT 1.24.4 DirectML）重测：

| 用例 | 模型 | scale | 路径 | infer P50 | infer P95 | 输出 fps | 精度 vs FP32 (1088×1920) |
|---|---|---|---|---|---|---|---|
| B-fp16 | `rife_lite_fp16.onnx` (5.03 MB) | 1.0 (1080p) | zerocopy | **42.49 ms** | 50.42 ms | 46.40 | PSNR 66.99–67.01 dB (MAE 0.000180) |
| B2-fp16 | `rife_lite_fp16.onnx` | 1.0 (1080p) | 保守 (nozc) | 66.51 ms | 79.83 ms | 19.17 | 同上 |
| G-fp16 | `rife_fp16.onnx` (10.85 MB) | 1.0 (1080p) | zerocopy | **56.44 ms** | 71.34 ms | 35.06 | PSNR 67.35–67.49 dB (MAE 0.000182) |
| C-fp16 | `rife_lite_fp16.onnx` | 0.667 (720p) | zerocopy | **26.54 ms** | **30.10 ms** | **60.05** | 同上 |

- **关键突破**：1080p `scale=1.0` + `zerocopy` 不再崩溃且从 83.40ms 降至 **42.49 ms**（纯 DML GPU IO-Bind **38.18 ms**）；720p 预处理档已稳定跑满 **60.05 fps**（P95 30.10 ms ≤ 33.3 ms）。
- **诚实结论**：在保持 RIFE v4.25-lite 原有网络深度与分辨率（`scale=1.0`，1920×1080 padded 1920×1088）的前提下，RTX 3070 Laptop DirectML 上 Mixed-FP16 的实测稳态为 **42.49 ms**（纯 DML 计算 **38.18 ms**），仍高于 33.3 ms（30→60fps）硬预算，要进一步达标需更浅/更窄的轻量模型架构。