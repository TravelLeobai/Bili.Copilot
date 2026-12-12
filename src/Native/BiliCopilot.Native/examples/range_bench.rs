//! `bili_range_*` 微基准：原生分配次数 / 字节数 + 每次调用耗时。
//!
//! 用法（在 crate 目录）：
//! ```text
//! cargo run --release --example range_bench
//! ```
//!
//! 设计要点：
//! - 装了计数用的 `GlobalAlloc`，**只在这个 example 里**，不污染 cdylib；
//! - 每个场景测两遍：**冷**（该线程第一次走这条路径，线程本地暂存还是空的）与
//!   **稳态**（第二次调用，暂存/池已复用），两个数字都报，不拿冷启动冒充稳态；
//! - 输出缓冲由调用方（这里）预分配，与 C# 侧 `ArrayPool` 借用等价；
//! - 机器不静默时耗时只当量级参考，分配数字不受影响。

use std::alloc::{GlobalAlloc, Layout, System};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::time::Instant;

use bilicopilot_native::{bili_range_merge, bili_range_subtract, BRange};

struct CountingAlloc;

static ALLOCS: AtomicUsize = AtomicUsize::new(0);
static BYTES: AtomicUsize = AtomicUsize::new(0);

unsafe impl GlobalAlloc for CountingAlloc {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        ALLOCS.fetch_add(1, Ordering::Relaxed);
        BYTES.fetch_add(layout.size(), Ordering::Relaxed);
        unsafe { System.alloc(layout) }
    }

    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        unsafe { System.dealloc(ptr, layout) }
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        ALLOCS.fetch_add(1, Ordering::Relaxed);
        BYTES.fetch_add(new_size.saturating_sub(layout.size()), Ordering::Relaxed);
        unsafe { System.realloc(ptr, layout, new_size) }
    }
}

#[global_allocator]
static GLOBAL: CountingAlloc = CountingAlloc;

fn snapshot() -> (usize, usize) {
    (ALLOCS.load(Ordering::Relaxed), BYTES.load(Ordering::Relaxed))
}

fn merge(input: &[BRange], out: &mut [BRange]) -> i64 {
    unsafe { bili_range_merge(input.as_ptr(), input.len(), out.as_mut_ptr(), out.len()) }
}

fn subtract(covered: &[BRange], window: BRange, out: &mut [BRange]) -> i64 {
    unsafe {
        bili_range_subtract(
            covered.as_ptr(),
            covered.len(),
            window,
            out.as_mut_ptr(),
            out.len(),
        )
    }
}

fn sorted(count: usize) -> Vec<BRange> {
    (0..count)
        .map(|i| BRange {
            start: (i as i64) * 1000,
            len: 500 + (i as i64 % 7) * 13,
        })
        .collect()
}

fn shuffled(count: usize) -> Vec<BRange> {
    let mut v = sorted(count);
    let mut s: u64 = 0x9E37_79B9_7F4A_7C15;
    for i in (1..v.len()).rev() {
        s ^= s << 13;
        s ^= s >> 7;
        s ^= s << 17;
        let j = (s as usize) % (i + 1);
        v.swap(i, j);
    }
    v
}

fn nested(count: usize) -> Vec<BRange> {
    (0..count)
        .map(|i| BRange {
            start: (i as i64) * 100,
            len: if i == 0 { 100_000 } else { 10 },
        })
        .collect()
}

/// 33 段互相重叠（合并后只剩 1 段）且顺序打乱：配合很小的输出缓冲，
/// 逼出「缓冲区装不下全部非空输入」那条线程本地暂存路径，并且真的成功。
fn dense_shuffled(count: usize) -> Vec<BRange> {
    let mut v: Vec<BRange> = (0..count)
        .map(|i| BRange {
            start: (i as i64) * 3,
            len: 10_000,
        })
        .collect();
    let mut s: u64 = 0x2545_F491_4F6C_DD1D;
    for i in (1..v.len()).rev() {
        s ^= s << 13;
        s ^= s >> 7;
        s ^= s << 17;
        let j = (s as usize) % (i + 1);
        v.swap(i, j);
    }
    v
}

/// 一条命令的测法：冷 → 稳态 → 耗时（5 轮取最好，降低噪声）。
fn measure<F: FnMut(&mut [BRange]) -> i64>(capacity: usize, mut call: F) -> (usize, usize, usize, usize, f64, i64) {
    let mut out = vec![BRange { start: 0, len: 0 }; capacity];

    let before = snapshot();
    let n = call(&mut out);
    let after = snapshot();
    let cold = (after.0 - before.0, after.1 - before.1);

    let before = snapshot();
    let n2 = call(&mut out);
    let after = snapshot();
    let steady = (after.0 - before.0, after.1 - before.1);
    assert_eq!(n, n2, "两次调用结果必须一致");

    let iterations = 20_000u32;
    let mut best = f64::MAX;
    for _ in 0..5 {
        let start = Instant::now();
        for _ in 0..iterations {
            let _ = call(&mut out);
        }
        let ns = start.elapsed().as_nanos() as f64 / iterations as f64;
        if ns < best {
            best = ns;
        }
    }

    (cold.0, cold.1, steady.0, steady.1, best, n)
}

fn row(label: &str, capacity: usize, result: (usize, usize, usize, usize, f64, i64)) {
    let (cold_a, cold_b, steady_a, steady_b, ns, n) = result;
    println!(
        "{:<24} {:>7} {:>7} {:>8} {:>8} {:>10.1} {:>6}",
        label, cold_a, cold_b, steady_a, steady_b, ns, n
    );
    let _ = capacity;
}

fn main() {
    println!("# rustc 1.100.1 / x86_64-pc-windows-msvc / release（机器非静默时耗时只能看量级）");
    println!("# 只看单次调用内部的堆分配，不含调用方预分配的输出缓冲");
    println!();
    println!(
        "{:<24} {:>7} {:>7} {:>8} {:>8} {:>10} {:>6}",
        "case", "冷allocs", "冷bytes", "稳allocs", "稳bytes", "ns/call", "结果"
    );

    for (label, input) in [
        ("merge/sorted-32", sorted(32)),
        ("merge/unsorted-32", shuffled(32)),
        ("merge/nested-32", nested(32)),
        ("merge/sorted-256", sorted(256)),
        ("merge/unsorted-256", shuffled(256)),
        ("merge/single", sorted(1)),
        ("merge/empty", Vec::new()),
    ] {
        let cap = input.len() + 2;
        let r = measure(cap, |out| merge(&input, out));
        row(label, cap, r);
    }

    // 容量卡到「刚好装结果」：33 段互相重叠、合并后只剩 1 段，逼出线程本地暂存那条慢路径。
    let tight = dense_shuffled(33);
    let r = measure(1, |out| merge(&tight, out));
    row("merge/dense-33 cap=1", 1, r);

    let covered_sorted = sorted(32);
    let covered_unsorted = shuffled(32);
    let window = BRange { start: 0, len: 40_000 };
    let r = measure(covered_sorted.len() + 2, |out| subtract(&covered_sorted, window, out));
    row("subtract/sorted-32", covered_sorted.len() + 2, r);
    let r = measure(covered_unsorted.len() + 2, |out| subtract(&covered_unsorted, window, out));
    row("subtract/unsorted-32", covered_unsorted.len() + 2, r);
}
