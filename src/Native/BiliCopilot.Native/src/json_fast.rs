//! 通用零拷贝 JSON 扫描（token 流）与评论页批量字段提取。
//!
//! 跨边界设计：
//! - 所有输出都写进调用方给的定长数组 / 单一 UTF-8 Arena，Rust 侧不为解析结果分配堆内存；
//! - `JsonToken` 只记录 input 内的 `(offset, len)`，不复制字符串，调用方按需取切片；
//! - 评论页提取一次扫完 `data.replies[]`，直接给出 `rpid -> current_level`，
//!   省掉托管侧整棵 `JsonDocument` DOM；
//! - 非法 JSON / 编码错误 / 超深嵌套只回负错误码，托管侧退回 `System.Text.Json`。

use core::slice;

use crate::{guard, ERR_CAPACITY, ERR_NULL};

/// JSON 语法非法 / 编码非法 / 嵌套或节点数超限。
pub const JSON_ERR_FORMAT: i64 = -4;

const MAX_DEPTH: usize = 64;

fn format_err() -> i64 {
    JSON_ERR_FORMAT
}

/// Arena 内的 UTF-8 字符串切片定位（与直播/媒体 ABI 的 Slice 布局一致）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct JsonStr {
    pub offset: u32,
    pub len: u32,
}

const _: () = assert!(core::mem::size_of::<JsonStr>() == 8);
const _: () = assert!(core::mem::align_of::<JsonStr>() == 4);

pub const JSON_TOKEN_OBJECT_START: u32 = 1;
pub const JSON_TOKEN_OBJECT_END: u32 = 2;
pub const JSON_TOKEN_ARRAY_START: u32 = 3;
pub const JSON_TOKEN_ARRAY_END: u32 = 4;
pub const JSON_TOKEN_STRING: u32 = 5;
pub const JSON_TOKEN_NUMBER: u32 = 6;
pub const JSON_TOKEN_TRUE: u32 = 7;
pub const JSON_TOKEN_FALSE: u32 = 8;
pub const JSON_TOKEN_NULL: u32 = 9;

/// 该字符串 token 是对象的 key。
pub const JSON_TOKEN_FLAG_KEY: u32 = 1 << 0;
/// 该字符串 token 的原始切片里含反斜杠转义。
pub const JSON_TOKEN_FLAG_ESCAPE: u32 = 1 << 1;

/// 零拷贝 token：`offset`/`len` 指向输入 JSON 的原始字节。
///
/// - 字符串：`[offset, offset+len)` 是引号之间的内容（可能含转义，看 `flags`）；
/// - 数字 / true / false / null：`[offset, offset+len)` 是字面量原文；
/// - 对象/数组起止：`offset` 是括号所在位置，`len` 为 0；
/// - `depth`：根容器为 0，元素/成员值逐层 +1；结束 token 回到对应容器自身的层级。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct JsonToken {
    pub kind: u32,
    pub flags: u32,
    pub offset: u64,
    pub len: u64,
    pub depth: u32,
    pub reserved: u32,
}

const _: () = assert!(core::mem::size_of::<JsonToken>() == 32);
const _: () = assert!(core::mem::align_of::<JsonToken>() == 8);

/// 评论回复的 `rpid` 与发送者等级（与托管侧 `JsonCommentLevelNative` 对应）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct JsonCommentLevel {
    /// Arena 内的 rpid 字符串.
    pub rpid: JsonStr,
    pub level: i32,
    pub reserved: i32,
}

const _: () = assert!(core::mem::size_of::<JsonCommentLevel>() == 16);

// ============================================================================
// Zero-copy validating tokenizer
// ============================================================================

#[inline]
fn escape_flag(has_escape: bool) -> u32 {
    if has_escape {
        JSON_TOKEN_FLAG_ESCAPE
    } else {
        0
    }
}

struct TokenParser<'a, F: FnMut(JsonToken) -> Result<(), i64>> {
    bytes: &'a [u8],
    pos: usize,
    sink: F,
    count: usize,
}

impl<'a, F: FnMut(JsonToken) -> Result<(), i64>> TokenParser<'a, F> {
    #[inline]
    fn emit(&mut self, token: JsonToken) -> Result<(), i64> {
        self.count += 1;
        (self.sink)(token)
    }

    #[inline]
    fn skip_ws(&mut self) {
        while let Some(&b) = self.bytes.get(self.pos) {
            if matches!(b, b' ' | b'\t' | b'\r' | b'\n') {
                self.pos += 1;
            } else {
                break;
            }
        }
    }

    #[inline]
    fn peek(&mut self) -> Option<u8> {
        self.skip_ws();
        self.bytes.get(self.pos).copied()
    }

    fn parse_value(&mut self, depth: usize) -> Result<(), i64> {
        if depth > MAX_DEPTH {
            return Err(format_err());
        }
        self.skip_ws();
        let Some(first) = self.bytes.get(self.pos).copied() else {
            return Err(format_err());
        };
        match first {
            b'{' => self.parse_object(depth),
            b'[' => self.parse_array(depth),
            b'"' => {
                let (offset, len, has_escape) = self.scan_string()?;
                self.emit(JsonToken {
                    kind: JSON_TOKEN_STRING,
                    flags: escape_flag(has_escape),
                    offset: offset as u64,
                    len: len as u64,
                    depth: depth as u32,
                    reserved: 0,
                })
            }
            b'-' | b'0'..=b'9' => {
                let (offset, len) = self.scan_number()?;
                self.emit(JsonToken {
                    kind: JSON_TOKEN_NUMBER,
                    flags: 0,
                    offset: offset as u64,
                    len: len as u64,
                    depth: depth as u32,
                    reserved: 0,
                })
            }
            b't' => self.literal(b"true", JSON_TOKEN_TRUE, depth),
            b'f' => self.literal(b"false", JSON_TOKEN_FALSE, depth),
            b'n' => self.literal(b"null", JSON_TOKEN_NULL, depth),
            _ => Err(format_err()),
        }
    }

    fn literal(&mut self, text: &[u8], kind: u32, depth: usize) -> Result<(), i64> {
        if self.bytes.get(self.pos..self.pos + text.len()) != Some(text) {
            return Err(format_err());
        }
        let offset = self.pos;
        self.pos += text.len();
        self.emit(JsonToken {
            kind,
            flags: 0,
            offset: offset as u64,
            len: text.len() as u64,
            depth: depth as u32,
            reserved: 0,
        })
    }

    fn parse_object(&mut self, depth: usize) -> Result<(), i64> {
        let start = self.pos;
        self.pos += 1;
        self.emit(JsonToken {
            kind: JSON_TOKEN_OBJECT_START,
            flags: 0,
            offset: start as u64,
            len: 0,
            depth: depth as u32,
            reserved: 0,
        })?;

        if self.peek() == Some(b'}') {
            let end = self.pos;
            self.pos += 1;
            return self.emit(JsonToken {
                kind: JSON_TOKEN_OBJECT_END,
                flags: 0,
                offset: end as u64,
                len: 0,
                depth: depth as u32,
                reserved: 0,
            });
        }

        loop {
            self.skip_ws();
            if self.bytes.get(self.pos) != Some(&b'"') {
                return Err(format_err());
            }
            let (koff, klen, kesc) = self.scan_string()?;
            self.emit(JsonToken {
                kind: JSON_TOKEN_STRING,
                flags: JSON_TOKEN_FLAG_KEY | escape_flag(kesc),
                offset: koff as u64,
                len: klen as u64,
                depth: (depth + 1) as u32,
                reserved: 0,
            })?;

            if self.peek() != Some(b':') {
                return Err(format_err());
            }
            self.pos += 1;
            self.parse_value(depth + 1)?;

            match self.peek() {
                Some(b',') => self.pos += 1,
                Some(b'}') => {
                    let end = self.pos;
                    self.pos += 1;
                    return self.emit(JsonToken {
                        kind: JSON_TOKEN_OBJECT_END,
                        flags: 0,
                        offset: end as u64,
                        len: 0,
                        depth: depth as u32,
                        reserved: 0,
                    });
                }
                _ => return Err(format_err()),
            }
        }
    }

    fn parse_array(&mut self, depth: usize) -> Result<(), i64> {
        let start = self.pos;
        self.pos += 1;
        self.emit(JsonToken {
            kind: JSON_TOKEN_ARRAY_START,
            flags: 0,
            offset: start as u64,
            len: 0,
            depth: depth as u32,
            reserved: 0,
        })?;

        if self.peek() == Some(b']') {
            let end = self.pos;
            self.pos += 1;
            return self.emit(JsonToken {
                kind: JSON_TOKEN_ARRAY_END,
                flags: 0,
                offset: end as u64,
                len: 0,
                depth: depth as u32,
                reserved: 0,
            });
        }

        loop {
            self.parse_value(depth + 1)?;
            match self.peek() {
                Some(b',') => self.pos += 1,
                Some(b']') => {
                    let end = self.pos;
                    self.pos += 1;
                    return self.emit(JsonToken {
                        kind: JSON_TOKEN_ARRAY_END,
                        flags: 0,
                        offset: end as u64,
                        len: 0,
                        depth: depth as u32,
                        reserved: 0,
                    });
                }
                _ => return Err(format_err()),
            }
        }
    }

    /// 扫描一个字符串（当前位置必须在 `"`），返回引号内内容的位置、长度与是否含转义。
    fn scan_string(&mut self) -> Result<(usize, usize, bool), i64> {
        if self.bytes.get(self.pos) != Some(&b'"') {
            return Err(format_err());
        }
        self.pos += 1;
        let start = self.pos;
        let mut has_escape = false;
        loop {
            let Some(&b) = self.bytes.get(self.pos) else {
                return Err(format_err());
            };
            match b {
                b'"' => {
                    let end = self.pos;
                    self.pos += 1;
                    return Ok((start, end - start, has_escape));
                }
                b'\\' => {
                    has_escape = true;
                    self.pos += 1;
                    self.skip_escape_body()?;
                }
                0x00..=0x1f => return Err(format_err()),
                _ => self.pos += 1,
            }
        }
    }

    /// 反斜杠已消费，校验并跳过转义体（`\uXXXX` 的 X 为十六进制）。
    fn skip_escape_body(&mut self) -> Result<(), i64> {
        let Some(&e) = self.bytes.get(self.pos) else {
            return Err(format_err());
        };
        match e {
            b'"' | b'\\' | b'/' | b'b' | b'f' | b'n' | b'r' | b't' => {
                self.pos += 1;
                Ok(())
            }
            b'u' => {
                if self.pos + 5 > self.bytes.len() {
                    return Err(format_err());
                }
                for k in 1..5 {
                    if !self.bytes[self.pos + k].is_ascii_hexdigit() {
                        return Err(format_err());
                    }
                }
                self.pos += 5;
                Ok(())
            }
            _ => Err(format_err()),
        }
    }

    fn scan_number(&mut self) -> Result<(usize, usize), i64> {
        let start = self.pos;
        if self.bytes.get(self.pos) == Some(&b'-') {
            self.pos += 1;
        }
        match self.bytes.get(self.pos) {
            Some(b'0') => self.pos += 1,
            Some(b'1'..=b'9') => {
                self.pos += 1;
                while matches!(self.bytes.get(self.pos), Some(b'0'..=b'9')) {
                    self.pos += 1;
                }
            }
            _ => return Err(format_err()),
        }
        if self.bytes.get(self.pos) == Some(&b'.') {
            self.pos += 1;
            let frac = self.pos;
            while matches!(self.bytes.get(self.pos), Some(b'0'..=b'9')) {
                self.pos += 1;
            }
            if self.pos == frac {
                return Err(format_err());
            }
        }
        if matches!(self.bytes.get(self.pos), Some(b'e') | Some(b'E')) {
            self.pos += 1;
            if matches!(self.bytes.get(self.pos), Some(b'+') | Some(b'-')) {
                self.pos += 1;
            }
            let exp = self.pos;
            while matches!(self.bytes.get(self.pos), Some(b'0'..=b'9')) {
                self.pos += 1;
            }
            if self.pos == exp {
                return Err(format_err());
            }
        }
        Ok((start, self.pos - start))
    }
}

/// 流式扫描一段 JSON：按文档顺序把每个 token 交给 `sink`，全程不分配。
///
/// `sink` 返回 `Err` 时立即中止并原样返回该错误（FFI 用它在输出数组不够时回 `ERR_CAPACITY`）。
/// 返回成功时给出 token 总数。
pub fn scan_json<F>(input: &[u8], sink: F) -> Result<usize, i64>
where
    F: FnMut(JsonToken) -> Result<(), i64>,
{
    if core::str::from_utf8(input).is_err() {
        return Err(format_err());
    }
    let mut parser = TokenParser {
        bytes: input,
        pos: 0,
        sink,
        count: 0,
    };
    parser.parse_value(0)?;
    parser.skip_ws();
    if parser.pos != input.len() {
        return Err(format_err());
    }
    Ok(parser.count)
}

/// JSON 引擎 ABI 版本号。
#[no_mangle]
pub extern "C" fn bili_json_abi_version() -> u32 {
    1
}

/// 把原始 UTF-8 JSON 拆成零拷贝 token 流。
///
/// - `out_tokens_cap == 0`：只计数不写出（`out_tokens` 可为空），返回 token 总数；
/// - 否则逐个写入 `out_tokens`，容量不够返回 `ERR_CAPACITY`（此时调用方可按返回值扩容重试，
///   或先用 cap=0 求所需数量）；
/// - JSON 非法返回 `JSON_ERR_FORMAT`；空指针返回 `ERR_NULL`。
///
/// # Safety
/// `input_len > 0` 时 `input` 必须可读 `input_len` 字节；`out_tokens_cap > 0` 时 `out_tokens`
/// 必须可写 `out_tokens_cap` 个 `JsonToken`；两块内存不得重叠。
#[no_mangle]
pub unsafe extern "C" fn bili_json_tokenize(
    input: *const u8,
    input_len: usize,
    out_tokens: *mut JsonToken,
    out_tokens_cap: usize,
) -> i64 {
    if (input_len > 0 && input.is_null()) || (out_tokens_cap > 0 && out_tokens.is_null()) {
        return ERR_NULL;
    }
    let bytes = if input_len == 0 {
        &[][..]
    } else {
        slice::from_raw_parts(input, input_len)
    };

    guard(|| {
        if out_tokens_cap == 0 {
            return match scan_json(bytes, |_| Ok(())) {
                Ok(count) => count as i64,
                Err(code) => code,
            };
        }

        let out = slice::from_raw_parts_mut(out_tokens, out_tokens_cap);
        let mut written = 0usize;
        let result = scan_json(bytes, |token| {
            if written >= out.len() {
                return Err(ERR_CAPACITY);
            }
            out[written] = token;
            written += 1;
            Ok(())
        });
        match result {
            Ok(count) => count as i64,
            Err(code) => code,
        }
    })
}

// ============================================================================
// Comment page extractor: data.replies[].{rpid, rpid_str, member.level_info.current_level}
// ============================================================================

#[derive(Clone, Copy)]
struct RawStr<'a> {
    slice: &'a [u8],
    has_escape: bool,
}

impl<'a> RawStr<'a> {
    #[inline]
    fn eq_ascii(&self, target: &[u8]) -> bool {
        !self.has_escape && self.slice == target
    }
}

struct Cursor<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> Cursor<'a> {
    #[inline]
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, pos: 0 }
    }

    #[inline]
    fn skip_ws(&mut self) {
        while let Some(&b) = self.bytes.get(self.pos) {
            if matches!(b, b' ' | b'\t' | b'\r' | b'\n') {
                self.pos += 1;
            } else {
                break;
            }
        }
    }

    #[inline]
    fn peek(&mut self) -> Option<u8> {
        self.skip_ws();
        self.bytes.get(self.pos).copied()
    }

    #[inline]
    fn expect(&mut self, expected: u8) -> Result<(), i64> {
        if self.peek() == Some(expected) {
            self.pos += 1;
            Ok(())
        } else {
            Err(format_err())
        }
    }

    fn skip_escape_body(&mut self) -> Result<(), i64> {
        let Some(&e) = self.bytes.get(self.pos) else {
            return Err(format_err());
        };
        match e {
            b'"' | b'\\' | b'/' | b'b' | b'f' | b'n' | b'r' | b't' => {
                self.pos += 1;
                Ok(())
            }
            b'u' => {
                if self.pos + 5 > self.bytes.len() {
                    return Err(format_err());
                }
                for k in 1..5 {
                    if !self.bytes[self.pos + k].is_ascii_hexdigit() {
                        return Err(format_err());
                    }
                }
                self.pos += 5;
                Ok(())
            }
            _ => Err(format_err()),
        }
    }

    fn skip_string(&mut self) -> Result<(), i64> {
        if self.bytes.get(self.pos) != Some(&b'"') {
            return Err(format_err());
        }
        self.pos += 1;
        loop {
            let Some(&b) = self.bytes.get(self.pos) else {
                return Err(format_err());
            };
            match b {
                b'"' => {
                    self.pos += 1;
                    return Ok(());
                }
                b'\\' => {
                    self.pos += 1;
                    self.skip_escape_body()?;
                }
                0x00..=0x1f => return Err(format_err()),
                _ => self.pos += 1,
            }
        }
    }

    fn read_string(&mut self) -> Result<RawStr<'a>, i64> {
        self.skip_ws();
        if self.bytes.get(self.pos) != Some(&b'"') {
            return Err(format_err());
        }
        self.pos += 1;
        let start = self.pos;
        let mut has_escape = false;
        loop {
            let Some(&b) = self.bytes.get(self.pos) else {
                return Err(format_err());
            };
            match b {
                b'"' => {
                    let end = self.pos;
                    self.pos += 1;
                    return Ok(RawStr {
                        slice: &self.bytes[start..end],
                        has_escape,
                    });
                }
                b'\\' => {
                    has_escape = true;
                    self.pos += 1;
                    self.skip_escape_body()?;
                }
                0x00..=0x1f => return Err(format_err()),
                _ => self.pos += 1,
            }
        }
    }

    fn read_number(&mut self) -> Result<&'a [u8], i64> {
        self.skip_ws();
        let start = self.pos;
        if self.bytes.get(self.pos) == Some(&b'-') {
            self.pos += 1;
        }
        match self.bytes.get(self.pos) {
            Some(b'0') => self.pos += 1,
            Some(b'1'..=b'9') => {
                self.pos += 1;
                while matches!(self.bytes.get(self.pos), Some(b'0'..=b'9')) {
                    self.pos += 1;
                }
            }
            _ => return Err(format_err()),
        }
        if self.bytes.get(self.pos) == Some(&b'.') {
            self.pos += 1;
            let frac = self.pos;
            while matches!(self.bytes.get(self.pos), Some(b'0'..=b'9')) {
                self.pos += 1;
            }
            if self.pos == frac {
                return Err(format_err());
            }
        }
        if matches!(self.bytes.get(self.pos), Some(b'e') | Some(b'E')) {
            self.pos += 1;
            if matches!(self.bytes.get(self.pos), Some(b'+') | Some(b'-')) {
                self.pos += 1;
            }
            let exp = self.pos;
            while matches!(self.bytes.get(self.pos), Some(b'0'..=b'9')) {
                self.pos += 1;
            }
            if self.pos == exp {
                return Err(format_err());
            }
        }
        Ok(&self.bytes[start..self.pos])
    }

    fn skip_literal(&mut self, text: &[u8]) -> Result<(), i64> {
        if self.bytes.get(self.pos..self.pos + text.len()) != Some(text) {
            return Err(format_err());
        }
        self.pos += text.len();
        Ok(())
    }

    fn skip_value(&mut self, depth: usize) -> Result<(), i64> {
        if depth > MAX_DEPTH {
            return Err(format_err());
        }
        match self.peek() {
            Some(b'"') => self.skip_ws_then_string(),
            Some(b'{') => {
                self.pos += 1;
                if self.peek() == Some(b'}') {
                    self.pos += 1;
                    return Ok(());
                }
                loop {
                    self.skip_ws();
                    self.skip_string()?;
                    self.expect(b':')?;
                    self.skip_value(depth + 1)?;
                    match self.peek() {
                        Some(b',') => self.pos += 1,
                        Some(b'}') => {
                            self.pos += 1;
                            return Ok(());
                        }
                        _ => return Err(format_err()),
                    }
                }
            }
            Some(b'[') => {
                self.pos += 1;
                if self.peek() == Some(b']') {
                    self.pos += 1;
                    return Ok(());
                }
                loop {
                    self.skip_value(depth + 1)?;
                    match self.peek() {
                        Some(b',') => self.pos += 1,
                        Some(b']') => {
                            self.pos += 1;
                            return Ok(());
                        }
                        _ => return Err(format_err()),
                    }
                }
            }
            Some(b't') => self.skip_literal(b"true"),
            Some(b'f') => self.skip_literal(b"false"),
            Some(b'n') => self.skip_literal(b"null"),
            Some(b'-' | b'0'..=b'9') => {
                self.read_number()?;
                Ok(())
            }
            _ => Err(format_err()),
        }
    }

    #[inline]
    fn skip_ws_then_string(&mut self) -> Result<(), i64> {
        self.skip_ws();
        self.skip_string()
    }
}

struct ArenaWriter<'a> {
    buf: &'a mut [u8],
    pos: usize,
}

impl<'a> ArenaWriter<'a> {
    #[inline]
    fn new(buf: &'a mut [u8]) -> Self {
        Self { buf, pos: 0 }
    }

    fn write_bytes(&mut self, bytes: &[u8]) -> Result<JsonStr, i64> {
        let end = self.pos.checked_add(bytes.len()).ok_or(ERR_CAPACITY)?;
        if end > self.buf.len() || end > u32::MAX as usize {
            return Err(ERR_CAPACITY);
        }
        let offset = self.pos;
        self.buf[offset..end].copy_from_slice(bytes);
        self.pos = end;
        Ok(JsonStr {
            offset: offset as u32,
            len: bytes.len() as u32,
        })
    }

    fn write_byte(&mut self, b: u8) -> Result<(), i64> {
        if self.pos >= self.buf.len() || self.pos >= u32::MAX as usize {
            return Err(ERR_CAPACITY);
        }
        self.buf[self.pos] = b;
        self.pos += 1;
        Ok(())
    }

    fn write_byte_tail(&mut self, b: u8) -> bool {
        if self.pos >= self.buf.len() || self.pos >= u32::MAX as usize {
            return false;
        }
        self.buf[self.pos] = b;
        self.pos += 1;
        true
    }

    fn write_json_str(&mut self, raw: RawStr<'_>) -> Result<JsonStr, i64> {
        if !raw.has_escape {
            return self.write_bytes(raw.slice);
        }
        let start = self.pos;
        let bytes = raw.slice;
        let mut i = 0usize;
        while i < bytes.len() {
            let b = bytes[i];
            if b != b'\\' {
                if !self.write_byte_tail(b) {
                    return Err(ERR_CAPACITY);
                }
                i += 1;
                continue;
            }
            i += 1;
            let Some(&esc) = bytes.get(i) else {
                return Err(format_err());
            };
            i += 1;
            match esc {
                b'"' => self.write_byte(b'"')?,
                b'\\' => self.write_byte(b'\\')?,
                b'/' => self.write_byte(b'/')?,
                b'b' => self.write_byte(0x08)?,
                b'f' => self.write_byte(0x0c)?,
                b'n' => self.write_byte(b'\n')?,
                b'r' => self.write_byte(b'\r')?,
                b't' => self.write_byte(b'\t')?,
                b'u' => {
                    let Some(code) = parse_hex4(bytes.get(i..).unwrap_or(&[])) else {
                        return Err(format_err());
                    };
                    i += 4;
                    let ch = if (0xD800..=0xDBFF).contains(&code) {
                        if bytes.len() >= i + 6 && bytes[i] == b'\\' && bytes[i + 1] == b'u' {
                            if let Some(low) = parse_hex4(&bytes[i + 2..]) {
                                if (0xDC00..=0xDFFF).contains(&low) {
                                    i += 6;
                                    let cp = 0x10000
                                        + (((code as u32 - 0xD800) << 10)
                                            | (low as u32 - 0xDC00));
                                    char::from_u32(cp).unwrap_or(char::REPLACEMENT_CHARACTER)
                                } else {
                                    char::REPLACEMENT_CHARACTER
                                }
                            } else {
                                return Err(format_err());
                            }
                        } else {
                            char::REPLACEMENT_CHARACTER
                        }
                    } else if (0xDC00..=0xDFFF).contains(&code) {
                        char::REPLACEMENT_CHARACTER
                    } else {
                        char::from_u32(code as u32).unwrap_or(char::REPLACEMENT_CHARACTER)
                    };
                    let mut utf8 = [0u8; 4];
                    for &cb in ch.encode_utf8(&mut utf8).as_bytes() {
                        self.write_byte(cb)?;
                    }
                }
                _ => return Err(format_err()),
            }
        }
        let len = self.pos - start;
        if len > u32::MAX as usize || start > u32::MAX as usize {
            return Err(ERR_CAPACITY);
        }
        Ok(JsonStr {
            offset: start as u32,
            len: len as u32,
        })
    }
}

fn parse_hex4(b: &[u8]) -> Option<u16> {
    if b.len() < 4 {
        return None;
    }
    let mut val = 0u16;
    for &ch in &b[..4] {
        let d = match ch {
            b'0'..=b'9' => ch - b'0',
            b'a'..=b'f' => ch - b'a' + 10,
            b'A'..=b'F' => ch - b'A' + 10,
            _ => return None,
        };
        val = (val << 4) | (d as u16);
    }
    Some(val)
}

fn parse_level_info(cur: &mut Cursor<'_>) -> Result<Option<i32>, i64> {
    cur.expect(b'{')?;
    let mut level = None;
    if cur.peek() == Some(b'}') {
        cur.pos += 1;
        return Ok(None);
    }
    loop {
        let key = cur.read_string()?;
        cur.expect(b':')?;
        if key.eq_ascii(b"current_level") {
            if matches!(cur.peek(), Some(b'-' | b'0'..=b'9')) {
                let raw = cur.read_number()?;
                // 与 C# TryGetInt32 一致：小数 / 科学计数法不接受。
                if !raw.contains(&b'.') && !raw.contains(&b'e') && !raw.contains(&b'E') {
                    if let Ok(text) = core::str::from_utf8(raw) {
                        level = text.parse::<i32>().ok();
                    }
                }
            } else {
                cur.skip_value(0)?;
            }
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => {
                cur.pos += 1;
                break;
            }
            _ => return Err(format_err()),
        }
    }
    Ok(level)
}

fn parse_member(cur: &mut Cursor<'_>) -> Result<Option<i32>, i64> {
    cur.expect(b'{')?;
    let mut level = None;
    if cur.peek() == Some(b'}') {
        cur.pos += 1;
        return Ok(None);
    }
    loop {
        let key = cur.read_string()?;
        cur.expect(b':')?;
        if key.eq_ascii(b"level_info") {
            if cur.peek() == Some(b'{') {
                level = parse_level_info(cur)?;
            } else {
                cur.skip_value(0)?;
            }
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => {
                cur.pos += 1;
                break;
            }
            _ => return Err(format_err()),
        }
    }
    Ok(level)
}

fn parse_reply(
    cur: &mut Cursor<'_>,
    out: &mut [JsonCommentLevel],
    count: &mut usize,
    arena: &mut ArenaWriter<'_>,
) -> Result<(), i64> {
    cur.expect(b'{')?;
    let mut rpid_str: Option<RawStr<'_>> = None;
    let mut rpid_num: Option<&[u8]> = None;
    let mut level: Option<i32> = None;
    if cur.peek() == Some(b'}') {
        cur.pos += 1;
        return Ok(());
    }
    loop {
        let key = cur.read_string()?;
        cur.expect(b':')?;
        if key.eq_ascii(b"rpid_str") {
            if cur.peek() == Some(b'"') {
                rpid_str = Some(cur.read_string()?);
            } else {
                cur.skip_value(0)?;
            }
        } else if key.eq_ascii(b"rpid") {
            match cur.peek() {
                Some(b'"') => {
                    if rpid_str.is_none() {
                        rpid_str = Some(cur.read_string()?);
                    } else {
                        cur.skip_value(0)?;
                    }
                }
                Some(b'-' | b'0'..=b'9') => {
                    rpid_num = Some(cur.read_number()?);
                }
                _ => cur.skip_value(0)?,
            }
        } else if key.eq_ascii(b"member") {
            if cur.peek() == Some(b'{') {
                if let Some(lv) = parse_member(cur)? {
                    level = Some(lv);
                }
            } else {
                cur.skip_value(0)?;
            }
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => {
                cur.pos += 1;
                break;
            }
            _ => return Err(format_err()),
        }
    }

    let Some(level) = level else {
        return Ok(());
    };
    let id = match rpid_str {
        Some(s) => {
            if s.slice.is_empty() {
                return Ok(());
            }
            s
        }
        None => match rpid_num {
            Some(n) if !n.is_empty() => RawStr {
                slice: n,
                has_escape: false,
            },
            _ => return Ok(()),
        },
    };

    if *count >= out.len() {
        return Err(ERR_CAPACITY);
    }
    let rpid = arena.write_json_str(id)?;
    out[*count] = JsonCommentLevel {
        rpid,
        level,
        reserved: 0,
    };
    *count += 1;
    Ok(())
}

fn parse_replies(
    cur: &mut Cursor<'_>,
    out: &mut [JsonCommentLevel],
    count: &mut usize,
    arena: &mut ArenaWriter<'_>,
) -> Result<(), i64> {
    cur.expect(b'[')?;
    if cur.peek() == Some(b']') {
        cur.pos += 1;
        return Ok(());
    }
    loop {
        if cur.peek() == Some(b'{') {
            parse_reply(cur, out, count, arena)?;
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b']') => {
                cur.pos += 1;
                break;
            }
            _ => return Err(format_err()),
        }
    }
    Ok(())
}

fn parse_data(
    cur: &mut Cursor<'_>,
    out: &mut [JsonCommentLevel],
    count: &mut usize,
    arena: &mut ArenaWriter<'_>,
) -> Result<(), i64> {
    cur.expect(b'{')?;
    if cur.peek() == Some(b'}') {
        cur.pos += 1;
        return Ok(());
    }
    loop {
        let key = cur.read_string()?;
        cur.expect(b':')?;
        if key.eq_ascii(b"replies") {
            if cur.peek() == Some(b'[') {
                parse_replies(cur, out, count, arena)?;
            } else {
                cur.skip_value(0)?;
            }
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => {
                cur.pos += 1;
                break;
            }
            _ => return Err(format_err()),
        }
    }
    Ok(())
}

/// 从 `/x/v2/reply` 响应里提取顶层 `data.replies[]` 的 `rpid -> level_info.current_level`。
///
/// 规则与托管侧 `CommentLevelEnricher` 一致：优先 `rpid_str`，否则 `rpid` 数字；
/// 缺 rpid / member / level_info / current_level 的回复跳过；楼中楼 `replies` 不递归。
pub fn extract_comment_levels(
    input: &[u8],
    out: &mut [JsonCommentLevel],
    arena: &mut [u8],
) -> Result<(usize, usize), i64> {
    if core::str::from_utf8(input).is_err() {
        return Err(format_err());
    }
    let mut cur = Cursor::new(input);
    let mut count = 0usize;
    let mut arena = ArenaWriter::new(arena);

    cur.expect(b'{')?;
    if cur.peek() == Some(b'}') {
        // 空对象：合法 JSON，但没有 data.replies。
        cur.pos += 1;
    } else {
        loop {
            let key = cur.read_string()?;
            cur.expect(b':')?;
            if key.eq_ascii(b"data") {
                if cur.peek() == Some(b'{') {
                    parse_data(&mut cur, out, &mut count, &mut arena)?;
                } else {
                    cur.skip_value(0)?;
                }
            } else {
                cur.skip_value(0)?;
            }
            match cur.peek() {
                Some(b',') => cur.pos += 1,
                Some(b'}') => {
                    cur.pos += 1;
                    break;
                }
                _ => return Err(format_err()),
            }
        }
    }
    cur.skip_ws();
    if cur.pos != input.len() {
        return Err(format_err());
    }
    Ok((count, arena.pos))
}

/// 批量提取评论页里每条回复的 `rpid` 与发送者等级。
///
/// 返回值：>= 0 为写入的条目数；负数错误码（`ERR_NULL` / `ERR_CAPACITY` / `JSON_ERR_FORMAT`）。
/// `out_arena_used` 写出实际使用的 Arena 字节数。
///
/// # Safety
/// - `out_arena_used` 必须非空；
/// - `input_len > 0` 时 `input` 必须可读 `input_len` 字节；
/// - `out_cap > 0` 时 `out` 必须可写 `out_cap` 个 `JsonCommentLevel`；
/// - `arena_cap > 0` 时 `arena` 必须可写 `arena_cap` 字节；
/// - 输入与输出缓冲区不得重叠。
#[no_mangle]
pub unsafe extern "C" fn bili_json_extract_comment_levels(
    input: *const u8,
    input_len: usize,
    out: *mut JsonCommentLevel,
    out_cap: usize,
    arena: *mut u8,
    arena_cap: usize,
    out_arena_used: *mut usize,
) -> i64 {
    if out_arena_used.is_null()
        || (input_len > 0 && input.is_null())
        || (out_cap > 0 && out.is_null())
        || (arena_cap > 0 && arena.is_null())
    {
        return ERR_NULL;
    }
    *out_arena_used = 0;
    if input_len == 0 {
        return JSON_ERR_FORMAT;
    }

    let bytes = slice::from_raw_parts(input, input_len);
    let out_slice = if out_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(out, out_cap)
    };
    let arena_slice = if arena_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(arena, arena_cap)
    };

    guard(|| match extract_comment_levels(bytes, out_slice, arena_slice) {
        Ok((count, used)) => {
            *out_arena_used = used;
            count as i64
        }
        Err(code) => code,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn tokenize_all(json: &[u8]) -> Result<Vec<JsonToken>, i64> {
        let count = scan_json(json, |_| Ok(()))?;
        let mut tokens = Vec::with_capacity(count);
        scan_json(json, |t| {
            tokens.push(t);
            Ok(())
        })?;
        assert_eq!(tokens.len(), count);
        Ok(tokens)
    }

    fn ffi_tokenize(json: &[u8], cap: usize) -> (i64, Vec<JsonToken>) {
        let mut out = vec![JsonToken::default(); cap];
        let rc = unsafe {
            bili_json_tokenize(json.as_ptr(), json.len(), out.as_mut_ptr(), cap)
        };
        (rc, out)
    }

    #[test]
    fn tokenizer_emits_zero_copy_spans_and_depth() {
        let json = br#"{"cmd":"LIVE","n":12.5,"ok":true,"no":null,"arr":[1,"x",{"k":"v"}]}"#;
        let tokens = tokenize_all(json).unwrap();

        // 根对象起止
        assert_eq!(tokens[0].kind, JSON_TOKEN_OBJECT_START);
        assert_eq!(tokens[0].depth, 0);
        assert_eq!(tokens.last().unwrap().kind, JSON_TOKEN_OBJECT_END);
        assert_eq!(tokens.last().unwrap().depth, 0);

        // 第一个 key 是 "cmd"（内容 span，不含引号），带 KEY 标记；值 "LIVE" 无 KEY。
        let key = tokens[1];
        assert_eq!(key.kind, JSON_TOKEN_STRING);
        assert_eq!(key.flags & JSON_TOKEN_FLAG_KEY, JSON_TOKEN_FLAG_KEY);
        assert_eq!(&json[key.offset as usize..(key.offset + key.len) as usize], b"cmd");
        assert_eq!(key.depth, 1);

        let value = tokens[2];
        assert_eq!(value.kind, JSON_TOKEN_STRING);
        assert_eq!(value.flags & JSON_TOKEN_FLAG_KEY, 0);
        assert_eq!(&json[value.offset as usize..(value.offset + value.len) as usize], b"LIVE");
        assert_eq!(value.depth, 1);

        // 数字、true、null 都是原文切片。
        let number = tokens[4];
        assert_eq!(number.kind, JSON_TOKEN_NUMBER);
        assert_eq!(&json[number.offset as usize..(number.offset + number.len) as usize], b"12.5");
        let truth = tokens[6];
        assert_eq!(truth.kind, JSON_TOKEN_TRUE);
        let null = tokens[8];
        assert_eq!(null.kind, JSON_TOKEN_NULL);

        // 数组嵌套对象：深度递增且闭合 token 回到容器层级。
        let array_start = tokens.iter().find(|t| t.kind == JSON_TOKEN_ARRAY_START).unwrap();
        assert_eq!(array_start.depth, 1);
        let nested_object = tokens.iter().filter(|t| t.kind == JSON_TOKEN_OBJECT_START).nth(1).unwrap();
        assert_eq!(nested_object.depth, 2);
        assert_eq!(tokens.iter().filter(|t| t.kind == JSON_TOKEN_STRING && (t.flags & JSON_TOKEN_FLAG_KEY) != 0 && &json[t.offset as usize..(t.offset + t.len) as usize] == b"k").count(), 1);
    }

    #[test]
    fn tokenizer_flags_escapes_and_rejects_malformed() {
        let json = br#"{"a":"x\ny\u4f60\ud83d\ude00","b":"plain"}"#;
        let tokens = tokenize_all(json).unwrap();
        let escaped = tokens
            .iter()
            .find(|t| t.kind == JSON_TOKEN_STRING && (t.flags & JSON_TOKEN_FLAG_KEY) == 0)
            .unwrap();
        assert_ne!(escaped.flags & JSON_TOKEN_FLAG_ESCAPE, 0);
        let first_value = &json[escaped.offset as usize..(escaped.offset + escaped.len) as usize];
        assert_eq!(first_value, b"x\\ny\\u4f60\\ud83d\\ude00");

        let plain = tokens.iter().filter(|t| t.kind == JSON_TOKEN_STRING && (t.flags & JSON_TOKEN_FLAG_KEY) == 0).nth(1).unwrap();
        assert_eq!(plain.flags & JSON_TOKEN_FLAG_ESCAPE, 0);

        for bad in [
            &b"{"[..],
            b"{\"a\":}" as &[u8],
            b"{\"a\":1,}",
            b"{\"a\":01}",
            b"{\"a\":\"unterminated}",
            b"[1 2]",
            b"{\"a\":tru}",
            b"1 2",
            b"",
            b"{\"a\":\"\x01\"}",
            b"{\"a\":\"\\q\"}",
            b"{\"a\":\"\\u12g4\"}",
        ] {
            assert_eq!(scan_json(bad, |_| Ok(())), Err(JSON_ERR_FORMAT), "bad={:?}", String::from_utf8_lossy(bad));
        }

        // 非 UTF-8 字节直接拒。
        let latin1 = b"{\"a\":\"\xff\"}";
        assert_eq!(scan_json(latin1, |_| Ok(())), Err(JSON_ERR_FORMAT));

        // 超深嵌套拒（不栈溢出）。
        let deep = format!("{}1{}", "[".repeat(200), "]".repeat(200));
        assert_eq!(scan_json(deep.as_bytes(), |_| Ok(())), Err(JSON_ERR_FORMAT));
    }

    #[test]
    fn tokenize_ffi_capacity_and_null() {
        let json = br#"{"a":[1,2,3]}"#;
        let expected = scan_json(json, |_| Ok(())).unwrap();

        // cap=0 只计数。
        let (rc, _) = ffi_tokenize(json, 0);
        assert_eq!(rc, expected as i64);

        // 容量刚好。
        let (rc, tokens) = ffi_tokenize(json, expected);
        assert_eq!(rc, expected as i64);
        assert_eq!(tokens[0].kind, JSON_TOKEN_OBJECT_START);

        // 容量不够：ERR_CAPACITY。
        let (rc, _) = ffi_tokenize(json, 2);
        assert_eq!(rc, ERR_CAPACITY);

        // 空指针。
        let rc = unsafe { bili_json_tokenize(core::ptr::null(), 1, core::ptr::null_mut(), 0) };
        assert_eq!(rc, ERR_NULL);
        let rc = unsafe { bili_json_tokenize(json.as_ptr(), json.len(), core::ptr::null_mut(), 4) };
        assert_eq!(rc, ERR_NULL);
    }

    fn extract_ffi(
        json: &[u8],
        out_cap: usize,
        arena_cap: usize,
    ) -> (i64, Vec<JsonCommentLevel>, usize, Vec<u8>) {
        let mut out = vec![JsonCommentLevel::default(); out_cap];
        let mut arena = vec![0u8; arena_cap];
        let mut used = 0usize;
        let rc = unsafe {
            bili_json_extract_comment_levels(
                json.as_ptr(),
                json.len(),
                out.as_mut_ptr(),
                out_cap,
                arena.as_mut_ptr(),
                arena_cap,
                &mut used,
            )
        };
        (rc, out, used, arena)
    }

    fn arena_str<'a>(arena: &'a [u8], s: JsonStr) -> &'a str {
        core::str::from_utf8(&arena[s.offset as usize..(s.offset + s.len) as usize]).unwrap()
    }

    #[test]
    fn comment_levels_extract_rpid_and_level() {
        let json = r#"{
            "code":0,
            "data":{
                "top_replies":null,
                "replies":[
                    {"rpid":111,"rpid_str":"111","member":{"level_info":{"current_level":5},"mid":"1"},"content":{"message":"a"}},
                    {"rpid":222,"member":{"level_info":{"current_level":0}},"replies":[{"rpid":999,"member":{"level_info":{"current_level":6}}}]},
                    {"rpid":333,"member":{"level_info":{}}},
                    {"member":{"level_info":{"current_level":4}}},
                    {"rpid":444,"member":{"level_info":{"current_level":2.5}}},
                    {"rpid_str":"\u0035\u0035","member":{"level_info":{"current_level":3}},"content":{"emote":{}}},
                    {"rpid_str":"","member":{"level_info":{"current_level":6}}},
                    "not-an-object",
                    null
                ],
                "cursor": {"is_end":true}
            }
        }"#;
        let (rc, out, used, arena) = extract_ffi(json.as_bytes(), 16, 256);
        assert_eq!(rc, 3, "有效回复 3 条；楼中楼不递归，缺字段/小数等级跳过");
        let got: Vec<(String, i32)> = out[..rc as usize]
            .iter()
            .map(|e| (arena_str(&arena, e.rpid).to_string(), e.level))
            .collect();
        assert_eq!(
            got,
            vec![
                ("111".to_string(), 5),
                ("222".to_string(), 0),
                ("55".to_string(), 3),
            ]
        );
        assert!(used > 0);
    }

    #[test]
    fn comment_levels_errors_capacity_and_edge_shapes() {
        // 没有 data / replies 为 null：合法的空结果。
        for json in [
            &b"{}"[..],
            b"{\"data\":null}",
            b"{\"data\":{}}",
            b"{\"data\":{\"replies\":null}}",
            b"{\"data\":{\"replies\":[]}}",
        ] {
            let (rc, _, _, _) = extract_ffi(json, 8, 64);
            assert_eq!(rc, 0, "json={}", String::from_utf8_lossy(json));
        }

        let one = br#"{"data":{"replies":[{"rpid":1,"member":{"level_info":{"current_level":1}}}]}}"#;
        // 输出数组不够 -> ERR_CAPACITY
        let (rc, _, _, _) = extract_ffi(one, 0, 64);
        assert_eq!(rc, ERR_CAPACITY);
        // Arena 不够 -> ERR_CAPACITY
        let (rc, _, _, _) = extract_ffi(one, 4, 0);
        assert_eq!(rc, ERR_CAPACITY);

        // 响应本身非法 JSON -> JSON_ERR_FORMAT（托管侧据此回退）。
        let (rc, _, _, _) = extract_ffi(br#"{"data":{"replies":["#, 8, 64);
        assert_eq!(rc, JSON_ERR_FORMAT);
        let (rc, _, _, _) = extract_ffi(br#"{"data":{"replies":[]}} trailing"#, 8, 64);
        assert_eq!(rc, JSON_ERR_FORMAT);
        let (rc, _, _, _) = extract_ffi(b"", 8, 64);
        assert_eq!(rc, JSON_ERR_FORMAT);

        // 空指针
        let mut used = 0usize;
        let rc = unsafe {
            bili_json_extract_comment_levels(
                core::ptr::null(),
                1,
                core::ptr::null_mut(),
                0,
                core::ptr::null_mut(),
                0,
                &mut used,
            )
        };
        assert_eq!(rc, ERR_NULL);
        let rc = unsafe {
            bili_json_extract_comment_levels(
                one.as_ptr(),
                one.len(),
                core::ptr::null_mut(),
                1,
                core::ptr::null_mut(),
                0,
                &mut used,
            )
        };
        assert_eq!(rc, ERR_NULL);
        let rc = unsafe {
            bili_json_extract_comment_levels(
                one.as_ptr(),
                one.len(),
                core::ptr::null_mut(),
                0,
                core::ptr::null_mut(),
                0,
                core::ptr::null_mut(),
            )
        };
        assert_eq!(rc, ERR_NULL);
    }

    #[test]
    fn comment_levels_scale_to_large_batch() {
        // 模拟一页 2000 条回复的批量 JSON（约 300KB），验证大规模下计数、内容与无遗漏。
        let mut json = String::with_capacity(320 * 1024);
        json.push_str("{\"code\":0,\"data\":{\"replies\":[");
        const N: usize = 2000;
        for i in 0..N {
            if i > 0 {
                json.push(',');
            }
            json.push_str(&format!(
                "{{\"rpid\":{},\"rpid_str\":\"{}\",\"member\":{{\"level_info\":{{\"current_level\":{}}}}},\"content\":{{\"message\":\"m{}\",\"emote\":{{}}}}}}",
                i + 1000,
                i + 1000,
                i % 7,
                i
            ));
        }
        json.push_str("],\"cursor\":{\"is_end\":false,\"next\":2001}},\"message\":\"0\"}");

        let (rc, out, used, arena) = extract_ffi(json.as_bytes(), 2048, 64 * 1024);
        assert_eq!(rc, N as i64);
        assert!(used > 0);
        for i in 0..N {
            let e = out[i];
            let expected = (i + 1000).to_string();
            assert_eq!(arena_str(&arena, e.rpid), expected.as_str());
            assert_eq!(e.level, (i % 7) as i32);
        }

        // 同一份大数据走通用 tokenizer：token 数与零拷贝都正常。
        let total = scan_json(json.as_bytes(), |_| Ok(())).unwrap();
        assert!(total > N * 10);
    }
}
