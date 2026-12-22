//! 视频数据模型，对标原项目的 `VideoInformation.cs`。

use serde::{Deserialize, Deserializer};

/// 视频标识（aid + bvid）。
#[derive(Debug, Clone, Default)]
pub struct MediaIdentifier {
    /// 视频 aid（数字 id）。
    pub aid: i64,
    /// 视频 bvid。
    pub bvid: String,
}

/// 社区交互数据（播放/点赞/投币/收藏/弹幕/评论/分享）。
#[derive(Debug, Clone, Default)]
pub struct VideoCommunityInfo {
    /// 播放量。
    pub play: i64,
    /// 点赞数。
    pub like: i64,
    /// 投币数。
    pub coin: i64,
    /// 收藏数。
    pub favorite: i64,
    /// 弹幕数。
    pub danmaku: i64,
    /// 评论数。
    pub reply: i64,
    /// 分享数。
    pub share: i64,
}

/// 分 P 信息（view 接口的 `pages[]`）.
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoPage {
    /// 分 P 的 cid（弹幕/播放地址查询用）.
    #[serde(default)]
    pub cid: i64,
    /// 分 P 序号（从 1 开始）.
    #[serde(default)]
    pub page: i64,
    /// 分 P 标题.
    #[serde(default)]
    pub part: String,
    /// 分 P 时长（秒）.
    #[serde(default)]
    pub duration: i64,
    /// 分 P 封面（view 的 pages[].first_frame，旧视频可能没有）.
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub first_frame: String,
}

/// 视频画面尺寸.
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoDimension {
    /// 宽.
    #[serde(default)]
    pub width: i64,
    /// 高.
    #[serde(default)]
    pub height: i64,
    /// 旋转角度（0/90/180/270）.
    #[serde(default)]
    pub rotate: i64,
}

/// 视频信息（对标 `VideoInformation`）。
#[derive(Debug, Clone, Default)]
pub struct VideoInfo {
    /// 视频标识。
    pub identifier: MediaIdentifier,
    /// 默认分 P 的 cid（view 顶层 cid / 相关推荐 cid）。
    pub cid: i64,
    /// 分区 id（tname 对应的 tid；原版相关推荐 extension TagId 用）。
    pub tid: i64,
    /// 视频标题。
    pub title: String,
    /// 视频封面 URL。
    pub cover: String,
    /// 视频简介。
    pub description: String,
    /// 视频时长（秒）。
    pub duration: i64,
    /// 发布时间戳（秒）。
    pub publish_time: i64,
    /// 发布者 mid。
    pub publisher_mid: i64,
    /// 发布者名称。
    pub publisher_name: String,
    /// 发布者头像 URL。
    pub publisher_avatar: String,
    /// 社区交互数据。
    pub community: VideoCommunityInfo,
    /// 分 P 数。
    pub parts: i64,
    /// 分 P 列表（含 cid）.
    pub pages: Vec<VideoPage>,
    /// 画面尺寸（可能缺失）.
    pub dimension: Option<VideoDimension>,
    /// 分区名称（可能缺失）.
    pub tname: String,
    /// UGC 合集信息（非合集 / 失效视频为 None）.
    pub ugc_season: Option<UgcSeason>,
}

/// bilibili `/x/web-interface/view` 接口的原始响应结构。
/// 只声明我们需要的字段，其余忽略。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoViewData {
    /// aid。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub aid: i64,
    /// 默认选中分 P 的 cid（view 接口顶层 `cid`，原版 `VideoPageVideo.cid`）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub cid: i64,
    /// 分区 id（view 顶层 `tid`，原版 `VideoPageVideo.tid`）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub tid: i64,
    /// bvid。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub bvid: String,
    /// 标题。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub title: String,
    /// 封面。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub pic: String,
    /// 简介。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub desc: String,
    /// 时长（秒）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub duration: i64,
    /// 发布时间戳。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub pubdate: i64,
    /// 分 P 数。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub videos: i64,
    /// 统计信息（失效视频可能为 null）。
    #[serde(default)]
    pub stat: Option<VideoStat>,
    /// 发布者信息（失效视频可能为 null）。
    #[serde(default)]
    pub owner: Option<VideoOwner>,
    /// 分 P 列表（含 cid）。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub pages: Vec<VideoPage>,
    /// 画面尺寸。
    #[serde(default)]
    pub dimension: Option<VideoDimension>,
    /// 分区名称（可能缺失/为 null）。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub tname: String,
    /// UGC 合集（非合集视频为 null/缺失）。
    #[serde(default)]
    pub ugc_season: Option<UgcSeason>,
    /// 版权/权限标记（原版 `VideoPageVideo.Rights`；缺失或为 null 时按默认值处理）。
    #[serde(default)]
    pub rights: Option<VideoRights>,
}

/// 视频权限标记（view 接口的 `data.rights`）。
///
/// 原版（`VideoPageVideo.Rights`）只用到 `is_stein_gate`（互动视频/互动节点标记），
/// 取值 `0`/`1`，这里宽松接受数字、布尔与字符串。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoRights {
    /// 是否为互动视频/互动关卡（1 表示是）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub is_stein_gate: i64,
}

/// 视频统计信息。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoStat {
    #[serde(default)]
    pub view: i64,
    #[serde(default)]
    pub like: i64,
    #[serde(default)]
    pub coin: i64,
    #[serde(default, alias = "fav")]
    pub favorite: i64,
    #[serde(default)]
    pub danmaku: i64,
    #[serde(default)]
    pub reply: i64,
    #[serde(default)]
    pub share: i64,
}

/// 视频发布者信息。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoOwner {
    #[serde(default)]
    pub mid: i64,
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub face: String,
}

/// UGC 合集（view 接口的 `data.ugc_season`）。
///
/// 实测结构：`{ id, title, cover, mid, intro, ..., sections: [...] }`，
/// 这里只取展示需要的字段；缺失/为 null 时按默认值处理。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct UgcSeason {
    /// 合集 id（实测为数字，宽松接受字符串）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub id: i64,
    /// 合集标题。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub title: String,
    /// 合集封面。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub cover: String,
    /// 合集分组（实测 `sections[].title` + `episodes[]`）。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub sections: Vec<UgcSection>,
}

/// 合集分组（`ugc_season.sections[]`）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct UgcSection {
    /// 分组 id（实测为数字；对照原版 `VideoSeason` 的 Id）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub id: i64,
    /// 分组标题（如“正片”）。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub title: String,
    /// 分组内的视频列表。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub episodes: Vec<UgcEpisode>,
}

/// 合集内的单个视频（`ugc_season.sections[].episodes[]`）。
///
/// 实测 `episodes[]` 顶层只有 `aid/cid/title/bvid/...`，`pic` 与 `duration`
/// 放在 `arc` 里（`arc.pic` / `arc.duration`）；这里做了回退，顶层有就用顶层，
/// 没有则取 `arc` 的值。`id/aid/cid` 同时接受数字与字符串。
#[derive(Debug, Clone, Default)]
pub struct UgcEpisode {
    /// 视频 aid。
    pub aid: i64,
    /// 视频 bvid。
    pub bvid: String,
    /// 视频 cid。
    pub cid: i64,
    /// 视频标题。
    pub title: String,
    /// 视频封面。
    pub pic: String,
    /// 视频时长（秒）。
    pub duration: i64,
    /// 分集统计（来自 `arc.stat`，用于合集卡片显示播放量/弹幕数）。
    pub stat: VideoStat,
    /// 分集发布时间戳（来自 `arc.pubdate`）。
    pub publish_time: i64,
    /// 分集简介（来自 `arc.desc`）。
    pub description: String,
}

/// 宽松反序列化：字段为 `null` 时也取默认值。
///
/// `#[serde(default)]` 只处理“字段缺失”，显式 `null` 仍会报错；新模型要求
/// 缺失和 null 都能解析，所以字符串/数组等字段统一走这个函数。
fn deserialize_null_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    D: Deserializer<'de>,
    T: Default + Deserialize<'de>,
{
    Ok(Option::<T>::deserialize(deserializer)?.unwrap_or_default())
}

impl<'de> Deserialize<'de> for UgcEpisode {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        #[derive(Default, Deserialize)]
        struct RawArc {
            #[serde(default, deserialize_with = "deserialize_null_default")]
            pic: String,
            #[serde(default, deserialize_with = "deserialize_i64ish")]
            duration: i64,
            #[serde(default, deserialize_with = "deserialize_null_default")]
            title: String,
            #[serde(default, deserialize_with = "deserialize_null_default")]
            bvid: String,
            #[serde(default, deserialize_with = "deserialize_i64ish")]
            aid: i64,
            #[serde(default)]
            stat: Option<VideoStat>,
            #[serde(default, deserialize_with = "deserialize_i64ish")]
            pubdate: i64,
            #[serde(default, deserialize_with = "deserialize_null_default")]
            desc: String,
        }

        #[derive(Deserialize)]
        struct RawEpisode {
            #[serde(default, deserialize_with = "deserialize_i64ish")]
            aid: i64,
            #[serde(default, deserialize_with = "deserialize_null_default")]
            bvid: String,
            #[serde(default, deserialize_with = "deserialize_i64ish")]
            cid: i64,
            #[serde(default, deserialize_with = "deserialize_null_default")]
            title: String,
            #[serde(default, deserialize_with = "deserialize_null_default")]
            pic: String,
            #[serde(default, deserialize_with = "deserialize_i64ish")]
            duration: i64,
            #[serde(default)]
            arc: Option<RawArc>,
        }

        let raw = RawEpisode::deserialize(deserializer)?;
        let arc = raw.arc.unwrap_or_default();
        Ok(UgcEpisode {
            aid: if raw.aid > 0 { raw.aid } else { arc.aid },
            bvid: if raw.bvid.is_empty() {
                arc.bvid
            } else {
                raw.bvid
            },
            cid: raw.cid,
            title: if raw.title.is_empty() {
                arc.title
            } else {
                raw.title
            },
            pic: if raw.pic.is_empty() { arc.pic } else { raw.pic },
            duration: if raw.duration > 0 {
                raw.duration
            } else {
                arc.duration
            },
            stat: arc.stat.unwrap_or_default(),
            publish_time: arc.pubdate,
            description: arc.desc,
        })
    }
}

/// 相关推荐列表项（`/x/web-interface/archive/related` 的 `data[]`）。
///
/// 字段与 view 接口基本一致，但 `stat` / `owner` 可能缺失，且没有 `pages` 的保证；
/// 因此全部宽松处理。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct RelatedVideoData {
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub aid: i64,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub cid: i64,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub tid: i64,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub bvid: String,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub title: String,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub pic: String,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub desc: String,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub duration: i64,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub pubdate: i64,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub videos: i64,
    #[serde(default)]
    pub stat: Option<VideoStat>,
    #[serde(default)]
    pub owner: Option<VideoOwner>,
    #[serde(default)]
    pub dimension: Option<VideoDimension>,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub pages: Vec<VideoPage>,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub tname: String,
}

/// 用户卡片信息（`/x/web-interface/card` 的展示用子集）。
#[derive(Debug, Clone, Default)]
pub struct UserCardInfo {
    /// 用户 mid。
    pub mid: i64,
    /// 用户名。
    pub name: String,
    /// 头像 URL。
    pub face: String,
    /// 个性签名。
    pub sign: String,
    /// 当前等级。
    pub level: i32,
    /// 粉丝数。
    pub fans: i64,
    /// 关注数。
    pub attention: i64,
}

/// `/x/web-interface/card` 的 `data` 原始结构。
///
/// 实测：`data.card` 里有 `mid`（**字符串**）、`name`、`face`、`fans`、`attention`，
/// 顶层另有 `data.follower`（与 fans 同值）；`card` 可能缺失。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct UserCardData {
    #[serde(default)]
    pub card: Option<UserCard>,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub follower: i64,
}

/// 用户卡片本体（`data.card`）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct UserCard {
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub mid: i64,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub name: String,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub face: String,
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub sign: String,
    #[serde(default)]
    pub level_info: crate::models::user::LevelInfo,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub fans: i64,
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub attention: i64,
}

impl From<UserCardData> for UserCardInfo {
    fn from(data: UserCardData) -> Self {
        let card = data.card.unwrap_or_default();
        UserCardInfo {
            mid: card.mid,
            name: card.name,
            face: card.face,
            sign: card.sign,
            level: card.level_info.current_level,
            // 实测 data.follower 与 data.card.fans 同值；card.fans 缺失时用它兜底。
            fans: if card.fans > 0 { card.fans } else { data.follower },
            attention: card.attention,
        }
    }
}

/// 把 `0/1`、`true/false`、字符串（`"1"` / `"true"`）宽松地读成 bool。
/// 无法识别（null、对象、数组等）时返回 `None`。
fn value_to_boolish(value: &serde_json::Value) -> Option<bool> {
    match value {
        serde_json::Value::Bool(b) => Some(*b),
        serde_json::Value::Number(n) => n.as_i64().map(|i| i != 0),
        serde_json::Value::String(s) => {
            let s = s.trim();
            if s.eq_ignore_ascii_case("true") {
                Some(true)
            } else if s.eq_ignore_ascii_case("false") {
                Some(false)
            } else {
                s.parse::<i64>().ok().map(|i| i != 0)
            }
        }
        _ => None,
    }
}

/// 宽松反序列化 bool 字段：数字、布尔、字符串都接受，无法识别时取 false。
fn deserialize_boolish<'de, D>(deserializer: D) -> Result<bool, D::Error>
where
    D: Deserializer<'de>,
{
    let value = serde_json::Value::deserialize(deserializer)?;
    Ok(value_to_boolish(&value).unwrap_or(false))
}

/// 宽松反序列化整数/布尔字段（部分接口会把标志位给成 bool）。
fn deserialize_i64ish<'de, D>(deserializer: D) -> Result<i64, D::Error>
where
    D: Deserializer<'de>,
{
    let value = serde_json::Value::deserialize(deserializer)?;
    Ok(match value {
        serde_json::Value::Number(n) => n
            .as_i64()
            .or_else(|| n.as_f64().map(|f| f as i64))
            .unwrap_or(0),
        serde_json::Value::Bool(b) => {
            if b {
                1
            } else {
                0
            }
        }
        serde_json::Value::String(s) => s.trim().parse::<i64>().unwrap_or(0),
        _ => 0,
    })
}

/// 状态类接口的通用响应包装。
///
/// `code`/`message` 恒在；`data` 在业务失败（如未登录 `code=-101`）时可能缺失或为 `null`，
/// 因此这里用 `Option<T>` + `#[serde(default)]`，交由业务层按 `code` 决定语义。
#[derive(Debug, Clone, Deserialize)]
pub struct VideoStatusResponse<T> {
    /// 业务码，0 表示成功。
    #[serde(default)]
    pub code: i64,
    /// 业务消息。
    #[serde(default)]
    pub message: String,
    /// 数据本体（可能缺失）。
    #[serde(default)]
    pub data: Option<T>,
}

/// 视频标签（`/x/tag/archive/tags` 与 `/x/web-interface/view/detail` 的 `Tags[]` 元素）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoTag {
    /// 标签 id。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub tag_id: i64,
    /// 标签名称。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub tag_name: String,
}

/// 视频详情聚合接口的 UP 主卡片（`data.Card`，原版 `VideoPageAuthor`）。
///
/// 实测结构：`{ card: { mid: "122541", name, face, fans, attention, ... },
/// following: false, archive_count, article_count, follower, like_num }`。
/// `card.mid` 在实测响应里是**字符串**，由 [`UserCard`] 的 `deserialize_i64ish` 兼容。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoPageAuthor {
    /// 当前登录用户是否关注了该 UP 主（未登录时为 false）。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub following: bool,
    /// UP 主用户卡片（含 `mid`，可能缺失/为 null）。
    #[serde(default)]
    pub card: Option<UserCard>,
    /// UP 主粉丝数（与 `card.fans` 同值）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub follower: i64,
    /// UP 主投稿数。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub archive_count: i64,
    /// UP 主获赞数。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub like_num: i64,
}

/// `/x/web-interface/view/detail` 的 `data`（原版 `VideoPageResponse`）。
///
/// 实测顶层键为 PascalCase：`View` / `Card` / `Tags` / `Related`；其余字段忽略。
/// 所有字段都允许缺失、为 null 或类型变化，按默认值处理。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoDetailData {
    /// 视频本体（原版 `VideoPageVideo`）。
    #[serde(default, rename = "View")]
    pub view: VideoViewData,
    /// UP 主卡片与关注状态（原版 `VideoPageAuthor`）。
    #[serde(default, rename = "Card")]
    pub card: Option<VideoPageAuthor>,
    /// 标签列表（原版 `IList<VideoPageTag>`）。
    #[serde(
        default,
        rename = "Tags",
        deserialize_with = "deserialize_null_default"
    )]
    pub tags: Vec<VideoTag>,
    /// 相关推荐（原版 `IList<VideoPageRelated>`，与 `archive/related` 条目同构）。
    #[serde(
        default,
        rename = "Related",
        deserialize_with = "deserialize_null_default"
    )]
    pub related: Vec<RelatedVideoData>,
}

/// 视频详情聚合结果（`get_video_detail_composite` 的返回值）。
///
/// 字段来源：
/// - `view`：`data.View` → [`VideoInfo`]（含 `pages` / `ugc_season` / `dimension` / `tname`）
/// - `cid`：`data.View.cid`（默认选中分 P 的 cid）
/// - `owner_mid`：`data.Card.card.mid`（缺失时回退 `data.View.owner.mid`）
/// - `owner_following`：`data.Card.following`
/// - `tags`：`data.Tags[]`（保留顺序与 `tag_id == 0` 的 BGM 标签，与接口一致）
/// - `related`：`data.Related[]` → [`VideoInfo`]（与 `get_video_related` 同一映射）
/// - `is_stein_gate`：`data.View.rights.is_stein_gate == 1`
#[derive(Debug, Clone, Default)]
pub struct VideoDetailComposite {
    /// 视频本体信息。
    pub view: VideoInfo,
    /// 默认选中分 P 的 cid（`data.View.cid`）。
    pub cid: i64,
    /// UP 主 mid（`data.Card.card.mid`，缺失时回退 `view.publisher_mid`）。
    pub owner_mid: i64,
    /// 当前登录用户是否关注该 UP 主（`data.Card.following`）。
    pub owner_following: bool,
    /// 标签列表（`data.Tags[]`）。
    pub tags: Vec<VideoTag>,
    /// 相关推荐（`data.Related[]`）。
    pub related: Vec<VideoInfo>,
    /// 是否为互动视频/互动关卡（`data.View.rights.is_stein_gate == 1`）。
    pub is_stein_gate: bool,
}

impl From<VideoDetailData> for VideoDetailComposite {
    fn from(data: VideoDetailData) -> Self {
        let is_stein_gate = data
            .view
            .rights
            .as_ref()
            .map(|r| r.is_stein_gate == 1)
            .unwrap_or(false);
        let cid = data.view.cid;
        let card = data.card.unwrap_or_default();
        let card_mid = card.card.as_ref().map(|c| c.mid).unwrap_or(0);
        let view = VideoInfo::from(data.view);
        let owner_mid = if card_mid > 0 {
            card_mid
        } else {
            view.publisher_mid
        };
        VideoDetailComposite {
            view,
            cid,
            owner_mid,
            owner_following: card.following,
            tags: data.tags,
            related: data.related.into_iter().map(VideoInfo::from).collect(),
            is_stein_gate,
        }
    }
}

/// 当前用户对视频的操作状态（`/x/web-interface/archive/relation` 的 `data`）。
///
/// 原版（`ArchiveRelationResponse`）字段名：`attention`（关注 UP 主）、
/// `favorite`（收藏）、`season_fav`（收藏合集/番剧）、`like`（点赞）、
/// `dislike`（点踩）、`coin`（投币数）。实测未登录返回 `code=-101`。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct ArchiveRelationData {
    /// 是否关注了 UP 主。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub attention: bool,
    /// 是否已收藏。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub favorite: bool,
    /// 是否收藏了合集/番剧（本内核暂未使用）。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub season_fav: bool,
    /// 是否已点赞。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub like: bool,
    /// 是否已点踩（本内核暂未使用）。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub dislike: bool,
    /// 已投币数（0–2）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub coin: i64,
}

impl ArchiveRelationData {
    /// 映射为统一的 [`VideoRelation`] 快照。
    pub fn to_relation(&self) -> VideoRelation {
        VideoRelation {
            liked: self.like,
            coined: self.coin > 0,
            favorited: self.favorite,
            followed: self.attention,
        }
    }
}

/// 播放器信息（`/x/player/wbi/v2` 的 `data`，原版 `PlayerWbiResponse`）。
///
/// 实测顶层字段：`aid` / `bvid` / `cid` / `is_owner` / `last_play_time` /
/// `last_play_cid` / `online_count` 等。`last_play_time` 为毫秒数，
/// `0` 表示未开始观看，`-1` 表示已看完；未登录时两者均为 `0`。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct PlayerWbiData {
    /// 视频 aid。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub aid: i64,
    /// 视频 bvid。
    #[serde(default, deserialize_with = "deserialize_null_default")]
    pub bvid: String,
    /// 当前分 P 的 cid。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub cid: i64,
    /// 当前用户是否为 UP 主本人。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub is_owner: bool,
    /// 上次观看位置（毫秒；0 未开始，-1 已看完）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub last_play_time: i64,
    /// 上次观看的分 P cid。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub last_play_cid: i64,
    /// 同时在线人数（本内核暂未使用）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub online_count: i64,
}

/// 观看进度状态（对标原版 `PlayerProgressStatus`）。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub enum VideoProgressStatus {
    /// 未开始观看（`last_play_time == 0`）。
    #[default]
    NotStarted,
    /// 已看完（`last_play_time == -1`）。
    Finished,
    /// 观看中（其他取值）。
    InProgress,
}

/// 视频观看进度（对标原版 `PlayerProgress`）。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct VideoProgress {
    /// 观看位置（毫秒）。仅在 [`VideoProgressStatus::InProgress`] 时为
    /// `last_play_time`，未开始/已看完统一为 `0`（与原版映射一致）。
    pub progress_ms: i64,
    /// 上次观看的分 P cid（`last_play_cid`）。
    pub cid: i64,
    /// 进度状态。
    pub status: VideoProgressStatus,
}

impl From<PlayerWbiData> for VideoProgress {
    fn from(data: PlayerWbiData) -> Self {
        let status = match data.last_play_time {
            0 => VideoProgressStatus::NotStarted,
            -1 => VideoProgressStatus::Finished,
            _ => VideoProgressStatus::InProgress,
        };
        let progress_ms = if status == VideoProgressStatus::InProgress {
            data.last_play_time
        } else {
            0
        };
        VideoProgress {
            progress_ms,
            cid: data.last_play_cid,
            status,
        }
    }
}

/// 点赞状态（`/x/web-interface/archive/has/like` 的 `data`）。
///
/// 官方返回裸数字 `0`/`1`；为兼容字段类型变化，同时接受 bool 与字符串。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct VideoLikeData(pub bool);

impl VideoLikeData {
    /// 是否已点赞。
    pub fn is_liked(&self) -> bool {
        self.0
    }
}

impl<'de> Deserialize<'de> for VideoLikeData {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: Deserializer<'de>,
    {
        let value = serde_json::Value::deserialize(deserializer)?;
        Ok(VideoLikeData(value_to_boolish(&value).unwrap_or(false)))
    }
}

/// 投币状态（`/x/web-interface/archive/coins` 的 `data`）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoCoinsData {
    /// 当前用户已投币数（0–2）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub multiply: i64,
}

/// 收藏状态（`/x/v2/fav/video/favoured` 的 `data`）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoFavouredData {
    /// 接口附带的计数（含义不稳定，保留备查）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub count: i64,
    /// 是否已收藏。
    #[serde(default, deserialize_with = "deserialize_boolish")]
    pub favoured: bool,
}

/// 用户关系（`/x/relation?fid=` 的 `data`）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct UserRelationData {
    /// 目标用户 mid。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub mid: i64,
    /// 关系属性：0 未关注 / 1 悄悄关注（已下线）/ 2 已关注 / 6 互粉 / 128 拉黑。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub attribute: i64,
    /// 关注时间（秒级时间戳，未关注为 0）。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub mtime: i64,
}

impl UserRelationData {
    /// 是否已关注（含互粉）。
    ///
    /// 属性值是位标志：bit 1（值 2）为“已关注/互粉”，128 只表示拉黑，不算关注。
    pub fn is_followed(&self) -> bool {
        self.attribute & 2 != 0
    }
}

/// 当前登录用户对某视频 / UP 主的关系状态（只读快照）。
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct VideoRelation {
    /// 是否已点赞。
    pub liked: bool,
    /// 是否已投币（投币数 > 0）。
    pub coined: bool,
    /// 是否已收藏。
    pub favorited: bool,
    /// 是否已关注视频 UP 主。
    pub followed: bool,
}

impl From<VideoViewData> for VideoInfo {
    fn from(v: VideoViewData) -> Self {
        let stat = v.stat.unwrap_or_default();
        let owner = v.owner.unwrap_or_default();
        VideoInfo {
            identifier: MediaIdentifier {
                aid: v.aid,
                bvid: v.bvid,
            },
            cid: v.cid,
            tid: v.tid,
            title: v.title,
            cover: v.pic,
            description: v.desc,
            duration: v.duration,
            publish_time: v.pubdate,
            publisher_mid: owner.mid,
            publisher_name: owner.name,
            publisher_avatar: owner.face,
            community: VideoCommunityInfo {
                play: stat.view,
                like: stat.like,
                coin: stat.coin,
                favorite: stat.favorite,
                danmaku: stat.danmaku,
                reply: stat.reply,
                share: stat.share,
            },
            parts: v.videos,
            pages: v.pages,
            dimension: v.dimension,
            tname: v.tname,
            ugc_season: v.ugc_season,
        }
    }
}

impl From<RelatedVideoData> for VideoInfo {
    fn from(v: RelatedVideoData) -> Self {
        let stat = v.stat.unwrap_or_default();
        let owner = v.owner.unwrap_or_default();
        VideoInfo {
            identifier: MediaIdentifier {
                aid: v.aid,
                bvid: v.bvid,
            },
            cid: v.cid,
            tid: v.tid,
            title: v.title,
            cover: v.pic,
            description: v.desc,
            duration: v.duration,
            publish_time: v.pubdate,
            publisher_mid: owner.mid,
            publisher_name: owner.name,
            publisher_avatar: owner.face,
            community: VideoCommunityInfo {
                play: stat.view,
                like: stat.like,
                coin: stat.coin,
                favorite: stat.favorite,
                danmaku: stat.danmaku,
                reply: stat.reply,
                share: stat.share,
            },
            parts: v.videos,
            pages: v.pages,
            dimension: v.dimension,
            tname: v.tname,
            ugc_season: None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_video_view_deserialize() {
        let json = r#"{
            "aid": 170001,
            "bvid": "BV1GJ411x7h7",
            "title": "测试视频",
            "pic": "http://i0.hdslb.com/bfs/archive/test.jpg",
            "desc": "简介",
            "duration": 120,
            "pubdate": 1577808000,
            "videos": 2,
            "stat": {"view": 1000, "like": 100, "coin": 50, "favorite": 30, "danmaku": 20, "reply": 10, "share": 5},
            "owner": {"mid": 123, "name": "作者", "face": "http://i0.hdslb.com/face.jpg"}
        }"#;
        let data: VideoViewData = serde_json::from_str(json).unwrap();
        let info = VideoInfo::from(data);
        assert_eq!(info.identifier.bvid, "BV1GJ411x7h7");
        assert_eq!(info.community.play, 1000);
        assert_eq!(info.publisher_name, "作者");
    }

    #[test]
    fn test_video_view_with_null_stat_and_owner() {
        // 失效视频可能返回 stat=null 和 owner=null，不应崩溃
        let json = r#"{
            "aid": 999999,
            "bvid": "BV1XX411x7xx",
            "title": "失效视频",
            "pic": "",
            "desc": "",
            "duration": 0,
            "pubdate": 0,
            "videos": 1,
            "stat": null,
            "owner": null
        }"#;
        let data: VideoViewData = serde_json::from_str(json).unwrap();
        let info = VideoInfo::from(data);
        assert_eq!(info.community.play, 0);
        assert_eq!(info.publisher_mid, 0);
        assert_eq!(info.publisher_name, "");
    }

    #[test]
    fn test_video_tags_deserialize() {
        // 真实响应形状（截取）：data 为数组，每项含 tag_id / tag_name
        let json = r#"{
            "code": 0,
            "message": "0",
            "ttl": 1,
            "data": [
                {"tag_id": 15223081, "tag_name": "Never Gonna Give You Up"},
                {"tag_id": 2813196, "tag_name": "Rick Astley"}
            ]
        }"#;
        let resp: VideoStatusResponse<Vec<VideoTag>> = serde_json::from_str(json).unwrap();
        assert_eq!(resp.code, 0);
        let tags = resp.data.unwrap();
        assert_eq!(tags.len(), 2);
        assert_eq!(tags[0].tag_id, 15223081);
        assert_eq!(tags[0].tag_name, "Never Gonna Give You Up");
    }

    #[test]
    fn test_video_tags_missing_fields() {
        // 字段缺失 / 类型变化不报错
        let json =
            r#"{"code":0,"message":"0","data":[{"tag_name":"只有名字"},{"tag_id":"42"},{}]}"#;
        let resp: VideoStatusResponse<Vec<VideoTag>> = serde_json::from_str(json).unwrap();
        let tags = resp.data.unwrap();
        assert_eq!(tags[0].tag_name, "只有名字");
        assert_eq!(tags[0].tag_id, 0);
        assert_eq!(tags[1].tag_id, 42);
        assert_eq!(tags[1].tag_name, "");
        assert_eq!(tags[2].tag_id, 0);
        assert_eq!(tags[2].tag_name, "");
    }

    #[test]
    fn test_like_status_shapes() {
        // 官方 data 为裸数字 0/1
        for (json, expected) in [
            (r#"{"code":0,"message":"0","data":1}"#, true),
            (r#"{"code":0,"message":"0","data":0}"#, false),
            // 类型变化：bool / 字符串
            (r#"{"code":0,"message":"0","data":true}"#, true),
            (r#"{"code":0,"message":"0","data":false}"#, false),
            (r#"{"code":0,"message":"0","data":"1"}"#, true),
            (r#"{"code":0,"message":"0","data":"0"}"#, false),
            // data 缺失 / null → 默认 false，不报错
            (r#"{"code":0,"message":"0"}"#, false),
            (r#"{"code":0,"message":"0","data":null}"#, false),
        ] {
            let resp: VideoStatusResponse<VideoLikeData> = serde_json::from_str(json).unwrap();
            assert_eq!(resp.code, 0, "{json}");
            assert_eq!(resp.data.unwrap_or_default().is_liked(), expected, "{json}");
        }
    }

    #[test]
    fn test_coins_and_favoured_deserialize() {
        let json = r#"{"code":0,"message":"0","data":{"multiply":2}}"#;
        let resp: VideoStatusResponse<VideoCoinsData> = serde_json::from_str(json).unwrap();
        assert_eq!(resp.data.unwrap().multiply, 2);

        let json = r#"{"code":0,"message":"0","data":{"count":1,"favoured":true}}"#;
        let resp: VideoStatusResponse<VideoFavouredData> = serde_json::from_str(json).unwrap();
        let fav = resp.data.unwrap();
        assert!(fav.favoured);
        assert_eq!(fav.count, 1);

        // 缺失字段 / 类型变化 / null
        let json = r#"{"code":0,"message":"0","data":{}}"#;
        let resp: VideoStatusResponse<VideoFavouredData> = serde_json::from_str(json).unwrap();
        assert!(!resp.data.unwrap().favoured);
        let json = r#"{"code":0,"message":"0","data":{"favoured":1}}"#;
        let resp: VideoStatusResponse<VideoFavouredData> = serde_json::from_str(json).unwrap();
        assert!(resp.data.unwrap().favoured);
        let json = r#"{"code":0,"message":"0","data":null}"#;
        let resp: VideoStatusResponse<VideoCoinsData> = serde_json::from_str(json).unwrap();
        assert_eq!(resp.data.unwrap_or_default().multiply, 0);
    }

    #[test]
    fn test_relation_deserialize_and_followed() {
        let json = r#"{
            "code": 0,
            "message": "0",
            "ttl": 1,
            "data": {"mid": 15858903, "attribute": 6, "mtime": 1548311059, "special": 1, "tag": null}
        }"#;
        let resp: VideoStatusResponse<UserRelationData> = serde_json::from_str(json).unwrap();
        let rel = resp.data.unwrap();
        assert_eq!(rel.mid, 15858903);
        assert_eq!(rel.attribute, 6);
        assert!(rel.is_followed());

        assert!(!UserRelationData {
            attribute: 0,
            ..Default::default()
        }
        .is_followed());
        assert!(!UserRelationData {
            attribute: 1,
            ..Default::default()
        }
        .is_followed());
        assert!(UserRelationData {
            attribute: 2,
            ..Default::default()
        }
        .is_followed());
        assert!(UserRelationData {
            attribute: 6,
            ..Default::default()
        }
        .is_followed());
        // 128 是拉黑，不是关注
        assert!(!UserRelationData {
            attribute: 128,
            ..Default::default()
        }
        .is_followed());

        // 缺失字段 → 默认值
        let resp: VideoStatusResponse<UserRelationData> =
            serde_json::from_str(r#"{"code":0,"message":"0","data":{}}"#).unwrap();
        let rel = resp.data.unwrap();
        assert_eq!(rel.mid, 0);
        assert!(!rel.is_followed());
    }

    #[test]
    fn test_not_logged_in_response_shape() {
        // 实测未登录时这些接口返回：{"code":-101,"message":"账号未登录","ttl":1}（没有 data）
        let json = r#"{"code":-101,"message":"账号未登录","ttl":1}"#;
        let resp: VideoStatusResponse<VideoLikeData> = serde_json::from_str(json).unwrap();
        assert_eq!(resp.code, -101);
        assert_eq!(resp.message, "账号未登录");
        assert!(resp.data.is_none());

        let resp: VideoStatusResponse<Vec<VideoTag>> = serde_json::from_str(json).unwrap();
        assert_eq!(resp.code, -101);
        assert!(resp.data.is_none());
    }
    #[test]
    fn test_video_view_with_ugc_season() {
        // 截取自真实 view 响应（字段有删减）：episodes 顶层的 pic/duration 在 arc 里。
        let json = r#"{
            "aid": 117800131625154,
            "bvid": "BV1SzUaz1EgB",
            "title": "你看我像啥",
            "pic": "http://i0.hdslb.com/bfs/archive/test.jpg",
            "duration": 352,
            "videos": 1,
            "tname": "",
            "stat": {"view": 2464003, "like": 205245, "coin": 48073, "favorite": 50716, "danmaku": 1665, "reply": 3262, "share": 14697},
            "owner": {"mid": 438213104, "name": "Flicker2045", "face": "https://i2.hdslb.com/bfs/face/test.jpg"},
            "ugc_season": {
                "id": 9826761,
                "title": "万妖城怪谈",
                "cover": "https://archive.biliimg.com/bfs/archive/cover.jpg",
                "mid": 438213104,
                "ep_count": 5,
                "sections": [{
                    "season_id": 9826761,
                    "id": 11037764,
                    "title": "正片",
                    "type": 1,
                    "episodes": [{
                        "season_id": 9826761,
                        "section_id": 11037764,
                        "id": 239767094,
                        "aid": 117800131625154,
                        "cid": 44521687665,
                        "title": "《今天有神仙来视察》",
                        "attribute": 0,
                        "arc": {
                            "aid": 117800131625154,
                            "pic": "http://i1.hdslb.com/bfs/archive/ep.jpg",
                            "title": "《今天有神仙来视察》",
                            "duration": 352
                        },
                        "page": {"cid": 44521687665, "page": 1, "part": "P1", "duration": 352},
                        "bvid": "BV18umRzrEBX",
                        "pages": []
                    }]
                }]
            }
        }"#;
        let data: VideoViewData = serde_json::from_str(json).unwrap();
        let info = VideoInfo::from(data);
        assert_eq!(info.identifier.aid, 117800131625154);
        assert_eq!(info.tname, "");
        let season = info.ugc_season.expect("ugc_season should parse");
        assert_eq!(season.id, 9826761);
        assert_eq!(season.title, "万妖城怪谈");
        assert_eq!(season.cover, "https://archive.biliimg.com/bfs/archive/cover.jpg");
        assert_eq!(season.sections.len(), 1);
        let section = &season.sections[0];
        assert_eq!(section.title, "正片");
        assert_eq!(section.episodes.len(), 1);
        let ep = &section.episodes[0];
        assert_eq!(ep.aid, 117800131625154);
        assert_eq!(ep.bvid, "BV18umRzrEBX");
        assert_eq!(ep.cid, 44521687665);
        assert_eq!(ep.title, "《今天有神仙来视察》");
        // 顶层没有 pic/duration，从 arc 回退
        assert_eq!(ep.pic, "http://i1.hdslb.com/bfs/archive/ep.jpg");
        assert_eq!(ep.duration, 352);
    }

    #[test]
    fn test_ugc_season_lenient_string_ids_and_nulls() {
        // id/aid/cid 可能是字符串；字符串/数组字段显式 null 不报错
        let json = r#"{
            "aid": "117800131625154",
            "bvid": "BV1SzUaz1EgB",
            "title": "测试",
            "pic": null,
            "tname": null,
            "ugc_season": {
                "id": "9826761",
                "title": null,
                "cover": null,
                "sections": [{
                    "title": null,
                    "episodes": [
                        {
                            "aid": "123",
                            "bvid": "BV1xx411c7mD",
                            "cid": "456",
                            "title": "第一集",
                            "pic": null,
                            "duration": "120",
                            "arc": null
                        },
                        {
                            "aid": 789,
                            "cid": 1011,
                            "title": "第二集",
                            "arc": {"pic": "http://i0.hdslb.com/bfs/archive/a.jpg", "duration": 60, "bvid": "BV1yy411c7mD", "aid": 789}
                        }
                    ]
                }]
            }
        }"#;
        let data: VideoViewData = serde_json::from_str(json).unwrap();
        let info = VideoInfo::from(data);
        assert_eq!(info.title, "测试");
        assert_eq!(info.cover, "");
        let season = info.ugc_season.unwrap();
        assert_eq!(season.id, 9826761);
        assert_eq!(season.title, "");
        assert_eq!(season.cover, "");
        let eps = &season.sections[0].episodes;
        assert_eq!(eps.len(), 2);
        assert_eq!(eps[0].aid, 123);
        assert_eq!(eps[0].cid, 456);
        assert_eq!(eps[0].bvid, "BV1xx411c7mD");
        assert_eq!(eps[0].pic, "");
        assert_eq!(eps[0].duration, 120);
        // 顶层缺失的 bvid/pic/duration 用 arc 兜底
        assert_eq!(eps[1].aid, 789);
        assert_eq!(eps[1].cid, 1011);
        assert_eq!(eps[1].bvid, "BV1yy411c7mD");
        assert_eq!(eps[1].pic, "http://i0.hdslb.com/bfs/archive/a.jpg");
        assert_eq!(eps[1].duration, 60);

        // ugc_season 整体为 null / sections 为 null 也不报错
        let json = r#"{"aid":1,"bvid":"BV1","title":"t","pic":"p","ugc_season":null}"#;
        let data: VideoViewData = serde_json::from_str(json).unwrap();
        assert!(VideoInfo::from(data).ugc_season.is_none());

        let json = r#"{"aid":1,"bvid":"BV1","title":"t","pic":"p","ugc_season":{"id":1,"sections":null}}"#;
        let data: VideoViewData = serde_json::from_str(json).unwrap();
        let season = VideoInfo::from(data).ugc_season.unwrap();
        assert!(season.sections.is_empty());
    }

    #[test]
    fn test_related_video_deserialize_and_mapping() {
        // 真实相关推荐项形状（有删减）：含 owner / stat / bvid
        let json = r#"[{
            "aid": 377772958,
            "videos": 1,
            "pic": "http://i0.hdslb.com/bfs/archive/test.jpg",
            "title": "相关视频",
            "desc": "简介",
            "pubdate": 1630694500,
            "duration": 220,
            "owner": {"mid": 1179236221, "name": "UP", "face": "https://i1.hdslb.com/bfs/face/test.jpg"},
            "stat": {"view": 8765541, "danmaku": 4581, "reply": 4424, "favorite": 149402, "coin": 11321, "share": 18429, "like": 111242},
            "dimension": {"width": 1920, "height": 1080, "rotate": 0},
            "bvid": "BV15f4y1A7Hi",
            "tname": "MV"
        }, {
            "aid": "42",
            "bvid": "BV1xx411c7mD",
            "title": "缺字段",
            "pic": null
        }]"#;
        let items: Vec<RelatedVideoData> = serde_json::from_str(json).unwrap();
        let infos: Vec<VideoInfo> = items.into_iter().map(VideoInfo::from).collect();
        assert_eq!(infos[0].identifier.aid, 377772958);
        assert_eq!(infos[0].identifier.bvid, "BV15f4y1A7Hi");
        assert_eq!(infos[0].title, "相关视频");
        assert_eq!(infos[0].description, "简介");
        assert_eq!(infos[0].duration, 220);
        assert_eq!(infos[0].publish_time, 1630694500);
        assert_eq!(infos[0].publisher_mid, 1179236221);
        assert_eq!(infos[0].publisher_name, "UP");
        assert_eq!(infos[0].community.play, 8765541);
        assert_eq!(infos[0].community.like, 111242);
        assert_eq!(infos[0].tname, "MV");
        assert_eq!(infos[0].dimension.as_ref().unwrap().width, 1920);
        // stat/owner 缺失 → 默认值，不报错
        assert_eq!(infos[1].identifier.aid, 42);
        assert_eq!(infos[1].identifier.bvid, "BV1xx411c7mD");
        assert_eq!(infos[1].cover, "");
        assert_eq!(infos[1].community.play, 0);
        assert_eq!(infos[1].publisher_mid, 0);
        assert_eq!(infos[1].publisher_name, "");
        assert!(infos[1].pages.is_empty());
        assert!(infos[1].ugc_season.is_none());
    }

    #[test]
    fn test_user_card_deserialize() {
        // 实测 data.card.mid 是字符串，fans/attention 是数字；data.follower 同值与 fans 一致
        let json = r#"{
            "card": {
                "mid": "2",
                "name": "碧诗",
                "face": "https://i2.hdslb.com/bfs/face/test.jpg",
                "fans": 1444657,
                "attention": 438
            },
            "following": false,
            "archive_count": 47,
            "follower": 1444657,
            "like_num": 0
        }"#;
        let data: UserCardData = serde_json::from_str(json).unwrap();
        let card = UserCardInfo::from(data);
        assert_eq!(card.mid, 2);
        assert_eq!(card.name, "碧诗");
        assert_eq!(card.face, "https://i2.hdslb.com/bfs/face/test.jpg");
        assert_eq!(card.fans, 1444657);
        assert_eq!(card.attention, 438);

        // card 缺失 → 用 data.follower 兜底；字符串数字也接受
        let json = r#"{"card": null, "follower": "123"}"#;
        let card = UserCardInfo::from(serde_json::from_str::<UserCardData>(json).unwrap());
        assert_eq!(card.mid, 0);
        assert_eq!(card.name, "");
        assert_eq!(card.fans, 123);

        // card.fans 缺失 → follower 兜底
        let json = r#"{"card": {"mid": 7, "name": null, "face": null}, "follower": 99}"#;
        let card = UserCardInfo::from(serde_json::from_str::<UserCardData>(json).unwrap());
        assert_eq!(card.mid, 7);
        assert_eq!(card.name, "");
        assert_eq!(card.face, "");
        assert_eq!(card.fans, 99);
        assert_eq!(card.attention, 0);
    }

    #[test]
    fn test_video_detail_composite_deserialize() {
        // 真实 view/detail 响应形状（字段有删减，Tags/Related 取自实测）
        let json = r#"{
            "code": 0,
            "message": "OK",
            "data": {
                "View": {
                    "aid": 170001,
                    "bvid": "BV17x411w7KC",
                    "cid": 279786,
                    "title": "测试视频",
                    "pic": "http://i0.hdslb.com/bfs/archive/test.jpg",
                    "desc": "简介",
                    "duration": 120,
                    "pubdate": 1320850533,
                    "videos": 10,
                    "tname": "MV",
                    "stat": {"view": 1000, "like": 100, "coin": 50, "favorite": 30, "danmaku": 20, "reply": 10, "share": 5},
                    "owner": {"mid": 122541, "name": "UP", "face": "https://i0.hdslb.com/face.jpg"},
                    "pages": [{"cid": 279786, "page": 1, "part": "P1", "duration": 120}],
                    "dimension": {"width": 1920, "height": 1080, "rotate": 0},
                    "ugc_season": null,
                    "rights": {"bp": 0, "is_stein_gate": 1}
                },
                "Card": {
                    "card": {"mid": "122541", "name": "UP", "face": "https://i0.hdslb.com/face.jpg", "fans": 10, "attention": 2},
                    "following": true,
                    "follower": 10,
                    "archive_count": 5,
                    "like_num": 3
                },
                "Tags": [
                    {"tag_id": 0, "tag_name": "发现《Hop》", "music_id": "MA1", "tag_type": "bgm"},
                    {"tag_id": 117552, "tag_name": "保加利亚妖王"}
                ],
                "Related": [{
                    "aid": 377772958,
                    "bvid": "BV15f4y1A7Hi",
                    "title": "相关视频",
                    "pic": "http://i0.hdslb.com/bfs/archive/rel.jpg",
                    "desc": "rel desc",
                    "duration": 220,
                    "pubdate": 1630694500,
                    "videos": 1,
                    "tname": "MV",
                    "stat": {"view": 8765541, "like": 111242},
                    "owner": {"mid": 2, "name": "REL UP", "face": "f"},
                    "dimension": {"width": 1920, "height": 1080, "rotate": 0}
                }]
            }
        }"#;
        let resp: VideoStatusResponse<VideoDetailData> = serde_json::from_str(json).unwrap();
        assert_eq!(resp.code, 0);
        let c = Comp::from(resp.data.unwrap());
        assert_eq!(c.view.identifier.aid, 170001);
        assert_eq!(c.view.identifier.bvid, "BV17x411w7KC");
        assert_eq!(c.view.title, "测试视频");
        assert_eq!(c.view.publisher_mid, 122541);
        assert_eq!(c.view.publisher_name, "UP");
        assert_eq!(c.view.tname, "MV");
        assert_eq!(c.view.community.play, 1000);
        assert_eq!(c.view.parts, 10);
        assert_eq!(c.view.pages.len(), 1);
        assert_eq!(c.view.pages[0].cid, 279786);
        assert_eq!(c.view.dimension.as_ref().unwrap().width, 1920);
        assert_eq!(c.cid, 279786);
        // card.mid 是字符串，应转成 122541；following 来自 Card 顶层
        assert_eq!(c.owner_mid, 122541);
        assert!(c.owner_following);
        assert_eq!(c.tags.len(), 2);
        assert_eq!(c.tags[0].tag_id, 0);
        assert_eq!(c.tags[0].tag_name, "发现《Hop》");
        assert_eq!(c.tags[1].tag_id, 117552);
        assert_eq!(c.related.len(), 1);
        assert_eq!(c.related[0].identifier.aid, 377772958);
        assert_eq!(c.related[0].identifier.bvid, "BV15f4y1A7Hi");
        assert_eq!(c.related[0].publisher_name, "REL UP");
        assert_eq!(c.related[0].community.play, 8765541);
        assert!(c.is_stein_gate);
    }

    type Comp = VideoDetailComposite;

    #[test]
    fn test_video_detail_composite_missing_null_and_type_changes() {
        // 缺失 / null / 类型变化都不应该崩
        let json = r#"{
            "code": 0,
            "message": "0",
            "data": {
                "View": {
                    "aid": "170001",
                    "cid": "279786",
                    "title": null,
                    "pic": null,
                    "rights": {"is_stein_gate": "1"},
                    "owner": null,
                    "stat": null,
                    "pages": null
                },
                "Card": {"card": null, "following": 1},
                "Tags": null,
                "Related": null
            }
        }"#;
        let resp: VideoStatusResponse<VideoDetailData> = serde_json::from_str(json).unwrap();
        let c = Comp::from(resp.data.unwrap());
        assert_eq!(c.view.identifier.aid, 170001);
        assert_eq!(c.cid, 279786);
        assert_eq!(c.view.title, "");
        assert_eq!(c.view.cover, "");
        assert!(c.view.pages.is_empty());
        assert_eq!(c.owner_mid, 0); // card 缺失，view.owner 也缺失 → 0
        assert!(c.owner_following); // 1 → true
        assert!(c.tags.is_empty());
        assert!(c.related.is_empty());
        assert!(c.is_stein_gate); // "1" → 1 → true

        // 整体为 null / 关键字段缺失：默认值
        let json = r#"{"code":0,"message":"0","data":null}"#;
        let resp: VideoStatusResponse<VideoDetailData> = serde_json::from_str(json).unwrap();
        let c = Comp::from(resp.data.unwrap_or_default());
        assert_eq!(c.view.identifier.aid, 0);
        assert_eq!(c.cid, 0);
        assert!(!c.owner_following);
        assert!(!c.is_stein_gate);
        assert!(c.tags.is_empty());
        assert!(c.related.is_empty());

        // rights 为 null / following 为字符串 / card.mid 缺失时回退 view.owner.mid
        let json = r#"{
            "code": 0,
            "data": {
                "View": {"aid": 5, "cid": 6, "rights": null, "owner": {"mid": 77, "name": "up", "face": "f"}},
                "Card": {"card": {"mid": null, "fans": "3"}, "following": "true"}
            }
        }"#;
        let resp: VideoStatusResponse<VideoDetailData> = serde_json::from_str(json).unwrap();
        let c = Comp::from(resp.data.unwrap());
        assert_eq!(c.owner_mid, 77);
        assert!(c.owner_following);
        assert!(!c.is_stein_gate);
    }

    #[test]
    fn test_archive_relation_deserialize_and_mapping() {
        // 真实响应字段（原版 ArchiveRelationResponse）
        let json = r#"{"code":0,"message":"0","ttl":1,"data":{
            "attention": true, "favorite": false, "season_fav": false,
            "like": true, "dislike": false, "coin": 2
        }}"#;
        let resp: VideoStatusResponse<ArchiveRelationData> = serde_json::from_str(json).unwrap();
        let rel = resp.data.unwrap().to_relation();
        assert_eq!(
            rel,
            VideoRelation {
                liked: true,
                coined: true,
                favorited: false,
                followed: true,
            }
        );

        // 类型变化：0/1、字符串、"true"、null、缺失
        let json = r#"{"code":0,"message":"0","data":{
            "attention": 1, "favorite": "true", "like": "0",
            "dislike": null, "coin": "1", "season_fav": null
        }}"#;
        let resp: VideoStatusResponse<ArchiveRelationData> = serde_json::from_str(json).unwrap();
        let rel = resp.data.unwrap().to_relation();
        assert!(!rel.liked);
        assert!(rel.coined);
        assert!(rel.favorited);
        assert!(rel.followed);

        // data 缺失 / null → 默认全 false；coin=true 视为 1
        let resp: VideoStatusResponse<ArchiveRelationData> =
            serde_json::from_str(r#"{"code":0,"message":"0"}"#).unwrap();
        assert_eq!(resp.data.unwrap_or_default().to_relation(), VideoRelation::default());

        let resp: VideoStatusResponse<ArchiveRelationData> =
            serde_json::from_str(r#"{"code":0,"message":"0","data":null}"#).unwrap();
        let data = resp.data.unwrap_or_default();
        assert_eq!(data.to_relation(), VideoRelation::default());

        let resp: VideoStatusResponse<ArchiveRelationData> =
            serde_json::from_str(r#"{"code":0,"message":"0","data":{"coin":true,"like":1}}"#)
                .unwrap();
        let rel = resp.data.unwrap().to_relation();
        assert!(rel.coined);
        assert!(rel.liked);
    }

    #[test]
    fn test_player_wbi_data_and_progress() {
        // 真实响应字段（未登录时 last_play_time / last_play_cid 均为 0）
        let json = r#"{"code":0,"message":"OK","ttl":1,"data":{
            "aid": 170001, "bvid": "BV17x411w7KC", "cid": 279786,
            "is_owner": false, "last_play_time": 0, "last_play_cid": 0,
            "online_count": 1, "login_mid": 0
        }}"#;
        let resp: VideoStatusResponse<PlayerWbiData> = serde_json::from_str(json).unwrap();
        let p = VideoProgress::from(resp.data.unwrap());
        assert_eq!(
            p,
            VideoProgress {
                progress_ms: 0,
                cid: 0,
                status: VideoProgressStatus::NotStarted,
            }
        );

        // 观看中：毫秒进度 + last_play_cid
        let json = r#"{"code":0,"message":"0","data":{
            "aid": "170001", "bvid": null, "cid": "279786",
            "is_owner": 1, "last_play_time": "12345", "last_play_cid": "456789"
        }}"#;
        let resp: VideoStatusResponse<PlayerWbiData> = serde_json::from_str(json).unwrap();
        let p = VideoProgress::from(resp.data.unwrap());
        assert_eq!(
            p,
            VideoProgress {
                progress_ms: 12345,
                cid: 456789,
                status: VideoProgressStatus::InProgress,
            }
        );

        // 已看完：last_play_time = -1，progress_ms 归 0，cid 保留 last_play_cid
        let json = r#"{"code":0,"message":"0","data":{
            "aid": 1, "cid": 2, "last_play_time": -1, "last_play_cid": 999
        }}"#;
        let resp: VideoStatusResponse<PlayerWbiData> = serde_json::from_str(json).unwrap();
        let p = VideoProgress::from(resp.data.unwrap());
        assert_eq!(
            p,
            VideoProgress {
                progress_ms: 0,
                cid: 999,
                status: VideoProgressStatus::Finished,
            }
        );

        // 字段缺失 / null 不崩
        let resp: VideoStatusResponse<PlayerWbiData> =
            serde_json::from_str(r#"{"code":0,"message":"0","data":{"last_play_time":null}}"#)
                .unwrap();
        let p = VideoProgress::from(resp.data.unwrap());
        assert_eq!(p.progress_ms, 0);
        assert_eq!(p.status, VideoProgressStatus::NotStarted);

        let resp: VideoStatusResponse<PlayerWbiData> =
            serde_json::from_str(r#"{"code":0,"message":"0","data":null}"#).unwrap();
        assert_eq!(
            VideoProgress::from(resp.data.unwrap_or_default()),
            VideoProgress::default()
        );
    }
}
