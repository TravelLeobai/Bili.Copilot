# payload 必需文件清单与三层断言（t101）

> 口径：`bilicopilot_native.dll` 这类「cargo 产物、不是工程项」的文件，publish/appxrecipe 都不会带；
> 缺了不会报错，只会在装机后**静默失效**（Rust 区间加速退化成纯托管、RIFE 没有模型、没有 ffmpeg）。
> 所以清单不是文档摆设，而是发布链路上的三道 fail-closed 检查。

## 一、清单（单一事实源：`tools/build-release.ps1` 的 `$requiredFiles` / `$requiredDirs`）

### A. 必带文件（25 项，缺一即构建失败）

| group | 路径 | 为什么必须在包里 |
|---|---|---|
| app | `BiliCopilot.UI.exe` | 主程序（Windows.FullTrustApplication） |
| app | `BiliCopilot.UI.dll` | 业务程序集 |
| app | `BiliCopilot.UI.deps.json` | 依赖图 |
| app | `BiliCopilot.UI.runtimeconfig.json` | 运行时配置（含 runtime-async 开关） |
| package | `AppxManifest.xml` | MakeAppx 必需；publish 不输出，从 build bin 补 |
| package | `resources.pri` | MRT 资源索引 |
| package | `Reactor.pri` | Reactor 控件资源索引 |
| runtime | `coreclr.dll` | 自包含 .NET 运行时 |
| runtime | `hostfxr.dll` | host 解析 |
| runtime | `hostpolicy.dll` | host 策略 |
| runtime | `System.Private.CoreLib.dll` | BCL |
| winsdk | `Microsoft.Windows.ApplicationModel.Background.UniversalBGTask.dll` | WindowsAppSDKBackgroundTask=true 的 COM 适配器 |
| **native** | **`bilicopilot_native.dll`** | **Rust cdylib（`tools/build-native.ps1` 产物，非工程项）—— 缺了 Rust 区间加速静默失效** |
| player | `Assets/libmpv/x64/libmpv-2.dll` | RIFE 定制版 libmpv（vf_rife） |
| player | `Assets/libmpv/x64/onnxruntime.dll` | libmpv 内置 ONNX 运行时 |
| player | `Assets/libmpv/x64/DirectML.dll` | RIFE DirectML EP |
| player | `Assets/libmpv/x64/models/rife.onnx` | RIFE 模型（csproj 的 None glob 不递归子目录，脚本补收） |
| player | `Assets/libmpv/x64/models/rife_lite.onnx` | RIFE 轻量模型 |
| player | `Assets/libmpv/x64/libwhisper.dll` | 字幕/语音模型后端 |
| player | `Assets/basic-mpv.conf` | mpv 基础配置 |
| ai | `onnxruntime.dll` | Richasy.WinUIKernel.AI contentFiles 资产（根目录） |
| ai | `DirectML.dll` | AI 推理 DirectML EP（根目录） |
| tools | `Assets/ffmpeg/x64/ffmpeg.exe` | 转码/截图 |
| tools | `Assets/bbdown/x64/BBDown.exe` | 下载后端 |
| tools | `Assets/visor/x64/BiliCopilot.Visor.exe` | 独立 AOT 进程（`AppViewModel.StartVisorService` 要启动它） |

### B. 必带目录（按数量下限，缺一即失败；`optional` 的只警告）

| 目录 | 模式 | 下限 | 说明 |
|---|---|---|---|
| `Assets/Anime4K` | `*.glsl` | 30 | Anime4K 着色器（超分/降噪） |
| `Assets/ArtCNN` | `*.glsl` | 8 | ArtCNN 着色器 |
| `Assets/nnedi3` | `*.glsl` | 10 | nnedi3 着色器 |
| `Assets/igv` | `*.glsl` | 7 | FSRCNNX / SSim 着色器 |
| `Assets/Ravu` | `*.hook` | 6 | RAVU 着色器 hook |
| `Assets/Logo` | `*.png` | 45 | 清单视觉资产（build/publish 都不输出） |
| `Assets/WebPlayer` | `*` | 2 | Web 播放页 + shaka |
| `vapoursynth` | `*` | 1 | 帧插值便携运行时（`tools/fetch-vapoursynth.ps1` 可选资产，`optional = true`） |

## 二、三层断言（任何一层失败都不产出可安装候选）

| 层 | 脚本 | 检查对象 | 失败行为 |
|---|---|---|---|
| L1 payload 归集 | `tools/build-release.ps1` §7 | payload 目录：25 个文件逐个 `Test-Path` + 8 个目录数量下限 + `libmpv-2.dll` 里的 `vf_rife` 标记 | `throw` → 写 FAILED.txt，不产出可打包候选 |
| L2 payload 指纹一致性 | `tools/build-release.ps1`（t101 新增） | payload 里的 `bilicopilot_native.dll` 的 SHA256 == `build-native.ps1` 落盘的 `native-build.json.dllSha256` | `throw`（防「编了一份、装进包的是另一份」） |
| L3 MSIX 包内条目 | `tools/make-msix.ps1` §8 | 直接读 `.msix` 的 zip 条目：硬底线 ∪ `manifest.json.requiredInventory` 全部文件 + 目录前缀数量 | `throw "MSIX 缺以下必备条目…"`，`.msix` 不落地 |

L3 的清单来源是 `manifest.json.requiredInventory`（即 L1 同一份清单），不再各写一份：
两边各维护一份，改了一边忘另一边就会出现「build-release 认为必带、make-msix 不检查」的缝。
硬底线（`$requiredEntriesBase`）保留，防止 manifest 缺字段时把检查悄悄放宽。

### 负例验证（t64 已做，t101 复述口径）

抽掉 payload 里的 `bilicopilot_native.dll` → `makeappx pack` 照样成功（它只打包目录），
但 L3 的 zip 条目断言 `throw`，`make-msix.ps1` exit 1。这就是「装机后缺 dll 静默失效」的拦截点。

## 三、工具链身份（t101 新增，替代两处各自探测）

`tools/build-native.ps1` 构建成功后写 `src/Native/BiliCopilot.Native/target/native-build.json`：

```json
{
  "schemaVersion": 1,
  "configuration": "Release",
  "cargoProfile": "release",
  "cargoPath": "<cargo.exe 绝对路径>",
  "cargoSource": "$env:CARGO | $env:CARGO_HOME | rustup 默认位置 | PATH (where.exe) | -CargoPath",
  "cargoVersion": "cargo 1.100.1 (...)",
  "rustcPath": "<rustc.exe>",
  "rustcVersion": "rustc 1.100.1 (...)",
  "targetTriple": "x86_64-pc-windows-msvc",
  "rustupHome": "<RUSTUP_HOME 或 null>",
  "rustupHomeSource": "-RustupHome | $env:RUSTUP_HOME | 用户级环境变量 | 机器级环境变量 | rustup 默认位置",
  "cargoHome": "<CARGO_HOME 或 null>",
  "dll": "<target/release/bilicopilot_native.dll>",
  "dllBytes": 0,
  "dllSha256": "<sha256>",
  "copiedTo": ["...\\src\\_build\\x64\\Debug\\BiliCopilot.UI\\bin", "...\\Release\\..."],
  "builtAt": "2026-12-12T15:10:00Z"
}
```

`tools/build-release.ps1` 只读这份文件写 `manifest.json.toolchain`，不再自己探测 cargo/rustc ——
两处探测正是「一边改了另一边没改」的来源（旧版 build-release 还额外硬编码了 `D:\rust\rustup`）。

## 四、仍然存在的开发机特征（本轮未动，留待授权）

- `tools/build-release.ps1` 的 `-DotnetPath` 默认值仍是 `D:\dotnet\dotnet.exe`。
  同属「写死盘符」这一类，但改它要顺带定义「探测到的 dotnet 必须有 SDK」的判据
  （本机 `C:\Program Files\dotnet` 只有 runtime、没有 SDK），超出 t101 的三条范围，
  单独立项再改，避免顺手把发布管线改坏。

## 五、复现命令

```powershell
# 干净目录里从零编原生层（目标 bin 不存在也会自己建；工具链身份落盘）
pwsh -NoProfile -File tools\build-native.ps1 -Configuration Release -RustupHome <rustup 根>

# 全链路：worktree 快照 → 原生层 → sln 构建 → publish → 归集 → L1/L2 断言 → manifest.json
pwsh -NoProfile -File tools\build-release.ps1 -SourceRef <sha> -RustupHome <rustup 根>

# 打包并对 .msix 做 L3 断言（脚本内 throw，失败不落地）
pwsh -NoProfile -File tools\make-msix.ps1 -DistDir dist\<sha12>
```
