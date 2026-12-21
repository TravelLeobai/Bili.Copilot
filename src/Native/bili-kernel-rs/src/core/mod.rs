//! 核心基础设施模块，对标原项目的 `BiliKernel.Core`。

pub mod auth;
pub mod http;

pub use auth::BiliAuthenticator;
pub use http::BiliHttpClient;
