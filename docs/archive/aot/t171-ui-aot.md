> **冻结归档（2026-12-15，t195）**：NativeAOT 不转正、保持 opt-in；本文件是 AOT 实验/取证文档，已归档不再更新。现行发布默认走 R2R（`tools/build-release.ps1` 的 `-ReadyToRun` 默认 true，回退 `-NoReadyToRun`）。归档说明见 `docs/archive/aot/README.md`。

# t171 · UI 主工程 NativeAOT 可行性试验（隔离 worktree，不动默认构建）

日期：2026-12-15。基线：`e17b370`（master）。SDK 11.0.100，`TEMP/TMP=E:\temp`。
工作树：`E:\build-temp-dsh\wt-t171-aot`（`git worktree add --detach` @ e17b370，资产已 sync；**主树与默认构建未动**）。

## 结论（先说）

**编译链路能打通，但需要先改 5 处业务代码（partial）+ 处理 13 条 trim/AOT 警告，且没验证过能不能跑。**
- 直接 `-p:PublishAot=true` 命令行走不通（见 §1）
- 在 worktree 的 csproj 里写 `<PublishAot>true</PublishAot>` → publish 175 s，EXIT=1，**6 个错误**：5×`CsWinRT1028` + 1×`IL2026`（§2）
- 把 5 个类改成 `partial` + 临时关 `TreatWarningsAsErrors` → **publish EXIT=0，455 s**，剩下 13 条 IL 警告（§3）
- 产物：无 coreclr/hostfxr，`BiliCopilot.UI.exe` **117.4 MB**（原生），pdb 575.6 MB；去 pdb 后 602 文件 / 612.7 MB
- **未运行、未打包**：输出目录没有 `AppxManifest.xml`，没经过 `make-msix`，没起过应用。

## 1. 命令行 `-p:PublishAot=true` 不行：全局属性会传染

```
dotnet publish Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Release -p:Platform=x64 -r win-x64 -p:PublishAot=true
→ 5 s 即失败：
  Microsoft.NET.Sdk.FrameworkReferenceResolution.targets(121,5): error NETSDK1207: 目标框架不支持提前编译。
  [E:\build-temp-dsh\wt-t171-aot\src\Desktop\BiliCopilot.UI.ResourceGenerator\...]
```
原因：`-p:` 是全局属性，会传给 `BiliCopilot.UI.ResourceGenerator` 等 netstandard/net11 类库，那些 TFM 不支持 AOT。
csproj 注释里原本就写着「不要在命令行传 `-p:PublishAot=true`」，这次实测印证。

## 2. 写进 worktree 的 csproj → EXIT=1：6 个错误

在 `wt-t171-aot\src\Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj` 的 `<Nullable>` 后插入
`<PublishAot>true</PublishAot>`（只在 worktree），再 publish（`-r win-x64`）→ **175 s，EXIT=1**：

| 代码 | 数量 | 文件 |
|---|---|---|
| `CsWinRT1028`（error）| 5 | `Controls\Danmaku\CommandDanmakuCard.cs:29`、`Controls\Danmaku\CommandDanmakuPanel.cs:18`、`Controls\Dialogs\ImageLightboxDialog.cs:31`、`Reactor\SearchResultsHost.cs:35`、`Services\Notifications\VideoMomentBackgroundTask.cs:31` |
| `IL2026`（error）| 1 | `Services\PlayerLifecycle.cs:76`（`StackFrame.GetMethod()` 带 RequiresUnreferencedCode） |

`CsWinRT1028` = 实现 WinRT 接口的类型没标 `partial`，CsWinRT 的 AOT 源码生成无法附加 WinRT 编组（见 CsWinRT
aot-trimming 文档：建议设 `CsWinRTAotWarningLevel` 2 过一遍并标 partial）。这两个是「要改业务代码」的阻塞点，
而且仓库默认 `TreatWarningsAsErrors=true`，它们直接是 error。

## 3. worktree 里补 5 处 partial + 关 TreatWarningsAsErrors → publish EXIT=0

改动只在 worktree（未提交）：5 个类前置 `partial`；`wt/src/Directory.Build.props` 的
`TreatWarningsAsErrors` 改 false（**试验口径**，生产要一条条处理）。

`dotnet publish Desktop\BiliCopilot.UI\BiliCopilot.UI.csproj -c Release -p:Platform=x64 -r win-x64 …` → **EXIT=0，455 s**。

警告（全量，未当错误）：
- `IL2026` 4、`IL2072` 4、`IL2067` 3、`IL3050` 3、`IL2075` 1（共 15 条 trim/AOT 警告；ILC 里有若干
  `will always throw because: Missing method …` 的 WinUI XamlTypeInfo 条目）
- 既有：`REACTOR_DIALOG_001` 14、`WMC1510` 10、`REACTOR_THEME_004` 8、`REACTOR_THEME_001` 1

## 4. 体积对比（同 SHA，粗口径）

| 产物 | 文件数 | 大小 |
|---|---|---|
| 基线 payload（build-release，R2R off） | 1015 | 660,433,060 B / 629.8 MB |
| R2R payload（build-release，-ReadyToRun） | 1015 | 768,141,180 B / 732.6 MB |
| **UI AOT publish（去 pdb）** | 602 | 612,727,000 B 左右 / 612.7 MB |
| └ `BiliCopilot.UI.exe`（原生） | 1 | 117.4 MB |
| └ `BiliCopilot.UI.pdb`（AOT 符号） | 1 | 575.6 MB（发布时必须排除） |

口径提醒：AOT publish 输出里含 build-release 本来会排掉的 `vapoursynth\wheel\*.whl`（22.6 MB）和 XML 文档、
也没有走垃圾清理，直接比是偏大的。**粗比约 −7% vs 基线**（同口径未收口；AOT 的 pdb 不能带）。

## 5. 阻塞点清单（要真做 AOT 的代价）

1. 5 个 WinRT 实现类标 `partial`（`CsWinRT1028`）——**业务代码改动**，本轮范围外。
2. `PlayerLifecycle.cs:76` 的 `StackFrame.GetMethod()`（IL2026）——要改写法或 `[UnconditionalSuppressMessage]` 带理由。
3. 13 条 IL2xxx/IL3xxx 警告 + ILC 的 `Missing method`（WinUI XamlTypeInfo / Humanizer 反射等）——逐条评估或抑制。
4. AOT 产物没有 `AppxManifest.xml`，要另走打包与启动验证；WinUI3 + Reactor + XamlTypeInfo 的反射在 AOT 下能否正常跑**未验证**。
5. `TreatWarningsAsErrors=true` 下必须先清到 0 警告才可能过；本轮是用关 warnings-as-errors 探的可行性。

**本轮不改业务代码**：以上 1-3 只记录，不修。

## 6. CVE-2026-128145 → SDK / runtime 11.0.1 评估

调查结果（2026-12-15，本机）：

| 项 | 现状 |
|---|---|
| 本机 SDK | `D:\dotnet\sdk` = 9.0.320 / 10.0.403 / **11.0.100**（就是含 CVE 的 11.0.100） |
| 本机 runtime | `shared\Microsoft.NETCore.App` = 9.0.22 / 10.0.14 / **11.0.0** |
| 11.0.101 是否存在 | 是：release metadata `11.0.1`（2026-12-08），SDK **11.0.101**；zip URL 可达 HTTP 200 / 337,986,752 B（338 MB） |
| 版本钉死 | 仓库**无 global.json**；UI csproj 无 `RuntimeFrameworkVersion` → 用的是 SDK 默认 runtime 11.0.0 |
| 发布形态 | **self-contained**：`payload\BiliCopilot.UI.runtimeconfig.json` 的 `includedFrameworks` 写死 `Microsoft.NETCore.App 11.0.0` → **runtime 11.0.0 是随包带出去的** |

结论：**只装 11.0.1 runtime 修不了发布物**——包是 self-contained，必须换 **SDK 11.0.101**（它带 runtime 11.0.1 的 runtime pack）重跑 build-release、重出 MSIX 候选。
安装路径两条：
1. 并行装到独立目录（如 `E:\tools\dotnet-11.0.101`，释放 zip），build-release 用 `-DotnetPath` 指过去——**不影响同机其他 agent**（推荐）；
2. 覆盖/并行进 `D:\dotnet`（SDK 选择是「最新 feature band 优先」，11.0.101 会接管所有构建）——影响面大，需 captain 统筹。
`RuntimeFrameworkVersion` 不是必需：换成 SDK 11.0.101 即默认 11.0.1；只有在「用 11.0.100 SDK 但指定 11.0.1 runtime pack」时才需要它（且要相应 runtime pack 在 NuGet 缓存里，目前 `microsoft.netcore.app.runtime.win-x64` 缓存只有 9.0.22/9.0.23/10.0.15/11.0.0）。
本轮未下载/未安装（338 MB 下载 + 换工具链影响其他 agent，留给 captain 决定）。

## 7. t172：装 SDK 11.0.101 到独立目录 + 用 -DotnetPath 重发布（已做，2026-12-15 11:2x–11:5x）

- 下载 `dotnet-sdk-11.0.101-win-x64.zip`（337,986,752 B）→ 解压到 **`D:\dotnet-11.0.101`**（5494 项，91 s）。
  **`D:\dotnet` 未动**。`D:\dotnet-11.0.101\dotnet.exe --list-sdks` = `11.0.101`；runtime = 11.0.1（NETCore/WindowsDesktop/AspNetCore）。
- 发布：`pwsh -File tools\build-release.ps1 -SourceRef 2f67bf3 -DotnetPath 'D:\dotnet-11.0.101\dotnet.exe'`
  → `dist\2f67bf3a5e0e`，sln **0 错误**（3 分 05 秒），payload **1015 文件 / 768,461,345 B（732.9 MB）**，
  manifest `dotnetSdk=11.0.101`、`publishReadyToRun=True`、原生 dll 254976 B / `5F4D00DA8B4E`（本次构建，主检出已比对）。
- **runtimeconfig 验证**：`dist\635605420112\payload\BiliCopilot.UI.runtimeconfig.json` → `Microsoft.NETCore.App 11.0.0`；
  `dist\2f67bf3a5e0e\payload\...` → **`Microsoft.NETCore.App 11.0.1`**（System.Private.CoreLib.dll 里也能搜到 `11.0.1`）。
  → CVE-2026-128145 对应的是 runtime 11.0.0，self-contained 包里随包的 runtime 已是 11.0.1，**该 CVE 在发布物上消除**。
- 包大小变化（同一 SHA 2f67bf3 系）：
  - vs 旧 SDK 11.0.100 **R2R off** 的 `dist\635605420112`（629.8 MB）：+108,028,285 B（+103.0 MB，几乎全是 R2R 的代价，t146 已量 +102.7 MB）。
  - vs SDK 11.0.100 **R2R on** 的 `E:\temp\t146-r2r\635605420112`（732.6 MB）：**+320,165 B（+0.3 MB）** —— SDK 11.0.101 本身几乎不改变体积。
  - MSIX 2.6.0.0：**1019 项 / 358,091,881 B（341.5 MB）/ SHA256 `63800cc582e4…`**，allPresent=True；
    对比上一版 MSIX 2.5.0.0（R2R off，SDK 11.0.100，`dist\635605420112`）：1019 项 / 320,523,528 B（305.7 MB）→ **+37,568,353 B（+35.8 MB）**（R2R 代价）。
- 未做：`D:\dotnet` 未升（其他 agent 仍用 11.0.100）；下一次正式发布要用 `-DotnetPath D:\dotnet-11.0.101\dotnet.exe` 才会带上 11.0.1。
