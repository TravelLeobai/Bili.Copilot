//! 原生弹幕计算引擎。
//!
//! 职责：
//! - 批量去重（20,000ms 滑动窗口 + 64-bit 文本哈希）与 O(n log n) 排序；
//! - 弹幕密度分桶（`start_ms` -> `u32` 桶计数）；
//! - 高级弹幕轨迹与透明度插值计算；
//! - 持久化 `BiliDanmakuEngine` 状态机（紧凑 SoA 存储、模式/关键词/颜色过滤、
//!   滚动/逆向/顶部/底部轨道分配与防重叠碰撞检测、Seek 重建轨道、二分查找可见窗口输出渲染指令）。
//!
//! 跨边界约束：
//! - 纯 Rust `std`（零外部 crate 依赖）；
//! - 全 `#[repr(C)]` 定长结构 + 编译期尺寸/对齐断言；
//! - 所有 FFI 出口包在 `catch_unwind`（`guard`）内，panic 不穿过 C ABI 边界。

use core::hash::{BuildHasherDefault, Hasher};
use core::panic::AssertUnwindSafe;
use core::slice;
use std::cell::RefCell;
use std::collections::{HashMap, HashSet};
use std::panic::catch_unwind;

use crate::simd_danmaku::find_first_free_rolling_track;
use crate::triple_buffer::{triple_buffer, TripleBufferReader, TripleBufferWriter};
use crate::{ERR_CAPACITY, ERR_NULL, ERR_PANIC};

/// 无效参数错误码。
pub const ERR_INVALID_ARG: i64 = -4;

/// 弹幕模式常量（与 B 站协议及 `Richasy.Danmaku.Enums.DanmakuMode` 一致）。
pub const MODE_UNKNOWN: u8 = 0;
pub const MODE_ROLLING: u8 = 1;
pub const MODE_BOTTOM: u8 = 4;
pub const MODE_TOP: u8 = 5;
pub const MODE_REVERSE_ROLLING: u8 = 6;
pub const MODE_ADVANCED: u8 = 7;

/// 同一文本合并去重的时间窗口（毫秒）。
pub const DUPLICATE_MERGE_WINDOW_MS: u32 = 20_000;

/// 过滤标志位。
pub const FILTER_NONE: u8 = 0;
pub const FILTER_MODE: u8 = 1 << 0;
pub const FILTER_KEYWORD: u8 = 1 << 1;
pub const FILTER_COLOR: u8 = 1 << 2;
pub const FILTER_DENSITY: u8 = 1 << 3;

/// 输入标记位（`DanmakuNativeInput.flags`）。
pub const INPUT_FLAG_HAS_OUTLINE: u8 = 1 << 0;
pub const INPUT_FLAG_IS_REALTIME: u8 = 1 << 1;
pub const INPUT_FLAG_ALLOW_DENSITY: u8 = 1 << 2;
pub const INPUT_FLAG_NO_MERGE: u8 = 1 << 3;

/// 64 位整数快速哈希器（输入已是 `u64` 哈希或颜色值，用 SplitMix64 一步混淆即可，零 SipHash 开销）。
#[derive(Default)]
struct FastU64Hasher {
    state: u64,
}

impl Hasher for FastU64Hasher {
    #[inline]
    fn finish(&self) -> u64 {
        let mut x = self.state;
        x = (x ^ (x >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
        x = (x ^ (x >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
        x ^ (x >> 31)
    }

    #[inline]
    fn write(&mut self, bytes: &[u8]) {
        let mut h = 0xcbf2_9ce4_8422_2325u64;
        for &b in bytes {
            h ^= b as u64;
            h = h.wrapping_mul(0x0100_0000_01b3);
        }
        self.state = self.state.wrapping_add(h);
    }

    #[inline]
    fn write_u64(&mut self, i: u64) {
        self.state = i;
    }

    #[inline]
    fn write_u32(&mut self, i: u32) {
        self.state = i as u64;
    }
}

type FastHashMap<K, V> = HashMap<K, V, BuildHasherDefault<FastU64Hasher>>;
type FastHashSet<K> = HashSet<K, BuildHasherDefault<FastU64Hasher>>;

/// 跨边界弹幕输入结构（48 字节，8 字节对齐）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DanmakuNativeInput {
    pub id: u64,
    pub text_hash: u64,
    pub source_index: u32,
    pub start_ms: u32,
    pub duration_ms: u32,
    pub color: u32,
    pub font_size: f32,
    pub measured_width: f32,
    pub measured_height: f32,
    pub mode: u8,
    pub flags: u8,
    pub _pad: [u8; 2],
}

const _: () = assert!(core::mem::size_of::<DanmakuNativeInput>() == 48);
const _: () = assert!(core::mem::align_of::<DanmakuNativeInput>() == 8);

/// 批量去重排序输出条目（16 字节，4 字节对齐）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct DanmakuBatchResult {
    pub source_index: u32,
    pub start_ms: u32,
    pub duplicate_count: u32,
    pub mode: u8,
    pub _pad: [u8; 3],
}

const _: () = assert!(core::mem::size_of::<DanmakuBatchResult>() == 16);
const _: () = assert!(core::mem::align_of::<DanmakuBatchResult>() == 4);

/// 无状态批量预处理（排序 + 去重 + 过滤 + 时长/宽度 + 轨道）输出条目（32 字节，4 字节对齐）。
///
/// `filter_flags == 0 && track_index >= 0` 的条目才是最终可显示的；
/// 其余条目保留在输出里用于诊断（哪一类过滤把它丢掉了）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DanmakuPreprocessResult {
    pub source_index: u32,
    pub start_ms: u32,
    pub duplicate_count: u32,
    pub effective_duration_ms: u32,
    pub effective_width: f32,
    pub effective_height: f32,
    pub track_index: i32,
    pub mode: u8,
    pub filter_flags: u8,
    pub _pad: [u8; 2],
}

const _: () = assert!(core::mem::size_of::<DanmakuPreprocessResult>() == 32);
const _: () = assert!(core::mem::align_of::<DanmakuPreprocessResult>() == 4);

/// 引擎配置参数（48 字节，4 字节对齐）。
#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct DanmakuEngineConfig {
    pub viewport_width: f32,
    pub viewport_height: f32,
    pub rolling_area_ratio: f32,
    pub rolling_speed: f32,
    pub font_size_scale: f32,
    pub text_opacity: f32,
    pub lane_height: f32,
    pub rolling_duration_ms: u32,
    pub static_duration_ms: u32,
    pub rolling_density: i32,
    pub enable_rolling: u8,
    pub enable_top: u8,
    pub enable_bottom: u8,
    pub enable_reverse: u8,
    pub enable_advanced: u8,
    pub filter_colorful: u8,
    /// 顶部固定弹幕顶部区放不下时是否改放到底部中心.
    pub top_to_bottom: u8,
    /// 顶部固定弹幕顶部区放不下时是否转为顶部滚动弹幕.
    pub top_to_rolling: u8,
}

impl Default for DanmakuEngineConfig {
    fn default() -> Self {
        Self {
            viewport_width: 1920.0,
            viewport_height: 1080.0,
            rolling_area_ratio: 1.0,
            rolling_speed: 6.0,
            font_size_scale: 1.0,
            text_opacity: 0.8,
            lane_height: 0.0,
            rolling_duration_ms: 8000,
            static_duration_ms: 3000,
            rolling_density: -1,
            enable_rolling: 1,
            enable_top: 1,
            enable_bottom: 1,
            enable_reverse: 1,
            enable_advanced: 1,
            filter_colorful: 0,
            top_to_bottom: 1,
            top_to_rolling: 1,
        }
    }
}

const _: () = assert!(core::mem::size_of::<DanmakuEngineConfig>() == 48);
const _: () = assert!(core::mem::align_of::<DanmakuEngineConfig>() == 4);

/// 可见窗口渲染指令输出（32 字节，4 字节对齐）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DanmakuRenderCommand {
    pub source_index: u32,
    pub track_index: i32,
    pub x: f32,
    pub y: f32,
    pub alpha: f32,
    pub width: f32,
    pub height: f32,
    pub mode: u8,
    pub visible: u8,
    pub _pad: [u8; 2],
}

const _: () = assert!(core::mem::size_of::<DanmakuRenderCommand>() == 32);
const _: () = assert!(core::mem::align_of::<DanmakuRenderCommand>() == 4);

/// 高级弹幕轨迹与透明度插值输入参数（64 字节，8 字节对齐，无隐式填充）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct AdvancedDanmakuParams {
    pub duration_ms: u64,
    pub trans_duration_ms: u64,
    pub trans_delay_ms: u64,
    pub alpha_duration_ms: u64,
    pub alpha_delay_ms: u64,
    pub start_x: f32,
    pub start_y: f32,
    pub end_x: f32,
    pub end_y: f32,
    pub start_alpha: f32,
    pub end_alpha: f32,
}

const _: () = assert!(core::mem::size_of::<AdvancedDanmakuParams>() == 64);
const _: () = assert!(core::mem::align_of::<AdvancedDanmakuParams>() == 8);

/// 高级弹幕插值输出状态（16 字节，4 字节对齐）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct AdvancedDanmakuState {
    pub x: f32,
    pub y: f32,
    pub alpha: f32,
    pub visible: u8,
    pub _pad: [u8; 3],
}

const _: () = assert!(core::mem::size_of::<AdvancedDanmakuState>() == 16);
const _: () = assert!(core::mem::align_of::<AdvancedDanmakuState>() == 4);

/// SoA（Structure-of-Arrays）紧凑弹幕存储，保证按时间查询与轨道分配的缓存局部性。
#[derive(Default)]
struct DanmakuStore {
    id: Vec<u64>,
    text_hash: Vec<u64>,
    source_index: Vec<u32>,
    start_ms: Vec<u32>,
    duration_ms: Vec<u32>,
    effective_duration_ms: Vec<u32>,
    end_ms: Vec<u32>,
    duplicate_count: Vec<u32>,
    color: Vec<u32>,
    font_size: Vec<f32>,
    measured_width: Vec<f32>,
    measured_height: Vec<f32>,
    mode: Vec<u8>,
    flags: Vec<u8>,
    filter_flags: Vec<u8>,
    track_index: Vec<i32>,
    /// 顶部弹幕因顶部区满而改放到屏幕底部中心时为 1（track_index 此时是底部自底向上的槽号）.
    fixed_bottom: Vec<u8>,
    /// 轨道分配时被转换为其它模式后的渲染模式（0 = 仍用 mode）；当前用于顶部固定转滚动.
    display_mode: Vec<u8>,
    advanced_params: FastHashMap<u32, AdvancedDanmakuParams>,
}

impl DanmakuStore {
    fn clear(&mut self) {
        self.id.clear();
        self.text_hash.clear();
        self.source_index.clear();
        self.start_ms.clear();
        self.duration_ms.clear();
        self.effective_duration_ms.clear();
        self.end_ms.clear();
        self.duplicate_count.clear();
        self.color.clear();
        self.font_size.clear();
        self.measured_width.clear();
        self.measured_height.clear();
        self.mode.clear();
        self.flags.clear();
        self.filter_flags.clear();
        self.track_index.clear();
        self.fixed_bottom.clear();
        self.display_mode.clear();
        self.advanced_params.clear();
    }

    fn reserve_exact_clean(&mut self, cap: usize) {
        self.clear();
        self.id.reserve(cap);
        self.text_hash.reserve(cap);
        self.source_index.reserve(cap);
        self.start_ms.reserve(cap);
        self.duration_ms.reserve(cap);
        self.effective_duration_ms.reserve(cap);
        self.end_ms.reserve(cap);
        self.duplicate_count.reserve(cap);
        self.color.reserve(cap);
        self.font_size.reserve(cap);
        self.measured_width.reserve(cap);
        self.measured_height.reserve(cap);
        self.mode.reserve(cap);
        self.flags.reserve(cap);
        self.filter_flags.reserve(cap);
        self.track_index.reserve(cap);
        self.fixed_bottom.reserve(cap);
        self.display_mode.reserve(cap);
    }

    #[inline]
    fn len(&self) -> usize {
        self.start_ms.len()
    }

    #[inline]
    fn push(&mut self, item: &DanmakuNativeInput, duplicate_count: u32) {
        self.id.push(item.id);
        self.text_hash.push(item.text_hash);
        self.source_index.push(item.source_index);
        self.start_ms.push(item.start_ms);
        self.duration_ms.push(item.duration_ms);
        self.effective_duration_ms.push(item.duration_ms);
        self.end_ms.push(item.start_ms.saturating_add(item.duration_ms));
        self.duplicate_count.push(duplicate_count);
        self.color.push(item.color & 0x00FF_FFFF);
        self.font_size.push(item.font_size);
        self.measured_width.push(item.measured_width);
        self.measured_height.push(item.measured_height);
        self.mode.push(item.mode);
        self.flags.push(item.flags);
        self.filter_flags.push(FILTER_NONE);
        self.track_index.push(-1);
        self.fixed_bottom.push(0);
        self.display_mode.push(0);
    }
}

/// 不可撕裂的布局快照：每次 `rebuild_tracks` / `clear` 通过无等待三缓冲原子发布，
/// 供渲染侧或诊断侧消费线程零锁读取最新布局元数据。
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DanmakuLayoutSnapshot {
    pub epoch: u64,
    pub seek_ms: u32,
    pub assigned_count: usize,
    pub max_duration_ms: u32,
    pub active_lane_height: f32,
    pub viewport_width: f32,
    pub viewport_height: f32,
    pub text_opacity: f32,
}

/// 不可撕裂的完整渲染帧：通过三缓冲复用 3 块 `Vec<DanmakuRenderCommand>` 槽位，
/// 稳态 240FPS 零堆分配把每帧弹幕坐标、轨道、透明度、尺寸与模式跨线程/跨 FFI 交给渲染端。
#[derive(Clone, Debug, Default)]
pub struct DanmakuRenderFrame {
    pub frame_seq: u64,
    pub play_ms: u32,
    pub layout_epoch: u64,
    pub commands: Vec<DanmakuRenderCommand>,
}

/// 持久化原生弹幕计算引擎（不透明 FFI 句柄）。
pub struct BiliDanmakuEngine {
    store: DanmakuStore,
    config: DanmakuEngineConfig,
    blocked_keywords: FastHashSet<u64>,
    blocked_colors: FastHashSet<u32>,
    max_duration_ms: u32,
    last_seek_ms: u32,
    /// 全模式共用的轨道占用表（SoA 布局，按「自顶向下」的轨道序号索引），
    /// 直接喂给 `simd_danmaku::find_first_free_rolling_track` 做 AVX2/SSE2/NEON 批量碰撞检测。
    lane_tail_entered_ms: Vec<u32>,
    lane_exit_ms: Vec<u32>,
    /// 实际生效的轨道高（≥ lane_height，取所有弹幕实测高度里的最大值，
    /// 避免高字号/描边/粗体的字符串到下一行产生竖向重叠）；rebuild 与 query 共用同一值.
    active_lane_height: f32,
    /// 单调递增布局代次，与三缓冲快照同步更新。
    layout_epoch: u64,
    /// 生产侧三缓冲写入端：每次 `rebuild_tracks` / `clear` 发布最新不可撕裂快照。
    layout_writer: TripleBufferWriter<DanmakuLayoutSnapshot>,
    /// 消费侧三缓冲读取端：可由独立消费线程通过 [`take_layout_reader`](Self::take_layout_reader) 取走。
    layout_reader: Option<TripleBufferReader<DanmakuLayoutSnapshot>>,
    /// 单调递增渲染帧序号。
    frame_seq: u64,
    /// 完整渲染帧三缓冲写入端（3 个可复用 `Vec<DanmakuRenderCommand>` 槽位，稳态零分配）。
    frame_writer: TripleBufferWriter<DanmakuRenderFrame>,
    /// 完整渲染帧三缓冲读取端（供 C# Win2D 渲染线程经 FFI 唯一取走）。
    frame_reader: Option<TripleBufferReader<DanmakuRenderFrame>>,
}

impl Default for BiliDanmakuEngine {
    fn default() -> Self {
        Self::new()
    }
}

impl BiliDanmakuEngine {
    pub fn new() -> Self {
        let (layout_writer, layout_reader) = triple_buffer(DanmakuLayoutSnapshot::default());
        let (frame_writer, frame_reader) = triple_buffer(DanmakuRenderFrame::default());
        Self {
            store: DanmakuStore::default(),
            config: DanmakuEngineConfig::default(),
            blocked_keywords: FastHashSet::default(),
            blocked_colors: FastHashSet::default(),
            max_duration_ms: 0,
            last_seek_ms: 0,
            lane_tail_entered_ms: Vec::new(),
            lane_exit_ms: Vec::new(),
            active_lane_height: 0.0,
            layout_epoch: 0,
            layout_writer,
            layout_reader: Some(layout_reader),
            frame_seq: 0,
            frame_writer,
            frame_reader: Some(frame_reader),
        }
    }

    pub fn clear(&mut self) {
        self.store.clear();
        self.max_duration_ms = 0;
        self.last_seek_ms = 0;
        self.lane_tail_entered_ms.clear();
        self.lane_exit_ms.clear();
        self.active_lane_height = 0.0;
        self.publish_layout_snapshot(0, 0);
    }

    /// 取出唯一的三缓冲布局快照消费端，供跨线程渲染/诊断线程无锁读取最新布局状态。
    /// 返回 `None` 表示消费端已被其他所有者取走。
    pub fn take_layout_reader(&mut self) -> Option<TripleBufferReader<DanmakuLayoutSnapshot>> {
        self.layout_reader.take()
    }

    /// 取出唯一的三缓冲完整渲染帧消费端（含每帧 `DanmakuRenderCommand` 列表）。
    /// 返回 `None` 表示消费端已被其他所有者取走。
    pub fn take_frame_reader(&mut self) -> Option<TripleBufferReader<DanmakuRenderFrame>> {
        self.frame_reader.take()
    }

    /// 在生产侧独占槽位中直接生成 `current_ms` 的完整渲染帧并原子发布到三缓冲邮箱。
    /// 三个槽位各自复用内部 `Vec<DanmakuRenderCommand>` 容量，稳态零堆分配。
    pub fn publish_render_frame(&mut self, current_ms: u32) -> usize {
        self.frame_seq = self.frame_seq.wrapping_add(1);
        let seq = self.frame_seq;
        let epoch = self.layout_epoch;

        let n = self.store.len();
        let hi = if n == 0 {
            0
        } else {
            self.store.start_ms.partition_point(|&s| s <= current_ms)
        };
        let min_start = current_ms.saturating_sub(self.max_duration_ms);
        let lo = if hi == 0 {
            0
        } else {
            self.store.start_ms[..hi].partition_point(|&s| s < min_start)
        };
        let viewport_w = self.config.viewport_width.max(1.0);
        let viewport_h = self.config.viewport_height.max(1.0);
        let lane_h = self.effective_lane_height();
        let opacity = self.config.text_opacity.clamp(0.0, 1.0);

        let mut commands = std::mem::take(&mut self.frame_writer.slot_mut().commands);
        commands.clear();

        for i in lo..hi {
            if self.store.filter_flags[i] != 0 || current_ms >= self.store.end_ms[i] {
                continue;
            }
            let track = self.store.track_index[i];
            if track < 0 {
                continue;
            }

            let start_ms = self.store.start_ms[i];
            let dur_ms = self.store.effective_duration_ms[i].max(1);
            let elapsed_ms = (current_ms - start_ms) as f32;
            let progress = (elapsed_ms / dur_ms as f32).clamp(0.0, 1.0);
            let w = self.effective_width(i);
            let h = self.effective_height(i);
            let mode = if self.store.display_mode.get(i).copied().unwrap_or(0) != 0 {
                self.store.display_mode[i]
            } else {
                self.store.mode[i]
            };

            let (x, y, alpha, visible) = match mode {
                MODE_ROLLING => (viewport_w - (viewport_w + w) * progress, track as f32 * lane_h, opacity, 1u8),
                MODE_REVERSE_ROLLING => (-w + (viewport_w + w) * progress, track as f32 * lane_h, opacity, 1u8),
                MODE_TOP => {
                    let on_bottom = self.store.fixed_bottom.get(i).copied().unwrap_or(0) != 0;
                    let y = if on_bottom {
                        (viewport_h - (track + 1) as f32 * lane_h).max(0.0)
                    } else {
                        track as f32 * lane_h
                    };
                    ((viewport_w - w) * 0.5, y, opacity, 1u8)
                }
                MODE_BOTTOM => ((viewport_w - w) * 0.5, (viewport_h - (track + 1) as f32 * lane_h).max(0.0), opacity, 1u8),
                MODE_ADVANCED => {
                    if let Some(adv) = self.store.advanced_params.get(&(i as u32)) {
                        let st = eval_advanced_inner(adv, elapsed_ms as f64);
                        let px = if adv.start_x <= 1.0 && adv.end_x <= 1.0 { st.x * viewport_w } else { st.x };
                        let py = if adv.start_y <= 1.0 && adv.end_y <= 1.0 { st.y * viewport_h } else { st.y };
                        (px, py, (st.alpha * opacity).clamp(0.0, 1.0), st.visible)
                    } else {
                        (0.0, 0.0, opacity, 1u8)
                    }
                }
                _ => continue,
            };

            if visible == 0 {
                continue;
            }

            commands.push(DanmakuRenderCommand {
                source_index: self.store.source_index[i],
                track_index: track,
                x,
                y,
                alpha,
                width: w,
                height: h,
                mode,
                visible,
                _pad: [0; 2],
            });
        }

        let count = commands.len();
        let slot = self.frame_writer.slot_mut();
        slot.frame_seq = seq;
        slot.play_ms = current_ms;
        slot.layout_epoch = epoch;
        slot.commands = commands;
        self.frame_writer.publish();
        count
    }

    /// 获取最新发布的布局快照。
    /// 若消费端仍归引擎本地持有，则走三缓冲 `acquire_latest` 路径；若已被外部线程取走，则返回最近一次发布值。
    pub fn latest_layout_snapshot(&mut self) -> DanmakuLayoutSnapshot {
        if let Some(reader) = self.layout_reader.as_mut() {
            *reader.acquire_latest()
        } else {
            DanmakuLayoutSnapshot {
                epoch: self.layout_epoch,
                seek_ms: self.last_seek_ms,
                assigned_count: 0,
                max_duration_ms: self.max_duration_ms,
                active_lane_height: self.effective_lane_height(),
                viewport_width: self.config.viewport_width.max(1.0),
                viewport_height: self.config.viewport_height.max(1.0),
                text_opacity: self.config.text_opacity.clamp(0.0, 1.0),
            }
        }
    }

    #[inline]
    fn publish_layout_snapshot(&mut self, seek_ms: u32, assigned_count: usize) {
        self.layout_epoch = self.layout_epoch.wrapping_add(1);
        let snap = DanmakuLayoutSnapshot {
            epoch: self.layout_epoch,
            seek_ms,
            assigned_count,
            max_duration_ms: self.max_duration_ms,
            active_lane_height: self.effective_lane_height(),
            viewport_width: self.config.viewport_width.max(1.0),
            viewport_height: self.config.viewport_height.max(1.0),
            text_opacity: self.config.text_opacity.clamp(0.0, 1.0),
        };
        self.layout_writer.publish_value(snap);
    }

    /// 装载批量弹幕：按 `(start_ms, id, source_index)` 排序并在 20,000ms 滑动窗口内 O(n) 合并重复弹幕。
    pub fn load_batch(&mut self, items: &[DanmakuNativeInput], merge_duplicates: bool) -> usize {
        self.store.clear();
        self.max_duration_ms = 0;
        if items.is_empty() {
            return 0;
        }

        SCRATCH_INPUT.with(|scratch| {
            let mut sorted = scratch.borrow_mut();
            sorted.clear();
            sorted.extend_from_slice(items);
            sorted.sort_unstable_by_key(|x| (x.start_ms, x.id, x.source_index));

            self.store.reserve_exact_clean(sorted.len());

            if !merge_duplicates {
                for item in sorted.iter() {
                    self.store.push(item, 1);
                }
            } else {
                let mut last_rep: FastHashMap<u64, usize> =
                    FastHashMap::with_capacity_and_hasher(sorted.len().min(8192), Default::default());

                for item in sorted.iter() {
                    if is_mergeable_mode(item.mode) && (item.flags & INPUT_FLAG_NO_MERGE) == 0 {
                        if let Some(&rep_idx) = last_rep.get(&item.text_hash) {
                            let rep_start = self.store.start_ms[rep_idx];
                            if item.start_ms.saturating_sub(rep_start) <= DUPLICATE_MERGE_WINDOW_MS {
                                self.store.duplicate_count[rep_idx] =
                                    self.store.duplicate_count[rep_idx].saturating_add(1);
                                continue;
                            }
                        }
                        let out_idx = self.store.len();
                        self.store.push(item, 1);
                        last_rep.insert(item.text_hash, out_idx);
                    } else {
                        self.store.push(item, 1);
                    }
                }
            }
        });

        self.apply_filters_and_durations();
        self.rebuild_tracks(self.last_seek_ms);
        self.store.len()
    }

    pub fn set_config(
        &mut self,
        config: DanmakuEngineConfig,
        keyword_hashes: &[u64],
        blocked_colors: &[u32],
    ) {
        self.config = config;
        self.blocked_keywords.clear();
        for &h in keyword_hashes {
            self.blocked_keywords.insert(h);
        }
        self.blocked_colors.clear();
        for &c in blocked_colors {
            self.blocked_colors.insert(c & 0x00FF_FFFF);
        }
        // 配置（模式开关 / 屏蔽词 / 屏蔽颜色 / 密度上限 / 速度与字号）都会改变
        // 每条弹幕的过滤标记、有效时长与轨道占用；只重算过滤位而把旧轨道分配留着，
        // 调用方忘了再叫 rebuild_tracks 时会按旧轨道查询可见窗口（过滤与轨道不一致）。
        // 因此配置更新后在这里一并重建轨道，语义等价于「set_config + rebuild_tracks(last_seek)」。
        self.apply_filters_and_durations();
        self.rebuild_tracks(self.last_seek_ms);
    }

    /// 计算每条弹幕的过滤标记位、有效显示尺寸与生命周期。
    fn apply_filters_and_durations(&mut self) {
        let n = self.store.len();
        let viewport_w = self.config.viewport_width.max(1.0);
        // 速度语义沿用旧引擎（Danmaku.Legacy.DanmakuRender.SetRollingSpeed）：
        //   _rollingSpeed = value * 0.02 * scale（物理 px/ms，value = DanmakuSpeed * 5）。
        // 旧引擎的坐标乘了 scale、这里用 DIP，两边约掉 scale 后就是 0.02 * rolling_speed DIP/ms。
        // 旧引擎还有 AdjustRollingSpeedByWidth：speed * (1 + min(width*0.0015, 0.2)) —— 长弹幕跑得快一点，
        // 这样长短不同的弹幕过屏时间不会差太多；这里把系数除进每条弹幕的时长里。
        // config.rolling_duration_ms 只在没给速度时当「视口宽 / 时长」的兜底。
        let base_speed = if self.config.rolling_speed > 0.0 {
            self.config.rolling_speed * 0.02
        } else if self.config.rolling_duration_ms > 0 {
            viewport_w / self.config.rolling_duration_ms as f32
        } else {
            0.12
        };
        // 旧引擎 DefaultBottomAndTopDurationMs = 3000。
        let static_ms = if self.config.static_duration_ms > 0 {
            self.config.static_duration_ms
        } else {
            3000
        };

        let mut max_dur = 0u32;
        for i in 0..n {
            let mode = self.store.mode[i];
            let mut f = FILTER_NONE;

            let mode_ok = match mode {
                MODE_ROLLING => self.config.enable_rolling != 0,
                MODE_TOP => self.config.enable_top != 0,
                MODE_BOTTOM => self.config.enable_bottom != 0,
                MODE_REVERSE_ROLLING => self.config.enable_reverse != 0,
                MODE_ADVANCED => self.config.enable_advanced != 0,
                _ => false,
            };
            if !mode_ok {
                f |= FILTER_MODE;
            }

            if !self.blocked_keywords.is_empty()
                && self.blocked_keywords.contains(&self.store.text_hash[i])
            {
                f |= FILTER_KEYWORD;
            }

            let color = self.store.color[i];
            if (self.config.filter_colorful != 0 && color != 0x00FF_FFFF)
                || (!self.blocked_colors.is_empty() && self.blocked_colors.contains(&color))
            {
                f |= FILTER_COLOR;
            }

            self.store.filter_flags[i] = f;

            let eff_dur = if self.store.duration_ms[i] > 0 {
                self.store.duration_ms[i]
            } else {
                match mode {
                    MODE_ROLLING | MODE_REVERSE_ROLLING => {
                        let w = self.effective_width(i);
                        let width_factor = (w * 0.0015).min(0.2) + 1.0;
                        let ms = (viewport_w + w) / (base_speed * width_factor);
                        (ms.round() as u32).max(500)
                    }
                    MODE_TOP | MODE_BOTTOM => static_ms,
                    _ => static_ms,
                }
            };

            self.store.effective_duration_ms[i] = eff_dur;
            self.store.end_ms[i] = self.store.start_ms[i].saturating_add(eff_dur);
            if eff_dur > max_dur {
                max_dur = eff_dur;
            }
        }
        self.max_duration_ms = max_dur;

        // 轨道高按实测字高抬到至少容得下最高的一条弹幕：否则高字号/描边/粗体会串到下一行.
        let mut lane_h = self.lane_height();
        for i in 0..n {
            let h = self.store.measured_height[i];
            if h.is_finite() && h > lane_h {
                lane_h = h;
            }
        }
        self.active_lane_height = lane_h;
    }

    #[inline]
    fn effective_lane_height(&self) -> f32 {
        if self.active_lane_height > 0.0 && self.active_lane_height.is_finite() {
            self.active_lane_height
        } else {
            self.lane_height()
        }
    }

    #[inline]
    fn effective_width(&self, idx: usize) -> f32 {
        let w = self.store.measured_width[idx];
        if w > 0.0 && w.is_finite() {
            w
        } else {
            let fs = self.store.font_size[idx].max(12.0) * self.config.font_size_scale.max(0.5);
            fs * 5.0
        }
    }

    #[inline]
    fn effective_height(&self, idx: usize) -> f32 {
        let h = self.store.measured_height[idx];
        if h > 0.0 && h.is_finite() {
            h
        } else {
            self.lane_height()
        }
    }

    #[inline]
    fn lane_height(&self) -> f32 {
        if self.config.lane_height > 0.0 && self.config.lane_height.is_finite() {
            self.config.lane_height
        } else {
            (25.0 * self.config.font_size_scale.clamp(0.5, 4.0)) + 6.0
        }
    }

    /// 从 `seek_ms` 开始重新分配各轨道，跳过已在 `seek_ms` 之前结束的历史弹幕。
    pub fn rebuild_tracks(&mut self, seek_ms: u32) -> usize {
        self.last_seek_ms = seek_ms;
        let n = self.store.len();
        if n == 0 {
            self.publish_layout_snapshot(seek_ms, 0);
            return 0;
        }

        // 先清除旧轨道分配与密度过滤位
        for i in 0..n {
            self.store.track_index[i] = -1;
            self.store.filter_flags[i] &= !FILTER_DENSITY;
            if i < self.store.fixed_bottom.len() {
                self.store.fixed_bottom[i] = 0;
            }
            if i < self.store.display_mode.len() {
                self.store.display_mode[i] = 0;
            }
        }

        let viewport_w = self.config.viewport_width.max(1.0);
        let viewport_h = self.config.viewport_height.max(1.0);
        let lane_h = self.effective_lane_height();
        let total_lanes = ((viewport_h / lane_h).floor() as usize).max(1);

        let ratio = self.config.rolling_area_ratio.clamp(0.0, 1.0);
        let rolling_lane_count = if ratio <= 0.0 {
            0
        } else {
            ((total_lanes as f32 * ratio).ceil() as usize).clamp(1, total_lanes)
        };
        // 顶部固定弹幕只占顶部约 1/3 区域；放不下时按开关回落到屏幕底部中心或转为顶部滚动，
        // 不再让顶部弹幕一路向下挤到屏幕中部造成重叠.
        // 底部仍为视口高 × 0.5。
        let top_lane_count = ((total_lanes as f32 * ratio.min(0.35)).ceil() as usize).clamp(1, total_lanes);
        let bottom_lane_count = ((total_lanes as f32 * 0.5).ceil() as usize).clamp(1, total_lanes);
        // 允许一定程度上的竖向排版：滚动弹幕在默认滚动区域放不下时，可以向下占用到整屏 75% 的轨道，
        // 避免要么重叠、要么直接丢弹幕（底部 25% 留给底部弹幕）.
        let expand_lane_count = ((total_lanes as f32 * 0.75).ceil() as usize)
            .clamp(rolling_lane_count, total_lanes);

        // 全模式共用一张 SoA 轨道占用表（长度 = 全屏可用轨道数）：
        // 滚动/逆向只用 [0, rolling_lane_count)，顶部用 [0, top_lane_count)，
        // 底部用末尾的 bottom_lane_count 条 —— 同一 y 的轨道因此会跨模式互相避让.
        self.lane_tail_entered_ms.clear();
        self.lane_tail_entered_ms.resize(total_lanes, 0);
        self.lane_exit_ms.clear();
        self.lane_exit_ms.resize(total_lanes, 0);

        let min_start = seek_ms.saturating_sub(self.max_duration_ms);
        let start_idx = self.store.start_ms.partition_point(|&s| s < min_start);

        // 可选同屏滚动密度上限（`rolling_density > 0` 时启用滑动窗口活跃计数）
        let density_cap = if self.config.rolling_density > 0 {
            Some(self.config.rolling_density as usize)
        } else {
            None
        };
        let mut active_rolling_ends: Vec<u32> = Vec::new();
        let mut assigned_count = 0usize;
        // 旧引擎的释放条件 X < CanvasWidth - Width - 48（物理像素）；150% 缩放下约 32 DIP。
        const HORIZONTAL_GAP_PX: f32 = 32.0;
        // 固定弹幕同轨复用留 80ms 安全间隔：避免上一帧还没销毁、下一帧就复用同一轨造成瞬态重叠.
        const FIXED_LANE_GAP_MS: u32 = 80;

        for i in start_idx..n {
            if self.store.end_ms[i] <= seek_ms {
                continue;
            }
            if (self.store.filter_flags[i] & !FILTER_DENSITY) != 0 {
                continue;
            }

            let start_ms = self.store.start_ms[i];
            let dur_ms = self.store.effective_duration_ms[i].max(1);
            let end_ms = self.store.end_ms[i];
            let mode = self.store.mode[i];

            match mode {
                MODE_ROLLING | MODE_REVERSE_ROLLING => {
                    if rolling_lane_count == 0 {
                        self.store.filter_flags[i] |= FILTER_DENSITY;
                        continue;
                    }

                    // `INPUT_FLAG_ALLOW_DENSITY` 为 0 的条目（旧引擎里的高级弹幕 / Unlimit 条目）
                    // 不参与同屏密度上限：它们仍受轨道容量约束，但不会被 rolling_density 丢弃.
                    let density_controlled =
                        (self.store.flags[i] & INPUT_FLAG_ALLOW_DENSITY) != 0;
                    if let Some(cap) = density_cap {
                        if density_controlled {
                            active_rolling_ends.retain(|&e| e > start_ms);
                            if active_rolling_ends.len() >= cap
                                && (self.store.flags[i] & INPUT_FLAG_IS_REALTIME) == 0
                            {
                                self.store.filter_flags[i] |= FILTER_DENSITY;
                                continue;
                            }
                        }
                    }

                    let w = self.effective_width(i);
                    let w_with_gap = w + HORIZONTAL_GAP_PX;
                    let transit_only_ms = ((dur_ms as f64) * (viewport_w as f64)
                        / ((viewport_w + w) as f64))
                        .round() as u32;
                    let tail_enter_offset_ms = ((dur_ms as f64) * (w_with_gap as f64)
                        / ((viewport_w + w) as f64))
                        .round() as u32;

                    // 滚动与逆向滚动共用同一份滚动轨道（同 y 的两条对向弹幕也会互相避让）.
                    // 使用 SoA + SIMD（AVX2 / SSE2 / ARM64 NEON）一次扫描多条轨道的两个释放条件：
                    // 1) start_ms >= tail_entered_ms[lane]
                    // 2) start_ms + transit_only_ms >= exit_ms[lane]
                    let arrive_ms = start_ms.saturating_add(transit_only_ms);
                    let primary_limit = rolling_lane_count.min(self.lane_tail_entered_ms.len());
                    let mut chosen = find_first_free_rolling_track(
                        &self.lane_tail_entered_ms[..primary_limit],
                        &self.lane_exit_ms[..primary_limit],
                        start_ms,
                        arrive_ms,
                    );

                    // 第二轮：默认滚动区域满了，做一定程度的竖向排版——允许用到下面剩的轨道（到 75% 屏高），
                    // 用同样的 SIMD 避让条件去挑空轨道.
                    let expand_limit = expand_lane_count.min(self.lane_tail_entered_ms.len());
                    if chosen.is_none() && expand_limit > primary_limit {
                        chosen = find_first_free_rolling_track(
                            &self.lane_tail_entered_ms[primary_limit..expand_limit],
                            &self.lane_exit_ms[primary_limit..expand_limit],
                            start_ms,
                            arrive_ms,
                        )
                        .map(|off| primary_limit + off);
                    }

                    // 第三轮：还找不到就直接不放了；但先尝试「调整存在时间」——
                    // 挑一条前一条尾部已进屏的轨道，把本弹幕放慢（延长寿命），让它的头部在
                    // 前一条尾部完全离场之后才到达对岸，这样两条会同向追尾的弹幕就不会叠在一起.
                    let mut stretched: Option<(usize, u32)> = None;
                    if chosen.is_none() {
                        const MAX_STRETCH_PERCENT: u32 = 160;
                        const MAX_STRETCH_DURATION_MS: u32 = 16_000;
                        for lane_idx in 0..expand_limit {
                            let tail_entered_ms = self.lane_tail_entered_ms[lane_idx];
                            let exit_ms = self.lane_exit_ms[lane_idx];
                            if start_ms < tail_entered_ms {
                                continue;
                            }

                            if exit_ms <= start_ms {
                                chosen = Some(lane_idx);
                                break;
                            }

                            let need_transit = (exit_ms - start_ms) as f64 + 1.0;
                            let vw = viewport_w as f64;
                            let need_dur = ((need_transit * (vw + w as f64) / vw).ceil()) as u32;
                            if need_dur <= dur_ms.saturating_mul(MAX_STRETCH_PERCENT) / 100
                                && need_dur <= MAX_STRETCH_DURATION_MS
                            {
                                stretched = Some((lane_idx, need_dur));
                                break;
                            }
                        }
                    }

                    if let Some(lane_idx) = chosen {
                        self.lane_tail_entered_ms[lane_idx] =
                            start_ms.saturating_add(tail_enter_offset_ms);
                        self.lane_exit_ms[lane_idx] = end_ms;
                        self.store.track_index[i] = lane_idx as i32;
                        assigned_count += 1;
                        if density_cap.is_some() && density_controlled {
                            active_rolling_ends.push(end_ms);
                        }
                    } else if let Some((lane_idx, new_dur)) = stretched {
                        // 生效新的时长（放慢），后续 query_visible 按它渲染；end_ms / max_duration 同步更新.
                        let new_end = start_ms.saturating_add(new_dur);
                        let new_tail_offset = ((new_dur as f64) * (w_with_gap as f64)
                            / ((viewport_w + w) as f64))
                            .round() as u32;
                        self.store.effective_duration_ms[i] = new_dur;
                        self.store.end_ms[i] = new_end;
                        if new_dur > self.max_duration_ms {
                            self.max_duration_ms = new_dur;
                        }

                        self.lane_tail_entered_ms[lane_idx] =
                            start_ms.saturating_add(new_tail_offset);
                        self.lane_exit_ms[lane_idx] = new_end;
                        self.store.track_index[i] = lane_idx as i32;
                        assigned_count += 1;
                        if density_cap.is_some() && density_controlled {
                            active_rolling_ends.push(new_end);
                        }
                    } else {
                        self.store.filter_flags[i] |= FILTER_DENSITY;
                    }
                }
                MODE_TOP => {
                    // 顶部弹幕先占顶部 1/3 区域（自顶向下）；顶部区满后不再继续往下挤，
                    // 按两个独立开关的判定放到屏幕底部中心，或转为顶部滚动弹幕.
                    let lane_len = self.lane_tail_entered_ms.len();
                    let mut chosen_top: Option<usize> = None;
                    for lane_idx in 0..top_lane_count.min(lane_len) {
                        if self.lane_exit_ms[lane_idx].saturating_add(FIXED_LANE_GAP_MS) <= start_ms {
                            chosen_top = Some(lane_idx);
                            break;
                        }
                    }
                    if let Some(lane_idx) = chosen_top {
                        self.lane_tail_entered_ms[lane_idx] = end_ms;
                        self.lane_exit_ms[lane_idx] = end_ms;
                        self.store.track_index[i] = lane_idx as i32;
                        assigned_count += 1;
                        continue;
                    }

                    let has_bottom = self.config.top_to_bottom != 0;
                    let has_rolling = self.config.top_to_rolling != 0
                        && self.config.enable_rolling != 0
                        && rolling_lane_count > 0;
                    let mut bottom_choice: Option<usize> = None;
                    if has_bottom {
                        for lane_idx in 0..bottom_lane_count.min(lane_len) {
                            let top_idx = lane_len - 1 - lane_idx;
                            if self.lane_exit_ms[top_idx].saturating_add(FIXED_LANE_GAP_MS) <= start_ms {
                                bottom_choice = Some(lane_idx);
                                break;
                            }
                        }
                    }

                    let mut rolling_choice: Option<(usize, u32, u32)> = None;
                    if has_rolling {
                        let w = self.effective_width(i);
                        let w_with_gap = w + HORIZONTAL_GAP_PX;
                        let base_speed = if self.config.rolling_speed > 0.0 {
                            self.config.rolling_speed * 0.02
                        } else if self.config.rolling_duration_ms > 0 {
                            viewport_w / self.config.rolling_duration_ms as f32
                        } else {
                            0.12
                        };
                        let width_factor = (w * 0.0015).min(0.2) + 1.0;
                        let new_dur = (((viewport_w + w) / (base_speed * width_factor)).round() as u32).max(500);
                        let transit_only_ms = ((new_dur as f64) * (viewport_w as f64)
                            / ((viewport_w + w) as f64))
                            .round() as u32;
                        let tail_enter_offset_ms = ((new_dur as f64) * (w_with_gap as f64)
                            / ((viewport_w + w) as f64))
                            .round() as u32;
                        let rolling_limit = rolling_lane_count.min(lane_len);
                        if let Some(lane_idx) = find_first_free_rolling_track(
                            &self.lane_tail_entered_ms[..rolling_limit],
                            &self.lane_exit_ms[..rolling_limit],
                            start_ms,
                            start_ms.saturating_add(transit_only_ms),
                        ) {
                            rolling_choice = Some((lane_idx, new_dur, tail_enter_offset_ms));
                        }
                    }

                    let use_bottom = match (bottom_choice, rolling_choice) {
                        (Some(_), None) => true,
                        (None, Some(_)) => false,
                        (Some(_), Some(_)) => i % 2 == 0,
                        (None, None) => {
                            self.store.filter_flags[i] |= FILTER_DENSITY;
                            continue;
                        }
                    };

                    if use_bottom {
                        let Some(lane_idx) = bottom_choice else {
                            self.store.filter_flags[i] |= FILTER_DENSITY;
                            continue;
                        };
                        let top_idx = lane_len - 1 - lane_idx;
                        self.lane_tail_entered_ms[top_idx] = end_ms;
                        self.lane_exit_ms[top_idx] = end_ms;
                        self.store.track_index[i] = lane_idx as i32;
                        if i < self.store.fixed_bottom.len() {
                            self.store.fixed_bottom[i] = 1;
                        }
                        assigned_count += 1;
                    } else if let Some((lane_idx, new_dur, tail_enter_offset_ms)) = rolling_choice {
                        let new_end = start_ms.saturating_add(new_dur);
                        self.store.effective_duration_ms[i] = new_dur;
                        self.store.end_ms[i] = new_end;
                        if new_dur > self.max_duration_ms {
                            self.max_duration_ms = new_dur;
                        }
                        self.lane_tail_entered_ms[lane_idx] =
                            start_ms.saturating_add(tail_enter_offset_ms);
                        self.lane_exit_ms[lane_idx] = new_end;
                        self.store.track_index[i] = lane_idx as i32;
                        if i < self.store.display_mode.len() {
                            self.store.display_mode[i] = MODE_ROLLING;
                        }
                        assigned_count += 1;
                    } else {
                        self.store.filter_flags[i] |= FILTER_DENSITY;
                    }
                }
                MODE_BOTTOM => {
                    // 底部第 lane_idx 条（自底向上）对应自顶向下的 total_lanes-1-lane_idx 号轨道.
                    let lane_len = self.lane_tail_entered_ms.len();
                    let mut chosen = None;
                    for lane_idx in 0..bottom_lane_count.min(lane_len) {
                        let top_idx = lane_len - 1 - lane_idx;
                        if self.lane_exit_ms[top_idx].saturating_add(FIXED_LANE_GAP_MS) <= start_ms {
                            chosen = Some(lane_idx);
                            break;
                        }
                    }
                    if let Some(lane_idx) = chosen {
                        let top_idx = lane_len - 1 - lane_idx;
                        self.lane_tail_entered_ms[top_idx] = end_ms;
                        self.lane_exit_ms[top_idx] = end_ms;
                        self.store.track_index[i] = lane_idx as i32;
                        assigned_count += 1;
                    } else {
                        self.store.filter_flags[i] |= FILTER_DENSITY;
                    }
                }
                MODE_ADVANCED => {
                    self.store.track_index[i] = 0;
                    assigned_count += 1;
                }
                _ => {}
            }
        }

        self.publish_layout_snapshot(seek_ms, assigned_count);
        assigned_count
    }

    /// 二分查找当前时刻 `current_ms` 可见窗口，输出 `DanmakuRenderCommand` 列表。
    pub fn query_visible(
        &self,
        current_ms: u32,
        output: &mut [DanmakuRenderCommand],
    ) -> Result<usize, i64> {
        let n = self.store.len();
        if n == 0 {
            return Ok(0);
        }

        let hi = self.store.start_ms.partition_point(|&s| s <= current_ms);
        let min_start = current_ms.saturating_sub(self.max_duration_ms);
        let lo = self.store.start_ms[..hi].partition_point(|&s| s < min_start);

        let viewport_w = self.config.viewport_width.max(1.0);
        let viewport_h = self.config.viewport_height.max(1.0);
        let lane_h = self.effective_lane_height();
        let opacity = self.config.text_opacity.clamp(0.0, 1.0);

        let mut written = 0usize;
        for i in lo..hi {
            if self.store.filter_flags[i] != 0 {
                continue;
            }
            if current_ms >= self.store.end_ms[i] {
                continue;
            }
            let track = self.store.track_index[i];
            if track < 0 {
                continue;
            }

            let start_ms = self.store.start_ms[i];
            let dur_ms = self.store.effective_duration_ms[i].max(1);
            let elapsed_ms = (current_ms - start_ms) as f32;
            let progress = (elapsed_ms / dur_ms as f32).clamp(0.0, 1.0);
            let w = self.effective_width(i);
            let h = self.effective_height(i);
            let mode = if self.store.display_mode.get(i).copied().unwrap_or(0) != 0 {
                self.store.display_mode[i]
            } else {
                self.store.mode[i]
            };

            let (x, y, alpha, visible) = match mode {
                MODE_ROLLING => {
                    let x = viewport_w - (viewport_w + w) * progress;
                    let y = track as f32 * lane_h;
                    (x, y, opacity, 1u8)
                }
                MODE_REVERSE_ROLLING => {
                    let x = -w + (viewport_w + w) * progress;
                    let y = track as f32 * lane_h;
                    (x, y, opacity, 1u8)
                }
                MODE_TOP => {
                    let x = (viewport_w - w) * 0.5;
                    let on_bottom = self.store.fixed_bottom.get(i).copied().unwrap_or(0) != 0;
                    let y = if on_bottom {
                        (viewport_h - (track + 1) as f32 * lane_h).max(0.0)
                    } else {
                        track as f32 * lane_h
                    };
                    (x, y, opacity, 1u8)
                }
                MODE_BOTTOM => {
                    let x = (viewport_w - w) * 0.5;
                    let y = (viewport_h - (track + 1) as f32 * lane_h).max(0.0);
                    (x, y, opacity, 1u8)
                }
                MODE_ADVANCED => {
                    if let Some(adv) = self.store.advanced_params.get(&(i as u32)) {
                        let st = eval_advanced_inner(adv, elapsed_ms as f64);
                        let px = if adv.start_x <= 1.0 && adv.end_x <= 1.0 {
                            st.x * viewport_w
                        } else {
                            st.x
                        };
                        let py = if adv.start_y <= 1.0 && adv.end_y <= 1.0 {
                            st.y * viewport_h
                        } else {
                            st.y
                        };
                        (px, py, (st.alpha * opacity).clamp(0.0, 1.0), st.visible)
                    } else {
                        (0.0, 0.0, opacity, 1u8)
                    }
                }
                _ => continue,
            };

            if visible == 0 {
                continue;
            }

            if written >= output.len() {
                return Err(ERR_CAPACITY);
            }

            output[written] = DanmakuRenderCommand {
                source_index: self.store.source_index[i],
                track_index: track,
                x,
                y,
                alpha,
                width: w,
                height: h,
                mode,
                visible,
                _pad: [0; 2],
            };
            written += 1;
        }

        Ok(written)
    }
}

/// 无状态批量预处理：排序 + 可选 20s 去重 + 模式/屏蔽词/屏蔽颜色过滤 +
/// 同屏密度上限 + 有效时长/宽度 + 轨道分配，一次算完。
///
/// 这是 `set_config` + `load_batch` + `rebuild_tracks` 的组合入口，
/// 供只需要一批预处理结果、不需要持久化引擎句柄的调用方使用。
/// 输出包含去重后的全部条目（含被过滤的），`filter_flags == 0 && track_index >= 0`
/// 才是最终可显示的条目。输出条数超过 `output.len()` 时返回 [`ERR_CAPACITY`]。
pub fn preprocess_batch(
    items: &[DanmakuNativeInput],
    config: &DanmakuEngineConfig,
    keyword_hashes: &[u64],
    blocked_colors: &[u32],
    merge_duplicates: bool,
    seek_ms: u32,
    output: &mut [DanmakuPreprocessResult],
) -> Result<usize, i64> {
    let mut engine = BiliDanmakuEngine::new();
    engine.set_config(*config, keyword_hashes, blocked_colors);
    engine.load_batch(items, merge_duplicates);
    engine.rebuild_tracks(seek_ms);

    let count = engine.store.len();
    if count > output.len() {
        return Err(ERR_CAPACITY);
    }
    for i in 0..count {
        output[i] = DanmakuPreprocessResult {
            source_index: engine.store.source_index[i],
            start_ms: engine.store.start_ms[i],
            duplicate_count: engine.store.duplicate_count[i],
            effective_duration_ms: engine.store.effective_duration_ms[i],
            effective_width: engine.effective_width(i),
            effective_height: engine.effective_height(i),
            track_index: engine.store.track_index[i],
            mode: engine.store.mode[i],
            filter_flags: engine.store.filter_flags[i],
            _pad: [0; 2],
        };
    }
    Ok(count)
}

#[inline]
fn is_mergeable_mode(mode: u8) -> bool {
    mode == MODE_ROLLING || mode == MODE_TOP || mode == MODE_BOTTOM
}

thread_local! {
    static SCRATCH_INPUT: RefCell<Vec<DanmakuNativeInput>> = const { RefCell::new(Vec::new()) };
}

/// pakku 风格的「同文本 / 近文本」合并：按起始时间排好序的一批弹幕，时间窗内文本完全相同，
/// 或 2-gram 余弦相似度达到阈值的，并到最早的那一条上（`duplicate_count` 累加）。
///
/// 文本由调用方以「拼接的 UTF-8 字节 + 每条长度偏移」传入（`text_offsets` 长 `len + 1`）。
/// 归一化规则：
/// - 首尾空白去掉；
/// - `same_type` 打开时，纯重复的「2333…」「666…」「fff…」「hhh…」（含大小写变体）
///   统一归到 `pakku:2/6/f/h` 同类；
/// - 其余按字节 2-gram 词频向量算余弦相似度。
fn danmaku_text_bigrams(text: &str) -> Vec<(u32, u32)> {
    let bytes = text.as_bytes();
    let mut grams: Vec<u32> = Vec::with_capacity(bytes.len().saturating_sub(1));
    if bytes.len() >= 2 {
        for w in bytes.windows(2) {
            grams.push(((w[0] as u32) << 8) | w[1] as u32);
        }
    } else if bytes.len() == 1 {
        grams.push(bytes[0] as u32);
    }
    grams.sort_unstable();
    let mut counts: Vec<(u32, u32)> = Vec::with_capacity(grams.len());
    for g in grams {
        if let Some(last) = counts.last_mut() {
            if last.0 == g {
                last.1 += 1;
                continue;
            }
        }
        counts.push((g, 1));
    }
    counts
}

fn danmaku_normalize_text(text: &str, same_type: bool) -> String {
    let trimmed = text.trim();
    if same_type {
        let mut chars = trimmed.chars();
        if let Some(first) = chars.next() {
            let lower = first.to_ascii_lowercase();
            if matches!(lower, '2' | '6' | 'f' | 'h')
                && chars.clone().all(|c| c == first)
                && trimmed.len() >= 2
            {
                return format!("pakku:{lower}");
            }
        }
    }
    trimmed.to_string()
}

fn danmaku_cosine(a: &[(u32, u32)], b: &[(u32, u32)]) -> f32 {
    let (mut i, mut j) = (0usize, 0usize);
    let mut dot = 0f64;
    let mut na = 0f64;
    let mut nb = 0f64;
    while i < a.len() && j < b.len() {
        if a[i].0 == b[j].0 {
            dot += a[i].1 as f64 * b[j].1 as f64;
            i += 1;
            j += 1;
        } else if a[i].0 < b[j].0 {
            i += 1;
        } else {
            j += 1;
        }
    }
    for (_, c) in a {
        na += *c as f64 * *c as f64;
    }
    for (_, c) in b {
        nb += *c as f64 * *c as f64;
    }
    if na == 0.0 || nb == 0.0 {
        return 0.0;
    }
    (dot / (na.sqrt() * nb.sqrt())) as f32
}

/// 合并结果（保留的条目按输入顺序）。返回保留条数；`Err(code)` 为错误码。
/// `group_out` 非 `None` 时，为每个输入下标 `i` 写入其归入的保留代表下标 `k`（`0..kept`）。
pub unsafe fn merge_similar_sorted_with_groups_into(
    items: &[DanmakuNativeInput],
    texts: &[&str],
    window_ms: u32,
    threshold: f32,
    same_type: bool,
    output: &mut [DanmakuBatchResult],
    mut group_out: Option<&mut [u32]>,
) -> Result<usize, i64> {
    let len = items.len();
    if texts.len() != len {
        return Err(ERR_INVALID_ARG);
    }
    if len == 0 {
        return Ok(0);
    }
    if output.len() < len {
        return Err(ERR_CAPACITY);
    }
    if let Some(ref g) = group_out {
        if g.len() < len {
            return Err(ERR_CAPACITY);
        }
    }

    let normalized: Vec<String> = texts
        .iter()
        .map(|t| danmaku_normalize_text(t, same_type))
        .collect();
    let grams: Vec<Vec<(u32, u32)>> = normalized.iter().map(|t| danmaku_text_bigrams(t)).collect();

    let mut kept: Vec<usize> = Vec::with_capacity(len);
    let mut counts: Vec<u32> = Vec::with_capacity(len);

    for i in 0..len {
        let start = items[i].start_ms;
        let mut merged_idx: Option<usize> = None;
        // 只在这个时间窗内的代表里找（按开始时间回扫）
        for k in (0..kept.len()).rev() {
            let r = kept[k];
            if start < items[r].start_ms {
                continue;
            }
            if start - items[r].start_ms > window_ms {
                break;
            }
            let same = normalized[i] == normalized[r]
                || (threshold > 0.0 && danmaku_cosine(&grams[i], &grams[r]) >= threshold);
            if same {
                counts[k] = counts[k].saturating_add(1);
                merged_idx = Some(k);
                break;
            }
        }
        let assigned_k = match merged_idx {
            Some(k) => k,
            None => {
                let k = kept.len();
                kept.push(i);
                counts.push(1);
                k
            }
        };
        if let Some(ref mut g) = group_out {
            g[i] = assigned_k as u32;
        }
    }

    for (out_idx, &r) in kept.iter().enumerate() {
        output[out_idx] = DanmakuBatchResult {
            source_index: items[r].source_index,
            start_ms: items[r].start_ms,
            duplicate_count: counts[out_idx],
            mode: items[r].mode,
            _pad: [0; 3],
        };
    }
    Ok(kept.len())
}

/// 合并结果（保留的条目按输入顺序）。返回保留条数；`Err(code)` 为错误码。
pub unsafe fn merge_similar_sorted_into(
    items: &[DanmakuNativeInput],
    texts: &[&str],
    window_ms: u32,
    threshold: f32,
    same_type: bool,
    output: &mut [DanmakuBatchResult],
) -> Result<usize, i64> {
    merge_similar_sorted_with_groups_into(
        items,
        texts,
        window_ms,
        threshold,
        same_type,
        output,
        None,
    )
}

/// 无状态批量排序 + 20,000ms 滑动窗口去重合并。
pub fn merge_duplicates_sorted_into(
    items: &[DanmakuNativeInput],
    merge_duplicates: bool,
    output: &mut [DanmakuBatchResult],
) -> Result<usize, i64> {
    if items.is_empty() {
        return Ok(0);
    }

    SCRATCH_INPUT.with(|scratch| {
        let mut sorted = scratch.borrow_mut();
        sorted.clear();
        sorted.extend_from_slice(items);
        sorted.sort_unstable_by_key(|x| (x.start_ms, x.id, x.source_index));

        if !merge_duplicates {
            if sorted.len() > output.len() {
                return Err(ERR_CAPACITY);
            }
            for (i, item) in sorted.iter().enumerate() {
                output[i] = DanmakuBatchResult {
                    source_index: item.source_index,
                    start_ms: item.start_ms,
                    duplicate_count: 1,
                    mode: item.mode,
                    _pad: [0; 3],
                };
            }
            return Ok(sorted.len());
        }

        let mut last_rep: FastHashMap<u64, usize> =
            FastHashMap::with_capacity_and_hasher(sorted.len().min(8192), Default::default());
        let mut written = 0usize;

        for item in sorted.iter() {
            if is_mergeable_mode(item.mode) && (item.flags & INPUT_FLAG_NO_MERGE) == 0 {
                if let Some(&rep_idx) = last_rep.get(&item.text_hash) {
                    let rep_start = output[rep_idx].start_ms;
                    if item.start_ms.saturating_sub(rep_start) <= DUPLICATE_MERGE_WINDOW_MS {
                        output[rep_idx].duplicate_count =
                            output[rep_idx].duplicate_count.saturating_add(1);
                        continue;
                    }
                }
                if written >= output.len() {
                    return Err(ERR_CAPACITY);
                }
                output[written] = DanmakuBatchResult {
                    source_index: item.source_index,
                    start_ms: item.start_ms,
                    duplicate_count: 1,
                    mode: item.mode,
                    _pad: [0; 3],
                };
                last_rep.insert(item.text_hash, written);
                written += 1;
            } else {
                if written >= output.len() {
                    return Err(ERR_CAPACITY);
                }
                output[written] = DanmakuBatchResult {
                    source_index: item.source_index,
                    start_ms: item.start_ms,
                    duplicate_count: 1,
                    mode: item.mode,
                    _pad: [0; 3],
                };
                written += 1;
            }
        }

        Ok(written)
    })
}

/// 密度曲线分桶：统计有效弹幕落在各 `bucket_ms` 桶中的数量，返回有效桶数（`last_bucket + 1`）。
pub fn compute_density_buckets(
    start_ms: &[u32],
    bucket_ms: u32,
    max_supported_ms: u32,
    buckets_out: &mut [u32],
) -> Result<(usize, u32), i64> {
    if bucket_ms == 0 {
        return Err(ERR_INVALID_ARG);
    }
    if start_ms.is_empty() {
        return Ok((0, 0));
    }

    let max_bucket_count = (max_supported_ms / bucket_ms) as usize + 1;
    let zero_len = buckets_out.len().min(max_bucket_count);
    buckets_out[..zero_len].fill(0);

    let mut last_bucket: isize = -1;
    let mut total: u32 = 0;

    for &ms in start_ms {
        if ms > max_supported_ms {
            continue;
        }
        let bucket = (ms / bucket_ms) as usize;
        if bucket >= buckets_out.len() {
            return Err(ERR_CAPACITY);
        }
        buckets_out[bucket] = buckets_out[bucket].saturating_add(1);
        total = total.saturating_add(1);
        if bucket as isize > last_bucket {
            last_bucket = bucket as isize;
        }
    }

    let active_buckets = if last_bucket < 0 {
        0
    } else {
        (last_bucket + 1) as usize
    };
    Ok((active_buckets, total))
}

/// 高级弹幕平移与透明度线性插值。
#[inline]
pub fn eval_advanced_inner(params: &AdvancedDanmakuParams, elapsed_ms: f64) -> AdvancedDanmakuState {
    if !elapsed_ms.is_finite() || elapsed_ms < 0.0 || params.duration_ms == 0 {
        return AdvancedDanmakuState {
            x: params.start_x,
            y: params.start_y,
            alpha: 0.0,
            visible: 0,
            _pad: [0; 3],
        };
    }

    if elapsed_ms >= params.duration_ms as f64 {
        return AdvancedDanmakuState {
            x: params.end_x,
            y: params.end_y,
            alpha: 0.0,
            visible: 0,
            _pad: [0; 3],
        };
    }

    let trans_delay = params.trans_delay_ms as f64;
    let t_pos = if elapsed_ms <= trans_delay {
        0.0f64
    } else if params.trans_duration_ms == 0 {
        1.0f64
    } else {
        ((elapsed_ms - trans_delay) / params.trans_duration_ms as f64).clamp(0.0, 1.0)
    };

    let alpha_delay = params.alpha_delay_ms as f64;
    let t_alpha = if elapsed_ms <= alpha_delay {
        0.0f64
    } else if params.alpha_duration_ms == 0 {
        1.0f64
    } else {
        ((elapsed_ms - alpha_delay) / params.alpha_duration_ms as f64).clamp(0.0, 1.0)
    };

    let x = params.start_x + (params.end_x - params.start_x) * (t_pos as f32);
    let y = params.start_y + (params.end_y - params.start_y) * (t_pos as f32);
    let alpha = (params.start_alpha + (params.end_alpha - params.start_alpha) * (t_alpha as f32))
        .clamp(0.0, 1.0);

    AdvancedDanmakuState {
        x,
        y,
        alpha,
        visible: 1,
        _pad: [0; 3],
    }
}

#[inline]
fn guard<F: FnOnce() -> i64>(body: F) -> i64 {
    match catch_unwind(AssertUnwindSafe(body)) {
        Ok(code) => code,
        Err(_) => ERR_PANIC,
    }
}

#[inline]
fn guard_ptr<T, F: FnOnce() -> *mut T>(body: F) -> *mut T {
    match catch_unwind(AssertUnwindSafe(body)) {
        Ok(ptr) => ptr,
        Err(_) => core::ptr::null_mut(),
    }
}

/// 弹幕引擎子模块 ABI 版本。
/// - v2：`bili_danmaku_merge_similar_sorted` 新增 `same_type: u8` 参数（eaf6a5d），
///   防止新版托管端误加载旧版 DLL 时因签名不一致导致栈/寄存器参数错位。
#[no_mangle]
pub extern "C" fn bili_danmaku_abi_version() -> u32 {
    2
}

/// 创建持久化弹幕计算引擎实例；调用方负责在结束时调用 [`bili_danmaku_engine_destroy`]。
#[no_mangle]
pub extern "C" fn bili_danmaku_engine_create() -> *mut BiliDanmakuEngine {
    guard_ptr(|| Box::into_raw(Box::new(BiliDanmakuEngine::new())))
}

/// 销毁弹幕计算引擎实例（允许传 null，安全空操作）。
///
/// # Safety
/// `engine` 必须是由 [`bili_danmaku_engine_create`] 返回的有效指针或 null，且不得重复释放。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_destroy(engine: *mut BiliDanmakuEngine) {
    if engine.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        drop(Box::from_raw(engine));
    }));
}

/// 清空引擎内全部弹幕与轨道状态。
///
/// # Safety
/// `engine` 必须指向有效的 [`BiliDanmakuEngine`]。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_clear(engine: *mut BiliDanmakuEngine) -> i64 {
    if engine.is_null() {
        return ERR_NULL;
    }
    guard(|| {
        (*engine).clear();
        0
    })
}

/// 返回当前引擎内保留的弹幕总数。
///
/// # Safety
/// `engine` 必须指向有效的 [`BiliDanmakuEngine`]。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_item_count(engine: *const BiliDanmakuEngine) -> i64 {
    if engine.is_null() {
        return ERR_NULL;
    }
    guard(|| (*engine).store.len() as i64)
}

/// 装载一批弹幕到持久化引擎：排序、可选 20s 去重合并、过滤并初始化轨道。
///
/// # Safety
/// `engine` 必须有效；当 `len > 0` 时 `items` 必须指向至少 `len` 个 [`DanmakuNativeInput`]。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_load_batch(
    engine: *mut BiliDanmakuEngine,
    items: *const DanmakuNativeInput,
    len: usize,
    merge_duplicates: u8,
) -> i64 {
    if engine.is_null() || (len > 0 && items.is_null()) {
        return ERR_NULL;
    }
    let slice = if len == 0 {
        &[]
    } else {
        slice::from_raw_parts(items, len)
    };
    guard(|| (*engine).load_batch(slice, merge_duplicates != 0) as i64)
}

/// 无状态批量预处理入口（一次调用完成排序、可选 20s 去重、过滤、时长/宽度与轨道分配）。
///
/// 等价于「create → set_config → load_batch → rebuild_tracks(seek_ms) → 读结果」，
/// 但不创建持久句柄。`source_index` 由调用方在输入里给出，结果里原样带回。
/// 返回写入 `output` 的条目数（去重后的全部条目，含被过滤的；`filter_flags == 0 &&
/// track_index >= 0` 才是可显示条目）；输出容量不足返回 `-2`，其余负数为错误码。
///
/// # Safety
/// 当 `len > 0` 时 `items` 必须指向至少 `len` 个 [`DanmakuNativeInput`]；
/// `config` 非空；长度 > 0 时 `keyword_hashes` / `blocked_colors` 必须有效；
/// `output_cap > 0` 时 `output` 必须指向至少 `output_cap` 个可写 [`DanmakuPreprocessResult`]。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_preprocess_batch(
    items: *const DanmakuNativeInput,
    len: usize,
    config: *const DanmakuEngineConfig,
    keyword_hashes: *const u64,
    keyword_len: usize,
    blocked_colors: *const u32,
    blocked_color_len: usize,
    merge_duplicates: u8,
    seek_ms: u32,
    output: *mut DanmakuPreprocessResult,
    output_cap: usize,
) -> i64 {
    if (len > 0 && items.is_null())
        || config.is_null()
        || (keyword_len > 0 && keyword_hashes.is_null())
        || (blocked_color_len > 0 && blocked_colors.is_null())
        || (output_cap > 0 && output.is_null())
    {
        return ERR_NULL;
    }
    let input = if len == 0 {
        &[]
    } else {
        slice::from_raw_parts(items, len)
    };
    let keywords = if keyword_len == 0 {
        &[]
    } else {
        slice::from_raw_parts(keyword_hashes, keyword_len)
    };
    let colors = if blocked_color_len == 0 {
        &[]
    } else {
        slice::from_raw_parts(blocked_colors, blocked_color_len)
    };
    let out = if output_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(output, output_cap)
    };
    guard(|| {
        match preprocess_batch(
            input,
            &*config,
            keywords,
            colors,
            merge_duplicates != 0,
            seek_ms,
            out,
        ) {
            Ok(count) => count as i64,
            Err(code) => code,
        }
    })
}

/// 更新引擎配置（画布尺寸、速度、区域比例、密度、启用模式、屏蔽关键词哈希与屏蔽颜色）。
///
/// 配置更新后会立即重算过滤标记、有效时长，并在 `last_seek_ms` 上重建轨道
/// （等价于调用方再调一次 `bili_danmaku_engine_rebuild_tracks`）。
///
/// # Safety
/// `engine` 与 `config` 必须非空；当长度 > 0 时对应指针必须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_set_config(
    engine: *mut BiliDanmakuEngine,
    config: *const DanmakuEngineConfig,
    keyword_hashes: *const u64,
    keyword_len: usize,
    blocked_colors: *const u32,
    blocked_color_len: usize,
) -> i64 {
    if engine.is_null()
        || config.is_null()
        || (keyword_len > 0 && keyword_hashes.is_null())
        || (blocked_color_len > 0 && blocked_colors.is_null())
    {
        return ERR_NULL;
    }
    let kw = if keyword_len == 0 {
        &[]
    } else {
        slice::from_raw_parts(keyword_hashes, keyword_len)
    };
    let colors = if blocked_color_len == 0 {
        &[]
    } else {
        slice::from_raw_parts(blocked_colors, blocked_color_len)
    };
    guard(|| {
        (*engine).set_config(*config, kw, colors);
        0
    })
}

/// 为引擎内已排序条目附加高级弹幕插值参数（按 `item_indices` 指定存储索引）。
///
/// # Safety
/// `engine` 必须有效；当 `len > 0` 时 `item_indices` 与 `params` 必须指向至少 `len` 个元素。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_set_advanced_params(
    engine: *mut BiliDanmakuEngine,
    item_indices: *const u32,
    params: *const AdvancedDanmakuParams,
    len: usize,
) -> i64 {
    if engine.is_null() || (len > 0 && (item_indices.is_null() || params.is_null())) {
        return ERR_NULL;
    }
    if len == 0 {
        return 0;
    }
    let idx_slice = slice::from_raw_parts(item_indices, len);
    let param_slice = slice::from_raw_parts(params, len);
    guard(|| {
        let eng = &mut *engine;
        let total = eng.store.len();
        for (&idx, &p) in idx_slice.iter().zip(param_slice.iter()) {
            if (idx as usize) < total {
                eng.store.advanced_params.insert(idx, p);
            }
        }
        0
    })
}

/// 从 `seek_ms` 重建弹幕轨道并返回成功分配轨道的条目数。
///
/// # Safety
/// `engine` 必须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_rebuild_tracks(
    engine: *mut BiliDanmakuEngine,
    seek_ms: u32,
) -> i64 {
    if engine.is_null() {
        return ERR_NULL;
    }
    guard(|| (*engine).rebuild_tracks(seek_ms) as i64)
}

/// Seek 到目标时间戳并重建当前时间窗口及后续轨道（与 [`bili_danmaku_engine_rebuild_tracks`] 等价）。
///
/// # Safety
/// `engine` 必须有效。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_seek(
    engine: *mut BiliDanmakuEngine,
    seek_ms: u32,
) -> i64 {
    bili_danmaku_engine_rebuild_tracks(engine, seek_ms)
}

/// 查询 `current_ms` 时刻的可见弹幕并输出平铺 [`DanmakuRenderCommand`] 缓冲区。
///
/// # Safety
/// `engine` 必须有效；当 `output_cap > 0` 时 `output` 必须指向至少 `output_cap` 个可写元素。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_query_visible(
    engine: *const BiliDanmakuEngine,
    current_ms: u32,
    output: *mut DanmakuRenderCommand,
    output_cap: usize,
) -> i64 {
    if engine.is_null() || (output_cap > 0 && output.is_null()) {
        return ERR_NULL;
    }
    let out = if output_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(output, output_cap)
    };
    guard(|| match (*engine).query_visible(current_ms, out) {
        Ok(n) => n as i64,
        Err(code) => code,
    })
}

/// 读取引擎内已去重排序的结果条目（用于验证或托管侧同步构建）。
///
/// # Safety
/// `engine` 必须有效；当 `output_cap > 0` 时 `output` 必须指向至少 `output_cap` 个元素。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_get_items(
    engine: *const BiliDanmakuEngine,
    output: *mut DanmakuBatchResult,
    output_cap: usize,
) -> i64 {
    if engine.is_null() || (output_cap > 0 && output.is_null()) {
        return ERR_NULL;
    }
    guard(|| {
        let eng = &*engine;
        let n = eng.store.len();
        if n > output_cap {
            return ERR_CAPACITY;
        }
        if n == 0 {
            return 0;
        }
        let out = slice::from_raw_parts_mut(output, output_cap);
        for i in 0..n {
            out[i] = DanmakuBatchResult {
                source_index: eng.store.source_index[i],
                start_ms: eng.store.start_ms[i],
                duplicate_count: eng.store.duplicate_count[i],
                mode: eng.store.mode[i],
                _pad: [0; 3],
            };
        }
        n as i64
    })
}

/// 与 C# `DanmakuLayoutSnapshot` 逐字段对齐的 POD 快照（40 字节，`#[repr(C)]`）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct DanmakuLayoutSnapshotC {
    pub epoch: u64,
    pub seek_ms: u32,
    pub assigned_count: u32,
    pub max_duration_ms: u32,
    pub active_lane_height: f32,
    pub viewport_width: f32,
    pub viewport_height: f32,
    pub text_opacity: f32,
    pub _pad: u32,
}

/// 跨 FFI 独立持有三缓冲消费端所有权的不透明句柄（底层经 `Arc` 与引擎解耦，释放顺序无关）。
pub struct BiliDanmakuLayoutReader {
    inner: TripleBufferReader<DanmakuLayoutSnapshot>,
}

/// 从引擎取走唯一的布局快照三缓冲消费端。
/// 若 `engine` 为空或消费端已被取走，返回空指针。
///
/// # Safety
/// `engine` 为空或必须指向由 `bili_danmaku_engine_create` 创建且尚未销毁的有效实例。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_take_layout_reader(
    engine: *mut BiliDanmakuEngine,
) -> *mut BiliDanmakuLayoutReader {
    if engine.is_null() {
        return std::ptr::null_mut();
    }
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let eng = &mut *engine;
        match eng.take_layout_reader() {
            Some(inner) => Box::into_raw(Box::new(BiliDanmakuLayoutReader { inner })),
            None => std::ptr::null_mut(),
        }
    }));
    result.unwrap_or(std::ptr::null_mut())
}

/// 无锁读取最新不可撕裂的布局快照。
/// 返回 `1` 表示读取到新发布快照并已写入 `out_snapshot`；返回 `0` 表示暂无新快照；
/// 参数为空时返回 `ERR_NULL`。
///
/// # Safety
/// `reader` 与 `out_snapshot` 非空且分别指向有效实例与可写 `DanmakuLayoutSnapshotC` 内存。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_layout_reader_try_read(
    reader: *mut BiliDanmakuLayoutReader,
    out_snapshot: *mut DanmakuLayoutSnapshotC,
) -> i32 {
    if reader.is_null() || out_snapshot.is_null() {
        return ERR_NULL as i32;
    }
    guard(|| {
        let reader_ref = &mut *reader;
        if !reader_ref.inner.try_acquire_latest() {
            return 0;
        }
        let snap = *reader_ref.inner.current();
        *out_snapshot = DanmakuLayoutSnapshotC {
            epoch: snap.epoch,
            seek_ms: snap.seek_ms,
            assigned_count: snap.assigned_count.min(u32::MAX as usize) as u32,
            max_duration_ms: snap.max_duration_ms,
            active_lane_height: snap.active_lane_height,
            viewport_width: snap.viewport_width,
            viewport_height: snap.viewport_height,
            text_opacity: snap.text_opacity,
            _pad: 0,
        };
        1
    }) as i32
}

/// 销毁由 `bili_danmaku_engine_take_layout_reader` 返回的消费端句柄（空指针安全）。
///
/// # Safety
/// `reader` 必须为空指针，或由 `bili_danmaku_engine_take_layout_reader` 返回且尚未销毁。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_layout_reader_destroy(
    reader: *mut BiliDanmakuLayoutReader,
) {
    if !reader.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            drop(Box::from_raw(reader));
        }));
    }
}

/// 与 C# `DanmakuFrameMeta` 逐字段对齐的渲染帧头（24 字节，`#[repr(C)]`）。
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct DanmakuFrameMetaC {
    pub frame_seq: u64,
    pub layout_epoch: u64,
    pub play_ms: u32,
    pub visible_count: u32,
}

/// 跨 FFI 独立持有完整渲染帧三缓冲消费端的不透明句柄（底层经 `Arc` 与引擎解耦，释放顺序无关）。
pub struct BiliDanmakuFrameReader {
    inner: TripleBufferReader<DanmakuRenderFrame>,
}

/// 在 Rust 侧独占槽位中生成 `current_ms` 的完整渲染帧并原子发布到三缓冲邮箱。
///
/// # Safety
/// `engine` 必须指向由 `bili_danmaku_engine_create` 创建且尚未销毁的有效实例。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_publish_render_frame(
    engine: *mut BiliDanmakuEngine,
    current_ms: u32,
) -> i64 {
    if engine.is_null() {
        return ERR_NULL;
    }
    guard(|| {
        let eng = &mut *engine;
        eng.publish_render_frame(current_ms) as i64
    })
}

/// 从引擎取走唯一的完整渲染帧三缓冲消费端。
/// 若 `engine` 为空或消费端已被取走，返回空指针。
///
/// # Safety
/// `engine` 为空或必须指向由 `bili_danmaku_engine_create` 创建且尚未销毁的有效实例。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_engine_take_frame_reader(
    engine: *mut BiliDanmakuEngine,
) -> *mut BiliDanmakuFrameReader {
    if engine.is_null() {
        return std::ptr::null_mut();
    }
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let eng = &mut *engine;
        match eng.take_frame_reader() {
            Some(inner) => Box::into_raw(Box::new(BiliDanmakuFrameReader { inner })),
            None => std::ptr::null_mut(),
        }
    }));
    result.unwrap_or(std::ptr::null_mut())
}

/// 无锁获取最新完整渲染帧并拷入调用方提供的 `out_cmds` 缓冲。
/// - 返回 `1`：获取到新帧并已完整写入 `out_meta` 与 `out_cmds[..visible_count]`。
/// - 返回 `0`：暂无新帧发布。
/// - 返回 `ERR_CAPACITY`：新帧已原子取得并写入 `out_meta.visible_count`（不丢帧），
///   调用方扩容后应调用 `bili_danmaku_frame_reader_copy_current` 完成拷贝。
///
/// # Safety
/// `reader` 与 `out_meta` 非空；当 `out_cap > 0` 时 `out_cmds` 必须至少可写 `out_cap` 个元素。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_frame_reader_try_acquire(
    reader: *mut BiliDanmakuFrameReader,
    out_meta: *mut DanmakuFrameMetaC,
    out_cmds: *mut DanmakuRenderCommand,
    out_cap: usize,
) -> i32 {
    if reader.is_null() || out_meta.is_null() || (out_cap > 0 && out_cmds.is_null()) {
        return ERR_NULL as i32;
    }
    guard(|| {
        let reader_ref = &mut *reader;
        if !reader_ref.inner.try_acquire_latest() {
            return 0;
        }
        let frame = reader_ref.inner.current();
        let count = frame.commands.len();
        *out_meta = DanmakuFrameMetaC {
            frame_seq: frame.frame_seq,
            layout_epoch: frame.layout_epoch,
            play_ms: frame.play_ms,
            visible_count: count.min(u32::MAX as usize) as u32,
        };
        if count > out_cap {
            return ERR_CAPACITY;
        }
        if count > 0 {
            let out = slice::from_raw_parts_mut(out_cmds, count);
            out.copy_from_slice(&frame.commands);
        }
        1
    }) as i32
}

/// 将消费端当前已持有槽位中的渲染帧重新拷入更大的 `out_cmds` 缓冲（用于 `ERR_CAPACITY` 扩容重试）。
///
/// # Safety
/// `reader` 与 `out_meta` 非空；当 `out_cap > 0` 时 `out_cmds` 必须至少可写 `out_cap` 个元素。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_frame_reader_copy_current(
    reader: *const BiliDanmakuFrameReader,
    out_meta: *mut DanmakuFrameMetaC,
    out_cmds: *mut DanmakuRenderCommand,
    out_cap: usize,
) -> i32 {
    if reader.is_null() || out_meta.is_null() || (out_cap > 0 && out_cmds.is_null()) {
        return ERR_NULL as i32;
    }
    guard(|| {
        let frame = (*reader).inner.current();
        let count = frame.commands.len();
        *out_meta = DanmakuFrameMetaC {
            frame_seq: frame.frame_seq,
            layout_epoch: frame.layout_epoch,
            play_ms: frame.play_ms,
            visible_count: count.min(u32::MAX as usize) as u32,
        };
        if count > out_cap {
            return ERR_CAPACITY;
        }
        if count > 0 {
            let out = slice::from_raw_parts_mut(out_cmds, count);
            out.copy_from_slice(&frame.commands);
        }
        1
    }) as i32
}

/// 销毁由 `bili_danmaku_engine_take_frame_reader` 返回的消费端句柄（空指针安全）。
///
/// # Safety
/// `reader` 必须为空指针，或由 `bili_danmaku_engine_take_frame_reader` 返回且尚未销毁。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_frame_reader_destroy(
    reader: *mut BiliDanmakuFrameReader,
) {
    if !reader.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            drop(Box::from_raw(reader));
        }));
    }
}

/// 无状态批量排序 + 20,000ms 滑动窗口去重合并。
///
/// # Safety
/// `items` 与 `output` 非空（当对应长度 > 0 时）；两块内存不得重叠。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_merge_duplicates_sorted(
    items: *const DanmakuNativeInput,
    len: usize,
    merge_duplicates: u8,
    output: *mut DanmakuBatchResult,
    output_cap: usize,
) -> i64 {
    if items.is_null() || output.is_null() {
        return ERR_NULL;
    }
    let input = slice::from_raw_parts(items, len);
    let out = slice::from_raw_parts_mut(output, output_cap);
    guard(|| match merge_duplicates_sorted_into(input, merge_duplicates != 0, out) {
        Ok(n) => n as i64,
        Err(code) => code,
    })
}

/// pakku 风格的近文本合并：输入已按 start_ms 排序，texts 是拼接的 UTF-8 字节，
/// text_offsets 长 len + 1（第 i 条文本是 texts[off[i]..off[i+1]]）。
/// `same_type != 0` 时启用「2333 / 666 / fff / hhh 纯重复视为同类」归一化。
/// 输出与 `bili_danmaku_merge_duplicates_sorted` 相同（DanmakuBatchResult 数组），返回保留条数。
///
/// # Safety
/// 指针有效且 lengths 一致；output 容量至少为 len。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_merge_similar_sorted(
    items: *const DanmakuNativeInput,
    len: usize,
    texts: *const u8,
    text_offsets: *const u32,
    window_ms: u32,
    threshold: f32,
    same_type: u8,
    output: *mut DanmakuBatchResult,
    output_cap: usize,
) -> i64 {
    if items.is_null() || texts.is_null() || text_offsets.is_null() || output.is_null() {
        return ERR_NULL;
    }
    let input = slice::from_raw_parts(items, len);
    let offsets = slice::from_raw_parts(text_offsets, len + 1);
    let total = *offsets.get(len).unwrap_or(&0) as usize;
    let blob = slice::from_raw_parts(texts, total);
    let out = slice::from_raw_parts_mut(output, output_cap);
    guard(|| {
        let mut strings: Vec<&str> = Vec::with_capacity(len);
        for i in 0..len {
            let a = offsets[i] as usize;
            let b = offsets[i + 1] as usize;
            if a > b || b > blob.len() {
                return ERR_INVALID_ARG;
            }
            strings.push(core::str::from_utf8(&blob[a..b]).unwrap_or(""));
        }
        match merge_similar_sorted_with_groups_into(
            input,
            &strings,
            window_ms,
            threshold,
            same_type != 0,
            out,
            None,
        ) {
            Ok(n) => n as i64,
            Err(code) => code,
        }
    })
}

/// pakku 风格近文本合并扩展版：额外通过 `group_out`（长度 >= `len`，可为 null）
/// 输出每个输入条目归入的代表下标（`0..kept`），供上层按时间动态递增显示 `×1 → ×N`。
///
/// # Safety
/// 指针有效且长度一致；`output` 与非空 `group_out` 容量均至少为 `len`。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_merge_similar_sorted_ex(
    items: *const DanmakuNativeInput,
    len: usize,
    texts: *const u8,
    text_offsets: *const u32,
    window_ms: u32,
    threshold: f32,
    same_type: u8,
    output: *mut DanmakuBatchResult,
    output_cap: usize,
    group_out: *mut u32,
) -> i64 {
    if items.is_null() || texts.is_null() || text_offsets.is_null() || output.is_null() {
        return ERR_NULL;
    }
    let input = slice::from_raw_parts(items, len);
    let offsets = slice::from_raw_parts(text_offsets, len + 1);
    let total = *offsets.get(len).unwrap_or(&0) as usize;
    let blob = slice::from_raw_parts(texts, total);
    let out = slice::from_raw_parts_mut(output, output_cap);
    let mut groups = if group_out.is_null() {
        None
    } else {
        Some(slice::from_raw_parts_mut(group_out, len))
    };
    guard(|| {
        let mut strings: Vec<&str> = Vec::with_capacity(len);
        for i in 0..len {
            let a = offsets[i] as usize;
            let b = offsets[i + 1] as usize;
            if a > b || b > blob.len() {
                return ERR_INVALID_ARG;
            }
            strings.push(core::str::from_utf8(&blob[a..b]).unwrap_or(""));
        }
        match merge_similar_sorted_with_groups_into(
            input,
            &strings,
            window_ms,
            threshold,
            same_type != 0,
            out,
            groups.as_deref_mut(),
        ) {
            Ok(n) => n as i64,
            Err(code) => code,
        }
    })
}

/// 计算弹幕密度分桶：把 `start_ms` 累加进 `bucket_ms` 宽的桶，返回有效桶数（`last_bucket + 1`）。
///
/// # Safety
/// `start_ms` 与 `buckets_out` 指针有效，`total_valid_out` 可为 null 或有效可写指针。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_compute_density_curve(
    start_ms: *const u32,
    len: usize,
    bucket_ms: u32,
    max_supported_ms: u32,
    buckets_out: *mut u32,
    buckets_cap: usize,
    total_valid_out: *mut u32,
) -> i64 {
    if (len > 0 && start_ms.is_null()) || (buckets_cap > 0 && buckets_out.is_null()) {
        return ERR_NULL;
    }
    let input = if len == 0 {
        &[]
    } else {
        slice::from_raw_parts(start_ms, len)
    };
    let out = if buckets_cap == 0 {
        &mut []
    } else {
        slice::from_raw_parts_mut(buckets_out, buckets_cap)
    };
    guard(|| match compute_density_buckets(input, bucket_ms, max_supported_ms, out) {
        Ok((active, total)) => {
            if !total_valid_out.is_null() {
                *total_valid_out = total;
            }
            active as i64
        }
        Err(code) => code,
    })
}

/// 高级弹幕平移与透明度插值求值。
///
/// # Safety
/// `params` 与 `out_state` 必须非空。
#[no_mangle]
pub unsafe extern "C" fn bili_danmaku_eval_advanced(
    params: *const AdvancedDanmakuParams,
    elapsed_ms: f64,
    out_state: *mut AdvancedDanmakuState,
) -> i64 {
    if params.is_null() || out_state.is_null() {
        return ERR_NULL;
    }
    guard(|| {
        *out_state = eval_advanced_inner(&*params, elapsed_ms);
        0
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_input(
        source_index: u32,
        id: u64,
        start_ms: u32,
        mode: u8,
        text_hash: u64,
        width: f32,
    ) -> DanmakuNativeInput {
        DanmakuNativeInput {
            id,
            text_hash,
            source_index,
            start_ms,
            duration_ms: 0,
            color: 0xFFFFFF,
            font_size: 25.0,
            measured_width: width,
            measured_height: 30.0,
            mode,
            flags: INPUT_FLAG_HAS_OUTLINE | INPUT_FLAG_ALLOW_DENSITY,
            _pad: [0; 2],
        }
    }

    #[test]
    fn merge_duplicates_respects_20s_window_and_sorts() {
        let items = [
            make_input(0, 30, 25_000, MODE_ROLLING, 111, 100.0),
            make_input(1, 10, 5_000, MODE_ROLLING, 111, 100.0),
            make_input(2, 20, 12_000, MODE_ROLLING, 111, 100.0),
            make_input(3, 40, 26_000, MODE_ROLLING, 111, 100.0), // > 20s from 5_000 -> new rep
            make_input(4, 5, 5_000, MODE_REVERSE_ROLLING, 111, 100.0), // reverse mode not merged
            make_input(5, 1, 5_000, MODE_TOP, 222, 100.0),
            make_input(6, 2, 10_000, MODE_TOP, 222, 100.0),
        ];
        let mut out = vec![DanmakuBatchResult::default(); items.len()];
        let n = unsafe {
            bili_danmaku_merge_duplicates_sorted(
                items.as_ptr(),
                items.len(),
                1,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n, 4);
        let res = &out[..4];
        // Sorted order: (5000, id=1), (5000, id=5), (5000, id=10), (26000, id=40)
        assert_eq!(res[0].source_index, 5);
        assert_eq!(res[0].duplicate_count, 2);
        assert_eq!(res[1].source_index, 4);
        assert_eq!(res[1].duplicate_count, 1);
        assert_eq!(res[2].source_index, 1);
        assert_eq!(res[2].duplicate_count, 3);
        assert_eq!(res[3].source_index, 3);
        assert_eq!(res[3].duplicate_count, 1);
    }

    #[test]
    fn merge_duplicates_disabled_keeps_all_sorted() {
        let items = [
            make_input(0, 20, 10_000, MODE_ROLLING, 111, 100.0),
            make_input(1, 10, 5_000, MODE_ROLLING, 111, 100.0),
            make_input(2, 5, 5_000, MODE_ROLLING, 111, 100.0),
        ];
        let mut out = vec![DanmakuBatchResult::default(); items.len()];
        let n = unsafe {
            bili_danmaku_merge_duplicates_sorted(
                items.as_ptr(),
                items.len(),
                0,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n, 3);
        assert_eq!(out[0].source_index, 2);
        assert_eq!(out[1].source_index, 1);
        assert_eq!(out[2].source_index, 0);
        assert!(out.iter().all(|x| x.duplicate_count == 1));
    }

    #[test]
    fn rolling_collision_assigns_different_lanes_then_reuses_after_entry() {
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());

        let cfg = DanmakuEngineConfig {
            viewport_width: 1000.0,
            viewport_height: 300.0,
            rolling_area_ratio: 1.0,
            rolling_speed: 6.0,
            font_size_scale: 1.0,
            text_opacity: 0.9,
            lane_height: 30.0,
            rolling_duration_ms: 8000,
            static_duration_ms: 4000,
            rolling_density: -1,
            ..Default::default()
        };
        unsafe {
            assert_eq!(
                bili_danmaku_engine_set_config(engine, &cfg, core::ptr::null(), 0, core::ptr::null(), 0),
                0
            );
        }

        let items = [
            make_input(0, 1, 1000, MODE_ROLLING, 10, 200.0),
            make_input(1, 2, 1100, MODE_ROLLING, 11, 200.0), // overlaps lane 0 -> lane 1
            make_input(2, 3, 5000, MODE_ROLLING, 12, 200.0), // lane 0 has entered -> reuses lane 0
        ];
        unsafe {
            assert_eq!(
                bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 1),
                3
            );
        }

        let mut cmds = vec![DanmakuRenderCommand::default(); 8];
        let vis1 = unsafe {
            bili_danmaku_engine_query_visible(engine, 1500, cmds.as_mut_ptr(), cmds.len())
        };
        assert_eq!(vis1, 2);
        assert_eq!(cmds[0].source_index, 0);
        assert_eq!(cmds[0].track_index, 0);
        assert_eq!(cmds[1].source_index, 1);
        assert_eq!(cmds[1].track_index, 1);
        assert!(cmds[0].x < 1000.0 && cmds[0].x > 800.0);

        let vis2 = unsafe {
            bili_danmaku_engine_query_visible(engine, 5500, cmds.as_mut_ptr(), cmds.len())
        };
        assert_eq!(vis2, 3);
        assert_eq!(cmds[2].source_index, 2);
        assert_eq!(cmds[2].track_index, 0);

        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    #[test]
    fn top_danmaku_blocks_rolling_lane_until_released() {
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());
        let cfg = DanmakuEngineConfig {
            viewport_width: 1000.0,
            viewport_height: 120.0,
            rolling_area_ratio: 1.0,
            rolling_speed: 6.0,
            font_size_scale: 1.0,
            text_opacity: 0.9,
            lane_height: 30.0,
            rolling_duration_ms: 8000,
            static_duration_ms: 4000,
            rolling_density: -1,
            ..Default::default()
        };
        unsafe {
            assert_eq!(
                bili_danmaku_engine_set_config(engine, &cfg, core::ptr::null(), 0, core::ptr::null(), 0),
                0
            );
        }

        let items = [
            make_input(0, 1, 1000, MODE_TOP, 10, 100.0),     // 1000..5000 固定占 0 号轨道
            make_input(1, 2, 1200, MODE_ROLLING, 11, 200.0), // 不能进 0 号轨道（会穿过顶部弹幕）→ 1 号
        ];
        unsafe {
            assert_eq!(
                bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 1),
                2
            );
        }

        let mut cmds = vec![DanmakuRenderCommand::default(); 8];
        let vis = unsafe {
            bili_danmaku_engine_query_visible(engine, 1500, cmds.as_mut_ptr(), cmds.len())
        };
        assert_eq!(vis, 2);
        assert_eq!(cmds[0].source_index, 0);
        assert_eq!(cmds[0].track_index, 0);
        assert_eq!(cmds[1].source_index, 1);
        assert_eq!(cmds[1].track_index, 1);

        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    #[test]
    fn seek_rebuilds_tracks_without_expired_ghosts() {
        let engine = bili_danmaku_engine_create();
        let cfg = DanmakuEngineConfig {
            viewport_width: 1000.0,
            viewport_height: 60.0,
            rolling_area_ratio: 1.0,
            lane_height: 30.0, // 2 lanes only
            static_duration_ms: 4000,
            ..Default::default()
        };
        unsafe {
            bili_danmaku_engine_set_config(engine, &cfg, core::ptr::null(), 0, core::ptr::null(), 0);
        }

        let items = [
            make_input(0, 1, 1_000, MODE_TOP, 1, 100.0),  // 1000..5000
            make_input(1, 2, 1_500, MODE_TOP, 2, 100.0),  // 1500..5500
            make_input(2, 3, 2_000, MODE_TOP, 3, 100.0),  // dropped at t=0 (only 2 lanes)
            make_input(3, 4, 20_000, MODE_TOP, 4, 100.0), // 20000..24000
        ];
        unsafe {
            assert_eq!(
                bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 1),
                4
            );
            assert_eq!(bili_danmaku_engine_seek(engine, 20_000), 1);
        }

        let mut cmds = vec![DanmakuRenderCommand::default(); 8];
        let vis = unsafe {
            bili_danmaku_engine_query_visible(engine, 21_000, cmds.as_mut_ptr(), cmds.len())
        };
        assert_eq!(vis, 1);
        assert_eq!(cmds[0].source_index, 3);
        assert_eq!(cmds[0].track_index, 0);

        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    #[test]
    fn keyword_color_and_mode_filtering_works() {
        let engine = bili_danmaku_engine_create();
        let mut i0 = make_input(0, 1, 1000, MODE_ROLLING, 999, 100.0);
        let mut i1 = make_input(1, 2, 1000, MODE_TOP, 100, 100.0);
        let mut i2 = make_input(2, 3, 1000, MODE_ROLLING, 200, 100.0);
        i1.color = 0xFF0000;
        i2.color = 0xFFFFFF;
        i0.color = 0xFFFFFF;

        let kw = [999u64];
        let blocked_colors = [0xFF0000u32];
        let cfg = DanmakuEngineConfig {
            enable_top: 1,
            enable_rolling: 1,
            ..Default::default()
        };
        unsafe {
            bili_danmaku_engine_set_config(
                engine,
                &cfg,
                kw.as_ptr(),
                kw.len(),
                blocked_colors.as_ptr(),
                blocked_colors.len(),
            );
            bili_danmaku_engine_load_batch(engine, [i0, i1, i2].as_ptr(), 3, 1);
        }

        let mut cmds = vec![DanmakuRenderCommand::default(); 8];
        let vis = unsafe {
            bili_danmaku_engine_query_visible(engine, 1500, cmds.as_mut_ptr(), cmds.len())
        };
        assert_eq!(vis, 1);
        assert_eq!(cmds[0].source_index, 2);

        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    #[test]
    fn eval_advanced_interpolates_position_and_alpha() {
        let params = AdvancedDanmakuParams {
            duration_ms: 4000,
            trans_duration_ms: 2000,
            trans_delay_ms: 1000,
            alpha_duration_ms: 4000,
            alpha_delay_ms: 0,
            start_x: 0.1,
            start_y: 0.2,
            end_x: 0.9,
            end_y: 0.6,
            start_alpha: 1.0,
            end_alpha: 0.0,
        };
        let mut st = AdvancedDanmakuState::default();
        unsafe {
            assert_eq!(bili_danmaku_eval_advanced(&params, 2000.0, &mut st), 0);
        }
        assert_eq!(st.visible, 1);
        assert!((st.x - 0.5).abs() < 1e-5);
        assert!((st.y - 0.4).abs() < 1e-5);
        assert!((st.alpha - 0.5).abs() < 1e-5);

        unsafe {
            assert_eq!(bili_danmaku_eval_advanced(&params, 4000.0, &mut st), 0);
        }
        assert_eq!(st.visible, 0);
    }

    #[test]
    fn density_curve_buckets_match_expected_counts() {
        let times = [0u32, 4999, 5000, 10_000, 14_999, 50_000_000];
        let mut buckets = [0u32; 16];
        let mut total = 0u32;
        let active = unsafe {
            bili_danmaku_compute_density_curve(
                times.as_ptr(),
                times.len(),
                5000,
                43_200_000,
                buckets.as_mut_ptr(),
                buckets.len(),
                &mut total,
            )
        };
        assert_eq!(active, 3);
        assert_eq!(total, 5);
        assert_eq!(&buckets[..3], &[2, 1, 2]);
    }

    #[test]
    fn ffi_null_and_capacity_checks() {
        unsafe {
            assert_eq!(
                bili_danmaku_merge_duplicates_sorted(
                    core::ptr::null(),
                    0,
                    1,
                    core::ptr::null_mut(),
                    0
                ),
                ERR_NULL
            );
            assert_eq!(bili_danmaku_engine_clear(core::ptr::null_mut()), ERR_NULL);
            assert_eq!(
                bili_danmaku_engine_query_visible(
                    core::ptr::null(),
                    0,
                    core::ptr::null_mut(),
                    0
                ),
                ERR_NULL
            );

            let items = [make_input(0, 1, 100, MODE_ROLLING, 1, 50.0)];
            let mut out = [DanmakuBatchResult::default(); 0];
            assert_eq!(
                bili_danmaku_merge_duplicates_sorted(
                    items.as_ptr(),
                    1,
                    1,
                    out.as_mut_ptr(),
                    0
                ),
                ERR_CAPACITY
            );
        }
    }

    #[test]
    fn rolling_duration_follows_legacy_speed_and_width_factor() {
        // 旧引擎 DanmakuRender：speed = rolling_speed * 0.02 * (1 + min(w * 0.0015, 0.2))，
        // duration = (viewport_w + w) / speed。rolling_speed=6 时：
        //   w=200 → 系数 1.2 → 0.144 px/ms → t=5000 时 x = 1920 - 720 = 1200
        //   w=60  → 系数 1.09 → 0.1308 px/ms → t=5000 时 x = 1920 - 654 = 1266
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());
        let cfg = DanmakuEngineConfig {
            viewport_width: 1920.0,
            viewport_height: 1080.0,
            lane_height: 30.0,
            rolling_speed: 6.0,
            ..Default::default()
        };
        unsafe {
            assert_eq!(
                bili_danmaku_engine_set_config(engine, &cfg, core::ptr::null(), 0, core::ptr::null(), 0),
                0
            );
        }

        let items = [
            make_input(0, 1, 0, MODE_ROLLING, 7, 200.0),
            make_input(1, 2, 0, MODE_ROLLING, 8, 60.0),
        ];
        unsafe {
            assert_eq!(bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 0), 2);
        }

        let mut cmds = vec![DanmakuRenderCommand::default(); 4];
        let vis = unsafe {
            bili_danmaku_engine_query_visible(engine, 5000, cmds.as_mut_ptr(), cmds.len())
        };
        assert_eq!(vis, 2);
        assert!((cmds[0].x - 1200.0).abs() < 1.0, "w=200 x={}", cmds[0].x);
        assert!((cmds[1].x - 1266.0).abs() < 1.0, "w=60 x={}", cmds[1].x);

        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    fn call_merge_similar(
        items: &[DanmakuNativeInput],
        texts: &[&str],
        threshold: f32,
        same_type: u8,
    ) -> Vec<DanmakuBatchResult> {
        let mut blob: Vec<u8> = Vec::new();
        let mut offsets: Vec<u32> = Vec::with_capacity(texts.len() + 1);
        for t in texts {
            offsets.push(blob.len() as u32);
            blob.extend_from_slice(t.as_bytes());
        }
        offsets.push(blob.len() as u32);
        let mut out = vec![DanmakuBatchResult::default(); items.len()];
        let n = unsafe {
            bili_danmaku_merge_similar_sorted(
                items.as_ptr(),
                items.len(),
                blob.as_ptr(),
                offsets.as_ptr(),
                20_000,
                threshold,
                same_type,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert!(n >= 0, "merge_similar failed: {n}");
        out.truncate(n as usize);
        out
    }

    #[test]
    fn merge_similar_same_type_switch_controls_kind_normalization() {
        let items = [
            make_input(0, 1, 1_000, MODE_ROLLING, 1, 100.0),
            make_input(1, 2, 1_500, MODE_ROLLING, 2, 100.0),
        ];
        // 同类处理打开：FFF / fff 归一化为同一类 → 合并
        let on = call_merge_similar(&items, &["FFF", "fff"], 0.9, 1);
        assert_eq!(on.len(), 1);
        assert_eq!(on[0].source_index, 0);
        assert_eq!(on[0].duplicate_count, 2);

        // 同类处理关闭：大小写不同的 2-gram 余弦为 0 → 不合并
        let off = call_merge_similar(&items, &["FFF", "fff"], 0.9, 0);
        assert_eq!(off.len(), 2);
        assert!(off.iter().all(|r| r.duplicate_count == 1));
    }

    #[test]
    fn merge_similar_merges_near_text_within_window_only() {
        let items = [
            make_input(0, 1, 1_000, MODE_ROLLING, 1, 100.0),
            make_input(1, 2, 2_000, MODE_ROLLING, 2, 100.0),
            make_input(2, 3, 30_000, MODE_ROLLING, 3, 100.0), // 距第一条 > 20s
        ];
        let res = call_merge_similar(&items, &["哈哈哈", "哈哈哈哈", "哈哈哈"], 0.9, 0);
        assert_eq!(res.len(), 2);
        assert_eq!(res[0].source_index, 0);
        assert_eq!(res[0].duplicate_count, 2);
        assert_eq!(res[1].source_index, 2);
    }

    #[test]
    fn merge_similar_ex_writes_group_indices() {
        let items = [
            make_input(0, 1, 1_000, MODE_ROLLING, 1, 100.0),
            make_input(1, 2, 2_000, MODE_ROLLING, 2, 100.0),
            make_input(2, 3, 3_000, MODE_ROLLING, 3, 100.0),
            make_input(3, 4, 4_000, MODE_ROLLING, 4, 100.0),
        ];
        let texts = ["哈哈哈", "前排", "哈哈哈哈", "哈哈哈"];
        let mut blob = Vec::new();
        let mut offsets = vec![0u32];
        for t in texts {
            blob.extend_from_slice(t.as_bytes());
            offsets.push(blob.len() as u32);
        }
        let mut out = vec![DanmakuBatchResult::default(); items.len()];
        let mut groups = vec![99u32; items.len()];
        let n = unsafe {
            bili_danmaku_merge_similar_sorted_ex(
                items.as_ptr(),
                items.len(),
                blob.as_ptr(),
                offsets.as_ptr(),
                20_000,
                0.85,
                1,
                out.as_mut_ptr(),
                out.len(),
                groups.as_mut_ptr(),
            )
        };
        assert_eq!(n, 2);
        assert_eq!(groups, vec![0, 1, 0, 0]);
        assert_eq!(out[0].duplicate_count, 3);
        assert_eq!(out[1].duplicate_count, 1);
    }

    #[test]
    fn rolling_density_caps_simultaneous_rolling_danmaku() {
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());
        let cfg = DanmakuEngineConfig {
            viewport_width: 1000.0,
            viewport_height: 300.0,
            rolling_area_ratio: 1.0,
            rolling_speed: 6.0,
            lane_height: 30.0,
            rolling_density: 1,
            ..Default::default()
        };
        unsafe {
            assert_eq!(
                bili_danmaku_engine_set_config(engine, &cfg, core::ptr::null(), 0, core::ptr::null(), 0),
                0
            );
        }
        let items = [
            make_input(0, 1, 1_000, MODE_ROLLING, 1, 100.0),
            make_input(1, 2, 1_100, MODE_ROLLING, 2, 100.0), // 同屏上限 1 → 被 FILTER_DENSITY 滤掉
        ];
        unsafe {
            assert_eq!(
                bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 0),
                2
            );
        }
        let mut cmds = vec![DanmakuRenderCommand::default(); 8];
        let vis = unsafe {
            bili_danmaku_engine_query_visible(engine, 1500, cmds.as_mut_ptr(), cmds.len())
        };
        assert_eq!(vis, 1);
        assert_eq!(cmds[0].source_index, 0);

        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    #[test]
    fn density_cap_respects_allow_density_flag() {
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());
        let cfg = DanmakuEngineConfig {
            viewport_width: 1000.0,
            viewport_height: 300.0,
            rolling_area_ratio: 1.0,
            rolling_speed: 6.0,
            lane_height: 30.0,
            rolling_density: 1,
            ..Default::default()
        };
        unsafe {
            assert_eq!(
                bili_danmaku_engine_set_config(engine, &cfg, core::ptr::null(), 0, core::ptr::null(), 0),
                0
            );
        }
        let mut unlimited = make_input(1, 2, 1_100, MODE_ROLLING, 2, 100.0);
        unlimited.flags &= !INPUT_FLAG_ALLOW_DENSITY;
        let items = [make_input(0, 1, 1_000, MODE_ROLLING, 1, 100.0), unlimited];
        unsafe {
            assert_eq!(
                bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 0),
                2
            );
        }
        let mut cmds = vec![DanmakuRenderCommand::default(); 8];
        let vis = unsafe {
            bili_danmaku_engine_query_visible(engine, 1500, cmds.as_mut_ptr(), cmds.len())
        };
        // 第二条不参与密度上限（仍受轨道容量约束），两条都应可见。
        assert_eq!(vis, 2);
        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    #[test]
    fn set_config_rebuilds_tracks_immediately() {
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());
        let cfg = DanmakuEngineConfig {
            viewport_width: 1000.0,
            viewport_height: 300.0,
            lane_height: 30.0,
            enable_rolling: 1,
            ..Default::default()
        };
        unsafe {
            assert_eq!(
                bili_danmaku_engine_set_config(engine, &cfg, core::ptr::null(), 0, core::ptr::null(), 0),
                0
            );
        }
        let items = [
            make_input(0, 1, 1_000, MODE_ROLLING, 1, 100.0),
            make_input(1, 2, 1_000, MODE_TOP, 2, 100.0),
        ];
        unsafe {
            assert_eq!(
                bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 0),
                2
            );
        }
        let mut cmds = vec![DanmakuRenderCommand::default(); 8];
        assert_eq!(
            unsafe { bili_danmaku_engine_query_visible(engine, 1500, cmds.as_mut_ptr(), cmds.len()) },
            2
        );

        // 关掉顶部弹幕：只调用 set_config，不再额外调 rebuild_tracks。
        let cfg2 = DanmakuEngineConfig {
            enable_top: 0,
            ..cfg
        };
        unsafe {
            assert_eq!(
                bili_danmaku_engine_set_config(engine, &cfg2, core::ptr::null(), 0, core::ptr::null(), 0),
                0
            );
            assert_eq!(
                bili_danmaku_engine_query_visible(engine, 1500, cmds.as_mut_ptr(), cmds.len()),
                1
            );
        }
        assert_eq!(cmds[0].source_index, 0);
        unsafe { bili_danmaku_engine_destroy(engine) };
    }

    #[test]
    fn preprocess_batch_filters_preprocesses_and_tracks_in_one_call() {
        let mut i0 = make_input(0, 1, 1_000, MODE_ROLLING, 111, 100.0);
        let mut i1 = make_input(1, 2, 1_000, MODE_TOP, 222, 0.0);
        let mut i2 = make_input(2, 3, 1_000, MODE_ROLLING, 333, 50.0);
        let mut i3 = make_input(3, 4, 1_200, MODE_ROLLING, 444, 80.0);
        i0.color = 0x112233;
        i1.color = 0x445566;
        i2.color = 0xFF0000; // 被屏蔽颜色
        i3.flags &= !INPUT_FLAG_ALLOW_DENSITY; // 不参与密度上限
        let items = [i0, i1, i2, i3];
        let cfg = DanmakuEngineConfig {
            viewport_width: 1000.0,
            viewport_height: 300.0,
            lane_height: 30.0,
            rolling_density: 1,
            enable_top: 1,
            ..Default::default()
        };
        let keywords = [222u64];
        let colors = [0xFF0000u32];
        let mut out = vec![DanmakuPreprocessResult::default(); items.len()];
        let n = unsafe {
            bili_danmaku_preprocess_batch(
                items.as_ptr(),
                items.len(),
                &cfg,
                keywords.as_ptr(),
                keywords.len(),
                colors.as_ptr(),
                colors.len(),
                0,
                0,
                out.as_mut_ptr(),
                out.len(),
            )
        };
        assert_eq!(n, 4);
        let res = &out[..4];
        // 按 start_ms 排序：i0(1000,id1), i1(1000,id2), i2(1000,id3), i3(1200,id4)
        assert_eq!(res[0].source_index, 0);
        assert_eq!(res[0].filter_flags, FILTER_NONE);
        assert_eq!(res[0].track_index, 0);
        assert!(res[0].effective_duration_ms > 0);
        assert!(res[0].effective_width > 0.0);

        // 顶部弹幕被关键词屏蔽
        assert_eq!(res[1].source_index, 1);
        assert_eq!(res[1].filter_flags & FILTER_KEYWORD, FILTER_KEYWORD);

        // 红色弹幕被屏蔽颜色
        assert_eq!(res[2].source_index, 2);
        assert_eq!(res[2].filter_flags & FILTER_COLOR, FILTER_COLOR);

        // 不参与密度上限的条目保留并通过轨道分配
        assert_eq!(res[3].source_index, 3);
        assert_eq!(res[3].filter_flags, FILTER_NONE);
        assert!(res[3].track_index >= 0);

        // 默认宽度估算：measured_width=0 → font_size * 5 = 125
        assert!((res[1].effective_width - 125.0).abs() < 0.01);

        // 容量不足
        let mut small = [DanmakuPreprocessResult::default(); 1];
        let code = unsafe {
            bili_danmaku_preprocess_batch(
                items.as_ptr(),
                items.len(),
                &cfg,
                keywords.as_ptr(),
                keywords.len(),
                colors.as_ptr(),
                colors.len(),
                0,
                0,
                small.as_mut_ptr(),
                small.len(),
            )
        };
        assert_eq!(code, ERR_CAPACITY);

        // 空指针检查
        unsafe {
            assert_eq!(
                bili_danmaku_preprocess_batch(
                    core::ptr::null(),
                    0,
                    &cfg,
                    core::ptr::null(),
                    0,
                    core::ptr::null(),
                    0,
                    0,
                    0,
                    core::ptr::null_mut(),
                    0,
                ),
                0
            );
            assert_eq!(
                bili_danmaku_preprocess_batch(
                    items.as_ptr(),
                    items.len(),
                    core::ptr::null(),
                    core::ptr::null(),
                    0,
                    core::ptr::null(),
                    0,
                    0,
                    0,
                    out.as_mut_ptr(),
                    out.len(),
                ),
                ERR_NULL
            );
        }
    }

    #[test]
    fn danmaku_abi_version_is_2() {
        assert_eq!(bili_danmaku_abi_version(), 2);
    }

    #[test]
    fn layout_snapshot_triple_buffer_streams_cross_thread_without_tearing() {
        let mut engine = BiliDanmakuEngine::new();
        let mut cfg = DanmakuEngineConfig::default();
        cfg.viewport_width = 1920.0;
        cfg.viewport_height = 1080.0;
        cfg.lane_height = 32.0;
        cfg.rolling_area_ratio = 0.75;
        cfg.text_opacity = 0.8;
        engine.set_config(cfg, &[], &[]);

        let items: Vec<DanmakuNativeInput> = (0..32u32)
            .map(|i| DanmakuNativeInput {
                id: (i + 1) as u64,
                text_hash: i as u64 + 100,
                source_index: i,
                start_ms: (i % 8) * 150,
                duration_ms: 4000,
                color: 0xFFFFFF,
                font_size: 25.0,
                measured_width: 120.0,
                measured_height: 30.0,
                mode: MODE_ROLLING,
                flags: INPUT_FLAG_ALLOW_DENSITY,
                _pad: [0; 2],
            })
            .collect();
        engine.load_batch(&items, false);

        let mut reader = engine.take_layout_reader().expect("single consumer reader");
        assert!(engine.take_layout_reader().is_none(), "reader can only be taken once");

        let consumer = std::thread::spawn(move || {
            let mut last_epoch = 0u64;
            let mut observed = 0usize;
            for _ in 0..10_000 {
                if reader.try_acquire_latest() {
                    let snap = *reader.current();
                    assert!(snap.epoch > last_epoch, "epoch must strictly increase");
                    assert_eq!(snap.viewport_width, 1920.0);
                    assert_eq!(snap.viewport_height, 1080.0);
                    assert_eq!(snap.text_opacity, 0.8);
                    last_epoch = snap.epoch;
                    observed += 1;
                }
                std::thread::yield_now();
            }
            (last_epoch, observed)
        });

        for seek_step in 0..200u32 {
            let assigned = engine.rebuild_tracks(seek_step * 10);
            assert!(assigned > 0 || seek_step * 10 >= 5000);
        }

        let (last_epoch, observed) = consumer.join().expect("consumer panicked");
        assert!(observed > 0, "consumer should observe triple-buffered snapshots");
        assert!(last_epoch > 0);
    }

    #[test]
    fn layout_reader_ffi_survives_engine_destroy_before_reader_destroy() {
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());

        let reader = unsafe { bili_danmaku_engine_take_layout_reader(engine) };
        assert!(!reader.is_null());
        // Single-consumer ownership: second take must return null.
        assert!(unsafe { bili_danmaku_engine_take_layout_reader(engine) }.is_null());

        let mut snap = DanmakuLayoutSnapshotC::default();
        assert_eq!(unsafe { bili_danmaku_layout_reader_try_read(reader, &mut snap) }, 0);

        let cfg = DanmakuEngineConfig {
            viewport_width: 1280.0,
            viewport_height: 720.0,
            text_opacity: 0.75,
            ..DanmakuEngineConfig::default()
        };
        assert_eq!(
            unsafe { bili_danmaku_engine_set_config(engine, &cfg, std::ptr::null(), 0, std::ptr::null(), 0) },
            0
        );
        let assigned = unsafe { bili_danmaku_engine_rebuild_tracks(engine, 1234) };
        assert_eq!(assigned, 0);

        assert_eq!(unsafe { bili_danmaku_layout_reader_try_read(reader, &mut snap) }, 1);
        assert!(snap.epoch > 0);
        assert_eq!(snap.seek_ms, 1234);
        assert_eq!(snap.viewport_width, 1280.0);
        assert_eq!(snap.viewport_height, 720.0);
        assert_eq!(snap.text_opacity, 0.75);
        // No new publish yet -> returns 0.
        assert_eq!(unsafe { bili_danmaku_layout_reader_try_read(reader, &mut snap) }, 0);

        // Publish another snapshot, then destroy engine FIRST to prove Arc decouples lifetime.
        assert_eq!(unsafe { bili_danmaku_engine_rebuild_tracks(engine, 5678) }, 0);
        let prev_epoch = snap.epoch;
        unsafe { bili_danmaku_engine_destroy(engine) };

        assert_eq!(unsafe { bili_danmaku_layout_reader_try_read(reader, &mut snap) }, 1);
        assert!(snap.epoch > prev_epoch);
        assert_eq!(snap.seek_ms, 5678);
        assert_eq!(unsafe { bili_danmaku_layout_reader_try_read(reader, &mut snap) }, 0);

        unsafe { bili_danmaku_layout_reader_destroy(reader) };
        unsafe { bili_danmaku_layout_reader_destroy(std::ptr::null_mut()) };
    }

    #[test]
    fn frame_reader_ffi_transfers_full_commands_and_handles_capacity_retry_and_early_engine_drop() {
        let engine = bili_danmaku_engine_create();
        assert!(!engine.is_null());

        let reader = unsafe { bili_danmaku_engine_take_frame_reader(engine) };
        assert!(!reader.is_null());
        assert!(unsafe { bili_danmaku_engine_take_frame_reader(engine) }.is_null());

        let cfg = DanmakuEngineConfig {
            viewport_width: 1280.0,
            viewport_height: 720.0,
            lane_height: 36.0,
            text_opacity: 0.9,
            enable_rolling: 1,
            rolling_area_ratio: 1.0,
            rolling_duration_ms: 5000,
            ..DanmakuEngineConfig::default()
        };
        assert_eq!(
            unsafe { bili_danmaku_engine_set_config(engine, &cfg, std::ptr::null(), 0, std::ptr::null(), 0) },
            0
        );

        let items: Vec<DanmakuNativeInput> = (0..6u32)
            .map(|i| DanmakuNativeInput {
                id: 100 + i as u64,
                source_index: i,
                start_ms: 100,
                duration_ms: 5000,
                text_hash: i as u64,
                font_size: 24.0,
                measured_width: 80.0,
                measured_height: 28.0,
                color: 0xFFFFFF,
                mode: MODE_ROLLING,
                flags: 0,
                _pad: [0; 2],
            })
            .collect();
        assert_eq!(unsafe { bili_danmaku_engine_load_batch(engine, items.as_ptr(), items.len(), 0) }, 6);
        assert!(unsafe { bili_danmaku_engine_rebuild_tracks(engine, 100) } > 0);

        let published = unsafe { bili_danmaku_engine_publish_render_frame(engine, 500) };
        assert_eq!(published, 6);

        // Deliberately under-allocate out_cap=2 to verify ERR_CAPACITY keeps frame intact for retry.
        let mut meta = DanmakuFrameMetaC::default();
        let mut small = [DanmakuRenderCommand::default(); 2];
        let rc = unsafe {
            bili_danmaku_frame_reader_try_acquire(reader, &mut meta, small.as_mut_ptr(), small.len())
        };
        assert_eq!(rc, ERR_CAPACITY as i32);
        assert_eq!(meta.visible_count, 6);
        assert_eq!(meta.play_ms, 500);

        let mut full = [DanmakuRenderCommand::default(); 16];
        let retry_rc = unsafe {
            bili_danmaku_frame_reader_copy_current(reader, &mut meta, full.as_mut_ptr(), full.len())
        };
        assert_eq!(retry_rc, 1);
        assert_eq!(meta.visible_count, 6);
        for cmd in &full[..6] {
            assert_eq!(cmd.mode, MODE_ROLLING);
            assert_eq!(cmd.visible, 1);
            assert!((cmd.alpha - 0.9).abs() < 0.001);
        }

        // Publish one more frame, destroy engine FIRST, then verify reader still acquires safely.
        assert_eq!(unsafe { bili_danmaku_engine_publish_render_frame(engine, 900) }, 6);
        let prev_seq = meta.frame_seq;
        unsafe { bili_danmaku_engine_destroy(engine) };

        let post_rc = unsafe {
            bili_danmaku_frame_reader_try_acquire(reader, &mut meta, full.as_mut_ptr(), full.len())
        };
        assert_eq!(post_rc, 1);
        assert!(meta.frame_seq > prev_seq);
        assert_eq!(meta.play_ms, 900);
        assert_eq!(meta.visible_count, 6);
        assert_eq!(
            unsafe { bili_danmaku_frame_reader_try_acquire(reader, &mut meta, full.as_mut_ptr(), full.len()) },
            0
        );

        unsafe { bili_danmaku_frame_reader_destroy(reader) };
        unsafe { bili_danmaku_frame_reader_destroy(std::ptr::null_mut()) };
    }
}
