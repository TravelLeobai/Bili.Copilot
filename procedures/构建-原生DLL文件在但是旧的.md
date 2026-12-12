# 构建 · 原生 DLL「文件在、但是旧的」——静默发货旧构建

## 触发条件

装出来的包里带着原生库，功能看着正常，但**行为是旧版本的**：

- 明明改了 Rust/C 代码、也跑过 cargo build --release，装完却没生效；
- 同一个 DLL 在 in / deploy / 	arget\release 三处**大小或哈希不同**；
- 「性能优化已生效」的报告与真机表现对不上；
- 没有任何构建错误 —— 因为**文件确实存在，大小也合理**。

本项目实例：deploy\Debug\bilicopilot_native.dll = 121856 B / FEFE94B9（12-07 旧构建），
而 cargo 当前产物 = 128512 B / 14B26647。整整一批改动（原生分配归零、panic 边界）从未进过任何已安装包。

## 根因

三条链各自独立，**没有任何一环做同源校验**：

| 链路 | 谁写 | 谁用 |
|---|---|---|
| cargo build --release | 	arget\release\<lib>.dll | — |
| 	ools\build-native.ps1 | 复制到 _build\x64\<cfg>\...\bin | egister-app.ps1 / uild-release.ps1 |
| deploy\Debug | egister-app.ps1 用 robocopy 从 bin 镜像 | 已注册的 loose 包 |

**只要某次没跑 uild-native.ps1，in 里就留着上一次的 DLL，一路镜到 deploy，装进包里。**
而「文件存在 + 大小对得上」永远不会让任何断言红。

## 首选姿势

### 1. 判断是否陈旧：比哈希，不比大小

`powershell
\ = "<repo>\src\Native\BiliCopilot.Native\target\release\bilicopilot_native.dll"
\   = "<repo>\src\_build\x64\Debug\BiliCopilot.UI\bin\bilicopilot_native.dll"
\   = "<repo>\src\_build\deploy\Debug\bilicopilot_native.dll"
foreach (\ in @(\, \, \)) {
    "{0,-8} {1,8} B  {2}" -f (Split-Path \ -Leaf), (Get-Item \).Length,
        (Get-FileHash \ -Algorithm SHA256).Hash.Substring(0,8)
}
`
三者哈希必须**完全相同**。任何一个不同，就是陈旧。

### 2. 修：从 cargo 产物回灌，再重新注册

`powershell
Copy-Item \ \ -Force
pwsh -File tools\register-app.ps1 -BinDir <bin目录> -NewVersion <更高版本>
# 回读确认
Get-FileHash <deploy>\bilicopilot_native.dll -Algorithm SHA256
`

### 3. 断言（已落地，别删）

- uild-release.ps1 的 6g 段：payload 里那份 dll 的 SHA256 必须等于 ①本次 cargo 产物 ②主检出 	arget\release 产物；
- egister-app.ps1：bin 里的 dll 与主检出 cargo 产物不一致时**直接报错**。

## 反面清单

- **看「文件存在」就认为部署成功**：这正是漏洞本身。
- **只看大小**：同一次构建的不同分支可能大小相同、内容不同；用 SHA256。
- **在 in 上手工替换后不重注册**：已注册的 loose 包读的是 deploy，不重注册等于没换。
- **以为 Register 会重建 DLL**：它只复制，不编译。

## 验证方式

1. 三处哈希一致（见上面脚本）；
2. 应用内自检（NativeRangeMathSelfTest，需环境变量触发）报「原生可用」而非回退；
3. 把 DLL 改名后启动 → 应走 C# 回退**且日志能看出原因**（不是静默）。
