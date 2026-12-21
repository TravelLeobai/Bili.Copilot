//! 认证（登录）数据模型，对标原项目的 `Models/Authorization`。

use serde::Deserialize;

/// 登录二维码信息（对标 `TVQRCode`）。
#[derive(Debug, Clone, Deserialize)]
pub struct QrCode {
    /// 二维码数据地址（可用此 URL 生成二维码图片）。
    #[serde(default)]
    pub url: String,
    /// 验证码（轮询扫码状态用）。
    #[serde(default, rename = "auth_code")]
    pub auth_code: String,
}

/// 令牌信息（对标 `BiliToken`）。
#[derive(Debug, Clone, Deserialize)]
pub struct BiliToken {
    /// 用户 mid。
    #[serde(default)]
    pub mid: i64,
    /// 访问令牌。
    #[serde(default, rename = "access_token")]
    pub access_token: String,
    /// 刷新令牌。
    #[serde(default, rename = "refresh_token")]
    pub refresh_token: String,
    /// 过期时间（相对秒数）。
    #[serde(default, rename = "expires_in")]
    pub expires_in: i64,
    /// Cookie 信息。
    #[serde(default, rename = "cookie_info")]
    pub cookie_info: Option<CookieInfo>,
}

/// Cookie 信息（对标 `BiliCookiesResponse`）。
#[derive(Debug, Clone, Deserialize)]
pub struct CookieInfo {
    /// Cookie 列表。
    #[serde(default)]
    pub cookies: Vec<Cookie>,
}

/// 单个 Cookie（对标 `BiliCookies`）。
#[derive(Debug, Clone, Deserialize)]
pub struct Cookie {
    /// 名称。
    #[serde(default)]
    pub name: String,
    /// 值。
    #[serde(default)]
    pub value: String,
}

impl BiliToken {
    /// 将 cookie_info 转换为标准的 Cookie 字符串（`k1=v1; k2=v2`）。
    ///
    /// 用于传给 BBDown 下载或 HTTP 客户端。
    pub fn to_cookie_string(&self) -> String {
        match &self.cookie_info {
            Some(info) => info
                .cookies
                .iter()
                .filter(|c| !c.name.is_empty())
                .map(|c| format!("{}={}", c.name, c.value))
                .collect::<Vec<_>>()
                .join("; "),
            None => String::new(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_qr_code_deserialize() {
        let json = r#"{"url":"https://passport.bilibili.com/x/passport-tv-login/h5/qrcode/auth?auth_code=abc","auth_code":"abc"}"#;
        let qr: QrCode = serde_json::from_str(json).unwrap();
        assert_eq!(qr.auth_code, "abc");
        assert!(qr.url.contains("auth_code=abc"));
    }

    #[test]
    fn test_token_deserialize_and_cookie() {
        let json = r#"{
            "mid": 123,
            "access_token": "token123",
            "refresh_token": "refresh123",
            "expires_in": 2592000,
            "cookie_info": {
                "cookies": [
                    {"name": "SESSDATA", "value": "abc"},
                    {"name": "bili_jct", "value": "xyz"}
                ]
            }
        }"#;
        let token: BiliToken = serde_json::from_str(json).unwrap();
        assert_eq!(token.mid, 123);
        assert_eq!(token.access_token, "token123");
        let cookie_str = token.to_cookie_string();
        assert!(cookie_str.contains("SESSDATA=abc"));
        assert!(cookie_str.contains("bili_jct=xyz"));
    }
}
