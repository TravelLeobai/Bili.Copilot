//! API 端点常量，对标原项目的 `BiliApis.cs`。
//!
//! 这里集中定义所有 bilibili API 的 URL，按业务域分组。
//! 直接使用完整字符串字面量，避免运行时拼接开销。

const COOKIE_GET_DOMAIN: &str = "https://www.bilibili.com";

/// Passport（登录授权）相关接口。
pub mod passport {
    use super::COOKIE_GET_DOMAIN;

    /// 字符串加密（密码登录第一步）。
    pub const PASSWORD_ENCRYPT: &str = "https://passport.bilibili.com/x/passport-login/web/key";
    /// 登录。
    pub const LOGIN: &str = "https://passport.bilibili.com/x/passport-login/oauth2/login";
    /// 刷新令牌。
    pub const REFRESH_TOKEN: &str = "https://passport.bilibili.com/api/oauth2/refreshToken";
    /// 验证令牌是否有效。
    pub const CHECK_TOKEN: &str = "https://passport.bilibili.com/api/oauth2/info";
    /// SSO 登录。
    pub const SSO: &str = "https://passport.bilibili.com/api/login/sso";
    /// 获取登录二维码（TV 端）。
    pub const QR_CODE: &str = "https://passport.bilibili.com/x/passport-tv-login/qrcode/auth_code";
    /// 登录二维码轮询状态。
    pub const QR_CODE_CHECK: &str = "https://passport.bilibili.com/x/passport-tv-login/qrcode/poll";
    /// 确认登录二维码。
    pub const QR_CODE_CONFIRM: &str =
        "https://passport.bilibili.com/x/passport-tv-login/h5/qrcode/confirm";
    /// 网页导航（获取用户信息 + WBI key）。
    pub const WEB_NAV: &str = "https://api.bilibili.com/x/web-interface/nav";
    /// Cookie 验证。
    pub const COOKIE_VALIDATE: &str =
        "https://passport.bilibili.com/x/passport-login/web/cookie/info";
    /// 刷新 Cookie。
    pub const REFRESH_COOKIE: &str =
        "https://passport.bilibili.com/x/passport-login/web/cookie/refresh";

    /// 刷新 CSRF（需要 path 参数）。
    pub fn refresh_csrf(path: &str) -> String {
        format!("{COOKIE_GET_DOMAIN}/correspond/1/{path}")
    }
}

/// 账号（用户信息）相关接口。
pub mod account {
    /// 我的信息。
    pub const MY_INFO: &str = "https://app.bilibili.com/x/v2/account/myinfo";
    /// 个人主页数据信息。
    pub const MINE: &str = "https://app.bilibili.com/x/v2/account/mine";
    /// 用户卡片信息。
    pub const USER_CARD: &str = "https://api.bilibili.com/x/web-interface/card";
    /// 用户空间。
    pub const SPACE: &str = "https://app.bilibili.com/x/v2/space";
    /// 用户空间视频（增量）。
    pub const VIDEO_CURSOR: &str = "https://app.bilibili.com/x/v2/space/archive/cursor";
    /// 用户间关系（关注与否）。
    pub const RELATION: &str = "https://api.bilibili.com/x/relation";
    /// 修改关系（关注/取关）。
    pub const MODIFY_RELATION: &str = "https://api.bilibili.com/x/relation/modify";
}

/// 历史记录相关接口。
pub mod history {
    /// 历史记录指针（gRPC）。
    pub const CURSOR: &str = "https://grpc.biliapi.net/bilibili.app.interface.v1.History/CursorV2";
    /// 删除单条历史记录（gRPC）。
    pub const DELETE_ITEM: &str =
        "https://grpc.biliapi.net/bilibili.app.interface.v1.History/Delete";
    /// 清空历史记录（gRPC）。
    pub const CLEAR: &str = "https://grpc.biliapi.net/bilibili.app.interface.v1.History/Clear";
}

/// 稍后再看相关接口。
pub mod view_later {
    /// 稍后再看列表。
    pub const LIST: &str = "https://api.bilibili.com/x/v2/history/toview";
    /// 添加视频到稍后再看。
    pub const ADD: &str = "https://api.bilibili.com/x/v2/history/toview/add";
    /// 删除稍后再看的视频。
    pub const DELETE: &str = "https://api.bilibili.com/x/v2/history/toview/del";
    /// 清空稍后再看。
    pub const CLEAR: &str = "https://api.bilibili.com/x/v2/history/toview/clear";
}

/// 收藏夹相关接口。
pub mod favorite {
    /// 获取全部收藏夹列表。
    pub const LIST: &str = "https://api.bilibili.com/x/v3/fav/folder/created/list-all";
    /// 获取收集列表。
    pub const COLLECT_LIST: &str = "https://api.bilibili.com/x/v3/fav/folder/collected/list";
    /// 视频收藏夹概览。
    pub const VIDEO_GALLERY: &str = "https://api.bilibili.com/x/v3/fav/folder/space/v2";
    /// 视频收藏夹增量信息。
    pub const VIDEO_DELTA: &str = "https://api.bilibili.com/x/v3/fav/resource/list";
}

/// 消息相关接口。
pub mod message {
    /// 未读消息。
    pub const UNREAD: &str = "https://api.bilibili.com/x/msgfeed/unread";
    /// 点赞消息。
    pub const LIKE: &str = "https://api.bilibili.com/x/msgfeed/like";
    /// @我的消息。
    pub const AT: &str = "https://api.bilibili.com/x/msgfeed/at";
    /// 回复我的消息。
    pub const REPLY: &str = "https://api.bilibili.com/x/msgfeed/reply";
}

/// 视频/媒体相关接口。
pub mod media {
    /// 视频详细信息（view）。
    pub const VIDEO_VIEW: &str = "https://api.bilibili.com/x/web-interface/view";
    /// 视频分 P 信息。
    pub const VIDEO_PAGES: &str = "https://api.bilibili.com/x/player/pagelist";
    /// 视频播放地址（获取 DASH 流）。
    pub const PLAY_URL: &str = "https://api.bilibili.com/x/player/playurl";
    /// 视频在线人数。
    pub const ONLINE_VIEWER: &str = "https://api.bilibili.com/x/player/online/total";
    /// 视频相关推荐。
    pub const VIDEO_RECOMMEND: &str = "https://api.bilibili.com/x/web-interface/archive/related";
    /// 弹幕列表。
    pub const DANMAKU_LIST: &str = "https://api.bilibili.com/x/v1/dm/list.so";
    /// 热门视频（gRPC）。
    pub const POPULAR: &str = "https://grpc.biliapi.net/bilibili.app.show.popular.v1.Popular/Index";
    /// 排行榜（gRPC）。
    pub const RANKING: &str = "https://grpc.biliapi.net/bilibili.app.show.rank.v1.Rank/RankRegion";

    /// 视频标签列表（GET `bvid=`；公开接口，免登录）。
    /// 响应 `data` 为 `[{ tag_id, tag_name, ... }]`。
    pub const VIDEO_TAGS: &str = "https://api.bilibili.com/x/tag/archive/tags";
    /// 当前用户是否点赞了视频（GET `bvid=`/`aid=`；需登录，未登录 `code=-101`）。
    /// 响应 `data` 为裸数字 `0`/`1`。
    pub const VIDEO_HAS_LIKE: &str = "https://api.bilibili.com/x/web-interface/archive/has/like";
    /// 当前用户对该视频的投币数（GET `bvid=`/`aid=`；需登录，未登录 `code=-101`）。
    /// 响应 `data` 为 `{ "multiply": 0..2 }`。
    pub const VIDEO_COINS: &str = "https://api.bilibili.com/x/web-interface/archive/coins";
    /// 当前用户是否收藏了视频（GET `aid=`/`bvid=`；需登录，未登录 `code=-101`）。
    /// 响应 `data` 为 `{ "count": 1, "favoured": true }`。
    pub const VIDEO_FAVOURED: &str = "https://api.bilibili.com/x/v2/fav/video/favoured";
    /// 当前用户与目标用户的关系（GET `fid=` 目标 mid；需登录，未登录 `code=-101`）。
    /// 与 [`super::account::RELATION`] 是同一接口，此处单独列出供视频详情聚合使用。
    /// 响应 `data.attribute`：0 未关注 / 2 已关注 / 6 互粉 / 128 拉黑。
    pub const USER_RELATION: &str = "https://api.bilibili.com/x/relation";
    /// 视频详情聚合接口（GET `aid=`；公开接口，携带 Cookie 时 `data.Card.following`
    /// 反映当前用户是否关注 UP 主）。响应 `data` 含 `View` / `Card` / `Tags` / `Related`。
    pub const VIDEO_VIEW_DETAIL: &str = "https://api.bilibili.com/x/web-interface/view/detail";
    /// 播放器信息 v2（GET `aid=` + `cid=`；WBI 签名，需 Cookie 才返回当前用户的
    /// `last_play_time` / `last_play_cid`）。响应 `data.last_play_time` 为毫秒数，
    /// 0 表示未开始、-1 表示已看完。
    pub const PLAYER_WBI_V2: &str = "https://api.bilibili.com/x/player/wbi/v2";
    /// 当前用户对视频的操作状态（GET `aid=`；需登录，未登录 `code=-101`）。
    /// 响应 `data`：`{ attention, favorite, season_fav, like, dislike, coin }`。
    pub const ARCHIVE_RELATION: &str =
        "https://api.bilibili.com/x/web-interface/archive/relation";
}

/// 搜索相关接口。
pub mod search {
    /// 综合搜索。
    pub const ALL: &str = "https://api.bilibili.com/x/web-interface/wbi/search/all/v2";
    /// 搜索类型（按类型搜索，WBI 签名）。
    pub const TYPE: &str = "https://api.bilibili.com/x/web-interface/wbi/search/type";
    /// 搜索建议（默认词）。
    pub const DEFAULT: &str = "https://api.bilibili.com/x/web-interface/wbi/search/default";
    /// 热搜榜单。
    pub const HOT: &str = "https://app.bilibili.com/x/v2/search/trending/ranking";
    /// 搜索推荐。
    pub const RECOMMEND: &str = "https://app.bilibili.com/x/v2/search/recommend";
}

/// 评论相关接口。
pub mod comment {
    /// 评论列表。
    pub const MAIN_LIST: &str = "https://api.bilibili.com/x/v2/reply/wbi/main";
    /// 评论回复列表。
    pub const REPLY_LIST: &str = "https://api.bilibili.com/x/v2/reply/reply";
    /// 发表评论。
    pub const ADD: &str = "https://api.bilibili.com/x/v2/reply/add";
    /// 点赞评论。
    pub const LIKE: &str = "https://api.bilibili.com/x/v2/reply/action";
}

/// 动态相关接口。
pub mod moment {
    /// 动态列表。
    pub const FEED: &str = "https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/all";
    /// 动态详情。
    pub const DETAIL: &str = "https://api.bilibili.com/x/polymer/web-dynamic/v1/detail";
}

/// 直播间相关接口。
pub mod live {
    /// 直播间信息。
    pub const ROOM_INFO: &str =
        "https://api.live.bilibili.com/xlive/web-room/v1/index/getInfoByRoom";
    /// 直播流地址。
    pub const PLAY_URL: &str =
        "https://api.live.bilibili.com/xlive/web-room/v2/index/getRoomPlayInfo";
}

/// 番剧相关接口。
pub mod bangumi {
    /// 番剧时间线。
    pub const TIMELINE: &str = "https://bangumi.bilibili.com/web_api/timeline_v4";
}

#[cfg(test)]
mod tests {
    #[test]
    fn test_endpoints() {
        use super::*;
        assert_eq!(
            passport::WEB_NAV,
            "https://api.bilibili.com/x/web-interface/nav"
        );
        assert_eq!(
            passport::QR_CODE,
            "https://passport.bilibili.com/x/passport-tv-login/qrcode/auth_code"
        );
        assert_eq!(
            media::VIDEO_VIEW,
            "https://api.bilibili.com/x/web-interface/view"
        );
        assert_eq!(
            account::MY_INFO,
            "https://app.bilibili.com/x/v2/account/myinfo"
        );
        assert_eq!(
            media::VIDEO_VIEW_DETAIL,
            "https://api.bilibili.com/x/web-interface/view/detail"
        );
        assert_eq!(
            media::PLAYER_WBI_V2,
            "https://api.bilibili.com/x/player/wbi/v2"
        );
        assert_eq!(
            media::ARCHIVE_RELATION,
            "https://api.bilibili.com/x/web-interface/archive/relation"
        );
    }
}
