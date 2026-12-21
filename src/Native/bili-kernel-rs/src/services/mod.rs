//! 业务服务模块，对标原项目的 `Services.*`。
//!
//! 每个服务封装一个业务域，内部调用 [`crate::core::BiliHttpClient`] 和
//! [`crate::core::BiliAuthenticator`] 完成请求。

pub mod auth;
pub mod download;
pub mod search;
pub mod user;
pub mod video;

pub use auth::AuthService;
pub use download::{CodecPreference, DownloadConfig, DownloadResult, DownloadService};
pub use search::SearchService;
pub use user::UserService;
pub use video::VideoService;
