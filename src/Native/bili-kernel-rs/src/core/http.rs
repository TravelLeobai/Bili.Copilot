//! 统一 HTTP 客户端，对标原项目的 `BiliHttpClient.cs`。
//!
//! 负责：
//! - 统一 User-Agent
//! - Cookie 管理（每请求附带 `Cookie` 头，不绑定到某个 client）
//! - 响应校验（HTTP 状态码错误 与 业务 code != 0 分开报错）
//! - JSON 解析（二进制/非法 UTF-8 不做粗暴的 lossy 文本转换）
//!
//! ## 连接复用
//!
//! 进程内只构建一次 [`reqwest::Client`]（`OnceLock` + `clone()`，clone 共享同一个
//! 连接池），所有 [`BiliHttpClient`] 实例共用它。`new()` / `with_cookies()` 不再
//! 各自新建连接池，只是把 Cookie 字符串保存在实例上、在每次发请求时加 `Cookie` 头。

use std::sync::OnceLock;
use std::time::Duration;

use reqwest::header::{HeaderValue, CONTENT_TYPE, COOKIE};
use reqwest::{Client, RequestBuilder, Response, StatusCode};

use crate::error::{KernelError, KernelResult};
use crate::models::common::BiliResponse;

/// bilibili 请求使用的 User-Agent（对标原项目）。
const USER_AGENT: &str = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/116.0.0.0 Safari/537.36 Edg/116.0.1938.69";

/// 连接超时。
const CONNECT_TIMEOUT: Duration = Duration::from_secs(15);
/// 整个请求（含读响应体）的超时。
const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);

/// 进程级共享的 reqwest Client（内部自带连接池，clone 是廉价的 Arc 拷贝）。
static SHARED_CLIENT: OnceLock<Client> = OnceLock::new();

/// 获取（首次构建）共享 Client 的一个克隆。
fn shared_client() -> Client {
    SHARED_CLIENT
        .get_or_init(|| {
            Client::builder()
                .local_address(std::net::IpAddr::V4(std::net::Ipv4Addr::UNSPECIFIED))
            .user_agent(USER_AGENT)
                .connect_timeout(CONNECT_TIMEOUT)
                .timeout(REQUEST_TIMEOUT)
                .pool_idle_timeout(Duration::from_secs(90))
                .pool_max_idle_per_host(10)
                .build()
                .expect("failed to build http client")
        })
        .clone()
}

/// 统一 HTTP 客户端。
///
/// `Clone` 会共享底层连接池；Cookie 只是实例上的一个头值，克隆时一并复制。
#[derive(Clone)]
pub struct BiliHttpClient {
    client: Client,
    cookie: Option<HeaderValue>,
}

impl Default for BiliHttpClient {
    fn default() -> Self {
        Self::new()
    }
}

impl BiliHttpClient {
    /// 创建新的 HTTP 客户端（不带 Cookie）。
    pub fn new() -> Self {
        BiliHttpClient {
            client: shared_client(),
            cookie: None,
        }
    }

    /// 返回当前 Cookie 值的副本，用作进程级缓存（如 WBI keys）的键。
    pub fn cookie_key(&self) -> String {
        match &self.cookie {
            Some(v) => v.to_str().unwrap_or_default().to_string(),
            None => String::new(),
        }
    }

    /// 使用自定义 Cookie 字符串创建客户端。
    ///
    /// Cookie 不是固定在 reqwest Client 的默认头里，而是在本实例每次请求时
    /// 以 `Cookie` 头附带的，因此不会污染其他 [`BiliHttpClient`] 实例。
    ///
    /// # 参数
    /// * `cookies` - Cookie 字符串，形如 `SESSDATA=xxx; bili_jct=yyy`
    pub fn with_cookies(cookies: &str) -> Self {
        BiliHttpClient {
            client: shared_client(),
            cookie: (if cookies.is_empty() {
                None
            } else {
                HeaderValue::from_str(cookies).ok()
            }),
        }
    }

    /// 获取底层 reqwest Client（供高级用法）。
    ///
    /// 注意：返回的是进程共享的 Client，**不包含**本实例的 Cookie。
    /// 需要携带 Cookie 的请求请走 `get_*` / `post_*` 方法，或自行加 `Cookie` 头。
    pub fn inner(&self) -> &Client {
        &self.client
    }

    /// 当前实例携带的 Cookie 头（调试/测试用）。
    fn cookie_header(&self) -> Option<&HeaderValue> {
        self.cookie.as_ref()
    }

    /// 给请求附带本实例的 Cookie 头（如有）。
    fn attach_cookie(&self, builder: RequestBuilder) -> RequestBuilder {
        match self.cookie_header() {
            Some(cookie) => builder.header(COOKIE, cookie.clone()),
            None => builder,
        }
    }

    /// 发送 GET 请求并解析为 JSON 结构。
    pub async fn get_json<T>(&self, url: &str) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
    {
        let resp = self.attach_cookie(self.client.get(url)).send().await?;
        let text = Self::read_and_check(resp, url).await?;
        Self::parse_json(&text, url)
    }

    /// 发送 GET 请求并解析为 JSON 结构（**不做业务码校验**）。
    ///
    /// 用于 nav 这类接口：未登录时返回 `code=-101`，但这是正常状态而非错误。
    /// 调用方需自行判断 `code` 字段。HTTP 状态码、二进制响应、非法 UTF-8 仍会报错。
    pub async fn get_json_raw<T>(&self, url: &str) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
    {
        let resp = self.attach_cookie(self.client.get(url)).send().await?;
        let text = Self::read_text(resp, url).await?;
        Self::parse_json(&text, url)
    }

    /// 发送 GET 请求并返回响应文本。
    pub async fn get_text(&self, url: &str) -> KernelResult<String> {
        let resp = self.attach_cookie(self.client.get(url)).send().await?;
        Self::read_and_check(resp, url).await
    }

    /// 发送 POST 请求（表单）并解析为 JSON 结构。
    pub async fn post_form_json<T>(&self, url: &str, form: &[(&str, &str)]) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
    {
        let resp = self
            .attach_cookie(self.client.post(url).form(form))
            .send()
            .await?;
        let text = Self::read_and_check(resp, url).await?;
        Self::parse_json(&text, url)
    }

    /// 发送 POST 请求（表单）并返回响应文本。
    pub async fn post_form_text(&self, url: &str, form: &[(&str, &str)]) -> KernelResult<String> {
        let resp = self
            .attach_cookie(self.client.post(url).form(form))
            .send()
            .await?;
        Self::read_and_check(resp, url).await
    }

    /// 发送 POST 请求（表单）并返回响应文本（**不做业务码校验**）。
    ///
    /// 用于扫码轮询这类“非 0 状态码也正常”的接口；调用方自行解析 `code`。
    pub async fn post_form_text_raw(
        &self,
        url: &str,
        form: &[(&str, &str)],
    ) -> KernelResult<String> {
        let resp = self
            .attach_cookie(self.client.post(url).form(form))
            .send()
            .await?;
        Self::read_text(resp, url).await
    }

    /// 发送 POST 请求（JSON body）并解析为 JSON 结构。
    pub async fn post_json<T, B>(&self, url: &str, body: &B) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
        B: serde::Serialize + ?Sized,
    {
        let resp = self
            .attach_cookie(self.client.post(url).json(body))
            .send()
            .await?;
        let text = Self::read_and_check(resp, url).await?;
        Self::parse_json(&text, url)
    }

    /// 读取响应文本并校验业务码。
    ///
    /// 对标原项目的 `ThrowIfResponseInvalidAsync`：
    /// - HTTP 状态码非 2xx → [`KernelError::HttpStatus`]
    /// - 空响应 → [`KernelError::EmptyResponse`]
    /// - 二进制内容 / 非法 UTF-8 → [`KernelError::InvalidResponse`]（不做 lossy 转换）
    /// - JSON 响应且 code != 0 → [`KernelError::Bili`]
    async fn read_and_check(resp: Response, url: &str) -> KernelResult<String> {
        let text = Self::read_text(resp, url).await?;
        Self::check_bili_code(&text)?;
        Ok(text)
    }

    /// 读取响应文本（只做 HTTP 层校验，不看业务码）。
    async fn read_text(resp: Response, url: &str) -> KernelResult<String> {
        let status = resp.status();
        Self::check_status(status, url)?;

        let content_type = resp
            .headers()
            .get(CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .to_string();

        let bytes = resp.bytes().await?;
        Self::interpret_body(&content_type, &bytes, url)
    }

    /// HTTP 状态码检查（非 2xx → `HttpStatus`，与业务码错误区分）。
    fn check_status(status: StatusCode, url: &str) -> KernelResult<()> {
        if status.is_success() {
            Ok(())
        } else {
            Err(KernelError::HttpStatus {
                status: status.as_u16(),
                url: url.to_string(),
            })
        }
    }

    /// 把响应体解释为文本：拒绝二进制/非法 UTF-8/空响应。
    fn interpret_body(content_type: &str, bytes: &[u8], url: &str) -> KernelResult<String> {
        if bytes.iter().all(|b| b.is_ascii_whitespace()) {
            return Err(KernelError::EmptyResponse);
        }
        if is_binary_content_type(content_type) {
            return Err(KernelError::InvalidResponse(format!(
                "响应为二进制内容（Content-Type: {}），不能按文本/JSON 解析（url={url}）",
                if content_type.is_empty() {
                    "未知"
                } else {
                    content_type
                }
            )));
        }
        String::from_utf8(bytes.to_vec()).map_err(|e| {
            KernelError::InvalidResponse(format!(
                "响应不是有效的 UTF-8 文本: {e}（url={url}，Content-Type={content_type}）"
            ))
        })
    }

    /// 若响应体是 bilibili 的业务 JSON 且 code != 0，返回 [`KernelError::Bili`]。
    fn check_bili_code(text: &str) -> KernelResult<()> {
        if let Ok(parsed) = serde_json::from_str::<BiliResponse>(text) {
            if !parsed.is_success() {
                return Err(KernelError::Bili {
                    code: parsed.code,
                    message: parsed.message,
                });
            }
        }
        Ok(())
    }

    /// 解析 JSON；失败时给出带 url 与响应片段的可读错误。
    fn parse_json<T>(text: &str, url: &str) -> KernelResult<T>
    where
        T: serde::de::DeserializeOwned,
    {
        serde_json::from_str(text).map_err(|e| {
            KernelError::InvalidResponse(format!(
                "解析 JSON 响应失败: {e}（url={url}，响应片段: {}）",
                snippet(text, 200)
            ))
        })
    }
}

/// 是否是不应转成字符串的二进制 Content-Type。
fn is_binary_content_type(content_type: &str) -> bool {
    let ct = content_type.to_ascii_lowercase();
    [
        "image/",
        "audio/",
        "video/",
        "application/octet-stream",
        "application/grpc",
        "application/pdf",
        "application/zip",
        "application/gzip",
        "application/x-protobuf",
        "application/protobuf",
    ]
    .iter()
    .any(|pat| ct.contains(pat))
}

/// 生成响应体片段（截断到 `max_chars` 个字符，控制字符替换为空格）。
fn snippet(text: &str, max_chars: usize) -> String {
    let total = text.chars().count();
    let mut out: String = text
        .chars()
        .take(max_chars)
        .map(|c| if c.is_control() { ' ' } else { c })
        .collect();
    if total > max_chars {
        out.push('…');
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_client_creation() {
        let client = BiliHttpClient::new();
        assert!(client.inner().get("https://example.com").build().is_ok());
        assert!(client.cookie_header().is_none());
    }

    #[test]
    fn test_cookie_is_per_instance() {
        let with = BiliHttpClient::with_cookies("SESSDATA=abc; bili_jct=def");
        let without = BiliHttpClient::new();
        assert_eq!(
            with.cookie_header().and_then(|v| v.to_str().ok()),
            Some("SESSDATA=abc; bili_jct=def")
        );
        assert!(without.cookie_header().is_none());
        // 空 Cookie 字符串等价于不带 Cookie
        assert!(BiliHttpClient::with_cookies("").cookie_header().is_none());
    }

    #[test]
    fn test_http_status_error_is_distinct_from_bili_error() {
        // HTTP 状态码错误 → HttpStatus
        let err = BiliHttpClient::check_status(StatusCode::NOT_FOUND, "https://x/api").unwrap_err();
        match err {
            KernelError::HttpStatus { status, url } => {
                assert_eq!(status, 404);
                assert_eq!(url, "https://x/api");
            }
            other => panic!("unexpected error: {other}"),
        }
        // 2xx 通过
        assert!(BiliHttpClient::check_status(StatusCode::OK, "https://x/api").is_ok());

        // 业务码错误 → Bili
        let err =
            BiliHttpClient::check_bili_code(r#"{"code":-101,"message":"账号未登录"}"#).unwrap_err();
        match err {
            KernelError::Bili { code, message } => {
                assert_eq!(code, -101);
                assert_eq!(message, "账号未登录");
            }
            other => panic!("unexpected error: {other}"),
        }
        // code=0 通过
        assert!(BiliHttpClient::check_bili_code(r#"{"code":0,"message":"0"}"#).is_ok());
    }

    #[test]
    fn test_binary_body_is_not_converted_to_string() {
        // 即使 bytes 里夹杂非法 UTF-8，也必须在 Content-Type 阶段拒绝
        let bytes = [0x89u8, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0xFF, 0xFE];
        let err = BiliHttpClient::interpret_body("image/png", &bytes, "https://x/img")
            .unwrap_err();
        assert!(matches!(err, KernelError::InvalidResponse(ref m) if m.contains("二进制")));
        assert!(is_binary_content_type("application/octet-stream"));
        assert!(is_binary_content_type("application/grpc+proto"));
        assert!(is_binary_content_type("video/mp4"));
        assert!(!is_binary_content_type("application/json; charset=utf-8"));
        assert!(!is_binary_content_type("text/plain; charset=utf-8"));
    }

    #[test]
    fn test_invalid_utf8_text_is_rejected() {
        let err = BiliHttpClient::interpret_body(
            "application/json",
            &[0xFF, 0xFE, 0x00],
            "https://x/api",
        )
        .unwrap_err();
        assert!(matches!(err, KernelError::InvalidResponse(ref m) if m.contains("UTF-8")));
    }

    #[test]
    fn test_empty_body() {
        let err =
            BiliHttpClient::interpret_body("application/json", b"  \r\n\t", "https://x/api")
                .unwrap_err();
        assert!(matches!(err, KernelError::EmptyResponse));
    }

    #[test]
    fn test_parse_json_error_is_readable() {
        let err = BiliHttpClient::parse_json::<serde_json::Value>(
            "<html>请完成验证</html>",
            "https://x/search",
        )
        .unwrap_err();
        let msg = err.to_string();
        assert!(msg.contains("解析 JSON 响应失败"));
        assert!(msg.contains("https://x/search"));
        assert!(msg.contains("<html>"));

        // 正常的 BiliDataResponse 可解析
        let v: serde_json::Value =
            BiliHttpClient::parse_json(r#"{"code":0,"message":"0","data":{}}"#, "https://x/api")
                .unwrap();
        assert_eq!(v["code"], 0);
    }

    #[test]
    fn test_snippet_truncates_on_char_boundary() {
        let long = "中".repeat(300);
        let s = snippet(&long, 200);
        assert_eq!(s.chars().count(), 201); // 200 个字符 + …
        assert!(s.ends_with('…'));
        assert_eq!(snippet("短", 200), "短");
    }
}
