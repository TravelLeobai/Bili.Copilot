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
}

/// bilibili `/x/web-interface/view` 接口的原始响应结构。
/// 只声明我们需要的字段，其余忽略。
#[derive(Debug, Clone, Deserialize)]
pub struct VideoViewData {
    /// aid。
    pub aid: i64,
    /// bvid。
    pub bvid: String,
    /// 标题。
    pub title: String,
    /// 封面。
    pub pic: String,
    /// 简介。
    #[serde(default)]
    pub desc: String,
    /// 时长（秒）。
    #[serde(default)]
    pub duration: i64,
    /// 发布时间戳。
    #[serde(default)]
    pub pubdate: i64,
    /// 分 P 数。
    #[serde(default)]
    pub videos: i64,
    /// 统计信息（失效视频可能为 null）。
    #[serde(default)]
    pub stat: Option<VideoStat>,
    /// 发布者信息（失效视频可能为 null）。
    #[serde(default)]
    pub owner: Option<VideoOwner>,
    /// 分 P 列表（含 cid）。
    #[serde(default)]
    pub pages: Vec<VideoPage>,
    /// 画面尺寸。
    #[serde(default)]
    pub dimension: Option<VideoDimension>,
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
    #[serde(default)]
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

/// 视频标签（`/x/tag/archive/tags` 的数组元素，只取用到的字段）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VideoTag {
    /// 标签 id。
    #[serde(default, deserialize_with = "deserialize_i64ish")]
    pub tag_id: i64,
    /// 标签名称。
    #[serde(default)]
    pub tag_name: String,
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
}
