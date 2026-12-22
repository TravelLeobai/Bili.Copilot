//! 用户服务，对标原项目的 `Services.User`（`IMyProfileService` 等）。
//!
//! 提供登录用户信息、用户卡片等接口。

use crate::apis;
use crate::core::BiliHttpClient;
use crate::error::KernelResult;
use crate::models::common::BiliDataResponse;
use crate::models::user::{MyInfoData, NavData, UserProfile};
use crate::models::video::{UserCardData, UserCardInfo};

/// 用户服务。
#[derive(Clone)]
pub struct UserService {
    client: BiliHttpClient,
}

impl UserService {
    /// 创建用户服务。
    pub fn new(client: BiliHttpClient) -> Self {
        UserService { client }
    }

    /// 获取当前登录用户信息（走 `/x/web-interface/nav`）。
    ///
    /// 这个接口同时返回 WBI 签名所需的 `wbi_img`，所以也常用于初始化签名器。
    ///
    /// # 说明
    /// 未登录时，nav 接口返回 `code=-101` 且 `data.is_login=false`，
    /// 这是**正常状态**而非错误，因此这里用 `get_json_raw` 绕过业务码校验，
    /// 返回 `NavData`（其 `is_login` 字段为 false）。
    pub async fn get_nav(&self) -> KernelResult<NavData> {
        let resp: BiliDataResponse<NavData> =
            self.client.get_json_raw(apis::passport::WEB_NAV).await?;
        Ok(resp.data)
    }

    /// 获取当前登录用户资料（简化为 `UserProfile`）。
    pub async fn get_my_profile(&self) -> KernelResult<UserProfile> {
        let nav = self.get_nav().await?;
        Ok(UserProfile::from(nav))
    }

    /// 获取指定用户的公开名片（`/x/web-interface/card`）。
    ///
    /// nav 接口不返回个性签名，且部分情况下头像为空；用名片补齐头像/签名/等级。
    pub async fn get_account_card(&self, mid: i64) -> KernelResult<UserCardInfo> {
        let url = format!("{}?mid={}", apis::account::USER_CARD, mid);
        let resp: BiliDataResponse<UserCardData> = self.client.get_json(&url).await?;
        Ok(UserCardInfo::from(resp.data))
    }

    /// 获取当前登录用户信息（走 `/x/v2/account/myinfo`，App 端接口）。
    pub async fn get_my_info(&self) -> KernelResult<MyInfoData> {
        let resp: BiliDataResponse<MyInfoData> =
            self.client.get_json(apis::account::MY_INFO).await?;
        Ok(resp.data)
    }
}
