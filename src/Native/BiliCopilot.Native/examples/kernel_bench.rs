//! Rust BiliKernel FFI 延迟/吞吐基准：真实网络请求（wall time，含网络 + 序列化 + FFI 拷贝）.
//! 用法：cargo run --release --example kernel_bench

use std::ffi::{CStr, CString};
use std::time::Instant;

use bilicopilot_native::kernel::{
    bilicopilot_kernel_free, bilicopilot_kernel_hot_search, bilicopilot_kernel_search_video,
    bilicopilot_kernel_video_info,
};

unsafe fn take_free(ptr: *mut std::ffi::c_char) -> usize {
    if ptr.is_null() {
        return 0;
    }
    let len = CStr::from_ptr(ptr).to_bytes().len();
    bilicopilot_kernel_free(ptr);
    len
}

fn pct(sorted: &[f64], p: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    let idx = ((sorted.len() as f64 - 1.0) * p).round() as usize;
    sorted[idx]
}

fn report(name: &str, samples: &[f64], bytes: &[usize]) {
    let mut s = samples.to_vec();
    s.sort_by(|a, b| a.partial_cmp(b).unwrap());
    let avg_bytes = if bytes.is_empty() { 0.0 } else { bytes.iter().sum::<usize>() as f64 / bytes.len() as f64 };
    println!(
        "{name}: n={} p50={:.1}ms p95={:.1}ms min={:.1}ms max={:.1}ms avg_json_bytes={:.0}",
        samples.len(),
        pct(&s, 0.5),
        pct(&s, 0.95),
        s.first().copied().unwrap_or(0.0),
        s.last().copied().unwrap_or(0.0),
        avg_bytes
    );
}

fn main() {
    let rounds = 7usize;
    let cookie = CString::new("").unwrap();
    let keyword = CString::new("原神").unwrap();
    let bvid = CString::new("BV1pAyczKEz7").unwrap();

    let mut hot = Vec::new();
    let mut hot_b = Vec::new();
    for _ in 0..rounds {
        let t = Instant::now();
        let p = bilicopilot_kernel_hot_search(cookie.as_ptr(), 10);
        hot.push(t.elapsed().as_secs_f64() * 1000.0);
        hot_b.push(unsafe { take_free(p) });
    }

    let mut search = Vec::new();
    let mut search_b = Vec::new();
    for i in 0..rounds {
        let t = Instant::now();
        let p = bilicopilot_kernel_search_video(cookie.as_ptr(), keyword.as_ptr(), (i % 3) as i32 + 1, 0);
        search.push(t.elapsed().as_secs_f64() * 1000.0);
        search_b.push(unsafe { take_free(p) });
    }

    let mut info = Vec::new();
    let mut info_b = Vec::new();
    for _ in 0..rounds {
        let t = Instant::now();
        let p = bilicopilot_kernel_video_info(cookie.as_ptr(), bvid.as_ptr());
        info.push(t.elapsed().as_secs_f64() * 1000.0);
        info_b.push(unsafe { take_free(p) });
    }

    report("hot_search(limit=10)", &hot, &hot_b);
    report("search_video(page 1..3,sort=default)", &search, &search_b);
    report("video_info(BV1pAyczKEz7)", &info, &info_b);
}
