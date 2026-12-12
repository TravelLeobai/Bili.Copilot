# 依赖安全与发布瘦身评估（t83）

- 日期：2026-12-12
- 结论摘要：
  1. **CVE-2026-128145 与本仓的 `System.Text.Json 9.0.1` 无关**——该漏洞影响范围是 `10.0.0–10.0.15` 与 `=11.0.0`，修复版是 `10.0.16` / `11.0.1`，9.x 不在其中。而且本仓**没有任何项目引用 `System.Text.Json` 包**，`src/Directory.Packages.props:104` 那条 `PackageVersion` 是死配置（无 `PackageReference`，且未开 `CentralPackageTransitivePinningEnabled`，不会约束传递依赖）。
  2. **真正暴露的是机器上的 .NET 11.0.0 运行时**（受影响的正是 `=11.0.0`），修法是装 11.0.1（SDK 11.0.1xx 或运行时 11.0.1）。这不是仓库内改包版本能解决的事。
  3. 发布瘦身有 **43.2 MB 可直接裁**（哈希已验证的重复 + 安装器残留），另有 ~40 MB 需先确认加载路径再裁。

## 一、System.Text.Json / CVE-2026-128145

### 1.1 影响面（权威口径）
- 微软公告 [dotnet/runtime#138900](https://github.com/dotnet/runtime/issues/138900) / [GHSA-jhxf-6qff-p2jg](https://github.com/dotnet/runtime/security/advisories/GHSA-jhxf-6qff-p2jg)：
  - `System.Text.Json` 受影响 `>= 10.0.0, <= 10.0.15` 与 `= 11.0.0`；修复 `10.0.16` / `11.0.1`。
  - 运行时同样受影响：`Microsoft.NETCore.App 10.0.0–10.0.15`、`= 11.0.0`。
- 性质：构造的嵌套 JSON/CBOR 触发算法复杂度爆炸 → CPU 打满（DoS，CVSS 7.5，仅可用性）。修复提交给 `CborReader` 加了 64 层深度上限。

### 1.2 本仓现状
| 项 | 实测 |
|---|---|
| 版本钉 | `src/Directory.Packages.props:104` `<PackageVersion Include="System.Text.Json" Version="9.0.1" />` |
| 谁在用它 | **没有任何 csproj 有 `PackageReference Include="System.Text.Json"`**（全仓 grep，排除 obj/dist） |
| 中央包管理 | `ManagePackageVersionsCentrally=true`（:3），**未开** `CentralPackageTransitivePinningEnabled` |
| 结论 | 这条 `PackageVersion` 不产生任何引用、也不约束传递依赖 → 改它在二进制上零效果 |

### 1.3 机器运行时（真正暴露面）
```
dotnet --list-sdks        → 9.0.320 / 10.0.403 / 11.0.100
dotnet --list-runtimes    → Microsoft.NETCore.App 9.0.22 / 10.0.14 / 11.0.0
                            WindowsDesktop.App 9.0.22 / 10.0.14 / 11.0.0
```
- 应用目标框架是 `net11.0` → `System.Text.Json` 来自共享框架，版本跟随运行时：**11.0.0 = 受影响版本**。
- 顺带：10.0.14 也在受影响区间（10.0.0–10.0.15），如果其它工具跑 net10.0 同样中招。

### 1.4 该做什么（按优先级）
1. **装 .NET 11.0.1 运行时 / SDK 11.0.1xx**（system-level 变更，本任务不擅自安装）；装完 `dotnet --list-runtimes` 应显示 `11.0.1`。
2. 若发布是 **self-contained**：必须重新 publish，机器级运行时升级不会替换自包含产物里嵌的运行时（公告原文）。
3. 仓库内可以做、但只是卫生问题的：删掉 `Directory.Packages.props:104` 那条死配置，或改成 `11.0.1` 并加注释说明「本仓不直接引用 STJ，版本随共享框架」。**两者都不改变二进制行为**。
4. 不建议按任务原文「升到 11.x」理解成 11.0.0——那正好是漏洞版本。

### 1.5 未做
- 未跑「全解决方案构建 0/0 + 七套测试」：本次没有需要构建的代码改动（见 1.2），跑一遍只能证明「没改也不会坏」，且本机当时在构建风暴里（MSBuild×6、dotnet build×3、CPU 99%）。这一项应由真正改代码的任务承担。

## 二、发布瘦身评估（基于 `dist/fc31d2f57a67/payload`）

顶层构成：`Assets 300.3 MB`、`vapoursynth 128.8 MB`、`FluentIcons.WinUI 4.9 MB`，其余可忽略。

### 2.1 可直接裁（已验证）
| 项 | 体积 | 依据 |
|---|---|---|
| `vapoursynth\wheel\vapoursynth-82-cp312-abi3-win_amd64.whl` | **22.6 MB** | 安装器产物；运行时用的是已解包的 `vapoursynth\Lib\site-packages` + 便携 python，wheel 不参与运行 |
| `vapoursynth\Lib\site-packages\vapoursynth\plugins\models\**` | **20.6 MB** | 与 `...\vapoursynth\models\**` **逐字节相同**（`flownet.bin` SHA256 一致，两份各 20.6 MB）→ 保留一份即可 |
| 小计 | **43.2 MB** | |

### 2.2 需先确认加载路径再裁（潜在 ~40 MB）
| 项 | 体积 | 待确认 |
|---|---|---|
| 根 `onnxruntime.dll`（22.02 MB） vs `Assets\libmpv\x64\onnxruntime.dll`（16.53 MB） | 22.0 MB | 两者**不是同一个版本**（哈希不同）。`vf_rife` 在 libmpv 里，按 Windows 加载顺序大概率用 libmpv 目录那份；根目录这份可能是 NuGet 发布残留。要裁需先确认没有别的组件从根目录加载。 |
| 根 `DirectML.dll`（17.83 MB） vs `Assets\libmpv\x64\DirectML.dll`（17.67 MB） | 17.8 MB | 同上，版本不同。DirectML 是 `onnxruntime` 的 provider，跟着谁加载就裁另一份。 |
| `*.pdb`（BiliCopilot.UI.pdb 3.67 MB 等） | 3.7 MB | Release 包可去；但崩溃栈可读性会下降，建议保留或单独发符号包。 |

### 2.3 不建议动
- `Assets\ffmpeg\x64\ffmpeg.exe` 103.2 MB：下载/转码必需。
- `Assets\libmpv\x64\libmpv-2.dll` 76.1 MB：播放核心，且本仓用的是带 `vf_rife` 的 fork。
- `Assets\libmpv\x64\models\rife.onnx` 21.7 MB + `rife_lite.onnx` 10.0 MB：原生补帧的 Quality/Lite 两档，属用户可选功能，不能只留一份。
- `Assets\bbdown\x64\BBDown.exe` 20.5 MB：下载链路依赖。
- `Microsoft.Windows.SDK.NET.dll` 25.0 MB / `System.Private.CoreLib.dll` 17.4 MB：运行时必需。

### 2.4 建议落地顺序
1. 先删 wheel（22.6 MB，风险最低）；
2. 再去重 `plugins\models`（20.6 MB，先确认 `vs-rife` 插件确实按 `vapoursynth\models` 找模型，而不是按插件目录）；
3. 最后处理两份 onnxruntime/DirectML：用 Process Monitor 或直接改 `PATH`/DLL 搜索顺序做一次「删掉根目录那份还能不能补帧」的实验，再决定（~40 MB）。

## 三、边界
- 本次未改任何源码；未安装运行时/SDK；未重新 publish。
- 数字均来自实测（`Get-FileHash`、`Get-ChildItem Length`、`dotnet --list-*`），未估算。
