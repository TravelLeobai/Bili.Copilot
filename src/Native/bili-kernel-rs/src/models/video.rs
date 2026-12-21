//! 视频数据模型，对标原项目的 `VideoInformation.cs`。

use serde::Deserialize;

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
}
