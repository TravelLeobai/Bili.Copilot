//! Bili.Copilot 原生计算层。
//!
//! 目前只做一件事：字节区间集合运算（合并、求差）。对应托管侧
//! `MediaByteRanges.Merge` / `Subtract`，是媒体缓存代理每次 Range 请求都要走的纯计算。
//!
//! 跨边界约束：
//! - 只走 C ABI，只传 `#[repr(C)]` 定长结构 + 指针 + 长度，不传 `Vec` / `String` / `Result`；
//! - 输出写进**调用方给的缓冲区**，Rust 侧不分配、不持有托管内存；
//! - 返回值只用整数：>= 0 是写入条数，负数是错误码；
//! - `panic = "abort"`，unwind 不会穿过 FFI 边界；入口仍先校验空指针与长度。

use core::slice;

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

#[inline]
fn end_exclusive(r: BRange) -> i64 {
    r.start.saturating_add(r.len)
}

#[inline]
fn is_empty(r: BRange) -> bool {
    r.len <= 0
}

/// 合并重叠或首尾相接的区间（`item.start <= currentEnd` 就并，相等也算）。
fn merge_into(input: &[BRange], output: &mut [BRange]) -> Result<usize, i64> {
    let mut ordered: Vec<BRange> = input.iter().copied().filter(|r| !is_empty(*r)).collect();
    ordered.sort_unstable_by(|a, b| a.start.cmp(&b.start).then(a.len.cmp(&b.len)));

    let mut count = 0usize;
    let mut current: Option<BRange> = None;

    for item in ordered {
        match current {
            None => current = Some(item),
            Some(cur) => {
                if item.start <= end_exclusive(cur) {
                    let new_end = end_exclusive(cur).max(end_exclusive(item));
                    current = Some(BRange {
                        start: cur.start,
                        len: new_end - cur.start,
                    });
                } else {
                    if count >= output.len() {
                        return Err(ERR_CAPACITY);
                    }
                    output[count] = cur;
                    count += 1;
                    current = Some(item);
                }
            }
        }
    }

    if let Some(cur) = current {
        if count >= output.len() {
            return Err(ERR_CAPACITY);
        }
        output[count] = cur;
        count += 1;
    }

    Ok(count)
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
    match merge_into(input, output) {
        Ok(n) => n as i64,
        Err(code) => code,
    }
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

    if is_empty(window) {
        return 0;
    }

    let mut merged_buf = vec![BRange { start: 0, len: 0 }; covered.len().max(1)];
    let merged_len = match merge_into(covered, &mut merged_buf) {
        Ok(n) => n,
        Err(code) => return code,
    };

    let window_end = end_exclusive(window);
    let mut cursor = window.start;
    let mut count = 0usize;

    for item in &merged_buf[..merged_len] {
        if end_exclusive(*item) <= cursor {
            continue;
        }
        if item.start >= window_end {
            break;
        }
        if item.start > cursor {
            if count >= output.len() {
                return ERR_CAPACITY;
            }
            output[count] = BRange {
                start: cursor,
                len: item.start - cursor,
            };
            count += 1;
        }
        cursor = cursor.max(end_exclusive(*item));
        if cursor >= window_end {
            break;
        }
    }

    if cursor < window_end {
        if count >= output.len() {
            return ERR_CAPACITY;
        }
        output[count] = BRange {
            start: cursor,
            len: window_end - cursor,
        };
        count += 1;
    }

    count as i64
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
        let mut out = vec![BRange { start: 0, len: 0 }; input.len().max(1)];
        let n = merge_into(input, &mut out).expect("capacity");
        out[..n].to_vec()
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