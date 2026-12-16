> **冻结归档（2026-12-15，t195）**：NativeAOT 不转正、保持 opt-in；本文件是 AOT 实验/取证文档，已归档不再更新。现行发布默认走 R2R（`tools/build-release.ps1` 的 `-ReadyToRun` 默认 true，回退 `-NoReadyToRun`）。归档说明见 `docs/archive/aot/README.md`。

# t177 · NativeAOT publish 产物 → 可注册包 → 启动进主界面（端到端）

日期：2026-12-15 14:2x–14:3x。素材：`D:\build-temp-dsh\wt-t176a` 的 AOT publish 输出（t174/t176，`PublishAot` 只在 worktree 内开，
仓库默认 csproj **未改**）。主树 HEAD `acac15f`（t176）。

## 结论（先说）

**能。AOT publish 产物打成 loose 包、独立身份 `Richasy.BiliCopilot.AOT` 注册、启动后能进主界面（主壳 + 推荐列表）。**
需要手工补两样东西（AOT publish 不带）：`AppxManifest.xml`（从普通 payload 取）和 `Assets/Logo/*`（50 个 MRT 图标）。
`resources.pri` / `Reactor.pri` / `Reactor/Hosting/ReactorApplication.xbf` **在**（没撞上 WindowsAppSDK#6394 的缺 pri/xbf 症状）。

## 1. AOT publish 输出长什么样

`D:\build-temp-dsh\wt-t176a\src\Desktop\BiliCopilot.UI\bin\Release\net11.0-windows10.0.22621.0\win-x64\publish\`

| 项 | 值 |
|---|---|
| 文件数 / 大小 | 605 文件 / 1,188.4 MB（含 `BiliCopilot.UI.pdb` **575.6 MB**） |
| 主程序 | `BiliCopilot.UI.exe` **117.4 MB**（原生，无 `coreclr.dll`/`hostfxr.dll`/`BiliCopilot.UI.dll`） |
| 有 | `resources.pri` 1.1 MB、`Reactor.pri`、`Reactor/Hosting/ReactorApplication.xbf`、`Assets/`（除 Logo）、`vapoursynth`、`onnxruntime.dll`、`DirectML.dll`、`Microsoft.WindowsAppRuntime.Bootstrap.dll` 等 |
| 缺（对比普通 payload 1015 文件） | **`AppxManifest.xml`**、**`Assets/Logo/*`（50 个 MRT 图标）**、所有托管 dll（被 AOT 进 exe）、`*.xml` 文档 |
| 多出来（未走 build-release 的裁剪） | `vapoursynth/wheel/*.whl` 22.6 MB、`vapoursynth/Lib/site-packages/vapoursynth/models/*`（重复模型） |

## 2. 能不能复用 make-msix.ps1？

**不能直接复用**：make-msix 吃的是 build-release 产出的 payload（`dist\<sha12>\payload` + `manifest.json` + `requiredInventory`），
AOT 输出没有 `AppxManifest.xml`，也没有 build-release 的 manifest.json；AOT 的产物目录结构是 publish 直出。
本轮走的是 **loose 注册**（`Add-AppxPackage -Register <layout>\AppxManifest.xml`），成功。

## 3. 具体做法（可复现）

```powershell
# ① 组 layout：AOT publish（去掉 .pdb/.xml）+ 普通 payload 的 AppxManifest + Logo
#    D:\build-temp-dsh\t177-aot-layout（599 文件 610.1 MB + 50 个 Logo + AppxManifest）
# ② 改 Identity：Name="Richasy.BiliCopilot.AOT"、Version="1.0.0.0"（Publisher 仍 CN=Richasy）
# ③ 注册（loose，新身份，不碰 Dev）
Add-AppxPackage -Register D:\build-temp-dsh\t177-aot-layout\AppxManifest.xml
# → Richasy.BiliCopilot.AOT_1.0.0.0_x64__g7ew4fxhv1f46，Status=Ok，InstallLocation=D:\build-temp-dsh\t177-aot-layout
# ④ 启动
Start-Process 'shell:AppsFolder\Richasy.BiliCopilot.AOT_g7ew4fxhv1f46!App'
```

## 4. 启动实测（UIA + StartupTrace 日志）

**第一次（LocalState 空，未登录）**：3.4 s 到 `startup-ok.txt`；`StartupWindow:shown` → `STARTUP-OK`；UIA 看到登录页：
`网页登录 | 请使用移动客户端扫描下方的二维码登录 | 刷新 | 版本 : 1.0.0.0 | 阅读文档`；窗口标题 `哔哩助理`，WS 163–164 MB。

**把 Dev 的 LocalState 复制进 AOT 包的 LocalState（812 文件，含 `credentials.*.dat`，测试用）后再启动**：
- StartupTrace：`OnLaunched:enter` 14:32:06.226 → `MainWindow:ctor:begin` 06.801 → `MainWindow:ctor:shell-mounted` 07.757 →
  `MainShell:first-render` 07.900 → `MainWindow:shell-loaded` 08.199 → **`STARTUP-OK` 14:32:08.363**（enter→OK **2.14 s**），
  `MainWindow:backdrop acrylic=True DesktopAcrylicBackdrop`；
- startup-ok.txt：`pid=19732 time=2026-12-15T14:32:08.3627320+08:00`；
- UIA：根 `哔哩助理`，descendants **208**；导航项 `流行 | 动态 | 视频 | 直播 | 动漫 | 影视 | 文章 | 我的收藏 | 稍后再看 | 历史记录 | 消息 | 设置`，
  内容 `流行视频 | 精选推荐 | 推荐视频 | 刷新 | 热门 | 全区排行榜 | 动画 | 分区排行榜 | 音乐`；
- 进程：`D:\build-temp-dsh\t177-aot-layout\BiliCopilot.UI.exe`（原生 exe），responding=True，WS 275.2 MB / private 225 MB（随后 380.7 MB）；
- 日志：`ReactorHost(MainShell) attach hwnd=52368492`、`Visor initialized successfully`、`开播提醒：本轮检查 189 个关注用户`；
  应用日志目录无新的 crash 文件；Application 事件日志最近 10 分钟无 BiliCopilot 相关错误。

停止：对比普通包无差异的本质——AOT 下 XAML（resources.pri）+ Reactor 宿主 + 网络/凭据/定时器都正常工作。

## 5. 未验证 / 后续

- **播放（mpv/libmpv）未在 AOT 包里试**（要真播一条视频才算完整）；AOT 下的 P/Invoke/COM 路径本轮没跑到。
- MSIX（签名打包）未做——只做了 loose 注册；AOT 包要走 make-msix 得先给 AOT 产物补 AppxManifest 并改流程。
- 测试里把 Dev 的 LocalState 复制给了 AOT 包（否则停在扫码登录页，到不了主壳）——这是测试手段，不是产品行为。
- 身份改 `Richasy.BiliCopilot.AOT`，**没有动仓库 csproj 的 PublishAot**（仍只在 worktree 里开）；`Richasy.BiliCopilot.Dev` 未安装/未改动。
- 本机当前状态：AOT 包已注册（`Richasy.BiliCopilot.AOT 1.0.0.0`，layout 在 `D:\build-temp-dsh\t177-aot-layout`）；应用已关闭。
  要卸载：`Remove-AppxPackage Richasy.BiliCopilot.AOT_1.0.0.0_x64__g7ew4fxhv1f46`。
