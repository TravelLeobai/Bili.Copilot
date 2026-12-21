//! 错误类型，对标原项目的 `KernelException`。

use thiserror::Error;

/// 内核统一错误类型。
#[derive(Debug, Error)]
pub enum KernelError {
    /// HTTP 请求失败。
    #[error("网络请求失败: {0}")]
    Http(#[from] reqwest::Error),

    /// JSON 序列化/反序列化失败。
    #[error("JSON 解析失败: {0}")]
    Json(#[from] serde_json::Error),

    /// bilibili 返回了业务错误（code != 0）。
    #[error("哔哩哔哩返回了一个异常响应: {message} (code={code})")]
    Bili { code: i64, message: String },

    /// bilibili 返回了空响应。
    #[error("哔哩哔哩返回了一个空的响应")]
    EmptyResponse,

    /// 需要令牌但令牌不存在。
    #[error("需要令牌，但令牌不存在，请重新登录")]
    TokenRequired,

    /// 未知错误。
    #[error("未知错误: {0}")]
    Unknown(String),
}

/// 内核统一结果类型。
pub type KernelResult<T> = Result<T, KernelError>;
