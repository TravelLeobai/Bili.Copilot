//! DASH / playurl JSON 解析模块（零外部 crate，手写 JSON 解析）。
//!
//! 目标：把 B 站 playurl（含画质解锁服务器回传的 JSON）里的 `dash.video[]` /
//! `dash.audio[]` 每个表示（Representation）解析成定长结构，供托管侧优先使用；
//! 任一环节失败（非法 JSON / 找不到 dash / 缓冲区不够 / panic）都只回负错误码，
//! 托管侧退回原来的 System.Text.Json 实现。
//!
//! 兼容的层次形状与托管侧 `QualityUnlockService.ParseDash` 一致：
//! 依次下钻 `data` → `result` → `video_info`，再读 `dash`。
//!
//! 每个 `dash.video[]` / `dash.audio[]` 元素既可以直接是一个 Representation，
//! 也可以是一个 AdaptationSet（带 `representation[]` 子数组，子项缺字段时从父级继承）。
//!
//! 跨边界布局：
//! - 输出 `DashRepresentation[]`（`#[repr(C)]` 定长，176 字节）；
//! - 所有字符串写进调用方给的单一 UTF-8 Arena，结构里只存 `(offset, len)`；
//! - 返回 >= 0 是写出的表示条数，负数是错误码。

use core::slice;

use crate::{guard, ERR_NULL};

/// JSON 语法非法 / 深度或节点数超限 / 字符串编码非法。
pub const ERR_FORMAT: i64 = -5;
/// JSON 合法但没有 `dash` 对象。
pub const ERR_NOT_FOUND: i64 = -6;
/// 输出数组或 Arena 容量不够（调用方扩容后重试）。
pub const ERR_CAPACITY: i64 = -2;

/// 视频表示。
pub const DASH_KIND_VIDEO: i32 = 0;
/// 音频表示。
pub const DASH_KIND_AUDIO: i32 = 1;

pub const DASH_FLAG_HAS_BASE_URL: u32 = 1 << 0;
pub const DASH_FLAG_HAS_BACKUP_URL: u32 = 1 << 1;
pub const DASH_FLAG_HAS_SEGMENT_BASE: u32 = 1 << 2;
pub const DASH_FLAG_HAS_SEGMENT_LIST: u32 = 1 << 3;
pub const DASH_FLAG_HAS_SEGMENT_TEMPLATE: u32 = 1 << 4;
pub const DASH_FLAG_HAS_INIT_RANGE: u32 = 1 << 5;
pub const DASH_FLAG_HAS_INDEX_RANGE: u32 = 1 << 6;

const MAX_DEPTH: usize = 64;
const MAX_NODES: usize = 200_000;

/// Arena 内 UTF-8 字符串的位置。空串用 `(0, 0)` 表示。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct DashStr {
    pub offset: u32,
    pub len: u32,
}

const _: () = assert!(core::mem::size_of::<DashStr>() == 8);
const _: () = assert!(core::mem::align_of::<DashStr>() == 4);

/// 单个 DASH 表示（Representation）的解析结果，与托管侧 `DashRepresentationNative` 逐字段对应。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct DashRepresentation {
    /// `DASH_KIND_VIDEO` / `DASH_KIND_AUDIO`。
    pub kind: i32,
    /// `DASH_FLAG_*` 位组合。
    pub flags: u32,
    /// 表示 id（B 站视频里即 qn）；缺失为 0。
    pub id: i64,
    /// 标称带宽（bps）。
    pub bandwidth: i64,
    pub width: i32,
    pub height: i32,
    /// SegmentBase@timescale。
    pub segment_base_timescale: u32,
    /// SegmentTemplate@timescale。
    pub segment_template_timescale: u32,
    /// SegmentTemplate@duration。
    pub segment_template_duration: i64,
    /// SegmentTemplate@startNumber。
    pub segment_template_start_number: i64,
    /// SegmentTemplate@presentationTimeOffset。
    pub segment_template_presentation_time_offset: i64,
    /// SegmentList@timescale。
    pub segment_list_timescale: u32,
    /// SegmentList@duration。
    pub segment_list_duration: i64,
    /// SegmentBase@presentationTimeOffset。
    pub presentation_time_offset: i64,
    /// SegmentList 中 SegmentURL 的条数。
    pub segment_list_count: i32,
    pub codecs: DashStr,
    pub mime_type: DashStr,
    pub base_url: DashStr,
    /// backupUrl 数组里的第一条（或 backupUrl 为字符串时的本身）。
    pub backup_url: DashStr,
    /// SegmentBase/Initialization（字符串区间如 "0-974" 或对象的 range）。
    pub init_range: DashStr,
    /// SegmentBase@indexRange。
    pub index_range: DashStr,
    /// SegmentTemplate@initialization。
    pub template_initialization: DashStr,
    /// SegmentTemplate@media。
    pub template_media: DashStr,
    /// SegmentList/Initialization（字符串区间或对象的 range）。
    pub list_initialization: DashStr,
    /// SegmentList 第一条 SegmentURL@media。
    pub list_media: DashStr,
}

const _: () = assert!(core::mem::size_of::<DashRepresentation>() == 176);
const _: () = assert!(core::mem::align_of::<DashRepresentation>() == 8);

/// DASH 解析 ABI 版本；托管侧启动时核对，不一致就退回 C# 实现。
#[no_mangle]
pub extern "C" fn bili_dash_abi_version() -> u32 {
    1
}

// ───────────────────────────── JSON DOM ─────────────────────────────

#[allow(dead_code)]
enum Value<'a> {
    Null,
    Bool(bool),
    Number(&'a str),
    Str(String),
    Array(Vec<Value<'a>>),
    Object(Vec<(String, Value<'a>)>),
}

impl<'a> Value<'a> {
    fn get(&self, key: &str) -> Option<&Value<'a>> {
        match self {
            Value::Object(entries) => entries.iter().find(|(k, _)| k == key).map(|(_, v)| v),
            _ => None,
        }
    }

    fn get_any(&self, keys: &[&str]) -> Option<&Value<'a>> {
        keys.iter().find_map(|k| self.get(k))
    }

    fn as_str(&self) -> Option<&str> {
        match self {
            Value::Str(s) => Some(s.as_str()),
            _ => None,
        }
    }

    fn as_array(&self) -> Option<&[Value<'a>]> {
        match self {
            Value::Array(items) => Some(items.as_slice()),
            _ => None,
        }
    }

    fn as_i64(&self) -> Option<i64> {
        match self {
            Value::Number(raw) => raw
                .parse::<i64>()
                .ok()
                .or_else(|| {
                    raw.parse::<f64>().ok().and_then(|f| {
                        if f.is_finite() && f >= i64::MIN as f64 && f <= i64::MAX as f64 {
                            Some(f as i64)
                        } else {
                            None
                        }
                    })
                }),
            // 少数接口会把 id 写成字符串，容错解析；纯数字串与数值行为一致。
            Value::Str(s) => s.trim().parse::<i64>().ok(),
            _ => None,
        }
    }
}

struct Parser<'a> {
    bytes: &'a [u8],
    pos: usize,
    nodes: usize,
}

impl<'a> Parser<'a> {
    fn parse(bytes: &'a [u8]) -> Result<Value<'a>, i64> {
        // 只接受合法 UTF-8：之后按字节切分字符串时无需再做字符边界检查。
        if core::str::from_utf8(bytes).is_err() {
            return Err(ERR_FORMAT);
        }
        let mut parser = Self {
            bytes,
            pos: 0,
            nodes: 0,
        };
        if parser.bytes.starts_with(&[0xEF, 0xBB, 0xBF]) {
            parser.pos = 3;
        }
        let value = parser.parse_value(0)?;
        parser.skip_ws();
        if parser.pos != parser.bytes.len() {
            return Err(ERR_FORMAT);
        }
        Ok(value)
    }

    fn skip_ws(&mut self) {
        while let Some(&b) = self.bytes.get(self.pos) {
            if matches!(b, b' ' | b'\t' | b'\n' | b'\r') {
                self.pos += 1;
            } else {
                break;
            }
        }
    }

    fn peek(&self) -> Result<u8, i64> {
        self.bytes.get(self.pos).copied().ok_or(ERR_FORMAT)
    }

    fn parse_value(&mut self, depth: usize) -> Result<Value<'a>, i64> {
        if depth > MAX_DEPTH {
            return Err(ERR_FORMAT);
        }
        self.nodes += 1;
        if self.nodes > MAX_NODES {
            return Err(ERR_FORMAT);
        }
        self.skip_ws();
        match self.peek()? {
            b'{' => self.parse_object(depth),
            b'[' => self.parse_array(depth),
            b'"' => self.parse_string().map(Value::Str),
            b't' => {
                self.expect_literal(b"true")?;
                Ok(Value::Bool(true))
            }
            b'f' => {
                self.expect_literal(b"false")?;
                Ok(Value::Bool(false))
            }
            b'n' => {
                self.expect_literal(b"null")?;
                Ok(Value::Null)
            }
            b'-' | b'0'..=b'9' => self.parse_number(),
            _ => Err(ERR_FORMAT),
        }
    }

    fn expect_literal(&mut self, literal: &[u8]) -> Result<(), i64> {
        if self.bytes[self.pos..].starts_with(literal) {
            self.pos += literal.len();
            Ok(())
        } else {
            Err(ERR_FORMAT)
        }
    }

    fn parse_number(&mut self) -> Result<Value<'a>, i64> {
        let start = self.pos;
        if self.peek()? == b'-' {
            self.pos += 1;
        }
        let digits_start = self.pos;
        while let Some(&b) = self.bytes.get(self.pos) {
            if b.is_ascii_digit() {
                self.pos += 1;
            } else {
                break;
            }
        }
        if self.pos == digits_start {
            return Err(ERR_FORMAT);
        }
        // 小数部分
        if self.bytes.get(self.pos) == Some(&b'.') {
            self.pos += 1;
            let frac_start = self.pos;
            while let Some(&b) = self.bytes.get(self.pos) {
                if b.is_ascii_digit() {
                    self.pos += 1;
                } else {
                    break;
                }
            }
            if self.pos == frac_start {
                return Err(ERR_FORMAT);
            }
        }
        // 指数部分
        if matches!(self.bytes.get(self.pos), Some(b'e' | b'E')) {
            self.pos += 1;
            if matches!(self.bytes.get(self.pos), Some(b'+' | b'-')) {
                self.pos += 1;
            }
            let exp_start = self.pos;
            while let Some(&b) = self.bytes.get(self.pos) {
                if b.is_ascii_digit() {
                    self.pos += 1;
                } else {
                    break;
                }
            }
            if self.pos == exp_start {
                return Err(ERR_FORMAT);
            }
        }
        let raw = core::str::from_utf8(&self.bytes[start..self.pos]).map_err(|_| ERR_FORMAT)?;
        Ok(Value::Number(raw))
    }

    fn parse_string(&mut self) -> Result<String, i64> {
        // 当前字节是 '"'
        self.pos += 1;
        let mut out: Vec<u8> = Vec::new();
        loop {
            let b = self.peek()?;
            match b {
                b'"' => {
                    self.pos += 1;
                    return String::from_utf8(out).map_err(|_| ERR_FORMAT);
                }
                b'\\' => {
                    self.pos += 1;
                    let esc = self.peek()?;
                    self.pos += 1;
                    match esc {
                        b'"' => out.push(b'"'),
                        b'\\' => out.push(b'\\'),
                        b'/' => out.push(b'/'),
                        b'b' => out.push(0x08),
                        b'f' => out.push(0x0C),
                        b'n' => out.push(b'\n'),
                        b'r' => out.push(b'\r'),
                        b't' => out.push(b'\t'),
                        b'u' => {
                            let unit = self.parse_hex4()?;
                            let code = if (0xD800..=0xDBFF).contains(&unit) {
                                // 代理对：后面必须是 \uXXXX 低位代理
                                if self.bytes.get(self.pos) != Some(&b'\\')
                                    || self.bytes.get(self.pos + 1) != Some(&b'u')
                                {
                                    return Err(ERR_FORMAT);
                                }
                                self.pos += 2;
                                let low = self.parse_hex4()?;
                                if !(0xDC00..=0xDFFF).contains(&low) {
                                    return Err(ERR_FORMAT);
                                }
                                0x10000
                                    + (((unit as u32 - 0xD800) << 10) | (low as u32 - 0xDC00))
                            } else if (0xDC00..=0xDFFF).contains(&unit) {
                                return Err(ERR_FORMAT);
                            } else {
                                unit as u32
                            };
                            let ch = char::from_u32(code).ok_or(ERR_FORMAT)?;
                            let mut buf = [0u8; 4];
                            out.extend_from_slice(ch.encode_utf8(&mut buf).as_bytes());
                        }
                        _ => return Err(ERR_FORMAT),
                    }
                }
                0x00..=0x1F => return Err(ERR_FORMAT),
                _ => {
                    out.push(b);
                    self.pos += 1;
                }
            }
        }
    }

    fn parse_hex4(&mut self) -> Result<u16, i64> {
        if self.pos + 4 > self.bytes.len() {
            return Err(ERR_FORMAT);
        }
        let mut value: u16 = 0;
        for i in 0..4 {
            let b = self.bytes[self.pos + i];
            let digit = match b {
                b'0'..=b'9' => (b - b'0') as u16,
                b'a'..=b'f' => (b - b'a' + 10) as u16,
                b'A'..=b'F' => (b - b'A' + 10) as u16,
                _ => return Err(ERR_FORMAT),
            };
            value = (value << 4) | digit;
        }
        self.pos += 4;
        Ok(value)
    }

    fn parse_object(&mut self, depth: usize) -> Result<Value<'a>, i64> {
        self.pos += 1; // '{'
        let mut entries = Vec::new();
        self.skip_ws();
        if self.peek()? == b'}' {
            self.pos += 1;
            return Ok(Value::Object(entries));
        }
        loop {
            self.skip_ws();
            if self.peek()? != b'"' {
                return Err(ERR_FORMAT);
            }
            let key = self.parse_string()?;
            self.skip_ws();
            if self.peek()? != b':' {
                return Err(ERR_FORMAT);
            }
            self.pos += 1;
            let value = self.parse_value(depth + 1)?;
            entries.push((key, value));
            self.skip_ws();
            match self.peek()? {
                b',' => {
                    self.pos += 1;
                }
                b'}' => {
                    self.pos += 1;
                    return Ok(Value::Object(entries));
                }
                _ => return Err(ERR_FORMAT),
            }
        }
    }

    fn parse_array(&mut self, depth: usize) -> Result<Value<'a>, i64> {
        self.pos += 1; // '['
        let mut items = Vec::new();
        self.skip_ws();
        if self.peek()? == b']' {
            self.pos += 1;
            return Ok(Value::Array(items));
        }
        loop {
            let value = self.parse_value(depth + 1)?;
            items.push(value);
            self.skip_ws();
            match self.peek()? {
                b',' => {
                    self.pos += 1;
                }
                b']' => {
                    self.pos += 1;
                    return Ok(Value::Array(items));
                }
                _ => return Err(ERR_FORMAT),
            }
        }
    }
}

// ───────────────────────────── 字段映射 ─────────────────────────────

const BASE_URL_KEYS: &[&str] = &["baseUrl", "base_url", "baseURL"];
const BACKUP_URL_KEYS: &[&str] = &["backupUrl", "backup_url", "backupURL"];
const MIME_KEYS: &[&str] = &["mimeType", "mime_type", "mime"];
const CODECS_KEYS: &[&str] = &["codecs"];
const SEGMENT_BASE_KEYS: &[&str] = &["SegmentBase", "segment_base", "segmentBase"];
const SEGMENT_LIST_KEYS: &[&str] = &["SegmentList", "segment_list", "segmentList"];
const SEGMENT_TEMPLATE_KEYS: &[&str] = &["SegmentTemplate", "segment_template", "segmentTemplate"];
const INITIALIZATION_KEYS: &[&str] = &["Initialization", "initialization"];

fn pick<'a>(v: &'a Value<'a>, keys: &[&str]) -> Option<&'a Value<'a>> {
    keys.iter().find_map(|k| v.get(k))
}

fn str_from<'a>(v: &'a Value<'a>, keys: &[&str]) -> &'a str {
    pick(v, keys).and_then(|x| x.as_str()).unwrap_or("")
}

fn str_inherited<'a>(child: &'a Value<'a>, parent: Option<&'a Value<'a>>, keys: &[&str]) -> &'a str {
    let own = str_from(child, keys);
    if !own.is_empty() {
        return own;
    }
    parent.map(|p| str_from(p, keys)).unwrap_or("")
}

fn num_from(v: &Value, keys: &[&str]) -> Option<i64> {
    pick(v, keys).and_then(|x| x.as_i64())
}

fn num_inherited(child: &Value, parent: Option<&Value>, keys: &[&str]) -> i64 {
    num_from(child, keys)
        .or_else(|| parent.and_then(|p| num_from(p, keys)))
        .unwrap_or(0)
}

/// 在子表示 / 父 AdaptationSet 上依次找 `container`，再取 `field`。
fn nested_str_inherited<'a>(
    child: &'a Value<'a>,
    parent: Option<&'a Value<'a>>,
    containers: &[&str],
    fields: &[&str],
) -> &'a str {
    for v in [Some(child), parent].into_iter().flatten() {
        if let Some(container) = pick(v, containers) {
            let s = str_from(container, fields);
            if !s.is_empty() {
                return s;
            }
        }
    }
    ""
}

fn nested_num_inherited(
    child: &Value,
    parent: Option<&Value>,
    containers: &[&str],
    fields: &[&str],
) -> Option<i64> {
    for v in [Some(child), parent].into_iter().flatten() {
        if let Some(container) = pick(v, containers) {
            if let Some(n) = num_from(container, fields) {
                return Some(n);
            }
        }
    }
    None
}

fn has_container(child: &Value, parent: Option<&Value>, containers: &[&str]) -> bool {
    [Some(child), parent]
        .into_iter()
        .flatten()
        .any(|v| pick(v, containers).is_some())
}

/// 读 `<container>/Initialization`：B 站写成字符串区间（"0-974"），标准 DASH 写成
/// 对象 `{ range }` / `{ sourceURL }`，两种都收。
fn initialization_from<'a>(v: &'a Value<'a>, containers: &[&str]) -> &'a str {
    let Some(container) = pick(v, containers) else {
        return "";
    };
    let Some(node) = pick(container, INITIALIZATION_KEYS) else {
        return "";
    };
    if let Some(s) = node.as_str() {
        return s;
    }
    let s = str_from(node, &["range"]);
    if !s.is_empty() {
        return s;
    }
    str_from(node, &["sourceURL", "source_url", "sourceUrl"])
}

fn backup_url<'a>(child: &'a Value<'a>, parent: Option<&'a Value<'a>>) -> &'a str {
    for v in [Some(child), parent].into_iter().flatten() {
        let Some(node) = pick(v, BACKUP_URL_KEYS) else {
            continue;
        };
        if let Some(s) = node.as_str() {
            if !s.is_empty() {
                return s;
            }
        }
        if let Some(items) = node.as_array() {
            for item in items {
                if let Some(s) = item.as_str() {
                    if !s.is_empty() {
                        return s;
                    }
                }
            }
        }
    }
    ""
}

fn segment_list_count(child: &Value, parent: Option<&Value>) -> i32 {
    for v in [Some(child), parent].into_iter().flatten() {
        if let Some(list) = pick(v, SEGMENT_LIST_KEYS) {
            if let Some(urls) = pick(list, &["SegmentURL", "segmentURL", "segment_url"]) {
                if let Some(items) = urls.as_array() {
                    return items.len().min(i32::MAX as usize) as i32;
                }
            }
        }
    }
    0
}

#[derive(Default)]
struct RepOwned {
    kind: i32,
    flags: u32,
    id: i64,
    bandwidth: i64,
    width: i32,
    height: i32,
    segment_base_timescale: u32,
    segment_template_timescale: u32,
    segment_template_duration: i64,
    segment_template_start_number: i64,
    segment_template_presentation_time_offset: i64,
    segment_list_timescale: u32,
    segment_list_duration: i64,
    presentation_time_offset: i64,
    segment_list_count: i32,
    codecs: String,
    mime_type: String,
    base_url: String,
    backup_url: String,
    init_range: String,
    index_range: String,
    template_initialization: String,
    template_media: String,
    list_initialization: String,
    list_media: String,
}

fn build_rep(child: &Value, parent: Option<&Value>, kind: i32) -> RepOwned {
    let base_url = str_inherited(child, parent, BASE_URL_KEYS);
    let backup_url = backup_url(child, parent);
    let codecs = str_inherited(child, parent, CODECS_KEYS);
    let mime_type = str_inherited(child, parent, MIME_KEYS);

    // SegmentBase：Initialization 可能是字符串区间或对象；indexRange 两种命名都收。
    let init_range = {
        let mut found = "";
        for v in [Some(child), parent].into_iter().flatten() {
            let s = initialization_from(v, SEGMENT_BASE_KEYS);
            if !s.is_empty() {
                found = s;
                break;
            }
        }
        found
    };
    let index_range = {
        let mut found = "";
        for v in [Some(child), parent].into_iter().flatten() {
            if let Some(sb) = pick(v, SEGMENT_BASE_KEYS) {
                let s = str_from(sb, &["indexRange", "index_range"]);
                if !s.is_empty() {
                    found = s;
                    break;
                }
            }
        }
        found
    };

    // SegmentTemplate
    let template_initialization = nested_str_inherited(
        child,
        parent,
        SEGMENT_TEMPLATE_KEYS,
        &["initialization", "Initialization"],
    );
    let template_media = nested_str_inherited(
        child,
        parent,
        SEGMENT_TEMPLATE_KEYS,
        &["media", "mediaUrl", "media_url"],
    );

    // SegmentList
    let list_initialization = {
        let mut found = "";
        for v in [Some(child), parent].into_iter().flatten() {
            let s = initialization_from(v, SEGMENT_LIST_KEYS);
            if !s.is_empty() {
                found = s;
                break;
            }
        }
        found
    };
    let list_media = {
        let mut found = "";
        for v in [Some(child), parent].into_iter().flatten() {
            if let Some(list) = pick(v, SEGMENT_LIST_KEYS) {
                if let Some(urls) = pick(list, &["SegmentURL", "segmentURL", "segment_url"]) {
                    if let Some(items) = urls.as_array() {
                        for item in items {
                            let s = str_from(item, &["media", "mediaUrl", "media_url"]);
                            if !s.is_empty() {
                                found = s;
                                break;
                            }
                        }
                    }
                }
            }
            if !found.is_empty() {
                break;
            }
        }
        found
    };

    let has_segment_base = has_container(child, parent, SEGMENT_BASE_KEYS);
    let has_segment_list = has_container(child, parent, SEGMENT_LIST_KEYS);
    let has_segment_template = has_container(child, parent, SEGMENT_TEMPLATE_KEYS);

    let mut flags = 0u32;
    if !base_url.is_empty() {
        flags |= DASH_FLAG_HAS_BASE_URL;
    }
    if !backup_url.is_empty() {
        flags |= DASH_FLAG_HAS_BACKUP_URL;
    }
    if has_segment_base {
        flags |= DASH_FLAG_HAS_SEGMENT_BASE;
    }
    if has_segment_list {
        flags |= DASH_FLAG_HAS_SEGMENT_LIST;
    }
    if has_segment_template {
        flags |= DASH_FLAG_HAS_SEGMENT_TEMPLATE;
    }
    if !init_range.is_empty() {
        flags |= DASH_FLAG_HAS_INIT_RANGE;
    }
    if !index_range.is_empty() {
        flags |= DASH_FLAG_HAS_INDEX_RANGE;
    }

    let num_u32 = |n: i64| -> u32 { n.clamp(0, u32::MAX as i64) as u32 };

    RepOwned {
        kind,
        flags,
        id: num_from(child, &["id"]).unwrap_or(0),
        bandwidth: num_inherited(child, parent, &["bandwidth"]),
        width: num_inherited(child, parent, &["width"])
            .clamp(i32::MIN as i64, i32::MAX as i64) as i32,
        height: num_inherited(child, parent, &["height"])
            .clamp(i32::MIN as i64, i32::MAX as i64) as i32,
        segment_base_timescale: num_u32(
            nested_num_inherited(child, parent, SEGMENT_BASE_KEYS, &["timescale"]).unwrap_or(0),
        ),
        segment_template_timescale: num_u32(
            nested_num_inherited(child, parent, SEGMENT_TEMPLATE_KEYS, &["timescale"])
                .unwrap_or(0),
        ),
        segment_template_duration: nested_num_inherited(
            child,
            parent,
            SEGMENT_TEMPLATE_KEYS,
            &["duration"],
        )
        .unwrap_or(0),
        segment_template_start_number: nested_num_inherited(
            child,
            parent,
            SEGMENT_TEMPLATE_KEYS,
            &["startNumber", "start_number"],
        )
        .unwrap_or(0),
        segment_template_presentation_time_offset: nested_num_inherited(
            child,
            parent,
            SEGMENT_TEMPLATE_KEYS,
            &["presentationTimeOffset", "presentation_time_offset"],
        )
        .unwrap_or(0),
        segment_list_timescale: num_u32(
            nested_num_inherited(child, parent, SEGMENT_LIST_KEYS, &["timescale"]).unwrap_or(0),
        ),
        segment_list_duration: nested_num_inherited(
            child,
            parent,
            SEGMENT_LIST_KEYS,
            &["duration"],
        )
        .unwrap_or(0),
        presentation_time_offset: nested_num_inherited(
            child,
            parent,
            SEGMENT_BASE_KEYS,
            &["presentationTimeOffset", "presentation_time_offset"],
        )
        .unwrap_or(0),
        segment_list_count: segment_list_count(child, parent),
        codecs: codecs.to_string(),
        mime_type: mime_type.to_string(),
        base_url: base_url.to_string(),
        backup_url: backup_url.to_string(),
        init_range: init_range.to_string(),
        index_range: index_range.to_string(),
        template_initialization: template_initialization.to_string(),
        template_media: template_media.to_string(),
        list_initialization: list_initialization.to_string(),
        list_media: list_media.to_string(),
    }
}

/// 处理一个 AdaptationSet / Representation 元素：有子 `representation[]` 就逐个继承父级字段，
/// 否则把元素本身当作一个表示。
fn push_set(item: &Value, kind: i32, out: &mut Vec<RepOwned>) {
    if item.get("representation").is_none()
        && item.get_any(&["representations", "Representation"]).is_none()
    {
        out.push(build_rep(item, None, kind));
        return;
    }
    let children = item
        .get("representation")
        .or_else(|| item.get_any(&["representations", "Representation"]))
        .and_then(|v| v.as_array());
    let Some(children) = children else {
        out.push(build_rep(item, None, kind));
        return;
    };
    if children.is_empty() {
        out.push(build_rep(item, None, kind));
        return;
    }
    for child in children {
        out.push(build_rep(child, Some(item), kind));
    }
}

fn collect_reps(dash: &Value) -> Vec<RepOwned> {
    let mut reps = Vec::new();
    if let Some(videos) = dash.get("video").and_then(|v| v.as_array()) {
        for item in videos {
            push_set(item, DASH_KIND_VIDEO, &mut reps);
        }
    }
    if let Some(audios) = dash.get("audio").and_then(|v| v.as_array()) {
        for item in audios {
            push_set(item, DASH_KIND_AUDIO, &mut reps);
        }
    }
    // B 站杜比全景声（30250）位于 dash.dolby.audio[]，Hi-Res 无损（30251）位于 dash.flac.audio（对象或数组）.
    if let Some(dolby_audios) = dash
        .get("dolby")
        .and_then(|d| d.get("audio"))
        .and_then(|v| v.as_array())
    {
        for item in dolby_audios {
            push_set(item, DASH_KIND_AUDIO, &mut reps);
        }
    }
    if let Some(flac_audio) = dash.get("flac").and_then(|f| f.get("audio")) {
        if let Some(arr) = flac_audio.as_array() {
            for item in arr {
                push_set(item, DASH_KIND_AUDIO, &mut reps);
            }
        } else if matches!(flac_audio, Value::Object(_)) {
            push_set(flac_audio, DASH_KIND_AUDIO, &mut reps);
        }
    }
    reps
}

fn write_arena(arena: &mut [u8], used: &mut usize, s: &str) -> Result<DashStr, i64> {
    if s.is_empty() {
        return Ok(DashStr::default());
    }
    let bytes = s.as_bytes();
    if bytes.len() > u32::MAX as usize || *used > u32::MAX as usize {
        return Err(ERR_CAPACITY);
    }
    let end = used.checked_add(bytes.len()).ok_or(ERR_CAPACITY)?;
    if end > arena.len() {
        return Err(ERR_CAPACITY);
    }
    arena[*used..end].copy_from_slice(bytes);
    let slice = DashStr {
        offset: *used as u32,
        len: bytes.len() as u32,
    };
    *used = end;
    Ok(slice)
}

fn serialize_into(
    reps: &[RepOwned],
    output: &mut [DashRepresentation],
    arena: &mut [u8],
) -> Result<(usize, usize), i64> {
    if reps.len() > output.len() {
        return Err(ERR_CAPACITY);
    }
    let mut used = 0usize;
    for (i, r) in reps.iter().enumerate() {
        let codecs = write_arena(arena, &mut used, &r.codecs)?;
        let mime_type = write_arena(arena, &mut used, &r.mime_type)?;
        let base_url = write_arena(arena, &mut used, &r.base_url)?;
        let backup_url = write_arena(arena, &mut used, &r.backup_url)?;
        let init_range = write_arena(arena, &mut used, &r.init_range)?;
        let index_range = write_arena(arena, &mut used, &r.index_range)?;
        let template_initialization =
            write_arena(arena, &mut used, &r.template_initialization)?;
        let template_media = write_arena(arena, &mut used, &r.template_media)?;
        let list_initialization = write_arena(arena, &mut used, &r.list_initialization)?;
        let list_media = write_arena(arena, &mut used, &r.list_media)?;

        output[i] = DashRepresentation {
            kind: r.kind,
            flags: r.flags,
            id: r.id,
            bandwidth: r.bandwidth,
            width: r.width,
            height: r.height,
            segment_base_timescale: r.segment_base_timescale,
            segment_template_timescale: r.segment_template_timescale,
            segment_template_duration: r.segment_template_duration,
            segment_template_start_number: r.segment_template_start_number,
            segment_template_presentation_time_offset: r
                .segment_template_presentation_time_offset,
            segment_list_timescale: r.segment_list_timescale,
            segment_list_duration: r.segment_list_duration,
            presentation_time_offset: r.presentation_time_offset,
            segment_list_count: r.segment_list_count,
            codecs,
            mime_type,
            base_url,
            backup_url,
            init_range,
            index_range,
            template_initialization,
            template_media,
            list_initialization,
            list_media,
        };
    }
    Ok((reps.len(), used))
}

fn parse_dash_into(
    input: &[u8],
    output: &mut [DashRepresentation],
    arena: &mut [u8],
) -> Result<(usize, usize), i64> {
    if input.is_empty() {
        return Err(ERR_FORMAT);
    }
    let root = Parser::parse(input)?;

    // 与托管侧 ParseDash 相同的下钻顺序：data → result → video_info。
    let mut node = &root;
    if let Some(v) = node.get("data") {
        if matches!(v, Value::Object(_)) {
            node = v;
        }
    }
    if let Some(v) = node.get("result") {
        if matches!(v, Value::Object(_)) {
            node = v;
        }
    }
    if let Some(v) = node.get("video_info") {
        if matches!(v, Value::Object(_)) {
            node = v;
        }
    }

    let dash = match node.get("dash") {
        Some(v @ Value::Object(_)) => v,
        _ => return Err(ERR_NOT_FOUND),
    };

    let reps = collect_reps(dash);
    serialize_into(&reps, output, arena)
}

/// 解析 playurl / DASH JSON。
///
/// # Safety
/// - `json` 指向至少 `json_len` 字节；`json_len == 0` 时可为空；
/// - `output` 指向至少 `output_cap` 个 [`DashRepresentation`]；
/// - `arena` 指向至少 `arena_cap` 字节；
/// - `out_arena_used` 必须可写；
/// - `output` 与 `arena` 两块内存不得重叠。
///
/// 返回值：>= 0 为写出的表示条数；负数为错误码（-1 空指针 / -2 容量不足 / -3 panic /
/// -5 JSON 非法 / -6 无 dash）。
#[no_mangle]
pub unsafe extern "C" fn bili_dash_parse(
    json: *const u8,
    json_len: usize,
    output: *mut DashRepresentation,
    output_cap: usize,
    arena: *mut u8,
    arena_cap: usize,
    out_arena_used: *mut usize,
) -> i64 {
    if out_arena_used.is_null()
        || (json.is_null() && json_len > 0)
        || (output.is_null() && output_cap > 0)
        || (arena.is_null() && arena_cap > 0)
    {
        return ERR_NULL;
    }
    *out_arena_used = 0;
    if json.is_null() {
        return ERR_FORMAT;
    }

    let input = slice::from_raw_parts(json, json_len);
    let output_slice: &mut [DashRepresentation] = if output_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(output, output_cap)
    };
    let arena_slice: &mut [u8] = if arena_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(arena, arena_cap)
    };
    let error_used = out_arena_used;

    guard(|| match parse_dash_into(input, output_slice, arena_slice) {
        Ok((count, used)) => {
            *error_used = used;
            count as i64
        }
        Err(code) => code,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Debug, PartialEq)]
    struct Parsed {
        reps: Vec<DashRepresentation>,
        arena: Vec<u8>,
    }

    fn parse_with_cap(json: &str, out_cap: usize, arena_cap: usize) -> Result<Parsed, i64> {
        let mut out = vec![DashRepresentation::default(); out_cap];
        let mut arena = vec![0u8; arena_cap];
        let mut used = 0usize;
        let n = unsafe {
            bili_dash_parse(
                json.as_ptr(),
                json.len(),
                out.as_mut_ptr(),
                out.len(),
                arena.as_mut_ptr(),
                arena.len(),
                &mut used,
            )
        };
        if n < 0 {
            return Err(n);
        }
        out.truncate(n as usize);
        arena.truncate(used);
        Ok(Parsed {
            reps: out,
            arena,
        })
    }

    fn parse(json: &str) -> Parsed {
        parse_with_cap(json, 64, 64 * 1024).expect("parse ok")
    }

    fn text<'a>(p: &'a Parsed, s: DashStr) -> &'a str {
        core::str::from_utf8(&p.arena[s.offset as usize..(s.offset + s.len) as usize]).unwrap()
    }

    #[test]
    fn abi_version_is_stable() {
        assert_eq!(bili_dash_abi_version(), 1);
    }

    #[test]
    fn parses_dolby_and_flac_hires_audio_representations() {
        let json = r#"{
            "data": {
                "dash": {
                    "video": [{"id": 80, "baseUrl": "https://x/v.m4s", "width": 1920, "height": 1080, "bandwidth": 2000000}],
                    "audio": [{"id": 30280, "baseUrl": "https://x/a.m4s", "bandwidth": 192000}],
                    "dolby": {"type": 2, "audio": [{"id": 30250, "baseUrl": "https://x/dolby.m4s", "bandwidth": 384000, "codecs": "ec-3"}]},
                    "flac": {"display": true, "audio": {"id": 30251, "baseUrl": "https://x/hires.m4s", "bandwidth": 1200000, "codecs": "fLaC"}}
                }
            }
        }"#;
        let p = parse(json);
        let audios: Vec<_> = p.reps.iter().filter(|r| r.kind == DASH_KIND_AUDIO).collect();
        assert_eq!(audios.len(), 3);
        assert!(audios.iter().any(|a| a.id == 30250 && text(&p, a.codecs) == "ec-3"));
        assert!(audios.iter().any(|a| a.id == 30251 && text(&p, a.codecs) == "fLaC"));
    }

    #[test]
    fn empty_and_invalid_inputs_are_rejected() {
        assert_eq!(parse_with_cap("", 8, 1024), Err(ERR_FORMAT));
        assert_eq!(parse_with_cap("   ", 8, 1024), Err(ERR_FORMAT));
        assert_eq!(parse_with_cap("{", 8, 1024), Err(ERR_FORMAT));
        assert_eq!(
            parse_with_cap("{\"data\":{}} trailing", 8, 1024),
            Err(ERR_FORMAT)
        );
        assert_eq!(parse_with_cap("[]", 8, 1024), Err(ERR_NOT_FOUND));
        assert_eq!(parse_with_cap("{\"code\":0}", 8, 1024), Err(ERR_NOT_FOUND));
    }

    #[test]
    fn null_pointers_are_rejected() {
        let mut used = 0usize;
        let json = "{\"data\":{\"dash\":{\"video\":[]}}}";
        let mut out = [DashRepresentation::default(); 1];
        let rc = unsafe {
            bili_dash_parse(
                json.as_ptr(),
                json.len(),
                out.as_mut_ptr(),
                out.len(),
                core::ptr::null_mut(),
                0,
                &mut used,
            )
        };
        assert_eq!(rc, 0);
        let rc = unsafe {
            bili_dash_parse(
                json.as_ptr(),
                json.len(),
                core::ptr::null_mut(),
                0,
                core::ptr::null_mut(),
                0,
                core::ptr::null_mut(),
            )
        };
        assert_eq!(rc, ERR_NULL);
        let rc = unsafe {
            bili_dash_parse(
                core::ptr::null(),
                0,
                out.as_mut_ptr(),
                out.len(),
                out.as_mut_ptr() as *mut u8,
                4,
                &mut used,
            )
        };
        assert_eq!(rc, ERR_FORMAT);
    }

    #[test]
    fn parses_video_and_audio_representations() {
        let json = r#"{
            "code": 0,
            "data": {
                "dash": {
                    "video": [
                        {
                            "id": 80,
                            "baseUrl": "https://upos.example/v80.m4s",
                            "backupUrl": ["https://upos2.example/v80.m4s"],
                            "bandwidth": 1800000,
                            "mimeType": "video/mp4",
                            "codecs": "hev1.1.6.L150.90",
                            "width": 1920,
                            "height": 1080,
                            "SegmentBase": {
                                "Initialization": "0-999",
                                "indexRange": "1000-2047"
                            }
                        },
                        {
                            "id": 64,
                            "base_url": "https://upos.example/v64.m4s",
                            "bandwidth": 900000,
                            "mimeType": "video/mp4",
                            "codecs": "avc1.640028",
                            "width": 1280,
                            "height": 720
                        }
                    ],
                    "audio": [
                        {
                            "id": 30280,
                            "baseUrl": "https://upos.example/a30280.m4s",
                            "bandwidth": 192000,
                            "mimeType": "audio/mp4",
                            "codecs": "mp4a.40.2",
                            "SegmentBase": { "indexRange": "0-767" }
                        },
                        {
                            "id": 30216,
                            "baseUrl": "https://upos.example/a30216.m4s",
                            "bandwidth": 64000,
                            "mimeType": "audio/mp4",
                            "codecs": "mp4a.40.2"
                        }
                    ]
                }
            }
        }"#;

        let p = parse(json);
        assert_eq!(p.reps.len(), 4);

        let v = p.reps[0];
        assert_eq!(v.kind, DASH_KIND_VIDEO);
        assert_eq!(v.id, 80);
        assert_eq!(v.bandwidth, 1800000);
        assert_eq!(v.width, 1920);
        assert_eq!(v.height, 1080);
        assert_eq!(text(&p, v.base_url), "https://upos.example/v80.m4s");
        assert_eq!(text(&p, v.backup_url), "https://upos2.example/v80.m4s");
        assert_eq!(text(&p, v.mime_type), "video/mp4");
        assert_eq!(text(&p, v.codecs), "hev1.1.6.L150.90");
        assert_eq!(text(&p, v.init_range), "0-999");
        assert_eq!(text(&p, v.index_range), "1000-2047");
        assert_ne!(v.flags & DASH_FLAG_HAS_SEGMENT_BASE, 0);
        assert_ne!(v.flags & DASH_FLAG_HAS_INIT_RANGE, 0);
        assert_ne!(v.flags & DASH_FLAG_HAS_INDEX_RANGE, 0);
        assert_ne!(v.flags & DASH_FLAG_HAS_BACKUP_URL, 0);

        let v2 = p.reps[1];
        assert_eq!(v2.kind, DASH_KIND_VIDEO);
        assert_eq!(v2.id, 64);
        assert_eq!(text(&p, v2.base_url), "https://upos.example/v64.m4s");
        assert_eq!(text(&p, v2.codecs), "avc1.640028");
        assert_eq!(text(&p, v2.init_range), "");
        assert_eq!(text(&p, v2.index_range), "");

        let a = p.reps[2];
        assert_eq!(a.kind, DASH_KIND_AUDIO);
        assert_eq!(a.id, 30280);
        assert_eq!(a.bandwidth, 192000);
        assert_eq!(text(&p, a.base_url), "https://upos.example/a30280.m4s");
        assert_eq!(text(&p, a.index_range), "0-767");
        assert_eq!(text(&p, a.codecs), "mp4a.40.2");

        let a2 = p.reps[3];
        assert_eq!(a2.kind, DASH_KIND_AUDIO);
        assert_eq!(a2.bandwidth, 64000);
        assert_eq!(text(&p, a2.index_range), "");
    }

    #[test]
    fn missing_fields_default_to_zero_and_empty() {
        let json = r#"{"data":{"dash":{"video":[{"baseUrl":"https://x/v.m4s"}],"audio":[]}}}"#;
        let p = parse(json);
        assert_eq!(p.reps.len(), 1);
        let r = p.reps[0];
        assert_eq!(r.kind, DASH_KIND_VIDEO);
        assert_eq!(r.id, 0);
        assert_eq!(r.bandwidth, 0);
        assert_eq!(r.width, 0);
        assert_eq!(r.height, 0);
        assert_eq!(text(&p, r.base_url), "https://x/v.m4s");
        assert_eq!(text(&p, r.codecs), "");
        assert_eq!(text(&p, r.mime_type), "");
        assert_eq!(text(&p, r.backup_url), "");
        assert_eq!(text(&p, r.init_range), "");
        assert_eq!(text(&p, r.index_range), "");
        assert_eq!(r.flags, DASH_FLAG_HAS_BASE_URL);
    }

    #[test]
    fn descends_data_result_video_info_like_managed_parser() {
        let json = r#"{"data":{"result":{"video_info":{"dash":{"video":[
            {"id":116,"baseUrl":"https://x/v116.m4s","bandwidth":8000000,"codecs":"av01.0.08M.08"}
        ]}}}}}"#;
        let p = parse(json);
        assert_eq!(p.reps.len(), 1);
        assert_eq!(p.reps[0].id, 116);
        assert_eq!(p.reps[0].kind, DASH_KIND_VIDEO);
        assert_eq!(text(&p, p.reps[0].base_url), "https://x/v116.m4s");
        // 同级还有 data.dash 时，按规则先下钻 data -> result -> video_info，再找 dash。
        let json2 = r#"{"data":{"dash":{"video":[{"id":32,"baseUrl":"https://x/flat.m4s"}]},"result":{"dash":{"video":[{"id":64,"baseUrl":"https://x/nested.m4s"}]}}}}"#;
        let p2 = parse(json2);
        assert_eq!(p2.reps.len(), 1);
        assert_eq!(p2.reps[0].id, 64);
    }

    #[test]
    fn parses_segment_templates_and_segment_lists() {
        let json = r#"{"data":{"dash":{"video":[{
            "id": 112,
            "baseUrl": "https://x/v112.m4s",
            "bandwidth": 5000000,
            "SegmentTemplate": {
                "timescale": 1000,
                "duration": 4000,
                "startNumber": 1,
                "initialization": "init-$RepresentationID$.m4s",
                "media": "seg-$Number$.m4s"
            },
            "SegmentList": {
                "timescale": 90000,
                "duration": 180000,
                "Initialization": { "range": "0-1023" },
                "SegmentURL": [
                    { "media": "https://x/seg0.m4s" },
                    { "media": "https://x/seg1.m4s" }
                ]
            }
        }]}}}"#;
        let p = parse(json);
        let r = p.reps[0];
        assert_eq!(r.segment_template_timescale, 1000);
        assert_eq!(r.segment_template_duration, 4000);
        assert_eq!(r.segment_template_start_number, 1);
        assert_eq!(
            text(&p, r.template_initialization),
            "init-$RepresentationID$.m4s"
        );
        assert_eq!(text(&p, r.template_media), "seg-$Number$.m4s");
        assert_eq!(r.segment_list_timescale, 90000);
        assert_eq!(r.segment_list_duration, 180000);
        assert_eq!(r.segment_list_count, 2);
        assert_eq!(text(&p, r.list_initialization), "0-1023");
        assert_eq!(text(&p, r.list_media), "https://x/seg0.m4s");
        assert_ne!(r.flags & DASH_FLAG_HAS_SEGMENT_TEMPLATE, 0);
        assert_ne!(r.flags & DASH_FLAG_HAS_SEGMENT_LIST, 0);
    }

    #[test]
    fn inherits_adaptation_set_fields_in_nested_representations() {
        let json = r#"{"data":{"dash":{"video":[{
            "mimeType": "video/mp4",
            "codecs": "avc1.640028",
            "width": 1280,
            "height": 720,
            "SegmentTemplate": { "timescale": 1000, "duration": 2000 },
            "representation": [
                { "id": 64, "bandwidth": 1000000, "baseUrl": "https://x/r64.m4s" },
                { "id": 32, "bandwidth": 500000, "baseUrl": "https://x/r32.m4s" }
            ]
        }]}}}"#;
        let p = parse(json);
        assert_eq!(p.reps.len(), 2);
        for r in &p.reps {
            assert_eq!(r.kind, DASH_KIND_VIDEO);
            assert_eq!(text(&p, r.mime_type), "video/mp4");
            assert_eq!(text(&p, r.codecs), "avc1.640028");
            assert_eq!(r.width, 1280);
            assert_eq!(r.height, 720);
            assert_eq!(r.segment_template_timescale, 1000);
            assert_eq!(r.segment_template_duration, 2000);
        }
        assert_eq!(p.reps[0].id, 64);
        assert_eq!(p.reps[1].id, 32);
        assert_eq!(text(&p, p.reps[1].base_url), "https://x/r32.m4s");
    }

    #[test]
    fn decodes_json_escapes_in_strings() {
        let json = r#"{"data":{"dash":{"video":[{"id":80,"baseUrl":"https:\/\/x\/v80.m4s?a=1\u0026b=2\u4e2d"}]}}}"#;
        let p = parse(json);
        assert_eq!(text(&p, p.reps[0].base_url), "https://x/v80.m4s?a=1&b=2中");
    }

    #[test]
    fn capacity_errors_allow_caller_to_retry() {
        let json = r#"{"data":{"dash":{"video":[
            {"id":80,"baseUrl":"https://x/v80.m4s"},
            {"id":64,"baseUrl":"https://x/v64.m4s"}
        ]}}}"#;
        assert_eq!(parse_with_cap(json, 1, 4096), Err(ERR_CAPACITY));
        assert_eq!(parse_with_cap(json, 16, 4), Err(ERR_CAPACITY));
        let ok = parse_with_cap(json, 2, 64).unwrap();
        assert_eq!(ok.reps.len(), 2);
    }

    #[test]
    fn deep_json_is_rejected_without_overflow() {
        let mut s = String::new();
        for _ in 0..200 {
            s.push_str("{\"a\":");
        }
        s.push('1');
        for _ in 0..200 {
            s.push('}');
        }
        assert_eq!(parse_with_cap(&s, 8, 1024), Err(ERR_FORMAT));
    }
}
