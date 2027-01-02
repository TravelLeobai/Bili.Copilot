//! Rust BiliKernel（bili-kernel-rs fork）的 C ABI 桥：阶段 A 低风险业务接管.
//!
//! 暴露业务：
//! - 热搜榜 `bilicopilot_kernel_hot_search`
//! - 视频搜索 `bilicopilot_kernel_search_video`
//! - 视频基础信息 `bilicopilot_kernel_video_info`
//!
//! 约束：
//! - 持久化 Tokio Runtime（`OnceLock`，首次调用建一次，不按请求新建）；
//! - 所有导出函数 `catch_unwind` 兜底，panic 不跨 FFI；
//! - 返回 Rust 分配的 `char*` JSON（`{"ok":true,"data":...}` / `{"ok":false,"error":"..."}`），
//!   调用方用 `bilicopilot_kernel_free` 释放；
//! - 凭据（Cookie）由调用方每次传入，内核不落盘。

use std::collections::{HashMap, VecDeque};
use std::ffi::{c_char, CStr, CString};
use std::future::Future;
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::sync::{Mutex, OnceLock};
use std::time::Duration;

use bili_kernel::core::{BiliAuthenticator, BiliHttpClient};
use bili_kernel::models::search::SearchSortType;
use bili_kernel::services::search::SearchService;
use bili_kernel::services::video::VideoService;
use bili_kernel::services::user::UserService;
use serde_json::{json, Value};
use tokio::sync::watch;

const MAX_EARLY_CANCELS: usize = 64;

#[derive(Default)]
struct CancelRegistry {
    in_flight: HashMap<u64, watch::Sender<bool>>,
    early_cancels: VecDeque<u64>,
}

static CANCELS: OnceLock<Mutex<CancelRegistry>> = OnceLock::new();

fn cancels() -> &'static Mutex<CancelRegistry> {
    CANCELS.get_or_init(|| Mutex::new(CancelRegistry::default()))
}

struct RequestCancelGuard {
    req_id: u64,
    rx: watch::Receiver<bool>,
}

impl RequestCancelGuard {
    fn register(req_id: u64) -> Option<Self> {
        if req_id == 0 {
            return None;
        }

        let (tx, rx) = watch::channel(false);
        let mut reg = cancels().lock().unwrap_or_else(|e| e.into_inner());
        if let Some(pos) = reg.early_cancels.iter().position(|id| *id == req_id) {
            reg.early_cancels.remove(pos);
            let _ = tx.send(true);
        } else {
            reg.in_flight.insert(req_id, tx);
        }
        Some(Self { req_id, rx })
    }
}

impl Drop for RequestCancelGuard {
    fn drop(&mut self) {
        let mut reg = cancels().lock().unwrap_or_else(|e| e.into_inner());
        reg.in_flight.remove(&self.req_id);
        if let Some(pos) = reg.early_cancels.iter().position(|id| *id == self.req_id) {
            reg.early_cancels.remove(pos);
        }
    }
}

enum RunOutcome<T> {
    Ok(T),
    Err(String),
    Timeout,
    Cancelled,
}

fn run_with_cancel<F, T>(req_id: u64, fut: F) -> RunOutcome<T>
where
    F: Future<Output = bili_kernel::KernelResult<T>>,
{
    let mut guard = RequestCancelGuard::register(req_id);
    if let Some(g) = &guard {
        if *g.rx.borrow() {
            return RunOutcome::Cancelled;
        }
    }

    runtime().block_on(async move {
        if let Some(g) = guard.as_mut() {
            let rx = &mut g.rx;
            tokio::select! {
                _ = async {
                    while !*rx.borrow() {
                        if rx.changed().await.is_err() {
                            break;
                        }
                    }
                } => RunOutcome::Cancelled,
                res = tokio::time::timeout(REQUEST_TIMEOUT, fut) => match res {
                    Ok(Ok(val)) => RunOutcome::Ok(val),
                    Ok(Err(e)) => RunOutcome::Err(e.to_string()),
                    Err(_) => RunOutcome::Timeout,
                },
            }
        } else {
            match tokio::time::timeout(REQUEST_TIMEOUT, fut).await {
                Ok(Ok(val)) => RunOutcome::Ok(val),
                Ok(Err(e)) => RunOutcome::Err(e.to_string()),
                Err(_) => RunOutcome::Timeout,
            }
        }
    })
}

static RUNTIME: OnceLock<tokio::runtime::Runtime> = OnceLock::new();

fn runtime() -> &'static tokio::runtime::Runtime {
    RUNTIME.get_or_init(|| {
        tokio::runtime::Builder::new_multi_thread()
            .enable_all()
            .worker_threads(2)
            .thread_name("bili-kernel-rs")
            .build()
            .expect("bili-kernel-rs runtime")
    })
}

const REQUEST_TIMEOUT: Duration = Duration::from_secs(20);

unsafe fn cstr<'a>(ptr: *const c_char) -> &'a str {
    if ptr.is_null() {
        return "";
    }
    CStr::from_ptr(ptr).to_str().unwrap_or("")
}

fn make_cstr(s: String) -> *mut c_char {
    CString::new(s)
        .unwrap_or_else(|_| CString::new("{\"ok\":false,\"error\":\"nul in json\"}").unwrap())
        .into_raw()
}

fn ok_json(data: Value) -> *mut c_char {
    make_cstr(json!({ "ok": true, "data": data }).to_string())
}

fn err_json(msg: impl Into<String>) -> *mut c_char {
    make_cstr(json!({ "ok": false, "error": msg.into() }).to_string())
}

fn guard<F: FnOnce() -> *mut c_char>(f: F) -> *mut c_char {
    match catch_unwind(AssertUnwindSafe(f)) {
        Ok(p) => p,
        Err(_) => err_json("rust panic caught at FFI boundary"),
    }
}

/// 释放内核返回的 JSON 字符串（必须是本模块分配的指针）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_free(ptr: *mut c_char) {
    if !ptr.is_null() {
        unsafe {
            drop(CString::from_raw(ptr));
        }
    }
}

/// 内核健康检查：返回 1 表示桥已链接可用.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_ping() -> i32 {
    1
}

/// 内核子模块 ABI 版本。
/// - v1：仅提供同步阻塞导出；
/// - v2：新增 `bilicopilot_kernel_cancel` 与高频接口 `*_cancellable` 变体。
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_abi_version() -> u32 {
    2
}

/// 取消指定 `req_id` 的在途内核请求（返回 1 表示命中在途请求并发送取消，0 表示未命中或已结束）。
/// 若在 Rust 进入请求注册之前被提前调用，会写入有限队列防止竞态漏取消。
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_cancel(req_id: u64) -> i32 {
    if req_id == 0 {
        return 0;
    }

    let mut reg = cancels().lock().unwrap_or_else(|e| e.into_inner());
    if let Some(tx) = reg.in_flight.remove(&req_id) {
        let _ = tx.send(true);
        return 1;
    }

    if !reg.early_cancels.contains(&req_id) {
        if reg.early_cancels.len() >= MAX_EARLY_CANCELS {
            reg.early_cancels.pop_front();
        }
        reg.early_cancels.push_back(req_id);
    }
    0
}

/// 热搜榜.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_hot_search(cookie: *const c_char, limit: i32) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let limit = limit.clamp(1, 50) as i64;
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = SearchService::new(client, BiliAuthenticator::new());
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_hot_search(limit)).await
        });
        match outcome {
            Ok(Ok(items)) => ok_json(Value::Array(
                items
                    .into_iter()
                    .map(|it| json!({
                        "keyword": it.keyword,
                        "show_name": it.show_name,
                        "position": it.position,
                        "hot_id": it.hot_id,
                        "resource_id": it.resource_id,
                        "show_live_icon": it.show_live_icon,
                        "icon": it.icon,
                    }))
                    .collect(),
            )),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 搜索联想词.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_search_suggest(cookie: *const c_char, term: *const c_char) -> *mut c_char {
    bilicopilot_kernel_search_suggest_cancellable(cookie, term, 0)
}

/// 搜索联想词（支持通过 `bilicopilot_kernel_cancel(req_id)` 原生取消）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_search_suggest_cancellable(
    cookie: *const c_char,
    term: *const c_char,
    req_id: u64,
) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let term = unsafe { cstr(term) }.to_string();
        if term.trim().is_empty() {
            return ok_json(json!([]));
        }
        let outcome = run_with_cancel(req_id, async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = SearchService::new(client, BiliAuthenticator::new());
            service.get_suggest(&term).await
        });
        match outcome {
            RunOutcome::Ok(items) => ok_json(Value::Array(
                items
                    .into_iter()
                    .map(|it| json!({ "text": it.text, "keyword": it.keyword }))
                    .collect(),
            )),
            RunOutcome::Err(e) => err_json(e),
            RunOutcome::Timeout => err_json("timeout"),
            RunOutcome::Cancelled => err_json("cancelled"),
        }
    })
}

/// 视频综合搜索（WBI 签名）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_search_video(
    cookie: *const c_char,
    keyword: *const c_char,
    page: i32,
    sort: i32,
) -> *mut c_char {
    bilicopilot_kernel_search_video_cancellable(cookie, keyword, page, sort, 0)
}

/// 视频综合搜索（WBI 签名，支持通过 `bilicopilot_kernel_cancel(req_id)` 原生取消）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_search_video_cancellable(
    cookie: *const c_char,
    keyword: *const c_char,
    page: i32,
    sort: i32,
    req_id: u64,
) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let keyword = unsafe { cstr(keyword) }.to_string();
        if keyword.trim().is_empty() {
            return err_json("empty keyword");
        }
        let page = page.max(1) as i64;
        let sort = match sort {
            1 => SearchSortType::Play,
            2 => SearchSortType::Danmaku,
            3 => SearchSortType::Newest,
            _ => SearchSortType::Default,
        };
        let outcome = run_with_cancel(req_id, async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let mut service = SearchService::new(client, BiliAuthenticator::new());
            service.search_video(&keyword, page, sort).await
        });
        match outcome {
            RunOutcome::Ok((videos, next_page)) => ok_json(json!({
                "items": videos.into_iter().map(|v| json!({
                    "aid": v.aid,
                    "bvid": v.bvid,
                    "title": v.title,
                    "description": v.description,
                    "pic": v.pic,
                    "play": v.play,
                    "danmaku": v.danmaku,
                    "favorites": v.favorites,
                    "review": v.review,
                    "like": v.like,
                    "duration": v.duration,
                    "pubdate": v.pubdate,
                    "mid": v.mid,
                    "author": v.author,
                    "typename": v.typename,
                    "tag": v.tag,
                "typeid": v.typeid,
                "upic": v.upic,
                })).collect::<Vec<_>>(),
                "next_page": next_page,
            })),
            RunOutcome::Err(e) => err_json(e),
            RunOutcome::Timeout => err_json("timeout"),
            RunOutcome::Cancelled => err_json("cancelled"),
        }
    })
}

/// 视频基础信息（按 aid，view 接口）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_info_by_aid(cookie: *const c_char, aid: i64) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        if aid <= 0 {
            return err_json("invalid aid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_info_by_aid(aid)).await
        });
        match outcome {
            Ok(Ok(info)) => ok_json(video_info_json(&info)),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

fn video_info_json(info: &bili_kernel::models::video::VideoInfo) -> Value {
    json!({
        "aid": info.identifier.aid,
        "bvid": info.identifier.bvid,
        "cid": info.cid,
        "tid": info.tid,
        "title": info.title,
        "cover": info.cover,
        "description": info.description,
        "duration": info.duration,
        "publish_time": info.publish_time,
        "publisher_mid": info.publisher_mid,
        "publisher_name": info.publisher_name,
        "publisher_avatar": info.publisher_avatar,
        "parts": info.parts,
        "pages": info.pages.iter().map(|pg| json!({
            "cid": pg.cid, "page": pg.page, "part": pg.part, "duration": pg.duration,
            "first_frame": pg.first_frame,
        })).collect::<Vec<_>>(),
        "dimension": info.dimension.as_ref().map(|d| json!({
            "width": d.width, "height": d.height, "rotate": d.rotate,
        })),
        "tname": info.tname,
    "ugc_season": info.ugc_season.as_ref().map(|season| json!({
        "id": season.id,
        "title": season.title,
        "cover": season.cover,
        "sections": season.sections.iter().map(|sec| json!({
            "id": sec.id,
            "title": sec.title,
            "episodes": sec.episodes.iter().map(|ep| json!({
                "aid": ep.aid, "bvid": ep.bvid, "cid": ep.cid,
                "title": ep.title, "pic": ep.pic, "duration": ep.duration,
                "publish_time": ep.publish_time,
                "description": ep.description,
                "community": {
                    "play": ep.stat.view,
                    "like": ep.stat.like,
                    "coin": ep.stat.coin,
                    "favorite": ep.stat.favorite,
                    "danmaku": ep.stat.danmaku,
                    "reply": ep.stat.reply,
                    "share": ep.stat.share,
                },
            })).collect::<Vec<_>>(),
        })).collect::<Vec<_>>(),
    })),
    "community": {
            "play": info.community.play,
            "like": info.community.like,
            "coin": info.community.coin,
            "favorite": info.community.favorite,
            "danmaku": info.community.danmaku,
            "reply": info.community.reply,
            "share": info.community.share,
        },
    })
}

/// 视频详情数据（view 含 ugc_season/pages/dimension，供 VideoPlayerView 映射）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_detail_data(cookie: *const c_char, bvid: *const c_char) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let bvid = unsafe { cstr(bvid) }.to_string();
        if bvid.trim().is_empty() {
            return err_json("empty bvid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_info(&bvid)).await
        });
        match outcome {
            Ok(Ok(info)) => ok_json(video_info_json(&info)),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 相关推荐视频（related 接口，只读）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_related(cookie: *const c_char, bvid: *const c_char) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let bvid = unsafe { cstr(bvid) }.to_string();
        if bvid.trim().is_empty() {
            return err_json("empty bvid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_related(&bvid)).await
        });
        match outcome {
            Ok(Ok(items)) => ok_json(Value::Array(items.iter().map(video_info_json).collect())),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// UP 主卡片信息（fans/attention，只读公开接口）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_user_card(cookie: *const c_char, mid: i64) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        if mid <= 0 {
            return err_json("invalid mid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_user_card(mid)).await
        });
        match outcome {
            Ok(Ok(card)) => ok_json(json!({
                "mid": card.mid,
                "name": card.name,
                "face": card.face,
                "fans": card.fans,
                "attention": card.attention,
            })),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 视频详情聚合（view/detail：View/Card/Tags/Related/rights）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_detail_composite(cookie: *const c_char, aid: i64) -> *mut c_char {
    bilicopilot_kernel_video_detail_composite_cancellable(cookie, aid, 0)
}

/// 视频详情聚合（支持通过 `bilicopilot_kernel_cancel(req_id)` 原生取消）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_detail_composite_cancellable(
    cookie: *const c_char,
    aid: i64,
    req_id: u64,
) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        if aid <= 0 {
            return err_json("invalid aid");
        }
        let outcome = run_with_cancel(req_id, async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            service.get_video_detail_composite(aid).await
        });
        match outcome {
            RunOutcome::Ok(c) => ok_json(json!({
                "view": video_info_json(&c.view),
                "cid": c.cid,
                "owner_mid": c.owner_mid,
                "owner_following": c.owner_following,
                "tags": c.tags.iter().map(|t| json!({"tag_id": t.tag_id, "tag_name": t.tag_name})).collect::<Vec<_>>(),
                "related": c.related.iter().map(video_info_json).collect::<Vec<_>>(),
                "is_stein_gate": c.is_stein_gate,
            })),
            RunOutcome::Err(e) => err_json(e),
            RunOutcome::Timeout => err_json("timeout"),
            RunOutcome::Cancelled => err_json("cancelled"),
        }
    })
}

/// 当前用户对视频的操作状态（archive/relation）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_operation(cookie: *const c_char, aid: i64) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        if aid <= 0 {
            return err_json("invalid aid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_operation(aid)).await
        });
        match outcome {
            Ok(Ok(rel)) => ok_json(json!({
                "liked": rel.liked,
                "coined": rel.coined,
                "favorited": rel.favorited,
                "followed": rel.followed,
            })),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 视频观看进度（player/wbi/v2，WBI 签名）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_progress(cookie: *const c_char, aid: i64, cid: i64) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        if aid <= 0 || cid <= 0 {
            return err_json("invalid aid/cid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_progress(aid, cid)).await
        });
        match outcome {
            Ok(Ok(p)) => {
                let status = match p.status {
                    bili_kernel::models::video::VideoProgressStatus::NotStarted => "not_started",
                    bili_kernel::models::video::VideoProgressStatus::Finished => "finished",
                    bili_kernel::models::video::VideoProgressStatus::InProgress => "in_progress",
                };
                ok_json(json!({
                    "progress_ms": p.progress_ms,
                    "cid": p.cid,
                    "status": status,
                }))
            }
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 视频标签列表（只读，公开接口）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_tags(cookie: *const c_char, bvid: *const c_char) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let bvid = unsafe { cstr(bvid) }.to_string();
        if bvid.trim().is_empty() {
            return err_json("empty bvid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_tags(&bvid)).await
        });
        match outcome {
            Ok(Ok(tags)) => ok_json(json!(tags)),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 当前用户对视频的点赞/投币/收藏/关注状态（只读；未登录返回错误，不伪造 false）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_relation(
    cookie: *const c_char,
    bvid: *const c_char,
    aid: i64,
    owner_mid: i64,
) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let bvid = unsafe { cstr(bvid) }.to_string();
        if bvid.trim().is_empty() && aid <= 0 {
            return err_json("empty bvid and aid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_relation(&bvid, aid, owner_mid)).await
        });
        match outcome {
            Ok(Ok(rel)) => ok_json(json!({
                "liked": rel.liked,
                "coined": rel.coined,
                "favorited": rel.favorited,
                "followed": rel.followed,
            })),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 当前登录用户资料（myinfo：mid/name/face/sign/vip/level/hardcore）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_my_profile(cookie: *const c_char) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = UserService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, async {
                let nav = service.get_nav().await?;
                let card: Option<bili_kernel::models::video::UserCardInfo> =
                    if nav.is_login && nav.mid > 0 && !nav.uname.is_empty() {
                        // nav 不带个性签名（sign 恒空），头像偶发为空：用公开名片补齐 profile 字段.
                        service.get_account_card(nav.mid).await.ok()
                    } else {
                        None
                    };
                Ok::<_, bili_kernel::KernelError>((nav, card))
            }).await
        });
        match outcome {
            Ok(Ok((nav, card))) => {
                if !nav.is_login || nav.mid <= 0 || nav.uname.is_empty() {
                    return err_json("not logged in");
                }
                let face = if !nav.face.is_empty() {
                    nav.face.clone()
                } else {
                    card.as_ref().map(|c| c.face.clone()).unwrap_or_default()
                };
                let sign = if !nav.sign.is_empty() {
                    nav.sign.clone()
                } else {
                    card.as_ref().map(|c| c.sign.clone()).unwrap_or_default()
                };
                let level = if nav.level_info.current_level > 0 {
                    nav.level_info.current_level
                } else {
                    card.as_ref().map(|c| c.level).unwrap_or(0)
                };
                ok_json(json!({
                    "mid": nav.mid,
                    "name": nav.uname,
                    "face": face,
                    "sign": sign,
                    "vip_status": nav.vip_status,
                    "level": level,
                    "is_hardcore": null,
                }))
            }
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

/// 视频基础信息（view 接口）.
#[no_mangle]
pub extern "C" fn bilicopilot_kernel_video_info(cookie: *const c_char, bvid: *const c_char) -> *mut c_char {
    guard(|| {
        let cookie = unsafe { cstr(cookie) }.to_string();
        let bvid = unsafe { cstr(bvid) }.to_string();
        if bvid.trim().is_empty() {
            return err_json("empty bvid");
        }
        let outcome = runtime().block_on(async move {
            let client = BiliHttpClient::with_cookies(&cookie);
            let service = VideoService::new(client);
            tokio::time::timeout(REQUEST_TIMEOUT, service.get_video_info(&bvid)).await
        });
        match outcome {
            Ok(Ok(info)) => ok_json(json!({
                "aid": info.identifier.aid,
                "bvid": info.identifier.bvid,
                "title": info.title,
                "cover": info.cover,
                "description": info.description,
                "duration": info.duration,
                "publish_time": info.publish_time,
                "publisher_mid": info.publisher_mid,
                "publisher_name": info.publisher_name,
                "publisher_avatar": info.publisher_avatar,
                "parts": info.parts,
                "pages": info.pages.iter().map(|pg| json!({
                    "cid": pg.cid,
                    "page": pg.page,
                    "part": pg.part,
                    "duration": pg.duration,
                })).collect::<Vec<_>>(),
                "dimension": info.dimension.as_ref().map(|d| json!({
                    "width": d.width,
                    "height": d.height,
                    "rotate": d.rotate,
                })),
                "community": {
                    "play": info.community.play,
                    "like": info.community.like,
                    "coin": info.community.coin,
                    "favorite": info.community.favorite,
                    "danmaku": info.community.danmaku,
                    "reply": info.community.reply,
                    "share": info.community.share,
                },
            })),
            Ok(Err(e)) => err_json(e.to_string()),
            Err(_) => err_json("timeout"),
        }
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn kernel_abi_version_is_2() {
        assert_eq!(bilicopilot_kernel_abi_version(), 2);
    }

    #[test]
    fn cancel_before_register_aborts_immediately() {
        let req_id = 900_001;
        assert_eq!(bilicopilot_kernel_cancel(req_id), 0);
        let outcome = run_with_cancel(req_id, async {
            tokio::time::sleep(Duration::from_secs(10)).await;
            Ok::<i32, bili_kernel::KernelError>(42)
        });
        assert!(matches!(outcome, RunOutcome::Cancelled));
    }

    #[test]
    fn cancel_in_flight_drops_future_quickly() {
        let req_id = 900_002;
        let start = std::time::Instant::now();
        let canceller = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(50));
            bilicopilot_kernel_cancel(req_id)
        });
        let outcome = run_with_cancel(req_id, async {
            tokio::time::sleep(Duration::from_secs(10)).await;
            Ok::<i32, bili_kernel::KernelError>(42)
        });
        let hit = canceller.join().unwrap();
        assert_eq!(hit, 1);
        assert!(matches!(outcome, RunOutcome::Cancelled));
        assert!(start.elapsed() < Duration::from_secs(2));
    }
}
