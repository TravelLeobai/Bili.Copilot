#!/usr/bin/env python3
"""Mixed-precision FP16 optimizer for RIFE ONNX models on DirectML.

Root-cause findings on why naive onnxconverter_common.float16.convert_float_to_float16
failed on DirectML (0x80070057 / INVALID_GRAPH / severe accuracy loss):
  1. DirectML init failure (MLOperatorAuthorImpl.cpp(2818) 0x80070057 E_INVALIDARG):
     convert_float_to_float16 populates graph.value_info with stale/incomplete
     shape entries (including dim_value=0 on dynamic H/W tensors). Clearing
     graph.value_info lets DirectML/ORT resolve exact shapes cleanly.
  2. ORT INVALID_GRAPH on Resize:
     Opset-16 Resize requires its `scales` input (index 2) to be tensor(float),
     not tensor(float16).
  3. 1080p GridSample sub-pixel precision collapse in FP16:
     Normalized grid coordinates are in [-1, 1], where FP16 ULP near +/-1.0 is
     2^-10 = 0.00097656 — nearly equal to 1 full pixel at W=1920 (2/1919 = 0.001042).
     Keeping grid-coordinate arithmetic, GridSample, and final frame blending in
     FP32 while running all CNN Conv/ConvTranspose/LeakyRelu/DepthToSpace/Resize/Add
     layers in FP16 preserves ~67 dB PSNR vs FP32.
"""

from __future__ import annotations

import argparse
import os
import sys
from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper


def fold_conv_beta(model: onnx.ModelProto) -> tuple[onnx.ModelProto, int]:
    """Fold `convblock/*/Conv * beta` constant multipliers into Conv weights/bias."""
    m = onnx.ModelProto()
    m.CopyFrom(model)

    inits = {t.name: t for t in m.graph.initializer}
    producers = {out: node for node in m.graph.node for out in node.output if out}
    consumers: dict[str, list[onnx.NodeProto]] = {}
    for node in m.graph.node:
        for inp in node.input:
            if inp:
                consumers.setdefault(inp, []).append(node)

    removed_nodes: set[str] = set()
    used_betas: set[str] = set()

    for node in m.graph.node:
        if node.op_type != "Mul" or "convblock" not in node.name or len(node.input) < 2:
            continue
        x_in, b_in = node.input[0], node.input[1]
        conv = producers.get(x_in)
        if (
            conv is not None
            and conv.op_type == "Conv"
            and len(consumers.get(x_in, [])) == 1
            and b_in in inits
        ):
            beta = numpy_helper.to_array(inits[b_in]).astype(np.float32)
            w_name = conv.input[1]
            w = numpy_helper.to_array(inits[w_name]).astype(np.float32)
            inits[w_name].CopyFrom(
                numpy_helper.from_array(w * beta.reshape(-1, 1, 1, 1), name=w_name)
            )
            if len(conv.input) > 2 and conv.input[2] in inits:
                bias_name = conv.input[2]
                bias = numpy_helper.to_array(inits[bias_name]).astype(np.float32)
                inits[bias_name].CopyFrom(
                    numpy_helper.from_array(bias * beta.reshape(-1), name=bias_name)
                )
            conv.output[0] = node.output[0]
            removed_nodes.add(node.name)
            used_betas.add(b_in)

    if removed_nodes:
        kept_nodes = [n for n in m.graph.node if n.name not in removed_nodes]
        del m.graph.node[:]
        m.graph.node.extend(kept_nodes)
        kept_inits = [t for t in m.graph.initializer if t.name not in used_betas]
        del m.graph.initializer[:]
        m.graph.initializer.extend(kept_inits)

    return m, len(removed_nodes)


def collect_fp32_nodes(model: onnx.ModelProto, keep_blend_fp32: bool = True) -> set[str]:
    """Identify warp/grid/IO/blend nodes that must remain FP32 for 1080p accuracy."""
    producers = {out: node for node in model.graph.node for out in node.output if out}
    fp32: set[str] = set()

    for node in model.graph.node:
        if node.op_type == "GridSample":
            fp32.add(node.name)
            # Grid coordinate chain: Reshape -> Mul -> Add -> Transpose -> GridSample
            tr = producers.get(node.input[1])
            if tr is not None:
                fp32.add(tr.name)
                add_node = producers.get(tr.input[0]) if tr.input else None
                if add_node is not None:
                    fp32.add(add_node.name)
                    for ain in add_node.input:
                        mul_node = producers.get(ain)
                        if mul_node is not None and mul_node.op_type == "Mul":
                            fp32.add(mul_node.name)
                            res_node = producers.get(mul_node.input[0])
                            if res_node is not None and res_node.op_type == "Reshape":
                                fp32.add(res_node.name)

            # Consumers of GridSample (Split -> Reshape_a/b, or final blend)
            for consumer in model.graph.node:
                if node.output[0] in consumer.input:
                    fp32.add(consumer.name)
                    if consumer.op_type == "Split" and keep_blend_fp32:
                        for out in consumer.output:
                            for cc in model.graph.node:
                                if out in cc.input:
                                    fp32.add(cc.name)

    for node in model.graph.node:
        if node.name in ("/Split", "/Reshape", "/Concat"):
            fp32.add(node.name)
        if keep_blend_fp32:
            if node.name in ("/Sigmoid", "/Sub") or any(
                o == "output" for o in node.output
            ):
                fp32.add(node.name)
            if node.op_type == "Mul" and any(
                producers.get(i) is not None and producers[i].op_type == "Sub"
                for i in node.input
            ):
                fp32.add(node.name)

    return fp32


def convert_mixed_fp16(
    model: onnx.ModelProto,
    fold_beta: bool = True,
    keep_blend_fp32: bool = True,
) -> tuple[onnx.ModelProto, dict[str, int]]:
    """Convert RIFE model to DirectML-compatible mixed-precision FP16."""
    folded_count = 0
    if fold_beta:
        model, folded_count = fold_conv_beta(model)
    else:
        copy = onnx.ModelProto()
        copy.CopyFrom(model)
        model = copy

    # Critical for DirectML: remove stale/partial value_info so ORT/DML doesn't
    # hit MLOperatorAuthorImpl.cpp(2818) 0x80070057 on dynamic dimensions.
    del model.graph.value_info[:]

    init_map = {t.name: t for t in model.graph.initializer}
    producers = {out: node for node in model.graph.node for out in node.output if out}
    fp32_nodes = collect_fp32_nodes(model, keep_blend_fp32=keep_blend_fp32)
    fp16_nodes = {
        n.name
        for n in model.graph.node
        if n.op_type != "Constant" and n.name not in fp32_nodes
    }

    init_used_fp16: set[str] = set()
    init_used_fp32: set[str] = set()
    for node in model.graph.node:
        is16 = node.name in fp16_nodes
        for inp in node.input:
            if inp in init_map and init_map[inp].data_type == TensorProto.FLOAT:
                (init_used_fp16 if is16 else init_used_fp32).add(inp)

    fp16_inits: dict[str, str] = {}
    new_inits: list[onnx.TensorProto] = []
    for t in model.graph.initializer:
        if t.name in init_used_fp16 and t.name not in init_used_fp32:
            arr = numpy_helper.to_array(t).astype(np.float16)
            new_inits.append(numpy_helper.from_array(arr, name=t.name))
        else:
            new_inits.append(t)
            if t.name in init_used_fp16:
                arr = numpy_helper.to_array(t).astype(np.float16)
                t16 = numpy_helper.from_array(arr, name=t.name + "_fp16")
                new_inits.append(t16)
                fp16_inits[t.name] = t16.name

    del model.graph.initializer[:]
    model.graph.initializer.extend(new_inits)

    tensor_is_fp16 = {
        out
        for node in model.graph.node
        if node.name in fp16_nodes
        for out in node.output
        if out
    }

    cast_cache: dict[tuple[str, bool], str] = {}
    new_nodes: list[onnx.NodeProto] = []
    cast_idx = 0

    for node in model.graph.node:
        if node.op_type == "Constant":
            new_nodes.append(node)
            continue

        is16 = node.name in fp16_nodes
        new_inputs: list[str] = []
        for idx, inp in enumerate(node.input):
            if not inp:
                new_inputs.append(inp)
                continue
            if inp in init_map:
                new_inputs.append(fp16_inits.get(inp, inp) if is16 else inp)
                continue

            prod = producers.get(inp)
            if prod is not None and prod.op_type == "Constant":
                val_attr = next((a for a in prod.attribute if a.name == "value"), None)
                # Opset-16 Resize roi/scales (idx >= 1) must stay tensor(float).
                if (
                    val_attr is not None
                    and val_attr.t.data_type == TensorProto.FLOAT
                    and is16
                    and not (node.op_type == "Resize" and idx >= 1)
                ):
                    key = (inp, True)
                    if key not in cast_cache:
                        cname = f"{inp}_to_fp16"
                        new_nodes.append(
                            helper.make_node(
                                "Cast",
                                [inp],
                                [cname],
                                name=f"cast_{cast_idx}",
                                to=TensorProto.FLOAT16,
                            )
                        )
                        cast_idx += 1
                        cast_cache[key] = cname
                    new_inputs.append(cast_cache[key])
                else:
                    new_inputs.append(inp)
                continue

            src_is_fp16 = inp in tensor_is_fp16
            if src_is_fp16 != is16:
                key = (inp, is16)
                if key not in cast_cache:
                    cname = f"{inp}_cast_{'16' if is16 else '32'}"
                    new_nodes.append(
                        helper.make_node(
                            "Cast",
                            [inp],
                            [cname],
                            name=f"cast_{cast_idx}",
                            to=(TensorProto.FLOAT16 if is16 else TensorProto.FLOAT),
                        )
                    )
                    cast_idx += 1
                    cast_cache[key] = cname
                new_inputs.append(cast_cache[key])
            else:
                new_inputs.append(inp)

        del node.input[:]
        node.input.extend(new_inputs)
        new_nodes.append(node)

    # Ensure all graph outputs stay FP32 (keep_io_types=True for vf_rife compatibility).
    for out in model.graph.output:
        if out.name in tensor_is_fp16:
            renamed = out.name + "_fp16"
            for node in new_nodes:
                for i, o in enumerate(node.output):
                    if o == out.name:
                        node.output[i] = renamed
            new_nodes.append(
                helper.make_node(
                    "Cast",
                    [renamed],
                    [out.name],
                    name=f"cast_{cast_idx}",
                    to=TensorProto.FLOAT,
                )
            )
            cast_idx += 1

    del model.graph.node[:]
    model.graph.node.extend(new_nodes)
    onnx.checker.check_model(model)

    stats = {
        "total_nodes": len(new_nodes),
        "fp16_nodes": len(fp16_nodes),
        "fp32_compute_nodes": len(fp32_nodes),
        "cast_nodes": cast_idx,
        "folded_betas": folded_count,
    }
    return model, stats


def verify_on_dml(src_path: Path, dst_path: Path, height: int, width: int) -> None:
    """Verify DirectML initialization, numerical accuracy vs FP32, and latency."""
    import time
    import onnxruntime as ort

    rng = np.random.default_rng(42)
    x = np.zeros((1, 11, height, width), dtype=np.float32)
    base = rng.uniform(0.0, 1.0, size=(1, 3, height // 4, width // 4)).astype(np.float32)
    img0 = np.repeat(np.repeat(base, 4, axis=2), 4, axis=3)
    img1 = np.roll(img0, shift=8, axis=3)
    x[:, 0:3] = img0
    x[:, 3:6] = img1
    x[:, 6:7] = 0.5
    x[:, 7:8] = np.linspace(-1.0, 1.0, width, dtype=np.float32)[None, None, None, :]
    x[:, 8:9] = np.linspace(-1.0, 1.0, height, dtype=np.float32)[None, None, :, None]
    x[:, 9:10] = 2.0 / (width - 1)
    x[:, 10:11] = 2.0 / (height - 1)

    def run_dml(model_path: Path) -> tuple[np.ndarray, float, float]:
        so = ort.SessionOptions()
        so.log_severity_level = 3
        so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
        sess = ort.InferenceSession(
            str(model_path), so, providers=[("DmlExecutionProvider", {"device_id": 0})]
        )
        provs = sess.get_providers()
        if "DmlExecutionProvider" not in provs:
            raise RuntimeError(f"DmlExecutionProvider not active: {provs}")

        iob = sess.io_binding()
        ort_x = ort.OrtValue.ortvalue_from_numpy(x, "dml", 0)
        ort_y = ort.OrtValue.ortvalue_from_shape_and_type(
            (1, 3, height, width), np.float32, "dml", 0
        )
        iob.bind_ortvalue_input("input", ort_x)
        iob.bind_ortvalue_output("output", ort_y)

        for _ in range(5):
            sess.run_with_iobinding(iob)
            iob.synchronize_outputs()

        times: list[float] = []
        for _ in range(15):
            t0 = time.perf_counter()
            sess.run_with_iobinding(iob)
            iob.synchronize_outputs()
            times.append((time.perf_counter() - t0) * 1000.0)
        times.sort()
        p50 = times[len(times) // 2]
        p95 = times[min(len(times) - 1, int(len(times) * 0.95))]
        return ort_y.numpy(), p50, p95

    y_fp32, p50_32, p95_32 = run_dml(src_path)
    y_fp16, p50_16, p95_16 = run_dml(dst_path)

    diff = np.abs(y_fp16 - y_fp32)
    mae = float(diff.mean())
    max_err = float(diff.max())
    rmse = float(np.sqrt(np.mean(diff**2)))
    psnr = float(20.0 * np.log10(1.0 / max(rmse, 1e-12)))

    print(
        f"DML Verify {height}x{width}: "
        f"FP32 P50={p50_32:.2f}ms (P95={p95_32:.2f}ms) | "
        f"MixedFP16 P50={p50_16:.2f}ms (P95={p95_16:.2f}ms) | "
        f"Speedup={p50_32 / p50_16:.2f}x"
    )
    print(
        f"Accuracy vs FP32: MAE={mae:.6f} MaxAbs={max_err:.6f} "
        f"RMSE={rmse:.6f} PSNR={psnr:.2f} dB"
    )


def main() -> int:
    parser = argparse.ArgumentParser(description="Optimize RIFE ONNX to Mixed-FP16 for DirectML.")
    parser.add_argument("src", type=Path, help="Input FP32 RIFE ONNX path")
    parser.add_argument("dst", type=Path, help="Output Mixed-FP16 ONNX path")
    parser.add_argument("--no-fold-beta", action="store_true", help="Disable Conv*beta folding")
    parser.add_argument("--fp16-blend", action="store_true", help="Also run final blend in FP16")
    parser.add_argument("--verify", action="store_true", help="Run DML session & accuracy check")
    parser.add_argument("--height", type=int, default=1088, help="Verify height (16-aligned)")
    parser.add_argument("--width", type=int, default=1920, help="Verify width (16-aligned)")
    args = parser.parse_args()

    model = onnx.load(str(args.src))
    mixed, stats = convert_mixed_fp16(
        model,
        fold_beta=not args.no_fold_beta,
        keep_blend_fp32=not args.fp16_blend,
    )
    args.dst.parent.mkdir(parents=True, exist_ok=True)
    onnx.save(mixed, str(args.dst))

    src_mb = args.src.stat().st_size / (1024 * 1024)
    dst_mb = args.dst.stat().st_size / (1024 * 1024)
    print(
        f"Saved {args.dst} ({src_mb:.2f} MB -> {dst_mb:.2f} MB) | "
        f"nodes={stats['total_nodes']} (fp16={stats['fp16_nodes']}, "
        f"fp32={stats['fp32_compute_nodes']}, cast={stats['cast_nodes']}, "
        f"folded_beta={stats['folded_betas']})"
    )

    if args.verify:
        verify_on_dml(args.src, args.dst, args.height, args.width)

    return 0


if __name__ == "__main__":
    sys.exit(main())
