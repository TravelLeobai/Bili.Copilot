> **冻结归档（2026-12-15，t195）**：NativeAOT 不转正、保持 opt-in；本文件是 AOT 实验/取证文档，已归档不再更新。现行发布默认走 R2R（`tools/build-release.ps1` 的 `-ReadyToRun` 默认 true，回退 `-NoReadyToRun`）。归档说明见 `docs/archive/aot/README.md`。

# t188 · AOT 转正就绪验证：N=30 启动稳定性 + 功能回归取证 + 体积/启动对照

日期：2026-12-15 18:45–19:07。基线 HEAD `857a23e`（`bea81e0` + 两笔 docs）。被测 AOT 包 = `Richasy.BiliCopilot.AOT 2.9.0.0`
（由 t186 从 `bea81e0` 的 AOT publish 打出；`857a23e` 与 `bea81e0` 代码完全相同、只差 docs，故**未重打 publish**，直接复用
`D:\build-temp-dsh\t186-publish` + `t186-msix\layout`，loose 注册、Status=Ok、含 `bilicopilot_native.dll`）。
证据：`tools\smoke-results\t188\stability\rounds.txt`、`tools\smoke-results\t188\features\`。

## 结论（先说）

**没到「可转正」标准。**
- ① 大样本 N=30：**AOT 死/挂 3/30 = 10%**（R2、R11、R22）——并不是 t186 的 0/10；t186 的 0/10 是小样本运气
  （Fisher 0/10 vs 3/30 双侧 p=0.56，完全相容）。10% 仍不低（Wilson 95% CI 3.5%–25.6%），
  死法与修前同一族（`画质解锁成功 qn=116` 后进程消失 / `章节` 后进程消失，**AOT-TRACE 0/0**，无 WER、无 CrashDump）。
  **`#132352` 那支可能只是死锁之一**，残余 10% 需另查（#121538 GC-期间-GC / #109538 finalizer+ASTA 一类）。
- ② 功能回归：**主壳+流行页、播放、弹幕 synth=1000（events=1000、atlas-size、draw p50 0.41–0.45）、搜索/动态/视频/直播/文章/收藏/稍后再看 导航页 均 PASS**；
  动漫页触发 `AnimeTimelineSideControl.OnControlLoaded` NullReferenceException，但托管 Dev 日志 12-13 也有同异常 → **旧 bug，非 AOT 特有**；
  **历史记录/消息/设置（导航在滚动区外没点到）、图片灯箱、失效收藏恢复、互动弹幕：未取证**（见 §②，方案见复现命令）。
- ③ 另见一个**待查现象**：19:03 起屏幕上有系统对话框 `MediaPlayer SMTC window — 应用程序试图释放不属于自己的资源。请单击“确定”，终止应用程序。`
  （见 §4；verify-d 在同期 Dev 包上也见到同框 → **非 AOT 特有**，降级为通用待查）。
- ④ 体积：AOT layout **612.5 MB / 653 文件**（exe 117.4 MB 原生）vs 托管 R2R payload 732.9 MB（−120.4 MB）vs 托管非 R2R 629.8 MB（−17.3 MB）；
  AOT MSIX 319.5 MB vs 托管 2.5.0.0（非 R2R）305.7 MB、2.6.0.0（R2R）341.5 MB。

→ **建议 AOT 维持 opt-in**（不把 PublishAot 写默认）；先定位残余 10% 死/挂 + 补齐功能取证再议。本任务未改任何默认/业务代码。

## ① 大样本 N=30（`E:\temp\t188-stability.ps1`，轻量版 r66 同口径）

流程：每轮按名杀干净 `BiliCopilot.UI` → 2 s → 读当天 log 当前字节偏移 → `Start-Process shell:AppsFolder\Richasy.BiliCopilot.AOT_g7ew4fxhv1f46!App`
（User 级 `BILICOPILOT_OPEN_BV=BV146C9zoEJ8`、`BILICOPILOT_DANMAKU_SYNTH=300`，与 r66 一致；轮末清掉）→ 每 400 ms 只读 log 新增字节（不读全文），
命中 `DANMAKU | rebuild` 或 `播放器就绪` 即记 ok（+5 s 再确认存活）→ 轮末 2 s 后下一轮。单轮 11–27 s（快于 r66 的 ~300 s，因为不再全文 `Get-Content`）。

| 轮 | 结果 | 说明 |
|---|---|---|
| R1 | 正常 | |
| R2 | **AOT 死** | 27 s；尾 `画质解锁成功：qn=116`（18:46:46.680）；trace 0/0；进程消失 |
| R3–R10 | 正常（8 轮） | |
| R11 | **AOT 死** | 22 s；尾 `画质解锁成功：qn=116`（18:50:16.623）；trace 0/0；进程消失 |
| R12–R13 | 正常 | |
| R14–R17 | 正常（unlock 被拒 `code=9 解锁次数已达上限`，走回退） | |
| R18 | **unlock 相关**（进程退出） | unlock 被拒 `code=9`（18:52:49）→ 18:52:50 `合集更新提醒` 后进程消失 |
| R19–R21 | 正常（unlock code=9 → 回退） | |
| R22 | **AOT 死** | 21 s；日志止于 `合集更新提醒：首次建立基线，共 0 个合集`（18:54:17.129），**还没到 unlock 请求**；trace 0/0；进程消失 |
| R23 | 正常（unlock code=9 → 回退） | |
| R24 | **unlock 相关**（存活但未进播放） | `画质解锁请求异常`（HTTP 8 s 超时）→ 常规地址 → `mpv 初始化 20 秒未完成…放弃这轮 mpv`；存活 |
| R25–R29 | 正常（unlock code=9 → 回退） | |
| R30 | **unlock 相关**（存活但未进播放） | unlock code=9 → 常规地址 → mpv 20 s 初始化超时；存活 |

**三个数**：正常播放 **24/30（80%）**｜AOT 死/挂 **3/30（10%）**｜unlock 相关失败 **3/30（10%）**（R18 code=9 配额后退出；R24/R30 解锁失败→常规地址→mpv 20 s 超时，存活）。
**环境变化要记**：从 R14（≈18:51）起解锁服务当天配额用尽（`code=9 message=解锁次数已达上限…today=100`），之后所有轮走「常规地址」回退路径；
R24 还撞上一次 `画质解锁请求异常`（网络）。因此后半段 17 轮的 unlock 分支没再走 `unlocked.Success`，AOT-TRACE 只剩 R1–R13 有；死/挂三例里
R2、R11 是「解锁成功之后死」（与 t184 R5/R10 同签名），R22 是「`章节` 之后、创建播放器之前死」。
**无 WER 1000/1001、无新 CrashDump（最近 dump 是 00:30）** —— 与此前死法一致：静默消失。

### 置信区间与对照（如实）

- 3/30 = 10%，**Wilson 95% CI：3.5% – 25.6%**。即真实死/挂率可能低到 3.5%、也可能高到 25.6%；**不能因为 0/30 就宣称 0**，这里也不是 0。
- 对照（AOT 死/挂口径）：
  - t181 基线（2.7.0.0，e2f074e 前）：3/9（33%）
  - t184（e2f074e）：3/10（30%）
  - t186（bea81e0）：0/10（0%）
  - **t188（bea81e0，2.9.0.0）：3/30（10%）**
- Fisher 双侧 p：3/9 vs 3/30 = 0.123；t184 3/10 vs 3/30 = 0.153；合并修前 6/19 vs 3/30 = **0.072**；t186 0/10 vs 3/30 = 0.560。
  → 方向上是降了（33%→10%），但 n=30 下**未达显著**；「#132352 预热完全解决」**不被本轮支持**（t186 的 0/10 是小样本波动）。

## ② 功能/裁剪回归（本轮取证范围，如实）

| 功能 | 结果 | 证据 |
|---|---|---|
| 主壳加载 + 流行页（导航栏、分区列表、推荐视频卡片、封面图片解码、刷新） | **PASS**（AOT） | `t188\features\nav-1.png`（截图里能看到推荐列表与 33 张封面解码 `Cover.Decode n=33`）、`features.txt`：初始 descendants=208、每步 alive=True、errsInLog=0 |
| 播放（OPEN_BV 直进播放器 → 播放器就绪） | **PASS**（AOT） | 本轮 24/30 轮 `播放器就绪`；t186 10 轮有 `DANMAKU | rebuild` + `native-perf`（fps 238–239.6、draw p50 0.16–0.17） |
| 弹幕合成 synth=1000（2.9.0.0） | **PASS**（AOT） | 19:37–19:38 `r66-aot-play.ps1 -Synth 1000`（`t188\r66-synth1000\aot-play.log`）：`rebuild events=1000`（visibility/items 各一次）、`native-atlas-size dpi=216.0 pageDip=2048x2048 pagePx=4608x4608 sprite=315x41 textLen=12 pages=1`、`native-perf submit-avg=1000.0 submit-max=1000 draw-ms p50 0.41–0.45 p95 0.55–0.65 p99 0.67–0.96 fps 238–239.4 update p50 0.06`、`over-4.17ms 0–2/窗`。CrashDumps 无新增、无 crash-*.txt |
| 搜索/动态/视频/直播/文章/收藏/稍后再看（导航页，坐标点击 UIA） | **PASS**（AOT） | 19:43–19:44 `E:\temp\t188-aot-nav.ps1`（`t188\features2\features2.txt` + `nav2-xx.png`，点击走 BoundingRectangle→SetCursorPos+mouse_event，复用 verify-d r72 经验）：搜索页 names=29（`搜索视频、番剧或UP主`）、动态 152（`全部动态`）、视频 242（`视频分区|推荐视频`）、直播 194（`新游推荐|这个直播间太带劲了`）、文章 253（`热门文章`）、收藏 318、稍后再看 547（`AI 兴趣条 items=40`）；全程 alive=True。**搜索框未输入查询词**（只验到页面加载） |
| 动漫（AnimePage） | **有异常 · 非 AOT 特有** | 点 动漫 → `[ERR] Unhandled exception occurred.` + `System.NullReferenceException … at BiliCopilot.UI.Controls.Pgc.AnimeTimelineSideControl.OnControlLoaded()`（19:43:29.940，`features2.txt`）。**同一异常在托管 Dev 日志里 12-13 就有 4 次**（`Dev\Logger\log-2026-12-13.txt`，来自 `wt-release-396de41f5896` 托管 Release 构建）→ 旧 bug，不是 AOT/裁剪引入；进程活着、后续页面正常 |
| 影视 | 页面加载（131 元素），无新增异常 | `features2.txt` |
| 历史记录 / 消息 / 设置 | **未取证** | 导航项在侧栏滚动区下方（UIA rect 找不到）→ 没点到 |
| 图片灯箱 / 失效收藏恢复 / 互动弹幕 | **未取证** | 未做 |
| 托管 Release 同 HEAD 对照 | **未做** | 没在 857a23e 上另出托管包（时间/磁盘）；对照只有 t186 的 AOT 证据、t181 旧版弹幕数据、以及 verify-d t187 在 Dev 2.4.2.0 上的对照（同机同期：ViewLater 多选 PASS、synth=1000 PASS p50 0.40–0.47 / p95 0.54–0.70、plain 45s PASS、收藏分区切换 PASS） |

**关于 R22**：日志止于 `章节：平台章节 0 条（…）` 后 `合集更新提醒`，还没发 unlock 请求 → 属于「创建播放器前」的静默消失（与 t184 R6 的挂死位点相同，这里直接死）。

## ③ 待查现象：MediaPlayer SMTC 对话框（已降级：非 AOT 特有）

`t188\features\nav-1.png`（19:03 第一张截图）起，屏幕上有一个系统模态框：
标题 `MediaPlayer SMTC window - (FEBE7101-3255-4070-9AF8-D64B1E0EAC7D): Bi…`，内容
`应用程序试图释放不属于自己的资源。请单击“确定”，终止应用程序。`。
- 这是 Windows 媒体栈（`Windows.Media.Playback.MediaPlayer` / SystemMediaTransportControls，代码在 `PlayerViewModel.Methods.cs:103`
  `_smtc = _nativeMp.SystemMediaTransportControls`）的窗口，**不是应用自己的 UI**；
- 本轮 UIA 巡检进程全部 alive/Responding，应用日志无对应异常行；
- **verify-d 在同期 Dev（2.4.2.0，托管）的截图里也见到同框** → 非 AOT 特有，属通用待查（SMTC 会话/被强杀残留一类），不列入转正阻塞。


## ④ 体积/启动对照

| | AOT（`t186-msix\layout`） | 托管 R2R payload（`dist\2f67bf3a5e0e`） | 托管非 R2R payload（`dist\635605420112`） |
|---|---|---|---|
| 文件数 / 大小 | 653 / **612.5 MB** | 1015 / 732.9 MB | 1015 / 629.8 MB |
| 主程序 | `BiliCopilot.UI.exe` **117.4 MB 原生**（无 coreclr/hostfxr） | 0.1 MB 托管 exe + coreclr | 同左 |
| MSIX | **319.5 MB**（AOT 2.9.0.0） | 341.5 MB（2.6.0.0） | 305.7 MB（2.5.0.0） |
| 启动到主壳 | t177 测得 `OnLaunched:enter→STARTUP-OK` **2.14 s** | t146 verify-d 测 appMs 中位 **2.21 s**（R2R） | appMs 中位 4.41 s |
| 启动到播放器就绪（OPEN_BV，含网络） | 本轮 24/30 轮 11–21 s（中位约 13 s） | 未同环境对照 | 未同环境对照 |

（启动数字不同环境/日期，只作量级参考：AOT 与 R2R 托管启动大致同量级，AOT 体积比 R2R 小 120 MB、比非 R2R 只小 17 MB。）

## 结论/建议（供用户拍板）

1. **稳定性未达转正门槛**：3/30（10%，CI 3.5–25.6%）仍有静默死/挂，死法与修前同族（解锁成功后 / 创建播放器前静默消失，无 dump）。
   `#132352` 预热可能消掉了一部分，但不是全部——**需要下一轮定位残余**（建议：AOT 下给 Program.Main 的 WarmUpRuntimeStatics 再加
   `#121538`/`#109538` 相关 workaround 试验，或抓 ETW/GC 事件确认死法；同时避免 unlock 配额把实验环境带偏）。
2. **功能取证仍不全**：本轮补到 弹幕 synth=1000 PASS + 搜索/动态/视频/直播/文章/收藏/稍后再看 页面加载 PASS（动漫页 NRE 为旧 bug）；
   历史记录/消息/设置 没点到（侧栏滚动区外），图片灯箱/失效收藏恢复/互动弹幕未取证；托管同 HEAD 对照包也没出。
3. 体积/启动：AOT 比托管 R2R 小 120 MB payload（MSIX 小 22 MB），启动同量级。
→ **AOT 维持 opt-in，不把 PublishAot 设默认**；本轮不改业务代码。

## 复现命令

```powershell
# 稳定性 N=30（轻量循环，不读整份日志；每轮 ~15–25 s）
pwsh -NoProfile -File E:\temp\t188-stability.ps1 -N 30 -WaitSec 75 -OutRoot <repo>\tools\smoke-results\t188\stability
# 分析：按 log 里每轮的 'CLI 激活：BILICOPILOT_OPEN_BV=' 切段，统计 '播放器就绪'/'画质解锁成功|被拒绝'/'AOT-TRACE'/'[ERR]'
# 注意：脚本用 User 级 env（同 r66）；和别的 lane 同时跑会被按名杀/互踩——先约好 lane

# 弹幕 synth=1000（AOT，30 s，r66 原样，-Out 指到 t188\r66-synth1000）
pwsh -NoProfile -File tools\t68-accept\r66-aot-play.ps1 -Out <repo>\tools\smoke-results\t188\r66-synth1000 -Bv BV146C9zoEJ8 -Synth 1000 -AfterMs 30000

# 导航页巡检（坐标点击版：UIA 元素 BoundingRectangle 中心 → SetCursorPos+mouse_event；SetFocus/SelectionItem 点不动）
pwsh -NoProfile -File E:\temp\t188-aot-nav.ps1 -OutRoot <repo>\tools\smoke-results\t188\features2
# 要够到 历史记录/消息/设置：侧栏需先滚动（对侧栏 ScrollPattern 滚动后再取 rect）
```
