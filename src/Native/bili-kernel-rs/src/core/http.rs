//! 统一 HTTP 客户端，对标原项目的 `BiliHttpClient.cs`。
//!
//! 负责：
//! - 统一 User-Agent
//! - Cookie 管理
//! - 响应校验（code != 0 抛错）
//! - JSON 解析

use crate::error::{KernelError, KernelResult};
use crate::models::common::BiliResponse;
use reqwest::{Client, Response};

/// bilibili 请求使用的 User-Agent（对标原项目）。
const USER_AGENT: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/116.0.0.0 Safari/537.36 Edg/116.0.1938.69";

/// 统一 HTTP 客户端。
#[derive(Clone)]
pub struct BiliHttpClient {
    client: Client,
}

impl Default for BiliHttpClient {
    fn default() -> Self {
        Self::new()
    }
}

impl BiliHttpClient {
    /// 创建新的 HTTP 客户端。
    pub fn new() -> Self {
        let client = Client::builder()
            .user_agent(USER_AGENT)
            .timeout(std::time::Duration::from_secs(30))
            .build()
            .expect("failed to build http client");
        BiliHttpClient { client }
    }

    /// 使用自定义 Cookie 字符串创建客户端。
    ///
    /// # 参数
    /// * `cookies` - Cookie 字符串，形如 `SESSDATA=xxx; bili_jct=yyy`
    pub fn with_cookies(cookies: &str) -> Self {
        let mut headers = reqwest::header::HeaderMap::new();
        if !cookies.is_empty() {
            if let Ok(value) = reqwest::header::HeaderValue::from_str(cookies) {
                headers.insert(reqwest::header::COOKIE, value);
            }
        }
        let client = Client::builder()
            .user_agent(USER_AGENT)
            .default_headers(headers)
            .timeout(std::time::Duration::from_secs(30))
            .build()
            .expect("failed to build http client");
        BiliHttpClient { client }
    }

    /// 获取底层 reqwest Client（供高级用法）。
    pub fn inner(&self) -> &Client {
        &self.client
    }

    /// 发送 GET 请求并解析为 JSON 结构。
    pub async fn get_json<T>(&self, url: &str) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
    {
        let resp = self.client.get(url).send().await?;
        let text = Self::read_and_check(resp).await?;
        serde_json::from_str(&text).map_err(KernelError::from)
    }

    /// 发送 GET 请求并解析为 JSON 结构（**不做业务码校验**）。
    ///
    /// 用于 nav 这类接口：未登录时返回 `code=-101`，但这是正常状态而非错误。
    /// 调用方需自行判断 `code` 字段。
    pub async fn get_json_raw<T>(&self, url: &str) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
    {
        let resp = self.client.get(url).send().await?;
        if !resp.status().is_success() {
            return Err(KernelError::Unknown(format!(
                "HTTP 状态码异常: {}",
                resp.status()
            )));
        }
        let text = resp.text().await?;
        serde_json::from_str(&text).map_err(KernelError::from)
    }

    /// 发送 GET 请求并返回响应文本。
    pub async fn get_text(&self, url: &str) -> KernelResult<String> {
        let resp = self.client.get(url).send().await?;
        Self::read_and_check(resp).await
    }

    /// 发送 POST 请求（表单）并解析为 JSON 结构。
    pub async fn post_form_json<T>(&self, url: &str, form: &[(&str, &str)]) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
    {
        let resp = self.client.post(url).form(form).send().await?;
        let text = Self::read_and_check(resp).await?;
        serde_json::from_str(&text).map_err(KernelError::from)
    }

    /// 发送 POST 请求（表单）并返回响应文本。
    pub async fn post_form_text(&self, url: &str, form: &[(&str, &str)]) -> KernelResult<String> {
        let resp = self.client.post(url).form(form).send().await?;
        Self::read_and_check(resp).await
    }

    /// 发送 POST 请求（JSON body）并解析为 JSON 结构。
    pub async fn post_json<T, B>(&self, url: &str, body: &B) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
        B: serde::Serialize + ?Sized,
    {
        let resp = self.client.post(url).json(body).send().await?;
        let text = Self::read_and_check(resp).await?;
        serde_json::from_str(&text).map_err(KernelError::from)
    }

    /// 读取响应文本并校验业务码。
    ///
    /// 对标原项目的 `ThrowIfResponseInvalidAsync`：
    /// - HTTP 状态码异常 → 抛错
    /// - 图片/二进制响应 → 直接返回（不校验业务码）
    /// - JSON 响应且 code != 0 → 抛 [`KernelError::Bili`]
    async fn read_and_check(resp: Response) -> KernelResult<String> {
        if !resp.status().is_success() {
            return Err(KernelError::Unknown(format!(
                "HTTP 状态码异常: {}",
                resp.status()
            )));
        }

        let content_type = resp
            .headers()
            .get(reqwest::header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .to_string();

        let body = resp.text().await?;

        // 图片/二进制响应不检查业务码
        if content_type.contains("image")
            || content_type.contains("grpc")
            || content_type.contains("octet-stream")
        {
            return Ok(body);
        }

        if body.trim().is_empty() {
            return Err(KernelError::EmptyResponse);
        }

        // 尝试解析为 BiliResponse，检查 code
        if let Ok(parsed) = serde_json::from_str::<BiliResponse>(&body) {
            if !parsed.is_success() {
                return Err(KernelError::Bili {
                    code: parsed.code,
                    message: parsed.message,
                });
            }
        }

        Ok(body)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_client_creation() {
        let client = BiliHttpClient::new();
        assert!(client.inner().get("https://example.com").build().is_ok());
    }
}
