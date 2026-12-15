# t146 · 路线 I：ReadyToRun 真 A/B + 依赖治理续 + 发布流程 + NativeAOT 可行性

日期：2026-12-15。基线：`bili-copilot-v2` @ `635605420112f72a0403c3d754ea4765358d2eba`（master，A/B 固定此 SHA）。
SDK 11.0.100 / runtime 11.0.0，`TEMP/TMP=E:\temp`。**不改业务代码**：本笔只动 `tools/`、`src/Directory.Packages.props` 与本文。

## 1. ReadyToRun A/B（同一 SHA，只翻 PublishReadyToRun 一个开关）

构建设置（`tools/build-release.ps1`，worktree 复用，cargo 不在变量内）：

| | 基线（R2R off） | R2R on |
|---|---|---|
| 命令 | `build-release.ps1 -SourceRef 635605420112…` | 同上 + `-ReadyToRun -DistRoot E:\temp\t146-r2r` |
| 输出 | `dist/635605420112` | `E:\temp\t146-r2r\635605420112` |
| payload | **1015 文件 / 660,433,060 B（629.8 MB）** | **1015 文件 / 768,141,180 B（732.6 MB）** |
| 差 | | **+107,708,120 B（+102.7 MB，+16.3%）** |
| 原生 dll | 251392 B / `0DB7BBE06DC6` | 同（`0DB7BBE06DC6`，控制变量） |
| manifest `publishReadyToRun` | False | True |
| `builtAt`（UTC） | 2026-12-15T00:39:24Z | 2026-12-15T02:36:45Z |
| 构建日志 | sln 0 错误 | sln 0 错误 |

包体积（同一 payload 走 make-msix）：见 §3——MSIX 侧基线为 2.5.0.0；R2R 的 MSIX 未打（上一轮 t121 在同一 SHA 785149202f8c 上量过：MSIX 305.3 MB → 340.3 MB，+35.0 MB / +11.5%，164 个程序集被 crossgen2 改写）。

### 运行期（`tools/r2r-ab-measure.ps1`，Release 构建自带的 StartupTrace）

方法：payload 先 robocopy /MIR 到 `src\_build\deploy\ab-<label>`，把 Identity 版本 +1 后 `Add-AppxPackage -Register`（同一包族 `Richasy.BiliCopilot.Dev`），
清 `startup-ok.txt` → `Start-Process shell:AppsFolder\…!App` → 50 ms 轮询 `startup-ok.txt`（StartupTrace.MarkReady：窗口已可交互/首帧激活后写）。
`wallMs` = Start-Process→检测到 marker；`appMs` = 日志里同一 pid 的 `OnLaunched:enter` → `STARTUP-OK`（不含进程启动/激活前段）；
`wsMB`/`privateMB` = marker 后再等 6 s 的 `Get-Process` 读数。

**两个变体都是首次启动失败（注册后首次激活偶发失败，仓库既有已知现象），第 2、3 次才出 marker。**

| 变体 | 第 2 次（注册后首启成功=冷） | 第 3 次（热） |
|---|---|---|
| 基线 appMs | 8805 ms | 6679 ms（日志求得；脚本当次记的 31548 是取错行，已修） |
| 基线 wallMs | 14992 ms | 10124 ms |
| 基线 WS / Private | 473.4 / 500.1 MB | 656.6 / 568.4 MB |
| R2R appMs | 6935 ms | 2725 ms |
| R2R wallMs | 9429 ms | 3348 ms |
| R2R WS / Private | 388.2 / 575.2 MB | 653.1 / 571.9 MB |

**判读（很重要）**：方向是 R2R 更快（冷 appMs −1870 ms / −21%；热 appMs −3954 ms / −59%；wall 同向），
但**每格只有 1 个样本**，且量测时同机有其他 agent 的 dotnet 构建（`dotnet/MSBuild` 进程 3 个、CPU 负载 68%）、
两条变体的 WS 在一个变体内就差了 183 MB（473→656），**不能下「显著」结论**。按 t105 定的判据
（两组各 3 轮，中位数之差 > 较大极差）这组数据不够；要结案需在安静机器上各跑 ≥3 轮。

量测脚本已留在 `tools/r2r-ab-measure.ps1`，直接可复跑：
`pwsh -File tools\r2r-ab-measure.ps1 -PayloadDir <payload> -Label r2r -Runs 3 -OutFile E:\temp\t146-r2r.json`。

## 2. 依赖治理续

- 上一轮（t125 三笔）已：恢复 NU1903（改 `WarningsNotAsErrors`：NU1900-1905 可见不当错误）、拆 40 项整行 NoWarn 为 4 项带理由、
  加 `-p:BiliStrictAnalysis=true` 严格分析开关、清 7 个旧兼容 PackageVersion、CommunityToolkit.Mvvm 8.2.2→8.4.0 + 468 处 `[ObservableProperty]` 字段→partial 属性（MVVMTK0045 940→0）。
- 本轮：**再清 51 条未被任何 PackageReference 引用的 PackageVersion**（`src/Directory.Packages.props`）。
  口径：csproj + `Directory.Packages.props` 里的 `PackageReference` + `src/*.props|targets` 全扫；CPM 未开 `CentralPackageTransitivePinningEnabled`。
  验证：`dotnet restore src\Bili.Copilot.sln` EXIT=0；16 个 `project.assets.json` 的 `libraries` 前后**逐文件 0 差异**（解析图不变）。
- 严格分析构建现状（t125 改后实测，Release|x64）：CS1591 1404 / IDE0005 332 / MVVMTK0046 102 / REACTOR_DIALOG_001 28 /
  REACTOR_THEME_004 12 / REACTOR_THEME_001 2 / NU1507 18。`CS1591/IDE0005` 仍在 NoWarn（理由写在 csproj），`REACTOR_*` 已改为可见不拦。
- CVE-2026-128145（SDK 11.0.100 / runtime 11.0.0）：本机 `dotnet --list-sdks` 只有 9.0.320/10.0.403/11.0.100，runtime 11.0.0；**升 11.0.1 需要装新 SDK**，
  本轮未装（无安装包、且会牵动整机工具链），csproj 未钉 `RuntimeFrameworkVersion`（随 SDK 走），WindowsAppSDK 2.6.5 在 `Directory.Packages.props`。阻塞：缺 11.0.1 安装包。

## 3. 完整发布流程

- `build-release.ps1` 修一处假阳性：6g 的「payload vs 主检出 `target\release` 尺寸比对」现在只在
  **主检出 HEAD == 本次构建 SHA 且 `src/Native` 干净**时生效；否则跳过并告警（t146 实测：主检出带别人未提交的
  `jump_time.rs`，254976 B vs worktree 按 6356054 编出 251392 B，此前会被误报「陈旧件」）。
  仍保留的硬断言：payload 的 `bilicopilot_native.dll` == 本次构建产物（同哈希）。
- 基线候选打包：`make-msix.ps1 -DistDir dist\635605420112 -NewVersion 2.5.0.0`（见 `dist\635605420112\msix\`），后续 `make-appinstaller.ps1` / `install-msix.ps1 -PreflightOnly` 预检（本轮实测结果见 `dist\635605420112\msix\msix-report.json`）。
- 装/注册脚本：`install-msix.ps1 -PreflightOnly`、`tools/register-app.ps1`、`tools/run-app.ps1`、`tools/r2r-ab-measure.ps1`。

## 4. NativeAOT 可行性（结论先：**工具链在，本机可编**）

- 评审说的「本机无 MSVC C++ build tools」**不成立**：`vswhere` 报 `Visual Studio 生成工具 2022` @ `E:\VSBuildTools`（isComplete）；
  `E:\VSBuildTools\VC\Tools\MSVC\14.44.35207\bin\Hostx64\x64\{cl.exe,link.exe}` 存在。
- NuGet 缓存有 `microsoft.dotnet.ilcompiler 11.0.0` + `runtime.win-{x64,x86,arm64}.microsoft.dotnet.ilcompiler`。
- 实证：`dotnet publish src\Desktop\BiliCopilot.Visor\BiliCopilot.Visor.csproj -c Release -r win-x64`（该工程 `<PublishAot>true</PublishAot>`）
  **EXIT=0，输出 `Generating native code`**，43 s，产出 `BiliCopilot.Visor.exe` 3.24 MB（publish 目录 18.34 MB 含 15 MB pdb）。
- 主 UI 工程（BiliCopilot.UI）现在 **没有** `PublishAot`（csproj 注释明确：AOT 会推出 PublishTrimmed/SelfContained 并写 23 条裁剪开关；
  本轮不试）。WinUI3/Reactor/CsWinRT + 大量反射型依赖（BiliKernel/ONNX/Grpc）让 UI 进程 AOT 属于大工程，不是本轮范围。
- 结论：**NativeAOT 在本机可编（Visor 已验证）；UI 主进程 AOT 未评估完成（可行性另立项）**。R2R 仍是当前 UI 进程的现实收益路径。

## 5. 没做完 / 阻塞

- 运行期 A/B 样本不足（见 §1 判读）；安静机器上重跑 3 轮即可结案（脚本现成）。
- CVE-2026-128145 的 SDK/runtime 11.0.1 升级未做（缺安装包）。
- 整解构建验证被 master 的他人改动打断多次（08:43 t163 的 SYSLIB1017、10:03 t166 的 SkipPromptOverlay 都在提交后被他人修复/推进），
  依赖清理的验证以 restore+assets 对比为准；本轮改动无业务代码。
