//! 视频服务，对标原项目的 `Services.Media`（`IVideoDiscoveryService` 等）。
//!
//! 提供视频详情、播放地址等信息。

use serde::de::DeserializeOwned;

use crate::apis;
use crate::core::BiliHttpClient;
use crate::error::{KernelError, KernelResult};
use crate::models::common::BiliDataResponse;
use crate::models::video::{
    RelatedVideoData, UserCardData, UserCardInfo, UserRelationData, VideoCoinsData,
    VideoFavouredData, VideoInfo, VideoLikeData, VideoRelation, VideoStatusResponse, VideoTag,
    VideoViewData,
};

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

    /// 获取与指定视频相关的推荐视频（`/x/web-interface/archive/related`）。
    ///
    /// 公开接口，实测未登录（不带 Cookie）返回 `code=0` 与 `data[]`（约 40 条）。
    /// 单项字段与 view 接口基本一致，但 `stat` / `owner` 可能缺失，映射时按默认值处理。
    /// 业务失败（非 0 code，例如风控）返回 [`KernelError::Bili`]。
    ///
    /// # 参数
    /// * `bvid` - 视频 BV 号
    pub async fn get_video_related(&self, bvid: &str) -> KernelResult<Vec<VideoInfo>> {
        let url = format!(
            "{}?bvid={}",
            apis::media::VIDEO_RECOMMEND,
            urlencoding::encode(bvid)
        );
        let items: Vec<RelatedVideoData> = self.get_status_payload(&url).await?;
        Ok(items.into_iter().map(VideoInfo::from).collect())
    }

    /// 获取用户卡片信息（`/x/web-interface/card`）。
    ///
    /// 公开接口，实测未登录返回 `code=0`；`data.card.mid` 是**字符串**，
    /// `data.card.fans` 与 `data.follower` 同值，缺失的字段按默认值处理。
    /// 业务失败（非 0 code）返回 [`KernelError::Bili`]。
    ///
    /// # 参数
    /// * `mid` - 用户 mid
    pub async fn get_user_card(&self, mid: i64) -> KernelResult<UserCardInfo> {
        let url = format!("{}?mid={}", apis::account::USER_CARD, mid);
        let data: UserCardData = self.get_status_payload(&url).await?;
        Ok(UserCardInfo::from(data))
    }

    /// 读取状态类接口（点赞/投币/收藏/关注/标签）。
    ///
    /// 这些接口未登录时会返回 `code=-101`（没有 `data`），不是 HTTP 层错误，
    /// 所以走 [`BiliHttpClient::get_json_raw`] 绕过统一业务码校验，由这里判定：
    /// - `code == 0`：返回 `data`；字段缺失或为 `null` 时用 `T::default()`（不报错）。
    /// - `code != 0`：返回 [`KernelError::Bili`]（保留原始 `code`/`message`），**不**伪造全 false。
    async fn get_status_payload<T>(&self, url: &str) -> KernelResult<T>
    where
        T: DeserializeOwned + Default,
    {
        let resp: VideoStatusResponse<T> = self.client.get_json_raw(url).await?;
        if resp.code != 0 {
            return Err(KernelError::Bili {
                code: resp.code,
                message: resp.message,
            });
        }
        Ok(resp.data.unwrap_or_default())
    }

    /// 获取视频的标签名称列表（`/x/tag/archive/tags`）。
    ///
    /// # 说明
    /// 这是公开接口，未登录也能正常返回 `code=0`（已实测）。
    /// - 返回结果按接口顺序给出 `tag_name`，空名称会被过滤掉。
    /// - 业务失败（非 0 code，例如风控 `-352`）返回 [`KernelError::Bili`]。
    pub async fn get_video_tags(&self, bvid: &str) -> KernelResult<Vec<String>> {
        let url = format!(
            "{}?bvid={}",
            apis::media::VIDEO_TAGS,
            urlencoding::encode(bvid)
        );
        let tags: Vec<VideoTag> = self.get_status_payload(&url).await?;
        Ok(tags
            .into_iter()
            .map(|tag| tag.tag_name)
            .filter(|name| !name.is_empty())
            .collect())
    }

    /// 获取当前登录用户对该视频 / UP 主的关系状态（点赞、投币、收藏、关注）。
    ///
    /// # 请求的接口
    /// 四个接口都要求登录（已实测未登录时均返回 `code=-101`）：
    /// - 点赞：`/x/web-interface/archive/has/like?bvid=`
    /// - 投币：`/x/web-interface/archive/coins?bvid=`
    /// - 收藏：`/x/v2/fav/video/favoured?aid=`（`aid <= 0` 时退回用 `bvid`）
    /// - 关注：`/x/relation?fid=owner_mid`
    ///
    /// # 未登录 / 出错语义
    /// 这里**不**用“全 false”兜底：任一接口业务码非 0 时整体返回
    /// [`KernelError::Bili`]。未登录时 `code == -101`，调用方应据此显示“未登录”，
    /// 而不是当成“已登录但未点赞/未投币/未收藏/未关注”。
    ///
    /// `code == 0` 但 `data` 缺失 / 为 `null` 时按默认值 `false` 处理，不报错。
    /// `owner_mid <= 0` 时跳过关注查询，`followed` 为 `false`。
    ///
    /// # 参数
    /// * `bvid` - 视频 BV 号
    /// * `aid` - 视频 aid（收藏接口用）
    /// * `owner_mid` - 视频 UP 主的 mid（关注接口用）
    pub async fn get_video_relation(
        &self,
        bvid: &str,
        aid: i64,
        owner_mid: i64,
    ) -> KernelResult<VideoRelation> {
        let bvid_enc = urlencoding::encode(bvid);
        let like_url = format!("{}?bvid={}", apis::media::VIDEO_HAS_LIKE, bvid_enc);
        let coins_url = format!("{}?bvid={}", apis::media::VIDEO_COINS, bvid_enc);
        let fav_query = if aid > 0 {
            format!("aid={aid}")
        } else {
            format!("bvid={bvid_enc}")
        };
        let fav_url = format!("{}?{}", apis::media::VIDEO_FAVOURED, fav_query);
        let relation_url = format!("{}?fid={}", apis::media::USER_RELATION, owner_mid);

        // 四个请求互不依赖，并发发出；任一失败（如 -101）即整体返回 Err。
        let like_fut = self.get_status_payload::<VideoLikeData>(&like_url);
        let coins_fut = self.get_status_payload::<VideoCoinsData>(&coins_url);
        let fav_fut = self.get_status_payload::<VideoFavouredData>(&fav_url);
        let relation_fut = async {
            if owner_mid <= 0 {
                Ok::<Option<UserRelationData>, KernelError>(None)
            } else {
                self.get_status_payload::<UserRelationData>(&relation_url)
                    .await
                    .map(Some)
            }
        };
        let (like, coins, favoured, relation) =
            tokio::try_join!(like_fut, coins_fut, fav_fut, relation_fut)?;

        Ok(VideoRelation {
            liked: like.is_liked(),
            coined: coins.multiply > 0,
            favorited: favoured.favoured,
            followed: relation.map(|r| r.is_followed()).unwrap_or(false),
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_user_relation_followed_from_attribute() {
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
        assert!(!UserRelationData {
            attribute: 0,
            ..Default::default()
        }
        .is_followed());
        assert!(!UserRelationData {
            attribute: 128,
            ..Default::default()
        }
        .is_followed());
    }

    #[test]
    fn test_relation_from_parts() {
        // 纯映射校验：点赞/投币/收藏/关注四个 bool 的来源
        let like = serde_json::from_str::<VideoStatusResponse<VideoLikeData>>(
            r#"{"code":0,"message":"0","data":1}"#,
        )
        .unwrap()
        .data
        .unwrap_or_default();
        let coins = serde_json::from_str::<VideoStatusResponse<VideoCoinsData>>(
            r#"{"code":0,"message":"0","data":{"multiply":2}}"#,
        )
        .unwrap()
        .data
        .unwrap_or_default();
        let fav = serde_json::from_str::<VideoStatusResponse<VideoFavouredData>>(
            r#"{"code":0,"message":"0","data":{"count":1,"favoured":true}}"#,
        )
        .unwrap()
        .data
        .unwrap_or_default();
        let rel = serde_json::from_str::<VideoStatusResponse<UserRelationData>>(
            r#"{"code":0,"message":"0","data":{"mid":2,"attribute":6}}"#,
        )
        .unwrap()
        .data;

        let relation = VideoRelation {
            liked: like.is_liked(),
            coined: coins.multiply > 0,
            favorited: fav.favoured,
            followed: rel.map(|r| r.is_followed()).unwrap_or(false),
        };
        assert_eq!(
            relation,
            VideoRelation {
                liked: true,
                coined: true,
                favorited: true,
                followed: true,
            }
        );
        // 空数据默认全 false
        assert_eq!(
            VideoRelation::default(),
            VideoRelation {
                liked: false,
                coined: false,
                favorited: false,
                followed: false,
            }
        );
    }
}
