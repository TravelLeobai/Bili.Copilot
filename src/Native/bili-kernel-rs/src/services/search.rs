//! 搜索服务，对标原项目的 `Services.Search`（`ISearchService`）。
//!
//! 实现综合搜索（WBI 签名实战）和热搜榜。
//!
//! WBI 签名流程（对标 `SearchClient.GetComprehensiveSearchResultAsync`）：
//! 1. 从 nav 接口获取 `wbi_img`，生成 mixin key
//! 2. 构造搜索参数，用 mixin key 计算 `w_rid`
//! 3. 请求 `/x/web-interface/wbi/search/type`

use crate::apis;
use crate::core::{BiliAuthenticator, BiliHttpClient};
use crate::error::KernelResult;
use crate::models::common::BiliDataResponse;
use crate::models::search::{HotSearchData, SearchPartitionData, SearchSortType, SearchVideo};
use crate::models::user::NavData;

/// 进程级 WBI key 缓存（按 Cookie 区分）：避免每次搜索都先请求 nav 拉 wbi_img。
static WBI_CACHE: std::sync::OnceLock<std::sync::Mutex<std::collections::HashMap<String, (std::time::Instant, String, String)>>> =
    std::sync::OnceLock::new();

fn wbi_cache() -> &'static std::sync::Mutex<std::collections::HashMap<String, (std::time::Instant, String, String)>> {
    WBI_CACHE.get_or_init(|| std::sync::Mutex::new(std::collections::HashMap::new()))
}

/// WBI key 缓存有效期（B 站 mixin key 定期轮换，30 分钟后重新拉取；签名失败时也会强制刷新）。
const WBI_CACHE_TTL: std::time::Duration = std::time::Duration::from_secs(30 * 60);

/// 搜索服务。
#[derive(Clone)]
pub struct SearchService {
    client: BiliHttpClient,
    authenticator: BiliAuthenticator,
}

impl SearchService {
    /// 创建搜索服务。
    pub fn new(client: BiliHttpClient, authenticator: BiliAuthenticator) -> Self {
        SearchService {
            client,
            authenticator,
        }
    }

    /// 综合搜索视频。
    ///
    /// # 参数
    /// * `keyword` - 搜索关键词
    /// * `page` - 页码（从 1 开始）
    /// * `sort` - 排序方式
    ///
    /// # 返回
    /// `(视频列表, 下一页页码)`，无下一页时返回 `(列表, None)`
    pub async fn search_video(
        &mut self,
        keyword: &str,
        page: i64,
        sort: SearchSortType,
    ) -> KernelResult<(Vec<SearchVideo>, Option<i64>)> {
        // 1. 确保 mixin key 已初始化
        self.ensure_wbi().await?;

        // 2. 构造参数（**原始**关键词，编码由 build_wbi_query 按 WBI 规则统一处理，
        //    这里不要预先 urlencoding::encode，否则会重复编码且 !'()* 过滤失效）
        let params = vec![
            ("keyword", keyword.to_string()),
            ("search_type", "video".to_string()),
            ("order", sort.as_order_str().to_string()),
            ("page", page.to_string()),
        ];

        // 3. 生成 WBI 签名查询串并请求；若命中签名失效（mixin key 轮换），
        //    重新从 nav 拉一次 key 后重签重试一次。
        let data = match self.request_search(&params).await {
            Ok(data) => data,
            Err(err) if is_wbi_failure(&err) => {
                self.refresh_wbi().await?;
                self.request_search(&params).await?
            }
            Err(err) => return Err(err),
        };

        // 4. 转换结果
        let videos: Vec<SearchVideo> = data.result.into_iter().map(SearchVideo::from).collect();
        let next_page = if data.num_pages > page {
            Some(page + 1)
        } else {
            None
        };

        Ok((videos, next_page))
    }

    /// 用当前 mixin key 签名并请求一次搜索接口。
    async fn request_search(
        &self,
        params: &[(&str, String)],
    ) -> KernelResult<SearchPartitionData> {
        let query = self.authenticator.build_wbi_query(params)?;
        let url = format!("{}?{}", apis::search::TYPE, query);
        let resp: BiliDataResponse<SearchPartitionData> = self.client.get_json(&url).await?;
        Ok(resp.data)
    }

    /// 获取热搜榜单。
    ///
    /// # 参数
    /// * `limit` - 获取条数
    pub async fn get_hot_search(
        &self,
        limit: i64,
    ) -> KernelResult<Vec<crate::models::search::HotSearchItem>> {
        let url = format!("{}?limit={}", apis::search::HOT, limit);
        let resp: BiliDataResponse<HotSearchData> = self.client.get_json(&url).await?;
        Ok(resp.data.list)
    }

    /// 获取搜索联想词（web suggest 接口，不需要 WBI）.
    pub async fn get_suggest(&self, term: &str) -> KernelResult<Vec<crate::models::search::SearchSuggest>> {
        let keyword = term.trim();
        if keyword.is_empty() {
            return Ok(Vec::new());
        }
        let url = format!(
            "https://s.search.bilibili.com/main/suggest?term={}&main_ver=v1",
            urlencoding::encode(keyword)
        );
        let resp: crate::models::search::SuggestResponse = self.client.get_json_raw(&url).await?;
        if resp.code != 0 {
            return Err(crate::error::KernelError::Bili {
                code: resp.code,
                message: "suggest failed".to_string(),
            });
        }
        let mut out: Vec<crate::models::search::SearchSuggest> = Vec::new();
        for tag in resp.result.tag {
            let key = if !tag.term.is_empty() {
                tag.term.clone()
            } else if !tag.value.is_empty() {
                strip_em_tags(&tag.value)
            } else {
                strip_em_tags(&tag.name)
            };
            let text = if !tag.value.is_empty() {
                strip_em_tags(&tag.value)
            } else if !tag.term.is_empty() {
                strip_em_tags(&tag.term)
            } else {
                strip_em_tags(&tag.name)
            };
            if text.is_empty() && key.is_empty() {
                continue;
            }
            let keyword = if key.is_empty() { text.clone() } else { key };
            if out.iter().any(|x: &crate::models::search::SearchSuggest| x.keyword == keyword) {
                continue;
            }
            out.push(crate::models::search::SearchSuggest {
                text: if text.is_empty() { keyword.clone() } else { text },
                keyword,
            });
        }
        Ok(out)
    }

    /// 确保 mixin key 已初始化（优先命中进程级缓存，未命中或过期才请求 nav）。
    async fn ensure_wbi(&mut self) -> KernelResult<()> {
        if self.authenticator.mixin_key().is_some() {
            return Ok(());
        }
        let cache_key = self.client.cookie_key();
        if let Ok(guard) = wbi_cache().lock() {
            if let Some((at, img, sub)) = guard.get(&cache_key) {
                if at.elapsed() < WBI_CACHE_TTL {
                    self.authenticator.init_wbi_from_urls(img, sub);
                    return Ok(());
                }
            }
        }
        self.refresh_wbi().await
    }

    /// 强制从 nav 接口重新拉取 wbi_img 并刷新 mixin key（同时更新进程级缓存）。
    async fn refresh_wbi(&mut self) -> KernelResult<()> {
        let resp: BiliDataResponse<NavData> =
            self.client.get_json_raw(apis::passport::WEB_NAV).await?;
        let wbi = resp.data.wbi_img;
        if wbi.img_url.is_empty() || wbi.sub_url.is_empty() {
            return Err(crate::error::KernelError::Unknown(
                "nav 响应中缺少 wbi_img 数据，无法初始化 WBI 签名".to_string(),
            ));
        }
        self.authenticator
            .init_wbi_from_urls(&wbi.img_url, &wbi.sub_url);
        if let Ok(mut guard) = wbi_cache().lock() {
            guard.insert(
                self.client.cookie_key(),
                (std::time::Instant::now(), wbi.img_url, wbi.sub_url),
            );
        }
        Ok(())
    }
}

/// 判断错误是否可能是 WBI mixin key 过期/签名失效导致的。
///
/// B 站对 WBI 签名问题的返回通常是 `-403`（访问权限不足）或 `-352`
/// （风控校验失败，常见于 `w_rid` 过期/错误）；`-412` 是请求被拦截，
/// 刷新 key 也没用，不在此列。
fn is_wbi_failure(err: &crate::error::KernelError) -> bool {
    matches!(
        err,
        crate::error::KernelError::Bili { code, .. } if *code == -403 || *code == -352
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::error::KernelError;

    #[test]
    fn test_is_wbi_failure() {
        assert!(is_wbi_failure(&KernelError::Bili {
            code: -403,
            message: "访问权限不足".to_string(),
        }));
        assert!(is_wbi_failure(&KernelError::Bili {
            code: -352,
            message: "风控校验失败".to_string(),
        }));
        assert!(!is_wbi_failure(&KernelError::Bili {
            code: -404,
            message: "啥都木有".to_string(),
        }));
        assert!(!is_wbi_failure(&KernelError::EmptyResponse));
        assert!(!is_wbi_failure(&KernelError::HttpStatus {
            status: 403,
            url: "https://x".to_string(),
        }));
    }
}

/// 去掉搜索结果/联想词里的高亮标签，如 <em class="...">原神</em> → 原神.
pub fn strip_em_tags(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let mut in_tag = false;
    for ch in input.chars() {
        match ch {
            '<' => in_tag = true,
            '>' => in_tag = false,
            _ if !in_tag => out.push(ch),
            _ => {}
        }
    }
    out
}

#[cfg(test)]
mod suggest_tests {
    use super::*;

    #[test]
    fn test_strip_em_tags() {
        assert_eq!(strip_em_tags("<em class=\"suggest_high_light\">原神</em>剧情"), "原神剧情");
        assert_eq!(strip_em_tags("plain"), "plain");
    }
}
