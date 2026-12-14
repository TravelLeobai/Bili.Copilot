//! 「跳转时间」弹幕文本解析的原生实现（t151：把 C# 侧 DanmakuJumpDetector.TryParse 的
//! 三条 GeneratedRegex 下沉到 Rust）.
//!
//! 为什么值得下沉：`BuildJumpCandidates` 对一集里每条弹幕都调一次 `TryParse`，
//! 托管侧要跑三次正则匹配（带 `GeneratedRegex` 的 NFA/Dfa 状态机 + Match 对象分配）；
//! 这里是一次 UTF-8 字节扫描、零分配，命中与否只回一个整数。
//!
//! 语义与原三条正则逐条对应（顺序相同）：
//! 1. `^\s*(?:跳伞|跳至|跳转|空降|跳到)\s*[:：]?\s*(\d{1,2})\s*[:：]\s*(\d{2})\s*[:：]\s*(\d{2})\s*$` → h:mm:ss
//! 2. 同上但 `(\d{1,2}):(\d{2})` → mm:ss
//! 3. `^\s*(\d{1,2})\s*[:：]\s*(\d{2})\s*$`（仅 allow_bare）→ mm:ss
//!
//! 跨边界约束：只走 C ABI；返回 1=命中（*out_seconds 已写）/ 0=不命中 / 负数=错误码（-1 空指针 / -3 兜住的 panic）；
//! 导出函数包在 `guard` 里（panic 不过 FFI）。不改变 `bili_danmaku_abi_version`（新增导出函数，旧调用面不变）。

use core::slice;

/// 错误码：空指针。
const ERR_NULL: i64 = -1;

/// 读 1..=2 位 ASCII 数字。
fn read_1_2(b: &[u8], mut i: usize) -> Option<(u32, usize)> {
    let mut n: u32 = 0;
    let mut count = 0;
    while i < b.len() && count < 2 && b[i].is_ascii_digit() {
        n = n * 10 + (b[i] - b'0') as u32;
        i += 1;
        count += 1;
    }
    if count == 0 {
        None
    } else {
        Some((n, i))
    }
}

/// 读正好 2 位 ASCII 数字。
fn read_2(b: &[u8], i: usize) -> Option<(u32, usize)> {
    if i + 1 < b.len() && b[i].is_ascii_digit() && b[i + 1].is_ascii_digit() {
        Some(
            (((b[i] - b'0') as u32) * 10 + (b[i + 1] - b'0') as u32, i + 2),
        )
    } else {
        None
    }
}

/// `\s*` 的近似：ASCII 空白 + 不换行空格（U+00A0, C2 A0）+ 全角空格（U+3000, E3 80 80）.
/// .NET 的 `\s` 还含其余 Unicode 空白；中文弹幕里实际只会出现这几种，其余不回退（命中差异由 C# 侧回退正则兜住）.
fn skip_ws(b: &[u8], mut i: usize) -> usize {
    loop {
        if i >= b.len() {
            return i;
        }
        let c = b[i];
        if matches!(c, b' ' | b'\t' | b'\r' | b'\n' | 0x0b | 0x0c) {
            i += 1;
            continue;
        }
        if c == 0xC2 && i + 1 < b.len() && b[i + 1] == 0xA0 {
            i += 2;
            continue;
        }
        if c == 0xE3 && i + 2 < b.len() && b[i + 1] == 0x80 && b[i + 2] == 0x80 {
            i += 3;
            continue;
        }
        return i;
    }
}

/// 读冒号（ASCII `:` 或全角 `：`）。
fn eat_colon(b: &[u8], i: usize) -> Option<usize> {
    if i < b.len() {
        if b[i] == b':' {
            return Some(i + 1);
        }
        if b[i] == 0xEF && i + 2 < b.len() && b[i + 1] == 0xBC && b[i + 2] == 0x9A {
            return Some(i + 3);
        }
    }
    None
}

/// 尝试 `<digits> : <2 digits> : <2 digits> <end>`（前缀后的 h:mm:ss 形态）。
fn try_hms(b: &[u8], start: usize) -> Option<f64> {
    let (h, p) = read_1_2(b, start)?;
    let p = skip_ws(b, p);
    let p = eat_colon(b, p)?;
    let p = skip_ws(b, p);
    let (m, p) = read_2(b, p)?;
    let p = skip_ws(b, p);
    let p = eat_colon(b, p)?;
    let p = skip_ws(b, p);
    let (s, p) = read_2(b, p)?;
    if skip_ws(b, p) != b.len() {
        return None;
    }
    Some(h as f64 * 3600.0 + m as f64 * 60.0 + s as f64)
}

/// 尝试 `<1-2 digits> : <2 digits> <end>`（mm:ss 形态，前缀与裸时间共用）。
fn try_ms(b: &[u8], start: usize) -> Option<f64> {
    let (m, p) = read_1_2(b, start)?;
    let p = skip_ws(b, p);
    let p = eat_colon(b, p)?;
    let p = skip_ws(b, p);
    let (s, p) = read_2(b, p)?;
    if skip_ws(b, p) != b.len() {
        return None;
    }
    Some(m as f64 * 60.0 + s as f64)
}

/// 前缀词：跳伞 / 跳至 / 跳转 / 空降 / 跳到（每条 2 个汉字，UTF-8 6 字节）。
const PREFIXES: [&[u8]; 5] = [
    "跳伞".as_bytes(),
    "跳至".as_bytes(),
    "跳转".as_bytes(),
    "空降".as_bytes(),
    "跳到".as_bytes(),
];

/// 解析一段 UTF-8 弹幕文本，命中返回目标秒数。
pub fn parse_jump_seconds(b: &[u8], allow_bare: bool) -> Option<f64> {
    let mut i = skip_ws(b, 0);
    let mut prefixed = false;
    for p in PREFIXES {
        if b.len() - i >= p.len() && &b[i..i + p.len()] == p {
            i = skip_ws(b, i + p.len());
            prefixed = true;
            break;
        }
    }

    if prefixed {
        // 前缀后可选冒号（原正则 `\s*[:：]?\s*`）
        let j = skip_ws(b, i);
        i = match eat_colon(b, j) {
            Some(k) => skip_ws(b, k),
            None => j,
        };
        if let Some(sec) = try_hms(b, i) {
            return Some(sec);
        }
        return try_ms(b, i);
    }

    if allow_bare {
        return try_ms(b, i);
    }
    None
}

/// 解析「跳转时间」弹幕文本。`text` 是 UTF-8 指针、`len` 是字节数、`allow_bare` 非 0 表示允许裸 mm:ss。
///
/// # Safety
/// `text` 必须指向至少 `len` 个可读字节；`out_seconds` 必须指向可写的 `f64`（不可为 null）。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_parse_jump_time(
    text: *const u8,
    len: usize,
    allow_bare: u8,
    out_seconds: *mut f64,
) -> i64 {
    if text.is_null() || out_seconds.is_null() {
        return ERR_NULL;
    }
    let bytes = slice::from_raw_parts(text, len);
    // 兜住 panic（越界/算术）不让它穿过 FFI；-3 与其它模块的 ERR_PANIC 对齐.
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        match parse_jump_seconds(bytes, allow_bare != 0) {
            Some(sec) => {
                *out_seconds = sec;
                1
            }
            None => 0,
        }
    })) {
        Ok(v) => v,
        Err(_) => -3,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn p(s: &str) -> Option<f64> {
        parse_jump_seconds(s.as_bytes(), true)
    }

    #[test]
    fn hits_prefixed_and_bare() {
        assert_eq!(p("跳伞 1:23"), Some(83.0));
        assert_eq!(p("空降：02:05"), Some(125.0));
        assert_eq!(p(" 跳转 : 1 : 23 : 45 "), Some(5025.0));
        assert_eq!(p("05:07"), Some(307.0));
    }

    #[test]
    fn rejects_other_text() {
        assert_eq!(p("普通弹幕"), None);
        assert_eq!(p("1:2:3"), None);
        assert_eq!(parse_jump_seconds("05:07".as_bytes(), false), None);
        assert_eq!(p("跳伞 1:2"), None);
    }

    #[test]
    fn null_pointers_return_error() {
        let mut sec = 0f64;
        unsafe {
            assert_eq!(bili_danmaku_parse_jump_time(core::ptr::null(), 0, 1, &mut sec), ERR_NULL);
            assert_eq!(
                bili_danmaku_parse_jump_time("1:23".as_ptr(), 4, 1, core::ptr::null_mut()),
                ERR_NULL
            );
            assert_eq!(bili_danmaku_parse_jump_time("1:23".as_ptr(), 4, 1, &mut sec), 1);
            assert_eq!(sec, 83.0);
        }
    }
}
