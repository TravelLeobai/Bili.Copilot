//! 真实网络探针：验证 Rust BiliKernel C ABI（热搜 / 视频搜索 / 视频信息）.
//! 用法：cargo run --release --example kernel_probe

use std::ffi::{CStr, CString};

use bilicopilot_native::kernel::{
    bilicopilot_kernel_free, bilicopilot_kernel_hot_search, bilicopilot_kernel_ping,
    bilicopilot_kernel_search_video, bilicopilot_kernel_video_info,
};

unsafe fn take(ptr: *mut std::ffi::c_char) -> String {
    if ptr.is_null() {
        return "null".to_string();
    }
    let s = CStr::from_ptr(ptr).to_string_lossy().to_string();
    bilicopilot_kernel_free(ptr);
    s
}

fn main() {
    println!("ping={}", bilicopilot_kernel_ping());
    let cookie = CString::new("").unwrap();

    let p = bilicopilot_kernel_hot_search(cookie.as_ptr(), 5);
    let hot = unsafe { take(p) };
    println!(
        "hot_search: {}",
        &hot.chars().take(400).collect::<String>()
    );

    let keyword = CString::new("原神").unwrap();
    let p = bilicopilot_kernel_search_video(cookie.as_ptr(), keyword.as_ptr(), 1, 0);
    let search = unsafe { take(p) };
    println!(
        "search_video: {}",
        &search.chars().take(400).collect::<String>()
    );

    let bvid = CString::new("BV1pAyczKEz7").unwrap();
    let p = bilicopilot_kernel_video_info(cookie.as_ptr(), bvid.as_ptr());
    let info = unsafe { take(p) };
    println!(
        "video_info: {}",
        &info.chars().take(400).collect::<String>()
    );
}
