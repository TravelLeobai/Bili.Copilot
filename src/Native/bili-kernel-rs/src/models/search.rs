//! 搜索数据模型，对标原项目的 `SearchPartitionResponse`。

use serde::Deserialize;

/// 搜索排序类型。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SearchSortType {
    /// 默认（综合排序）。
    Default,
    /// 按播放量。
    Play,
    /// 按弹幕数。
    Danmaku,
    /// 按最新发布。
    Newest,
}

impl SearchSortType {
    /// 转换为 bilibili API 的 `order` 参数值。
    pub fn as_order_str(&self) -> &'static str {
        match self {
            SearchSortType::Default => "totalrank",
            SearchSortType::Play => "click",
            SearchSortType::Danmaku => "dm",
            SearchSortType::Newest => "pubdate",
        }
    }
}

/// 搜索结果中的视频条目（对标 `SearchVideo`）。
#[derive(Debug, Clone, Default)]
pub struct SearchVideo {
    /// 视频 aid。
    pub aid: i64,
    /// 视频 bvid。
    pub bvid: String,
    /// 标题（含高亮 `<em>` 标签）。
    pub title: String,
    /// 描述。
    pub description: String,
    /// 封面。
    pub pic: String,
    /// 播放量。
    pub play: i64,
    /// 弹幕数。
    pub danmaku: i64,
    /// 收藏数。
    pub favorites: i64,
    /// 评论数。
    pub review: i64,
    /// 点赞数。
    pub like: i64,
    /// 时长（字符串，如 "12:34"）。
    pub duration: String,
    /// 发布时间戳。
    pub pubdate: i64,
    /// UP 主 mid。
    pub mid: i64,
    /// UP 主名称。
    pub author: String,
    /// 分区名。
    pub typename: String,
}

/// bilibili `/x/web-interface/wbi/search/type` 的 data 结构。
#[derive(Debug, Clone, Deserialize)]
pub struct SearchPartitionData {
    /// 当前页。
    #[serde(default)]
    pub page: i64,
    /// 每页大小。
    #[serde(default)]
    pub pagesize: i64,
    /// 结果总数。
    #[serde(default, rename = "numResults")]
    pub num_results: i64,
    /// 总页数。
    #[serde(default, rename = "numPages")]
    pub num_pages: i64,
    /// 结果列表。
    #[serde(default)]
    pub result: Vec<SearchVideoRaw>,
}

/// 搜索视频原始响应（字段名与 bilibili 一致，驼峰）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct SearchVideoRaw {
    #[serde(default)]
    pub aid: i64,
    #[serde(default)]
    pub bvid: String,
    #[serde(default)]
    pub title: String,
    #[serde(default)]
    pub description: String,
    #[serde(default)]
    pub pic: String,
    #[serde(default)]
    pub play: i64,
    #[serde(default)]
    pub danmaku: i64,
    #[serde(default)]
    pub favorites: i64,
    #[serde(default)]
    pub review: i64,
    #[serde(default)]
    pub like: i64,
    #[serde(default)]
    pub duration: String,
    #[serde(default)]
    pub pubdate: i64,
    #[serde(default)]
    pub mid: i64,
    #[serde(default)]
    pub author: String,
    #[serde(default)]
    pub typename: String,
}

impl From<SearchVideoRaw> for SearchVideo {
    fn from(raw: SearchVideoRaw) -> Self {
        SearchVideo {
            aid: raw.aid,
            bvid: raw.bvid,
            title: raw.title,
            description: raw.description,
            pic: raw.pic,
            play: raw.play,
            danmaku: raw.danmaku,
            favorites: raw.favorites,
            review: raw.review,
            like: raw.like,
            duration: raw.duration,
            pubdate: raw.pubdate,
            mid: raw.mid,
            author: raw.author,
            typename: raw.typename,
        }
    }
}

/// 热搜榜单条目。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct HotSearchItem {
    /// 关键词。
    #[serde(default)]
    pub keyword: String,
    /// 热度。
    #[serde(default)]
    pub show_name: String,
}

/// 搜索建议条目（清洗后的文本与关键词）。
#[derive(Debug, Clone, Default, serde::Serialize)]
pub struct SearchSuggest {
    /// 展示文本（HTML 高亮标签已清除）。
    pub text: String,
    /// 搜索关键词。
    pub keyword: String,
}

/// s.search.bilibili.com suggest 接口响应。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct SuggestResponse {
    #[serde(default)]
    pub code: i64,
    #[serde(default)]
    pub result: SuggestResult,
}

/// suggest 的 result。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct SuggestResult {
    #[serde(default)]
    pub tag: Vec<SuggestTag>,
}

/// suggest 的 tag 条目。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct SuggestTag {
    #[serde(default)]
    pub value: String,
    #[serde(default)]
    pub term: String,
    #[serde(default)]
    pub name: String,
}

/// 热搜榜单响应 data。
#[derive(Debug, Clone, Deserialize)]
pub struct HotSearchData {
    /// 榜单列表。
    #[serde(default)]
    pub list: Vec<HotSearchItem>,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_search_sort_type() {
        assert_eq!(SearchSortType::Default.as_order_str(), "totalrank");
        assert_eq!(SearchSortType::Play.as_order_str(), "click");
        assert_eq!(SearchSortType::Danmaku.as_order_str(), "dm");
        assert_eq!(SearchSortType::Newest.as_order_str(), "pubdate");
    }

    #[test]
    fn test_search_partition_deserialize() {
        let json = r#"{
            "page": 1,
            "pagesize": 20,
            "numResults": 100,
            "numPages": 5,
            "result": [
                {
                    "aid": 123,
                    "bvid": "BV1xx",
                    "title": "测试<em class=\"keyword\">视频</em>",
                    "play": 1000,
                    "danmaku": 50,
                    "author": "UP主",
                    "mid": 456,
                    "duration": "12:34"
                }
            ]
        }"#;
        let data: SearchPartitionData = serde_json::from_str(json).unwrap();
        assert_eq!(data.num_pages, 5);
        assert_eq!(data.result.len(), 1);
        let video = SearchVideo::from(data.result[0].clone());
        assert_eq!(video.bvid, "BV1xx");
        assert_eq!(video.play, 1000);
    }
}
