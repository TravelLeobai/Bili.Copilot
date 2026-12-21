# bili-kernel-rs

用 Rust 重写的 bilibili API 内核，对标 [Richasy/bili-kernel](https://github.com/Richasy/bili-kernel)。

## 定位

把原 .NET 版 bili-kernel 的**纯逻辑层（无 UI）**用 Rust 重新实现，覆盖登录授权、WBI/APP 签名、以及视频/用户/评论/动态/搜索等业务 API。这是原项目 Rust 重构的最高性价比切入点（UI 层 WinUI3 无法用 Rust 替代，但 API 内核层完全可行）。

## 已完成（MVP）

| 模块 | 说明 | 状态 |
|------|------|------|
| `apis` | 全部 API 端点常量（对标 `BiliApis.cs`） | ✅ |
| `core::http` | 统一 HTTP 客户端（UA/Cookie/响应校验） | ✅ |
| `core::auth` | APP/WBI/RID 签名 + CSRF 提取（对标 `BiliAuthenticator`） | ✅ |
| `models::common` | `BiliResponse` 等通用响应包装 | ✅ |
| `models::video` | 视频信息模型 | ✅ |
| `models::user` | 用户信息模型 | ✅ |
| `models::search` | 搜索模型（结果/热搜） | ✅ |
| `models::auth` | 认证模型（二维码/令牌/Cookie） | ✅ |
| `services::video` | 视频详情查询（view 接口） | ✅ |
| `services::user` | 用户信息查询（nav/myinfo 接口） | ✅ |
| `services::search` | 搜索（WBI 签名实战）+ 热搜 | ✅ |
| `services::download` | 视频下载（调用 BBDown） | ✅ |
| `services::auth` | 登录二维码流程（TV 端扫码） | ✅ |

## 待扩展（后续）

- 评论（`Services.Comment`）
- 动态（`Services.Moment`）
- 文章（`Services.Article`）
- 直播（`Services.Media` 的 Live 部分）
- 收藏/历史/稍后再看（`Services.User` 其余接口）
- gRPC 接口（历史记录、排行榜等，需 protobuf 定义）

## 目录结构

```
src/
├── lib.rs          # 模块入口
├── apis.rs         # API 端点常量
├── error.rs        # 错误类型（对标 KernelException）
├── models/         # 数据模型
│   ├── common.rs   # BiliResponse 包装
│   ├── video.rs    # 视频信息
│   └── user.rs     # 用户信息
├── core/           # 核心基础设施
│   ├── http.rs     # BiliHttpClient
│   └── auth.rs     # BiliAuthenticator（签名认证）
└── services/       # 业务服务
    ├── video.rs    # 视频服务
    └── user.rs     # 用户服务
```

## 核心签名算法（已复刻验证）

对应原项目 `BiliAuthenticator.cs`：

- **APP 签名**：`md5(sort(params) + appsecret)`
  - AppKey=`27eb53fc9058f8c3`，AppSecret=`c2ed53a74eeefe3cf99fbd01d8c9c375`
- **WBI 签名**：`md5(sort(params) + mixinKey)`
  - mixinKey 从 nav 接口的 `wbi_img`（img_url+sub_url 去扩展名拼接）经 `MIXIN_KEY_ENC_TAB` 重排取前 32 位
- **RID 签名**：`md5(sort(params_with_wts) + mixinKey)`
- **CSRF**：从 Cookie 提取 `bili_jct`

## 使用示例

```rust
use bili_kernel::core::{BiliAuthenticator, BiliHttpClient};
use bili_kernel::services::{SearchService, DownloadService, DownloadConfig, CodecPreference};
use bili_kernel::models::search::SearchSortType;

#[tokio::main]
async fn main() {
    // 匿名访问（无需登录的接口）
    let client = BiliHttpClient::new();
    let auth = BiliAuthenticator::new();

    // 搜索（WBI 签名）
    let mut search = SearchService::new(client.clone(), auth);
    let (videos, next) = search.search_video("原神", 1, SearchSortType::Default).await.unwrap();
    for v in videos {
        println!("{} (BV{})", v.title, v.bvid);
    }

    // 下载（调用 BBDown，需要登录 Cookie）
    let config = DownloadConfig {
        bbdown_path: "BBDown".to_string(),
        ffmpeg_path: "ffmpeg".to_string(),
        cookie: Some("SESSDATA=xxx; bili_jct=yyy".to_string()),  // 必填，否则 403
        ..DownloadConfig::default()
    };
    let download = DownloadService::new(config);
    let result = download.download_audio_only("BV1GJ411x7h7").await.unwrap();
    println!("下载成功: {}", result.success);
}
```

## 运行

```bash
# 运行测试（验证签名算法等）
cargo test

# 运行 demo（查询视频信息）
cargo run --example demo -- BV1GJ411x7h7

# 运行集成 demo（搜索 + 下载）
cargo run --example integration_demo
```

## 下载功能说明（重要）

下载依赖外部 [BBDown](https://github.com/nilaoda/BBDown) + ffmpeg。

⚠️ **必须传入登录 Cookie**：B 站对未登录的下载请求做 403 风控拦截。
- 未登录：解析视频信息正常，但下载真实音视频流时返回 `403 Forbidden`
- 已登录：传入 `SESSDATA` 等 Cookie 后正常下载

原 C# 版（Bili.Copilot）下载失败的根因是 csproj 用 `<None>` 导致 BBDown/ffmpeg 未打进 MSIX 包；本 Rust 版直接调用系统 PATH 或指定路径的 BBDown，规避该问题。

## 登录流程（获取 Cookie）

下载需要 Cookie，可通过扫码登录自动获取：

```bash
# 运行登录 demo，用手机 B 站 App 扫码
cargo run --example login_demo
```

登录成功后打印 Cookie 字符串，把 `SESSDATA` 等值填入 `DownloadConfig.cookie` 即可下载。

核心三步（对标 `Authorizers.TV`）：
1. `POST /x/passport-tv-login/qrcode/auth_code`（APP 签名）→ 返回二维码
2. `POST /x/passport-tv-login/qrcode/poll` 轮询扫码状态
3. 成功后从 `cookie_info.cookies` 提取 SESSDATA / bili_jct 等

## 关键差异（C# vs Rust）

| 原 C# 实现 | Rust 实现 | 说明 |
|-----------|----------|------|
| `HttpClient` + `JsonSerializer` | `reqwest` + `serde` | 生态对应 |
| `Dictionary<string,string>` 参数 | `Vec<(&str, String)>` | 参数传递 |
| AOT 序列化上下文（`JsonTypeInfo`） | `serde` derive | 更简洁 |
| gRPC（`Google.Protobuf`） | 后续用 `prost` 实现 | 暂未接入 |
| `Task`/`async` | `tokio` + `async` | 异步模型 |

## License

[GPL-3.0](LICENSE) — 与原项目 [Richasy/bili-kernel](https://github.com/Richasy/bili-kernel) 保持一致。

## 备注

- 环境要求：Rust stable（`x86_64-pc-windows-gnu` 或 msvc 工具链）
- 首次编译需联网下载依赖（已配置清华 cargo 镜像）
