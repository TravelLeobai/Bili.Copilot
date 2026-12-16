# docs/archive/aot — NativeAOT 实验线归档（已冻结）

**状态：2026-12-15 用户决策 —— AOT 不转正、保持 opt-in（`PublishAot` 不写进默认 csproj）；AOT 线冻结，不再生成新的 AOT 测试报告。**
本目录下是 AOT 实验/取证期的专项文档，归档只读，不再更新。

## 一句话结论

- AOT 2.9.0.0（`bea81e0`，含 `#132352` 的 `RunClassConstructor` 预热）在 N=30 轮启动稳定性复测里 **3/30（10%，Wilson 95% CI 3.5–25.6%）仍有静默死/挂**；
  相对基线 3/9（33%）方向改善但 n=30 不显著（Fisher p≈0.07–0.12），未达到转正门槛。
- 功能/裁剪回归：主壳+流行页、播放、弹幕 synth=1000（`events=1000`、`native-atlas-size`、`native-perf`）、
  搜索/动态/视频/直播/文章/收藏/稍后再看 导航页 PASS；动漫页 `AnimeTimelineSideControl.OnControlLoaded` 的 NRE 经核对是
  **托管 Release 也有的旧 bug**（非 AOT 特有）；历史/消息/设置/图片灯箱/失效收藏恢复/互动弹幕未取证；`MediaPlayer SMTC` 系统对话框在托管 Dev 同期也见到（非 AOT 特有）。
- 发布默认走 **R2R**（`build-release.ps1` 的 `-ReadyToRun` 默认 true；appMs 中位 4414→2209，t146 实测显著；回退 `-NoReadyToRun`）。

## 归档清单

| 文档 | 内容 |
|---|---|
| `t171-ui-aot.md` | UI 主工程 NativeAOT 可行性试验（隔离 worktree）：`-p:PublishAot` 传染 `NETSDK1207`；csproj 内写 `PublishAot` 后 6 个错误（5×CsWinRT1028 + IL2026）→ 补 partial 后 EXIT=0；体积/阻塞点 |
| `t177-aot-e2e.md` | AOT publish 产物 → loose 包（独立身份 `Richasy.BiliCopilot.AOT`）→ 启动进主界面（UIA/日志） |
| `t179-aot-msix.md` | AOT 正式 MSIX 打包（`tools/make-msix-aot.ps1`）+ 试打；安装被证书根信任 0x800B0109 挡（不装证书） |
| `t180-aot-native-dll.md` | AOT publish 缺 `bilicopilot_native.dll`（Rust 弹幕引擎）→ 打包步骤补 dll + 必带断言；verify-d t181 复测 PASS |
| `t184-aot-startup-fix.md` | e2f074e（自家类 cctor 预热）实测：AOT 死/挂 3/10（与基线 3/9 同量级）——预热自家类无效 |
| `t186-aot-startup-fix-verify.md` | bea81e0（`#132352` `RunClassConstructor`）r66 N=10：死/挂 0/10（后经 t188 N=30 修正为 3/30） |
| `t188-aot-promotion-readiness.md` | 转正就绪验证：N=30 稳定性 3/30 + 功能回归取证 + 体积/启动对照，结论「未达转正」 |

## 仍然留在 master 的 AOT 成果（不随归档冻结）

- `tools/make-msix-aot.ps1` — AOT 包打包脚本（补 `AppxManifest`/`Assets/Logo`/`bilicopilot_native.dll` + 9 项必带断言；e802f5b、71b6361）。
- `tools/build-release.ps1` 的 `bilicopilot_native.dll` 打包与 6g 指纹断言（t110/t146/t180）。
- 业务代码里的启动加固：`Program.Main` 的 `WarmUpRuntimeStatics()`（`#132352` workaround）与 `StartupStaticWarmup`/`AOT-TRACE` 日志（t183/t185，`bea81e0`）——对 CoreCLR 无害，保留。
- R2R 默认发布（`-ReadyToRun` 默认开、`-NoReadyToRun` 回退，t171）——现行发布路径，见 `docs/perf/t146-r2r-ab.md`。
