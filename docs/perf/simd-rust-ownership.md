# Track 4: SIMD Vector APIs, Rust Safe Triple-Buffer Ownership, ARM64 NEON & Rust BiliKernel Audit

Date: 2027-01-01
Repo: `E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2`
Host toolchain: `.NET 11.0.0` (SDK `11.0.100`, X64, SSE2=True, AVX2=True, AVX512F=False), `rustc 1.100.1` / `cargo 1.100.1` (`stable-x86_64-pc-windows-msvc` only; no `aarch64` target installed).

---

## 1. Repo-Wide SIMD Inventory

Existing production SIMD usages found across `src/`:
- **C# (`src/Desktop/BiliCopilot.UI/`)**
  - `Toolkits/DanmakuDensityCurveToolkit.cs`: `MaxCount` uses `Vector256.Unzip` (.NET 11) for horizontal max reduction.
  - `Services/Media/MediaSegmentIndex.cs`: `BuildCumulativeBytes` uses `Vector256.ConcatUpperLower` (.NET 11) for 4-wide `long` inclusive prefix sum.
  - `Controls/Danmaku/NativeDanmakuCanvas.cs`: `Mean` uses `Vector256.Dot` for `double` sum reduction.
  - `Toolkits/VectorApiSelfTest.cs`: differential self-test (`BILICOPILOT_VECTOR_SELFTEST=1`) covering `MaxCount` and `BuildCumulativeBytes`.
- **Rust (`src/Native/BiliCopilot.Native/src/`)**
  - `live.rs`: `#[cfg(target_arch = "x86_64")]` SIMD paths for Adler-32 and JSON string scanning.
  - `media_index.rs`: `#[cfg(target_arch = "x86_64")]` SIMD path.

---

## 2. Production Integrations Implemented

All changes stay strictly within Track 4 ownership plus the user-requested production wiring into `danmaku.rs`:

1. **Wait-free Safe Triple-Buffer Ownership (`src/Native/BiliCopilot.Native/src/triple_buffer.rs`)**
   - Distinct single-owner endpoints `TripleBufferWriter<T>` and `TripleBufferReader<T>` (`!Clone`, `!Sync` via `PhantomData<Cell<()>>`, `Send` when `T: Send`).
   - Packed `AtomicU8` mailbox (`bits 0..=1` = middle slot index in `0..=2`, `bit 2` = `DIRTY_BIT`).
   - **Ownership invariant**: at every instant, `{writer_idx, middle_idx, reader_idx} == {0, 1, 2}` (three strictly disjoint slots). Every transition is a single `Ordering::AcqRel` atomic `swap`:
     - Writer `publish()`: `Release` publishes writes in old back-buffer; `Acquire` synchronizes with the previous owner before overwriting the reclaimed slot.
     - Reader `try_acquire_latest()`: zero RMW when `!has_update()`; `AcqRel` swap when dirty (`Release` finishes reads on old front-buffer; `Acquire` synchronizes with writer's `Release` for zero torn reads).
   - **Drop safety**: verified via `DropTracked` counter that all 3 backing slots and overwritten temporaries are dropped exactly once.
   - **Non-breaking C# `SafeHandle` pairing design**: documented in module header (opaque `*mut SnapshotHandle` + caller-owned output struct copy, no dangling spans, no change to `bili_native_abi_version() == 1`).
   - **Wired into production `danmaku.rs`**: `BiliDanmakuEngine` now owns a `TripleBufferWriter<DanmakuLayoutSnapshot>` + `Option<TripleBufferReader<DanmakuLayoutSnapshot>>`, publishing an untorn layout snapshot (`epoch`, `seek_ms`, `assigned_count`, `max_duration_ms`, `active_lane_height`, `viewport_width`, `viewport_height`, `text_opacity`) on every `rebuild_tracks()` and `clear()`, with `take_layout_reader()` for cross-thread consumers and `latest_layout_snapshot()` for local reads.

2. **Homogeneous SIMD Danmaku Collision (`src/Native/BiliCopilot.Native/src/simd_danmaku.rs`)**
   - `find_first_free_rolling_track` (unsigned `u32` predicate `start_ms >= tail_entered_ms[i] && arrive_ms >= exit_ms[i]`):
     - `x86_64`: runtime-dispatched **AVX2** (8 lanes/step) -> baseline **SSE2** (4 lanes/step) using sign-bit XOR (`^ 0x8000_0000`) + `cmpgt_epi32` + `!movemask_ps` (exact across full `0..=u32::MAX`).
     - `aarch64`: **`#[cfg(target_arch = "aarch64")]` NEON** using native unsigned `vcgeq_u32` + `vandq_u32` + `vmaxvq_u32`.
     - Scalar reference fallback for tail/other arches.
   - `can_place_batch`: batch half-open interval non-overlap check with matching AVX2 / SSE2 / NEON / scalar paths.
   - **Wired into production `danmaku.rs`**: replaced AoS `Vec<RollingLaneState>` with SoA `lane_tail_entered_ms: Vec<u32>` + `lane_exit_ms: Vec<u32>` in `BiliDanmakuEngine`, calling `find_first_free_rolling_track` in all three rolling lane scans inside `rebuild_tracks()` (primary rolling zone, 75% vertical expansion zone, and `MODE_TOP` rolling fallback).
   - **ABI stability**: `bili_native_abi_version() == 1` and `bili_danmaku_abi_version() == 2` are completely unchanged.

3. **C# `.NET 11` `Vector256.Sqrt` + `Vector256.Zip` (`src/Desktop/BiliCopilot.UI/Toolkits/DanmakuDensityCurveToolkit.cs`)**
   - Deduplicated the peak-reduction + curve-point-packing loop shared by `TrySampleNative` and `SampleManagedOnly` into `BuildCurvePoints(...)`.
   - Uses `stackalloc int` (zero heap allocation for `pointCount <= MaxPointCount == 160`), `Vector256.Sqrt` (4 `double` sqrts per instruction), and `.NET 11` `Vector256.Zip` to interleave independent X/Y vectors directly into `[StructLayout(LayoutKind.Sequential)] Point[]`.
   - Uses division (`c / maxVec`) instead of reciprocal multiply so results are **bit-exact** (`bitMismatches=0`) with scalar `Math.Sqrt((double)count / max)`.

---

## 3. Measurements & Verification

### 3.1 C# `.NET 11` Standalone Benchmark (`scratch/SimdBench`)

Available `.NET 11` `Vector256` APIs confirmed via reflection on `net11.0`:
`ConcatLowerLower, ConcatLowerUpper, ConcatUpperLower, ConcatUpperUpper, CreateGeometricSequence, Dot, Reverse, Sqrt, Unzip, UnzipEven, UnzipOdd, Zip, ZipLower, ZipUpper`.
Note: no `F16C` intrinsic class exists in `System.Runtime.Intrinsics.X86` on this SDK (only `AvxVnniInt16`).

| Benchmark | Size | Scalar | Vectorized | Speedup | Status / Note |
|---|---:|---:|---:|---:|---|
| `MaxCount` (`Vector256.Unzip`) | 128 | 152.28 ns | 15.79 ns | **9.64×** | Already in `DanmakuDensityCurveToolkit.cs` |
| `MaxCount` (`Vector256.Unzip`) | 720 | 709.99 ns | 55.87 ns | **12.71×** | Beats manual `Vector128.Max` extract (61.43 ns) |
| `MaxCount` (`Vector256.Unzip`) | 4096 | 3,884.23 ns | 316.94 ns | **12.26×** | Beats manual `Vector128.Max` extract (431.27 ns) |
| `MaxCount` (`Vector256.Unzip`) | 8641 | 10,602.71 ns | 655.03 ns | **16.19×** | Beats manual `Vector128.Max` extract (1,212.29 ns) |
| `CurveSqrtZip` (`Vector256.Sqrt` + `Zip`) | 160 | 621.20 ns | 242.52 ns | **2.56×** | **Integrated into `DanmakuDensityCurveToolkit.cs`** (`bitMismatches=0`) |
| `Mean` (`Vector256.Dot`) | 60 | 41.36 ns | 12.64 ns | **3.27×** | Already in `NativeDanmakuCanvas.cs` |
| `Mean` (`Vector256.Dot`) | 240 | 187.48 ns | 43.40 ns | **4.32×** | Already in `NativeDanmakuCanvas.cs` |
| `Mean` (`Vector256.Dot`) | 1024 | 867.33 ns | 203.10 ns | **4.27×** | Already in `NativeDanmakuCanvas.cs` |
| `PrefixSum` (`Vector256.ConcatUpperLower`) | 64 | 59.26 ns | 68.67 ns | **0.86×** | **Regression** in `MediaSegmentIndex.cs` (loop-carried `carry` + `GetElement(3)` + cross-lane `Shuffle`) |
| `PrefixSum` (`Vector256.ConcatUpperLower`) | 512 | 316.16 ns | 609.29 ns | **0.52×** | **Regression** (~1.9× slower than scalar) |
| `PrefixSum` (`Vector256.ConcatUpperLower`) | 4096 | 2,776.67 ns | 5,171.85 ns | **0.54×** | **Regression** — recommend parent revert `BuildCumulativeBytes` to scalar (outside Track 4 ownership) |
| `DarkPx` (Q12 luminance `Vector256<int>`) | 3,000 | 5,894.48 ns | 568.86 ns | **10.36×** | Candidate follow-up for `ImageColorAnalyzer.cs` (outside Track 4 ownership) |
| `DarkPx` (Q12 luminance `Vector256<int>`) | 129,600 | 268,534.60 ns | 27,868.20 ns | **9.64×** | 480×270 thumbnail scan |
| `HalfPack` / `HalfUnpack` (scalar FP16) | 4096 | 3,638.5 / 2,773.4 ns | N/A | — | No `F16C` class in `System.Runtime.Intrinsics.X86`; no current FP16 buffer in repo |

Where `.NET 11` APIs **do not** currently fit in production:
- `Vector256.CreateGeometricSequence`: no geometric-series hot loop exists in the repo (alpha/blur curves use scalar HLSL or small fixed arrays).
- `Vector256.Reverse`: repo `.Reverse()` usages are all LINQ/queue reversals of reference strings (`RecentEventQueue`, `SessionLogs`), not homogeneous numeric arrays.
- `Half` FP16 batch conversion: no FP16 image/audio buffer exists in C# hot paths, and `System.Runtime.Intrinsics.X86` does not expose `F16C` on this SDK.

### 3.2 `tests/BiliCopilot.Danmaku.Tests` (Release)

- Result: **all 5 suites PASS** (`DANMAKU_TEST_EXIT=0`), including:
  - `[PASS] 密度曲线：200 组随机数据原生分桶与托管分桶逐点完全一致` (exercises our edited `DanmakuDensityCurveToolkit.BuildCurvePoints` directly).
  - `[PASS] 持久化引擎：轨道分配 / 碰撞不重叠 / 过滤 / Seek 重建 / 二分窗口查询`.
  - Note: this test copies the existing `src/Native/BiliCopilot.Native/target/release/bilicopilot_native.dll`; parent should rebuild the release DLL before running the full app smoke test so the new `danmaku.rs` SoA + triple-buffer changes are included in the packaged binary.

### 3.3 Rust Tests (`src/Native/BiliCopilot.Native`)

- Debug `cargo test --lib`: **96 passed; 0 failed** (0.06s, `CARGO_EXIT=0`), 0 warnings after adding `#[allow(dead_code)]` on `DropTracked`.
- Release `cargo test --release --lib`: **96 passed; 0 failed** (0.06s, `CARGO_REL_EXIT=0`), 0 warnings. Caught and fixed a test-only race in `high_freq_producer_slow_consumer_drops_cleanly_without_stalling` (when consumer happened to observe the final published frame right before setting `stop`, asserting `produced > last` panicked; fixed to assert `produced > observed_updates` and conditionally acquire the tail frame to verify `last == produced`).
- Covers:
  - All existing `danmaku`, `danmaku_pb`, `dash`, `json_fast`, `jump_time`, `kernel`, `live`, `media_index`, and range math tests.
  - `danmaku::tests::layout_snapshot_triple_buffer_streams_cross_thread_without_tearing`.
  - `simd_danmaku::tests::*` (boundary values including `0`, `i32::MAX`, `0x8000_0000`, `u32::MAX`, every free-lane position, randomized differential tests comparing scalar vs SSE2 vs AVX2).
  - `triple_buffer::tests::*` (disjointness invariant, overwrite semantics, non-`Clone`, `Send + !Sync`, 200k-frame multi-threaded stress test verifying strict monotonicity and zero tearing, slow consumer stall-freedom, exact-once `Drop`).

---

## 4. ARM64 NEON Status

- `simd_danmaku.rs` implements native unsigned `vcgeq_u32` / `vcgtq_u32` / `vmaxvq_u32` NEON paths under `#[cfg(target_arch = "aarch64")]`.
- **Verification limitation (honest)**: this host only has `x86_64-pc-windows-msvc` installed in `D:\rust\rustup`. The ARM64 NEON paths have **not** been cross-compiled or executed on ARM64 hardware here; run `rustup target add aarch64-pc-windows-msvc` (or Linux/macOS ARM64 CI) to compile-check and test them.

---

## 5. Rust `BiliKernel` (`bili-kernel-rs` / `kernel.rs`) Coverage Audit

Currently bridged in `src/Native/BiliCopilot.Native/src/kernel.rs` (ABI v2, with `bilicopilot_kernel_cancel`) and `src/Desktop/BiliCopilot.UI/Services/Kernel/RustKernelBridge.cs`:
- Search: `hot_search`, `search_suggest` (+ cancellable), `search_video` (+ cancellable)
- Video: `video_info`, `video_info_by_aid`, `video_detail_data`, `video_detail_composite` (+ cancellable), `video_related`, `video_tags`, `video_operation`, `video_relation`, `video_progress`
- Account/User: `my_profile` (`nav` + `account_card`), `user_card`

Concrete next high-value endpoints to migrate into Rust (in priority order):
1. **Already defined in `bili-kernel-rs/src/apis.rs` & `services/` (lowest effort, highest readiness)**
   - `AuthService` (`get_qr_code`, `wait_scan`) — removes duplicate QR auth polling plumbing from C#.
   - `UserService::get_my_info` / `get_my_profile` — already implemented in `services/user.rs`; currently `kernel.rs` manually combines `get_nav` + `get_account_card`.
   - `DownloadService` (`download`, `download_part`, `download_audio_only`, `download_cover`, `download_danmaku`) — already exists in `services/download.rs`, zero FFI exposure today.
2. **Constants already in `bili-kernel-rs/src/apis.rs` (need service + FFI bridge)**
   - **History / View-later / Favorite read paths**: `view_later::LIST`, `favorite::LIST`, `favorite::VIDEO_GALLERY`, `favorite::VIDEO_DELTA` — read-only, JSON REST, low risk for fallback.
   - **Unread/message feeds**: `message::UNREAD`, `message::LIKE`, `message::AT`, `message::REPLY` — periodic polling; moving off managed HTTP reduces GC churn.
   - **Video online viewer & pages**: `media::ONLINE_VIEWER`, `media::VIDEO_PAGES` — lightweight read-only endpoints complementary to `video_detail_composite`.
   - **Account space/cursor & relation reads**: `account::SPACE`, `account::VIDEO_CURSOR`, `account::RELATION`.
3. **Recommended architectural upgrade for `kernel.rs`**
   - Add `*_cancellable` variants for `video_related`, `video_tags`, `video_progress`, and `my_profile` (currently only `search_suggest`, `search_video`, and `video_detail_composite` support native cancellation).
   - Keep `write`/mutation endpoints (`MODIFY_RELATION`, `view_later::ADD/DELETE/CLEAR`) gated until idempotency/no-retry-on-fallback rules are enforced in C#.
