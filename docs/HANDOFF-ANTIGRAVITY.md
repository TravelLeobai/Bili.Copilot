# Bili.Copilot 接手说明（给 Antigravity 的交接 prompt）

时间：2026-12-13 17:00 (+08:00)　来源：DeepSeek Harness 会话交接

## 0. 你的角色

你是接手的实现者，不是重新调研的人。仓库里已有 `docs/TASK-LEDGER.md`（任务台账，唯一真相来源）与 `procedures/`（踩坑记录）。**先读台账，再动手。** 不要重建 FFI/ABI/缓冲区/构建基础设施，它们已经存在并验证过。

## 1. 项目锚点

| 项 | 值 |
|---|---|
| 仓库根 | `E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2` |
| 分支 / HEAD | `master` @ `cb118db`（与 GitHub 同步） |
| 远端 | `github` = `https://github.com/TravelLeobai/Bili.Copilot.git` |
| 台账 | `docs/TASK-LEDGER.md`（约 1100 行，逐项写明 Accepted / 回退 / 外部阻塞） |
| 已注册包 | `Richasy.BiliCopilot.Dev`（松散注册，当前 2.2.0.0，指向 `dist/396de41f5896/msix/layout`） |

## 2. 技术栈（都是既有，不是待引入）

.NET 11（`net11.0-windows10.0.22621.0`，`runtime-async=on`）· WinUI 3 / Windows App SDK · Microsoft.UI.Reactor（声明式 UI，与 XAML 混合）· CommunityToolkit MVVM · Richasy.MpvKernel（libmpv 封装）· Win2D（弹幕）· DirectML（RIFE 补帧）· Rust cdylib（`src/Native/BiliCopilot.Native`，`LibraryImport` 源生成互操作）· 媒体缓存代理（本地 HTTP 代理 + Range 缓存）。

Reactor 用法边界：**新页面用 Reactor，成熟 XAML 控件保留**。搜索结果页的 Reactor 重构已验收，禁止重写。

## 3. 构建（必须照抄，否则白忙）

```powershell
$env:TEMP="E:\temp"; $env:TMP="E:\temp"
cd E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2\src
D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false
```

- **只能整解构建**，单项目会 CS0246（StringNames）；
- C 盘只剩几百 MB，TEMP 必须指 E 盘；
- 构建三看：`EXIT=0` + `errors=0` + 日志尾**没有** `StackOverflow` / `Process is terminated`。只看第一条会被假绿骗。

Rust（需要时）：

```powershell
$env:RUSTUP_HOME="D:\rust\rustup"; $env:CARGO_HOME="D:\rust\cargo"
& "D:\rust\rustup\toolchains\stable-x86_64-pc-windows-msvc\bin\cargo.exe" build --release
```

不设 `RUSTUP_HOME` 会去 `%USERPROFILE%\.rustup` 找工具链（该目录存在但 toolchains 为空）→ rustup 静默下载 → C 盘满报 `os error 112`，表现为**日志不动、进程常驻、target 目录不生成**。

## 4. 部署与发布

**部署到已注册包**（松散注册，不需要证书）：

```powershell
# DLL 可以直接覆盖
Copy-Item ...\bin\BiliCopilot.UI.dll ...\deploy\Debug\ -Force
# resources.pri 不能覆盖（被映射占用）→ 先删再复制，否则 XAML 改动永远不生效
Copy-Item deploy\Debug\resources.pri E:\rife-lab\backup.pri
Remove-Item deploy\Debug\resources.pri -Force
Copy-Item bin\resources.pri deploy\Debug\resources.pri
Add-AppxPackage -Register "<layout>\AppxManifest.xml" -ForceUpdateFromAnyVersion
```

**发布**（Release 全链路）：

```powershell
pwsh -File tools\build-release.ps1          # 需 RUSTUP_HOME 环境
# 产出 dist/<sha12>/payload + manifest.json(status=ok)
pwsh -File tools\make-msix.ps1 -DistDir "dist\<sha12>" -NewVersion 2.3.0.0
```

坑：`make-msix -NewVersion` **只改打包布局副本**（`msix/layout`），不改 `payload/AppxManifest.xml`（那里永远是 csproj 的 1.1.1.0）。验证时注册 `msix/layout`，注册 payload 会装成 1.1.1.0。

**同源校验**：payload 内 `bilicopilot_native.dll` 必须与 `target\release` 那份 SHA256 一致。历史上曾因 `deploy` 里留着 12-07 的陈旧 DLL（`121856B/FEFE94B9`），整批 Rust 优化从未发货。

## 5. 现有验收钩子（都是环境变量，未设=零行为差异）

| 变量 | 作用 |
|---|---|
| `BILICOPILOT_OPEN_BV=<BV号>` | 启动后直接开播指定视频（合成点击点不进右键菜单，靠它绕开） |
| `BILICOPILOT_OPEN_STATS=1` | 开播 7 秒后自动切属性浮层 |
| `BILICOPILOT_HIDE_DANMAKU=1` | 强制关弹幕（A/B 对照用） |

**注意**：这些是临时验收开关，用完必须清掉（用户明确要求过应用默认不自动开播、不自动弹属性面板）。清用户级变量要用 `Remove-ItemProperty -Path 'HKCU:\Environment'`——PowerShell 7.5 起 `SetEnvironmentVariable($n,$null,'User')` 只置空不删除。

## 6. 当前进度

### 已完成并有证据（2026-12-13）

| 项 | 提交 | 证据 |
|---|---|---|
| 属性浮层「右键无界面」 | `4310e57` | 根因 `MaxHeight` 绑 `ActualHeight(0)`；截图含 4K/11133Kbps/qn=120/补帧 |
| Reactor 外壳整树订阅 | `f8c7e22` `daed339` | PopularShell 占渲染事件 95.1%→0% |
| 媒体缓存块 64 KiB | `67752b3` | alloc 6207→2124 KB/s（−66%），GC 堆峰值 235.7→79.7 MB，吞吐无退化 |
| 通知日志区分取消/超时 | `e3a3884` | HttpClient 超时也抛 TaskCanceledException，必须看 InnerException |
| 起始音量 0 回填 100 | `cb118db` | 真机日志确认原本存的就是 0 |
| 发布工程 | — | `dist/396de41f5896`，MSIX 290.4 MB，松散注册跑通 Release 2.2.0.0 |

### 已回退（不要重试）

- Win2D 画布暂停（`c152cd1`→`64957f1`）：按固定起点重测，开/关弹幕 alloc 与 gen0 几乎一致，无收益。
- LOH 泄漏假设：dump 显示 >100KB 对象仅 6.9 MB，堆增长就是前向缓存（2730×65560B）。
- 通知修复第一版：会把真超时静默成 Information。

### 外部阻塞（台账已逐条写明）

1. **签名 MSIX 安装**：证书 `B1F108E7…` 未在 `CurrentUser\Root`，装根证书属修改系统安全设置，**未经用户授权不得执行**。
2. **mpv 属性回调 55% 分配**：`DefaultComWrappers.CreateObject` 22% + `HandleObservePropertyChanged` 16.65% + COM 包装 7% + `OnDataNotify` 10%，全在 `Richasy.MpvKernel` 包内。**需用户授权**才能把 NuGet 依赖改为本地源码分支。
3. **RIFE 1080p 33.3ms**：实测 1088×1920 DML 推理 78.23ms ≈ 产品 79–83ms（滤镜 C++ 开销≈0）。四条路已否决：调参、拆块（线性无收益）、改 C++、换 lite（只快 7%）；FP16 自动转换在会话初始化即被 DML 拒。**只能靠模型侧原生 FP16 或更轻结构。**
4. **空降「真跳」**：四来源链路已通，今日视频无 OP/ED 片段。**不要凭记忆编番剧 BV 号**。
5. **互动弹幕真投票**：无公开视频内嵌提交接口。

## 7. 硬约束（用户明令，违反即返工）

- 不做自动画质/自动音质/ABR；CDN 自动恢复只管传输层，**不得静默降画质、不得删候选、不得阻断起播**。
- 不重写已验收的搜索结果页；不重复实现已交付功能。
- 不装证书、不改系统安全设置、不擅自推远端、不产生外部费用。
- 汇报只讲证据，不讲计划。**未验证的改动不许写成"已验证"。**

## 8. 性能测量纪律（今天被数据打脸三次换来的）

1. 固定采样起点：播放开始后**第 60 秒**起采 **20 秒**，用日志 `pos=` 对齐；
2. `alloc-rate` 与 `gen0` **成对读**——6 MB/s 配 0.15 gen0/s 这种组合说明采样时段错了；
3. `dotnet-counters` 的 `Gen N GC Count` 是**速率**不是累计；
4. 差异小于噪声就**不下结论**；
5. 定性内存问题用 `dotnet-dump` + `dumpheap -stat`，不要靠猜。

## 9. 建议的第一件事

把 `fix/media-player-stability` 分支里 3 个未进 master 的播放器稳定性提交看一遍（`git cherry` 已确认其余分支要么已合并、要么补丁等价），能干净合就合，冲突逐条判断，不 reset、不强推。