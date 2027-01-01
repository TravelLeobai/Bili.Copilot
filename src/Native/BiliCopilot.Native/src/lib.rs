#![recursion_limit = "256"]
//! Bili.Copilot 原生计算层。
//!
//! 目前只做一件事：字节区间集合运算（合并、求差）。对应托管侧
//! `MediaByteRanges.Merge` / `Subtract`，是媒体缓存代理每次 Range 请求都要走的纯计算。
//!
//! 跨边界约束：
//! - 只走 C ABI，只传 `#[repr(C)]` 定长结构 + 指针 + 长度，不传 `Vec` / `String` / `Result`；
//! - 输出写进**调用方给的缓冲区**；输入本来就有序时连拷贝都不做，直接线性扫描；
//! - 返回值只用整数：>= 0 是写入条数，负数是错误码（-1 空指针 / -2 缓冲区不够 / -3 被兜住的 panic）；
//! - 每个导出函数都包在 `catch_unwind` 里：Rust 侧万一 panic，只回错误码，不让它穿过 FFI。
//!
//! 分配口径（第二波，2026-12-12）：合并/求差在**输入有序**时零堆分配；输入乱序时
//! 优先用调用方缓冲区原地排序（`sort_unstable_by_key`）再原地压缩，只有连缓冲区都装不下
//! 非空输入的极端情况才退到线程本地暂存（首次调用分配一次，之后复用）。

use core::panic::AssertUnwindSafe;
use core::slice;
use std::cell::RefCell;
use std::panic::catch_unwind;

pub mod danmaku;
pub mod danmaku_pb;
pub mod dash;
pub mod json_fast;
pub mod jump_time;
pub mod kernel;
pub mod live;
pub mod media_index;
pub mod simd_danmaku;
pub mod triple_buffer;

/// 一段字节区间 `[start, start+len)`，与托管侧 `RangeNative` 逐字段对应。
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct BRange {
    pub start: i64,
    pub len: i64,
}

const _: () = assert!(core::mem::size_of::<BRange>() == 16);
const _: () = assert!(core::mem::align_of::<BRange>() == 8);

/// 输出缓冲区不够。
pub const ERR_CAPACITY: i64 = -2;
/// 空指针。
pub const ERR_NULL: i64 = -1;
/// 被兜住的 panic。托管侧对任何负数都退回 C# 实现，这个码只是让日志能区分「实现有 bug」。
pub const ERR_PANIC: i64 = -3;

/// 极端坐标下的「起点 + 长度」，饱和到 i64::MAX，永不溢出。
#[inline]
fn end_exclusive(r: BRange) -> i64 {
    r.start.saturating_add(r.len)
}

#[inline]
fn is_empty(r: BRange) -> bool {
    r.len <= 0
}

/// 已按起点非降序排列（空区间不参与判断：它们会被跳过）。
///
/// 媒体缓存的区间表天然是升序追加的，这条快路径在实际调用里占绝大多数。
#[inline]
fn is_non_decreasing(input: &[BRange]) -> bool {
    let mut previous: Option<i64> = None;
    for r in input {
        if let Some(p) = previous {
            if r.start < p {
                return false;
            }
        }
        previous = Some(r.start);
    }
    true
}

#[inline]
fn sort_key(r: &BRange) -> (i64, i64) {
    (r.start, r.len)
}

/// 把有序的区间流按「重叠或首尾相接就并」合并，逐段吐出。零分配。
struct Merged<I> {
    inner: I,
    pending: Option<BRange>,
}

impl<I: Iterator<Item = BRange>> Merged<I> {
    #[inline]
    fn new(inner: I) -> Self {
        Self { inner, pending: None }
    }
}

impl<I: Iterator<Item = BRange>> Iterator for Merged<I> {
    type Item = BRange;

    fn next(&mut self) -> Option<BRange> {
        let mut current = match self.pending.take() {
            Some(r) => r,
            None => self.inner.next()?,
        };

        loop {
            match self.inner.next() {
                None => return Some(current),
                Some(item) => {
                    if item.start <= end_exclusive(current) {
                        let end = end_exclusive(current).max(end_exclusive(item));
                        current = BRange {
                            start: current.start,
                            len: end.saturating_sub(current.start),
                        };
                    } else {
                        self.pending = Some(item);
                        return Some(current);
                    }
                }
            }
        }
    }
}

/// 合并**已排序**输入到输出缓冲。只做一次线性扫描，不分配、不拷贝输入。
fn merge_sorted_into<I: Iterator<Item = BRange>>(iter: I, output: &mut [BRange]) -> Result<usize, i64> {
    let mut count = 0usize;
    for run in Merged::new(iter) {
        if count >= output.len() {
            return Err(ERR_CAPACITY);
        }
        output[count] = run;
        count += 1;
    }
    Ok(count)
}

/// 就地压缩：`buf[..n]` 已按 `sort_key` 排好序，把合并结果写回 `buf` 前段。
///
/// 读指针 `i` 永远不小于写指针 `count`，且每轮先把 `buf[i]` 拷到局部再写，所以原地安全。
fn compact_in_place(buf: &mut [BRange], n: usize) -> Result<usize, i64> {
    if n == 0 {
        return Ok(0);
    }

    let mut count = 0usize;
    let mut current = buf[0];
    for i in 1..n {
        let item = buf[i];
        if item.start <= end_exclusive(current) {
            let end = end_exclusive(current).max(end_exclusive(item));
            current.len = end.saturating_sub(current.start);
        } else {
            buf[count] = current;
            count += 1;
            current = item;
        }
    }

    buf[count] = current;
    Ok(count + 1)
}

thread_local! {
    /// 兜底暂存：只有「输入乱序 + 调用方缓冲区装不下全部非空输入」才用到。
    /// 首次调用分配一次，之后按需增长、复用，稳态零分配。
    static SCRATCH: RefCell<Vec<BRange>> = const { RefCell::new(Vec::new()) };
}

/// 合并重叠或首尾相接的区间（`item.start <= currentEnd` 就并，相等也算）。
fn merge_into(input: &[BRange], output: &mut [BRange]) -> Result<usize, i64> {
    // 快路径：输入有序 —— 线性扫描，零分配、零拷贝。
    if is_non_decreasing(input) {
        return merge_sorted_into(input.iter().copied().filter(|r| !is_empty(*r)), output);
    }

    let non_empty = input.iter().filter(|r| !is_empty(**r)).count();

    // 中路径：调用方缓冲区放得下全部非空输入 —— 拷进去、原地排序、原地压缩。
    if non_empty <= output.len() {
        let mut n = 0usize;
        for r in input {
            if !is_empty(*r) {
                output[n] = *r;
                n += 1;
            }
        }
        output[..n].sort_unstable_by_key(sort_key);
        return compact_in_place(output, n);
    }

    // 慢路径：缓冲区连排序空间都不够 —— 借用线程本地暂存，稳态零分配。
    SCRATCH.with(|scratch| {
        let mut buffer = scratch.borrow_mut();
        buffer.clear();
        buffer.extend(input.iter().copied().filter(|r| !is_empty(*r)));
        buffer.sort_unstable_by_key(sort_key);
        merge_sorted_into(buffer.iter().copied(), output)
    })
}

/// 求 `window` 内没被 `covered` 覆盖的部分。
fn subtract_into(covered: &[BRange], window: BRange, output: &mut [BRange]) -> Result<usize, i64> {
    if is_empty(window) {
        return Ok(0);
    }

    let window_end = end_exclusive(window);
    if is_non_decreasing(covered) {
        return subtract_sorted_into(
            covered.iter().copied().filter(|r| !is_empty(*r)),
            window,
            window_end,
            output,
        );
    }

    SCRATCH.with(|scratch| {
        let mut buffer = scratch.borrow_mut();
        buffer.clear();
        buffer.extend(covered.iter().copied().filter(|r| !is_empty(*r)));
        buffer.sort_unstable_by_key(sort_key);
        // 这里 buffer 只是被读，输出另走 output，不会互相踩。
        let mut cursor = window.start;
        let mut count = 0usize;
        for run in Merged::new(buffer.iter().copied()) {
            if end_exclusive(run) <= cursor {
                continue;
            }
            if run.start >= window_end {
                break;
            }
            if run.start > cursor {
                if count >= output.len() {
                    return Err(ERR_CAPACITY);
                }
                output[count] = BRange {
                    start: cursor,
                    len: run.start.saturating_sub(cursor),
                };
                count += 1;
            }
            cursor = cursor.max(end_exclusive(run));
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
    })
}

/// 求差的线性扫描：输入必须已排序（快路径零分配）。
fn subtract_sorted_into<I: Iterator<Item = BRange>>(
    iter: I,
    window: BRange,
    window_end: i64,
    output: &mut [BRange],
) -> Result<usize, i64> {
    let mut cursor = window.start;
    let mut count = 0usize;

    for run in Merged::new(iter) {
        if end_exclusive(run) <= cursor {
            continue;
        }
        if run.start >= window_end {
            break;
        }
        if run.start > cursor {
            if count >= output.len() {
                return Err(ERR_CAPACITY);
            }
            output[count] = BRange {
                start: cursor,
                len: run.start.saturating_sub(cursor),
            };
            count += 1;
        }
        cursor = cursor.max(end_exclusive(run));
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

/// 把 FFI 入口的函数体包进 `catch_unwind`：panic 不穿过 C ABI，只回 [`ERR_PANIC`]。
///
/// 注意：真正的 `abort`（栈溢出、分配失败、`panic = "abort"` 的构建）拦不住，
/// 那些属于进程级故障；这里挡的是可恢复的实现 bug（越界、算术、`unwrap`）。
#[inline]
pub(crate) fn guard<F: FnOnce() -> i64>(body: F) -> i64 {
    match catch_unwind(AssertUnwindSafe(body)) {
        Ok(code) => code,
        Err(_) => ERR_PANIC,
    }
}

/// 合并区间。
///
/// # Safety
/// `input` 指向至少 `input_len` 个 `BRange`，`output` 指向至少 `output_cap` 个 `BRange`，
/// 两块内存在同一次调用内不得重叠。
#[no_mangle]
pub unsafe extern "C" fn bili_range_merge(
    input: *const BRange,
    input_len: usize,
    output: *mut BRange,
    output_cap: usize,
) -> i64 {
    if input.is_null() || output.is_null() {
        return ERR_NULL;
    }

    let input = slice::from_raw_parts(input, input_len);
    let output = slice::from_raw_parts_mut(output, output_cap);
    guard(|| match merge_into(input, output) {
        Ok(n) => n as i64,
        Err(code) => code,
    })
}

/// 求 `window` 内没被 `covered` 覆盖的部分。
///
/// # Safety
/// 同 [`bili_range_merge`]。
#[no_mangle]
pub unsafe extern "C" fn bili_range_subtract(
    covered: *const BRange,
    covered_len: usize,
    window: BRange,
    output: *mut BRange,
    output_cap: usize,
) -> i64 {
    if covered.is_null() || output.is_null() {
        return ERR_NULL;
    }

    let covered = slice::from_raw_parts(covered, covered_len);
    let output = slice::from_raw_parts_mut(output, output_cap);
    guard(|| match subtract_into(covered, window, output) {
        Ok(n) => n as i64,
        Err(code) => code,
    })
}

/// ABI 版本；托管侧启动时核对，不一致就退回 C# 实现。
#[no_mangle]
pub extern "C" fn bili_native_abi_version() -> u32 {
    1
}

#[cfg(test)]
mod tests {
    use super::*;

    fn merge(input: &[BRange]) -> Vec<BRange> {
        let mut out = vec![BRange { start: 0, len: 0 }; input.len().max(1) + 2];
        let n = merge_into(input, &mut out).expect("capacity");
        out[..n].to_vec()
    }

    fn merge_with_cap(input: &[BRange], cap: usize) -> Result<Vec<BRange>, i64> {
        let mut out = vec![BRange { start: 0, len: 0 }; cap];
        let n = merge_into(input, &mut out)?;
        Ok(out[..n].to_vec())
    }

    fn subtract(covered: &[BRange], window: BRange) -> Vec<BRange> {
        let mut out = vec![BRange { start: 0, len: 0 }; (covered.len() + 2).max(2)];
        let n = unsafe {
            bili_range_subtract(
                covered.as_ptr(),
                covered.len(),
                window,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert!(n >= 0, "subtract failed: {n}");
        out[..n as usize].to_vec()
    }

    #[test]
    fn merge_empty_input() {
        assert!(merge(&[]).is_empty());
    }

    #[test]
    fn merge_drops_empty_ranges() {
        let r = merge(&[BRange { start: 10, len: 0 }, BRange { start: 20, len: -5 }]);
        assert!(r.is_empty());
    }

    #[test]
    fn merge_adjacent_ranges_join() {
        let r = merge(&[BRange { start: 0, len: 10 }, BRange { start: 10, len: 10 }]);
        assert_eq!(r, vec![BRange { start: 0, len: 20 }]);
    }

    #[test]
    fn merge_keeps_gap() {
        let r = merge(&[BRange { start: 0, len: 10 }, BRange { start: 11, len: 10 }]);
        assert_eq!(
            r,
            vec![
                BRange { start: 0, len: 10 },
                BRange { start: 11, len: 10 }
            ]
        );
    }

    #[test]
    fn merge_handles_unsorted_and_nested() {
        let r = merge(&[
            BRange { start: 100, len: 50 },
            BRange { start: 0, len: 10 },
            BRange { start: 5, len: 100 },
        ]);
        assert_eq!(r, vec![BRange { start: 0, len: 150 }]);
    }

    #[test]
    fn merge_sorted_fast_path_matches_slow_path() {
        let sorted = [
            BRange { start: 0, len: 10 },
            BRange { start: 10, len: 5 },
            BRange { start: 40, len: 0 },
            BRange { start: 60, len: 7 },
        ];
        let shuffled = [
            BRange { start: 60, len: 7 },
            BRange { start: 10, len: 5 },
            BRange { start: 0, len: 10 },
            BRange { start: 40, len: 0 },
        ];
        assert!(is_non_decreasing(&sorted));
        assert!(!is_non_decreasing(&shuffled));
        assert_eq!(merge(&sorted), merge(&shuffled));
    }

    #[test]
    fn merge_in_place_path_when_capacity_is_tight() {
        // 4 个非空输入，合并后是 2 段；输出缓冲按 2 给，等于「刚好装下结果」。
        let input = [
            BRange { start: 210, len: 10 },
            BRange { start: 10, len: 10 },
            BRange { start: 200, len: 10 },
            BRange { start: 0, len: 10 },
        ];
        let expected = merge(&input);
        assert_eq!(expected.len(), 2, "合并后应为 2 段");

        // 缓冲区装得下全部非空输入：走「拷进缓冲区 + 原地排序 + 原地压缩」。
        assert_eq!(merge_with_cap(&input, input.len()).unwrap(), expected);
        // 缓冲区小于输入个数、但装得下结果：走线程本地暂存。
        assert_eq!(merge_with_cap(&input, 2).unwrap(), expected);
        // 连结果都放不下：报容量错误。
        assert_eq!(merge_with_cap(&input, 1), Err(ERR_CAPACITY));
    }

    #[test]
    fn merge_saturates_on_extreme_coordinates() {
        let r = merge(&[
            BRange { start: i64::MAX - 5, len: 10 },
            BRange { start: i64::MAX - 100, len: 1024 },
        ]);
        assert_eq!(r.len(), 1);
        assert_eq!(end_exclusive(r[0]), i64::MAX);
    }

    #[test]
    fn subtract_all_covered() {
        let r = subtract(&[BRange { start: 0, len: 100 }], BRange { start: 0, len: 100 });
        assert!(r.is_empty());
    }

    #[test]
    fn subtract_middle_gap() {
        let r = subtract(
            &[BRange { start: 0, len: 10 }, BRange { start: 20, len: 10 }],
            BRange { start: 0, len: 30 },
        );
        assert_eq!(r, vec![BRange { start: 10, len: 10 }]);
    }

    #[test]
    fn subtract_window_narrower_than_coverage() {
        let r = subtract(&[BRange { start: 0, len: 100 }], BRange { start: 40, len: 10 });
        assert!(r.is_empty());
    }

    #[test]
    fn subtract_head_and_tail() {
        let r = subtract(&[BRange { start: 10, len: 10 }], BRange { start: 0, len: 30 });
        assert_eq!(
            r,
            vec![
                BRange { start: 0, len: 10 },
                BRange { start: 20, len: 10 }
            ]
        );
    }

    #[test]
    fn subtract_sorted_and_unsorted_agree() {
        let sorted = [
            BRange { start: 0, len: 10 },
            BRange { start: 20, len: 10 },
            BRange { start: 60, len: 5 },
        ];
        let shuffled = [
            BRange { start: 20, len: 10 },
            BRange { start: 60, len: 5 },
            BRange { start: 0, len: 10 },
        ];
        let window = BRange { start: 0, len: 100 };
        assert_eq!(subtract(&sorted, window), subtract(&shuffled, window));
    }

    #[test]
    fn capacity_error_is_reported() {
        let input = [BRange { start: 0, len: 10 }, BRange { start: 20, len: 10 }];
        let mut out = [BRange { start: 0, len: 0 }; 1];
        let n = unsafe { bili_range_merge(input.as_ptr(), input.len(), out.as_mut_ptr(), out.len()) };
        assert_eq!(n, ERR_CAPACITY);
    }

    #[test]
    fn null_pointer_is_reported() {
        let n = unsafe { bili_range_merge(core::ptr::null(), 0, core::ptr::null_mut(), 0) };
        assert_eq!(n, ERR_NULL);
    }

    #[test]
    fn abi_version_is_stable() {
        assert_eq!(bili_native_abi_version(), 1);
    }
}

