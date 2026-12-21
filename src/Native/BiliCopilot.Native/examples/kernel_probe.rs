//! 真实网络探针：验证 Rust BiliKernel C ABI（热搜 / 视频搜索 / 视频信息）.
//! 用法：cargo run --release --example kernel_probe

use std::ffi::{CStr, CString};

use bilicopilot_native::kernel::{
    bilicopilot_kernel_video_detail_composite, bilicopilot_kernel_video_operation, bilicopilot_kernel_video_progress,
    bilicopilot_kernel_user_card, bilicopilot_kernel_video_related,
    bilicopilot_kernel_search_suggest,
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

    // 搜索联想词真机抽检
    let kw3 = CString::new("原神").unwrap();
    let p = bilicopilot_kernel_search_suggest(cookie.as_ptr(), kw3.as_ptr());
    let pg = unsafe { take(p) };
    println!("suggest: {}", pg.chars().take(220).collect::<String>());

    // 翻页 & 排序真机抽检：page=2 sort=1(播放)、page=1 sort=3(最新)
    let kw2 = CString::new("原神").unwrap();
    for (page, sort, label) in [(2, 0, "search_video(page2)"), (1, 1, "search_video(sort=play)"), (1, 3, "search_video(sort=newest)")] {
        let ptr = bilicopilot_kernel_search_video(cookie.as_ptr(), kw2.as_ptr(), page, sort);
        let txt = unsafe { take(ptr) };
        let ok = txt.contains("\"ok\":true");
        let first = txt.chars().take(160).collect::<String>();
        println!("{label}: ok={ok} sample={first}");
    }

    let bvid2 = CString::new("BV1pAyczKEz7").unwrap();
    let p = bilicopilot_kernel_video_related(cookie.as_ptr(), bvid2.as_ptr());
    let pr = unsafe { take(p) };
    println!("video_related: {}", pr.chars().take(260).collect::<String>());
    // 视频详情聚合 / 操作 / 进度
    let aid = 117772113747358i64;
    let p = bilicopilot_kernel_video_detail_composite(cookie.as_ptr(), aid);
    let pd = unsafe { take(p) };
    println!("video_detail_composite: {}", pd.chars().take(220).collect::<String>());
    let p = bilicopilot_kernel_video_operation(cookie.as_ptr(), aid);
    let po = unsafe { take(p) };
    println!("video_operation: {}", po.chars().take(160).collect::<String>());
    let p = bilicopilot_kernel_video_progress(cookie.as_ptr(), aid, 279786);
    let pp = unsafe { take(p) };
    println!("video_progress: {}", pp.chars().take(160).collect::<String>());

    let mid = 2i64;
    let p = bilicopilot_kernel_user_card(cookie.as_ptr(), mid);
    let pc = unsafe { take(p) };
    println!("user_card: {}", pc.chars().take(200).collect::<String>());

    let bvid = CString::new("BV1pAyczKEz7").unwrap();
    let p = bilicopilot_kernel_video_info(cookie.as_ptr(), bvid.as_ptr());
    let info = unsafe { take(p) };
    println!(
        "video_info: {}",
        &info.chars().take(400).collect::<String>()
    );
}
