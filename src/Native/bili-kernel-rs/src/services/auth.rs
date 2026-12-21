//! 登录认证服务，对标原项目的 `Authorizers.TV`（`TvAuthorizeClient`）。
//!
//! 实现 TV 端扫码登录流程：
//! 1. 获取二维码（`auth_code` + `url`）
//! 2. 轮询扫码状态，直到用户扫码确认
//! 3. 成功后提取访问令牌和 Cookie
//!
//! 状态码含义（对标 `QRCodeStatus`）：
//! - `0`：登录成功（返回 token）
//! - `86090` / `86039`：已扫码，等待用户确认
//! - `86038` / `-3`：二维码已过期
//! - 其他：失败

use crate::apis;
use crate::core::auth::{sort_params, ApiType, BiliAuthenticator, APP_KEY, BUILD_NUMBER};
use crate::core::BiliHttpClient;
use crate::error::{KernelError, KernelResult};
use crate::models::auth::{BiliToken, QrCode};
use crate::models::common::BiliDataResponse;

/// 登录认证服务。
#[derive(Clone)]
pub struct AuthService {
    client: BiliHttpClient,
    /// 本地标识（用于二维码登录会话）。
    local_id: String,
}

impl AuthService {
    /// 创建认证服务。
    pub fn new(client: BiliHttpClient) -> Self {
        AuthService {
            client,
            local_id: generate_local_id(),
        }
    }

    /// 获取登录二维码。
    ///
    /// 返回二维码信息（含 `url` 和 `auth_code`），
    /// 调用方需用 `url` 生成二维码图片给用户扫码。
    ///
    /// 对标原项目 `GetQRCodeAsync`：使用 APP 签名（appkey + mobi_app + platform + ts + sign）。
    pub async fn get_qr_code(&self) -> KernelResult<QrCode> {
        let form = self.build_app_signed_form(&[("local_id", self.local_id.clone())]);
        let form_refs: Vec<(&str, &str)> =
            form.iter().map(|(k, v)| (k.as_str(), v.as_str())).collect();

        let resp: BiliDataResponse<QrCode> = self
            .client
            .post_form_json(apis::passport::QR_CODE, &form_refs)
            .await?;
        Ok(resp.data)
    }

    /// 构造带 APP 签名的表单参数。
    ///
    /// 对标原项目 `AuthorizeRequestParameters`（`ApiType=App, ForceNoToken=true`）：
    /// - 添加 `build`、`appkey`、`mobi_app`、`platform`、`ts`
    /// - 计算 `sign = md5(sort(params) + appsecret)`
    fn build_app_signed_form(&self, base: &[(&str, String)]) -> Vec<(String, String)> {
        let mut params: Vec<(&str, String)> = base.to_vec();

        // 添加 APP 设备参数
        params.push(("build", BUILD_NUMBER.to_string()));
        params.push(("appkey", APP_KEY.to_string()));
        params.push(("mobi_app", "iphone".to_string()));
        params.push(("platform", "ios".to_string()));
        params.push((
            "ts",
            crate::core::auth::current_timestamp_seconds().to_string(),
        ));

        // 计算 sign
        let query = sort_params(&params);
        let sign = BiliAuthenticator::sign_app(&query, ApiType::App);

        // 转回拥有所有权的形式，便于后续转 (&str, &str)
        let mut result: Vec<(String, String)> = params
            .into_iter()
            .map(|(k, v)| (k.to_string(), v))
            .collect();
        result.push(("sign".to_string(), sign));
        result
    }

    /// 轮询扫码状态，直到登录成功或超时。
    ///
    /// # 参数
    /// * `qr_code` - 二维码信息
    /// * `interval` - 轮询间隔（秒）
    /// * `max_attempts` - 最大轮询次数
    ///
    /// # 返回
    /// 登录成功返回令牌（含 Cookie）；过期/失败返回错误。
    pub async fn wait_scan(
        &self,
        qr_code: &QrCode,
        interval_secs: u64,
        max_attempts: u32,
    ) -> KernelResult<BiliToken> {
        for _ in 0..max_attempts {
            let status = self.poll_scan_status(&qr_code.auth_code).await?;
            match status {
                ScanStatus::Success(token) => return Ok(token),
                ScanStatus::Waiting => {
                    tokio::time::sleep(std::time::Duration::from_secs(interval_secs)).await;
                }
                ScanStatus::Expired => {
                    return Err(KernelError::Unknown(
                        "二维码已过期，请刷新二维码".to_string(),
                    ));
                }
                ScanStatus::Failed(code) => {
                    return Err(KernelError::Unknown(format!(
                        "二维码扫描失败 (code={code})"
                    )));
                }
            }
        }

        Err(KernelError::Unknown(format!(
            "等待扫码超时（超过 {max_attempts} 次轮询）"
        )))
    }

    /// 单次轮询扫码状态。
    async fn poll_scan_status(&self, auth_code: &str) -> KernelResult<ScanStatus> {
        let base = [
            ("auth_code", auth_code.to_string()),
            ("local_id", self.local_id.clone()),
            ("guid", generate_guid()),
        ];
        let form = self.build_app_signed_form(&base);
        let form_refs: Vec<(&str, &str)> =
            form.iter().map(|(k, v)| (k.as_str(), v.as_str())).collect();

        // 注意：这里不能用 post_form_json 的自动业务码校验，
        // 因为 poll 接口在"未扫码"时返回 code=86090 等非 0 状态码，
        // 需要用 raw 方式拿到原始响应，自行判断状态码。
        let url = apis::passport::QR_CODE_CHECK;
        let resp = self
            .client
            .inner()
            .post(url)
            .form(&form_refs)
            .send()
            .await?;

        let text = resp.text().await?;
        let value: serde_json::Value = serde_json::from_str(&text)?;

        let code = value["code"].as_i64().unwrap_or(0);

        match code {
            0 => {
                // 登录成功，解析 token
                let data: BiliDataResponse<BiliToken> = serde_json::from_str(&text)?;
                Ok(ScanStatus::Success(data.data))
            }
            86090 | 86039 => Ok(ScanStatus::Waiting),
            86038 | -3 => Ok(ScanStatus::Expired),
            _ => Ok(ScanStatus::Failed(code)),
        }
    }
}

/// 扫码轮询状态。
enum ScanStatus {
    /// 登录成功，携带令牌。
    Success(BiliToken),
    /// 等待用户扫码/确认。
    Waiting,
    /// 二维码已过期。
    Expired,
    /// 扫描失败。
    Failed(i64),
}

/// 生成 local_id（32 位随机十六进制，对标 C# 的 `Guid.NewGuid().ToString("N")`）。
fn generate_local_id() -> String {
    random_hex(32)
}

/// 生成 guid（对标 C# 的 `Guid.NewGuid().ToString()`）。
fn generate_guid() -> String {
    // C# Guid.ToString() 返回 8-4-4-4-12 格式，这里生成同格式
    format!(
        "{}-{}-{}-{}-{}",
        random_hex(8),
        random_hex(4),
        random_hex(4),
        random_hex(4),
        random_hex(12)
    )
}

/// 生成 n 位随机十六进制字符串（基于时间戳 + 进程内计数器，满足唯一性需求）。
fn random_hex(len: usize) -> String {
    use std::sync::atomic::{AtomicU64, Ordering};
    static COUNTER: AtomicU64 = AtomicU64::new(0);
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_nanos() as u64)
        .unwrap_or(0);
    let seq = COUNTER.fetch_add(1, Ordering::Relaxed);
    let mut seed = now ^ seq.wrapping_mul(0x9E37_79B9_7F4A_7C15);
    let mut out = String::with_capacity(len);
    for _ in 0..len {
        // xorshift64
        seed ^= seed << 13;
        seed ^= seed >> 7;
        seed ^= seed << 17;
        let nibble = (seed & 0xF) as u8;
        out.push(char::from_digit(nibble as u32, 16).unwrap_or('0'));
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_generate_local_id() {
        let id = generate_local_id();
        assert_eq!(id.len(), 32);
        assert!(id.chars().all(|c| c.is_ascii_hexdigit()));
    }

    #[test]
    fn test_generate_guid() {
        let guid = generate_guid();
        // 8-4-4-4-12 = 36 字符（含 4 个连字符）
        assert_eq!(guid.len(), 36);
        assert_eq!(guid.chars().filter(|&c| c == '-').count(), 4);
    }
}
