> **冻结归档（2026-12-15，t195）**：NativeAOT 不转正、保持 opt-in；本文件是 AOT 实验/取证文档，已归档不再更新。现行发布默认走 R2R（`tools/build-release.ps1` 的 `-ReadyToRun` 默认 true，回退 `-NoReadyToRun`）。归档说明见 `docs/archive/aot/README.md`。

# t179 · NativeAOT 正式 MSIX 打包（独立身份 Richasy.BiliCopilot.AOT）

日期：2026-12-15。素材：`D:\build-temp-dsh\wt-t176a` 的 AOT publish（t174/t176）+ `dist\2f67bf3a5e0e\payload`（普通 payload，供 manifest/Logo）。
新增脚本 `tools/make-msix-aot.ps1`（独立脚本，不动 `make-msix.ps1` / 不动 csproj 的 PublishAot）。

## 结论

**MSIX 打出来了、签名成功；install 卡在证书信任（0x800B0109），未装新证书。**

| 项 | 值 |
|---|---|
| 产出 | `D:\build-temp-dsh\t179-msix\Richasy.BiliCopilot.AOT_2.7.0.0_x64.msix` |
| 身份 / 版本 | `Richasy.BiliCopilot.AOT` / **2.7.0.0** / `CN=Richasy` |
| 条目 / 大小 | **654 项 / 319.3 MB** |
| SHA256 | `C9B1705ED4E63BCE007421D34E52604350A28873B55E5998892A8B7AA9BA45AC` |
| 签名 | `signtool sign /fd SHA256 /sha1 B1F108E7…6830`（现有开发证书，无新证书） |
| 体积对比 | AOT MSIX 319.3 MB vs 普通 R2R MSIX 2.6.0.0 341.5 MB → **小 22.2 MB（−6.5%）** |

## ① 可重复打包步骤（`tools/make-msix-aot.ps1`）

```powershell
$env:TEMP='E:\temp'; $env:TMP='E:\temp'
pwsh -NoProfile -File tools\make-msix-aot.ps1 `
  -AotPublishDir 'D:\build-temp-dsh\wt-t176a\src\Desktop\BiliCopilot.UI\bin\Release\net11.0-windows10.0.22621.0\win-x64\publish' `
  -NormalPayloadDir 'dist\2f67bf3a5e0e\payload' -NewVersion 2.7.0.0 -OutDir 'D:\build-temp-dsh\t179-msix'
```

脚本做的事（只消费两个目录，不构建）：
1. 组 layout：AOT publish **去 `*.pdb` / `*.xml`**（599 文件）+ 普通 payload 的 `AppxManifest.xml` + `Assets\Logo\*`（50 个）→ 650 文件；
   前置断言：`BiliCopilot.UI.exe` ≥ 20 MB（AOT exe ~117 MB）、`resources.pri` 在。
2. 清单只改三处：`Identity.Name` → `Richasy.BiliCopilot.AOT`、`Identity.Version` → `2.7.0.0`、
   `WindowsAppRuntime.2.MinVersion` 2.6.5.0 → 2.7.0.0（与 make-msix 一致）；Publisher 必须等证书 Subject（CN=Richasy）。
3. `makeappx pack`（逐文件日志落 `makeappx.log`）→ `signtool sign`（现有证书）→ 回读 .msix 条目断言
   （`AppxManifest.xml` / `BiliCopilot.UI.exe` / `resources.pri` / `Reactor.pri` / `ReactorApplication.xbf` /
   `Logo` / `ffmpeg` / `libmpv-2.dll` 全在，**pdb 残留 0**）。
4. 写 `msix-report.json`（身份/版本/哈希/清单变更/条目断言/证书信任）+ 同名 `.cer`。**不安装、不导入证书**。

## ② 为什么不并进 make-msix.ps1

`make-msix.ps1` 的前置是 build-release 的 `dist\<sha12>\`（要 `manifest.json status=ok` + `payload\AppxManifest.xml`
+ requiredInventory 断言），AOT 产物是 publish 直出、没有 manifest.json、也没有 AppxManifest/Logo。
要做 `-Aot` 开关得给 make-msix 加一整套分支条件；独立脚本最小侵入、也方便以后 AOT 转正式时再收敛。

## ③ 试装结果：卡在证书信任（0x800B0109）

1. `install-msix.ps1 -PreflightOnly`：通过；唯一前置=「当前是 loose-layout 开发包，需 `-AllowLooseTransition`」（证书 `CurrentUser\TrustedPeople` 认得）。
2. `install-msix.ps1 -AllowLooseTransition`：
   - 先 `Remove-AppxPackage -PreserveApplicationData Richasy.BiliCopilot.AOT_1.0.0.0_x64__g7ew4fxhv1f46`（成功，LocalState 保留）；
   - `Add-AppxPackage -ForceUpdateFromAnyVersion` → **失败 0x800B0109**：
     `已处理证书链，但是在不受信任提供程序信任的根证书中终止`。
3. `Get-AuthenticodeSignature …msix` → `Status=UnknownError`（同一根因）；证书只在 **`Cert:\CurrentUser\TrustedPeople`**，
   不在 `CurrentUser\Root` / `LocalMachine\Root` / `LocalMachine\TrustedPeople`。Add-AppxPackage 对签名的校验要根受信。
4. 现场已恢复：loose AOT 1.0.0.0 已重新 `Add-AppxPackage -Register`（`D:\build-temp-dsh\t177-aot-layout`，Status=Ok，LocalState 813 文件在）。
   `Richasy.BiliCopilot.Dev 2.4.2.1` 没动。

**阻塞 = 证书信任，不是打包/签名**。解锁办法（需用户/captain 授权，脚本不自动做）：
`Import-Certificate -FilePath D:\build-temp-dsh\t179-msix\Richasy.BiliCopilot.AOT_2.7.0.0_x64.cer -CertStoreLocation Cert:\CurrentUser\Root`
（或 `LocalMachine\TrustedPeople`，需管理员），然后重跑 `install-msix.ps1 -AllowLooseTransition`。

## ④ 没做 / 后续

- MSIX 安装成功后的启动（t177 已用 loose 包验证过能进主界面；MSIX 版没装上看）。
- AOT 包内播放（mpv）未验。
- 仓库 csproj 的 `PublishAot` 未动；`tools/make-msix.ps1` 未动；`tools/install-msix.ps1` 未动。
- 产出的 `.cer` 与 `msix-report.json` 在 `D:\build-temp-dsh\t179-msix\`（不随仓库提交）。
