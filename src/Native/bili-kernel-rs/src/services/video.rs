//! 视频服务，对标原项目的 `Services.Media`（`IVideoDiscoveryService` 等）。
//!
//! 提供视频详情、播放地址等信息。

use crate::apis;
use crate::core::BiliHttpClient;
use crate::error::KernelResult;
use crate::models::common::BiliDataResponse;
use crate::models::video::{VideoInfo, VideoViewData};

/// 视频服务。
#[derive(Clone)]
pub struct VideoService {
    client: BiliHttpClient,
}

impl VideoService {
    /// 创建视频服务。
    pub fn new(client: BiliHttpClient) -> Self {
        VideoService { client }
    }

    /// 根据 bvid 获取视频详细信息。
    ///
    /// # 参数
    /// * `bvid` - 视频 BV 号，如 `BV1GJ411x7h7`
    pub async fn get_video_info(&self, bvid: &str) -> KernelResult<VideoInfo> {
        let bvid = urlencoding::encode(bvid);
        let url = format!("{}?bvid={}", apis::media::VIDEO_VIEW, bvid);
        let resp: BiliDataResponse<VideoViewData> = self.client.get_json(&url).await?;
        Ok(VideoInfo::from(resp.data))
    }

    /// 根据 aid 获取视频详细信息。
    ///
    /// # 参数
    /// * `aid` - 视频 aid（数字 id）
    pub async fn get_video_info_by_aid(&self, aid: i64) -> KernelResult<VideoInfo> {
        let url = format!("{}?aid={}", apis::media::VIDEO_VIEW, aid);
        let resp: BiliDataResponse<VideoViewData> = self.client.get_json(&url).await?;
        Ok(VideoInfo::from(resp.data))
    }
}
