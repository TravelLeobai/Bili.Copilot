//! 用户数据模型，对标原项目的 `UserProfile.cs`。

use serde::Deserialize;

/// 用户资料（对标 `UserProfile`）。
#[derive(Debug, Clone, Default)]
pub struct UserProfile {
    /// 用户 mid。
    pub id: String,
    /// 用户名。
    pub name: String,
    /// 用户头像 URL。
    pub avatar: String,
    /// 用户签名。
    pub sign: String,
    /// 是否大会员。
    pub is_vip: bool,
}

impl UserProfile {
    /// 是否为完整资料（头像 + id + 名称都齐全）。
    pub fn is_full_profile(&self) -> bool {
        !self.avatar.is_empty() && !self.id.is_empty() && !self.name.is_empty()
    }
}

/// bilibili `/x/web-interface/nav` 接口的 data 结构（当前登录用户信息）。
#[derive(Debug, Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct NavData {
    /// 是否登录。
    #[serde(default)]
    pub is_login: bool,
    /// 用户 mid。
    #[serde(default)]
    pub mid: i64,
    /// 用户名。
    #[serde(default)]
    pub uname: String,
    /// 用户头像。
    #[serde(default)]
    pub face: String,
    /// 用户签名。
    #[serde(default)]
    pub sign: String,
    /// 是否大会员。
    #[serde(default)]
    pub vip_status: i64,

    /// 等级信息（nav 响应用 `level_info` 下划线命名，而结构体是 camelCase，需显式覆盖）.
    #[serde(default, rename = "level_info")]
    pub level_info: LevelInfo,
    /// WBI 签名需要的图片 key（注意 bilibili 这个字段是下划线命名）。
    #[serde(default, rename = "wbi_img")]
    pub wbi_img: WbiImg,
}

/// WBI 签名图片（字段本身是下划线命名，无需 rename）。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct WbiImg {
    /// img_url。
    #[serde(default)]
    pub img_url: String,
    /// sub_url。
    #[serde(default)]
    pub sub_url: String,
}

impl From<NavData> for UserProfile {
    fn from(n: NavData) -> Self {
        UserProfile {
            id: n.mid.to_string(),
            name: n.uname,
            avatar: n.face,
            sign: n.sign,
            is_vip: n.vip_status == 1,
        }
    }
}

/// bilibili `/x/v2/account/myinfo` 接口的 data 结构。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct MyInfoData {
    /// 用户 mid。
    #[serde(default)]
    pub mid: i64,
    /// 用户名。
    #[serde(default)]
    pub name: String,
    /// 用户头像。
    #[serde(default)]
    pub face: String,
    /// 用户签名。
    #[serde(default)]
    pub sign: String,
    /// 是否大会员（1 为大会员）。
    #[serde(default)]
    pub vip: VipStatus,
    /// 等级信息（current_level 为当前等级）。
    #[serde(default)]
    pub level_info: LevelInfo,
    /// 是否硬核会员。
    #[serde(default, rename = "isHardcore")]
    pub is_hardcore: bool,
}

/// 用户等级信息。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct LevelInfo {
    /// 当前等级。
    #[serde(default)]
    pub current_level: i32,
}

/// 大会员状态。
#[derive(Debug, Clone, Default, Deserialize)]
pub struct VipStatus {
    /// 状态（1 为大会员）。
    #[serde(default)]
    pub status: i64,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_nav_deserialize() {
        let json = r#"{
            "isLogin": true,
            "mid": 123456,
            "uname": "测试用户",
            "face": "http://i0.hdslb.com/face.jpg",
            "sign": "签名",
            "vipStatus": 1,
            "wbi_img": {"img_url": "https://i0.hdslb.com/bfs/wbi/a.png", "sub_url": "https://i0.hdslb.com/bfs/wbi/b.png"}
        }"#;
        let nav: NavData = serde_json::from_str(json).unwrap();
        let profile = UserProfile::from(nav);
        assert_eq!(profile.id, "123456");
        assert_eq!(profile.name, "测试用户");
        assert!(profile.is_vip);
        assert!(profile.is_full_profile());
    }

    #[test]
    fn test_nav_not_logged_in() {
        // 未登录时 nav 返回 isLogin=false，mid=0
        let json = r#"{
            "isLogin": false,
            "mid": 0,
            "uname": "",
            "face": "",
            "sign": "",
            "vipStatus": 0,
            "wbi_img": {"img_url": "https://i0.hdslb.com/bfs/wbi/a.png", "sub_url": "https://i0.hdslb.com/bfs/wbi/b.png"}
        }"#;
        let nav: NavData = serde_json::from_str(json).unwrap();
        assert!(!nav.is_login);
        let profile = UserProfile::from(nav);
        assert!(!profile.is_full_profile());
    }
}
