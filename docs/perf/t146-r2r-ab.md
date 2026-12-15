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

**安静窗口复核（verify-d，2026-12-15 11:1x；两组各 3 轮，另加一组 base 复测防顺序偏差；输出 `E:\temp\t146-base.json` / `t146-r2r.json` / `t146-base-rerun.json`）**

| 组 | 版本 | run1（冷）app/wall | run2（热） | run3（热） | 中位 appMs | 中位 wallMs | 中位 WS | 中位 Private |
|---|---|---|---|---|---|---|---|---|
| base（R2R off） | 2.4.2.1 | 4867 / 6125 | 4414 / 5527 | 4333 / 5312 | **4414** | 5527 | 479.0 | 535.8 |
| r2r（R2R on） | 2.4.2.2 | 3314 / 4039 | 2195 / 2815 | 2209 / 2749 | **2209** | 2815 | 372.4 | 585.8 |
| base 复测 | 2.4.2.3 | 4190 / 5288 | 4209 / 5120 | 3675 / 4540 | **4190** | 5120 | 371.1 | 561.2 |

按 t105 判据（中位差 > 两组极差里较大者）：
- **appMs：2205 > max(534, 1119)=1119 → 显著**（R2R 快 ~2.2 s，≈50%；用 base 复测 4190 算差 1981 仍 >1119，仍显著）。
- **wallMs：2712 > max(813, 1290)=1290 → 显著**（R2R 2.82 s vs 5.53 s；base 复测 5.12 s 算差 2305 仍显著）。
- wsMB：106.6 < 139.4 → **不显著**（复测后差 1.3，更不显著）。
- privateMB：首轮 50.0 > 32.7 但复测 24.6 < 34.3 → **不一致，判不显著**（R2R 倾向 +25~50 MB 私有内存，不能称显著）。

环境备注：全程有 `vmmemWSL` 吃 ~1.5–2 核（CPU 26–48%，起跑时 base 64% / r2r 40% / 复测 48%），不算绝对安静，
已用 base 复测抵消顺序偏差，两轮结论一致。两次 `Registration 0x80073D02` 走脚本的保留数据卸载+重注册兜底，正常。

**结论：R2R 显著更快、内存无显著差异、体积代价 +102.7 MB。据此 `build-release.ps1` 的 Release 发布默认启用 R2R**
（`-ReadyToRun` 默认 true；回退开关 `-NoReadyToRun` 或 `-ReadyToRun:$false`，manifest 的 `publishReadyToRun` 会写 False）。

首轮单样本数据（10:35–10:45，同机有别人 dotnet 构建、CPU 68%）仅作方向参考、不计入结论：
appMs 基线 8805/6679 ms，R2R 6935/2725 ms；wall 14992/10124 vs 9429/3348；WS 473.4/656.6 vs 388.2/653.1 MB。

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

## 5. 后续（t171 更新）

- 运行期 A/B 已由 verify-d 在安静窗口完成 3 轮复核：**显著**（见 §1）；`build-release.ps1` 默认启用 R2R，回退 `-NoReadyToRun`。
- CVE-2026-128145：SDK 11.0.101 / runtime 11.0.1 **存在且可下载**（`https://builds.dotnet.microsoft.com/dotnet/Sdk/11.0.101/dotnet-sdk-11.0.101-win-x64.zip`，338 MB，HTTP 200）；
  本机只有 SDK 11.0.100 / runtime 11.0.0，`D:\dotnet` 无 global.json 钉版本，csproj 无 `RuntimeFrameworkVersion`；
  发布是 self-contained（runtimeconfig 里 `Microsoft.NETCore.App 11.0.0` 随包带）→ 要修必须换 SDK 11.0.101 重出包（不是只装 runtime）。
- 整解构建验证被 master 的他人改动打断过（t163/t166 的构建阻塞已由他人修），依赖清理的验证以 restore+assets 对比为准；本轮改动无业务代码。
