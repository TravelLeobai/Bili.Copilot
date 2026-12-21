# Bili.Copilot × BiliKernel 三层路由迁移映射（只读扫描）

> 扫描仓库：`bili-copilot-v2`（master，扫描时 HEAD `5d02af9`，已包含阶段 B 的 Rust 共享 Client / 错误分类 / WBI 刷新提交 `b55926c`）
> 扫描日期：2026-12-22
> 扫描范围：`src/Desktop/BiliCopilot.UI`（含 Models 项目）、`src/Native/BiliCopilot.Native/src/kernel.rs`、`src/Native/bili-kernel-rs/src`、两个 csproj 与 `src/Directory.Packages.props`
> 性质：只读调查。**未 build、未运行、未修改任何源码**。
> 本文唯一产物：`docs/kernel-migration-map.md`。

文中缩写：

- `UI/` = `src/Desktop/BiliCopilot.UI/`
- `RS/` = `src/Native/bili-kernel-rs/src/`
- `NTV/` = `src/Native/BiliCopilot.Native/src/`

原版接口签名不是猜的：用 PowerShell 反射加载了 `~/.nuget/packages/richasy.bilikernel.abstractions/0.0.2-preview2/lib/net8.0/Richasy.BiliKernel.Abstractions.dll`，逐条读出（见 §8 口径）。

---

## 1. 结论速览

1. **原版 BiliKernel 目前仍承担约 145 个业务调用点**（不含 Cookie/Token 读取与纯模型引用）：
   - `Services.User` 最重（56 点 / 32 文件），`Services.Media` 次之（51 点 / 27 文件），`Services.Search` 11 点 / 9 文件，`Services.Moment` 11 点 / 7 文件，`Services.Article` 9 点 / 3 文件，`Services.Comment` 7 点 / 5 文件。
   - 另有 31 处 `GetCookieString()`、11 处 `GetToken()`，分布在约 32 个文件；**176 个 UI 源文件直接 using 原版 Models**（`Models.Media` 66 处、`Models` 46 处、`Models.User` 25 处……）。这是真正的迁移黏性来源。
2. **阶段 A 剩余三项的判断**：
   - **视频综合搜索：现在就能接 Rust，风险中。** FFI `bilicopilot_kernel_search_video` 已在；两个接线点 `SearchPageViewModel.SearchAsync`（首屏）和 `VideoSearchSectionDetailViewModel.LoadItemsAsync`（翻页/排序）。必须先处理 4 个字段问题：标题 `<em class="keyword">` 清洗、封面 `//` 补 `https:`、`duration` 字符串转秒、`sort` 枚举数值错位（C# 枚举 2=Newest/3=Danmaku，Rust 期望 2=Danmaku/3=Newest，**不能直接强转**）。分页直接用 Rust 的 `next_page` 作为下一次调用的 `page`。
   - **当前用户资料：能接，但需新增 FFI 导出，风险中。** Rust `services::user::get_nav / get_my_profile / get_my_info` 都在，但 C ABI 还没导出。字段缺口：**`Level` 和 `IsHardcore` 缺失**（原版 `UserDetailProfile` 两者都有，UI 的 `AccountCard` 绑定了 `Level`）。另外未登录时 Rust `get_nav` 返回 `Ok(空资料)`，桥必须判失败回退，否则 `AccountViewModel` 不会弹「登录已过期」。
   - **视频基础信息：现在接不了，阻塞。** Rust `video_info` 只有 aid/bvid/title/cover/description/duration/publish_time/owner/parts(计数)/community，**没有 `pages[]` 与每个分 P 的 `cid`**；而 `GetVideoPageDetailAsync` 的返回值 `VideoPlayerView` 必须带 `Parts`（含 cid）、`Operation`（点赞/投币/收藏状态）、`OwnerCommunity`、`Tags`、`Progress`、`Seasons`、`IsInteractiveVideo` 等。没有 cid 连播放地址都取不了。先把 `pages[]`、`view_points`、关系、操作状态补进 Rust 模型并导出，才谈得上切换；`bilicopilot_kernel_video_info` 还只收 `bvid`（Rust 有 `get_video_info_by_aid` 但未导出）。
3. **阶段 D 立即候选（死依赖）**：`Richasy.BiliKernel.Resolvers.WinUICookies` 与 `Richasy.BiliKernel.Resolvers.WinUIToken` 在源码里 **0 个调用点**（`GlobalDependencies` 明确注释「刻意不挂」），且不被其它 BiliKernel 包依赖，可以直接从 `BiliCopilot.UI.csproj` 摘掉。其余包本阶段都还撑着实打实的调用点，不能动。
4. **依赖版本不一致**：`BiliCopilot.UI.Models.csproj` 直接引 `Richasy.BiliKernel.Abstractions` 的 **0.0.2-preview1**（`obj/project.assets.json` 也解析为 preview1），其余 Service 包依赖 preview2。两边程序集版本号都是 1.0.0.0，目前能跑，但长期是隐患；建议随阶段 D 统一到 preview2（Models 项目只用了 `MediaIdentifier` 这一个模型，代价很小）。
5. **Rust 内核当前能力只覆盖 4 个业务函数**（热搜、视频搜索、视频详情、以及模块层有但未导出的用户/授权/下载）：评论、动态、收藏、历史、稍后再看、关系、番剧、直播、消息、文章、字幕、搜索建议/推荐、分区搜索、播放地址、用户卡片……**全部只能继续 P3**，本阶段不要碰有副作用的写接口（关注、点赞、投币、收藏、发评论、发弹幕、清历史等）——它们没有幂等保护，回退即重复执行。

---

## 2. 当前三层路由与 Rust FFI 现状

### 2.1 唯一已接通的业务：热搜

调用链（阶段 A 第一批）：

```
SearchBoxViewModel.LoadHotSearchAsync()           UI/ViewModels/Components/SearchBoxViewModel/SearchBoxViewModel.cs:159
  ├─ cookie = _cookiesResolver.GetCookieString()   :178
  ├─ Task.Run(RustKernelBridge.TryGetHotSearch(cookie, 30, ...))  :179-183
  │      └─ bilicopilot_kernel_hot_search(cookie, 30)             NTV/kernel.rs:87
  │           └─ SearchService::get_hot_search(limit)             RS/services/search.rs:97
  ├─ 成功且非空 → HotSearchItems.Add(...)           :184-191（日志「Kernel 路由：hot_search → rust」）
  └─ 失败/为空 → _searchService.GetTotalHotSearchAsync(30) :195-203（回退原版 BiliKernel）
```

`RustKernelBridge` 现有全部公开面（`UI/Services/Kernel/RustKernelBridge.cs`）：

- `IsAvailable` → `bilicopilot_kernel_ping()`
- `TryGetHotSearch(string cookie, int limit, out List<HotSearchItem> items, out string error)`
- 私有 `HotSearchNative` / `FreeNative`；只 import 了热搜一个导出。

`TryGetHotSearch` 的 JSON 约定：`{ "ok": true, "data": [ { keyword, show_name }, … ] }` 或 `{ "ok": false, "error": "..." }`；`data` 是**数组**（不是对象）。

### 2.2 Rust FFI 导出全表（NTV/kernel.rs）

| 导出 | 参数 | 返回 | 对应 Rust 实现 | C# 桥状态 |
|---|---|---|---|---|
| `bilicopilot_kernel_ping` | — | `i32`（1=可用） | — | 已用（`IsAvailable`） |
| `bilicopilot_kernel_hot_search` | `cookie`, `limit(i32, clamp 1..50)` | JSON 数组 | `services::search::SearchService::get_hot_search` | **已接**（SearchBoxViewModel） |
| `bilicopilot_kernel_search_video` | `cookie`, `keyword`, `page(i32, ≥1)`, `sort(i32)` | `{items:[…], next_page}` | `services::search::SearchService::search_video` | 就绪，**未接** |
| `bilicopilot_kernel_video_info` | `cookie`, `bvid` | `VideoInfo` 扁平对象 | `services::video::VideoService::get_video_info` | 就绪，**未接** |
| `bilicopilot_kernel_free` | `ptr` | — | — | 已用 |

统一约定：返回 Rust 分配的 UTF-8 JSON `{"ok":true,"data":…}` / `{"ok":false,"error":"…"}`；`catch_unwind` 兜底；持久 Tokio Runtime（2 worker）；每次调用 `tokio::time::timeout(20s)`；Cookie 每次传入不落盘。阶段 B 后内部改为**进程级共享 reqwest Client**，WBI 签名支持 `-403/-352` 刷新 key 重试（`RS/core/http.rs`、`RS/core/auth.rs`）。

Rust 错误模型（`RS/error.rs`）：`KernelError::{Http, Json, Bili{code,message}, HttpStatus{status,url}, InvalidResponse, EmptyResponse, TokenRequired, Unknown}`，到 FFI 只被压成**错误字符串**。C# 侧不解析 code，只按 `ok=false` 处理 → `Try*` 返回 false → 调用方回退。**与原版「抛异常」的差别要靠调用方用 try/catch + Try 双路径吸收。**

`sort` 的整型契约（NTV/kernel.rs:124-130）：`1=Play, 2=Danmaku, 3=Newest, 其它=Default`。

### 2.3 服务的注册方式

`UI/GlobalDependencies.cs:47-71`：`AddBiliClient().AddBiliAuthenticator()`，然后挂 `AddTVAuthenticationService`、`AddMyProfileService`、`AddUserService`、`AddRelationshipService`、`AddViewLaterService`、`AddViewHistoryService`、`AddCommentService`、`AddVideoDiscoveryService`、`AddLiveDiscoveryService`、`AddEntertainmentDiscoveryService`、`AddArticleDiscoveryService`、`AddArticleOperationService`、`AddMomentDiscoveryService`、`AddMomentOperationService`、`AddMessageService`、`AddFavoriteService`、`AddSearchService`、`AddDanmakuService`、`AddSubtitleService`、`AddPlayerService`。Cookie/Token 解析器用的是自研 `DpapiCookiesResolver` / `DpapiTokenResolver`（`UI/Services/Security/`），不是包里的 WinUI 解析器。

---

## 3. 全量调用扫描表（原版 Richasy.BiliKernel 业务调用）

口径：按接口方法名 + 反射得到的成员签名匹配，排除 `obj/`；`this.Get<T>()` 内联解析与构造注入都算。行号是扫描时行号。

| # | 业务场景 | 调用者 文件:行 | 原版接口/方法 | Bili.Copilot 自有实现（P1） | Rust bili-kernel-rs 等价 | 建议 | 读/写 | 难度/风险与原因 |
|---|---|---|---|---|---|---|---|---|
| 1 | 热搜榜 | `UI/ViewModels/Components/SearchBoxViewModel/SearchBoxViewModel.cs:195`（Rust 路径在 :180） | `ISearchService.GetTotalHotSearchAsync(int,ct)` | 仅 `RustKernelBridge` 桥 | ✅ `RS/services/search.rs::get_hot_search`，FFI 已接 | **P2（已接）** | 只读 | 低（已验收；保留原版回退） |
| 2 | 搜索推荐词 | `UI/ViewModels/Components/SearchBoxViewModel/SearchBoxViewModel.cs:66` | `ISearchService.GetSearchRecommendsAsync(ct)` | — | ❌ 无（仅 `apis::search::RECOMMEND` 常量） | P3 | 只读 | 中 |
| 3 | 搜索联想 | `UI/ViewModels/Components/SearchBoxViewModel/SearchBoxViewModel.cs:113` | `ISearchService.GetSearchSuggestsAsync(string,ct)` | — | ❌ 无（仅 `apis::search::DEFAULT` 常量） | P3 | 只读 | 中 |
| 4 | 视频综合搜索·首屏 | `UI/ViewModels/View/SearchPageViewModel/SearchPageViewModel.cs:100` | `ISearchService.GetComprehensiveSearchResultAsync(string, int?, ComprehensiveSearchSortType, ct)` | — | ✅ `search::search_video`（web WBI，FFI 就绪） | **P2（阶段 A）** | 只读 | 中（字段映射，见 §4.1） |
| 5 | 视频综合搜索·翻页/排序 | `UI/ViewModels/Components/VideoSearchSectionDetailViewModel/VideoSearchSectionDetailViewModel.cs:97` | 同上（带 `_currentPage`、`Sort`） | — | ✅ 同上 | **P2（阶段 A）** | 只读 | 中（排序枚举错位、字段映射） |
| 6 | 分区搜索（番剧/影视/直播/用户/文章） | `UI/ViewModels/Components/PgcSearchSectionDetailViewModel/PgcSearchSectionDetailViewModel.cs:71`、`LiveSearchSectionDetailViewModel.cs:69`、`UserSearchSectionDetailViewModel.cs:69`、`ArticleSearchSectionDetailViewModel.cs:69` | `GetPartitionSearchResultAsync(string, SearchPartition, string offset, ct)` | — | ❌ 无（Rust 只做 `search_type=video`；原版走 gRPC `Search/SearchByType`） | P3 | 只读 | **高**（不是补字段，是要把 gRPC 搜索按类型完整实现） |
| 7 | 用户空间投稿搜索 | `UI/ViewModels/View/UserSpacePageViewModel/UserSpacePageViewModel.cs:187` | `SearchUserVideosAsync(userId, keyword, page, ct)` | — | ❌ 无 | P3 | 只读 | 高 |
| 8 | 历史记录内搜索 | `UI/ViewModels/View/HistoryPageViewModel/HistoryPageViewModel.cs:133` | `SearchHistoryVideosAsync(keyword, page, ct)` | — | ❌ 无 | P3 | 只读 | 高 |
| 9 | 视频详情（播放页） | `UI/ViewModels/Core/VideoConnectorViewModel/VideoConnectorViewModel.cs:166`；`UI/Services/Media/MediaPreResolver.cs:203` | `IPlayerService.GetVideoPageDetailAsync(MediaIdentifier, ct)` | `MediaPreResolver`（自研预取编排，但仍调原版取详情/取流） | ⚠️ `video::get_video_info / get_video_info_by_aid` 只有基础信息；**缺 pages/cid、Operation、OwnerCommunity、Tags、Progress、Seasons** | **P3（P2 阻塞）** | 只读 | **高**（无分 P cid，无法播放；见 §4.2） |
| 10 | 视频播放地址（DASH） | `UI/Resolvers/VideoMediaSourceResolver.cs:394,486`；`UI/Services/Media/MediaPreResolver.cs:217` | `IPlayerService.GetVideoPlayDetailAsync(MediaIdentifier, cid, ct)` | `ProxiedPlayUrlService`、`MediaAddressRefresher`、`QualityUnlockService`、`CdnPoolService`、`MediaBufferProxy`（自研但都围绕原版取回的 URL） | ❌ 无（仅 `apis::media::PLAY_URL` 常量） | P3 | 只读 | **高**（DASH 解析、备份 URL、画质/编码策略都在 C# 侧） |
| 11 | 番剧/影视详情 | `UI/ViewModels/Core/PgcConnectorViewModel/PgcConnectorViewModel.cs:86` | `IPlayerService.GetPgcPageDetailAsync(seasonId, episodeId, ct)` | — | ❌ 无 | P3 | 只读 | 高 |
| 12 | 番剧播放地址 | `UI/Resolvers/PgcMediaSourceResolver.cs:335,415` | `GetPgcPlayDetailAsync` | 同 #10 本地播放链 | ❌ 无 | P3 | 只读 | 高 |
| 13 | 直播播放地址 | `UI/Resolvers/LiveMediaSourceResolver.cs:77` | `IPlayerService.GetLivePlayDetailAsync(live, quality, audioOnly, ct)` | 直播自研栈：`LiveHttpClient` / `LiveRoomApi` / `LiveDanmakuClient` / `LiveMessageParser`（消息、弹幕、状态），流地址仍原版 | ❌ 无 | P3 | 只读 | 高 |
| 14 | 直播分区/首页/关注流 | `UI/ViewModels/Components/LivePartitionDetailViewModel/LivePartitionDetailViewModel.cs:41,173`；`UI/ViewModels/View/LivePartitionPageViewModel/LivePartitionPageViewModel.cs:63,185` | `ILiveDiscoveryService.GetLivePartitionsAsync / GetPartitionLiveListAsync / GetFeedAsync` | `LiveSectionCache`（缓存） | ❌ 无（仅 `apis::live` 常量） | P3 | 只读 | 中 |
| 15 | 直播关注开播状态 | `UI/Services/Live/LiveFollowService.cs:301,319` | `IRelationshipService.GetMyFollowUserGroupsAsync / GetMyFollowUserGroupDetailAsync` | ✅ `LiveFollowService`（本文件，自研查开播；分组列表仍用原版） | ❌ 无 | **P1（开播查询已自研）** | 只读 | 低 |
| 16 | 关注/取关用户 | `VideoConnectorViewModel.Operations.cs:30,35`；`UserItemViewModel.cs:58,72`；`UserSpacePageViewModel.cs:128,142`；`PlayerViewModel.Live.cs:927,931` | `IRelationshipService.FollowUserAsync / UnfollowUserAsync` | — | ❌ 无（仅 `apis::account::RELATION / MODIFY_RELATION` 常量） | P3 | **写** | 高（有副作用，禁止回退重放） |
| 17 | 关系状态 | `PlayerViewModel.Live.cs:899`；`UserSpacePageViewModel.cs:236` | `GetRelationshipAsync` | — | ❌ 无 | P3 | 只读 | 中 |
| 18 | 关注分组 / 粉丝列表 | `FollowsPageViewModel.cs:110,149`；`FansPageViewModel.cs:63`；`NotificationViewModel.Live.cs:129,147` | `GetMyFollowUserGroupsAsync / GetMyFollowUserGroupDetailAsync / GetMyFansAsync` | — | ❌ 无 | P3 | 只读 | 中 |
| 19 | 当前登录用户资料 | `UI/ViewModels/Components/AccountViewModel/AccountViewModel.cs:47` | `IMyProfileService.GetMyProfileAsync(ct)` | — | ⚠️ `user::get_nav / get_my_profile / get_my_info`（**FFI 未导出**，缺 Level/IsHardcore） | **P2（阶段 A）** | 只读 | 中（见 §4.3） |
| 20 | 我的动态/关注/粉丝计数 | `UI/ViewModels/Components/AccountViewModel/AccountViewModel.cs:94` | `IMyProfileService.GetMyCommunityInformationAsync(ct)` | — | ❌ 无 | P3 | 只读 | 中 |
| 21 | 用户资料卡 | `UserSpacePageViewModel.cs:166`；`VideoPlayerDanmakuSectionDetailViewModel.cs:172` | `IUserService.GetUserInformationAsync(userId, ct)`（返回 `UserCard`） | — | ❌ 无（仅 `apis::account::USER_CARD` 常量） | P3 | 只读 | 中 |
| 22 | 收藏夹列表/内容/合集/PGC 收藏 | `FavoritesPageViewModel.cs:198`；`VideoFavoriteSectionDetailViewModel.cs:162`；`SubscribedSeasonSectionDetailViewModel.cs:95,128`；`UgcSeasonFavoriteSectionDetailViewModel.cs:62`；`PgcFavoriteSectionDetailViewModel.cs:92`；`NotificationViewModel.Season.cs:35,60` | `IFavoriteService.GetVideoFavoriteGroupsAsync / GetVideoFavoriteFolderDetailAsync / GetUgcSeasonVideosAsync / GetPgcFavoritesAsync` | `InvalidFavoriteRestoreService`（失效收藏还原，自研直连）、`LikedCoinVideoService`（点赞/投币合成收藏夹，自研） | ❌ 无（仅 `apis::favorite` 常量） | P3 | 只读 | 中 |
| 23 | 收藏/取消收藏/标记番剧 | `VideoConnectorViewModel.Operations.cs:125`；`PgcConnectorViewModel.Operations.cs:111`；`VideoItemViewModel.cs:295`；`SeasonItemViewModel.cs:121` | `IPlayerService.FavoriteVideoAsync`；`IFavoriteService.RemoveVideoAsync / MarkPgcAsync` | — | ❌ 无 | P3 | **写** | 高 |
| 24 | 取播放时已收藏夹状态 | `VideoConnectorViewModel.Operations.cs:104`；`PgcConnectorViewModel.Operations.cs:89` | `GetPlayingVideoFavoriteFoldersAsync` | — | ❌ 无 | P3 | 只读 | 中 |
| 25 | 历史记录（列表/删除/清空） | `VideoHistorySectionDetailViewModel.cs:58`；`ArticleHistorySectionDetailViewModel.cs:58`；`LiveHistorySectionDetailViewModel.cs:64`；`VideoMomentSectionDetailViewModel.cs:368`；`ArticleItemViewModel.cs:76`；`LiveItemViewModel.cs:64`；`VideoItemViewModel.cs:280`；`HistoryPageViewModel.cs:103` | `IViewHistoryService.GetViewHistoryAsync / Remove*HistoryItemAsync / CleanHistoryAsync` | — | ❌ 无（仅 `apis::history` gRPC 常量） | P3 | 读 + **写**（删除/清空） | 中 |
| 26 | 稍后再看 | `VideoConnectorViewModel.Operations.cs:151`；`MomentItemViewModel.cs:257`；`VideoItemViewModel.cs:250,265`；`ViewLaterPageViewModel.cs:64,106,129,239` | `IViewLaterService.GetViewLaterSetAsync / AddAsync / RemoveAsync / CleanAsync` | — | ❌ 无（仅 `apis::view_later` 常量） | P3 | 读 + **写** | 中 |
| 27 | 评论列表/回复 | `CommentMainViewModel.cs:85`；`CommentDetailViewModel.cs:56`；`AIViewModel.Chat.cs:295` | `ICommentService.GetCommentsAsync / GetDetailCommentsAsync` | `CommentEmoteEnricher`、`CommentLevelEnricher`、`CommentVoteService`（自研补表情/等级/投票，原始 JSON 旁路） | ❌ 无（仅 `apis::comment` 常量） | P3 | 只读 | 中 |
| 28 | 发评论 / 评论点赞 | `CommentMainViewModel.cs:217`；`CommentDetailViewModel.cs:125`；`CommentItemViewModel.cs:78` | `SendTextCommentAsync / ToggleLikeAsync` | — | ❌ 无 | P3 | **写** | 高 |
| 29 | 表情包面板 | `EmoteModuleViewModel.cs:48` | `ICommentService.GetEmotePackagesAsync` | `BiliEmoteService`（自研表情面板接口） | ❌ 无 | P3 | 只读 | 低（读接口，可后置） |
| 30 | 动态流 | `ComprehensiveMomentSectionDetailViewModel.cs:82`；`LiveMomentSectionDetailViewModel.cs:546`；`VideoMomentSectionDetailViewModel.cs:117,183`；`MomentUperSectionViewModel.cs:130,148`；`UserMomentDetailViewModel.cs:98,99`；`Services/Notifications/VideoMomentNotificationEngine.cs:83` | `IMomentDiscoveryService.GetComprehensiveMomentsAsync / GetVideoMomentsAsync / GetUserMomentsAsync / GetMyMomentsAsync / GetUser*MomentsAsync` | — | ❌ 无（仅 `apis::moment` 常量） | P3 | 只读 | 中 |
| 31 | 动态赞/踩 | `MomentItemViewModel.cs:162,166` | `IMomentOperationService.LikeMomentAsync / DislikeMomentAsync` | — | ❌ 无 | P3 | **写** | 高 |
| 32 | 热门/推荐/排行榜/分区视频 | `PopularPageViewModel.Requests.cs:20,34,48,61,76`；`PopularPageViewModel.cs:214`；`VideoPartitionPageViewModel.cs:42`；`VideoPartitionDetailViewModel.cs:161,183`；`PlayerViewModel.EndScreen.cs:322` | `IVideoDiscoveryService.GetVideoPartitionsAsync / GetPartitionRankingListAsync / GetPartitionRecommendVideoListAsync / GetChildPartitionVideoListAsync / GetCuratedPlaylistAsync / GetGlobalRankingListAsync / GetHotVideoListAsync / GetRecommendVideoListAsync` | — | ❌ 无（仅 `POPULAR/RANKING` 常量） | P3 | 只读 | 中高（gRPC 接口 + 分区模型） |
| 33 | 番剧时间线/索引/追番 | `AnimeTimelineViewModel.cs:43,48`；`EntertainmentIndexViewModel.cs:54,94`；`SeasonItemViewModel.cs:70,85`；`PgcConnectorViewModel.Operations.cs:203,207` | `IEntertainmentDiscoveryService.GetBangumiTimelineAsync / GetDomesticTimelineAsync / GetIndexFiltersAsync / GetIndexSeasonsWithFiltersAsync / FollowAsync / UnfollowAsync` | `SeasonSubscriptionService`（合集订阅，自研直连 fav/season） | ❌ 无（仅 `apis::bangumi::TIMELINE` 常量） | P3 | 读 + **写**（追番） | 中 |
| 34 | 文章分区/热门/推荐/正文 | `ArticlePartitionDetailViewModel.cs:193,213,228,232,251`；`ArticlePartitionPageViewModel.cs:47`；`ArticleReaderPageViewModel.cs:48` | `IArticleDiscoveryService.GetPartitionsAsync / GetHotCategoriesAsync / GetHotArticlesAsync / GetRecommendArticlesAsync / GetPartitionArticlesAsync / GetArticleContentAsync` | — | ❌ 无 | P3 | 只读 | 中 |
| 35 | 文章点赞/收藏 | `ArticleReaderPageViewModel.cs:73,101` | `IArticleOperationService.ToggleLikeAsync / ToggleFavoriteAsync` | — | ❌ 无 | P3 | **写** | 高 |
| 36 | 字幕 | `AIViewModel.Chat.cs:269,284`；`PlayerViewModel.Methods.cs:2073`；`PlayerViewModel.cs:2175`；`SubtitleViewModel.cs:114,147`；`SubtitleItemViewModel.cs:76` | `ISubtitleService.GetSubtitleMetasAsync / GetSubtitleDetailAsync` | — | ❌ 无 | P3 | 只读 | 中 |
| 37 | 弹幕拉取/发送 | `PlayerViewModel.Danmaku.cs:178`；`DanmakuSendViewModel.cs:40` | `IDanmakuService.GetSegmentDanmakusWithGrpcAsync / SendVideoDanmakuAsync` | 弹幕侧已有自研旁路：`DanmakuSegmentNativeLoader`（web seg.so → Rust 解码，失败回退）、`CommandDanmakuService`、`Danmaku.Core/Legacy/Share` | ❌ bili-kernel-rs 无 `services::danmaku`（Native 的 `danmaku.rs` 是渲染/解码，不是本内核服务） | P3 + 本地旁路 | 读 + **写**（发送） | 中 |
| 38 | 消息/通知/私信 | `AccountViewModel.cs:157`；`MessagePageViewModel.cs:94,128`；`ChatMessageSectionDetailViewModel.cs:77,110`；`NotifyMessageSectionDetailViewModel.cs:62`；`NotificationViewModel.Reply.cs:36` | `IMessageService.GetUnreadInformationAsync / GetChatSessionsAsync / GetChatMessagesAsync / SendChatMessageAsync / GetNotifyMessagesAsync` | — | ❌ 无（仅 `apis::message` 常量） | P3 | 读 + **写**（发送） | 中 |
| 39 | 登录/登出/令牌 | `UI/Forms/WebSignInWindow.xaml.cs:82`；`StartupPageViewModel.cs:58`；`AccountViewModel.cs:112`；`InvalidFavoriteRestoreService.cs:393`；`StartupPageViewModel.cs:116`（tokenResolver） | `IAuthenticationService.SignInAsync / SignOutAsync / EnsureTokenAsync` | `DpapiCookiesResolver` / `DpapiTokenResolver`（存储层自研，替换 WinUI resolver） | ⚠️ `services::auth`（TV 扫码）+ `core::auth`（APP/WBI/RID 签名、CSRF），无 FFI | P3（P2 候选） | **写**（登录态） | 中高（授权/凭据边界） |
| 40 | Cookie / Token 读取 | 31 处 `GetCookieString()`、11 处 `GetToken()`，约 32 个文件（`UI/Resolvers/*`、`UI/ViewModels/*`、`UI/Services/*`） | `IBiliCookiesResolver` / `IBiliTokenResolver` | 同上 DPAPI 实现 | FFI 设计为「每个请求由 C# 传入 cookie 字符串」 | **保留**（路由基础） | 只读 | 低 |
| 41 | 下载 | `UI/ViewModels/Core/DownloadViewModel/DownloadViewModel.cs:101-161` | 不直接调用 BiliKernel 业务接口，只读 cookie/token 后拼外部命令（BBDown/ffmpeg） | ✅ 自研命令拼装 + 外部进程 | ⚠️ `services::download`（BBDown 封装）存在，**未接 FFI** | P1 现状 / P2 候选 | 本地写文件 | 中（跨进程、路径/编码） |

未在原版接口扫描中出现、但已存在的 P1 能力（供判断 P1 优先时参考）：

- `UI/Services/VideoChapterService.cs`：`x/player/v2` 的 `view_points` 章节（原版无此接口）。
- `UI/Services/SeasonSubscriptionService.cs`：合集订阅/取消（`x/v3/fav/season/fav|unfav`，原版无）。
- `UI/Services/Media/LikedCoinVideoService.cs`：点赞过/投币过的视频列表（原版无）。
- `UI/Services/Favorites/InvalidFavoriteRestoreService.cs` + `InvalidFavoriteRestoreParser`：失效收藏元数据还原。
- `UI/Services/Live/*`：直播 HTTP/WS/消息/弹幕/发送整套。
- `UI/Services/Danmaku/*`：命令弹幕、分段原始 protobuf 的 Rust 解码旁路。
- `UI/Services/CommentVote/*`、`BiliEmoteService`、`CommentEmoteEnricher`、`CommentLevelEnricher`：评论增强。
- `UI/Services/Media/*`：预取、恢复、代理、CDN、画质解锁等播放链优化。

---

## 4. 阶段 A 剩余三项的精确接线点

### 4.1 视频综合搜索（`ISearchService.GetComprehensiveSearchResultAsync`）

#### 4.1.1 原版签名（反射确认）

```csharp
Task<(IReadOnlyList<VideoInformation> Videos, int? NextOffset)>
    GetComprehensiveSearchResultAsync(
        string keyword,
        int? page = null,
        ComprehensiveSearchSortType sort = ComprehensiveSearchSortType.Default,
        CancellationToken cancellationToken = default);
```

`ComprehensiveSearchSortType` 数值（反射确认）：`Default = 0, Play = 1, Newest = 2, Danmaku = 3`。
注意：原版实现走的是 gRPC `Search/SearchByType`（包内字符串 `https://grpc.biliapi.net/bilibili.polymer.app.search.v1.Search/SearchByType`），**不是** Rust 当前用的 `https://api.bilibili.com/x/web-interface/wbi/search/type`（web WBI，`search_type=video`）。

#### 4.1.2 UI 侧两个接线点（缺一不可）

**点 1：首屏**

- 文件/方法：`UI/ViewModels/View/SearchPageViewModel/SearchPageViewModel.cs`
  - `private async Task SearchAsync(string keyword)` — 声明在 :45
  - 调用：:100
    ```csharp
    var (videos, nextVideoOffset) =
        await _service.GetComprehensiveSearchResultAsync(keyword);
    ```
  - 结果消费：:108-132 用 `nextVideoOffset` 建视频分区（`CreateVideoSection(videos, nextVideoOffset)`，:161），并逐个 `CreateSection(...)` 创建番剧/影视/直播/用户/文章分区；这些分区各自走 `GetPartitionSearchResultAsync`（P3）。
  - `_searchToken`（:39）用于丢弃过时响应；Rust 路由后继续沿用该 token 判断即可。
- 字段依赖：方法签名吃 `IReadOnlyList<VideoInformation>`、`int?`。

**点 2：翻页 + 排序**

- 文件/方法：`UI/ViewModels/Components/VideoSearchSectionDetailViewModel/VideoSearchSectionDetailViewModel.cs`
  - `private async Task LoadItemsAsync()` — 声明在 :86，调用在 :97
    ```csharp
    var (videos, nextOffset) =
        await _service.GetComprehensiveSearchResultAsync(_keyword, _currentPage, Sort);
    ```
  - 状态：`_currentPage`（Properties.cs:20）、`_canRequest`（:19）、`_loadToken`（:32）、`Sort`（:41，`ComprehensiveSearchSortType`）。
  - 首屏从 `SearchPageViewModel` 拿到 `nextVideoOffset` 后作为 `_currentPage`；`LoadItemsAsync` 在 `_currentPage == null` 时直接返回（:88-93）；成功后 `_currentPage = nextOffset`、`_canRequest = nextOffset != null`（:102-104）。
  - 排序切换：`ChangeSortType(ComprehensiveSearchSortType type)`（:177）→ 置 `Sort` → `Refresh` → `LoadItemsAsync`。
  - 去重：`Items.Any(p => p.Data.Equals(item))`（:107/124）——依赖 `VideoInformation.Equals`，映射出的 `Identifier` 必须稳定一致。

**接线方式二选一：**

- （推荐，改动最小、与热搜同构）在桥里加 `TrySearchVideo`，两个 ViewModel 各加一段「Rust 先试、失败回退 `_service`」；用 `this.Get<IBiliCookiesResolver>()` 或构造注入拿 cookie。注意 `SearchPageViewModel` 当前没有 cookie resolver。
- （更干净、单点）新增 `IP1` 包装 `SearchRoutingService : ISearchService`，装饰原 `SearchService`，只覆写 `GetComprehensiveSearchResultAsync` 走 Rust→回退。需要改 DI 注册（`AddSearchService` 后的替换），影响面比改两个 VM 大，且项目现有风格是 VM 层直接路由（热搜）。

#### 4.1.3 C# 桥建议签名

```csharp
// RustKernelBridge 新增（namespaces: Models.Media / User / Appearance）
public static bool TrySearchVideo(
    string cookie,
    string keyword,
    int page,                         // ViewModel 传 1 起始页
    ComprehensiveSearchSortType sort,
    out IReadOnlyList<VideoInformation> videos,
    out int? nextPage,
    out string error)
```

FFI：`bilicopilot_kernel_search_video(cookie, keyword, page, sortInt)`。
**sort 必须显式换算**：

| C# 枚举 | 值 | 传给 FFI 的 `sort` | Rust 结果 |
|---|---|---|---|
| Default | 0 | 0 | totalrank |
| Play | 1 | 1 | click |
| Newest | **2** | **3** | pubdate |
| Danmaku | **3** | **2** | dm |

#### 4.1.4 Rust FFI 返回 JSON 与 C# 模型映射（逐字段）

Rust 返回（NTV/kernel.rs:137-159）：

```json
{
  "items": [{
    "aid": 123, "bvid": "BV1xx", "title": "…<em class=\"keyword\">…</em>…",
    "description": "…", "pic": "//i0.hdslb.com/bfs/archive/….jpg",
    "play": 1000, "danmaku": 50, "favorites": 30, "review": 10, "like": 100,
    "duration": "12:34", "pubdate": 1700000000,
    "mid": 456, "author": "UP主", "typename": "生活"
  }],
  "next_page": 2
}
```

映射到 `Richasy.BiliKernel.Models.Media.VideoInformation`（构造函数参数顺序已用反射核对：`(MediaIdentifier identifier, PublisherProfile publisher, long? duration, string bvId, DateTimeOffset? publishTime, IList<PublisherProfile> collaborators, VideoCommunityInformation communityInformation)`；`VideoCommunityInformation` 参数顺序是 `(videoId, playCount, danmakuCount, likeCount, favoriteCount, coinCount, commentCount, shareCount, trackCount)`）：

| Rust JSON | C# 目标 | 转换 / 说明 |
|---|---|---|
| `aid` (i64) | `MediaIdentifier.Id`（string） | `aid.ToString(CultureInfo.InvariantCulture)`。**`Id` 是字符串**；不要写成 `bvid`（原版 `MediaIdentifier` 可用 aid 或 bvid，但 UI 的播放、打开网页、稍后再看都用 `Identifier.Id`，搜索链路一直以 aid 为准）。 |
| `bvid` | `VideoInformation.BvId` | 原样。 |
| `title` | `MediaIdentifier.Title` | **必须清洗 `<em class="keyword">` / `</em>`**：原版 Search DLL 内置正则 `<[^<>]+>`（包内 UTF-16 字符串可证 `<em class="keyword">`、`</em>`、`<[^<>]+>`）。建议同口径：`Regex.Replace(title, "<[^<>]+>", "")`。不要顺手 HtmlDecode（原版没有这一层，避免行为漂移）。 |
| `pic` | `MediaIdentifier.Cover = new BiliImage(new Uri(pic))` | 搜索接口常返回协议相对 URL（`//i0.hdslb.com/...`），**补成 `https:`**；`BiliImage` 只接受绝对 URI。空串时传 `null`。 |
| `description` | `info.AddExtensionIfNotNull(VideoExtensionDataId.Description, description)` | 原版把简介放扩展字典（`VideoItemViewModel` 在失效收藏分支读该字段）。 |
| `typename` | `info.AddExtensionIfNotNull(VideoExtensionDataId.TagName, typename)` | 搜索卡片读 `VideoExtensionDataId.TagName`（`VideoItemViewModel.cs:81`）。 |
| `play` | `CommunityInformation.PlayCount` | `double?`。 |
| `danmaku` | `CommunityInformation.DanmakuCount` | |
| `like` | `CommunityInformation.LikeCount` | |
| `favorites` | `CommunityInformation.FavoriteCount` | 注意 **`VideoCommunityInformation` 构造参数顺序里 favorite 在 coin 前**。 |
| `coin` | `CommunityInformation.CoinCount` | 搜索接口没有，传 `null`。 |
| `review` | `CommunityInformation.CommentCount` | |
| `share` | `CommunityInformation.ShareCount` | 搜索接口没有，传 `null`。 |
| `track` | `CommunityInformation.TrackCount` | 传 `null`。 |
| `duration` (string) | `VideoInformation.Duration`（`long?` 秒） | **Rust 给的是 `"12:34"` / `"1:02:03"` 字符串**；用原版抽象包里现成的 `Richasy.BiliKernel.BasicExtensions.ToDurationSeconds(string)` 转秒。它若对 `H:MM:SS` 支持不全，需在桥里补解析（上线前用 1 小时以上视频验证）。 |
| `pubdate` (i64 秒) | `VideoInformation.PublishTime` | `DateTimeOffset.FromUnixTimeSeconds(pubdate)`；0 时传 `null`。 |
| `mid` (i64) | `UserProfile.Id`（string） | `mid.ToString(...)`。 |
| `author` | `UserProfile.Name` | |
| （无 face） | `UserProfile.Avatar` | 传 `null`；原版搜索也没有头像。`VideoItemViewModel` 已用 `?.` 防御。 |
| — | `PublisherProfile(new UserProfile(mid, author, null))` | `PublisherProfile` 的 `Role` 留空。`VideoItemViewModel.IsUserValid`（:85）按 `Publisher?.User is not null` 判定，只要构造了 publisher 即有效。 |
| `next_page` (number\|null) | 方法的 `out int? nextPage` | 就用这个值作为下一次调用的 `page`：Rust 公式 `data.numPages > page ? page+1 : None`，与原版把返回值当 page 再传回的用法一致。首屏传 `page = 1`（原版 `page=null` 语义即第一页）。 |

其余 Search 卡片实际消费的字段（`UI/ViewModels/Items/VideoItemViewModel/VideoItemViewModel.cs:72-99`）：`Identifier.Title/Cover`、`Publisher.User.Name/Avatar`、`Duration`、`PublishTime`、`CommunityInformation.PlayCount/DanmakuCount/LikeCount`、`TagName` 扩展。上表全部覆盖；`VideoItemViewModel` 下方还读 `VideoExtensionDataId.Progress/CollectTime/Subtitle/RecommendReason`（历史/收藏场景才可能出现），搜索接口没有这些字段，留空即与原版一致的默认表现。

**与 gRPC 原版的已知行为差异（要明确接受或后续补齐）：**

- 结果来源不同（App gRPC TV 接口 vs Web WBI 搜索）：排序、去重、广告位、风控页面可能不同；Rust `SearchVideoRaw` 没有 `is_union_video` 过滤，Web 搜索的推广/联合投稿可能混入。
- 原版 gRPC 返回的 `recommend_reason`、`subtitle` 等扩展，Rust 没有 → 卡片少展示推荐理由（非阻断）。
- 错误模型：Rust 20s 超时返回 `ok=false`/`timeout`，桥返回 false → 回退原版再发一次请求。原版抛异常，`SearchPageViewModel` 的 catch 走 `HasError` 分支；路由后「Rust 失败 + 原版失败」才会进入错误态（多一次往返，属预期）。
- 桥是同步阻塞 FFI（无 CancellationToken）：必须像热搜一样包 `Task.Run`；UI 侧的 `_searchToken` / `_loadToken` 负责丢弃晚到结果。搜索框连续输入不会卡 UI，但会占线程池，单次最长 20s。

#### 4.1.5 上线自检

- 中文关键词 + 翻页 3 页，`next_page` 传递后无重复/缺页；最后页返回 `null`。
- 四种排序切换，验证传给 FFI 的整型确实是 0/1/3/2（对照上表）。
- 标题无 `<em>` 残留、封面正常加载（含 `//` 开头）、1 小时以上视频时长正确显示。
- Rust 返回 `ok=false`（如断网）时回退原版并最终正常渲染。

---

### 4.2 视频基础信息（`IPlayerService.GetVideoPageDetailAsync`）

#### 4.2.1 原版签名与接线点

```csharp
Task<VideoPlayerView> GetVideoPageDetailAsync(MediaIdentifier video, CancellationToken ct = default);
```

- **主接线点**：`UI/ViewModels/Core/VideoConnectorViewModel/VideoConnectorViewModel.cs`
  - `private async Task LoadItemDetailAsync()`（声明 :157）内 :166 `_view = await service.GetVideoPageDetailAsync(_snapshot.Video.Identifier);`
  - 随后立即用到的成员：`_part = FindInitialPart(...)`（:171，读 `_view.Parts` / `_view.Progress?.Cid`，:198-220）、`UpdateProperties()`（:173，读 `Information.Identifier.Title/Cover`、`Publisher.User.Name`、`Description` 扩展、`Duration`、`_view.Progress`，:224-251）、`InitializeView(_view)`（:175）、`_comments?.Initialize(_view.Information.Identifier.Id, …)`（:176）、`LoadChaptersAsync()`（:183，需要 `_part.Identifier.Id` 作为 cid）、`InitializeSections()`（:188，读 `_view.Seasons`、`_view.Parts`、`_view.Tags`、`OwnerCommunity`、`Operation`）。
- **次接线点**：`UI/Services/Media/MediaPreResolver.cs` :203 `var view = await _playerService.GetVideoPageDetailAsync(identifier, ct)`；:206-211 从 `view.Parts` 取 `cid`；:217 再用 cid 调 `GetVideoPlayDetailAsync`。**这里没有 cid 就直接 return null（预取失效）**。
- 入口对象：`VideoConnectorViewModel.InitializeAsync(MediaSnapshot snapshot, …)`，`snapshot.Video` 是 `VideoInformation`；`Identifier` 通常为 aid（搜索/SearchPage 特殊路径会用 bvid/aid 构造），`VideoInformation.BvId` 单独携带 bvid。`MediaPreResolver` 只收到 `videoId`（`Identifier.Id`）与可选 title。

#### 4.2.2 `VideoPlayerView` 实际被消费的字段（来自代码，非猜测）

| 消费字段 | 使用处 | Rust `video_info` 是否提供 |
|---|---|---|
| `Information.Identifier.Id/Title/Cover` | `VideoConnectorViewModel.cs:224-227`、`Methods.cs:23-26` | ✅ aid/bvid/title/cover |
| `Information.Publisher.User.Id/Name/Avatar` | `Methods.cs:27-29`、`Operations.cs:30,35,177,190,197` | ✅ publisher_mid/name/avatar |
| `Information.PublishTime` | `Methods.cs:30-31` | ✅ publish_time（秒） |
| `Information.BvId` | `Methods.cs:26` | ✅ bvid |
| `Description` 扩展 | `Methods.cs:32`、`VideoConnectorViewModel.cs:225-226` | ✅ description（需写进扩展字典） |
| `Information.CommunityInformation.PlayCount/DanmakuCount/CommentCount/LikeCount/CoinCount/FavoriteCount` | `Methods.cs:41-48` | ✅ community.play/danmaku/reply/like/coin/favorite（share 也有） |
| `Information.Duration` | `VideoConnectorViewModel.cs:243` | ✅ duration 秒 |
| `Parts[]`：`Identifier.Id`(=cid)、`Identifier.Title`、`Index`、`Duration` | `VideoConnectorViewModel.cs:55-56,198-219`；`Methods.cs:120-131`；`MediaPreResolver.cs:206-211`；`VideoPlayerPlaylist…`；下载器 | ❌ **只有 `parts` 计数**（Rust `pages` 字段未解析、无 cid） |
| `Progress`（`Progress`、`Cid`） | `VideoConnectorViewModel.cs:211,240-250` | ❌ 未解析 |
| `OwnerCommunity.Relation` | `Methods.cs:33` | ❌ 未提供（需另查 `/x/relation`） |
| `IsInteractiveVideo` | `Methods.cs:34` | ❌ 未解析（view 的 rights/argue 信息） |
| `Tags` | `Methods.cs:35` | ❌ 未解析（view 的 `tname` 之外还有 tag 列表接口） |
| `Operation.IsLiked/IsCoined/IsFavorited` | `Methods.cs:37-39` | ❌ 未提供（原版在 view 之后查 `x/player/v2`/操作状态） |
| `Seasons` | `Methods.cs:103-117` | ❌ 未解析（view 的 `ugc_season`） |
| `Recommends` | Player 侧栏（如果有） | ❌ 未解析（related 接口） |
| `AspectRatio` / `InteractiveVideoSnapshot` / `IsInteractiveVideo` | `VideoPlayerView` 构造必需字段 | ❌ 未解析 |

#### 4.2.3 Rust FFI 当前 JSON（NTV/kernel.rs:164-205）

```json
{
  "aid": 170001, "bvid": "BV1…", "title": "…",
  "cover": "http://i0.hdslb.com/…", "description": "…",
  "duration": 120, "publish_time": 1577808000,
  "publisher_mid": 123, "publisher_name": "作者", "publisher_avatar": "http://i0.hdslb.com/…",
  "parts": 2,
  "community": { "play": 1000, "like": 100, "coin": 50, "favorite": 30,
                 "danmaku": 20, "reply": 10, "share": 5 }
}
```

与 C# 可映射部分（字段顺序见 §4.1.4 的构造参数）：

- `aid`→`Identifier.Id`；`bvid`→`BvId`；`title`→`Title`（view 标题无需清 `<em>`）；`cover`→`new BiliImage(new Uri(cover))`（`http://` 可接受；如统一 https 需自行改写）；`description`→`VideoExtensionDataId.Description`；`duration`→`Duration`；`publish_time`→`PublishTime = FromUnixTimeSeconds(...)`；`publisher_mid/name/avatar`→`PublisherProfile(UserProfile(...))`；`community.*`→`VideoCommunityInformation`（`reply`→`CommentCount`，`share`→`ShareCount`，`track` 传 null）。

**不能映射、且是播放必需的部分**（结论：现在不能切）：

1. **`Parts[].cid` 缺失**：`VideoPlayerView` 构造与后续 `GetVideoPlayDetailAsync(cid)` 都依赖它；`MediaPreResolver` 拿不到 cid 会直接放弃预取。Rust `VideoViewData`（`RS/models/video.rs:63-90`）根本没有声明 `pages` 字段，`videos` 只用于构造 `parts` 计数。`get_video_info_by_aid` 也存在但未导出。
2. **`Operation`（点赞/投币/收藏的当前状态）缺失**：拿不到时只能传 `new VideoOperationInformation()` 默认（全 false），会让播放页按钮状态错误（已赞变未赞），不能用「先用 Rust 显示、等原版回来纠正」——原版就是唯一来源。
3. **`OwnerCommunity.Relation` 缺失**：`IsFollow` 会变成 false。
4. **`Progress` 缺失**：`FindInitialPart` 不能自动定位到上次播放的分 P；侧栏「上次看到」不显示。
5. **`Tags`、`Seasons`、`IsInteractiveVideo`、`AspectRatio`、`Recommends` 缺失**：侧栏标签、合集选集、互动视频能力缺失。
6. **输入标识不匹配**：FFI 只收 `bvid`；主接线点手里是 `MediaIdentifier`（多数情况下 `Id` 是 aid，例如由搜索结果构造时 aid 在 `Id`、bvid 在 `VideoInformation.BvId`），且 `MediaSnapshot` 只带 `VideoInformation`。要么导出 `get_video_info_by_aid` 变体，要么要求调用方保证能拿到 `BvId`（收藏/历史/合集来源的数据未必有）。

#### 4.2.4 若要做，建议的 Rust 侧扩展（按优先级）

1. `VideoViewData` 增 `pages: Vec<{ cid, page, part, duration, dimension }>`，`VideoInfo` 增 `pages`（同时保 `parts` 计数）；FFI JSON 输出 `pages[]`，至少含 `cid/index/duration/title`。
2. 导出 `bilicopilot_kernel_video_info_by_aid(cookie, aid)`（Rust 已有 `get_video_info_by_aid`）。
3. `view` 响应里的 `owner.mid/name/face` 已有；`relation` 需额外请求（原版也是）。
4. `ugc_season`、`rights.is_charge_season`/互动信息、`tname`、`desc_v2` 等按 UI 实际消费逐项补；`Operation` 状态需要 `x/player/v2` 或 `/x/web-interface/archive/relation` 等另一个接口。
5. 在模型没补齐前，**不要**为了「先接上」而拼一个缺 `Parts`/`Operation` 的 `VideoPlayerView`——那会让播放页直接退化为不可用或状态错乱；让 P3 继续兜底。

---

### 4.3 当前用户资料（`IMyProfileService.GetMyProfileAsync`）

#### 4.3.1 原版签名、接线点、消费方

```csharp
Task<UserDetailProfile> GetMyProfileAsync(CancellationToken ct = default);
```

- 唯一调用点：`UI/ViewModels/Components/AccountViewModel/AccountViewModel.cs:47`，位于 `InitializeAsync()`（:37）。
  - 成功后：:48-50 用 `MyProfile.Introduce` 填 `Introduce`（空则用本地化「暂无签名」）；:51-53 关初始 loading、触发检查更新、`UpdateUnreadCommand`。
  - 失败 catch（:64-80）：弹「登录已过期 / 重新登录 / 离开」对话框——**这是未登录时必须保留的语义**。
  - 其他消费：:112 SignOut 时置 null；:125 `MyProfile.User.Id`（个人空间链接）；:130/:134 粉丝/关注页用 `User.Id`；:138 跳转自己的空间页传 `MyProfile.User`。
- 其他文件对 `AccountViewModel.MyProfile` 的字段依赖（全是间接消费，切源后必须保持）：
  - `UI/Controls/Components/AccountCard.xaml:27,33,45,50,57`：`User.Avatar.Uri`、`IsVip`、`User.Name`、`Level`、`Introduce`
  - `UI/Controls/Components/HeaderAccountControl.xaml:23`：`User.Avatar.Uri`
  - `UI/Reactor/MainShell.cs:185`：`User.Name`
  - `UI/Controls/Core/PlayerOverlay.CommandDanmaku.cs:158`：`User.Id`
  - `UI/ViewModels/Items/PlayerFormatItemViewModel.cs:24`、`SourceItemViewModel.cs:21`：`IsVip`
  - `UI/Resolvers/VideoMediaSourceResolver.cs:137,645`、`PgcMediaSourceResolver.cs:529`：`User.Id`
  - `UI/Services/Media/MediaPreResolver.cs:350`：`IsVip`
  - `UI/Toolkits/MomentWatchHistoryToolkit.cs:54`：`User.Id`
- `UserDetailProfile` 模型（反射）：`User(UserProfile: Id, Name, Avatar(BiliImage))`、`Introduce(string)`、`Level(int?)`、`IsVip(bool?)`、`IsHardcore(bool?)`。

#### 4.3.2 Rust `services::user` 的三个方法（RS/services/user.rs）与字段

| Rust API | 请求 | Rust 模型字段 | 可用于 C# |
|---|---|---|---|
| `get_nav()` | `GET api.bilibili.com/x/web-interface/nav`，**走 `get_json_raw`**（未登录 code=-101 是正常态，不报错） | `NavData { is_login: bool, mid: i64, uname, face, sign, vip_status: i64, wbi_img{img_url,sub_url} }`（`#[serde(rename_all="camelCase")]`，字段期望 `isLogin/mid/uname/face/sign/vipStatus`，`wbi_img` 显式 rename） | id/name/avatar/introduce(=sign)/isVip；**无 Level、无 IsHardcore**；未登录时返回 `is_login=false` + 空字段（**Ok，不是错误**） |
| `get_my_profile()` | 内部调 `get_nav()` 后 `UserProfile::from(nav)` | `UserProfile { id: String, name, avatar, sign, is_vip }` | 同上，且无 `is_login` 标记；未登录得到空 profile |
| `get_my_info()` | `GET app.bilibili.com/x/v2/account/myinfo`，`get_json`（业务码校验） | `MyInfoData { mid: i64, name, face, sign, vip: VipStatus{ status: i64 } }` | id/name/avatar/introduce/isVip；**无 Level、无 IsHardcore**；未登录 code=-101 会走 `KernelError::Bili` 报错 |

原版实现侧证据：`Richasy.BiliKernel.Services.User.dll` 内含 `MyInfo`、`BiliDataResponseMyInfo`、`UserLevelInfo`、`level_info`、`current_level`、`uname`、`sign`、`vipStatus` 字符串，可确认原版 `GetMyProfileAsync` 走的是 App `myinfo` 且解析了 `level_info.current_level`（与 Rust `get_my_info` 同一端点）。原版 `MyInfo` 模型另有 `isHardcore` 类字段（原版 `UserDetailProfile.IsHardcore` 存在）；是否来自同一响应需核对，至少 Rust 当前没解析。

#### 4.3.3 接入点与映射

1. **先加 FFI 导出**（当前 C ABI 只有 hot_search/search_video/video_info，user 服务一个都没导出）。建议：

   ```
   bilicopilot_kernel_my_profile(cookie: *const c_char) -> *mut c_char
   ```
   内部优先走 `UserService::get_my_info`（与原版同端点、有 `vip.status`），失败或需兼容时退到 `get_my_profile`/`get_nav`。返回：
   `{ ok, data: { is_login, id, name, avatar, sign, is_vip, level, is_hardcore } }`（未登录：`is_login=false`，`ok=true` 或 `ok=false` 二选一，桥必须统一成「失败」）。
2. **Rust 模型补字段**（必需，否则 UI 降级）：
   - `MyInfoData` 增 `level_info: Option<{ current_level: i64 }>` 并输出 `level`；`vip` 同时接受 `vip.status` 与顶层 `vipStatus`。
   - `is_hardcore`：若 myinfo 有对应字段则解析；否则输出 `null`。
   - 若不改 Rust：`get_my_profile` 只能给出 `IsVip`，`Level=null`、`IsHardcore=null`。`AccountCard.xaml:50` 绑 `Level` 到 `LevelImageConverter`，等级徽章会空（功能不崩，但视觉回退，需产品确认是否可接受）。`IsVip` 在 `MediaPreResolver`/画质/格式项里被使用，必须正确。
3. **C# 桥映射**（`RustKernelBridge`，命名空间补 `Richasy.BiliKernel.Models.User` / `Models.Appearance`）：

   | JSON | C# |
   |---|---|
   | `id`/`mid` | `UserProfile.Id`（字符串） |
   | `name`/`uname` | `UserProfile.Name` |
   | `avatar`/`face` | `new BiliImage(new Uri(avatar))`（`//` 开头补 https；空则 null） |
   | `sign` | `UserDetailProfile.Introduce`（**不是 `UserProfile`；`Introduce` 在 Details 上**） |
   | `is_vip`（`vip_status == 1` / `vip.status == 1`） | `IsVip` |
   | `level` | `Level`（缺则 null） |
   | `is_hardcore` | `IsHardcore`（缺则 null） |

   构造：`new UserDetailProfile(new UserProfile(id, name, avatar), sign, level, isVip, isHardcore)`（该 5 参构造公开，已反射确认）。
4. **接线代码位置**：`AccountViewModel.InitializeAsync()` 中 :47 之前。
   - 取 cookie：`this.Get<IBiliCookiesResolver>()`（文件已 using Authorization；也可加构造注入，注意 `AccountViewModel` 是 DI 单例注册）。
   - 用 `Task.Run(() => RustKernelBridge.TryGetMyProfile(cookie, out profile, out error))` 避免阻塞 UI 线程；`await` 后按既有逻辑赋值。
   - Rust false/为空 → 调 `_myProfileService.GetMyProfileAsync()`（P3）。**只有原版失败才走现有「登录已过期」catch**；Rust 失败本身不能让用户看到过期提示。
5. **未登录语义（容易踩）**：
   - Rust `get_nav`/`get_my_profile` 在未登录时是 **Ok + 空资料**；如果桥原样构造出 `UserDetailProfile`（Id 空），`AccountViewModel` 会认为成功，跳过登录过期对话框，之后 `MyProfile.User.Id` 全空，各种跳转/点赞身份判断出错。
   - 桥必须：`id` 为空或 `is_login == false` → 返回 false → 回退原版（原版这时会抛错，进入现有过期对话框）。
   - `get_my_info` 未登录返回业务错误 → 已经是 false；用哪个接口要保证这条语义一致。
6. **只读**：本接口无副作用；回退安全（可重复请求）。`GetMyCommunityInformationAsync`（:94）不在此项范围，仍 P3。

#### 4.3.4 `services::user` 方法 ↔ C# 使用处对照速查

| Rust 方法 | 请求 | 字段缺口 | 对应 C# 使用处 | 结论 |
|---|---|---|---|---|
| `get_nav` | web nav | Level、IsHardcore；未登录仍 Ok | `AccountViewModel.cs:47` 的输入源之一（原版用 myinfo）；`ensure_wbi` 内部也调它（`RS/services/search.rs:107-125`） | 可用于 WBI 初始化，**不适合单独当 MyProfile 唯一来源**（缺级、未登录语义要额外判） |
| `get_my_profile` | nav → `UserProfile` | 缺 Level/IsHardcore；丢 `is_login` | 需桥里补 `UserDetailProfile` 外壳 | 可作降级路径 |
| `get_my_info` | app myinfo | 缺 Level/IsHardcore（模型未解析 `level_info`） | 原版 `IMyProfileService.GetMyProfileAsync` 同端点 → 推荐主路径 | 补 `level_info` 后最等价 |

---

## 5. Rust 内核能力边界总表（对照扫描结果）

| 能力域 | Rust 现状（RS 下） | 对应原版接口 | 现状判断 |
|---|---|---|---|
| 签名/CSRF | `core::auth`：APP/WBI/RID 签名、CSRF、WBI key 刷新（阶段 B 加了 -403/-352 重试） | `BiliAuthenticator`（Core） | ✅ 可用（FFI 内用） |
| HTTP | `core::http`：共享 reqwest Client、Cookie 每请求附带、错误分类 | `BiliHttpClient`（Core） | ✅ 阶段 B 已改 |
| 热搜 | `services::search::get_hot_search` | `ISearchService.GetTotalHotSearchAsync` | ✅ FFI 已接 |
| 视频搜索 | `services::search::search_video`（web WBI） | `GetComprehensiveSearchResultAsync`（gRPC） | ⚠️ 有实现，字段/来源有差异（§4.1） |
| 视频基础信息 | `services::video::get_video_info / get_video_info_by_aid` | `IPlayerService.GetVideoPageDetailAsync`（子集） | ⚠️ 缺 pages/cid/operation/…（§4.2） |
| 视频播放地址 | ❌（仅 `apis::media::PLAY_URL` 常量） | `GetVideoPlayDetailAsync` | ❌ |
| 当前用户资料 | `services::user::get_nav / get_my_profile / get_my_info` | `IMyProfileService.GetMyProfileAsync` | ⚠️ 有实现无 FFI；缺 Level（§4.3） |
| 用户卡片/社区信息 | ❌ | `IUserService.GetUserInformationAsync`、`GetMyCommunityInformationAsync` | ❌ |
| 关注/粉丝/关系 | ❌（`apis::account::RELATION/MODIFY_RELATION` 常量） | `IRelationshipService` | ❌ |
| 收藏/历史/稍后再看 | ❌（`apis::favorite/history/view_later` 常量） | `IFavoriteService` / `IViewHistoryService` / `IViewLaterService` | ❌ |
| 评论 | ❌（`apis::comment` 常量） | `ICommentService` | ❌ |
| 动态 | ❌（`apis::moment` 常量） | `IMomentDiscoveryService` / `IMomentOperationService` | ❌ |
| 消息 | ❌（`apis::message` 常量） | `IMessageService` | ❌ |
| 文章 | ❌ | `IArticleDiscoveryService` / `IArticleOperationService` | ❌ |
| 分区/热门/排行 | ❌（`POPULAR/RANKING` 常量） | `IVideoDiscoveryService` | ❌ |
| 搜索建议/推荐/分区搜索/空间/历史搜索 | ❌（`apis::search::{DEFAULT,RECOMMEND,ALL,TYPE}` 常量） | `ISearchService` 其余方法 | ❌ |
| 番剧/时间线/追番 | ❌（`apis::bangumi::TIMELINE` 常量） | `IEntertainmentDiscoveryService` | ❌ |
| 直播 | ❌（`apis::live` 常量） | `ILiveDiscoveryService` / `IPlayerService.GetLive*` | ❌ |
| 字幕 | ❌ | `ISubtitleService` | ❌ |
| 弹幕拉取/发送 | ❌（Native 侧 `danmaku.rs/danmaku_pb.rs` 是渲染/解码，不是本内核服务） | `IDanmakuService` | ❌ |
| 登录（TV 扫码） | `services::auth`（QR auth/poll/confirm、token 刷新） | `IAuthenticationService` + `Authorizers.TV` | ⚠️ 有实现无 FFI |
| 下载 | `services::download`（BBDown 封装、GBK 解码） | 原版无对应（C# 自己拼命令） | ⚠️ 有实现无 FFI，且 UI 未用 |

---

## 6. NuGet 依赖清单与调用点计数（阶段 D 判断）

### 6.1 `BiliCopilot.UI.csproj` 的 BiliKernel PackageReference

`src/Directory.Packages.props:58-68` 定版本；UI.csproj 直接引用 10 个，Models.csproj 引用 1 个。

| 包 | 版本 | 提供的接口/能力 | 直接调用点（粗计） | 覆盖文件 | 阶段 D 判断 |
|---|---|---|---|---|---|
| `Richasy.BiliKernel.Services.Search` | 0.0.2-preview2 | `ISearchService`（7 方法） | **11 点**（GetComprehensive ×2、GetPartition ×4、GetSearchRecommends、GetSearchSuggests、GetTotalHotSearch、SearchUserVideos、SearchHistoryVideos） | 9 | 阶段 A 后剩 9 点（含热搜原版回退）；**保留** |
| `Richasy.BiliKernel.Services.Media` | 0.0.2-preview2 | `IPlayerService`(20)、`IVideoDiscoveryService`(10)、`ISubtitleService`(7)、`ILiveDiscoveryService`(4)、`IEntertainmentDiscoveryService`(8)、`IDanmakuService`(2) | **约 51 点** | 27 | 最重之一；**保留**（播放链全在此） |
| `Richasy.BiliKernel.Services.User` | 0.0.2-preview2 | `IFavoriteService`(12)、`IRelationshipService`(17)、`IViewHistoryService`(8)、`IViewLaterService`(8)、`IMessageService`(7)、`IMyProfileService`(2)、`IUserService`(2) | **约 56 点** | 32 | 本阶段只动 `MyProfile`（1 点）；**保留** |
| `Richasy.BiliKernel.Services.Comment` | 0.0.2-preview2 | `ICommentService`（GetComments/GetDetailComments/SendTextComment/ToggleLike/GetEmotePackages） | **约 7 点** | 5 | **保留**（评论列表与发送） |
| `Richasy.BiliKernel.Services.Moment` | 0.0.2-preview2 | `IMomentDiscoveryService`(9)、`IMomentOperationService`(2) | **约 11 点** | 7 | **保留** |
| `Richasy.BiliKernel.Services.Article` | 0.0.2-preview2 | `IArticleDiscoveryService`(7)、`IArticleOperationService`(2) | **约 9 点** | 3 | **保留** |
| `Richasy.BiliKernel.Authorizers.TV` | 0.0.2-preview2 | `AddTVAuthenticationService()`（TV 扫码授权） | **1 处注册**（`GlobalDependencies.cs:54`）+ 登录路径 | — | 等 Rust `services::auth` 接 FFI 后可去；**现在保留** |
| `Richasy.BiliKernel.Resolvers.WinUIQRCode` | 0.0.2-preview2 | `AddWinUIQRCodeResolver(RenderQRCodeAsync)` 扩展 | **1 处注册**（`GlobalDependencies.cs:53`） | — | 登录未迁前保留 |
| `Richasy.BiliKernel.Resolvers.WinUICookies` | 0.0.2-preview2 | WinUI cookie 持久化实现 | **0**（`GlobalDependencies.cs:50-52` 注释明确不挂；改用 DpapiCookiesResolver） | — | **阶段 D 立即候选：可删** |
| `Richasy.BiliKernel.Resolvers.WinUIToken` | 0.0.2-preview2 | WinUI token 持久化实现 | **0**（同上；改用 DpapiTokenResolver） | — | **阶段 D 立即候选：可删** |
| `Richasy.BiliKernel.Abstractions`（在 **Models.csproj**） | 0.0.2-preview1 | 全部接口与模型（`ISearchService` 等接口定义、`VideoInformation`、`BiliImage`…） | 接口调用计入上面的 Service 包；**模型被 176 个 UI 文件直接 using**（Models.Media 66、Models 46、Models.User 25、Appearance 20、Search 15…） | 176（UI）；Models 项目 1 处 `MediaIdentifier` | 不能删；**建议版本统一到 preview2** |
| `Richasy.BiliKernel.Core` | 0.0.2-preview2（传递） | `BiliHttpClient` / `BiliAuthenticator` | 直接使用：`GlobalDependencies.cs:149-174`（反射替换 HttpClient handler 做 IPv4）、`InvalidFavoriteRestoreService.cs:32-45,393`（自研直连）；其余为 Service 包内部依赖 | — | 不能删（自研失效收藏恢复直连它） |
| `Richasy.BiliKernel.Grpc` | 0.0.2-preview2（传递，经 Core） | gRPC 协议 | 无直接使用 | — | 随 Core 保留 |

> 计数方法：按「接口方法名 + 反射签名」匹配 `.Method(`，排除 `obj/`。个别同名方法（`ToggleLikeAsync`、`FollowAsync`、`ToggleFavoriteAsync`）在 Article/Comment/Entertainment 之间会重复计入，表中已按接口归属手工校正（Comment 7、Article 9）。用于量级判断，不是逐行精确统计。

### 6.2 授权/凭据相关调用点

- `IBiliCookiesResolver.GetCookieString()`：**31 处**；`IBiliTokenResolver.GetToken()`：**11 处**；合计约 32 个文件（`UI/Resolvers/*`、`UI/ViewModels/*`、`UI/Services/*`、`UI/Controls/*`）。
- `IAuthenticationService`：`SignInAsync` 2 处（`WebSignInWindow.xaml.cs:82`、`StartupPageViewModel.cs:58`）、`SignOutAsync` 1 处（`AccountViewModel.cs:112`）、`EnsureTokenAsync` 2 处（`InvalidFavoriteRestoreService.cs:393`、`StartupPageViewModel.cs:116` 的 tokenResolver 调用，属扩展方法）。
- 这些点**不随迁移消失**：Rust FFI 每次请求仍需要 C# 传入 cookie 字符串。保持接口即可；实现已是自研 DPAPI。

### 6.3 阶段 D 推荐顺序

1. **立刻**：删 `Resolvers.WinUICookies`、`Resolvers.WinUIToken` 两个无调用点的 PackageReference（需 build + 启动验证，不在本次只读范围内）。
2. **阶段 A 完成后**：把 Models 项目的 `Abstractions` 版本从 preview1 对齐到 preview2；评估只保留被 Service 包传递的 Core。
3. **再后**：Rust `services::auth` 导出 FFI → 迁 `StartupPageViewModel` 登录/`IAuthenticationService`，再去 `Authorizers.TV` 与 `Resolvers.WinUIQRCode`。
4. **最后**：按业务域逐个迁移 Service 包；每删一个包前确认对应域所有调用点已改走 P1/P2 且不再有原版回退引用。`Services.Media`/`Services.User` 会是最后两个。

---

## 7. 建议实施顺序与验收口径

1. **阶段 A-搜索**（低到中风险，可先做）：
   - 桥加 `TrySearchVideo` + 字段映射（§4.1.4）；`SearchPageViewModel`、`VideoSearchSectionDetailViewModel` 两处加「Rust 成功用 Rust，否则 `_service`」路由；cookie 从 resolver 读；`Task.Run` 包装；保留现有 token/去重逻辑。
   - 验收：无 `<em>`；`//`封面正常；四种排序传值正确；翻页到末页停；Rust 失败回退可用；日志标注 `Kernel 路由：search_video → rust|legacy`（沿用热搜日志风格）。
2. **阶段 A-当前用户资料**（需 Rust 小改）：
   - Rust `MyInfoData` 补 `level_info.current_level`（以及 `is_hardcore` 若接口有），导出 `bilicopilot_kernel_my_profile`。
   - 桥 `TryGetMyProfile` 映射到 `UserDetailProfile`；未登录/空 id 一律 false 回退；`AccountViewModel.InitializeAsync` 接入。
   - 验收：已登录头像/昵称/签名/等级/VIP 正确；未登录仍弹原有过期对话框；`IsVip` 影响画质/格式项的行为不变；登出后再登录能刷新（注意缓存/`MyProfile` 置 null 路径）。
3. **阶段 A-视频基础信息**（当前不可做）：
   - 先扩展 Rust `VideoViewData/VideoInfo` 的 `pages[]`（至少 cid/index/duration/title）、`get_video_info_by_aid` FFI，再谈 `Operation/OwnerCommunity/Tags/Progress/Seasons` 的来源（其中多项原版不是 view 单接口给的，需要核对原版调用序列）。
   - 在补齐前保持 `VideoConnectorViewModel` / `MediaPreResolver` 走原版；不要用「半份 VideoPlayerView」上线。
4. **跨阶段**：写接口（关注、点赞、投币、收藏、评论、弹幕、删除历史等）只有在 Rust 侧具备等价 **幂等/失败可判定** 语义后才考虑 P2，且**绝不能**像只读一样「失败就回退原版重试」，否则会有双重副作用。建议统一规则：写接口不做自动回退，失败即提示用户。

---

## 8. 扫描口径、可复现性与未验证项

- **接口签名**：PowerShell 反射 `Richasy.BiliKernel.Abstractions.dll` 0.0.2-preview2；模型构造参数顺序同源。`BiliCopilot.UI.Models` 解析的 preview1 与 preview2 程序集版本均为 1.0.0.0，本文以实际参与 UI 构建的 preview2 为准。
- **调用点**：Python 遍历 `src/Desktop/BiliCopilot.UI`（跳过 `obj/`），按 `Abstractions.xml` 中 `M:Richasy.BiliKernel.Bili.*` 的方法名匹配 `.Method(`；`this.Get<I…>()` 内联与构造注入都覆盖。同名方法的跨接口重复已手工校正（见 §6.1 注）。
- **原版实现细节**（如标题去标签、`level_info` 解析、gRPC 搜索端点、MyInfo 端点）来自对应 NuGet DLL 内的字符串与 SourceGeneration 类型名，未反编译 IL；如要与原版逐字节对齐，建议后续用 ILSpy 复核 `SearchService` / `MyProfileService` 两个类。
- **未做**：未 build、未运行应用、未做真实网络请求验证（Rust 内核的字段行为以 `RS/models/*.rs` 源码与单元测试为准）；未修改任何源码/依赖/配置。文档本身是唯一写入文件。
- **行号**：对应扫描时 HEAD `5d02af9`；后续有人改动相关 ViewModel 时需重新定位（方法名/签名不变）。


---

## 迁移现状更新（2026-12-22 05:40）

> 本文档前面部分是 04:00 阶段扫描时的原始映射；以下记录之后已实际落地的接线与仍阻塞项。

### 已接入三层路由（Rust 优先 → 失败回退原版，均有诊断日志）
| 业务 | 接线点 | C ABI / Rust | 真机验证 |
|---|---|---|---|
| 热搜榜 | `SearchBoxViewModel.LoadHotSearchAsync` | `bilicopilot_kernel_hot_search` / `services::search::get_hot_search` | probe + 构建 |
| 视频搜索首屏 | `SearchPageViewModel.SearchAsync` | `bilicopilot_kernel_search_video`（C# `TrySearchVideo` 映射 title 去 em、pic https、时长解析、社区数） | 真机日志 `search_video(first) → rust（20 条，next=2）` |
| 视频搜索翻页/排序 | `VideoSearchSectionDetailViewModel.LoadItemsAsync` | 同上；sort 映射 Default=0/Play=1/Danmaku=2/Newest=3 | 真机日志 `search_video(page=1,sort=1) → rust`；probe 验证 page=2 与 sort=2/3 |
| 搜索联想词 | `SearchBoxViewModel.ReloadSuggestionsAsync` | `bilicopilot_kernel_search_suggest` / `SearchService::get_suggest`（s.search.bilibili.com，去 em） | 真机日志 `search_suggest → rust（10 条）` |
| 当前用户资料 | `AccountViewModel.InitializeAsync` | `bilicopilot_kernel_my_profile` / `UserService::get_nav`（myinfo 纯 Cookie -400 已弃用；补 NavData.level_info） | 真机日志 `my_profile → rust（mid=177800289）` |

### Rust 侧已具备但尚未接业务调用链
- `bilicopilot_kernel_video_info` / `bilicopilot_kernel_video_info_by_aid`：已含 `pages[]`（cid/page/part/duration）与 `dimension`。
- `bilicopilot_kernel_video_tags` / `bilicopilot_kernel_video_relation`：tags 公开接口；点赞/投币/收藏/关注状态（未登录 -101 返回 Err，不伪造 false）。C# 桥 `TryGetVideoTags` / `TryGetVideoRelation` 已备好。
- 基础设施：共享 reqwest Client（连接池、Cookie 按请求、强制 IPv4）、进程级 WBI key 缓存（按 Cookie、TTL 30min、-403/-352 强制刷新）、WBI 原始参数签名、错误分类。

### 视频详情（`GetVideoPageDetailAsync`）仍阻塞的原因（维持原版，未切换）
`VideoPlayerView` 需要的字段比现有 Rust view 多：
- `OwnerCommunity`（含 UserRelationStatus、粉丝/关注数等，需要额外用户资料/关系接口）
- `Operation`（点赞/投币/收藏/关注状态，Rust `get_video_relation` 已能取，但需映射验证）
- `Progress`（观看进度，来自历史/进度接口而非 view）
- `Seasons`（ugc_season 解析 + 集映射）
- `Recommends`（相关推荐接口）
- `Tags`（已具备）、`AspectRatio`（可由 dimension 提供）
- 以及 `VideoExtensionDataId.Description` 等 extension data、`IsInteractiveVideo` / `InteractiveVideoSnapshot`
调用点 `VideoConnectorViewModel.LoadItemDetailAsync` 与 `MediaPreResolver.cs` 依赖这些字段做侧栏区块、进度、AI 注入与预取；字段不全会造成功能倒退，故未接。

### 阶段 D 已做 / 未做
- 已移除：`Richasy.BiliKernel.Resolvers.WinUICookies`、`WinUIToken`（含中央 PackageVersion），Abstractions 统一 `0.0.2-preview2`；payload 已不含对应 dll。
- 未移除：`Authorizers.TV`、`Resolvers.WinUIQRCode`、`Services.{Article,Comment,Media,Moment,Search,User}`（仍有调用点）。

### 阶段 C 状态
评论、动态、收藏、历史、稍后再看、关注/粉丝、番剧/影视、直播、消息、文章等仍走原版 Richasy.BiliKernel，等待 Rust fork 补对应 service（当前 fork 覆盖 auth/search/user/video/download，及新增 video tags/relation/suggest）。


## 补充更新（2026-12-22 07:20）

- 视频详情 `GetVideoPageDetailAsync` 已不再阻塞：
  - Rust 新增 `get_video_detail_composite`（`/x/web-interface/view/detail`）、`get_video_operation`（`/x/web-interface/archive/relation`）、`get_video_progress`（`/x/player/wbi/v2` + WBI）；C ABI `bilicopilot_kernel_video_detail_composite` / `_video_operation` / `_video_progress`。
  - C# 新增 `VideoDetailMapper`（对照原版 `VideoPageResponse.ToVideoPlayerView` 逐项映射）与 `RustKernelBridge.TryGetVideoDetail`；`VideoConnectorViewModel.LoadItemDetailAsync` Rust 优先（aid/BV 均可）、失败回退原版。
  - `MediaPreResolver` 预取改走 Rust 轻量版 `TryGetVideoParts`（只取分 P）。
  - 真机验证（2.3.16.0 / 2.3.17.0）：`Kernel 路由：video_detail → rust（aid=117772113747358）` + 播放器就绪 + 首帧就绪（~11.8–12.4s）；唯一 `加载字幕列表失败` 与更早会话一致，属既有问题。
- 阶段 A/B/D 现状不变；阶段 C（评论/动态/收藏/历史/稍后再看/关系/番剧/直播/消息/文章）仍走原版，Rust fork 目前覆盖 auth/search/user/video（含 tags/relation/detail/related/progress/suggest）/download。
- 尚未真机触发验证：预取路径 `video_detail(prefetch)` 日志（CLI 直进播放器不经过卡片预取）、搜索真机翻页 page>=2（Rust probe 已验证）。
