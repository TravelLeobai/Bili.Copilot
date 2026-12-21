//! 通用响应结构，对标原项目的 `BiliResponse.cs`。

use serde::Deserialize;

/// bilibili 基础响应结构。
///
/// 所有 bilibili API 都返回 `{ "code": 0, "message": "0", "ttl": 1, ... }` 形式，
/// 其中 `code == 0` 表示成功。
#[derive(Debug, Clone, Deserialize)]
pub struct BiliResponse {
    /// 响应代码，0 表示成功。
    pub code: i64,
    /// 响应消息。
    #[serde(default)]
    pub message: String,
    /// TTL。
    #[serde(default)]
    pub ttl: i64,
}

impl BiliResponse {
    /// 响应是否成功。
    pub fn is_success(&self) -> bool {
        self.code == 0
    }
}

/// 带 `data` 字段的响应结构（最常用）。
#[derive(Debug, Clone, Deserialize)]
pub struct BiliDataResponse<T> {
    /// 响应代码。
    pub code: i64,
    /// 响应消息。
    pub message: String,
    /// TTL。
    #[serde(default)]
    pub ttl: i64,
    /// 数据。
    pub data: T,
}

impl<T> BiliDataResponse<T> {
    /// 响应是否成功。
    pub fn is_success(&self) -> bool {
        self.code == 0
    }
}

/// 带 `result` 字段的响应结构。
#[derive(Debug, Clone, Deserialize)]
pub struct BiliResultResponse<T> {
    /// 响应代码。
    pub code: i64,
    /// 响应消息。
    pub message: String,
    /// TTL。
    #[serde(default)]
    pub ttl: i64,
    /// 结果数据。
    pub result: T,
}

impl<T> BiliResultResponse<T> {
    /// 响应是否成功。
    pub fn is_success(&self) -> bool {
        self.code == 0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_parse_response() {
        let json = r#"{"code":0,"message":"0","ttl":1,"data":{"mid":123}}"#;
        let resp: BiliDataResponse<serde_json::Value> = serde_json::from_str(json).unwrap();
        assert!(resp.is_success());
        assert_eq!(resp.data["mid"], 123);

        let err = r#"{"code":-101,"message":"账号未登录","ttl":1,"data":null}"#;
        let resp: BiliDataResponse<Option<serde_json::Value>> = serde_json::from_str(err).unwrap();
        assert!(!resp.is_success());
        assert_eq!(resp.code, -101);
    }
}
