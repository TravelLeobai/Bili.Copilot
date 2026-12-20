//! B站直播数据处理引擎（二进制帧切分、RFC 1950/1951 Zlib/Deflate 解压、零拷贝 UTF-8 JSON 扫描与批量提取）。
//!
//! 跨边界设计：
//! - `bili_live_parse_batch` 一次接收整块原始二进制包，在 Rust 内完成多包切分、zlib 解压、
//!   嵌套帧迭代展开、JSON 字段提取（含转义解码与 `INTERACT_WORD_V2` protobuf 提取）；
//! - 解析结果直接写入调用方提供的 `LiveParsedMessage[]` 与单一 UTF-8 字符串 Arena `u8[]`；
//! - 稳态下线程本地暂存缓冲复用，跨 FFI 零中间字符串分配。

use core::slice;
use std::cell::RefCell;

use crate::{guard, ERR_CAPACITY, ERR_NULL};

/// 解压失败（Zlib/Deflate 格式损坏或超出最大解压限制）。
pub const ERR_DECOMPRESS: i64 = -4;
/// 遇到需由外部解压的协议版本（如 protover=3 Brotli）。
pub const ERR_UNSUPPORTED_PROTO: i64 = -5;

/// 互动消息类型（与托管侧 `LiveInteractionKind` 枚举值逐一对应）。
pub const LIVE_KIND_DANMAKU: i32 = 0;
pub const LIVE_KIND_GIFT: i32 = 1;
pub const LIVE_KIND_SUPER_CHAT: i32 = 2;
pub const LIVE_KIND_GUARD: i32 = 3;
pub const LIVE_KIND_ENTER: i32 = 4;
pub const LIVE_KIND_SYSTEM: i32 = 5;
/// 认证回复包（op=8），供客户端更新连接状态。
pub const LIVE_KIND_AUTH_REPLY: i32 = -1;
/// 心跳回复包（op=3），body 为 4 字节大端人气值，写入 `popularity`。
pub const LIVE_KIND_HEARTBEAT_REPLY: i32 = -2;

const HEADER_LENGTH: usize = 16;
const OP_HEARTBEAT_REPLY: i32 = 3;
const OP_MESSAGE: i32 = 5;
const OP_AUTH_REPLY: i32 = 8;

const MAX_NEST_DEPTH: usize = 8;
const MAX_JSON_DEPTH: usize = 64;
const MAX_DECOMPRESSED_BYTES: usize = 16 * 1024 * 1024;

/// Arena 内的 UTF-8 字符串切片定位。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct LiveStrSlice {
    pub offset: u32,
    pub len: u32,
}

const _: () = assert!(core::mem::size_of::<LiveStrSlice>() == 8);
const _: () = assert!(core::mem::align_of::<LiveStrSlice>() == 4);

/// 跨边界直播消息定长结构（108 字节，4 字节对齐）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct LiveParsedMessage {
    pub kind: i32,
    pub op: i32,
    pub user_level: i32,
    pub medal_level: i32,
    pub gift_count: i32,
    pub gift_price: i32,
    pub guard_level: i32,
    pub msg_type: i32,
    pub command: LiveStrSlice,
    pub user_name: LiveStrSlice,
    pub avatar: LiveStrSlice,
    pub text: LiveStrSlice,
    pub medal_name: LiveStrSlice,
    pub gift_name: LiveStrSlice,
    pub coin_type: LiveStrSlice,
    pub bg_color: LiveStrSlice,
    pub emote_url: LiveStrSlice,
    /// op=3 心跳回复里的直播间人气值（其它消息为 0）。
    pub popularity: i32,
}

const _: () = assert!(core::mem::size_of::<LiveParsedMessage>() == 108);
const _: () = assert!(core::mem::align_of::<LiveParsedMessage>() == 4);

struct LiveScratch {
    decomp: Vec<u8>,
    pb: Vec<u8>,
    pb_text: Vec<u8>,
    stack: Vec<FrameRange>,
}

impl LiveScratch {
    const fn new() -> Self {
        Self {
            decomp: Vec::new(),
            pb: Vec::new(),
            pb_text: Vec::new(),
            stack: Vec::new(),
        }
    }
}

#[derive(Clone, Copy)]
enum FrameBuf {
    Input,
    Decomp,
}

#[derive(Clone, Copy)]
struct FrameRange {
    buf: FrameBuf,
    start: usize,
    end: usize,
    depth: usize,
}

thread_local! {
    static LIVE_SCRATCH: RefCell<LiveScratch> = const { RefCell::new(LiveScratch::new()) };
}

/// 直播引擎 ABI 版本号（v2：`LiveParsedMessage` 末尾新增 `popularity`，支持 op=3 心跳回复）。
#[no_mangle]
pub extern "C" fn bili_live_abi_version() -> u32 {
    2
}

/// 批量解析 B 站直播原始数据包（帧切分 + Zlib/Deflate 解压 + 零拷贝 JSON 提取）。
///
/// # Safety
/// - `out_arena_used` 必须非空；
/// - `input_len > 0` 时 `input` 必须指向至少 `input_len` 字节；
/// - `out_msgs_cap > 0` 时 `out_msgs` 必须指向至少 `out_msgs_cap` 个 `LiveParsedMessage`；
/// - `out_arena_cap > 0` 时 `out_arena` 必须指向至少 `out_arena_cap` 字节；
/// - 输入与输出缓冲区不得重叠。
#[no_mangle]
pub unsafe extern "C" fn bili_live_parse_batch(
    input: *const u8,
    input_len: usize,
    out_msgs: *mut LiveParsedMessage,
    out_msgs_cap: usize,
    out_arena: *mut u8,
    out_arena_cap: usize,
    out_arena_used: *mut usize,
) -> i64 {
    if out_arena_used.is_null()
        || (input_len > 0 && input.is_null())
        || (out_msgs_cap > 0 && out_msgs.is_null())
        || (out_arena_cap > 0 && out_arena.is_null())
    {
        return ERR_NULL;
    }

    *out_arena_used = 0;
    if input_len == 0 {
        return 0;
    }

    let input_slice = slice::from_raw_parts(input, input_len);
    let msgs_slice = if out_msgs_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(out_msgs, out_msgs_cap)
    };
    let arena_slice = if out_arena_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(out_arena, out_arena_cap)
    };

    guard(|| match parse_batch_into(input_slice, msgs_slice, arena_slice) {
        Ok((count, used)) => {
            *out_arena_used = used;
            count as i64
        }
        Err(code) => code,
    })
}

/// 解析单条 UTF-8 JSON 消息体。
///
/// 返回值：1 表示识别并写入 `out_msg`，0 表示忽略该命令，负数表示错误码。
///
/// # Safety
/// `out_msg` 与 `out_arena_used` 必须非空；其余指针要求同 [`bili_live_parse_batch`]。
#[no_mangle]
pub unsafe extern "C" fn bili_live_parse_json(
    json: *const u8,
    json_len: usize,
    out_msg: *mut LiveParsedMessage,
    out_arena: *mut u8,
    out_arena_cap: usize,
    out_arena_used: *mut usize,
) -> i64 {
    if out_msg.is_null()
        || out_arena_used.is_null()
        || (json_len > 0 && json.is_null())
        || (out_arena_cap > 0 && out_arena.is_null())
    {
        return ERR_NULL;
    }

    *out_arena_used = 0;
    if json_len == 0 {
        return 0;
    }

    let json_slice = slice::from_raw_parts(json, json_len);
    let arena_slice = if out_arena_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(out_arena, out_arena_cap)
    };

    guard(|| {
        LIVE_SCRATCH.with(|cell| {
            let mut scratch = cell.borrow_mut();
            let mut arena = ArenaWriter::new(arena_slice);
            match parse_single_json_message(json_slice, &mut arena, &mut scratch) {
                Ok(Some(msg)) => {
                    *out_msg = msg;
                    *out_arena_used = arena.pos;
                    1
                }
                Ok(None) => 0,
                Err(code) => code,
            }
        })
    })
}

fn parse_batch_into(
    input: &[u8],
    out_msgs: &mut [LiveParsedMessage],
    out_arena: &mut [u8],
) -> Result<(usize, usize), i64> {
    LIVE_SCRATCH.with(|cell| {
        let mut scratch = cell.borrow_mut();
        let LiveScratch {
            decomp,
            pb,
            pb_text,
            stack,
        } = &mut *scratch;
        decomp.clear();
        stack.clear();
        stack.push(FrameRange {
            buf: FrameBuf::Input,
            start: 0,
            end: input.len(),
            depth: 0,
        });

        let mut arena = ArenaWriter::new(out_arena);
        let mut msg_count = 0usize;

        while let Some(range) = stack.pop() {
            let mut offset = range.start;
            loop {
                if offset + HEADER_LENGTH > range.end {
                    break;
                }

                let (packet_len, header_len, proto_ver, op) = {
                    let buf = match range.buf {
                        FrameBuf::Input => input,
                        FrameBuf::Decomp => decomp.as_slice(),
                    };
                    (
                        u32::from_be_bytes([
                            buf[offset],
                            buf[offset + 1],
                            buf[offset + 2],
                            buf[offset + 3],
                        ]) as usize,
                        u16::from_be_bytes([buf[offset + 4], buf[offset + 5]]) as usize,
                        u16::from_be_bytes([buf[offset + 6], buf[offset + 7]]),
                        i32::from_be_bytes([
                            buf[offset + 8],
                            buf[offset + 9],
                            buf[offset + 10],
                            buf[offset + 11],
                        ]),
                    )
                };

                if packet_len < HEADER_LENGTH
                    || header_len < HEADER_LENGTH
                    || header_len > packet_len
                    || offset + packet_len > range.end
                {
                    break;
                }

                let body_start = offset + header_len;
                let body_end = offset + packet_len;
                let next_offset = offset + packet_len;

                if op == OP_AUTH_REPLY {
                    if msg_count >= out_msgs.len() {
                        return Err(ERR_CAPACITY);
                    }
                    out_msgs[msg_count] = LiveParsedMessage {
                        kind: LIVE_KIND_AUTH_REPLY,
                        op: OP_AUTH_REPLY,
                        ..Default::default()
                    };
                    msg_count += 1;
                    offset = next_offset;
                    continue;
                }

                if op == OP_HEARTBEAT_REPLY {
                    // op=3 的 body 是 4 字节大端无符号人气值（protover 0/1，不压缩）。
                    // 长度不足视为畸形帧，跳过但不影响后续帧。
                    if body_end.saturating_sub(body_start) >= 4 {
                        let p = match range.buf {
                            FrameBuf::Input => input,
                            FrameBuf::Decomp => decomp.as_slice(),
                        };
                        let popularity = i32::from_be_bytes([
                            p[body_start],
                            p[body_start + 1],
                            p[body_start + 2],
                            p[body_start + 3],
                        ]);
                        if msg_count >= out_msgs.len() {
                            return Err(ERR_CAPACITY);
                        }
                        out_msgs[msg_count] = LiveParsedMessage {
                            kind: LIVE_KIND_HEARTBEAT_REPLY,
                            op: OP_HEARTBEAT_REPLY,
                            popularity,
                            ..Default::default()
                        };
                        msg_count += 1;
                    }
                    offset = next_offset;
                    continue;
                }

                if op != OP_MESSAGE {
                    offset = next_offset;
                    continue;
                }

                if proto_ver == 2 {
                    if range.depth >= MAX_NEST_DEPTH {
                        offset = next_offset;
                        continue;
                    }

                    // 先把当前缓冲剩余尾段压栈，再把解压出来的子帧压栈，确保输出严格保持包序。
                    if next_offset + HEADER_LENGTH <= range.end {
                        stack.push(FrameRange {
                            buf: range.buf,
                            start: next_offset,
                            end: range.end,
                            depth: range.depth,
                        });
                    }

                    let decomp_start = decomp.len();
                    match range.buf {
                        FrameBuf::Input => {
                            decompress_zlib_into(&input[body_start..body_end], decomp)?;
                        }
                        FrameBuf::Decomp => {
                            let tmp = decomp[body_start..body_end].to_vec();
                            decompress_zlib_into(&tmp, decomp)?;
                        }
                    }

                    let decomp_end = decomp.len();
                    if decomp_end > decomp_start {
                        stack.push(FrameRange {
                            buf: FrameBuf::Decomp,
                            start: decomp_start,
                            end: decomp_end,
                            depth: range.depth + 1,
                        });
                    }
                    break;
                }

                if proto_ver == 3 {
                    return Err(ERR_UNSUPPORTED_PROTO);
                }

                let json_bytes = match range.buf {
                    FrameBuf::Input => &input[body_start..body_end],
                    FrameBuf::Decomp => &decomp[body_start..body_end],
                };
                let parsed = parse_single_json_message_with_pb(json_bytes, &mut arena, pb, pb_text);

                match parsed {
                    Ok(Some(msg)) => {
                        if msg_count >= out_msgs.len() {
                            return Err(ERR_CAPACITY);
                        }
                        out_msgs[msg_count] = msg;
                        msg_count += 1;
                    }
                    Ok(None) => {}
                    Err(ERR_CAPACITY) => return Err(ERR_CAPACITY),
                    Err(_) => {}
                }

                offset = next_offset;
            }
        }

        Ok((msg_count, arena.pos))
    })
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

    #[inline]
    fn write_bytes(&mut self, data: &[u8]) -> Result<LiveStrSlice, i64> {
        if data.is_empty() {
            return Ok(LiveStrSlice::default());
        }
        let end = self.pos.checked_add(data.len()).ok_or(ERR_CAPACITY)?;
        if end > self.buf.len() || end > u32::MAX as usize {
            return Err(ERR_CAPACITY);
        }
        self.buf[self.pos..end].copy_from_slice(data);
        let slice = LiveStrSlice {
            offset: self.pos as u32,
            len: data.len() as u32,
        };
        self.pos = end;
        Ok(slice)
    }

    #[inline]
    fn write_json_str(&mut self, raw: RawJsonStr<'_>) -> Result<LiveStrSlice, i64> {
        if raw.slice.is_empty() {
            return Ok(LiveStrSlice::default());
        }
        if !raw.has_escape {
            return self.write_bytes(raw.slice);
        }
        let start = self.pos;
        unescape_json_into(raw.slice, self)?;
        let len = self.pos - start;
        Ok(LiveStrSlice {
            offset: if len == 0 { 0 } else { start as u32 },
            len: len as u32,
        })
    }

    #[inline]
    fn slice_bytes(&self, s: LiveStrSlice) -> &[u8] {
        if s.len == 0 {
            &[]
        } else {
            &self.buf[s.offset as usize..(s.offset as usize + s.len as usize)]
        }
    }

    fn write_interact_text(
        &mut self,
        user_name: LiveStrSlice,
        msg_type: i32,
    ) -> Result<LiveStrSlice, i64> {
        let suffix: &[u8] = match msg_type {
            1 => " 进入了直播间".as_bytes(),
            2 => " 关注了主播".as_bytes(),
            3 => " 分享了直播间".as_bytes(),
            4 => " 特别关注了主播".as_bytes(),
            5 => " 和主播互粉了".as_bytes(),
            _ => " 进入了直播间".as_bytes(),
        };

        let uname_len = user_name.len as usize;
        let total = uname_len.checked_add(suffix.len()).ok_or(ERR_CAPACITY)?;
        let end = self.pos.checked_add(total).ok_or(ERR_CAPACITY)?;
        if end > self.buf.len() || end > u32::MAX as usize {
            return Err(ERR_CAPACITY);
        }

        let start = self.pos;
        if uname_len > 0 {
            let src_start = user_name.offset as usize;
            self.buf.copy_within(src_start..src_start + uname_len, start);
        }
        self.buf[start + uname_len..end].copy_from_slice(suffix);
        self.pos = end;
        Ok(LiveStrSlice {
            offset: start as u32,
            len: total as u32,
        })
    }

    fn write_normalized_emote_url(&mut self, raw: RawJsonStr<'_>) -> Result<LiveStrSlice, i64> {
        if raw.slice.is_empty() {
            return Ok(LiveStrSlice::default());
        }

        // 先按原样解进 arena 尾端，再看是否需要补/改 https 前缀，避免多余缓冲。
        let start = self.pos;
        let written = self.write_json_str(raw)?;
        if written.len == 0 {
            return Ok(written);
        }

        let s = written.offset as usize;
        let e = s + written.len as usize;
        let url = &self.buf[s..e];

        if url.starts_with(b"//") {
            let prefix = b"https:";
            let new_end = e.checked_add(prefix.len()).ok_or(ERR_CAPACITY)?;
            if new_end > self.buf.len() || new_end > u32::MAX as usize {
                return Err(ERR_CAPACITY);
            }
            self.buf.copy_within(s..e, s + prefix.len());
            self.buf[s..s + prefix.len()].copy_from_slice(prefix);
            self.pos = new_end;
            return Ok(LiveStrSlice {
                offset: start as u32,
                len: (written.len as usize + prefix.len()) as u32,
            });
        }

        if url.len() >= 7 && url[..7].eq_ignore_ascii_case(b"http://") {
            let new_end = e.checked_add(1).ok_or(ERR_CAPACITY)?;
            if new_end > self.buf.len() || new_end > u32::MAX as usize {
                return Err(ERR_CAPACITY);
            }
            self.buf.copy_within(s + 7..e, s + 8);
            self.buf[s..s + 8].copy_from_slice(b"https://");
            self.pos = new_end;
            return Ok(LiveStrSlice {
                offset: start as u32,
                len: written.len + 1,
            });
        }

        Ok(written)
    }
}

// ============================================================================
// RFC 1950 / 1951 Zlib & Deflate Decompressor
// ============================================================================

const FIXED_LIT_LENS: [u8; 288] = {
    let mut t = [0u8; 288];
    let mut i = 0;
    while i <= 143 {
        t[i] = 8;
        i += 1;
    }
    while i <= 255 {
        t[i] = 9;
        i += 1;
    }
    while i <= 279 {
        t[i] = 7;
        i += 1;
    }
    while i <= 287 {
        t[i] = 8;
        i += 1;
    }
    t
};

const FIXED_DIST_LENS: [u8; 32] = [5u8; 32];

const CL_ORDER: [usize; 19] = [
    16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15,
];

const LEN_BASE: [u16; 29] = [
    3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131,
    163, 195, 227, 258,
];

const LEN_EXTRA: [u8; 29] = [
    0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
];

const DIST_BASE: [u16; 30] = [
    1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537,
    2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577,
];

const DIST_EXTRA: [u8; 30] = [
    0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13,
    13,
];

struct BitReader<'a> {
    src: &'a [u8],
    pos: usize,
    bit_buf: u64,
    bit_count: u8,
}

impl<'a> BitReader<'a> {
    #[inline]
    fn new(src: &'a [u8]) -> Self {
        Self {
            src,
            pos: 0,
            bit_buf: 0,
            bit_count: 0,
        }
    }

    #[inline]
    fn fill(&mut self, min_bits: u8) {
        while self.bit_count < min_bits && self.pos < self.src.len() {
            self.bit_buf |= (self.src[self.pos] as u64) << self.bit_count;
            self.pos += 1;
            self.bit_count += 8;
        }
    }

    #[inline]
    fn peek_u16(&mut self, n: u8) -> u32 {
        self.fill(n);
        (self.bit_buf & ((1u64 << n) - 1)) as u32
    }

    #[inline]
    fn consume(&mut self, n: u8) -> Result<(), i64> {
        self.fill(n);
        if self.bit_count < n {
            return Err(ERR_DECOMPRESS);
        }
        self.bit_buf >>= n;
        self.bit_count -= n;
        Ok(())
    }

    #[inline]
    fn read_bits(&mut self, n: u8) -> Result<u32, i64> {
        if n == 0 {
            return Ok(0);
        }
        self.fill(n);
        if self.bit_count < n {
            return Err(ERR_DECOMPRESS);
        }
        let v = (self.bit_buf & ((1u64 << n) - 1)) as u32;
        self.bit_buf >>= n;
        self.bit_count -= n;
        Ok(v)
    }

    #[inline]
    fn align_to_byte(&mut self) {
        let drop = self.bit_count & 7;
        self.bit_buf >>= drop;
        self.bit_count -= drop;
    }

    fn read_aligned_bytes(&mut self, dst: &mut [u8]) -> Result<(), i64> {
        let mut idx = 0usize;
        while self.bit_count >= 8 && idx < dst.len() {
            dst[idx] = (self.bit_buf & 0xFF) as u8;
            self.bit_buf >>= 8;
            self.bit_count -= 8;
            idx += 1;
        }
        let rem = dst.len() - idx;
        if rem > 0 {
            if self.pos + rem > self.src.len() {
                return Err(ERR_DECOMPRESS);
            }
            dst[idx..].copy_from_slice(&self.src[self.pos..self.pos + rem]);
            self.pos += rem;
        }
        Ok(())
    }
}

struct HuffTable {
    fast: [u32; 512],
    counts: [u32; 16],
    first_code: [u32; 16],
    first_sym: [u32; 16],
    syms: [u16; 288],
}

impl HuffTable {
    const FAST_BITS: u8 = 9;
    const FAST_MASK: u32 = 511;

    fn build(lengths: &[u8]) -> Result<Self, i64> {
        let mut table = Self {
            fast: [0u32; 512],
            counts: [0u32; 16],
            first_code: [0u32; 16],
            first_sym: [0u32; 16],
            syms: [0u16; 288],
        };

        for &len in lengths {
            if len > 15 {
                return Err(ERR_DECOMPRESS);
            }
            if len > 0 {
                table.counts[len as usize] += 1;
            }
        }

        let mut left = 1i32;
        for len in 1..=15 {
            left <<= 1;
            left -= table.counts[len] as i32;
            if left < 0 {
                return Err(ERR_DECOMPRESS);
            }
        }

        let mut code = 0u32;
        let mut sym_off = 0u32;
        let mut next_code = [0u32; 16];
        for len in 1..=15 {
            code = (code + table.counts[len - 1]) << 1;
            table.first_code[len] = code;
            table.first_sym[len] = sym_off;
            next_code[len] = code;
            sym_off += table.counts[len];
        }

        let mut offsets = table.first_sym;
        for (sym, &len) in lengths.iter().enumerate() {
            if len == 0 {
                continue;
            }
            let l = len as usize;
            let idx = offsets[l] as usize;
            offsets[l] += 1;
            table.syms[idx] = sym as u16;

            let c = next_code[l];
            next_code[l] = c + 1;
            if len <= Self::FAST_BITS {
                let rev = reverse_bits(c, len);
                let step = 1usize << len;
                let entry = ((sym as u32) << 5) | (len as u32);
                let mut slot = rev as usize;
                while slot < 512 {
                    table.fast[slot] = entry;
                    slot += step;
                }
            }
        }

        Ok(table)
    }

    #[inline]
    fn decode(&self, reader: &mut BitReader<'_>) -> Result<u16, i64> {
        let peek = reader.peek_u16(Self::FAST_BITS);
        let entry = self.fast[(peek & Self::FAST_MASK) as usize];
        if entry != 0 {
            let len = (entry & 0x1F) as u8;
            reader.consume(len)?;
            return Ok((entry >> 5) as u16);
        }

        let mut code = 0u32;
        for len in 1..=15usize {
            code = (code << 1) | reader.read_bits(1)?;
            let cnt = self.counts[len];
            if cnt > 0 && code >= self.first_code[len] && code < self.first_code[len] + cnt {
                let idx = (self.first_sym[len] + (code - self.first_code[len])) as usize;
                return Ok(self.syms[idx]);
            }
        }
        Err(ERR_DECOMPRESS)
    }
}

#[inline]
const fn reverse_bits(code: u32, len: u8) -> u32 {
    code.reverse_bits() >> (32 - len)
}

fn adler32(data: &[u8]) -> u32 {
    #[cfg(target_arch = "x86_64")]
    {
        if is_x86_feature_detected!("ssse3") {
            return unsafe { adler32_ssse3(data) };
        }
    }
    adler32_scalar(data)
}

fn adler32_scalar(data: &[u8]) -> u32 {
    const MOD_ADLER: u32 = 65521;
    let mut s1 = 1u32;
    let mut s2 = 0u32;
    for chunk in data.chunks(5552) {
        for &b in chunk {
            s1 += b as u32;
            s2 += s1;
        }
        s1 %= MOD_ADLER;
        s2 %= MOD_ADLER;
    }
    (s2 << 16) | s1
}

#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "ssse3")]
unsafe fn adler32_ssse3(data: &[u8]) -> u32 {
    use std::arch::x86_64::*;
    const MOD_ADLER: u32 = 65521;
    let mut s1 = 1u32;
    let mut s2 = 0u32;
    let zero = _mm_setzero_si128();
    let ones = _mm_set1_epi16(1);
    let tap = _mm_setr_epi8(16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);

    let mut i = 0usize;
    let len = data.len();
    while i + 16 <= len {
        let chunk = _mm_loadu_si128(data.as_ptr().add(i) as *const __m128i);
        let sad = _mm_sad_epu8(chunk, zero);
        let sum1 = _mm_cvtsi128_si32(sad) + _mm_cvtsi128_si32(_mm_srli_si128(sad, 8));
        let madd = _mm_maddubs_epi16(chunk, tap);
        let madd32 = _mm_madd_epi16(madd, ones);
        let folded = _mm_add_epi32(madd32, _mm_srli_si128(madd32, 8));
        let folded = _mm_add_epi32(folded, _mm_srli_si128(folded, 4));
        let weighted = _mm_cvtsi128_si32(folded);

        s2 = (s2 + 16 * s1 + weighted as u32) % MOD_ADLER;
        s1 = (s1 + sum1 as u32) % MOD_ADLER;
        i += 16;
    }

    for &b in &data[i..] {
        s1 += b as u32;
        s2 += s1;
    }

    s1 %= MOD_ADLER;
    s2 %= MOD_ADLER;
    (s2 << 16) | s1
}

/// 解压 RFC 1950 Zlib 流并追加到 `out`。
pub fn decompress_zlib_into(src: &[u8], out: &mut Vec<u8>) -> Result<(), i64> {
    if src.len() < 6 {
        return Err(ERR_DECOMPRESS);
    }

    let cmf = src[0];
    let flg = src[1];
    if (cmf & 0x0F) != 8 || (cmf >> 4) > 7 {
        return Err(ERR_DECOMPRESS);
    }
    if ((cmf as u16) * 256 + (flg as u16)) % 31 != 0 {
        return Err(ERR_DECOMPRESS);
    }
    if (flg & 0x20) != 0 {
        return Err(ERR_DECOMPRESS);
    }

    let out_start = out.len();
    let mut reader = BitReader::new(&src[2..]);
    decompress_deflate_stream(&mut reader, out, out_start)?;

    reader.align_to_byte();
    let mut trailer = [0u8; 4];
    reader.read_aligned_bytes(&mut trailer)?;
    let expected = u32::from_be_bytes(trailer);
    let actual = adler32(&out[out_start..]);
    if expected != actual {
        return Err(ERR_DECOMPRESS);
    }
    Ok(())
}

fn decompress_deflate_stream(
    reader: &mut BitReader<'_>,
    out: &mut Vec<u8>,
    out_start: usize,
) -> Result<(), i64> {
    loop {
        let bfinal = reader.read_bits(1)?;
        let btype = reader.read_bits(2)?;

        match btype {
            0 => {
                reader.align_to_byte();
                let mut hdr = [0u8; 4];
                reader.read_aligned_bytes(&mut hdr)?;
                let len = u16::from_le_bytes([hdr[0], hdr[1]]) as usize;
                let nlen = u16::from_le_bytes([hdr[2], hdr[3]]);
                if len as u16 != !nlen {
                    return Err(ERR_DECOMPRESS);
                }
                if (out.len() - out_start) + len > MAX_DECOMPRESSED_BYTES {
                    return Err(ERR_DECOMPRESS);
                }
                let prev = out.len();
                out.resize(prev + len, 0);
                reader.read_aligned_bytes(&mut out[prev..prev + len])?;
            }
            1 => {
                let lit = HuffTable::build(&FIXED_LIT_LENS)?;
                let dist = HuffTable::build(&FIXED_DIST_LENS)?;
                decode_huffman_block(reader, &lit, &dist, out, out_start)?;
            }
            2 => {
                let hlit = reader.read_bits(5)? as usize + 257;
                let hdist = reader.read_bits(5)? as usize + 1;
                let hclen = reader.read_bits(4)? as usize + 4;
                if hlit > 286 || hdist > 32 {
                    return Err(ERR_DECOMPRESS);
                }

                let mut cl_lens = [0u8; 19];
                for i in 0..hclen {
                    cl_lens[CL_ORDER[i]] = reader.read_bits(3)? as u8;
                }
                let cl_table = HuffTable::build(&cl_lens)?;

                let total = hlit + hdist;
                let mut lengths = [0u8; 286 + 32];
                let mut idx = 0usize;
                while idx < total {
                    let sym = cl_table.decode(reader)?;
                    if sym < 16 {
                        lengths[idx] = sym as u8;
                        idx += 1;
                    } else {
                        let (val, rep) = match sym {
                            16 => {
                                if idx == 0 {
                                    return Err(ERR_DECOMPRESS);
                                }
                                (lengths[idx - 1], 3 + reader.read_bits(2)? as usize)
                            }
                            17 => (0u8, 3 + reader.read_bits(3)? as usize),
                            18 => (0u8, 11 + reader.read_bits(7)? as usize),
                            _ => return Err(ERR_DECOMPRESS),
                        };
                        if idx + rep > total {
                            return Err(ERR_DECOMPRESS);
                        }
                        for slot in &mut lengths[idx..idx + rep] {
                            *slot = val;
                        }
                        idx += rep;
                    }
                }

                let lit = HuffTable::build(&lengths[..hlit])?;
                let dist = HuffTable::build(&lengths[hlit..total])?;
                decode_huffman_block(reader, &lit, &dist, out, out_start)?;
            }
            _ => return Err(ERR_DECOMPRESS),
        }

        if bfinal != 0 {
            break;
        }
    }
    Ok(())
}

fn decode_huffman_block(
    reader: &mut BitReader<'_>,
    lit_table: &HuffTable,
    dist_table: &HuffTable,
    out: &mut Vec<u8>,
    out_start: usize,
) -> Result<(), i64> {
    loop {
        let sym = lit_table.decode(reader)?;
        if sym < 256 {
            if out.len() - out_start >= MAX_DECOMPRESSED_BYTES {
                return Err(ERR_DECOMPRESS);
            }
            out.push(sym as u8);
        } else if sym == 256 {
            break;
        } else {
            let l_idx = (sym - 257) as usize;
            if l_idx >= LEN_BASE.len() {
                return Err(ERR_DECOMPRESS);
            }
            let length =
                LEN_BASE[l_idx] as usize + reader.read_bits(LEN_EXTRA[l_idx])? as usize;

            let d_sym = dist_table.decode(reader)? as usize;
            if d_sym >= DIST_BASE.len() {
                return Err(ERR_DECOMPRESS);
            }
            let distance =
                DIST_BASE[d_sym] as usize + reader.read_bits(DIST_EXTRA[d_sym])? as usize;

            let produced = out.len() - out_start;
            if distance == 0 || distance > produced || produced + length > MAX_DECOMPRESSED_BYTES {
                return Err(ERR_DECOMPRESS);
            }

            let copy_start = out.len() - distance;
            if distance >= length {
                out.extend_from_within(copy_start..copy_start + length);
            } else {
                out.reserve(length);
                for i in 0..length {
                    let b = out[copy_start + i];
                    out.push(b);
                }
            }
        }
    }
    Ok(())
}

// ============================================================================
// Zero-Copy UTF-8 JSON Scanner & Field Extractor
// ============================================================================

#[derive(Clone, Copy)]
struct RawJsonStr<'a> {
    slice: &'a [u8],
    has_escape: bool,
}

impl<'a> RawJsonStr<'a> {
    fn eq_ascii(&self, target: &[u8]) -> bool {
        if !self.has_escape {
            return self.slice == target;
        }
        let mut buf = [0u8; 64];
        if let Some(decoded) = unescape_to_stack(self.slice, &mut buf) {
            decoded == target
        } else {
            false
        }
    }

    fn cmd_head_eq(&self, target: &[u8]) -> bool {
        if !self.has_escape {
            let head = match self.slice.iter().position(|&b| b == b':') {
                Some(idx) => &self.slice[..idx],
                None => self.slice,
            };
            return head == target;
        }
        let mut buf = [0u8; 64];
        if let Some(decoded) = unescape_to_stack(self.slice, &mut buf) {
            let head = match decoded.iter().position(|&b| b == b':') {
                Some(idx) => &decoded[..idx],
                None => decoded,
            };
            head == target
        } else {
            false
        }
    }
}

fn unescape_to_stack<'b>(raw: &[u8], out: &'b mut [u8]) -> Option<&'b [u8]> {
    let mut w = ArenaWriter::new(out);
    unescape_json_into(raw, &mut w).ok()?;
    let used = w.pos;
    Some(&out[..used])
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

fn unescape_json_into(raw: &[u8], out: &mut ArenaWriter<'_>) -> Result<(), i64> {
    let mut i = 0usize;
    let mut run_start = 0usize;
    while i < raw.len() {
        if raw[i] != b'\\' {
            i += 1;
            continue;
        }
        if i > run_start {
            out.write_bytes(&raw[run_start..i])?;
        }
        i += 1;
        if i >= raw.len() {
            return Err(-10);
        }
        let esc = raw[i];
        i += 1;
        match esc {
            b'"' => {
                out.write_bytes(b"\"")?;
            }
            b'\\' => {
                out.write_bytes(b"\\")?;
            }
            b'/' => {
                out.write_bytes(b"/")?;
            }
            b'b' => {
                out.write_bytes(&[0x08])?;
            }
            b'f' => {
                out.write_bytes(&[0x0C])?;
            }
            b'n' => {
                out.write_bytes(b"\n")?;
            }
            b'r' => {
                out.write_bytes(b"\r")?;
            }
            b't' => {
                out.write_bytes(b"\t")?;
            }
            b'u' => {
                let Some(code) = parse_hex4(&raw[i..]) else {
                    return Err(-10);
                };
                i += 4;
                let ch = if (0xD800..=0xDBFF).contains(&code) {
                    if raw.len().saturating_sub(i) >= 6 && raw[i] == b'\\' && raw[i + 1] == b'u' {
                        if let Some(low) = parse_hex4(&raw[i + 2..]) {
                            if (0xDC00..=0xDFFF).contains(&low) {
                                i += 6;
                                let cp = 0x10000
                                    + (((code as u32 - 0xD800) << 10) | (low as u32 - 0xDC00));
                                char::from_u32(cp).unwrap_or(char::REPLACEMENT_CHARACTER)
                            } else {
                                char::REPLACEMENT_CHARACTER
                            }
                        } else {
                            return Err(-10);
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
                let s = ch.encode_utf8(&mut utf8);
                out.write_bytes(s.as_bytes())?;
            }
            _ => return Err(-10),
        }
        run_start = i;
    }

    if run_start < raw.len() {
        out.write_bytes(&raw[run_start..])?;
    }
    Ok(())
}

/// 在 JSON 字符串体中找下一个「特殊字节」：结束引号 `"`、转义符 `\`、或控制字符（< 0x20）。
/// 标量基线：逐字节扫描。返回绝对下标；找不到返回 None。
fn find_json_str_special_scalar(data: &[u8], from: usize) -> Option<usize> {
    let mut i = from;
    while i < data.len() {
        let b = data[i];
        if b == b'"' || b == b'\\' || b < 0x20 {
            return Some(i);
        }
        i += 1;
    }
    None
}

/// AVX2 特性路径：32 字节一块，同时比较 `"`、`\` 与无符号 < 0x20（饱和减去 0x1f 后为零即命中）；
/// 命中块后用尾零定位第一个特殊字节，尾部不足 32 字节交回标量基线。
#[cfg(target_arch = "x86_64")]
#[target_feature(enable = "avx2")]
unsafe fn find_json_str_special_avx2(data: &[u8], from: usize) -> Option<usize> {
    use std::arch::x86_64::*;
    let len = data.len();
    let mut i = from;
    if i >= len {
        return None;
    }
    unsafe {
        let quote = _mm256_set1_epi8(b'"' as i8);
        let backslash = _mm256_set1_epi8(b'\\' as i8);
        let ctrl_limit = _mm256_set1_epi8(0x1f);
        let zero = _mm256_setzero_si256();
        while i + 32 <= len {
            let chunk = _mm256_loadu_si256(data.as_ptr().add(i) as *const __m256i);
            let is_quote = _mm256_cmpeq_epi8(chunk, quote);
            let is_backslash = _mm256_cmpeq_epi8(chunk, backslash);
            // 无符号 b <= 0x1f 等价于 b < 0x20：sat_sub(b, 0x1f) == 0。
            let is_ctrl = _mm256_cmpeq_epi8(_mm256_subs_epu8(chunk, ctrl_limit), zero);
            let any = _mm256_or_si256(_mm256_or_si256(is_quote, is_backslash), is_ctrl);
            let mask = _mm256_movemask_epi8(any) as u32;
            if mask != 0 {
                return Some(i + mask.trailing_zeros() as usize);
            }
            i += 32;
        }
    }
    find_json_str_special_scalar(data, i)
}

/// 运行时选路：x86_64 且有 AVX2 走向量路径，其余（含非 x86_64）回落标量基线。
fn find_json_str_special(data: &[u8], from: usize) -> Option<usize> {
    #[cfg(target_arch = "x86_64")]
    {
        if is_x86_feature_detected!("avx2") {
            return unsafe { find_json_str_special_avx2(data, from) };
        }
    }
    find_json_str_special_scalar(data, from)
}

struct JsonCursor<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> JsonCursor<'a> {
    #[inline]
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, pos: 0 }
    }

    #[inline]
    fn skip_ws(&mut self) {
        while self.pos < self.bytes.len() {
            match self.bytes[self.pos] {
                b' ' | b'\t' | b'\r' | b'\n' => self.pos += 1,
                _ => break,
            }
        }
    }

    #[inline]
    fn peek(&mut self) -> Option<u8> {
        self.skip_ws();
        self.bytes.get(self.pos).copied()
    }

    #[inline]
    fn expect_byte(&mut self, expected: u8) -> Result<(), i64> {
        self.skip_ws();
        if self.bytes.get(self.pos) == Some(&expected) {
            self.pos += 1;
            Ok(())
        } else {
            Err(-10)
        }
    }

    fn read_string(&mut self) -> Result<RawJsonStr<'a>, i64> {
        self.expect_byte(b'"')?;
        let start = self.pos;
        let mut has_escape = false;
        let mut p = start;
        loop {
            match find_json_str_special(self.bytes, p) {
                Some(hit) => match self.bytes[hit] {
                    b'"' => {
                        self.pos = hit + 1;
                        return Ok(RawJsonStr {
                            slice: &self.bytes[start..hit],
                            has_escape,
                        });
                    }
                    b'\\' => {
                        has_escape = true;
                        p = hit + 2;
                        if p > self.bytes.len() {
                            self.pos = p;
                            return Err(-10);
                        }
                    }
                    _ => return Err(-10),
                },
                None => {
                    self.pos = self.bytes.len();
                    return Err(-10);
                }
            }
        }
    }

    fn try_read_string(&mut self) -> Result<Option<RawJsonStr<'a>>, i64> {
        if self.peek() == Some(b'"') {
            Ok(Some(self.read_string()?))
        } else {
            self.skip_value(0)?;
            Ok(None)
        }
    }

    fn try_read_i32(&mut self) -> Result<Option<i32>, i64> {
        self.skip_ws();
        let start = self.pos;
        let Some(&first) = self.bytes.get(start) else {
            return Err(-10);
        };
        if !matches!(first, b'-' | b'0'..=b'9') {
            self.skip_value(0)?;
            return Ok(None);
        }

        let mut i = start;
        if self.bytes[i] == b'-' {
            i += 1;
        }
        let digits_start = i;
        while i < self.bytes.len() && self.bytes[i].is_ascii_digit() {
            i += 1;
        }
        if i == digits_start {
            return Err(-10);
        }
        // 带小数点或科学计数法的数字不按 TryGetInt32 解释，直接跳过整个值。
        if i < self.bytes.len() && matches!(self.bytes[i], b'.' | b'e' | b'E') {
            self.skip_value(0)?;
            return Ok(None);
        }

        self.pos = i;
        let s = core::str::from_utf8(&self.bytes[start..i]).map_err(|_| -10)?;
        Ok(s.parse::<i32>().ok())
    }

    fn try_read_string_or_number_slice(&mut self) -> Result<Option<(RawJsonStr<'a>, bool)>, i64> {
        match self.peek() {
            Some(b'"') => Ok(self.read_string()?.slice_as_opt()),
            Some(b'-' | b'0'..=b'9') => {
                let start = self.pos;
                self.skip_number()?;
                Ok(Some((
                    RawJsonStr {
                        slice: &self.bytes[start..self.pos],
                        has_escape: false,
                    },
                    true,
                )))
            }
            Some(_) => {
                self.skip_value(0)?;
                Ok(None)
            }
            None => Err(-10),
        }
    }

    fn capture_container_span(&mut self, open: u8) -> Result<Option<&'a [u8]>, i64> {
        if self.peek() != Some(open) {
            self.skip_value(0)?;
            return Ok(None);
        }
        let start = self.pos;
        self.skip_value(0)?;
        Ok(Some(&self.bytes[start..self.pos]))
    }

    fn skip_number(&mut self) -> Result<(), i64> {
        if self.pos < self.bytes.len() && self.bytes[self.pos] == b'-' {
            self.pos += 1;
        }
        let digits = self.pos;
        while self.pos < self.bytes.len() && self.bytes[self.pos].is_ascii_digit() {
            self.pos += 1;
        }
        if self.pos == digits {
            return Err(-10);
        }
        if self.pos < self.bytes.len() && self.bytes[self.pos] == b'.' {
            self.pos += 1;
            let frac = self.pos;
            while self.pos < self.bytes.len() && self.bytes[self.pos].is_ascii_digit() {
                self.pos += 1;
            }
            if self.pos == frac {
                return Err(-10);
            }
        }
        if self.pos < self.bytes.len() && matches!(self.bytes[self.pos], b'e' | b'E') {
            self.pos += 1;
            if self.pos < self.bytes.len() && matches!(self.bytes[self.pos], b'+' | b'-') {
                self.pos += 1;
            }
            let exp = self.pos;
            while self.pos < self.bytes.len() && self.bytes[self.pos].is_ascii_digit() {
                self.pos += 1;
            }
            if self.pos == exp {
                return Err(-10);
            }
        }
        Ok(())
    }

    fn skip_value(&mut self, depth: usize) -> Result<(), i64> {
        if depth > MAX_JSON_DEPTH {
            return Err(-10);
        }
        match self.peek() {
            Some(b'"') => {
                let _ = self.read_string()?;
                Ok(())
            }
            Some(b'{') => {
                self.pos += 1;
                if self.peek() == Some(b'}') {
                    self.pos += 1;
                    return Ok(());
                }
                loop {
                    let _ = self.read_string()?;
                    self.expect_byte(b':')?;
                    self.skip_value(depth + 1)?;
                    match self.peek() {
                        Some(b',') => self.pos += 1,
                        Some(b'}') => {
                            self.pos += 1;
                            return Ok(());
                        }
                        _ => return Err(-10),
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
                        _ => return Err(-10),
                    }
                }
            }
            Some(b't') => {
                if self.bytes[self.pos..].starts_with(b"true") {
                    self.pos += 4;
                    Ok(())
                } else {
                    Err(-10)
                }
            }
            Some(b'f') => {
                if self.bytes[self.pos..].starts_with(b"false") {
                    self.pos += 5;
                    Ok(())
                } else {
                    Err(-10)
                }
            }
            Some(b'n') => {
                if self.bytes[self.pos..].starts_with(b"null") {
                    self.pos += 4;
                    Ok(())
                } else {
                    Err(-10)
                }
            }
            Some(b'-' | b'0'..=b'9') => self.skip_number(),
            _ => Err(-10),
        }
    }
}

trait RawJsonOpt<'a> {
    fn slice_as_opt(self) -> Option<(RawJsonStr<'a>, bool)>;
}
impl<'a> RawJsonOpt<'a> for RawJsonStr<'a> {
    #[inline]
    fn slice_as_opt(self) -> Option<(RawJsonStr<'a>, bool)> {
        Some((self, false))
    }
}

fn parse_single_json_message(
    json: &[u8],
    arena: &mut ArenaWriter<'_>,
    scratch: &mut LiveScratch,
) -> Result<Option<LiveParsedMessage>, i64> {
    let mut pb = core::mem::take(&mut scratch.pb);
    let mut pb_text = core::mem::take(&mut scratch.pb_text);
    let res = parse_single_json_message_with_pb(json, arena, &mut pb, &mut pb_text);
    scratch.pb = pb;
    scratch.pb_text = pb_text;
    res
}

fn parse_single_json_message_with_pb(
    json: &[u8],
    arena: &mut ArenaWriter<'_>,
    pb_buf: &mut Vec<u8>,
    pb_text_buf: &mut Vec<u8>,
) -> Result<Option<LiveParsedMessage>, i64> {
    let mut cur = JsonCursor::new(json);
    if cur.peek() != Some(b'{') {
        return Ok(None);
    }
    cur.pos += 1;

    let mut cmd: Option<RawJsonStr<'_>> = None;
    let mut info_span: Option<&[u8]> = None;
    let mut data_span: Option<&[u8]> = None;

    if cur.peek() != Some(b'}') {
        loop {
            let key = cur.read_string()?;
            cur.expect_byte(b':')?;
            if key.eq_ascii(b"cmd") {
                cmd = cur.try_read_string()?;
            } else if key.eq_ascii(b"info") {
                info_span = cur.capture_container_span(b'[')?;
            } else if key.eq_ascii(b"data") {
                data_span = cur.capture_container_span(b'{')?;
            } else {
                cur.skip_value(0)?;
            }

            match cur.peek() {
                Some(b',') => cur.pos += 1,
                Some(b'}') => break,
                _ => return Err(-10),
            }
        }
    }

    let Some(cmd_raw) = cmd else {
        return Ok(None);
    };

    if cmd_raw.cmd_head_eq(b"DANMU_MSG") {
        let Some(info) = info_span else {
            return Ok(None);
        };
        return parse_danmaku(info, arena);
    }
    if cmd_raw.cmd_head_eq(b"SEND_GIFT") {
        let Some(data) = data_span else {
            return Ok(None);
        };
        return parse_gift(data, arena);
    }
    if cmd_raw.cmd_head_eq(b"SUPER_CHAT_MESSAGE") || cmd_raw.cmd_head_eq(b"SUPER_CHAT_MESSAGE_JPN")
    {
        let Some(data) = data_span else {
            return Ok(None);
        };
        return parse_super_chat(data, arena);
    }
    if cmd_raw.cmd_head_eq(b"GUARD_BUY") {
        let Some(data) = data_span else {
            return Ok(None);
        };
        return parse_guard(data, arena);
    }
    if cmd_raw.cmd_head_eq(b"INTERACT_WORD") || cmd_raw.cmd_head_eq(b"INTERACT_WORD_V2") {
        let Some(data) = data_span else {
            return Ok(None);
        };
        return parse_interact(data, arena, pb_buf, pb_text_buf);
    }
    if cmd_raw.cmd_head_eq(b"LIVE") {
        return Ok(Some(LiveParsedMessage {
            kind: LIVE_KIND_SYSTEM,
            op: OP_MESSAGE,
            command: arena.write_bytes(b"LIVE")?,
            ..Default::default()
        }));
    }
    if cmd_raw.cmd_head_eq(b"PREPARING") {
        return Ok(Some(LiveParsedMessage {
            kind: LIVE_KIND_SYSTEM,
            op: OP_MESSAGE,
            command: arena.write_bytes(b"PREPARING")?,
            ..Default::default()
        }));
    }
    if cmd_raw.cmd_head_eq(b"ROOM_CHANGE") {
        let text = if let Some(data) = data_span {
            read_data_scalar_prop(data, b"title", arena)?
        } else {
            LiveStrSlice::default()
        };
        return Ok(Some(LiveParsedMessage {
            kind: LIVE_KIND_SYSTEM,
            op: OP_MESSAGE,
            command: arena.write_bytes(b"ROOM_CHANGE")?,
            text,
            ..Default::default()
        }));
    }
    if cmd_raw.cmd_head_eq(b"ROOM_REAL_TIME_MESSAGE_UPDATE") {
        let text = if let Some(data) = data_span {
            read_data_scalar_prop(data, b"fans", arena)?
        } else {
            LiveStrSlice::default()
        };
        return Ok(Some(LiveParsedMessage {
            kind: LIVE_KIND_SYSTEM,
            op: OP_MESSAGE,
            command: arena.write_bytes(b"ROOM_REAL_TIME_MESSAGE_UPDATE")?,
            text,
            ..Default::default()
        }));
    }

    Ok(None)
}

fn read_data_scalar_prop(
    data: &[u8],
    target_key: &[u8],
    arena: &mut ArenaWriter<'_>,
) -> Result<LiveStrSlice, i64> {
    let mut cur = JsonCursor::new(data);
    cur.expect_byte(b'{')?;
    if cur.peek() == Some(b'}') {
        return Ok(LiveStrSlice::default());
    }
    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(target_key) {
            if let Some((raw, _is_num)) = cur.try_read_string_or_number_slice()? {
                return arena.write_json_str(raw);
            }
            return Ok(LiveStrSlice::default());
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }
    Ok(LiveStrSlice::default())
}

fn parse_danmaku(info: &[u8], arena: &mut ArenaWriter<'_>) -> Result<Option<LiveParsedMessage>, i64> {
    let mut cur = JsonCursor::new(info);
    cur.expect_byte(b'[')?;
    if cur.peek() == Some(b']') {
        return Ok(None);
    }

    let mut msg = LiveParsedMessage {
        kind: LIVE_KIND_DANMAKU,
        op: OP_MESSAGE,
        command: arena.write_bytes(b"DANMU_MSG")?,
        ..Default::default()
    };

    let mut elem_idx = 0usize;
    let mut user_info_span: Option<&[u8]> = None;
    let mut text_raw: Option<RawJsonStr<'_>> = None;

    loop {
        match elem_idx {
            0 => user_info_span = cur.capture_container_span(b'[')?,
            1 => text_raw = cur.try_read_string()?,
            2 => {
                if cur.peek() == Some(b'[') {
                    if let Some(arr2) = cur.capture_container_span(b'[')? {
                        let mut c2 = JsonCursor::new(arr2);
                        c2.expect_byte(b'[')?;
                        if c2.peek() != Some(b']') {
                            c2.skip_value(0)?;
                            if c2.peek() == Some(b',') {
                                c2.pos += 1;
                                if let Some(uname) = c2.try_read_string()? {
                                    msg.user_name = arena.write_json_str(uname)?;
                                }
                            }
                        }
                    }
                } else {
                    cur.skip_value(0)?;
                }
            }
            3 => {
                if cur.peek() == Some(b'[') {
                    if let Some(arr3) = cur.capture_container_span(b'[')? {
                        let mut c3 = JsonCursor::new(arr3);
                        c3.expect_byte(b'[')?;
                        if c3.peek() != Some(b']') {
                            msg.medal_level = c3.try_read_i32()?.unwrap_or(0);
                            if c3.peek() == Some(b',') {
                                c3.pos += 1;
                                if let Some(mname) = c3.try_read_string()? {
                                    msg.medal_name = arena.write_json_str(mname)?;
                                }
                            }
                        }
                    }
                } else {
                    cur.skip_value(0)?;
                }
            }
            4 => {
                if cur.peek() == Some(b'[') {
                    if let Some(arr4) = cur.capture_container_span(b'[')? {
                        let mut c4 = JsonCursor::new(arr4);
                        c4.expect_byte(b'[')?;
                        if c4.peek() != Some(b']') {
                            msg.user_level = c4.try_read_i32()?.unwrap_or(0);
                        }
                    }
                } else {
                    cur.skip_value(0)?;
                }
            }
            _ => {
                cur.skip_value(0)?;
            }
        }

        elem_idx += 1;
        match cur.peek() {
            Some(b',') => {
                cur.pos += 1;
                if elem_idx > 4 {
                    break;
                }
            }
            Some(b']') => break,
            _ => return Err(-10),
        }
    }

    if elem_idx < 3 {
        return Ok(None);
    }

    if let Some(tr) = text_raw {
        msg.text = arena.write_json_str(tr)?;
    }

    if let Some(uinfo) = user_info_span {
        parse_danmaku_user_info(uinfo, &mut msg, arena)?;
    }

    Ok(Some(msg))
}

fn parse_danmaku_user_info(
    uinfo: &[u8],
    msg: &mut LiveParsedMessage,
    arena: &mut ArenaWriter<'_>,
) -> Result<(), i64> {
    let mut cur = JsonCursor::new(uinfo);
    cur.expect_byte(b'[')?;
    if cur.peek() == Some(b']') {
        return Ok(());
    }

    // 候选表情下标按 [12, 13, 11, 14] 顺序探测。
    let mut emote_candidates: [Option<RawJsonStr<'_>>; 4] = [None; 4]; // 0->11, 1->12, 2->13, 3->14

    let mut idx = 0usize;
    loop {
        if (11..=14).contains(&idx) {
            if let Some(obj) = cur.capture_container_span(b'{')? {
                emote_candidates[idx - 11] = extract_emote_url(obj)?;
            }
        } else if idx == 15 {
            if let Some(obj15) = cur.capture_container_span(b'{')? {
                msg.avatar = extract_danmaku_avatar(obj15, arena)?;
            }
            break;
        } else {
            cur.skip_value(0)?;
        }

        idx += 1;
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b']') => break,
            _ => return Err(-10),
        }
    }

    // 探测顺序：[12, 13, 11, 14] => 候选数组下标 [1, 2, 0, 3]。
    for slot in [1usize, 2, 0, 3] {
        if let Some(url) = emote_candidates[slot] {
            msg.emote_url = arena.write_normalized_emote_url(url)?;
            break;
        }
    }

    Ok(())
}

fn extract_emote_url(obj: &[u8]) -> Result<Option<RawJsonStr<'_>>, i64> {
    let mut cur = JsonCursor::new(obj);
    cur.expect_byte(b'{')?;
    if cur.peek() == Some(b'}') {
        return Ok(None);
    }

    let mut has_unique = false;
    let mut url: Option<RawJsonStr<'_>> = None;
    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(b"emoticon_unique") {
            if let Some(s) = cur.try_read_string()? {
                has_unique = !s.slice.is_empty();
            }
        } else if key.eq_ascii(b"url") {
            if let Some(s) = cur.try_read_string()? {
                if !s.slice.is_empty() {
                    url = Some(s);
                }
            }
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }

    if has_unique {
        Ok(url)
    } else {
        Ok(None)
    }
}

fn extract_danmaku_avatar(obj15: &[u8], arena: &mut ArenaWriter<'_>) -> Result<LiveStrSlice, i64> {
    let mut cur = JsonCursor::new(obj15);
    cur.expect_byte(b'{')?;
    if cur.peek() == Some(b'}') {
        return Ok(LiveStrSlice::default());
    }

    let mut user_span: Option<&[u8]> = None;
    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(b"user") {
            user_span = cur.capture_container_span(b'{')?;
            break;
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }

    let Some(user_obj) = user_span else {
        return Ok(LiveStrSlice::default());
    };

    let mut uc = JsonCursor::new(user_obj);
    uc.expect_byte(b'{')?;
    if uc.peek() == Some(b'}') {
        return Ok(LiveStrSlice::default());
    }

    let mut base_face: Option<RawJsonStr<'_>> = None;
    let mut direct_face: Option<RawJsonStr<'_>> = None;

    loop {
        let key = uc.read_string()?;
        uc.expect_byte(b':')?;
        if key.eq_ascii(b"base") {
            if let Some(base_obj) = uc.capture_container_span(b'{')? {
                base_face = read_obj_string_field(base_obj, b"face")?;
            }
        } else if key.eq_ascii(b"face") {
            direct_face = uc.try_read_string()?;
        } else {
            uc.skip_value(0)?;
        }
        match uc.peek() {
            Some(b',') => uc.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }

    if let Some(f) = base_face {
        if !f.slice.is_empty() {
            return arena.write_json_str(f);
        }
    }
    if let Some(f) = direct_face {
        if !f.slice.is_empty() {
            return arena.write_json_str(f);
        }
    }
    Ok(LiveStrSlice::default())
}

fn read_obj_string_field<'a>(obj: &'a [u8], field: &[u8]) -> Result<Option<RawJsonStr<'a>>, i64> {
    let mut cur = JsonCursor::new(obj);
    cur.expect_byte(b'{')?;
    if cur.peek() == Some(b'}') {
        return Ok(None);
    }
    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(field) {
            return cur.try_read_string();
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }
    Ok(None)
}

fn read_medal_info(
    obj: &[u8],
    msg: &mut LiveParsedMessage,
    arena: &mut ArenaWriter<'_>,
) -> Result<(), i64> {
    let mut cur = JsonCursor::new(obj);
    cur.expect_byte(b'{')?;
    if cur.peek() == Some(b'}') {
        return Ok(());
    }
    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(b"medal_level") {
            msg.medal_level = cur.try_read_i32()?.unwrap_or(0);
        } else if key.eq_ascii(b"medal_name") {
            if let Some(s) = cur.try_read_string()? {
                msg.medal_name = arena.write_json_str(s)?;
            }
        } else {
            cur.skip_value(0)?;
        }
        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }
    Ok(())
}

fn parse_gift(data: &[u8], arena: &mut ArenaWriter<'_>) -> Result<Option<LiveParsedMessage>, i64> {
    let mut cur = JsonCursor::new(data);
    cur.expect_byte(b'{')?;
    let mut msg = LiveParsedMessage {
        kind: LIVE_KIND_GIFT,
        op: OP_MESSAGE,
        command: arena.write_bytes(b"SEND_GIFT")?,
        ..Default::default()
    };
    if cur.peek() == Some(b'}') {
        return Ok(Some(msg));
    }

    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(b"uname") {
            if let Some(s) = cur.try_read_string()? {
                msg.user_name = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"giftName") {
            if let Some(s) = cur.try_read_string()? {
                msg.gift_name = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"num") {
            msg.gift_count = cur.try_read_i32()?.unwrap_or(0);
        } else if key.eq_ascii(b"price") {
            msg.gift_price = cur.try_read_i32()?.unwrap_or(0);
        } else if key.eq_ascii(b"coin_type") {
            if let Some(s) = cur.try_read_string()? {
                msg.coin_type = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"face") {
            if let Some(s) = cur.try_read_string()? {
                msg.avatar = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"medal_info") {
            if let Some(m) = cur.capture_container_span(b'{')? {
                read_medal_info(m, &mut msg, arena)?;
            }
        } else {
            cur.skip_value(0)?;
        }

        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }

    Ok(Some(msg))
}

fn parse_super_chat(
    data: &[u8],
    arena: &mut ArenaWriter<'_>,
) -> Result<Option<LiveParsedMessage>, i64> {
    let mut cur = JsonCursor::new(data);
    cur.expect_byte(b'{')?;
    let mut msg = LiveParsedMessage {
        kind: LIVE_KIND_SUPER_CHAT,
        op: OP_MESSAGE,
        command: arena.write_bytes(b"SUPER_CHAT_MESSAGE")?,
        ..Default::default()
    };
    if cur.peek() == Some(b'}') {
        return Ok(Some(msg));
    }

    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(b"message") {
            if let Some(s) = cur.try_read_string()? {
                msg.text = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"price") {
            msg.gift_price = cur.try_read_i32()?.unwrap_or(0);
        } else if key.eq_ascii(b"background_color") {
            if let Some(s) = cur.try_read_string()? {
                msg.bg_color = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"user_info") {
            if let Some(u) = cur.capture_container_span(b'{')? {
                let mut uc = JsonCursor::new(u);
                uc.expect_byte(b'{')?;
                if uc.peek() != Some(b'}') {
                    loop {
                        let uk = uc.read_string()?;
                        uc.expect_byte(b':')?;
                        if uk.eq_ascii(b"uname") {
                            if let Some(s) = uc.try_read_string()? {
                                msg.user_name = arena.write_json_str(s)?;
                            }
                        } else if uk.eq_ascii(b"face") {
                            if let Some(s) = uc.try_read_string()? {
                                msg.avatar = arena.write_json_str(s)?;
                            }
                        } else {
                            uc.skip_value(0)?;
                        }
                        match uc.peek() {
                            Some(b',') => uc.pos += 1,
                            Some(b'}') => break,
                            _ => return Err(-10),
                        }
                    }
                }
            }
        } else if key.eq_ascii(b"medal_info") {
            if let Some(m) = cur.capture_container_span(b'{')? {
                read_medal_info(m, &mut msg, arena)?;
            }
        } else {
            cur.skip_value(0)?;
        }

        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }

    Ok(Some(msg))
}

fn parse_guard(data: &[u8], arena: &mut ArenaWriter<'_>) -> Result<Option<LiveParsedMessage>, i64> {
    let mut cur = JsonCursor::new(data);
    cur.expect_byte(b'{')?;
    let mut msg = LiveParsedMessage {
        kind: LIVE_KIND_GUARD,
        op: OP_MESSAGE,
        command: arena.write_bytes(b"GUARD_BUY")?,
        ..Default::default()
    };
    if cur.peek() == Some(b'}') {
        return Ok(Some(msg));
    }

    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(b"uname") {
            if let Some(s) = cur.try_read_string()? {
                msg.user_name = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"gift_name") {
            if let Some(s) = cur.try_read_string()? {
                msg.gift_name = arena.write_json_str(s)?;
            }
        } else if key.eq_ascii(b"num") {
            msg.gift_count = cur.try_read_i32()?.unwrap_or(0);
        } else if key.eq_ascii(b"price") {
            msg.gift_price = cur.try_read_i32()?.unwrap_or(0);
        } else if key.eq_ascii(b"guard_level") {
            msg.guard_level = cur.try_read_i32()?.unwrap_or(0);
        } else {
            cur.skip_value(0)?;
        }

        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }

    Ok(Some(msg))
}

fn parse_interact(
    data: &[u8],
    arena: &mut ArenaWriter<'_>,
    pb_buf: &mut Vec<u8>,
    pb_text_buf: &mut Vec<u8>,
) -> Result<Option<LiveParsedMessage>, i64> {
    let mut cur = JsonCursor::new(data);
    cur.expect_byte(b'{')?;
    let mut msg = LiveParsedMessage {
        kind: LIVE_KIND_ENTER,
        op: OP_MESSAGE,
        command: arena.write_bytes(b"INTERACT_WORD")?,
        ..Default::default()
    };
    if cur.peek() == Some(b'}') {
        msg.text = arena.write_interact_text(msg.user_name, msg.msg_type)?;
        return Ok(Some(msg));
    }

    let mut pb_raw: Option<RawJsonStr<'_>> = None;
    let mut uname_fallback: Option<RawJsonStr<'_>> = None;

    loop {
        let key = cur.read_string()?;
        cur.expect_byte(b':')?;
        if key.eq_ascii(b"uinfo") {
            if let Some(uinfo) = cur.capture_container_span(b'{')? {
                let mut uc = JsonCursor::new(uinfo);
                uc.expect_byte(b'{')?;
                if uc.peek() != Some(b'}') {
                    loop {
                        let uk = uc.read_string()?;
                        uc.expect_byte(b':')?;
                        if uk.eq_ascii(b"base") {
                            if let Some(base_obj) = uc.capture_container_span(b'{')? {
                                let mut bc = JsonCursor::new(base_obj);
                                bc.expect_byte(b'{')?;
                                if bc.peek() != Some(b'}') {
                                    loop {
                                        let bk = bc.read_string()?;
                                        bc.expect_byte(b':')?;
                                        if bk.eq_ascii(b"name") {
                                            if let Some(s) = bc.try_read_string()? {
                                                msg.user_name = arena.write_json_str(s)?;
                                            }
                                        } else if bk.eq_ascii(b"face") {
                                            if let Some(s) = bc.try_read_string()? {
                                                msg.avatar = arena.write_json_str(s)?;
                                            }
                                        } else {
                                            bc.skip_value(0)?;
                                        }
                                        match bc.peek() {
                                            Some(b',') => bc.pos += 1,
                                            Some(b'}') => break,
                                            _ => return Err(-10),
                                        }
                                    }
                                }
                            }
                        } else {
                            uc.skip_value(0)?;
                        }
                        match uc.peek() {
                            Some(b',') => uc.pos += 1,
                            Some(b'}') => break,
                            _ => return Err(-10),
                        }
                    }
                }
            }
        } else if key.eq_ascii(b"pb") {
            pb_raw = cur.try_read_string()?;
        } else if key.eq_ascii(b"uname") {
            uname_fallback = cur.try_read_string()?;
        } else if key.eq_ascii(b"msg_type") {
            msg.msg_type = cur.try_read_i32()?.unwrap_or(0);
        } else {
            cur.skip_value(0)?;
        }

        match cur.peek() {
            Some(b',') => cur.pos += 1,
            Some(b'}') => break,
            _ => return Err(-10),
        }
    }

    if msg.user_name.len == 0 {
        if let Some(pb) = pb_raw {
            let pb_b64 = if !pb.has_escape {
                pb.slice
            } else {
                pb_text_buf.clear();
                let ok = unescape_into_vec(pb.slice, pb_text_buf);
                if ok {
                    pb_text_buf.as_slice()
                } else {
                    &[]
                }
            };

            if !pb_b64.is_empty() {
                pb_buf.clear();
                if decode_base64_into(pb_b64, pb_buf) {
                    extract_pb_user_info(pb_buf, &mut msg, arena, 0)?;
                }
            }
        }
    }

    if msg.user_name.len == 0 {
        if let Some(u) = uname_fallback {
            msg.user_name = arena.write_json_str(u)?;
        }
    }

    msg.text = arena.write_interact_text(msg.user_name, msg.msg_type)?;
    let _ = arena.slice_bytes(msg.text);
    Ok(Some(msg))
}

fn unescape_into_vec(raw: &[u8], out: &mut Vec<u8>) -> bool {
    out.resize(raw.len(), 0);
    let mut w = ArenaWriter::new(out.as_mut_slice());
    if unescape_json_into(raw, &mut w).is_err() {
        out.clear();
        return false;
    }
    let used = w.pos;
    out.truncate(used);
    true
}

// ============================================================================
// Minimal Base64 + Protobuf String Extractor for INTERACT_WORD_V2
// ============================================================================

fn b64_val(b: u8) -> Option<u8> {
    match b {
        b'A'..=b'Z' => Some(b - b'A'),
        b'a'..=b'z' => Some(b - b'a' + 26),
        b'0'..=b'9' => Some(b - b'0' + 52),
        b'+' | b'-' => Some(62),
        b'/' | b'_' => Some(63),
        _ => None,
    }
}

fn decode_base64_into(src: &[u8], out: &mut Vec<u8>) -> bool {
    let mut acc = 0u32;
    let mut bits = 0u8;
    for &b in src {
        if b == b'=' {
            break;
        }
        if matches!(b, b' ' | b'\r' | b'\n' | b'\t') {
            continue;
        }
        let Some(v) = b64_val(b) else {
            return false;
        };
        acc = (acc << 6) | (v as u32);
        bits += 6;
        if bits >= 8 {
            bits -= 8;
            out.push((acc >> bits) as u8);
        }
    }
    true
}

fn try_read_pb_varint(data: &[u8], idx: &mut usize) -> Option<u64> {
    let mut val = 0u64;
    let mut shift = 0u32;
    while *idx < data.len() && shift < 64 {
        let cur = data[*idx];
        *idx += 1;
        val |= ((cur & 0x7F) as u64) << shift;
        if (cur & 0x80) == 0 {
            return Some(val);
        }
        shift += 7;
    }
    None
}

fn is_pb_readable_text(slice: &[u8]) -> Option<&str> {
    if slice.is_empty() || slice.len() > 512 {
        return None;
    }
    let mut has_printable = false;
    for &v in slice {
        if v < 0x20 && !matches!(v, 0x09 | 0x0A | 0x0D) {
            return None;
        }
        if v >= 0x20 {
            has_printable = true;
        }
    }
    if !has_printable {
        return None;
    }
    core::str::from_utf8(slice).ok()
}

fn extract_pb_user_info(
    data: &[u8],
    msg: &mut LiveParsedMessage,
    arena: &mut ArenaWriter<'_>,
    depth: usize,
) -> Result<(), i64> {
    if depth > 16 {
        return Ok(());
    }
    let mut idx = 0usize;
    while idx < data.len() {
        let Some(tag) = try_read_pb_varint(data, &mut idx) else {
            return Ok(());
        };
        let wire_type = tag & 0x7;
        match wire_type {
            0 => {
                if try_read_pb_varint(data, &mut idx).is_none() {
                    return Ok(());
                }
            }
            1 => {
                idx = idx.saturating_add(8);
            }
            2 => {
                let Some(len_u64) = try_read_pb_varint(data, &mut idx) else {
                    return Ok(());
                };
                let len = len_u64 as usize;
                if idx.checked_add(len).map_or(true, |end| end > data.len()) {
                    return Ok(());
                }
                let slice = &data[idx..idx + len];
                idx += len;
                if let Some(text) = is_pb_readable_text(slice) {
                    if slice.len() >= 4 && slice[..4].eq_ignore_ascii_case(b"http") {
                        if msg.avatar.len == 0 {
                            msg.avatar = arena.write_bytes(slice)?;
                        }
                    } else if msg.user_name.len == 0
                        && !slice.contains(&b'/')
                        && text.encode_utf16().count() <= 40
                    {
                        msg.user_name = arena.write_bytes(slice)?;
                    }
                } else {
                    extract_pb_user_info(slice, msg, arena, depth + 1)?;
                }
            }
            5 => {
                idx = idx.saturating_add(4);
            }
            _ => return Ok(()),
        }
        if idx > data.len() {
            return Ok(());
        }
    }
    Ok(())
}

// ============================================================================
// Unit Tests
// ============================================================================

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn adler32_simd_matches_scalar() {
        let data: Vec<u8> = (0..3000u32).map(|i| (i.wrapping_mul(31).wrapping_add(7) & 0xff) as u8).collect();
        for len in 0..48usize {
            assert_eq!(adler32(&data[..len]), adler32_scalar(&data[..len]), "len={len}");
        }
        assert_eq!(adler32(&data), adler32_scalar(&data));
        assert_eq!(adler32(&[]), adler32_scalar(&[]));
    }

    #[test]
    fn json_str_scan_simd_matches_scalar() {
        // 拼一段含长 ASCII、转义、引号、控制字符、全角字节的混合数据，覆盖 32 字节块边界与所有起点。
        let mut data: Vec<u8> = Vec::new();
        for i in 0..200u32 {
            data.push(b'a' + (i % 26) as u8);
            if i % 17 == 5 {
                data.push(b'\\');
                data.push(b'n');
            }
            if i == 60 {
                data.push(b'"');
            }
            if i == 80 {
                data.extend_from_slice("中文".as_bytes());
            }
            if i == 90 {
                data.push(0x00);
            }
            if i == 120 {
                data.push(0x1f);
            }
            if i == 150 {
                data.push(0xff);
            }
        }
        for len in 0..=data.len() {
            let slice = &data[..len];
            for from in 0..=len {
                let expected = find_json_str_special_scalar(slice, from);
                assert_eq!(
                    find_json_str_special(slice, from),
                    expected,
                    "dispatch len={len} from={from}"
                );
                #[cfg(target_arch = "x86_64")]
                if is_x86_feature_detected!("avx2") {
                    assert_eq!(
                        unsafe { find_json_str_special_avx2(slice, from) },
                        expected,
                        "avx2 len={len} from={from}"
                    );
                }
            }
        }
        // 走完整 read_string：转义引号不应截断字符串，控制字符应报错。
        let mut cur = JsonCursor::new(br#""abc\"def\ng"tail"#);
        let s = cur.read_string().unwrap();
        assert!(s.has_escape);
        assert_eq!(s.slice, br#"abc\"def\ng"#);
        let mut bad = JsonCursor::new(b"\"abc\x01def\"");
        assert!(bad.read_string().is_err());
        let mut unterminated = JsonCursor::new(b"\"abcdef");
        assert!(unterminated.read_string().is_err());
    }

    fn build_packet(proto_ver: u16, op: i32, body: &[u8]) -> Vec<u8> {
        let total = 16 + body.len();
        let mut pkt = Vec::with_capacity(total);
        pkt.extend_from_slice(&(total as u32).to_be_bytes());
        pkt.extend_from_slice(&16u16.to_be_bytes());
        pkt.extend_from_slice(&proto_ver.to_be_bytes());
        pkt.extend_from_slice(&op.to_be_bytes());
        pkt.extend_from_slice(&1u32.to_be_bytes());
        pkt.extend_from_slice(body);
        pkt
    }

    fn build_zlib_stored_packet(payload: &[u8]) -> Vec<u8> {
        // CMF=0x78, FLG=0x9C -> (0x78*256+0x9C)%31 == 0
        let mut z = vec![0x78, 0x9C];
        let chunks: Vec<&[u8]> = if payload.is_empty() {
            vec![&[]]
        } else {
            payload.chunks(65535).collect()
        };
        for (i, ch) in chunks.iter().enumerate() {
            let bfinal = if i + 1 == chunks.len() { 1u8 } else { 0u8 };
            z.push(bfinal); // BTYPE=00 stored
            let len = ch.len() as u16;
            z.extend_from_slice(&len.to_le_bytes());
            z.extend_from_slice(&(!len).to_le_bytes());
            z.extend_from_slice(ch);
        }
        z.extend_from_slice(&adler32(payload).to_be_bytes());
        z
    }

    fn arena_str<'a>(arena: &'a [u8], slice: LiveStrSlice) -> &'a str {
        if slice.len == 0 {
            ""
        } else {
            core::str::from_utf8(&arena[slice.offset as usize..(slice.offset + slice.len) as usize])
                .unwrap()
        }
    }

    #[test]
    fn live_abi_version_is_2() {
        assert_eq!(bili_live_abi_version(), 2);
    }

    #[test]
    fn decompress_zlib_stored_and_fixed_huffman() {
        let original = b"hello bilibili live danmaku hello bilibili live danmaku!";
        let stored_z = build_zlib_stored_packet(original);
        let mut out = Vec::new();
        decompress_zlib_into(&stored_z, &mut out).unwrap();
        assert_eq!(out, original);

        // 真实的 RFC 1950 fixed-Huffman zlib（Python/zlib 对 "DANMU_MSG_TEST_DANMU_MSG_TEST" 压缩结果）
        // 构造一条固定哈夫曼块：写 "ABCDABCD"（后 4 字节用长度4/距离4回指）
        // 简化起见用 zlib stored + 真实动态/固定压缩样本测试：
        // "{"cmd":"LIVE"}" 的标准 zlib 压缩（RFC 1950 fixed huffman，Python zlib.compress(b'{"cmd":"LIVE"}')）
        let fixed_z: [u8; 22] = [
            0x78, 0x9c, 0xab, 0x56, 0x4a, 0xce, 0x4d, 0x51, 0xb2, 0x52, 0xf2, 0xf1, 0x0c, 0x73,
            0x55, 0xaa, 0x05, 0x00, 0x1f, 0xca, 0x04, 0x1f,
        ];
        out.clear();
        decompress_zlib_into(&fixed_z, &mut out).unwrap();
        assert_eq!(out, br#"{"cmd":"LIVE"}"#);
    }

    #[test]
    fn decompress_zlib_dynamic_huffman_and_errors() {
        let dyn_z: [u8; 522] = [
            0x78,0xda,0x2d,0xd2,0x7d,0x97,0xd9,0x40,0x14,0x6,0xf0,0xaf,0x92,0x73,0x82,0x24,
            0x1b,0xa2,0x11,0x2d,0x25,0x61,0x93,0xc5,0x76,0xbd,0xc6,0x5b,0x11,0xaa,0x69,0x25,
            0x93,0xd8,0x22,0xa1,0x24,0x28,0x3e,0x7b,0x9f,0x39,0xed,0xef,0x1f,0x4c,0x46,0xe6,
            0xde,0xe7,0xce,0x9e,0x65,0xd9,0x6a,0x55,0x8e,0x7e,0x41,0x42,0x14,0x35,0xcf,0xfb,
            0x3,0x2a,0x60,0x81,0x61,0x2e,0xd0,0x6a,0xb5,0x14,0xa5,0x25,0x42,0x3a,0x9d,0x6e,
            0xb7,0xdb,0x49,0x70,0x4c,0x42,0x48,0x18,0x86,0xeb,0xf5,0x35,0x99,0xac,0x6b,0xa6,
            0x69,0x5a,0x96,0x95,0xcf,0xe7,0x3b,0x9d,0xd3,0xe9,0x74,0xd9,0x6e,0x1d,0x7,0x3f,
            0xf2,0x58,0xde,0xef,0xe3,0x38,0xe6,0xb8,0x44,0x22,0x31,0x1c,0xe,0x79,0xde,0xf7,
            0xfd,0x32,0xc,0x20,0x97,0xcb,0xc9,0xb2,0xe7,0x79,0xef,0xff,0x75,0xbb,0x32,0x88,
            0x92,0x14,0x86,0xf8,0x4b,0xbc,0xe9,0xc3,0x6,0x56,0xab,0x15,0xa1,0xb,0x87,0xc3,
            0x41,0x92,0xa4,0xc9,0xc4,0xba,0xdd,0x6e,0xb6,0x6d,0xe3,0xf0,0xfd,0x5e,0x51,0x94,
            0x3c,0xb6,0x2c,0xf1,0xe0,0xf5,0x95,0xe3,0xfc,0x27,0xe0,0xf9,0xf,0x40,0x88,0xe,
            0xe5,0x32,0x9a,0xc1,0xc1,0x53,0xc8,0x66,0xd5,0x16,0xed,0x92,0xb9,0x6a,0xa8,0x46,
            0x10,0x5e,0xa0,0x5c,0xc6,0xcb,0x6e,0x55,0x18,0x8d,0xd2,0x47,0xe8,0xc0,0x8,0xee,
            0x11,0x7,0xf7,0xfb,0x3d,0x93,0x29,0x16,0x1d,0xa0,0xb5,0x15,0xa,0x85,0xf9,0x5c,
            0x0,0x92,0x12,0xc5,0x8f,0xb0,0x4,0xda,0xe,0xc7,0x99,0x28,0x16,0x9,0x7c,0x5,
            0x45,0xa9,0xd7,0xb9,0x2f,0x29,0xb0,0x6d,0xae,0xb0,0x89,0xa2,0xa1,0xef,0xbf,0x7,
            0xe3,0xf1,0x58,0xd7,0x91,0x4d,0xa5,0x52,0x19,0xc,0xf0,0x89,0xcd,0x82,0x25,0x8,
            0x68,0x4,0xc5,0xf2,0x7c,0xaf,0xd7,0xa3,0x81,0xb9,0xae,0xbb,0xc3,0xc3,0x23,0xe,
            0x93,0x8,0x31,0xc,0x63,0xbb,0x45,0x3,0xa5,0x52,0x9,0xfb,0xec,0x67,0x3a,0x82,
            0x17,0x86,0x61,0xf0,0xf,0xba,0x19,0x13,0x20,0x9e,0x74,0x3e,0xbb,0xbd,0xde,0x64,
            0x82,0x99,0x74,0x3b,0x9d,0x38,0x3e,0xd1,0xe,0x82,0xa0,0x52,0xf9,0x4,0x2c,0xfb,
            0x78,0x3c,0x46,0x23,0xc3,0xb8,0x98,0x8b,0xc5,0x67,0xc0,0xf4,0x34,0x8d,0x65,0x91,
            0x8,0xed,0x1e,0x89,0x1e,0xa2,0x28,0x62,0x75,0x1d,0xf1,0x27,0x68,0xd6,0x78,0x3e,
            0xe9,0xf7,0x9f,0xaf,0xc0,0x30,0x5d,0xe0,0x79,0x3e,0x8,0x82,0xe3,0xbf,0xc8,0x51,
            0xd9,0xe9,0xd,0x70,0x27,0x8,0x29,0x2,0x5d,0x88,0xa2,0xdd,0x6e,0x37,0x6c,0x34,
            0x1a,0xa8,0xb2,0x84,0xf7,0xcc,0x61,0x3a,0xfd,0x1,0x8f,0xc7,0xb1,0x56,0xab,0x89,
            0x22,0x8e,0x50,0xd5,0x5c,0x32,0xb9,0x40,0xcf,0x56,0x18,0xd2,0xfb,0xf5,0x1d,0xaa,
            0xd5,0xdf,0x19,0x50,0x55,0x7a,0xc7,0x52,0xa9,0x2c,0xd0,0x90,0xf1,0x4a,0x3a,0x2d,
            0xda,0x1c,0x6d,0x72,0x36,0x9b,0x61,0x3a,0x3f,0x21,0xc,0x69,0xcd,0x48,0x1f,0x11,
            0x36,0x9b,0x4d,0x57,0x96,0x35,0x38,0x9f,0xaf,0x57,0x14,0xc9,0x63,0x66,0x8,0xcf,
            0x1d,0xd3,0x2a,0xfa,0x6b,0xf8,0x86,0x1c,0xe8,0x15,0x72,0x9c,0xe5,0x12,0x41,0x1a,
            0x4b,0x7c,0xa7,0xf5,0xfe,0x5,0xe4,0x80,0xec,0x5,
        ];
        let mut out = Vec::new();
        decompress_zlib_into(&dyn_z, &mut out).unwrap();
        assert_eq!(out.len(), 753);
        assert_eq!(&out[..16], &[113, 35, 35, 35, 63, 63, 49, 118, 107, 107, 107, 107, 36, 43, 43, 61]);

        out.clear();
        assert_eq!(decompress_zlib_into(&[0x78, 0x9c, 0x00], &mut out), Err(ERR_DECOMPRESS));
        assert_eq!(decompress_zlib_into(&[0x00, 0x00, 0x00, 0x00, 0x00, 0x00], &mut out), Err(ERR_DECOMPRESS));
    }

    #[test]
    fn json_unescape_handles_surrogates_and_escapes() {
        let json = br#"{"cmd":"DANMU_MSG:4:0:2","info":[[0,1,2,3,4,5,6,7,8,9,10,11,{"emoticon_unique":"u_1","url":"\/\/i0.hdslb.com\/bfs\/emote\/a.png"},13,14,{"user":{"base":{"face":"https:\/\/i0.hdslb.com\/face.jpg"}}}],"hi \u4f60\u597d \ud83d\ude00 \"quote\" \\slash",[100,"Bob\\1"],[12,"\u7c89\u4e1d\u724c"],[28]]}"#;
        let pkt = build_packet(0, OP_MESSAGE, json);

        let mut msgs = [LiveParsedMessage::default(); 4];
        let mut arena = [0u8; 4096];
        let mut used = 0usize;
        let count = unsafe {
            bili_live_parse_batch(
                pkt.as_ptr(),
                pkt.len(),
                msgs.as_mut_ptr(),
                msgs.len(),
                arena.as_mut_ptr(),
                arena.len(),
                &mut used,
            )
        };
        assert_eq!(count, 1);
        let m = msgs[0];
        assert_eq!(m.kind, LIVE_KIND_DANMAKU);
        assert_eq!(m.user_level, 28);
        assert_eq!(m.medal_level, 12);
        assert_eq!(arena_str(&arena, m.command), "DANMU_MSG");
        assert_eq!(arena_str(&arena, m.text), "hi 你好 😀 \"quote\" \\slash");
        assert_eq!(arena_str(&arena, m.user_name), "Bob\\1");
        assert_eq!(arena_str(&arena, m.medal_name), "粉丝牌");
        assert_eq!(arena_str(&arena, m.avatar), "https://i0.hdslb.com/face.jpg");
        assert_eq!(
            arena_str(&arena, m.emote_url),
            "https://i0.hdslb.com/bfs/emote/a.png"
        );
    }

    #[test]
    fn parse_batch_gift_superchat_guard_interact_and_zlib() {
        let gift = r#"{"cmd":"SEND_GIFT","data":{"uname":"Alice","giftName":"小花花","num":3,"price":100,"coin_type":"gold","face":"https://a.jpg","medal_info":{"medal_level":9,"medal_name":"花牌"}}}"#.as_bytes();
        let sc = r##"{"cmd":"SUPER_CHAT_MESSAGE_JPN","data":{"message":"加油!","price":50,"background_color":"#EDF5FF","user_info":{"uname":"Ken","face":"https://k.jpg"},"medal_info":{"medal_level":20,"medal_name":"舰牌"}}}"##.as_bytes();
        let guard = r#"{"cmd":"GUARD_BUY","data":{"uname":"GuardUser","gift_name":"舰长","num":1,"price":198000,"guard_level":3}}"#.as_bytes();
        // INTERACT_WORD_V2 with protobuf base64: field 2 = "ProtoUser" (0x12 0x09 "ProtoUser")
        let interact = br#"{"cmd":"INTERACT_WORD_V2","data":{"msg_type":2,"pb":"EglQcm90b1VzZXI="}}"#;

        let mut inner = Vec::new();
        inner.extend_from_slice(&build_packet(0, OP_MESSAGE, gift));
        inner.extend_from_slice(&build_packet(0, OP_MESSAGE, sc));
        inner.extend_from_slice(&build_packet(0, OP_MESSAGE, guard));
        inner.extend_from_slice(&build_packet(0, OP_MESSAGE, interact));

        let mut outer = build_packet(1, OP_AUTH_REPLY, br#"{"code":0}"#);
        let compressed = build_zlib_stored_packet(&inner);
        outer.extend_from_slice(&build_packet(2, OP_MESSAGE, &compressed));

        let mut msgs = [LiveParsedMessage::default(); 8];
        let mut arena = [0u8; 4096];
        let mut used = 0usize;
        let count = unsafe {
            bili_live_parse_batch(
                outer.as_ptr(),
                outer.len(),
                msgs.as_mut_ptr(),
                msgs.len(),
                arena.as_mut_ptr(),
                arena.len(),
                &mut used,
            )
        };

        assert_eq!(count, 5);
        assert_eq!(msgs[0].kind, LIVE_KIND_AUTH_REPLY);
        assert_eq!(msgs[0].op, OP_AUTH_REPLY);

        assert_eq!(msgs[1].kind, LIVE_KIND_GIFT);
        assert_eq!(arena_str(&arena, msgs[1].user_name), "Alice");
        assert_eq!(arena_str(&arena, msgs[1].gift_name), "小花花");
        assert_eq!(msgs[1].gift_count, 3);
        assert_eq!(msgs[1].gift_price, 100);
        assert_eq!(arena_str(&arena, msgs[1].coin_type), "gold");
        assert_eq!(msgs[1].medal_level, 9);
        assert_eq!(arena_str(&arena, msgs[1].medal_name), "花牌");

        assert_eq!(msgs[2].kind, LIVE_KIND_SUPER_CHAT);
        assert_eq!(arena_str(&arena, msgs[2].command), "SUPER_CHAT_MESSAGE");
        assert_eq!(arena_str(&arena, msgs[2].text), "加油!");
        assert_eq!(msgs[2].gift_price, 50);
        assert_eq!(arena_str(&arena, msgs[2].bg_color), "#EDF5FF");
        assert_eq!(arena_str(&arena, msgs[2].user_name), "Ken");

        assert_eq!(msgs[3].kind, LIVE_KIND_GUARD);
        assert_eq!(arena_str(&arena, msgs[3].gift_name), "舰长");
        assert_eq!(msgs[3].guard_level, 3);
        assert_eq!(msgs[3].gift_price, 198000);

        assert_eq!(msgs[4].kind, LIVE_KIND_ENTER);
        assert_eq!(arena_str(&arena, msgs[4].user_name), "ProtoUser");
        assert_eq!(arena_str(&arena, msgs[4].text), "ProtoUser 关注了主播");
    }

    #[test]
    fn capacity_and_null_errors_reported() {
        let mut used = 0usize;
        let rc = unsafe {
            bili_live_parse_batch(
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

        let pkt = build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#);
        let mut msgs = [LiveParsedMessage::default(); 0];
        let mut arena = [0u8; 64];
        let rc2 = unsafe {
            bili_live_parse_batch(
                pkt.as_ptr(),
                pkt.len(),
                msgs.as_mut_ptr(),
                0,
                arena.as_mut_ptr(),
                arena.len(),
                &mut used,
            )
        };
        assert_eq!(rc2, ERR_CAPACITY);

        let mut msgs1 = [LiveParsedMessage::default(); 1];
        let mut tiny_arena = [0u8; 2];
        let rc3 = unsafe {
            bili_live_parse_batch(
                pkt.as_ptr(),
                pkt.len(),
                msgs1.as_mut_ptr(),
                1,
                tiny_arena.as_mut_ptr(),
                tiny_arena.len(),
                &mut used,
            )
        };
        assert_eq!(rc3, ERR_CAPACITY);
    }

    #[test]
    fn parse_single_json_and_nested_zlib_and_proto3_and_malformed() {
        // 1. bili_live_parse_json
        let json = r#"{"cmd":"ROOM_CHANGE","data":{"title":"新标题"}}"#.as_bytes();
        let mut msg = LiveParsedMessage::default();
        let mut arena = [0u8; 512];
        let mut used = 0usize;
        let rc = unsafe {
            bili_live_parse_json(
                json.as_ptr(),
                json.len(),
                &mut msg,
                arena.as_mut_ptr(),
                arena.len(),
                &mut used,
            )
        };
        assert_eq!(rc, 1);
        assert_eq!(msg.kind, LIVE_KIND_SYSTEM);
        assert_eq!(arena_str(&arena, msg.command), "ROOM_CHANGE");
        assert_eq!(arena_str(&arena, msg.text), "新标题");

        // 2. 2-level nested zlib + malformed JSON skipped without dropping valid neighbor
        let bad_json = b"{not valid json";
        let good_json = br#"{"cmd":"LIVE"}"#;
        let mut inner1 = Vec::new();
        inner1.extend_from_slice(&build_packet(0, OP_MESSAGE, bad_json));
        inner1.extend_from_slice(&build_packet(0, OP_MESSAGE, good_json));
        let z1 = build_zlib_stored_packet(&inner1);
        let outer_inner = build_packet(2, OP_MESSAGE, &z1);
        let z2 = build_zlib_stored_packet(&outer_inner);
        let outer = build_packet(2, OP_MESSAGE, &z2);

        let mut msgs = [LiveParsedMessage::default(); 4];
        let count = unsafe {
            bili_live_parse_batch(
                outer.as_ptr(),
                outer.len(),
                msgs.as_mut_ptr(),
                msgs.len(),
                arena.as_mut_ptr(),
                arena.len(),
                &mut used,
            )
        };
        assert_eq!(count, 1);
        assert_eq!(arena_str(&arena, msgs[0].command), "LIVE");

        // 3. protover=3 returns ERR_UNSUPPORTED_PROTO
        let brotli_pkt = build_packet(3, OP_MESSAGE, b"fake_brotli");
        let rc_br = unsafe {
            bili_live_parse_batch(
                brotli_pkt.as_ptr(),
                brotli_pkt.len(),
                msgs.as_mut_ptr(),
                msgs.len(),
                arena.as_mut_ptr(),
                arena.len(),
                &mut used,
            )
        };
        assert_eq!(rc_br, ERR_UNSUPPORTED_PROTO);
    }

    fn parse_into(
        pkt: &[u8],
        msgs: &mut [LiveParsedMessage],
        arena: &mut [u8],
        used: &mut usize,
    ) -> i64 {
        unsafe {
            bili_live_parse_batch(
                pkt.as_ptr(),
                pkt.len(),
                msgs.as_mut_ptr(),
                msgs.len(),
                arena.as_mut_ptr(),
                arena.len(),
                used,
            )
        }
    }

    fn build_packet_ex(proto_ver: u16, op: i32, body: &[u8], header_len: usize, seq: u32) -> Vec<u8> {
        assert!(header_len >= 16);
        let total = header_len + body.len();
        let mut pkt = Vec::with_capacity(total);
        pkt.extend_from_slice(&(total as u32).to_be_bytes());
        pkt.extend_from_slice(&(header_len as u16).to_be_bytes());
        pkt.extend_from_slice(&proto_ver.to_be_bytes());
        pkt.extend_from_slice(&op.to_be_bytes());
        pkt.extend_from_slice(&seq.to_be_bytes());
        pkt.resize(header_len, 0);
        pkt.extend_from_slice(body);
        pkt
    }

    fn danmaku_json(text: &str, user: &str) -> Vec<u8> {
        format!(
            r#"{{"cmd":"DANMU_MSG","info":[[0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,{{}}],"{text}",[1,"{user}"],[1,"牌"],[28]]}}"#
        )
        .into_bytes()
    }

    #[test]
    fn heartbeat_reply_op3_is_extracted_with_popularity() {
        let mut msgs = [LiveParsedMessage::default(); 4];
        let mut arena = [0u8; 1024];
        let mut used = 0usize;

        // 单帧 op=3：4 字节大端人气值。
        let hb = build_packet(0, OP_HEARTBEAT_REPLY, &123456u32.to_be_bytes());
        let count = parse_into(&hb, &mut msgs, &mut arena, &mut used);
        assert_eq!(count, 1);
        assert_eq!(msgs[0].kind, LIVE_KIND_HEARTBEAT_REPLY);
        assert_eq!(msgs[0].op, OP_HEARTBEAT_REPLY);
        assert_eq!(msgs[0].popularity, 123456);
        assert_eq!(used, 0);

        // 同包内混合 op=3 / op=8 / op=5，顺序与字段各自正确。
        let mut mixed = Vec::new();
        mixed.extend_from_slice(&build_packet(0, OP_HEARTBEAT_REPLY, &8888u32.to_be_bytes()));
        mixed.extend_from_slice(&build_packet(0, OP_AUTH_REPLY, br#"{"code":0}"#));
        mixed.extend_from_slice(&build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#));
        let count = parse_into(&mixed, &mut msgs, &mut arena, &mut used);
        assert_eq!(count, 3);
        assert_eq!(msgs[0].kind, LIVE_KIND_HEARTBEAT_REPLY);
        assert_eq!(msgs[0].popularity, 8888);
        assert_eq!(msgs[1].kind, LIVE_KIND_AUTH_REPLY);
        assert_eq!(msgs[2].kind, LIVE_KIND_SYSTEM);
        assert_eq!(arena_str(&arena, msgs[2].command), "LIVE");

        // body 不足 4 字节：跳过，不产出消息，也不影响后面的帧。
        let mut short = build_packet(0, OP_HEARTBEAT_REPLY, &[0x01, 0x02]);
        short.extend_from_slice(&build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#));
        let count = parse_into(&short, &mut msgs, &mut arena, &mut used);
        assert_eq!(count, 1);
        assert_eq!(msgs[0].kind, LIVE_KIND_SYSTEM);

        // 只有 op=3 且消息区容量为 0：报容量不足，而不是静默丢掉。
        let mut none: [LiveParsedMessage; 0] = [];
        let rc = parse_into(&hb, &mut none, &mut arena, &mut used);
        assert_eq!(rc, ERR_CAPACITY);
    }

    #[test]
    fn nested_zlib_multi_packet_preserves_order_and_supports_extended_header() {
        let mut msgs = [LiveParsedMessage::default(); 8];
        let mut arena = [0u8; 4096];
        let mut used = 0usize;

        // 外层：[A] + [zlib(B + [zlib(C, D)])] + [E]
        let z_inner = build_zlib_stored_packet(&{
            let mut v = Vec::new();
            v.extend_from_slice(&build_packet(0, OP_MESSAGE, &danmaku_json("C", "uC")));
            v.extend_from_slice(&build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#));
            v
        });
        let second = {
            // 扩展头（headerLen=20，seq=42）的 protover=2 帧，body 前有 4 字节额外头。
            let inner = build_packet(0, OP_MESSAGE, &danmaku_json("B", "uB"));
            let mut body = inner;
            body.extend_from_slice(&build_packet(2, OP_MESSAGE, &z_inner));
            build_packet_ex(2, OP_MESSAGE, &build_zlib_stored_packet(&body), 20, 42)
        };
        let mut outer = Vec::new();
        outer.extend_from_slice(&build_packet(0, OP_MESSAGE, &danmaku_json("A", "uA")));
        outer.extend_from_slice(&second);
        outer.extend_from_slice(&build_packet(0, OP_MESSAGE, br#"{"cmd":"PREPARING"}"#));

        let count = parse_into(&outer, &mut msgs, &mut arena, &mut used);
        assert_eq!(count, 5, "A/B/C/D/E 全部展开");
        assert_eq!(arena_str(&arena, msgs[0].text), "A");
        assert_eq!(arena_str(&arena, msgs[1].text), "B");
        assert_eq!(arena_str(&arena, msgs[2].text), "C");
        assert_eq!(arena_str(&arena, msgs[3].command), "LIVE");
        assert_eq!(arena_str(&arena, msgs[4].command), "PREPARING");
    }

    #[test]
    fn malformed_frames_and_unknown_commands_are_skipped_safely() {
        let mut msgs = [LiveParsedMessage::default(); 4];
        let mut arena = [0u8; 2048];
        let mut used = 0usize;

        // 未知命令 / 空 body 的 op=5 不产出消息。
        let mut ignored = Vec::new();
        ignored.extend_from_slice(&build_packet(0, OP_MESSAGE, br#"{"cmd":"SOMETHING_ELSE"}"#));
        ignored.extend_from_slice(&build_packet(0, OP_MESSAGE, b""));
        assert_eq!(parse_into(&ignored, &mut msgs, &mut arena, &mut used), 0);

        // 合法帧 + 末尾残帧（不足 16 字节头）+ 坏头（headerLen < 16）都不应丢前面的结果。
        let mut trailing = build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#);
        trailing.extend_from_slice(&[0u8; 4]);
        let count = parse_into(&trailing, &mut msgs, &mut arena, &mut used);
        assert_eq!(count, 1);

        let mut bad_header = build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#);
        // 覆盖第二帧的 headerLen 为 8（非法）。
        let second = {
            let mut p = build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#);
            p[4] = 0;
            p[5] = 8;
            p
        };
        bad_header.extend_from_slice(&second);
        assert_eq!(parse_into(&bad_header, &mut msgs, &mut arena, &mut used), 1);

        // packetLen 声称超过缓冲区：截断，不越界。
        let mut oversized = build_packet(0, OP_MESSAGE, br#"{"cmd":"LIVE"}"#);
        oversized.extend_from_slice(&[0, 0, 1, 0, 0, 16, 0, 0, 0, 0, 0, 5, 0, 0, 0, 1, b'{', b'}']);
        assert_eq!(parse_into(&oversized, &mut msgs, &mut arena, &mut used), 1);
    }
}
