//! B 站分段弹幕 protobuf 批量解码器（`DmSegMobileReply`）。
//!
//! 只解 `DmSegMobileReply.elems = 1` 里的 `DanmakuElem`，字段号按公开的 dm.proto：
//!
//! | 字段 | 编号 | 类型 | 说明 |
//! |---|---|---|---|
//! | id | 1 | varint | 弹幕 dmid |
//! | progress | 2 | varint | 出现时间（ms）|
//! | mode | 3 | varint | 弹幕类型 |
//! | fontsize | 4 | varint | 字号 |
//! | color | 5 | varint | 颜色 RGB888 |
//! | midHash | 6 | string | 发送者 mid hash |
//! | content | 7 | string | 正文 |
//! | ctime | 8 | varint | 发送时间戳 |
//! | weight | 9 | varint | 权重 |
//! | action | 10 | string | 动作 |
//! | pool | 11 | varint | 弹幕池 |
//! | idStr | 12 | string | dmid 字符串形式 |
//! | attr | 13 | varint | 属性位 |
//!
//! 其余字段（如 `animation = 22`、`colorful = 24`、顶层 `state = 2` 等）按 wire type
//! 跳过；未知字段同样跳过，保证新版本协议不会把整批数据解坏。
//!
//! 跨边界约束与 `danmaku.rs` 一致：零外部 crate、`#[repr(C)]` 定长结构、编译期尺寸断言、
//! 所有 FFI 出口包在 `catch_unwind` 里、越界 / 截断 / 非法 varint / 非法 UTF-8 一律返回负错误码。

use core::panic::AssertUnwindSafe;
use core::slice;
use std::panic::catch_unwind;

use crate::{ERR_CAPACITY, ERR_NULL, ERR_PANIC};

/// protobuf 负载畸形：截断、非法 wire type、非法 varint、长度越界、非法 UTF-8 等。
pub const ERR_PB_MALFORMED: i64 = -5;

/// 单次解码可接受的弹幕条数上限（防止畸形输入诱导调用方分配过大缓冲区）。
pub const PB_MAX_ELEMS: usize = 2_000_000;

/// 单次解码可接受的字符串总字节数上限（64 MiB）。
pub const PB_MAX_TEXT_BYTES: usize = 64 * 1024 * 1024;

/// 解码输出条目（80 字节，8 字节对齐）。
///
/// 字符串不内联：`*_off` / `*_len` 指向同一次调用写出的 UTF-8 blob（字节偏移，不是字符偏移）。
/// 没出现的字段保持零值（与 proto3 默认值一致）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct DanmakuPbElem {
    /// DanmakuElem.id（字段 1）。
    pub id: i64,
    /// DanmakuElem.ctime（字段 8）。
    pub ctime: i64,
    /// DanmakuElem.progress（字段 2），毫秒。
    pub progress: i32,
    /// DanmakuElem.mode（字段 3）。
    pub mode: i32,
    /// DanmakuElem.fontsize（字段 4）。
    pub font_size: i32,
    /// DanmakuElem.color（字段 5），RGB888。
    pub color: u32,
    /// DanmakuElem.weight（字段 9）。
    pub weight: i32,
    /// DanmakuElem.pool（字段 11）。
    pub pool: i32,
    /// DanmakuElem.attr（字段 13）。
    pub attr: i32,
    /// content（字段 7）在 blob 里的偏移。
    pub content_off: u32,
    /// content 的字节长度。
    pub content_len: u32,
    /// midHash（字段 6）在 blob 里的偏移。
    pub mid_hash_off: u32,
    /// midHash 的字节长度。
    pub mid_hash_len: u32,
    /// idStr（字段 12）在 blob 里的偏移。
    pub id_str_off: u32,
    /// idStr 的字节长度。
    pub id_str_len: u32,
    /// action（字段 10）在 blob 里的偏移。
    pub action_off: u32,
    /// action 的字节长度。
    pub action_len: u32,
    /// 保留对齐，必须为 0。
    pub _pad: u32,
}

const _: () = assert!(core::mem::size_of::<DanmakuPbElem>() == 80);
const _: () = assert!(core::mem::align_of::<DanmakuPbElem>() == 8);

#[derive(Clone, Copy)]
struct ElemView<'a> {
    id: i64,
    progress: i32,
    mode: i32,
    font_size: i32,
    color: u32,
    mid_hash: &'a [u8],
    content: &'a [u8],
    ctime: i64,
    weight: i32,
    action: &'a [u8],
    pool: i32,
    id_str: &'a [u8],
    attr: i32,
}

impl<'a> Default for ElemView<'a> {
    fn default() -> Self {
        Self {
            id: 0,
            progress: 0,
            mode: 0,
            font_size: 0,
            color: 0,
            mid_hash: &[],
            content: &[],
            ctime: 0,
            weight: 0,
            action: &[],
            pool: 0,
            id_str: &[],
            attr: 0,
        }
    }
}

struct Reader<'a> {
    data: &'a [u8],
    pos: usize,
}

impl<'a> Reader<'a> {
    #[inline]
    fn new(data: &'a [u8]) -> Self {
        Self { data, pos: 0 }
    }

    #[inline]
    fn is_eof(&self) -> bool {
        self.pos >= self.data.len()
    }

    /// 读取一个 varint，最多 10 字节；第 10 字节只能是 0 或 1，否则溢出。
    fn read_varint(&mut self) -> Result<u64, i64> {
        let mut result = 0u64;
        let mut shift = 0u32;
        for i in 0..10 {
            if self.pos >= self.data.len() {
                return Err(ERR_PB_MALFORMED);
            }
            let byte = self.data[self.pos];
            self.pos += 1;
            if i == 9 && byte > 1 {
                return Err(ERR_PB_MALFORMED);
            }
            result |= ((byte & 0x7F) as u64) << shift;
            if (byte & 0x80) == 0 {
                return Ok(result);
            }
            shift += 7;
        }
        Err(ERR_PB_MALFORMED)
    }

    /// 读取 tag：字段号必须非 0，wire type 只接受 0/1/2/5（不支持已废弃的 group）。
    fn read_tag(&mut self) -> Result<(u32, u8), i64> {
        let value = self.read_varint()?;
        if value > u32::MAX as u64 {
            return Err(ERR_PB_MALFORMED);
        }
        let tag = value as u32;
        let field = tag >> 3;
        let wire = (tag & 7) as u8;
        if field == 0 || !matches!(wire, 0 | 1 | 2 | 5) {
            return Err(ERR_PB_MALFORMED);
        }
        Ok((field, wire))
    }

    fn read_len_delimited(&mut self) -> Result<&'a [u8], i64> {
        let len = self.read_varint()?;
        let len = usize::try_from(len).map_err(|_| ERR_PB_MALFORMED)?;
        if len > self.data.len() - self.pos {
            return Err(ERR_PB_MALFORMED);
        }
        let start = self.pos;
        self.pos += len;
        Ok(&self.data[start..self.pos])
    }

    fn skip_bytes(&mut self, count: usize) -> Result<(), i64> {
        if count > self.data.len() - self.pos {
            return Err(ERR_PB_MALFORMED);
        }
        self.pos += count;
        Ok(())
    }

    fn skip(&mut self, wire: u8) -> Result<(), i64> {
        match wire {
            0 => {
                self.read_varint()?;
                Ok(())
            }
            1 => self.skip_bytes(8),
            2 => {
                self.read_len_delimited()?;
                Ok(())
            }
            5 => self.skip_bytes(4),
            _ => Err(ERR_PB_MALFORMED),
        }
    }
}

fn parse_elem(message: &[u8]) -> Result<ElemView<'_>, i64> {
    let mut elem = ElemView::default();
    let mut reader = Reader::new(message);
    while !reader.is_eof() {
        let (field, wire) = reader.read_tag()?;
        match (field, wire) {
            (1, 0) => elem.id = reader.read_varint()? as i64,
            (2, 0) => elem.progress = reader.read_varint()? as i32,
            (3, 0) => elem.mode = reader.read_varint()? as i32,
            (4, 0) => elem.font_size = reader.read_varint()? as i32,
            (5, 0) => elem.color = reader.read_varint()? as u32,
            (6, 2) => elem.mid_hash = reader.read_len_delimited()?,
            (7, 2) => elem.content = reader.read_len_delimited()?,
            (8, 0) => elem.ctime = reader.read_varint()? as i64,
            (9, 0) => elem.weight = reader.read_varint()? as i32,
            (10, 2) => elem.action = reader.read_len_delimited()?,
            (11, 0) => elem.pool = reader.read_varint()? as i32,
            (12, 2) => elem.id_str = reader.read_len_delimited()?,
            (13, 0) => elem.attr = reader.read_varint()? as i32,
            // 已知字段号但 wire type 不符，或未知字段（animation / colorful / 未来字段）：按 wire type 跳过。
            _ => reader.skip(wire)?,
        }
    }

    // proto3 string 必须是合法 UTF-8；脏数据整批拒绝，交给调用方回退。
    for bytes in [elem.mid_hash, elem.content, elem.action, elem.id_str] {
        if core::str::from_utf8(bytes).is_err() {
            return Err(ERR_PB_MALFORMED);
        }
    }
    Ok(elem)
}

fn parse_reply<F>(input: &[u8], mut visit: F) -> Result<(), i64>
where
    F: FnMut(&ElemView<'_>) -> Result<(), i64>,
{
    let mut reader = Reader::new(input);
    while !reader.is_eof() {
        let (field, wire) = reader.read_tag()?;
        if field == 1 && wire == 2 {
            let message = reader.read_len_delimited()?;
            let elem = parse_elem(message)?;
            visit(&elem)?;
        } else {
            reader.skip(wire)?;
        }
    }
    Ok(())
}

/// 第一遍：统计条数与字符串 blob 所需字节数（不分配内存，同时完成全部校验）。
fn count_reply(input: &[u8]) -> Result<(usize, usize), i64> {
    let mut count = 0usize;
    let mut text_bytes = 0usize;
    parse_reply(input, |elem| {
        count = count.checked_add(1).ok_or(ERR_PB_MALFORMED)?;
        if count > PB_MAX_ELEMS {
            return Err(ERR_PB_MALFORMED);
        }
        let elem_text = elem
            .mid_hash
            .len()
            .checked_add(elem.content.len())
            .and_then(|n| n.checked_add(elem.action.len()))
            .and_then(|n| n.checked_add(elem.id_str.len()))
            .ok_or(ERR_PB_MALFORMED)?;
        text_bytes = text_bytes.checked_add(elem_text).ok_or(ERR_PB_MALFORMED)?;
        if text_bytes > PB_MAX_TEXT_BYTES {
            return Err(ERR_PB_MALFORMED);
        }
        Ok(())
    })?;
    Ok((count, text_bytes))
}

#[inline]
fn append(blob: &mut [u8], pos: &mut usize, bytes: &[u8]) -> Result<(u32, u32), i64> {
    if bytes.len() > blob.len() - *pos {
        return Err(ERR_CAPACITY);
    }
    let offset = *pos;
    blob[offset..offset + bytes.len()].copy_from_slice(bytes);
    *pos += bytes.len();
    // 上限 64 MiB，必然放得进 u32。
    Ok((offset as u32, bytes.len() as u32))
}

/// 第二遍：把校验过的条目写进调用方缓冲区。
fn decode_reply(
    input: &[u8],
    elems_out: &mut [DanmakuPbElem],
    blob_out: &mut [u8],
) -> Result<usize, i64> {
    let mut written = 0usize;
    let mut blob_pos = 0usize;
    parse_reply(input, |elem| {
        if written >= elems_out.len() {
            return Err(ERR_CAPACITY);
        }
        let (mid_hash_off, mid_hash_len) = append(blob_out, &mut blob_pos, elem.mid_hash)?;
        let (content_off, content_len) = append(blob_out, &mut blob_pos, elem.content)?;
        let (action_off, action_len) = append(blob_out, &mut blob_pos, elem.action)?;
        let (id_str_off, id_str_len) = append(blob_out, &mut blob_pos, elem.id_str)?;
        elems_out[written] = DanmakuPbElem {
            id: elem.id,
            ctime: elem.ctime,
            progress: elem.progress,
            mode: elem.mode,
            font_size: elem.font_size,
            color: elem.color,
            weight: elem.weight,
            pool: elem.pool,
            attr: elem.attr,
            content_off,
            content_len,
            mid_hash_off,
            mid_hash_len,
            id_str_off,
            id_str_len,
            action_off,
            action_len,
            _pad: 0,
        };
        written += 1;
        Ok(())
    })?;
    Ok(written)
}

#[inline]
fn guard<F: FnOnce() -> i64>(body: F) -> i64 {
    match catch_unwind(AssertUnwindSafe(body)) {
        Ok(code) => code,
        Err(_) => ERR_PANIC,
    }
}

/// 第一遍查询：返回 `DmSegMobileReply` 里的弹幕条数（>= 0）或负错误码；
/// 成功时把解码所需的字符串 blob 总字节数写进 `out_text_bytes`（不可为 null）。
///
/// 输入 `input[..input_len]` 必须是完整的 `DmSegMobileReply` 序列化字节。
///
/// # Safety
/// 当 `input_len > 0` 时 `input` 必须指向至少 `input_len` 个可读字节；
/// `out_text_bytes` 必须指向一个可写的 `usize`。两块内存不得重叠。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_pb_count(
    input: *const u8,
    input_len: usize,
    out_text_bytes: *mut usize,
) -> i64 {
    if input.is_null() || out_text_bytes.is_null() {
        return ERR_NULL;
    }
    let data = if input_len == 0 {
        &[]
    } else {
        slice::from_raw_parts(input, input_len)
    };
    let outcome = catch_unwind(AssertUnwindSafe(|| count_reply(data)));
    match outcome {
        Ok(Ok((count, text_bytes))) => {
            *out_text_bytes = text_bytes;
            count as i64
        }
        Ok(Err(code)) => code,
        Err(_) => ERR_PANIC,
    }
}

/// 第二遍：解码 `DmSegMobileReply`。
///
/// 返回写入 `elems_out` 的条数（>= 0），或负错误码：
/// - `-1` 空指针（`input_len > 0` 时 input 为空，或容量 > 0 时对应输出为空）；
/// - `-2` 输出缓冲区不够（先调 [`bili_danmaku_pb_count`] 分配 `elems_cap` 与 `blob_cap`）；
/// - `-3` 兜住的 panic；
/// - `-5` 负载畸形（截断 / 非法 varint / 非法 wire type / 长度越界 / 非法 UTF-8）。
///
/// 成功时 `blob_out[..blob_used]` 是全部条目的字符串 UTF-8 字节，
/// 每个条目的 `*_off` / `*_len` 相对 blob 起点。`*_off` 是字节偏移。
///
/// # Safety
/// 当 `input_len > 0` 时 `input` 必须指向至少 `input_len` 个可读字节；
/// 当 `elems_cap > 0` 时 `elems_out` 必须指向至少 `elems_cap` 个可写 [`DanmakuPbElem`]；
/// 当 `blob_cap > 0` 时 `blob_out` 必须指向至少 `blob_cap` 个可写字节。
/// 输入与输出内存不得重叠。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_pb_decode(
    input: *const u8,
    input_len: usize,
    elems_out: *mut DanmakuPbElem,
    elems_cap: usize,
    blob_out: *mut u8,
    blob_cap: usize,
) -> i64 {
    if input.is_null()
        || (elems_cap > 0 && elems_out.is_null())
        || (blob_cap > 0 && blob_out.is_null())
    {
        return ERR_NULL;
    }
    let data = if input_len == 0 {
        &[]
    } else {
        slice::from_raw_parts(input, input_len)
    };
    let elems = if elems_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(elems_out, elems_cap)
    };
    let blob = if blob_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(blob_out, blob_cap)
    };
    guard(|| match decode_reply(data, elems, blob) {
        Ok(count) => count as i64,
        Err(code) => code,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn put_varint(out: &mut Vec<u8>, mut value: u64) {
        loop {
            let byte = (value & 0x7F) as u8;
            value >>= 7;
            if value == 0 {
                out.push(byte);
                return;
            }
            out.push(byte | 0x80);
        }
    }

    fn put_tag(out: &mut Vec<u8>, field: u32, wire: u8) {
        put_varint(out, ((field as u64) << 3) | wire as u64);
    }

    fn put_len_delimited(out: &mut Vec<u8>, field: u32, bytes: &[u8]) {
        put_tag(out, field, 2);
        put_varint(out, bytes.len() as u64);
        out.extend_from_slice(bytes);
    }

    fn put_varint_field(out: &mut Vec<u8>, field: u32, value: u64) {
        put_tag(out, field, 0);
        put_varint(out, value);
    }

    /// 按公开 dm.proto 手工编码一条 DanmakuElem。
    #[allow(clippy::too_many_arguments)]
    fn encode_elem(
        id: i64,
        progress: i32,
        mode: i32,
        font_size: i32,
        color: u32,
        mid_hash: &str,
        content: &str,
        ctime: i64,
        weight: i32,
        action: &str,
        pool: i32,
        id_str: &str,
        attr: i32,
    ) -> Vec<u8> {
        let mut out = Vec::new();
        put_varint_field(&mut out, 1, id as u64);
        put_varint_field(&mut out, 2, progress as u64);
        put_varint_field(&mut out, 3, mode as u64);
        put_varint_field(&mut out, 4, font_size as u64);
        put_varint_field(&mut out, 5, color as u64);
        put_len_delimited(&mut out, 6, mid_hash.as_bytes());
        put_len_delimited(&mut out, 7, content.as_bytes());
        put_varint_field(&mut out, 8, ctime as u64);
        put_varint_field(&mut out, 9, weight as u64);
        put_len_delimited(&mut out, 10, action.as_bytes());
        put_varint_field(&mut out, 11, pool as u64);
        put_len_delimited(&mut out, 12, id_str.as_bytes());
        put_varint_field(&mut out, 13, attr as u64);
        out
    }

    fn encode_reply(elems: &[Vec<u8>], unknown_top_level: bool) -> Vec<u8> {
        let mut out = Vec::new();
        if unknown_top_level {
            // 顶层 state = 2（varint）与 ai_flag = 3（length-delimited）：应当被跳过。
            put_varint_field(&mut out, 2, 1);
            put_len_delimited(&mut out, 3, b"ai");
        }
        for elem in elems {
            put_len_delimited(&mut out, 1, elem);
        }
        out
    }

    fn decode(input: &[u8]) -> Result<(Vec<DanmakuPbElem>, Vec<u8>), i64> {
        let mut text_bytes = 0usize;
        let count = unsafe {
            bili_danmaku_pb_count(input.as_ptr(), input.len(), &mut text_bytes)
        };
        if count < 0 {
            return Err(count);
        }
        let mut elems = vec![DanmakuPbElem::default(); count as usize];
        let mut blob = vec![0u8; text_bytes];
        let n = unsafe {
            bili_danmaku_pb_decode(
                input.as_ptr(),
                input.len(),
                elems.as_mut_ptr(),
                elems.len(),
                blob.as_mut_ptr(),
                blob.len(),
            )
        };
        if n < 0 {
            return Err(n);
        }
        assert_eq!(n, count);
        elems.truncate(n as usize);
        Ok((elems, blob))
    }

    fn read_str<'a>(blob: &'a [u8], off: u32, len: u32) -> &'a str {
        core::str::from_utf8(&blob[off as usize..(off + len) as usize]).unwrap()
    }

    #[test]
    fn decodes_normal_sample_with_multiple_elems_and_unknown_fields() {
        let mut elem0 = encode_elem(
            123456789012345,
            1500,
            1,
            25,
            0xFFFFFF,
            "abcdef12",
            "你好，世界",
            1700000000,
            7,
            "action",
            0,
            "123456789012345",
            1,
        );
        // 未知字段：animation = 22（string）、colorful = 24（varint）。
        put_len_delimited(&mut elem0, 22, "{}".as_bytes());
        put_varint_field(&mut elem0, 24, 1);
        let elem1 = encode_elem(
            42,
            0,
            5,
            18,
            0xFF0000,
            "",
            "top",
            0,
            0,
            "",
            1,
            "42",
            0,
        );
        let payload = encode_reply(&[elem0, elem1], true);

        let (elems, blob) = decode(&payload).expect("valid payload");
        assert_eq!(elems.len(), 2);

        let e0 = &elems[0];
        assert_eq!(e0.id, 123456789012345);
        assert_eq!(e0.progress, 1500);
        assert_eq!(e0.mode, 1);
        assert_eq!(e0.font_size, 25);
        assert_eq!(e0.color, 0xFFFFFF);
        assert_eq!(e0.ctime, 1700000000);
        assert_eq!(e0.weight, 7);
        assert_eq!(e0.pool, 0);
        assert_eq!(e0.attr, 1);
        assert_eq!(e0._pad, 0);
        assert_eq!(read_str(&blob, e0.mid_hash_off, e0.mid_hash_len), "abcdef12");
        assert_eq!(read_str(&blob, e0.content_off, e0.content_len), "你好，世界");
        assert_eq!(read_str(&blob, e0.id_str_off, e0.id_str_len), "123456789012345");
        assert_eq!(read_str(&blob, e0.action_off, e0.action_len), "action");

        let e1 = &elems[1];
        assert_eq!(e1.id, 42);
        assert_eq!(e1.progress, 0);
        assert_eq!(e1.mode, 5);
        assert_eq!(e1.font_size, 18);
        assert_eq!(e1.color, 0xFF0000);
        assert_eq!(e1.pool, 1);
        assert_eq!(read_str(&blob, e1.content_off, e1.content_len), "top");
        assert_eq!(read_str(&blob, e1.mid_hash_off, e1.mid_hash_len), "");
        assert_eq!(read_str(&blob, e1.id_str_off, e1.id_str_len), "42");
    }

    #[test]
    fn empty_reply_and_unknown_only_reply_decode_to_zero() {
        let (elems, blob) = decode(&[]).expect("empty message");
        assert!(elems.is_empty());
        assert!(blob.is_empty());

        let mut payload = Vec::new();
        put_varint_field(&mut payload, 2, 1);
        put_len_delimited(&mut payload, 4, b"whatever");
        let (elems, blob) = decode(&payload).expect("unknown fields only");
        assert!(elems.is_empty());
        assert!(blob.is_empty());
    }

    #[test]
    fn truncated_payload_returns_malformed() {
        let elem = encode_elem(1, 2, 1, 25, 0xFFFFFF, "h", "content", 3, 4, "", 0, "1", 0);
        let payload = encode_reply(&[elem], false);

        for cut in 1..payload.len() {
            let truncated = &payload[..cut];
            let mut text_bytes = 0usize;
            let count = unsafe {
                bili_danmaku_pb_count(truncated.as_ptr(), truncated.len(), &mut text_bytes)
            };
            // 前缀可能在元素边界处正好合法，但统计/解码结果必须一致且不 panic；
            // 只要报错必须是 ERR_PB_MALFORMED。
            if count < 0 {
                assert_eq!(count, ERR_PB_MALFORMED, "cut={cut}");
            } else {
                let mut elems = vec![DanmakuPbElem::default(); count as usize];
                let mut blob = vec![0u8; text_bytes];
                let n = unsafe {
                    bili_danmaku_pb_decode(
                        truncated.as_ptr(),
                        truncated.len(),
                        elems.as_mut_ptr(),
                        elems.len(),
                        blob.as_mut_ptr(),
                        blob.len(),
                    )
                };
                assert_eq!(n, count, "cut={cut}");
            }
        }
    }

    #[test]
    fn invalid_varint_and_wire_type_return_malformed() {
        // 非法 varint：连续 10 个 0x80（第 11 字节还在续）。
        let bad_varint = [0x80u8; 11];
        let mut text = 0usize;
        assert_eq!(
            unsafe { bili_danmaku_pb_count(bad_varint.as_ptr(), bad_varint.len(), &mut text) },
            ERR_PB_MALFORMED
        );

        // 第 10 字节 > 1，溢出。
        let mut overflow = vec![0x80u8; 9];
        overflow.push(0x02);
        assert_eq!(
            unsafe { bili_danmaku_pb_count(overflow.as_ptr(), overflow.len(), &mut text) },
            ERR_PB_MALFORMED
        );

        // 字段号 0 的 tag（wire type 0）。
        let zero_field = [0u8];
        assert_eq!(
            unsafe { bili_danmaku_pb_count(zero_field.as_ptr(), zero_field.len(), &mut text) },
            ERR_PB_MALFORMED
        );

        // wire type 3（已废弃 group）不接受。
        let group = [0x0Bu8];
        assert_eq!(
            unsafe { bili_danmaku_pb_count(group.as_ptr(), group.len(), &mut text) },
            ERR_PB_MALFORMED
        );

        // length-delimited 长度声称 10 字节但只剩 2 字节。
        let mut overrun = Vec::new();
        put_tag(&mut overrun, 1, 2);
        put_varint(&mut overrun, 10);
        overrun.extend_from_slice(&[1, 2]);
        assert_eq!(
            unsafe { bili_danmaku_pb_count(overrun.as_ptr(), overrun.len(), &mut text) },
            ERR_PB_MALFORMED
        );
    }

    #[test]
    fn invalid_utf8_string_returns_malformed() {
        let mut elem = Vec::new();
        put_len_delimited(&mut elem, 7, &[0xFF, 0xFE, 0xFD]);
        let payload = encode_reply(&[elem], false);
        let mut text = 0usize;
        assert_eq!(
            unsafe { bili_danmaku_pb_count(payload.as_ptr(), payload.len(), &mut text) },
            ERR_PB_MALFORMED
        );
    }

    #[test]
    fn garbage_bytes_never_panic() {
        let garbage: Vec<u8> = (0..=255u8).cycle().take(4096).collect();
        let mut text = 0usize;
        let count = unsafe { bili_danmaku_pb_count(garbage.as_ptr(), garbage.len(), &mut text) };
        if count >= 0 {
            let mut elems = vec![DanmakuPbElem::default(); count as usize];
            let mut blob = vec![0u8; text];
            let n = unsafe {
                bili_danmaku_pb_decode(
                    garbage.as_ptr(),
                    garbage.len(),
                    elems.as_mut_ptr(),
                    elems.len(),
                    blob.as_mut_ptr(),
                    blob.len(),
                )
            };
            assert!(n == count || n < 0);
        } else {
            assert!(count == ERR_PB_MALFORMED);
        }
    }

    #[test]
    fn null_and_capacity_are_reported() {
        let mut text = 0usize;
        unsafe {
            assert_eq!(
                bili_danmaku_pb_count(core::ptr::null(), 0, &mut text),
                ERR_NULL
            );
            assert_eq!(
                bili_danmaku_pb_count(core::ptr::null(), 1, &mut text),
                ERR_NULL
            );
            assert_eq!(
                bili_danmaku_pb_count(b"".as_ptr(), 0, core::ptr::null_mut()),
                ERR_NULL
            );
            assert_eq!(
                bili_danmaku_pb_decode(
                    core::ptr::null(),
                    0,
                    core::ptr::null_mut(),
                    0,
                    core::ptr::null_mut(),
                    0
                ),
                ERR_NULL
            );
            assert_eq!(
                bili_danmaku_pb_decode(
                    b"".as_ptr(),
                    0,
                    core::ptr::null_mut(),
                    1,
                    core::ptr::null_mut(),
                    0
                ),
                ERR_NULL
            );
        }

        let elem = encode_elem(1, 0, 1, 25, 0xFFFFFF, "h", "content", 0, 0, "", 0, "1", 0);
        let payload = encode_reply(&[elem], false);
        unsafe {
            assert_eq!(
                bili_danmaku_pb_count(payload.as_ptr(), payload.len(), &mut text),
                1
            );
            assert_eq!(text, 9, "h + content + 1");
            // elems_cap = 0 → 容量不够
            let mut one = [DanmakuPbElem::default(); 0];
            let mut blob = vec![0u8; text];
            assert_eq!(
                bili_danmaku_pb_decode(
                    payload.as_ptr(),
                    payload.len(),
                    one.as_mut_ptr(),
                    0,
                    blob.as_mut_ptr(),
                    blob.len()
                ),
                ERR_CAPACITY
            );
            // blob_cap 不够 → 容量不够
            let mut elems = [DanmakuPbElem::default(); 1];
            let mut tiny = [0u8; 1];
            assert_eq!(
                bili_danmaku_pb_decode(
                    payload.as_ptr(),
                    payload.len(),
                    elems.as_mut_ptr(),
                    1,
                    tiny.as_mut_ptr(),
                    tiny.len()
                ),
                ERR_CAPACITY
            );
        }
    }

    #[test]
    fn struct_layout_is_stable() {
        assert_eq!(core::mem::size_of::<DanmakuPbElem>(), 80);
        assert_eq!(core::mem::align_of::<DanmakuPbElem>(), 8);
    }
}
