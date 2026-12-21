//! 视频下载服务，对标原项目的 `DownloadViewModel`（下载功能）。
//!
//! 通过调用外部 [BBDown](https://github.com/nilaoda/BBDown) 实现下载。
//! BBDown 负责解析和下载，本服务负责拼装命令、启动进程、捕获输出。
//!
//! 原 C# 版的下载失败根因是 csproj 用 `<None>` 导致 BBDown/ffmpeg 未打进 MSIX 包，
//! 这里用纯 Rust 实现，直接调用系统 PATH 或指定路径的 BBDown，规避该问题。

use std::path::PathBuf;

use tokio::process::Command;

use crate::error::{KernelError, KernelResult};

/// 将 BBDown 输出从 GBK 解码为 UTF-8。
///
/// BBDown 在 Windows 中文环境下输出 GBK 编码。用 `encoding_rs` 的 GBK 解码器
/// （自带容错，无法识别的字节会替换为 U+FFFD）。
fn decode_gbk(bytes: &[u8]) -> String {
    let (text, _, _) = encoding_rs::GBK.decode(bytes);
    text.into_owned()
}

/// 视频编码偏好（对标 `PreferCodecType`）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CodecPreference {
    /// H.264 (avc)。
    H264,
    /// H.265 (hevc)。
    H265,
    /// AV1。
    Av1,
}

impl CodecPreference {
    fn as_str(&self) -> &'static str {
        match self {
            CodecPreference::H264 => "avc",
            CodecPreference::H265 => "hevc",
            CodecPreference::Av1 => "av1",
        }
    }
}

/// 下载配置。
#[derive(Debug, Clone)]
pub struct DownloadConfig {
    /// BBDown 可执行文件路径（默认从 PATH 找 "BBDown"）。
    pub bbdown_path: String,
    /// ffmpeg 可执行文件路径。
    pub ffmpeg_path: String,
    /// 下载目录。
    pub work_dir: PathBuf,
    /// 视频编码偏好。
    pub codec: CodecPreference,
    /// 用户 Cookie（可选，下载会员内容时需要）。
    pub cookie: Option<String>,
    /// 访问令牌（可选，TV/APP 接口会员内容）。
    pub access_token: Option<String>,
    /// 是否使用 APP 端解析模式。
    pub use_app_api: bool,
    /// 是否下载弹幕。
    pub download_danmaku: bool,
}

impl Default for DownloadConfig {
    fn default() -> Self {
        DownloadConfig {
            bbdown_path: "BBDown".to_string(),
            ffmpeg_path: "ffmpeg".to_string(),
            work_dir: PathBuf::from("."),
            codec: CodecPreference::H264,
            cookie: None,
            access_token: None,
            use_app_api: true,
            download_danmaku: false,
        }
    }
}

/// 下载结果。
#[derive(Debug, Clone)]
pub struct DownloadResult {
    /// 是否成功（退出码为 0）。
    pub success: bool,
    /// 退出码。
    pub exit_code: Option<i32>,
    /// 完整输出（供排查）。
    pub output: String,
}

/// 视频下载服务。
#[derive(Clone)]
pub struct DownloadService {
    config: DownloadConfig,
}

impl DownloadService {
    /// 创建下载服务。
    pub fn new(config: DownloadConfig) -> Self {
        DownloadService { config }
    }

    /// 下载视频（默认画质，自动选择）。
    ///
    /// # 参数
    /// * `url` - 视频地址或 BV/av 号，如 `BV1GJ411x7h7` 或完整 URL
    pub async fn download(&self, url: &str) -> KernelResult<DownloadResult> {
        let args = self.build_args(url, None, None, None);
        self.run_bbdown(&args).await
    }

    /// 下载视频指定分 P。
    ///
    /// # 参数
    /// * `url` - 视频地址
    /// * `page` - 分 P 序号（从 1 开始），传 `None` 下载全部
    pub async fn download_part(
        &self,
        url: &str,
        page: Option<i32>,
    ) -> KernelResult<DownloadResult> {
        let args = self.build_args(url, None, page, None);
        self.run_bbdown(&args).await
    }

    /// 仅下载音频。
    pub async fn download_audio_only(&self, url: &str) -> KernelResult<DownloadResult> {
        let args = self.build_args(url, None, None, Some("--audio-only"));
        self.run_bbdown(&args).await
    }

    /// 仅下载封面。
    pub async fn download_cover(&self, url: &str) -> KernelResult<DownloadResult> {
        let args = self.build_args(url, None, None, Some("--cover-only"));
        self.run_bbdown(&args).await
    }

    /// 仅下载弹幕。
    pub async fn download_danmaku(&self, url: &str) -> KernelResult<DownloadResult> {
        let args = self.build_args(url, None, None, Some("--danmaku-only"));
        self.run_bbdown(&args).await
    }

    /// 拼装 BBDown 命令参数。
    ///
    /// 参数顺序遵循 BBDown 语法：`BBDown <options> <url>`，
    /// 所有选项必须在 url 之前（url 是最后一个参数）。
    fn build_args(
        &self,
        url: &str,
        quality: Option<&str>,
        page: Option<i32>,
        mode: Option<&str>,
    ) -> Vec<String> {
        let mut args: Vec<String> = vec![
            "-e".to_string(),
            self.config.codec.as_str().to_string(),
            "--work-dir".to_string(),
            self.config.work_dir.to_string_lossy().to_string(),
            "--ffmpeg-path".to_string(),
            self.config.ffmpeg_path.clone(),
        ];

        // APP 解析模式
        if self.config.use_app_api {
            args.push("-app".to_string());
        }

        // Cookie / token
        if let Some(cookie) = &self.config.cookie {
            if !cookie.is_empty() {
                args.push("--cookie".to_string());
                args.push(cookie.clone());
            }
        }
        if let Some(token) = &self.config.access_token {
            if !token.is_empty() {
                args.push("-token".to_string());
                args.push(token.clone());
            }
        }

        // 弹幕
        if self.config.download_danmaku {
            args.push("-dd".to_string());
        }

        // 分 P
        if let Some(p) = page {
            args.push("-p".to_string());
            args.push(p.to_string());
        }

        // 画质
        if let Some(q) = quality {
            args.push("-q".to_string());
            args.push(q.to_string());
        }

        // 下载模式（--audio-only / --cover-only / --danmaku-only）
        if let Some(m) = mode {
            args.push(m.to_string());
        }

        // 最后是 URL
        args.push(url.to_string());

        args
    }

    /// 启动 BBDown 进程并捕获输出。
    ///
    /// 使用 `output()` 直接等待进程结束并收集完整 stdout/stderr，
    /// 避免 BBDown 实时进度条（无换行符）导致的逐行读取阻塞问题。
    /// BBDown 输出是 GBK 编码，这里按 lossy 方式转 UTF-8。
    async fn run_bbdown(&self, args: &[String]) -> KernelResult<DownloadResult> {
        let output = Command::new(&self.config.bbdown_path)
            .args(args)
            .output()
            .await
            .map_err(|e| {
                KernelError::Unknown(format!(
                    "无法启动 BBDown（{}），请检查路径是否正确: {e}",
                    self.config.bbdown_path
                ))
            })?;

        // BBDown 输出是 GBK 编码（Windows 中文环境），尝试 GBK -> UTF-8
        let stdout_text = decode_gbk(&output.stdout);
        let stderr_text = decode_gbk(&output.stderr);

        let mut combined = stdout_text;
        if !stderr_text.is_empty() {
            if !combined.is_empty() {
                combined.push_str("\n--- stderr ---\n");
            }
            combined.push_str(&stderr_text);
        }

        Ok(DownloadResult {
            success: output.status.success(),
            exit_code: output.status.code(),
            output: combined,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn test_build_args() {
        let config = DownloadConfig {
            bbdown_path: "BBDown".to_string(),
            ffmpeg_path: "C:/ffmpeg/ffmpeg.exe".to_string(),
            work_dir: PathBuf::from("D:/downloads"),
            codec: CodecPreference::H265,
            cookie: Some("SESSDATA=abc".to_string()),
            access_token: Some("token123".to_string()),
            use_app_api: true,
            download_danmaku: true,
        };
        let service = DownloadService::new(config);
        let args = service.build_args(
            "BV1GJ411x7h7",
            Some("1080P 高码率"),
            Some(2),
            Some("--audio-only"),
        );

        assert!(args.contains(&"-e".to_string()));
        assert!(args.contains(&"hevc".to_string()));
        assert!(args.contains(&"--work-dir".to_string()));
        assert!(args.contains(&"--ffmpeg-path".to_string()));
        assert!(args.contains(&"-app".to_string()));
        assert!(args.contains(&"--cookie".to_string()));
        assert!(args.contains(&"SESSDATA=abc".to_string()));
        assert!(args.contains(&"-token".to_string()));
        assert!(args.contains(&"token123".to_string()));
        assert!(args.contains(&"-dd".to_string()));
        assert!(args.contains(&"-p".to_string()));
        assert!(args.contains(&"2".to_string()));
        assert!(args.contains(&"-q".to_string()));
        assert!(args.contains(&"--audio-only".to_string()));
        // URL 应该是最后一个参数
        assert_eq!(args.last().unwrap(), "BV1GJ411x7h7");
        // --audio-only 必须在 URL 之前
        let url_idx = args.iter().position(|a| a == "BV1GJ411x7h7").unwrap();
        let audio_idx = args.iter().position(|a| a == "--audio-only").unwrap();
        assert!(audio_idx < url_idx);
    }

    #[test]
    fn test_codec_str() {
        assert_eq!(CodecPreference::H264.as_str(), "avc");
        assert_eq!(CodecPreference::H265.as_str(), "hevc");
        assert_eq!(CodecPreference::Av1.as_str(), "av1");
    }
}
