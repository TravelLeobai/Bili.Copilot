//! 签名认证器，对标原项目的 `BiliAuthenticator.cs`。
//!
//! 实现 bilibili 的三种签名机制：
//! - **APP 签名**：`sort(params) + appsecret` 的 MD5
//! - **WBI 签名**：`sort(params) + mixinKey` 的 MD5（mixinKey 从 nav 接口获取）
//! - **RID 签名**：`wts + sort(params) + mixinKey` 的 MD5
//!
//! 以及 CSRF token 提取。

use std::collections::HashMap;
use std::sync::{Mutex, OnceLock};
use std::time::{Duration, Instant};

use crate::apis;
use crate::core::http::BiliHttpClient;
use crate::error::{KernelError, KernelResult};
use crate::models::common::BiliDataResponse;
use crate::models::user::NavData;

/// 进程级 WBI key 缓存（按 Cookie 区分）：避免每次 WBI 请求都先拉 nav。
///
/// 值是 `(写入时间, img_url, sub_url)`；缓存的是原始 url 而不是 mixin key，
/// 命中时重新走 [`BiliAuthenticator::init_wbi_from_urls`] 得到同样的 mixin key。
static WBI_KEY_CACHE: OnceLock<Mutex<HashMap<String, (Instant, String, String)>>> = OnceLock::new();

/// WBI key 缓存有效期（mix key 会轮换，30 分钟后重新拉取）。
const WBI_KEY_CACHE_TTL: Duration = Duration::from_secs(30 * 60);

fn wbi_key_cache() -> &'static Mutex<HashMap<String, (Instant, String, String)>> {
    WBI_KEY_CACHE.get_or_init(|| Mutex::new(HashMap::new()))
}

/// App 端 AppKey（iOS）。
pub const APP_KEY: &str = "27eb53fc9058f8c3";
/// App 端 AppSecret（iOS）。
pub const APP_SECRET: &str = "c2ed53a74eeefe3cf99fbd01d8c9c375";
/// Web 端 AppKey。
pub const WEB_KEY: &str = "aa1e74ee4874176e";
/// Web 端 AppSecret。
pub const WEB_SECRET: &str = "54e6a9a31b911cd5fc0daa66ebf94bc4";
/// 构建号。
pub const BUILD_NUMBER: &str = "80200100";

/// WBI 签名的 mixin key 重排表（对标原项目的 `MIXIN_KEY_ENC_TAB`）。
const MIXIN_KEY_ENC_TAB: [usize; 64] = [
    46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35, 27, 43, 5, 49, 33, 9, 42, 19, 29,
    28, 14, 39, 12, 38, 41, 13, 37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4, 22, 25,
    54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52,
];

/// API 类型，对标原项目的 `BiliApiType`。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ApiType {
    /// App API，需要 access_key。
    App,
    /// 网页 API，需要 cookie。
    Web,
    /// 不添加 appkey 和 token。
    None,
}

/// 签名认证器。
#[derive(Clone, Default)]
pub struct BiliAuthenticator {
    /// mixin key（WBI/RID 签名用），从 nav 接口初始化。
    mixin_key: Option<String>,
}

impl BiliAuthenticator {
    /// 创建新的认证器（mixin key 尚未初始化，需要调用 [`init_wbi`](Self::init_wbi)）。
    pub fn new() -> Self {
        BiliAuthenticator { mixin_key: None }
    }

    /// 用已有的 mixin key 创建认证器（跳过 nav 请求）。
    pub fn with_mixin_key(mixin_key: impl Into<String>) -> Self {
        BiliAuthenticator {
            mixin_key: Some(mixin_key.into()),
        }
    }

    /// 获取当前 mixin key。
    pub fn mixin_key(&self) -> Option<&str> {
        self.mixin_key.as_deref()
    }

    /// 从 nav 接口的 wbi_img 数据初始化 mixin key。
    ///
    /// # 参数
    /// * `img_url` - wbi_img.img_url
    /// * `sub_url` - wbi_img.sub_url
    ///
    /// 对标原项目的 `InitializeWbiAsync`（GenerateWbi 部分）。
    pub fn init_wbi_from_urls(&mut self, img_url: &str, sub_url: &str) {
        let img = file_stem(img_url);
        let sub = file_stem(sub_url);
        let key = format!("{img}{sub}");
        self.mixin_key = Some(generate_wbi(&key));
    }

    /// 从 nav 接口完整响应 JSON 初始化 mixin key（一步到位）。
    pub fn init_wbi_from_nav_json(&mut self, nav_json: &str) -> KernelResult<()> {
        let v: serde_json::Value = serde_json::from_str(nav_json)?;
        let img_url = v["data"]["wbi_img"]["img_url"].as_str().unwrap_or("");
        let sub_url = v["data"]["wbi_img"]["sub_url"].as_str().unwrap_or("");
        if img_url.is_empty() || sub_url.is_empty() {
            return Err(KernelError::Unknown(
                "nav 响应中缺少 wbi_img 数据".to_string(),
            ));
        }
        self.init_wbi_from_urls(img_url, sub_url);
        Ok(())
    }

    /// 为某个 [`BiliHttpClient`] 获取可用的 WBI 认证器。
    ///
    /// 优先命中按 Cookie 区分的进程级缓存（30 分钟有效），未命中或过期时请求
    /// `nav` 接口拉取 `wbi_img` 并写入缓存。与 `SearchService` 使用同一套
    /// 「nav → wbi_img → mixin key」思路，但缓存独立（搜索服务不在此次改动范围）。
    pub async fn for_client(client: &BiliHttpClient) -> KernelResult<Self> {
        let cache_key = client.cookie_key();
        if let Ok(guard) = wbi_key_cache().lock() {
            if let Some((at, img, sub)) = guard.get(&cache_key) {
                if at.elapsed() < WBI_KEY_CACHE_TTL {
                    let mut auth = BiliAuthenticator::new();
                    auth.init_wbi_from_urls(img, sub);
                    return Ok(auth);
                }
            }
        }
        Self::refresh_for_client(client).await
    }

    /// 强制请求 `nav` 重新拉取 `wbi_img`，刷新当前客户端的 mixin key 并更新缓存。
    pub async fn refresh_for_client(client: &BiliHttpClient) -> KernelResult<Self> {
        let resp: BiliDataResponse<NavData> =
            client.get_json_raw(apis::passport::WEB_NAV).await?;
        let wbi = resp.data.wbi_img;
        if wbi.img_url.is_empty() || wbi.sub_url.is_empty() {
            return Err(KernelError::Unknown(
                "nav 响应中缺少 wbi_img 数据，无法初始化 WBI 签名".to_string(),
            ));
        }
        let mut auth = BiliAuthenticator::new();
        auth.init_wbi_from_urls(&wbi.img_url, &wbi.sub_url);
        if let Ok(mut guard) = wbi_key_cache().lock() {
            guard.insert(
                client.cookie_key(),
                (Instant::now(), wbi.img_url, wbi.sub_url),
            );
        }
        Ok(auth)
    }

    /// 计算 APP 签名（md5(sort(params) + secret)）。
    ///
    /// # 参数
    /// * `params` - 已排序的参数（调用方负责排序，见 [`sort_params`]）
    /// * `api_type` - API 类型，决定用 App 还是 Web 的 secret
    pub fn sign_app(params: &str, api_type: ApiType) -> String {
        let secret = match api_type {
            ApiType::Web => WEB_SECRET,
            _ => APP_SECRET,
        };
        md5_hex(&format!("{params}{secret}"))
    }

    /// 计算 WBI 签名（md5(sort(params) + mixin_key)）。
    ///
    /// 需要先初始化 mixin key。
    pub fn sign_wbi(&self, params: &str) -> KernelResult<String> {
        let mixin_key = self.mixin_key.as_deref().ok_or_else(|| {
            KernelError::Unknown("mixin key 未初始化，请先调用 init_wbi".to_string())
        })?;
        Ok(md5_hex(&format!("{params}{mixin_key}")))
    }

    /// 计算 RID 签名（md5(sort(params_with_wts) + mixin_key)）。
    ///
    /// 需要在参数里先加入 `wts`（秒级时间戳），然后排序，再拼 mixin_key。
    pub fn sign_rid(&self, params: &str) -> KernelResult<String> {
        // RID 签名其实就是 WBI 签名，只是参数里多了 wts
        self.sign_wbi(params)
    }

    /// 构造完整的 WBI 签名查询字符串（含 `w_rid` 参数）。
    ///
    /// 对标 B 站 Web 端 `encWbi` 流程：
    /// 1. 在参数中加入 `wts`（秒级时间戳），函数内部会去掉调用方传入的 `wts`/`w_rid`
    /// 2. 过滤参数值中的 `!'()*` 字符
    /// 3. 按 key 升序排序
    /// 4. 按 `encodeURIComponent` 规则（十六进制大写、空格为 `%20` 而非 `+`）编码
    /// 5. 计算 `md5(sorted_query + mixin_key)` 得到 `w_rid`
    /// 6. 把 `w_rid` 追加到查询字符串末尾
    ///
    /// # 参数
    /// * `params` - 除 `wts`/`w_rid` 外的原始参数（**未编码**的文本，
    ///   本方法内部会做 WBI 规定的过滤与编码，调用方不要重复编码）
    ///
    /// # 返回
    /// 完整的查询字符串，例如 `keyword=%E6%B5%8B%E8%AF%95&page=1&wts=1700000000&w_rid=abc...`
    pub fn build_wbi_query(&self, params: &[(&str, String)]) -> KernelResult<String> {
        self.build_wbi_query_at(params, current_timestamp_seconds())
    }

    /// 与 [`build_wbi_query`](Self::build_wbi_query) 相同，但使用指定的 `wts`（便于单测）。
    fn build_wbi_query_at(&self, params: &[(&str, String)], wts: u64) -> KernelResult<String> {
        // 合并参数：去掉调用方可能误传的 wts / w_rid，并过滤值中的 !'()*
        let mut all: Vec<(String, String)> = params
            .iter()
            .filter(|(k, _)| *k != "wts" && *k != "w_rid")
            .map(|(k, v)| (k.to_string(), sanitize_wbi_value(v)))
            .collect();
        all.push(("wts".to_string(), wts.to_string()));

        // 按 key 升序排序（B 站前端 Object.keys(params).sort()）
        all.sort_by(|a, b| a.0.cmp(&b.0));

        // 按 encodeURIComponent 规则编码后拼接
        let sorted_query = all
            .iter()
            .map(|(k, v)| {
                format!(
                    "{}={}",
                    encode_uri_component(k),
                    encode_uri_component(v)
                )
            })
            .collect::<Vec<_>>()
            .join("&");

        // 计算 w_rid
        let w_rid = self.sign_wbi(&sorted_query)?;

        // 追加 w_rid
        Ok(format!("{sorted_query}&w_rid={w_rid}"))
    }

    /// 从 Cookie 字符串提取 CSRF token（bili_jct）。
    ///
    /// 对标原项目的 `GetCsrfToken`。
    pub fn csrf_token(cookie: &str) -> Option<String> {
        cookie.split(';').map(|s| s.trim()).find_map(|kv| {
            let mut parts = kv.splitn(2, '=');
            let key = parts.next()?.trim();
            let value = parts.next()?.trim();
            if key == "bili_jct" && !value.is_empty() {
                Some(value.to_string())
            } else {
                None
            }
        })
    }
}

/// 将键值对参数按 key 排序并拼接成 `k1=v1&k2=v2` 字符串。
///
/// 对标原项目的 `GenerateQuery`。
pub fn sort_params(params: &[(&str, String)]) -> String {
    let mut pairs: Vec<(String, String)> = params
        .iter()
        .map(|(k, v)| (k.to_string(), v.clone()))
        .collect();
    pairs.sort();
    pairs
        .iter()
        .map(|(k, v)| format!("{k}={v}"))
        .collect::<Vec<_>>()
        .join("&")
}

/// 计算字符串的 MD5 并返回小写十六进制。
pub fn md5_hex(input: &str) -> String {
    let digest = md5::compute(input.as_bytes());
    format!("{digest:x}")
}

/// 当前 Unix 时间戳（秒）。
pub fn current_timestamp_seconds() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_secs())
        .unwrap_or(0)
}

/// WBI 签名需要从参数值中剔除的字符（B 站前端 `chr_filter = /[!'()*]/g`）。
const WBI_FILTER_CHARS: [char; 5] = ['!', '\'', '(', ')', '*'];

/// 过滤 WBI 参数值中的 `!'()*`。
fn sanitize_wbi_value(value: &str) -> String {
    value
        .chars()
        .filter(|c| !WBI_FILTER_CHARS.contains(c))
        .collect()
}

/// 按 JavaScript `encodeURIComponent` 规则做百分号编码。
///
/// - 保留 `A-Z a-z 0-9 - _ . ! ~ * ' ( )`
/// - 其余字符按 UTF-8 字节编码，十六进制字母**大写**
/// - 空格编码为 `%20`（不是 `+`）
///
/// 与 B 站 WBI 规则一致（见 bilibili-API-collect 的 wbi 文档）。
fn encode_uri_component(input: &str) -> String {
    const HEX: &[u8; 16] = b"0123456789ABCDEF";
    let mut out = String::with_capacity(input.len());
    for &byte in input.as_bytes() {
        match byte {
            b'A'..=b'Z'
            | b'a'..=b'z'
            | b'0'..=b'9'
            | b'-'
            | b'_'
            | b'.'
            | b'!'
            | b'~'
            | b'*'
            | b'\''
            | b'('
            | b')' => out.push(byte as char),
            _ => {
                out.push('%');
                out.push(HEX[(byte >> 4) as usize] as char);
                out.push(HEX[(byte & 0x0f) as usize] as char);
            }
        }
    }
    out
}

/// 提取 URL 中文件名的 stem（去掉目录和扩展名）。
/// 例如 `https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png` -> `7cd084941338484aae1ad9425b84077c`
fn file_stem(url: &str) -> String {
    let name = url.rsplit('/').next().unwrap_or("");
    // 去掉扩展名
    match name.rfind('.') {
        Some(idx) => name[..idx].to_string(),
        None => name.to_string(),
    }
}

/// 根据 img+sub 字符串生成 mixin key（对标原项目的 GenerateWbi）。
fn generate_wbi(key: &str) -> String {
    let bytes = key.as_bytes();
    let mut binding = Vec::with_capacity(MIXIN_KEY_ENC_TAB.len());
    for &idx in MIXIN_KEY_ENC_TAB.iter() {
        if idx < bytes.len() {
            binding.push(bytes[idx]);
        }
    }
    let mixin = String::from_utf8_lossy(&binding).to_string();
    // 取前 32 位
    mixin.chars().take(32).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_md5() {
        assert_eq!(md5_hex("hello"), "5d41402abc4b2a76b9719d911017c592");
        assert_eq!(md5_hex(""), "d41d8cd98f00b204e9800998ecf8427e");
    }

    #[test]
    fn test_file_stem() {
        assert_eq!(
            file_stem("https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png"),
            "7cd084941338484aae1ad9425b84077c"
        );
        assert_eq!(file_stem("abc.png"), "abc");
        assert_eq!(file_stem("noext"), "noext");
    }

    #[test]
    fn test_sort_params() {
        let params = vec![
            ("b", "2".to_string()),
            ("a", "1".to_string()),
            ("c", "3".to_string()),
        ];
        assert_eq!(sort_params(&params), "a=1&b=2&c=3");
    }

    #[test]
    fn test_app_sign() {
        // 验证 APP 签名：md5("appkey=xxx&ts=123" + appsecret)
        let query = "appkey=27eb53fc9058f8c3&ts=123";
        let sign = BiliAuthenticator::sign_app(query, ApiType::App);
        assert_eq!(sign, md5_hex(&format!("{query}{APP_SECRET}")));
    }

    #[test]
    fn test_csrf_token() {
        let cookie = "SESSDATA=abc; bili_jct=my_csrf_token; DedeUserID=123";
        assert_eq!(
            BiliAuthenticator::csrf_token(cookie),
            Some("my_csrf_token".to_string())
        );
        assert_eq!(BiliAuthenticator::csrf_token("SESSDATA=abc"), None);
    }

    #[test]
    fn test_init_wbi() {
        let mut auth = BiliAuthenticator::new();
        auth.init_wbi_from_urls(
            "https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png",
            "https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png",
        );
        let key = auth.mixin_key().unwrap();
        // mixin key 应该是 32 位
        assert_eq!(key.len(), 32);
        // 与已知正确值对比（B 站 WBI 官方算法）
        assert_eq!(key, "ea1db124af3c7062474693fa704f4ff8");
    }

    #[test]
    fn test_sign_wbi() {
        let mut auth = BiliAuthenticator::new();
        auth.init_wbi_from_urls(
            "https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png",
            "https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png",
        );
        let query = "bvid=BV1GJ411x7h7&wts=1700000000";
        let sign = auth.sign_wbi(query).unwrap();
        // 验证确实是 md5(query + mixin_key)
        assert_eq!(
            sign,
            md5_hex(&format!("{query}ea1db124af3c7062474693fa704f4ff8"))
        );
    }

    /// 与 bilibili-API-collect 文档示例一致的 mixin key。
    fn known_auth() -> BiliAuthenticator {
        BiliAuthenticator::with_mixin_key("ea1db124af3c7062474693fa704f4ff8")
    }

    #[test]
    fn test_build_wbi_query() {
        let auth = known_auth();
        let params = vec![
            ("keyword", "测试".to_string()),
            ("search_type", "video".to_string()),
        ];
        let query = auth.build_wbi_query(&params).unwrap();
        // 应该包含 w_rid 参数
        assert!(query.contains("&w_rid="));
        // 应该包含排序后的参数（keyword 在 search_type 之前）
        let idx_keyword = query.find("keyword=").unwrap();
        let idx_search = query.find("search_type=").unwrap();
        assert!(idx_keyword < idx_search);
        // w_rid 应该是 32 位 md5
        let w_rid = query.split("w_rid=").nth(1).unwrap();
        assert_eq!(w_rid.len(), 32);
    }

    #[test]
    fn test_encode_uri_component() {
        // encodeURIComponent 不编码的字符
        assert_eq!(
            encode_uri_component("AZaz09-_.!~*'()"),
            "AZaz09-_.!~*'()"
        );
        // 空格 → %20，不是 +
        assert_eq!(encode_uri_component("a b"), "a%20b");
        // 十六进制大写
        assert_eq!(encode_uri_component("中文"), "%E4%B8%AD%E6%96%87");
        assert_eq!(encode_uri_component("a/b?c+d&e=f"), "a%2Fb%3Fc%2Bd%26e%3Df");
    }

    #[test]
    fn test_sanitize_wbi_value() {
        assert_eq!(sanitize_wbi_value("a!b'c(d)e*f"), "abcdef");
        // 其他字符不移除
        assert_eq!(sanitize_wbi_value("测试 空格+加号"), "测试 空格+加号");
    }

    #[test]
    fn test_build_wbi_query_matches_reference_vector() {
        // 来自 bilibili-API-collect 的示例参数，手工计算：
        // sorted = bar=514&foo=114&wts=1702204169&zab=1919810
        // w_rid = md5(sorted + "ea1db124af3c7062474693fa704f4ff8")
        let auth = known_auth();
        let params = vec![
            ("foo", "114".to_string()),
            ("bar", "514".to_string()),
            ("zab", "1919810".to_string()),
        ];
        let query = auth.build_wbi_query_at(&params, 1_702_204_169).unwrap();
        assert_eq!(
            query,
            "bar=514&foo=114&wts=1702204169&zab=1919810&w_rid=8f6f2b5b3d485fe1886cec6a0be8c5d4"
        );
    }

    #[test]
    fn test_build_wbi_query_chinese_and_space() {
        // 中文 + 空格：UTF-8 大写百分号编码，空格为 %20
        let auth = known_auth();
        let params = vec![
            ("keyword", "测试 中文".to_string()),
            ("search_type", "video".to_string()),
        ];
        let query = auth.build_wbi_query_at(&params, 1_700_000_000).unwrap();

        let expected_sorted = "keyword=%E6%B5%8B%E8%AF%95%20%E4%B8%AD%E6%96%87&search_type=video&wts=1700000000";
        let expected_sign = md5_hex(&format!(
            "{expected_sorted}{}",
            "ea1db124af3c7062474693fa704f4ff8"
        ));
        assert_eq!(query, format!("{expected_sorted}&w_rid={expected_sign}"));
        assert!(!query.contains('+'), "空格不应编码为 +: {query}");
        assert!(!query.contains("测试"), "参数值应是编码后的: {query}");
    }

    #[test]
    fn test_build_wbi_query_special_chars() {
        // !'()* 被剔除，+ & = / ? 按 encodeURIComponent 编码
        let auth = known_auth();
        let params = vec![(
            "keyword",
            "a!b'c(d)e*f g+h&i=j/k?l".to_string(),
        )];
        let query = auth.build_wbi_query_at(&params, 1_700_000_000).unwrap();

        // 过滤后：abcdef g+h&i=j/k?l
        let expected_sorted =
            "keyword=abcdef%20g%2Bh%26i%3Dj%2Fk%3Fl&wts=1700000000";
        let expected_sign = md5_hex(&format!(
            "{expected_sorted}{}",
            "ea1db124af3c7062474693fa704f4ff8"
        ));
        assert_eq!(query, format!("{expected_sorted}&w_rid={expected_sign}"));
    }

    #[test]
    fn test_build_wbi_query_sorts_and_dedups_wts() {
        let auth = known_auth();
        // 乱序 + 调用方误传 wts/w_rid → 使用传入的 wts，w_rid 只出现一次且在末尾
        let params = vec![
            ("page", "1".to_string()),
            ("keyword", "rust".to_string()),
            ("wts", "1".to_string()),
            ("w_rid", "bogus".to_string()),
        ];
        let query = auth.build_wbi_query_at(&params, 1_700_000_000).unwrap();
        assert!(query.starts_with("keyword=rust&page=1&wts=1700000000&w_rid="));
        assert_eq!(query.matches("wts=").count(), 1);
        assert_eq!(query.matches("w_rid=").count(), 1);

        // 带 mixin key 时，用同一次计算校验 w_rid
        let sorted = "keyword=rust&page=1&wts=1700000000";
        let expected = md5_hex(&format!("{sorted}ea1db124af3c7062474693fa704f4ff8"));
        assert!(query.ends_with(&format!("&w_rid={expected}")));
    }

    #[test]
    fn test_build_wbi_query_requires_mixin_key() {
        let auth = BiliAuthenticator::new();
        let err = auth
            .build_wbi_query(&[("keyword", "x".to_string())])
            .unwrap_err();
        assert!(err.to_string().contains("mixin key"));
    }
}
