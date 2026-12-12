# 构建 · 「0 error」是假的：XamlCompiler 崩掉后留锁，后续构建全红

## 触发条件

MSBuild 输出里 `grep ': error '` 计数为 **0**，但构建其实没成功。典型组合：

- 日志末尾出现 `Process is terminated due to StackOverflowException.`（XAML 编译器进程自己崩了，不产生 `error CSxxxx`）；
- 下一次构建出现成片 `MSB3027` / `MSB3021`，错误文本点名 `文件被"Microsoft.UI.Xaml.Markup.Compiler (pid)"锁定` 或 `being used by another process`；
- 偶发 `WMC0001 Unknown type 'XxxConverter'` + `WMC9999` 风暴，看起来像 XAML 编译器坏了。

## 首选姿势

### 1. 判据改成三看，不能只看 error 行数

```powershell
D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Debug -p:Platform=x64 -m:1 -nodeReuse:false *> build.log
"EXIT=$LASTEXITCODE"
"errors=$(Select-String -Path build.log -Pattern ': error ' | Measure-Object | Select-Object -ExpandProperty Count)"
"crashed=$(Select-String -Path build.log -Pattern 'StackOverflow|Process is terminated' | Measure-Object | Select-Object -ExpandProperty Count)"
```

三条都要过：`EXIT=0` **且** `errors=0` **且** `crashed=0`。少看一条就会把失败当成功——本项目已经踩过两次（一次漏 `IsWindowVisible` 声明、一次 XamlCompiler 栈溢出）。

### 2. 见到锁就先杀僵死编译器，别急着改代码

```powershell
Get-Process -Name "Microsoft.UI.Xaml.Markup.Compiler","XamlCompiler" -ErrorAction SilentlyContinue |
    ForEach-Object { Stop-Process -Id $_.Id -Force }
Start-Sleep -Seconds 3
# 再建
```

实测：杀掉 `XamlCompiler (pid 35896)` 之后同一条命令 `EXIT=0 / errors=0 / crashed=0`；不杀就是 8 个 `MSB3021/MSB3027`。

### 3. 构建必须建 sln，不建单项目

建单项目会因 `StringNames`（resw 源生成的）缺失报 `CS0246`，再连锁成十几个 `WMC0001 Unknown type 'XxxConverter'` + `WMC9999`，看起来像 XAML 编译器崩了，其实是构建入口用错。

## 反面清单

- **只看 `error` 计数**：编译器进程崩溃不产生 error 行，计数为 0 但产物没生成。
- **见到 `WMC0001`/`WMC9999` 就去翻 XAML**：先确认是不是建了单项目、是不是有并发构建抢锁。
- **见到 `MSB3021` 就去删 `obj`**：先看错误文本里点名了哪个进程；`XamlCompiler` 占着文件时删 obj 也没用。
- **多个 agent 并发构建同一棵树**：会互相锁 `_build\AnyCPU\...\bin\*.dll`，出的是假红。要么各用隔离 worktree，要么串行。

## 验证方式

1. 连续两次构建都 `EXIT=0 / errors=0 / crashed=0`；
2. 产物时间戳更新（`_build\x64\Debug\BiliCopilot.UI\bin\BiliCopilot.UI.dll` 的 `LastWriteTime` 是本次构建时间）；
3. 如果下一步要拿这个 `bin` 去注册或打包，先 `Get-Item` 确认时间戳，别拿上一轮的产物冒充。
