//! # bili-kernel-rs
//!
//! 用 Rust 重写的 bilibili API 内核，对标 [Richasy/bili-kernel](https://github.com/Richasy/bili-kernel)。
//!
//! 目标是把原 .NET 版的 bili-kernel 的纯逻辑层（无 UI）用 Rust 重新实现，
//! 已覆盖登录授权（扫码）、WBI/APP 签名、以及视频/用户/搜索/下载等核心业务。
//!
//! ## 模块分层（对应原项目结构）
//!
//! | Rust 模块 | 原 C# 对应 | 说明 |
//! |-----------|-----------|------|
//! | [`apis`] | `BiliApis.cs` | 所有 API 端点常量 |
//! | [`core::http`] | `BiliHttpClient` | 统一 HTTP 客户端 |
//! | [`core::auth`] | `BiliAuthenticator` | APP/WBI/RID 签名与授权 |
//! | [`models`] | `Models/` | 数据结构 |
//! | [`services`] | `Services.*` | 业务服务 |
//! | [`error`] | `KernelError` | 错误类型 |

pub mod apis;
pub mod core;
pub mod error;
pub mod models;
pub mod services;

pub use error::{KernelError, KernelResult};
