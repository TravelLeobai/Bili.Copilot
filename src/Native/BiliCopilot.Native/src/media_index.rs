//! 媒体索引与增量区间引擎（MP4 Box 扫描 / SIDX 解析与时间映射 / 持久化增量区间索引）。
//!
//! 设计要点：
//! - 纯 `std`，零外部 crate 依赖；
//! - 全部 `extern "C"` 导出函数包在 [`crate::guard`]（`catch_unwind`）中，panic 绝不跨越 FFI；
//! - 句柄通过 `Box::into_raw` / `Box::from_raw` 转移，托管侧用 `SafeHandle` 兜底释放，杜绝内存泄漏。

use core::panic::AssertUnwindSafe;
use core::ptr;
use core::slice;
use std::panic::catch_unwind;

use crate::{end_exclusive, guard, BRange, ERR_CAPACITY, ERR_NULL, ERR_PANIC};

/// 非法参数（例如 `block_size <= 0`）。
pub const ERR_INVALID_ARG: i64 = -4;
/// 数据格式非法（例如盒长度越界 / SIDX 版本不支持 / timescale 为 0）。
pub const ERR_FORMAT: i64 = -5;
/// 未找到目标盒（例如缓冲区中没有 `sidx`）。
pub const ERR_NOT_FOUND: i64 = -6;

/// 扫描标志：仅扫描当前层级（顶层盒）。
pub const MP4_SCAN_TOP_LEVEL: u32 = 0;
/// 扫描标志：递归进入常见 ISO-BMFF 容器盒（`moov`/`trak`/`mdia`/`minf`/`stbl`/`mvex`/`moof`/`traf` 等）。
pub const MP4_SCAN_RECURSIVE: u32 = 1;

const MAX_BOX_SCAN_DEPTH: usize = 16;

/// 扫描到的 MP4 Box 元信息，与托管侧 `Mp4BoxNative` 逐字段对齐（24 字节，8 字节对齐）。
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Mp4BoxInfo {
    pub fourcc: [u8; 4],
    pub header_size: u32,
    pub offset: u64,
    pub size: u64,
}

const _: () = assert!(core::mem::size_of::<Mp4BoxInfo>() == 24);
const _: () = assert!(core::mem::align_of::<Mp4BoxInfo>() == 8);

/// 解析后的 SIDX 元信息，与托管侧 `SidxInfoNative` 逐字段对齐。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct BiliSidxInfo {
    pub version: u32,
    pub timescale: u32,
    pub reference_count: u32,
    pub nested_index_count: u32,
    pub reference_id: u64,
    pub earliest_presentation_time: u64,
    pub first_offset: u64,
    pub total_bytes: u64,
    pub total_duration_seconds: f64,
}

const _: () = assert!(core::mem::size_of::<BiliSidxInfo>() == 56);
const _: () = assert!(core::mem::align_of::<BiliSidxInfo>() == 8);

/// SIDX 持久化索引句柄：保存每个子段的字节大小及时间/字节前缀和，支持 O(log n) 映射查询。
pub struct BiliSidxIndex {
    info: BiliSidxInfo,
    sizes: Vec<u64>,
    cumulative_seconds: Vec<f64>,
    cumulative_bytes: Vec<u64>,
}

/// 持久化增量缓存区间索引：维护已排序且互不相接、不相邻的 `[start, start+len)` 合并区间表。
pub struct BiliRangeIndex {
    ranges: Vec<BRange>,
}

/// 媒体索引引擎 ABI 版本；与托管侧 `NativeMediaIndex` 核对。
#[no_mangle]
pub extern "C" fn bili_media_index_abi_version() -> u32 {
    1
}

#[inline]
fn read_u16_be(data: &[u8], offset: usize) -> u16 {
    u16::from_be_bytes([data[offset], data[offset + 1]])
}

#[inline]
fn read_u32_be(data: &[u8], offset: usize) -> u32 {
    u32::from_be_bytes([
        data[offset],
        data[offset + 1],
        data[offset + 2],
        data[offset + 3],
    ])
}

#[inline]
fn read_u64_be(data: &[u8], offset: usize) -> u64 {
    u64::from_be_bytes([
        data[offset],
        data[offset + 1],
        data[offset + 2],
        data[offset + 3],
        data[offset + 4],
        data[offset + 5],
        data[offset + 6],
        data[offset + 7],
    ])
}

#[inline]
fn is_container_box(fourcc: [u8; 4]) -> bool {
    matches!(
        &fourcc,
        b"moov"
            | b"trak"
            | b"mdia"
            | b"minf"
            | b"stbl"
            | b"mvex"
            | b"moof"
            | b"traf"
            | b"edts"
            | b"dinf"
            | b"udta"
            | b"sinf"
            | b"schi"
    )
}

#[inline]
fn parse_box_header(data: &[u8], pos: usize) -> Option<(u32, [u8; 4], u64)> {
    if pos.checked_add(8)? > data.len() {
        return None;
    }

    let raw_size = read_u32_be(data, pos);
    let fourcc = [data[pos + 4], data[pos + 5], data[pos + 6], data[pos + 7]];
    match raw_size {
        0 => Some((8, fourcc, (data.len() - pos) as u64)),
        1 => {
            if pos.checked_add(16)? > data.len() {
                return None;
            }
            let large = read_u64_be(data, pos + 8);
            if large < 16 {
                return None;
            }
            Some((16, fourcc, large))
        }
        2..=7 => None,
        n => Some((8, fourcc, n as u64)),
    }
}

fn scan_boxes_slice(
    data: &[u8],
    base_offset: u64,
    recursive: bool,
    depth: usize,
    output: &mut [Mp4BoxInfo],
    count: &mut usize,
) -> Result<(), i64> {
    if depth > MAX_BOX_SCAN_DEPTH {
        return Ok(());
    }

    let mut pos = 0usize;
    while pos + 8 <= data.len() {
        let Some((header_size, fourcc, box_size)) = parse_box_header(data, pos) else {
            break;
        };

        if *count >= output.len() {
            return Err(ERR_CAPACITY);
        }

        output[*count] = Mp4BoxInfo {
            fourcc,
            header_size,
            offset: base_offset.saturating_add(pos as u64),
            size: box_size,
        };
        *count += 1;

        let remaining = (data.len() - pos) as u64;
        let bounded = box_size.min(remaining) as usize;
        if recursive && is_container_box(fourcc) {
            let payload_start = pos + header_size as usize;
            let payload_end = pos + bounded;
            if payload_start < payload_end {
                scan_boxes_slice(
                    &data[payload_start..payload_end],
                    base_offset.saturating_add(payload_start as u64),
                    true,
                    depth + 1,
                    output,
                    count,
                )?;
            }
        }

        let is_eof_box = read_u32_be(data, pos) == 0;
        if is_eof_box || box_size > remaining {
            break;
        }
        pos += box_size as usize;
    }

    Ok(())
}

/// 扫描 MP4 字节缓冲区里的 Box（支持 32 位长度、`size == 1` 的 64 位 `largesize`、`size == 0` 到 EOF）。
///
/// # Safety
/// `data` 为空仅当 `data_len == 0`；`output` 须指向至少 `output_cap` 个 [`Mp4BoxInfo`]。
#[no_mangle]
pub unsafe extern "C" fn bili_mp4_scan_boxes(
    data: *const u8,
    data_len: usize,
    flags: u32,
    output: *mut Mp4BoxInfo,
    output_cap: usize,
) -> i64 {
    if output.is_null() || (data.is_null() && data_len > 0) {
        return ERR_NULL;
    }
    if data_len == 0 {
        return 0;
    }

    let input = slice::from_raw_parts(data, data_len);
    let output = slice::from_raw_parts_mut(output, output_cap);
    let recursive = (flags & MP4_SCAN_RECURSIVE) != 0;

    guard(|| {
        let mut count = 0usize;
        match scan_boxes_slice(input, 0, recursive, 0, output, &mut count) {
            Ok(()) => count as i64,
            Err(code) => code,
        }
    })
}

/// 先按顶层 Box 结构找 `sidx`；若输入不是从 Box 边界开始的切片，再退回滑窗查找。
fn find_sidx_box(data: &[u8]) -> Option<(usize, usize, u32)> {
    let mut pos = 0usize;
    while pos + 8 <= data.len() {
        let Some((header_size, fourcc, box_size)) = parse_box_header(data, pos) else {
            break;
        };
        let remaining = (data.len() - pos) as u64;
        if fourcc == *b"sidx" {
            if box_size <= remaining {
                return Some((pos, pos + box_size as usize, header_size));
            }
            return None;
        }
        let is_eof_box = read_u32_be(data, pos) == 0;
        if is_eof_box || box_size > remaining {
            break;
        }
        pos += box_size as usize;
    }

    // 兜底：输入可能带前置非 Box 填充，沿字节扫描 "sidx" 并校验盒长度合法性。
    // 扫描在有 AVX2 时走向量路径、否则标量（两条路径结果一致）.
    if data.len() >= 8 {
        let limit = data.len() - 4;
        let mut i = 4usize;
        while i <= limit {
            let Some(hit) = next_sidx_hit(data, i) else {
                break;
            };
            let box_start = hit - 4;
            if let Some((header_size, _, box_size)) = parse_box_header(data, box_start) {
                let remaining = (data.len() - box_start) as u64;
                if box_size >= header_size as u64 + 12 && box_size <= remaining {
                    return Some((box_start, box_start + box_size as usize, header_size));
                }
            }
            i = hit + 1;
        }
    }

    None
}

fn find_sidx_scalar(data: &[u8], from: usize) -> Option<usize> {
    let limit = data.len().saturating_sub(4);
    if from > limit {
        return None;
    }
    (from..=limit).find(|&i| &data[i..i + 4] == b"sidx")
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn find_sidx_avx2(data: &[u8], from: usize) -> Option<usize> {
    use std::arch::x86_64::*;
    let limit = data.len().saturating_sub(4);
    if from > limit {
        return None;
    }

    let needle = _mm256_set1_epi8(b's' as i8);
    let mut i = from;
    while i + 32 <= limit + 1 {
        let chunk = _mm256_loadu_si256(data.as_ptr().add(i) as *const __m256i);
        let mut mask = _mm256_movemask_epi8(_mm256_cmpeq_epi8(chunk, needle)) as u32;
        while mask != 0 {
            let bit = mask.trailing_zeros() as usize;
            let p = i + bit;
            if p + 4 <= data.len() && &data[p..p + 4] == b"sidx" {
                return Some(p);
            }
            mask &= mask - 1;
        }
        i += 32;
    }
    if i <= limit {
        return find_sidx_scalar(data, i);
    }
    None
}

fn next_sidx_hit(data: &[u8], from: usize) -> Option<usize> {
    #[cfg(target_arch = "x86_64")]
    {
        if is_x86_feature_detected!("avx2") {
            return unsafe { find_sidx_avx2(data, from) };
        }
    }
    find_sidx_scalar(data, from)
}

fn parse_sidx_internal(data: &[u8]) -> Result<BiliSidxIndex, i64> {
    if data.len() < 16 {
        return Err(ERR_FORMAT);
    }

    let (box_start, box_end, header_size) = find_sidx_box(data).ok_or(ERR_NOT_FOUND)?;
    let box_slice = &data[box_start..box_end];
    let mut pos = header_size as usize;

    if pos + 12 > box_slice.len() {
        return Err(ERR_FORMAT);
    }

    let version = box_slice[pos] as u32;
    if version > 1 {
        return Err(ERR_FORMAT);
    }
    pos += 4; // version + flags

    let reference_id = read_u32_be(box_slice, pos) as u64;
    pos += 4;
    let timescale = read_u32_be(box_slice, pos);
    pos += 4;
    if timescale == 0 || timescale > i32::MAX as u32 {
        return Err(ERR_FORMAT);
    }

    let (earliest, first_offset) = if version == 0 {
        if pos + 8 > box_slice.len() {
            return Err(ERR_FORMAT);
        }
        let e = read_u32_be(box_slice, pos) as u64;
        let f = read_u32_be(box_slice, pos + 4) as u64;
        pos += 8;
        (e, f)
    } else {
        if pos + 16 > box_slice.len() {
            return Err(ERR_FORMAT);
        }
        let e = read_u64_be(box_slice, pos);
        let f = read_u64_be(box_slice, pos + 8);
        pos += 16;
        (e, f)
    };

    if pos + 4 > box_slice.len() {
        return Err(ERR_FORMAT);
    }
    pos += 2; // reserved
    let ref_count = read_u16_be(box_slice, pos) as usize;
    pos += 2;
    if ref_count == 0 {
        return Err(ERR_FORMAT);
    }

    let required = ref_count.checked_mul(12).ok_or(ERR_FORMAT)?;
    if pos + required > box_slice.len() {
        return Err(ERR_FORMAT);
    }

    let mut sizes = Vec::with_capacity(ref_count);
    let mut cumulative_seconds = Vec::with_capacity(ref_count);
    let mut cumulative_bytes = Vec::with_capacity(ref_count);
    let mut nested = 0u32;
    let mut acc_seconds = 0.0f64;
    let mut acc_bytes = 0u64;
    let timescale_f = timescale as f64;

    for _ in 0..ref_count {
        let word = read_u32_be(box_slice, pos);
        let reference_type = (word >> 31) & 1;
        let referenced_size = (word & 0x7FFF_FFFF) as u64;
        let duration = read_u32_be(box_slice, pos + 4);
        pos += 12; // 4B size + 4B duration + 4B SAP

        if reference_type == 1 {
            nested = nested.saturating_add(1);
        }

        acc_seconds += (duration as f64) / timescale_f;
        acc_bytes = acc_bytes.saturating_add(referenced_size);
        sizes.push(referenced_size);
        cumulative_seconds.push(acc_seconds);
        cumulative_bytes.push(acc_bytes);
    }

    let info = BiliSidxInfo {
        version,
        timescale,
        reference_count: ref_count as u32,
        nested_index_count: nested,
        reference_id,
        earliest_presentation_time: earliest,
        first_offset,
        total_bytes: acc_bytes,
        total_duration_seconds: acc_seconds,
    };

    Ok(BiliSidxIndex {
        info,
        sizes,
        cumulative_seconds,
        cumulative_bytes,
    })
}

/// 解析 SIDX 字节并构建持久化索引句柄（失败返回空指针；可通过 `out_error` 获取错误码）。
///
/// # Safety
/// `data` 指向至少 `data_len` 字节；`out_error` 可为空。返回的句柄须由 [`bili_sidx_destroy`] 释放。
#[no_mangle]
pub unsafe extern "C" fn bili_sidx_parse(
    data: *const u8,
    data_len: usize,
    out_error: *mut i32,
) -> *mut BiliSidxIndex {
    let write_err = |code: i32| {
        if !out_error.is_null() {
            *out_error = code;
        }
    };

    if data.is_null() {
        write_err(ERR_NULL as i32);
        return ptr::null_mut();
    }

    let input = slice::from_raw_parts(data, data_len);
    match catch_unwind(AssertUnwindSafe(|| parse_sidx_internal(input))) {
        Ok(Ok(index)) => {
            write_err(0);
            Box::into_raw(Box::new(index))
        }
        Ok(Err(code)) => {
            write_err(code as i32);
            ptr::null_mut()
        }
        Err(_) => {
            write_err(ERR_PANIC as i32);
            ptr::null_mut()
        }
    }
}

/// 销毁 [`BiliSidxIndex`] 句柄；空指针安全。
///
/// # Safety
/// `handle` 必须由 [`bili_sidx_parse`] 返回且尚未销毁，或为空指针。
#[no_mangle]
pub unsafe extern "C" fn bili_sidx_destroy(handle: *mut BiliSidxIndex) {
    if handle.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        drop(Box::from_raw(handle));
    }));
}

/// 读取 SIDX 摘要元信息。成功返回 0，失败返回负错误码。
///
/// # Safety
/// `handle` 须有效，`out_info` 须可写。
#[no_mangle]
pub unsafe extern "C" fn bili_sidx_get_info(
    handle: *const BiliSidxIndex,
    out_info: *mut BiliSidxInfo,
) -> i32 {
    if handle.is_null() || out_info.is_null() {
        return ERR_NULL as i32;
    }
    let idx = &*handle;
    guard(|| {
        *out_info = idx.info;
        0
    }) as i32
}

/// 计算覆盖前 `seconds` 秒所需的字节数（向上对齐到整段；`seconds <= 0` 返回 0）。
///
/// # Safety
/// `handle` 须由 [`bili_sidx_parse`] 返回且未销毁。
#[no_mangle]
pub unsafe extern "C" fn bili_sidx_bytes_for_seconds(
    handle: *const BiliSidxIndex,
    seconds: f64,
) -> i64 {
    if handle.is_null() {
        return ERR_NULL;
    }
    let idx = &*handle;
    guard(|| {
        if !seconds.is_finite() || seconds <= 0.0 || idx.cumulative_seconds.is_empty() {
            return 0;
        }
        if seconds >= idx.info.total_duration_seconds {
            return idx.info.total_bytes.min(i64::MAX as u64) as i64;
        }

        let pos = idx.cumulative_seconds.partition_point(|&s| s < seconds);
        let bytes = if pos >= idx.cumulative_bytes.len() {
            idx.info.total_bytes
        } else {
            idx.cumulative_bytes[pos]
        };
        bytes.min(i64::MAX as u64) as i64
    })
}

/// 将时间点 `seconds` 映射到单个子段的绝对字节区间 `[media_data_start + offset, len)`。
/// 命中返回 1，索引为空返回 0，参数错误返回负错误码。
///
/// # Safety
/// `handle` 须有效，`out_range` 须可写。
#[no_mangle]
pub unsafe extern "C" fn bili_sidx_map_time(
    handle: *const BiliSidxIndex,
    seconds: f64,
    media_data_start: i64,
    out_range: *mut BRange,
) -> i32 {
    if handle.is_null() || out_range.is_null() {
        return ERR_NULL as i32;
    }
    let idx = &*handle;
    guard(|| {
        if idx.sizes.is_empty() {
            *out_range = BRange { start: 0, len: 0 };
            return 0;
        }

        let t = if seconds.is_nan() || seconds < 0.0 {
            0.0
        } else {
            seconds
        };
        let pos = idx
            .cumulative_seconds
            .partition_point(|&s| s < t)
            .min(idx.sizes.len() - 1);
        let rel_offset = if pos == 0 {
            0u64
        } else {
            idx.cumulative_bytes[pos - 1]
        };
        let seg_len = idx.sizes[pos];

        *out_range = BRange {
            start: media_data_start.saturating_add(rel_offset.min(i64::MAX as u64) as i64),
            len: seg_len.min(i64::MAX as u64) as i64,
        };
        1
    }) as i32
}

/// 计算时间窗 `[current_time_s, current_time_s + lookahead_s]` 对应的子段覆盖字节区间。
/// 有效窗口返回 1，无数据/已超出总时长返回 0，错误返回负错误码。
///
/// # Safety
/// `handle` 须有效，`out_range` 须可写。
#[no_mangle]
pub unsafe extern "C" fn bili_sidx_prefetch_window(
    handle: *const BiliSidxIndex,
    current_time_s: f64,
    lookahead_s: f64,
    media_data_start: i64,
    out_range: *mut BRange,
) -> i32 {
    if handle.is_null() || out_range.is_null() {
        return ERR_NULL as i32;
    }
    let idx = &*handle;
    guard(|| {
        if idx.sizes.is_empty()
            || !lookahead_s.is_finite()
            || lookahead_s <= 0.0
            || current_time_s.is_nan()
        {
            *out_range = BRange { start: 0, len: 0 };
            return 0;
        }

        let start_t = current_time_s.max(0.0);
        if start_t >= idx.info.total_duration_seconds {
            *out_range = BRange { start: 0, len: 0 };
            return 0;
        }

        let end_t = start_t + lookahead_s;
        let start_idx = idx
            .cumulative_seconds
            .partition_point(|&s| s <= start_t)
            .min(idx.sizes.len() - 1);
        let end_idx = idx
            .cumulative_seconds
            .partition_point(|&s| s < end_t)
            .min(idx.sizes.len() - 1);

        let byte_start = if start_idx == 0 {
            0u64
        } else {
            idx.cumulative_bytes[start_idx - 1]
        };
        let byte_end = idx.cumulative_bytes[end_idx];
        let len = byte_end.saturating_sub(byte_start);
        if len == 0 {
            *out_range = BRange { start: 0, len: 0 };
            return 0;
        }

        *out_range = BRange {
            start: media_data_start.saturating_add(byte_start.min(i64::MAX as u64) as i64),
            len: len.min(i64::MAX as u64) as i64,
        };
        1
    }) as i32
}

impl BiliRangeIndex {
    fn new() -> Self {
        Self { ranges: Vec::new() }
    }

    fn clear(&mut self) {
        self.ranges.clear();
    }

    fn insert(&mut self, incoming: BRange) -> usize {
        if incoming.len <= 0 {
            return self.ranges.len();
        }

        let incoming_end = end_exclusive(incoming);
        // 找第一个「终点 >= incoming.start」的区间（相接或重叠都合并）。
        let first = self
            .ranges
            .partition_point(|r| end_exclusive(*r) < incoming.start);
        // 找最后一个「起点 <= incoming_end」之后的下标。
        let last = first
            + self.ranges[first..].partition_point(|r| r.start <= incoming_end);

        if first == last {
            self.ranges.insert(first, incoming);
        } else {
            let merged_start = self.ranges[first].start.min(incoming.start);
            let merged_end = end_exclusive(self.ranges[last - 1]).max(incoming_end);
            let merged = BRange {
                start: merged_start,
                len: merged_end.saturating_sub(merged_start),
            };
            if first + 1 == last {
                self.ranges[first] = merged;
            } else {
                self.ranges.splice(first..last, core::iter::once(merged));
            }
        }

        self.ranges.len()
    }

    fn remove(&mut self, cut: BRange) -> usize {
        if cut.len <= 0 || self.ranges.is_empty() {
            return self.ranges.len();
        }

        let cut_end = end_exclusive(cut);
        let first = self
            .ranges
            .partition_point(|r| end_exclusive(*r) <= cut.start);
        let last = first + self.ranges[first..].partition_point(|r| r.start < cut_end);

        if first < last {
            let first_start = self.ranges[first].start;
            let last_end = end_exclusive(self.ranges[last - 1]);

            let left = (first_start < cut.start).then_some(BRange {
                start: first_start,
                len: cut.start.saturating_sub(first_start),
            });
            let right = (last_end > cut_end).then_some(BRange {
                start: cut_end,
                len: last_end.saturating_sub(cut_end),
            });

            match (left, right) {
                (Some(l), Some(r)) if first + 1 == last => {
                    self.ranges[first] = l;
                    self.ranges.insert(first + 1, r);
                }
                (Some(l), None) if first + 1 == last => {
                    self.ranges[first] = l;
                }
                (None, Some(r)) if first + 1 == last => {
                    self.ranges[first] = r;
                }
                _ => {
                    self.ranges
                        .splice(first..last, left.into_iter().chain(right));
                }
            }
        }

        self.ranges.len()
    }

    fn buffered_ahead(&self, offset: i64) -> i64 {
        if self.ranges.is_empty() {
            return 0;
        }
        let pos = self.ranges.partition_point(|r| end_exclusive(*r) <= offset);
        if pos < self.ranges.len() && self.ranges[pos].start <= offset {
            end_exclusive(self.ranges[pos]).saturating_sub(offset)
        } else {
            0
        }
    }

    fn query_present(&self, window: BRange, output: &mut [BRange]) -> Result<usize, i64> {
        if window.len <= 0 || self.ranges.is_empty() {
            return Ok(0);
        }

        let window_end = end_exclusive(window);
        let first = self
            .ranges
            .partition_point(|r| end_exclusive(*r) <= window.start);
        let mut count = 0usize;

        for r in &self.ranges[first..] {
            if r.start >= window_end {
                break;
            }
            let start = r.start.max(window.start);
            let end = end_exclusive(*r).min(window_end);
            if end > start {
                if count >= output.len() {
                    return Err(ERR_CAPACITY);
                }
                output[count] = BRange {
                    start,
                    len: end.saturating_sub(start),
                };
                count += 1;
            }
        }

        Ok(count)
    }

    fn query_missing(&self, window: BRange, output: &mut [BRange]) -> Result<usize, i64> {
        if window.len <= 0 {
            return Ok(0);
        }

        let window_end = end_exclusive(window);
        let first = self
            .ranges
            .partition_point(|r| end_exclusive(*r) <= window.start);
        let mut cursor = window.start;
        let mut count = 0usize;

        for r in &self.ranges[first..] {
            if r.start >= window_end {
                break;
            }
            if r.start > cursor {
                if count >= output.len() {
                    return Err(ERR_CAPACITY);
                }
                output[count] = BRange {
                    start: cursor,
                    len: r.start.saturating_sub(cursor),
                };
                count += 1;
            }
            cursor = cursor.max(end_exclusive(*r));
            if cursor >= window_end {
                break;
            }
        }

        if cursor < window_end {
            if count >= output.len() {
                return Err(ERR_CAPACITY);
            }
            output[count] = BRange {
                start: cursor,
                len: window_end.saturating_sub(cursor),
            };
            count += 1;
        }

        Ok(count)
    }

    fn prefetch_candidates(
        &self,
        window: BRange,
        block_size: i64,
        total_length: i64,
        max_gap_merge: i64,
        output: &mut [BRange],
    ) -> Result<usize, i64> {
        if block_size <= 0 {
            return Err(ERR_INVALID_ARG);
        }
        if window.len <= 0 {
            return Ok(0);
        }

        let win_start = window.start.max(0);
        let mut win_end = end_exclusive(window);
        if total_length > 0 {
            win_end = win_end.min(total_length);
        }
        if win_end <= win_start {
            return Ok(0);
        }

        let merge_gap = max_gap_merge.max(0);
        let first = self
            .ranges
            .partition_point(|r| end_exclusive(*r) <= win_start);
        let mut cursor = win_start;
        let mut count = 0usize;
        let mut pending: Option<BRange> = None;

        let push_aligned = |gap_start: i64,
                            gap_end: i64,
                            pending: &mut Option<BRange>,
                            output: &mut [BRange],
                            count: &mut usize|
         -> Result<(), i64> {
            let aligned_start = (gap_start / block_size) * block_size;
            let rem = gap_end % block_size;
            let mut aligned_end = if rem == 0 {
                gap_end
            } else {
                gap_end.saturating_add(block_size - rem)
            };
            if total_length > 0 {
                aligned_end = aligned_end.min(total_length);
            }
            if aligned_end <= aligned_start {
                return Ok(());
            }

            if let Some(ref mut cur) = pending {
                let cur_end = end_exclusive(*cur);
                if aligned_start <= cur_end.saturating_add(merge_gap) {
                    let new_end = cur_end.max(aligned_end);
                    cur.len = new_end.saturating_sub(cur.start);
                    return Ok(());
                }
                if *count >= output.len() {
                    return Err(ERR_CAPACITY);
                }
                output[*count] = *cur;
                *count += 1;
                *cur = BRange {
                    start: aligned_start,
                    len: aligned_end.saturating_sub(aligned_start),
                };
            } else {
                *pending = Some(BRange {
                    start: aligned_start,
                    len: aligned_end.saturating_sub(aligned_start),
                });
            }
            Ok(())
        };

        for r in &self.ranges[first..] {
            if r.start >= win_end {
                break;
            }
            if r.start > cursor {
                push_aligned(cursor, r.start, &mut pending, output, &mut count)?;
            }
            cursor = cursor.max(end_exclusive(*r));
            if cursor >= win_end {
                break;
            }
        }

        if cursor < win_end {
            push_aligned(cursor, win_end, &mut pending, output, &mut count)?;
        }

        if let Some(last) = pending {
            if count >= output.len() {
                return Err(ERR_CAPACITY);
            }
            output[count] = last;
            count += 1;
        }

        Ok(count)
    }
}

/// 创建持久化增量缓存区间索引。
#[no_mangle]
pub extern "C" fn bili_range_index_create() -> *mut BiliRangeIndex {
    match catch_unwind(|| Box::into_raw(Box::new(BiliRangeIndex::new()))) {
        Ok(ptr) => ptr,
        Err(_) => ptr::null_mut(),
    }
}

/// 销毁持久化增量缓存区间索引；空指针安全。
///
/// # Safety
/// `handle` 须由 [`bili_range_index_create`] 创建且未销毁，或为空指针。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_destroy(handle: *mut BiliRangeIndex) {
    if handle.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        drop(Box::from_raw(handle));
    }));
}

/// 清空索引内的全部区间。成功返回 0，失败返回负错误码。
///
/// # Safety
/// `handle` 须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_clear(handle: *mut BiliRangeIndex) -> i32 {
    if handle.is_null() {
        return ERR_NULL as i32;
    }
    let idx = &mut *handle;
    guard(|| {
        idx.clear();
        0
    }) as i32
}

/// 查询当前已合并区间数量。
///
/// # Safety
/// `handle` 须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_len(handle: *const BiliRangeIndex) -> i64 {
    if handle.is_null() {
        return ERR_NULL;
    }
    let idx = &*handle;
    guard(|| idx.ranges.len() as i64)
}

/// 增量插入一段字节区间并自动与相邻/重叠区间合并，返回合并后的区间总数。
///
/// # Safety
/// `handle` 须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_insert(
    handle: *mut BiliRangeIndex,
    range: BRange,
) -> i64 {
    if handle.is_null() {
        return ERR_NULL;
    }
    let idx = &mut *handle;
    guard(|| idx.insert(range) as i64)
}

/// 从索引中移除（扣减）一段字节区间，返回剩余区间总数。
///
/// # Safety
/// `handle` 须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_remove(
    handle: *mut BiliRangeIndex,
    range: BRange,
) -> i64 {
    if handle.is_null() {
        return ERR_NULL;
    }
    let idx = &mut *handle;
    guard(|| idx.remove(range) as i64)
}

/// 导出当前全部已合并区间快照到 `output`。返回写入条数或负错误码。
///
/// # Safety
/// `handle` 须有效，`output` 须指向至少 `output_cap` 个 `BRange`。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_snapshot(
    handle: *const BiliRangeIndex,
    output: *mut BRange,
    output_cap: usize,
) -> i64 {
    if handle.is_null() || output.is_null() {
        return ERR_NULL;
    }
    let idx = &*handle;
    let output = slice::from_raw_parts_mut(output, output_cap);
    guard(|| {
        if idx.ranges.len() > output.len() {
            return ERR_CAPACITY;
        }
        output[..idx.ranges.len()].copy_from_slice(&idx.ranges);
        idx.ranges.len() as i64
    })
}

/// O(log n) 计算从 `offset` 起连续向后的有效已缓存字节数；若 `offset` 未命中任何已缓存区间则返回 0。
///
/// # Safety
/// `handle` 须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_buffered_ahead(
    handle: *const BiliRangeIndex,
    offset: i64,
) -> i64 {
    if handle.is_null() {
        return ERR_NULL;
    }
    let idx = &*handle;
    guard(|| idx.buffered_ahead(offset))
}

/// O(log n + k) 查询 `window` 内已覆盖的区间（裁剪到窗口边界）。
///
/// # Safety
/// `handle` 须有效，`output` 须指向至少 `output_cap` 个 `BRange`。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_query_present(
    handle: *const BiliRangeIndex,
    window: BRange,
    output: *mut BRange,
    output_cap: usize,
) -> i64 {
    if handle.is_null() || output.is_null() {
        return ERR_NULL;
    }
    let idx = &*handle;
    let output = slice::from_raw_parts_mut(output, output_cap);
    guard(|| match idx.query_present(window, output) {
        Ok(n) => n as i64,
        Err(code) => code,
    })
}

/// O(log n + k) 查询 `window` 内尚未缓存的缺失区间。
///
/// # Safety
/// `handle` 须有效，`output` 须指向至少 `output_cap` 个 `BRange`。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_query_missing(
    handle: *const BiliRangeIndex,
    window: BRange,
    output: *mut BRange,
    output_cap: usize,
) -> i64 {
    if handle.is_null() || output.is_null() {
        return ERR_NULL;
    }
    let idx = &*handle;
    let output = slice::from_raw_parts_mut(output, output_cap);
    guard(|| match idx.query_missing(window, output) {
        Ok(n) => n as i64,
        Err(code) => code,
    })
}

/// 计算 `window` 内按 `block_size` 对齐并可按 `max_gap_merge` 合并的预取候选区间。
///
/// # Safety
/// `handle` 须有效，`output` 须指向至少 `output_cap` 个 `BRange`。
#[no_mangle]
pub unsafe extern "C" fn bili_range_index_prefetch_candidates(
    handle: *const BiliRangeIndex,
    window: BRange,
    block_size: i64,
    total_length: i64,
    max_gap_merge: i64,
    output: *mut BRange,
    output_cap: usize,
) -> i64 {
    if handle.is_null() || output.is_null() {
        return ERR_NULL;
    }
    let idx = &*handle;
    let output = slice::from_raw_parts_mut(output, output_cap);
    guard(
        || match idx.prefetch_candidates(window, block_size, total_length, max_gap_merge, output) {
            Ok(n) => n as i64,
            Err(code) => code,
        },
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn push_box(buf: &mut Vec<u8>, fourcc: &[u8; 4], payload: &[u8]) {
        let size = (8 + payload.len()) as u32;
        buf.extend_from_slice(&size.to_be_bytes());
        buf.extend_from_slice(fourcc);
        buf.extend_from_slice(payload);
    }

    fn build_sidx_v0(timescale: u32, first_offset: u32, entries: &[(u8, u32, u32)]) -> Vec<u8> {
        let box_size = 8 + 4 + 4 + 4 + 4 + 4 + 2 + 2 + entries.len() * 12;
        let mut buf = Vec::with_capacity(box_size);
        buf.extend_from_slice(&(box_size as u32).to_be_bytes());
        buf.extend_from_slice(b"sidx");
        buf.extend_from_slice(&[0u8, 0, 0, 0]); // version 0 + flags
        buf.extend_from_slice(&1u32.to_be_bytes()); // reference_ID
        buf.extend_from_slice(&timescale.to_be_bytes());
        buf.extend_from_slice(&0u32.to_be_bytes()); // earliest_presentation_time
        buf.extend_from_slice(&first_offset.to_be_bytes());
        buf.extend_from_slice(&0u16.to_be_bytes()); // reserved
        buf.extend_from_slice(&(entries.len() as u16).to_be_bytes());
        for &(ref_type, size, dur) in entries {
            let word = ((ref_type as u32) << 31) | (size & 0x7FFF_FFFF);
            buf.extend_from_slice(&word.to_be_bytes());
            buf.extend_from_slice(&dur.to_be_bytes());
            buf.extend_from_slice(&0u32.to_be_bytes());
        }
        buf
    }

    fn build_sidx_v1(
        timescale: u32,
        earliest: u64,
        first_offset: u64,
        entries: &[(u8, u32, u32)],
    ) -> Vec<u8> {
        let box_size = 8 + 4 + 4 + 4 + 8 + 8 + 2 + 2 + entries.len() * 12;
        let mut buf = Vec::with_capacity(box_size);
        buf.extend_from_slice(&(box_size as u32).to_be_bytes());
        buf.extend_from_slice(b"sidx");
        buf.extend_from_slice(&[1u8, 0, 0, 0]); // version 1 + flags
        buf.extend_from_slice(&42u32.to_be_bytes()); // reference_ID
        buf.extend_from_slice(&timescale.to_be_bytes());
        buf.extend_from_slice(&earliest.to_be_bytes());
        buf.extend_from_slice(&first_offset.to_be_bytes());
        buf.extend_from_slice(&0u16.to_be_bytes());
        buf.extend_from_slice(&(entries.len() as u16).to_be_bytes());
        for &(ref_type, size, dur) in entries {
            let word = ((ref_type as u32) << 31) | (size & 0x7FFF_FFFF);
            buf.extend_from_slice(&word.to_be_bytes());
            buf.extend_from_slice(&dur.to_be_bytes());
            buf.extend_from_slice(&0u32.to_be_bytes());
        }
        buf
    }

    #[test]
    fn mp4_scan_handles_32_64_and_eof_boxes() {
        let mut data = Vec::new();
        push_box(&mut data, b"ftyp", b"isom\x00\x00\x02\x00");

        // 64-bit largesize moov wrapping a trak -> tkhd hierarchy
        let mut tkhd = Vec::new();
        push_box(&mut tkhd, b"tkhd", &[0u8; 12]);
        let mut trak = Vec::new();
        push_box(&mut trak, b"trak", &tkhd);
        let moov_size = (16 + trak.len()) as u64;
        data.extend_from_slice(&1u32.to_be_bytes());
        data.extend_from_slice(b"moov");
        data.extend_from_slice(&moov_size.to_be_bytes());
        data.extend_from_slice(&trak);

        // size == 0 box extending to EOF
        data.extend_from_slice(&0u32.to_be_bytes());
        data.extend_from_slice(b"mdat");
        data.extend_from_slice(&[0xAA; 16]);

        let mut out = [Mp4BoxInfo {
            fourcc: [0; 4],
            header_size: 0,
            offset: 0,
            size: 0,
        }; 16];

        let top_count = unsafe {
            bili_mp4_scan_boxes(
                data.as_ptr(),
                data.len(),
                MP4_SCAN_TOP_LEVEL,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(top_count, 3);
        assert_eq!(&out[0].fourcc, b"ftyp");
        assert_eq!(out[0].header_size, 8);
        assert_eq!(&out[1].fourcc, b"moov");
        assert_eq!(out[1].header_size, 16);
        assert_eq!(out[1].size, moov_size);
        assert_eq!(&out[2].fourcc, b"mdat");
        assert_eq!(out[2].size, 24);

        let rec_count = unsafe {
            bili_mp4_scan_boxes(
                data.as_ptr(),
                data.len(),
                MP4_SCAN_RECURSIVE,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(rec_count, 5);
        assert_eq!(&out[2].fourcc, b"trak");
        assert_eq!(&out[3].fourcc, b"tkhd");
        assert_eq!(&out[4].fourcc, b"mdat");
    }

    #[test]
    fn mp4_scan_reports_capacity_and_null() {
        let mut data = Vec::new();
        push_box(&mut data, b"ftyp", b"isom");
        push_box(&mut data, b"free", &[0; 4]);
        let mut out = [Mp4BoxInfo {
            fourcc: [0; 4],
            header_size: 0,
            offset: 0,
            size: 0,
        }; 1];
        let n = unsafe {
            bili_mp4_scan_boxes(
                data.as_ptr(),
                data.len(),
                MP4_SCAN_TOP_LEVEL,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n, ERR_CAPACITY);
        let null_err = unsafe {
            bili_mp4_scan_boxes(ptr::null(), 10, MP4_SCAN_TOP_LEVEL, out.as_mut_ptr(), 1)
        };
        assert_eq!(null_err, ERR_NULL);
    }

    #[test]
    fn sidx_v0_and_v1_parse_lookup_and_prefetch_window() {
        let v0 = build_sidx_v0(1000, 128, &[(0, 1000, 1000), (0, 2000, 1000), (0, 3000, 2000)]);
        let mut err = 0;
        let handle = unsafe { bili_sidx_parse(v0.as_ptr(), v0.len(), &mut err) };
        assert!(!handle.is_null());
        assert_eq!(err, 0);

        let mut info = BiliSidxInfo::default();
        assert_eq!(unsafe { bili_sidx_get_info(handle, &mut info) }, 0);
        assert_eq!(info.version, 0);
        assert_eq!(info.timescale, 1000);
        assert_eq!(info.reference_count, 3);
        assert_eq!(info.first_offset, 128);
        assert_eq!(info.total_bytes, 6000);
        assert!((info.total_duration_seconds - 4.0).abs() < 1e-9);

        assert_eq!(unsafe { bili_sidx_bytes_for_seconds(handle, 0.0) }, 0);
        assert_eq!(unsafe { bili_sidx_bytes_for_seconds(handle, 1.0) }, 1000);
        assert_eq!(unsafe { bili_sidx_bytes_for_seconds(handle, 1.5) }, 3000);
        assert_eq!(unsafe { bili_sidx_bytes_for_seconds(handle, 99.0) }, 6000);

        let mut mapped = BRange { start: 0, len: 0 };
        assert_eq!(unsafe { bili_sidx_map_time(handle, 1.5, 500, &mut mapped) }, 1);
        assert_eq!(mapped, BRange { start: 1500, len: 2000 });

        let mut win = BRange { start: 0, len: 0 };
        assert_eq!(
            unsafe { bili_sidx_prefetch_window(handle, 1.0, 1.0, 500, &mut win) },
            1
        );
        assert_eq!(win, BRange { start: 1500, len: 2000 });

        assert_eq!(
            unsafe { bili_sidx_prefetch_window(handle, 1.0, 2.0, 500, &mut win) },
            1
        );
        assert_eq!(win, BRange { start: 1500, len: 5000 });

        assert_eq!(
            unsafe { bili_sidx_prefetch_window(handle, 5.0, 2.0, 500, &mut win) },
            0
        );
        unsafe { bili_sidx_destroy(handle) };

        // v1 with 64-bit earliest_presentation_time & first_offset + nested index
        let v1 = build_sidx_v1(90000, 1u64 << 33, 4096, &[(1, 512, 90000), (0, 4096, 180000)]);
        let handle1 = unsafe { bili_sidx_parse(v1.as_ptr(), v1.len(), &mut err) };
        assert!(!handle1.is_null());
        assert_eq!(unsafe { bili_sidx_get_info(handle1, &mut info) }, 0);
        assert_eq!(info.version, 1);
        assert_eq!(info.earliest_presentation_time, 1u64 << 33);
        assert_eq!(info.first_offset, 4096);
        assert_eq!(info.nested_index_count, 1);
        assert!((info.total_duration_seconds - 3.0).abs() < 1e-9);
        unsafe { bili_sidx_destroy(handle1) };
    }

    #[test]
    fn sidx_preceded_by_ftyp_and_moov_parses() {
        let mut mp4 = Vec::new();
        push_box(&mut mp4, b"ftyp", b"isom");
        push_box(&mut mp4, b"moov", &[0u8; 24]);
        mp4.extend_from_slice(&build_sidx_v0(1000, 0, &[(0, 1500, 1000)]));

        let mut err = 0;
        let handle = unsafe { bili_sidx_parse(mp4.as_ptr(), mp4.len(), &mut err) };
        assert!(!handle.is_null());
        assert_eq!(err, 0);
        assert_eq!(unsafe { bili_sidx_bytes_for_seconds(handle, 1.0) }, 1500);
        unsafe { bili_sidx_destroy(handle) };
    }

    #[test]
    fn range_index_incremental_insert_remove_buffered_missing_prefetch() {
        let idx = bili_range_index_create();
        assert!(!idx.is_null());

        unsafe {
            assert_eq!(bili_range_index_insert(idx, BRange { start: 0, len: 1024 }), 1);
            assert_eq!(bili_range_index_insert(idx, BRange { start: 2048, len: 1024 }), 2);
            // 连接两段成一整段 [0, 3072)
            assert_eq!(bili_range_index_insert(idx, BRange { start: 1024, len: 1024 }), 1);
            assert_eq!(bili_range_index_insert(idx, BRange { start: 4096, len: 1024 }), 2);

            assert_eq!(bili_range_index_buffered_ahead(idx, 0), 3072);
            assert_eq!(bili_range_index_buffered_ahead(idx, 1000), 2072);
            assert_eq!(bili_range_index_buffered_ahead(idx, 3072), 0);
            assert_eq!(bili_range_index_buffered_ahead(idx, 3500), 0);
            assert_eq!(bili_range_index_buffered_ahead(idx, 4500), 620);

            let mut out = [BRange { start: 0, len: 0 }; 8];
            let present_n = bili_range_index_query_present(
                idx,
                BRange { start: 1000, len: 3500 },
                out.as_mut_ptr(),
                out.len(),
            );
            assert_eq!(present_n, 2);
            assert_eq!(out[0], BRange { start: 1000, len: 2072 });
            assert_eq!(out[1], BRange { start: 4096, len: 404 });
            let missing_n = bili_range_index_query_missing(
                idx,
                BRange { start: 500, len: 5500 },
                out.as_mut_ptr(),
                out.len(),
            );
            assert_eq!(missing_n, 2);
            assert_eq!(out[0], BRange { start: 3072, len: 1024 });
            assert_eq!(out[1], BRange { start: 5120, len: 880 });

            // 按 1024 块对齐的预取候选，不合并 gap 时有两段，max_gap_merge=1024 时合并成一段
            let cand_n = bili_range_index_prefetch_candidates(
                idx,
                BRange { start: 500, len: 5500 },
                1024,
                6000,
                0,
                out.as_mut_ptr(),
                out.len(),
            );
            assert_eq!(cand_n, 2);
            assert_eq!(out[0], BRange { start: 3072, len: 1024 });
            assert_eq!(out[1], BRange { start: 5120, len: 880 });

            let merged_cand_n = bili_range_index_prefetch_candidates(
                idx,
                BRange { start: 500, len: 5500 },
                1024,
                6000,
                1024,
                out.as_mut_ptr(),
                out.len(),
            );
            assert_eq!(merged_cand_n, 1);
            assert_eq!(out[0], BRange { start: 3072, len: 2928 });

            // 扣减中间一段：把 [0, 3072) 拆成 [0, 1024) 和 [2048, 3072)
            assert_eq!(bili_range_index_remove(idx, BRange { start: 1024, len: 1024 }), 3);
            assert_eq!(bili_range_index_buffered_ahead(idx, 0), 1024);

            let snap_n = bili_range_index_snapshot(idx, out.as_mut_ptr(), out.len());
            assert_eq!(snap_n, 3);
            assert_eq!(out[0], BRange { start: 0, len: 1024 });
            assert_eq!(out[1], BRange { start: 2048, len: 1024 });
            assert_eq!(out[2], BRange { start: 4096, len: 1024 });

            assert_eq!(bili_range_index_clear(idx), 0);
            assert_eq!(bili_range_index_len(idx), 0);

            // 跨多段扣减：[0, 100), [200, 300), [400, 500) 减去 [50, 450) -> [0, 50), [450, 500)
            bili_range_index_insert(idx, BRange { start: 0, len: 100 });
            bili_range_index_insert(idx, BRange { start: 200, len: 100 });
            bili_range_index_insert(idx, BRange { start: 400, len: 100 });
            assert_eq!(bili_range_index_remove(idx, BRange { start: 50, len: 400 }), 2);
            assert_eq!(bili_range_index_snapshot(idx, out.as_mut_ptr(), out.len()), 2);
            assert_eq!(out[0], BRange { start: 0, len: 50 });
            assert_eq!(out[1], BRange { start: 450, len: 50 });

            bili_range_index_destroy(idx);
        }
    }

    #[test]
    fn sidx_rejects_malformed_inputs() {
        let mut bad_ver = build_sidx_v0(1000, 0, &[(0, 100, 100)]);
        bad_ver[8] = 2; // unsupported version
        let mut err = 0;
        assert!(unsafe { bili_sidx_parse(bad_ver.as_ptr(), bad_ver.len(), &mut err) }.is_null());
        assert_eq!(err, ERR_FORMAT as i32);

        let bad_ts = build_sidx_v0(0, 0, &[(0, 100, 100)]);
        assert!(unsafe { bili_sidx_parse(bad_ts.as_ptr(), bad_ts.len(), &mut err) }.is_null());
        assert_eq!(err, ERR_FORMAT as i32);

        let no_sidx = b"1234ftypisom0000";
        assert!(unsafe { bili_sidx_parse(no_sidx.as_ptr(), no_sidx.len(), &mut err) }.is_null());
        assert_eq!(err, ERR_NOT_FOUND as i32);
    }
}
