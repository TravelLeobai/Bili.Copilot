//! 数据模型模块，对标原项目的 `Models/`。

pub mod auth;
pub mod common;
pub mod search;
pub mod user;
pub mod video;

pub use common::{BiliDataResponse, BiliResponse, BiliResultResponse};
pub use user::UserProfile;
pub use video::{
    UgcEpisode, UgcSeason, UgcSection, UserCardInfo, VideoInfo, VideoRelation,
};
