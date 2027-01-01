//! Homogeneous SIMD batch compute for danmaku track collision checks.
//!
//! Mirrors the exact rolling-track collision predicate in `danmaku.rs` (`rebuild_tracks`):
//! a lane `idx` is free for a candidate danmaku with `(start_ms, arrive_ms)` iff:
//! ```text
//! start_ms >= tail_entered_ms[idx] && arrive_ms >= exit_ms[idx]
//! ```
//!
//! Structure-of-Arrays (SoA) slices (`tail_entered_ms: &[u32]`, `exit_ms: &[u32]`) allow
//! comparing 4 lanes per instruction with SSE2 (baseline on all `x86_64`) or 8 lanes with AVX2
//! (runtime-dispatched), and 4 unsigned lanes natively with ARM64 NEON
//! (`#[cfg(target_arch = "aarch64")]`).
//!
//! Note: This module is additive and does **not** alter `bili_native_abi_version()` or existing
//! `danmaku.rs` behavior.

/// Scalar reference: finds the lowest index `i` where
/// `start_ms >= tail_entered_ms[i] && arrive_ms >= exit_ms[i]`.
#[inline]
pub fn find_first_free_rolling_track_scalar(
    tail_entered_ms: &[u32],
    exit_ms: &[u32],
    start_ms: u32,
    arrive_ms: u32,
) -> Option<usize> {
    let len = tail_entered_ms.len().min(exit_ms.len());
    for i in 0..len {
        if start_ms >= tail_entered_ms[i] && arrive_ms >= exit_ms[i] {
            return Some(i);
        }
    }
    None
}

/// Dispatched batch scan: finds the lowest index `i` where
/// `start_ms >= tail_entered_ms[i] && arrive_ms >= exit_ms[i]`.
#[inline]
pub fn find_first_free_rolling_track(
    tail_entered_ms: &[u32],
    exit_ms: &[u32],
    start_ms: u32,
    arrive_ms: u32,
) -> Option<usize> {
    #[cfg(target_arch = "x86_64")]
    {
        let len = tail_entered_ms.len().min(exit_ms.len());
        if len >= 8 && std::is_x86_feature_detected!("avx2") {
            // SAFETY: runtime feature check guaranteed AVX2 support.
            return unsafe {
                find_first_free_rolling_track_avx2(tail_entered_ms, exit_ms, start_ms, arrive_ms)
            };
        }
        if len >= 4 {
            // SAFETY: SSE2 is architecturally mandatory on all x86_64 targets.
            return unsafe {
                find_first_free_rolling_track_sse2(tail_entered_ms, exit_ms, start_ms, arrive_ms)
            };
        }
    }

    #[cfg(target_arch = "aarch64")]
    {
        let len = tail_entered_ms.len().min(exit_ms.len());
        if len >= 4 {
            // SAFETY: NEON is architecturally mandatory on AArch64 targets.
            return unsafe {
                find_first_free_rolling_track_neon(tail_entered_ms, exit_ms, start_ms, arrive_ms)
            };
        }
    }

    find_first_free_rolling_track_scalar(tail_entered_ms, exit_ms, start_ms, arrive_ms)
}

/// Scalar reference: writes `1` into `out_free[i]` iff candidate interval
/// `[cand_start[i], cand_end[i])` does **not** overlap the occupied interval `[occ_start, occ_end)`.
///
/// Half-open intervals do not overlap iff `cand_end[i] <= occ_start || cand_start[i] >= occ_end`
/// (empty candidate or occupied intervals never conflict).
#[inline]
pub fn can_place_batch_scalar(
    cand_start: &[u32],
    cand_end: &[u32],
    occ_start: u32,
    occ_end: u32,
    out_free: &mut [u8],
) -> usize {
    let len = cand_start.len().min(cand_end.len()).min(out_free.len());
    if occ_end <= occ_start {
        out_free[..len].fill(1);
        return len;
    }

    for i in 0..len {
        let s = cand_start[i];
        let e = cand_end[i];
        out_free[i] = u8::from(e <= s || e <= occ_start || s >= occ_end);
    }
    len
}

/// Dispatched batch interval non-overlap check matching [`can_place_batch_scalar`].
#[inline]
pub fn can_place_batch(
    cand_start: &[u32],
    cand_end: &[u32],
    occ_start: u32,
    occ_end: u32,
    out_free: &mut [u8],
) -> usize {
    let len = cand_start.len().min(cand_end.len()).min(out_free.len());
    if occ_end <= occ_start {
        out_free[..len].fill(1);
        return len;
    }

    #[cfg(target_arch = "x86_64")]
    {
        if len >= 8 && std::is_x86_feature_detected!("avx2") {
            // SAFETY: runtime feature check guaranteed AVX2 support.
            return unsafe {
                can_place_batch_avx2(cand_start, cand_end, occ_start, occ_end, out_free)
            };
        }
        if len >= 4 {
            // SAFETY: SSE2 is baseline on all x86_64 targets.
            return unsafe {
                can_place_batch_sse2(cand_start, cand_end, occ_start, occ_end, out_free)
            };
        }
    }

    #[cfg(target_arch = "aarch64")]
    {
        if len >= 4 {
            // SAFETY: NEON is baseline on AArch64 targets.
            return unsafe {
                can_place_batch_neon(cand_start, cand_end, occ_start, occ_end, out_free)
            };
        }
    }

    can_place_batch_scalar(cand_start, cand_end, occ_start, occ_end, out_free)
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "sse2")]
unsafe fn find_first_free_rolling_track_sse2(
    tail_entered_ms: &[u32],
    exit_ms: &[u32],
    start_ms: u32,
    arrive_ms: u32,
) -> Option<usize> {
    use core::arch::x86_64::*;

    let len = tail_entered_ms.len().min(exit_ms.len());
    let sign = _mm_set1_epi32(i32::MIN);
    let start_s = _mm_set1_epi32((start_ms ^ 0x8000_0000) as i32);
    let arrive_s = _mm_set1_epi32((arrive_ms ^ 0x8000_0000) as i32);

    let mut i = 0usize;
    while i + 4 <= len {
        // Unsigned `a >= b` across full u32 range == signed `!((b^SIGN) > (a^SIGN))`.
        let tail_v = _mm_loadu_si128(tail_entered_ms.as_ptr().add(i) as *const __m128i);
        let exit_v = _mm_loadu_si128(exit_ms.as_ptr().add(i) as *const __m128i);
        let tail_s = _mm_xor_si128(tail_v, sign);
        let exit_s = _mm_xor_si128(exit_v, sign);
        let blocked = _mm_or_si128(
            _mm_cmpgt_epi32(tail_s, start_s),
            _mm_cmpgt_epi32(exit_s, arrive_s),
        );
        let blocked_mask = _mm_movemask_ps(_mm_castsi128_ps(blocked));
        let free_mask = (!blocked_mask) & 0xF;
        if free_mask != 0 {
            return Some(i + free_mask.trailing_zeros() as usize);
        }
        i += 4;
    }

    find_first_free_rolling_track_scalar(&tail_entered_ms[i..len], &exit_ms[i..len], start_ms, arrive_ms)
        .map(|off| i + off)
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn find_first_free_rolling_track_avx2(
    tail_entered_ms: &[u32],
    exit_ms: &[u32],
    start_ms: u32,
    arrive_ms: u32,
) -> Option<usize> {
    use core::arch::x86_64::*;

    let len = tail_entered_ms.len().min(exit_ms.len());
    let sign = _mm256_set1_epi32(i32::MIN);
    let start_s = _mm256_set1_epi32((start_ms ^ 0x8000_0000) as i32);
    let arrive_s = _mm256_set1_epi32((arrive_ms ^ 0x8000_0000) as i32);

    let mut i = 0usize;
    while i + 8 <= len {
        let tail_v = _mm256_loadu_si256(tail_entered_ms.as_ptr().add(i) as *const __m256i);
        let exit_v = _mm256_loadu_si256(exit_ms.as_ptr().add(i) as *const __m256i);
        let tail_s = _mm256_xor_si256(tail_v, sign);
        let exit_s = _mm256_xor_si256(exit_v, sign);
        let blocked = _mm256_or_si256(
            _mm256_cmpgt_epi32(tail_s, start_s),
            _mm256_cmpgt_epi32(exit_s, arrive_s),
        );
        let blocked_mask = _mm256_movemask_ps(_mm256_castsi256_ps(blocked));
        let free_mask = (!blocked_mask) & 0xFF;
        if free_mask != 0 {
            return Some(i + free_mask.trailing_zeros() as usize);
        }
        i += 8;
    }

    find_first_free_rolling_track_sse2(&tail_entered_ms[i..len], &exit_ms[i..len], start_ms, arrive_ms)
        .map(|off| i + off)
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "sse2")]
unsafe fn can_place_batch_sse2(
    cand_start: &[u32],
    cand_end: &[u32],
    occ_start: u32,
    occ_end: u32,
    out_free: &mut [u8],
) -> usize {
    use core::arch::x86_64::*;

    let len = cand_start.len().min(cand_end.len()).min(out_free.len());
    let sign = _mm_set1_epi32(i32::MIN);
    let occ_start_s = _mm_set1_epi32((occ_start ^ 0x8000_0000) as i32);
    let occ_end_s = _mm_set1_epi32((occ_end ^ 0x8000_0000) as i32);

    let mut i = 0usize;
    while i + 4 <= len {
        let s_s = _mm_xor_si128(_mm_loadu_si128(cand_start.as_ptr().add(i) as *const __m128i), sign);
        let e_s = _mm_xor_si128(_mm_loadu_si128(cand_end.as_ptr().add(i) as *const __m128i), sign);

        // Non-empty overlapping iff (e > s) && (e > occ_start) && (occ_end > s).
        let overlap = _mm_and_si128(
            _mm_cmpgt_epi32(e_s, s_s),
            _mm_and_si128(
                _mm_cmpgt_epi32(e_s, occ_start_s),
                _mm_cmpgt_epi32(occ_end_s, s_s),
            ),
        );
        let free_mask = (!_mm_movemask_ps(_mm_castsi128_ps(overlap))) & 0xF;
        out_free[i] = (free_mask & 1) as u8;
        out_free[i + 1] = ((free_mask >> 1) & 1) as u8;
        out_free[i + 2] = ((free_mask >> 2) & 1) as u8;
        out_free[i + 3] = ((free_mask >> 3) & 1) as u8;
        i += 4;
    }

    let _ = can_place_batch_scalar(
        &cand_start[i..len],
        &cand_end[i..len],
        occ_start,
        occ_end,
        &mut out_free[i..len],
    );
    len
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn can_place_batch_avx2(
    cand_start: &[u32],
    cand_end: &[u32],
    occ_start: u32,
    occ_end: u32,
    out_free: &mut [u8],
) -> usize {
    use core::arch::x86_64::*;

    let len = cand_start.len().min(cand_end.len()).min(out_free.len());
    let sign = _mm256_set1_epi32(i32::MIN);
    let occ_start_s = _mm256_set1_epi32((occ_start ^ 0x8000_0000) as i32);
    let occ_end_s = _mm256_set1_epi32((occ_end ^ 0x8000_0000) as i32);

    let mut i = 0usize;
    while i + 8 <= len {
        let s_s = _mm256_xor_si256(
            _mm256_loadu_si256(cand_start.as_ptr().add(i) as *const __m256i),
            sign,
        );
        let e_s = _mm256_xor_si256(
            _mm256_loadu_si256(cand_end.as_ptr().add(i) as *const __m256i),
            sign,
        );

        let overlap = _mm256_and_si256(
            _mm256_cmpgt_epi32(e_s, s_s),
            _mm256_and_si256(
                _mm256_cmpgt_epi32(e_s, occ_start_s),
                _mm256_cmpgt_epi32(occ_end_s, s_s),
            ),
        );
        let free_mask = (!_mm256_movemask_ps(_mm256_castsi256_ps(overlap))) & 0xFF;
        for lane in 0..8 {
            out_free[i + lane] = ((free_mask >> lane) & 1) as u8;
        }
        i += 8;
    }

    let _ = can_place_batch_sse2(
        &cand_start[i..len],
        &cand_end[i..len],
        occ_start,
        occ_end,
        &mut out_free[i..len],
    );
    len
}

// Note: AArch64 NEON path uses native unsigned `vcgeq_u32` / `vcgtq_u32` comparisons (no sign-bit
// flip required). Not compiled/executed in this x86_64-only build host (`aarch64` target is not
// installed in local rustup).
#[cfg(target_arch = "aarch64")]
#[target_feature(enable = "neon")]
unsafe fn find_first_free_rolling_track_neon(
    tail_entered_ms: &[u32],
    exit_ms: &[u32],
    start_ms: u32,
    arrive_ms: u32,
) -> Option<usize> {
    use core::arch::aarch64::*;

    let len = tail_entered_ms.len().min(exit_ms.len());
    let start_v = vdupq_n_u32(start_ms);
    let arrive_v = vdupq_n_u32(arrive_ms);

    let mut i = 0usize;
    while i + 4 <= len {
        let tail_v = vld1q_u32(tail_entered_ms.as_ptr().add(i));
        let exit_v = vld1q_u32(exit_ms.as_ptr().add(i));
        let free_v = vandq_u32(vcgeq_u32(start_v, tail_v), vcgeq_u32(arrive_v, exit_v));
        if vmaxvq_u32(free_v) != 0 {
            let mut lanes = [0u32; 4];
            vst1q_u32(lanes.as_mut_ptr(), free_v);
            for (k, &mask) in lanes.iter().enumerate() {
                if mask != 0 {
                    return Some(i + k);
                }
            }
        }
        i += 4;
    }

    find_first_free_rolling_track_scalar(
        &tail_entered_ms[i..len],
        &exit_ms[i..len],
        start_ms,
        arrive_ms,
    )
    .map(|off| i + off)
}

#[cfg(target_arch = "aarch64")]
#[target_feature(enable = "neon")]
unsafe fn can_place_batch_neon(
    cand_start: &[u32],
    cand_end: &[u32],
    occ_start: u32,
    occ_end: u32,
    out_free: &mut [u8],
) -> usize {
    use core::arch::aarch64::*;

    let len = cand_start.len().min(cand_end.len()).min(out_free.len());
    let occ_start_v = vdupq_n_u32(occ_start);
    let occ_end_v = vdupq_n_u32(occ_end);
    let ones = vdupq_n_u32(1);

    let mut i = 0usize;
    while i + 4 <= len {
        let s_v = vld1q_u32(cand_start.as_ptr().add(i));
        let e_v = vld1q_u32(cand_end.as_ptr().add(i));
        let non_empty = vcgtq_u32(e_v, s_v);
        let overlap = vandq_u32(
            non_empty,
            vandq_u32(vcgtq_u32(e_v, occ_start_v), vcgtq_u32(occ_end_v, s_v)),
        );
        let free_mask = vandq_u32(vmvnq_u32(overlap), ones);
        let mut lanes = [0u32; 4];
        vst1q_u32(lanes.as_mut_ptr(), free_mask);
        out_free[i] = lanes[0] as u8;
        out_free[i + 1] = lanes[1] as u8;
        out_free[i + 2] = lanes[2] as u8;
        out_free[i + 3] = lanes[3] as u8;
        i += 4;
    }

    let _ = can_place_batch_scalar(
        &cand_start[i..len],
        &cand_end[i..len],
        occ_start,
        occ_end,
        &mut out_free[i..len],
    );
    len
}

#[cfg(test)]
mod tests {
    use super::*;

    fn next_u32(state: &mut u64) -> u32 {
        *state = state.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        (*state >> 32) as u32
    }

    #[test]
    fn find_first_free_rolling_track_edge_values() {
        let boundaries = [
            0u32,
            1,
            100,
            i32::MAX as u32,
            0x8000_0000,
            0x8000_0001,
            u32::MAX - 1,
            u32::MAX,
        ];

        for &start in &boundaries {
            for &arrive in &boundaries {
                let tail = [
                    u32::MAX,
                    0x8000_0001,
                    0x8000_0000,
                    i32::MAX as u32,
                    100,
                    1,
                    0,
                    0,
                    0,
                ];
                let exit = [
                    0,
                    u32::MAX,
                    0x8000_0000,
                    0x8000_0001,
                    100,
                    u32::MAX,
                    u32::MAX,
                    0x8000_0000,
                    0,
                ];
                let expected = find_first_free_rolling_track_scalar(&tail, &exit, start, arrive);
                let actual = find_first_free_rolling_track(&tail, &exit, start, arrive);
                assert_eq!(actual, expected, "start={start:#x}, arrive={arrive:#x}");
                #[cfg(target_arch = "x86_64")]
                {
                    let sse2 = unsafe {
                        find_first_free_rolling_track_sse2(&tail, &exit, start, arrive)
                    };
                    assert_eq!(sse2, expected, "sse2 start={start:#x}, arrive={arrive:#x}");
                    if std::is_x86_feature_detected!("avx2") {
                        let avx2 = unsafe {
                            find_first_free_rolling_track_avx2(&tail, &exit, start, arrive)
                        };
                        assert_eq!(avx2, expected, "avx2 start={start:#x}, arrive={arrive:#x}");
                    }
                }
            }
        }
    }

    #[test]
    fn find_first_free_rolling_track_every_position_matches_scalar() {
        for len in 0..=40 {
            let mut tail = vec![u32::MAX; len];
            let mut exit = vec![u32::MAX; len];
            assert_eq!(find_first_free_rolling_track(&tail, &exit, 500, 1000), None);
            for pos in 0..len {
                tail[pos] = 500;
                exit[pos] = 1000;
                let expected = find_first_free_rolling_track_scalar(&tail, &exit, 500, 1000);
                assert_eq!(expected, Some(pos));
                assert_eq!(
                    find_first_free_rolling_track(&tail, &exit, 500, 1000),
                    expected,
                    "len={len}, pos={pos}"
                );
                tail[pos] = u32::MAX;
                exit[pos] = u32::MAX;
            }
        }
    }

    #[test]
    fn find_first_free_rolling_track_randomized_differential() {
        let mut seed = 0x2026_1220_0001u64;
        for _ in 0..500 {
            let len = (next_u32(&mut seed) % 128) as usize;
            let tail: Vec<u32> = (0..len).map(|_| next_u32(&mut seed) % 10_000).collect();
            let exit: Vec<u32> = (0..len).map(|_| next_u32(&mut seed) % 10_000).collect();
            let start = next_u32(&mut seed) % 10_000;
            let arrive = start.saturating_add(next_u32(&mut seed) % 6_000);

            let expected = find_first_free_rolling_track_scalar(&tail, &exit, start, arrive);
            let actual = find_first_free_rolling_track(&tail, &exit, start, arrive);
            assert_eq!(actual, expected);
        }
    }

    #[test]
    fn can_place_batch_matches_scalar_on_edges_and_random() {
        let starts = [0u32, 5, 10, 10, 15, 20, 0x7FFF_FFFF, 0x8000_0000, u32::MAX - 5, u32::MAX];
        let ends = [0u32, 10, 10, 20, 12, 25, 0x8000_0005, 0x8000_0001, u32::MAX, 5];

        for &(occ_s, occ_e) in &[
            (0u32, 0u32),
            (10, 10),
            (20, 10),
            (10, 20),
            (0, u32::MAX),
            (0x7FFF_FFFE, 0x8000_0002),
            (u32::MAX - 3, u32::MAX),
        ] {
            let mut expected = vec![99u8; starts.len()];
            let mut actual = vec![99u8; starts.len()];
            can_place_batch_scalar(&starts, &ends, occ_s, occ_e, &mut expected);
            can_place_batch(&starts, &ends, occ_s, occ_e, &mut actual);
            assert_eq!(actual, expected, "occ=[{occ_s:#x}, {occ_e:#x})");

            #[cfg(target_arch = "x86_64")]
            {
                let mut sse2 = vec![99u8; starts.len()];
                unsafe {
                    can_place_batch_sse2(&starts, &ends, occ_s, occ_e, &mut sse2);
                }
                assert_eq!(sse2, expected, "sse2 occ=[{occ_s:#x}, {occ_e:#x})");
                if std::is_x86_feature_detected!("avx2") {
                    let mut avx2 = vec![99u8; starts.len()];
                    unsafe {
                        can_place_batch_avx2(&starts, &ends, occ_s, occ_e, &mut avx2);
                    }
                    assert_eq!(avx2, expected, "avx2 occ=[{occ_s:#x}, {occ_e:#x})");
                }
            }
        }

        let mut seed = 0xCAFE_BABE_1234u64;
        for _ in 0..300 {
            let len = (next_u32(&mut seed) % 64) as usize;
            let cand_s: Vec<u32> = (0..len).map(|_| next_u32(&mut seed)).collect();
            let cand_e: Vec<u32> = (0..len).map(|_| next_u32(&mut seed)).collect();
            let occ_s = next_u32(&mut seed);
            let occ_e = next_u32(&mut seed);
            let mut expected = vec![0u8; len];
            let mut actual = vec![0u8; len];
            can_place_batch_scalar(&cand_s, &cand_e, occ_s, occ_e, &mut expected);
            can_place_batch(&cand_s, &cand_e, occ_s, occ_e, &mut actual);
            assert_eq!(actual, expected);
        }
    }
}
