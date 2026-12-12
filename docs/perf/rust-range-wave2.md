# Rust 区间运算第二波：自检取证 / 剩余分配 / panic 边界（t103）

> 代码：`src/Native/BiliCopilot.Native`（Rust）+ `Services/Media/NativeRangeMath.cs`（托管互操作）
> 基线提交：`768c40c`；实测时间：2026-12-12 23:0x–23:2x（Asia/Shanghai）

## 0. 一句话结论

- **「装好的包在用没用 Rust」这件事有两个版本，都不是好消息**：
  - 23:0x 实测：已注册的开发包（`Richasy.BiliCopilot.Dev` 1.18.0.0，loose，
    `src\_build\deploy\Debug`）里**没有** `bilicopilot_native.dll`，`NativeRangeMath.Probe()` 返回 false，
    当时代码在跑的实例走的是 C# 回退。
  - 23:25 另一波重新部署后，deploy 里出现了这个 DLL，但**哈希对应 12-07 的旧构建**
    （`FEFE94B9…`，121,856 B，mtime 12-07 14:02）。同尺寸的 bin 副本也是这一份；
    而 `target\release` 里 23:17 产出的 wave2 构建是 `EA5B0FB3…`。
    也就是说：包会走原生路径，但跑的是**没有第二波改动的旧算法**。
  - 同一时刻 deploy 里仍然**没有** `Assets\libmpv\x64\models\*.onnx`，而 bin 里已经有了
    —— `6b08964` 的 csproj 递归 glob 只修到输出目录，`deploy` 是 `register-app.ps1`
    用 `robocopy /MIR` 从 bin 同步过去的，那次同步还没发生。
  → 结论：**部署目录落后于构建产物**。判据与复现见 §5.1。
- **Rust 侧单次调用的堆分配从 4–7 次降到 0 次**（有序输入；乱序输入用调用方缓冲区原地排序后也是 0），
  求差从 5 次降到 0 次。
- **托管侧还剩 1 次分配**：结果数组 `N*16+24` 字节（32 段 = 536 B）。原先还多一次 32 B 的接口枚举器
  箱化，已去掉。这里**不叫零分配**——每次调用确实还分配一个结果数组。
- **panic 边界**：`Cargo.toml` 原来是 `panic = "abort"`，`catch_unwind` 在那种构建下抓不到任何东西；
  现在改成 `panic = "unwind"` + 两个 FFI 入口都包 `catch_unwind`，panic 回 `-3`（`ERR_PANIC`），
  托管侧按「负数即回退」处理，不会杀进程。ABI 版本仍是 1，导出签名一个字节没动。

## 1. 基线（改之前）

`cargo run --release --example range_bench`，`panic = "abort"` 的旧 `lib.rs`
（`merge_into` 先 `input.iter().copied().filter(...).collect()` 到 `Vec` 再排序；`bili_range_subtract`
另外再分配一个 `merged_buf`）。

| 场景 | 分配次数/次 | 分配字节/次 | ns/次 | 结果段数 |
|---|---:|---:|---:|---:|
| merge / sorted-32 | 4 | 512 | 560.8 | 32 |
| merge / unsorted-32 | 4 | 512 | 899.8 | 32 |
| merge / nested-32（33 段并成 1） | 4 | 512 | 530.0 | 1 |
| merge / sorted-256 | 7 | 4096 | 2053.6 | 256 |
| merge / unsorted-256 | 7 | 4096 | 6107.2 | 256 |
| merge / single | 1 | 64 | 65.8 | 1 |
| merge / empty | 0 | 0 | 2.5 | 0 |
| merge / dense-33（输出缓冲只给 1） | 5 | 1024 | 840.0 | 1 |
| subtract / sorted-32 | 5 | 1024 | 596.2 | 32 |
| subtract / unsorted-32 | 5 | 1024 | 1016.5 | 32 |

分配次数的构成（和 `Vec` 的增长吻合）：`collect()` 走 4→8→16→32 扩容，32 段输入是
`alloc 64B + realloc ×3`＝4 次、增量合计 512 B；求差再多一次 `merged_buf`（32×16=512 B）分配。

## 2. 改动

### 2.1 Rust（`src/Native/BiliCopilot.Native/src/lib.rs`）

1. **有序输入直通**：新增 `is_non_decreasing()`，输入已按起点非降序时**不拷贝、不排序、不分配**，
   直接线性扫描合并（`Merged` 迭代器 + `merge_sorted_into`）。媒体缓存的区间表天然升序追加，
   这条路径是实际主力。
2. **乱序输入用调用方缓冲区原地做**：`output` 容量够放全部非空输入时，把输入拷进**调用方缓冲区**，
   `sort_unstable_by_key((start, len))` 原地排序，再 `compact_in_place` 原地压缩——
   读写都落在 `output` 同一块内存里，不碰堆。原地安全靠两点：读指针永远不小于写指针；
   每轮先把 `buf[i]` 拷进局部再写。
3. **兜底只剩线程本地暂存**：输入乱序且输出缓冲连排序空间都不够时，才借用 `thread_local` 的
   `Vec`（首次调用增长一次，之后复用、稳态 0 次分配）。正常调用（C# 侧
   `ArrayPool` 给的缓冲 ≥ 输入条数）走不到这里。
4. **求差不再材料化合并数组**：`Merged` 迭代器直接吐出合并好的连续段，边扫边往 `output` 写缺口，
   有序输入时 `merged_buf` 与内部的 `Vec` 全都不存在了。乱序时用线程本地暂存排序后再同样扫描。
5. **长度计算全部 `saturating_*`**：`start + len`、`end - start` 在极端坐标（`i64::MAX` 附近）不再溢出。

### 2.2 panic 边界

- `Cargo.toml`：`panic = "abort"` → `panic = "unwind"`。
  **理由**：`abort` 构建下 `catch_unwind` 永远返回不了 `Err`，一条越界/算术 panic 就是直接杀掉整个客户端；
  只有 `unwind` 才能把它变成错误码。代价是 unwind 表（cdylib 121 KB、与改前同尺寸，热路径无分支变化）。
- `lib.rs`：新增 `guard()`，`bili_range_merge` / `bili_range_subtract` 的**函数体**整体包进
  `catch_unwind(AssertUnwindSafe(...))`，捕获到 panic 返回 `ERR_PANIC = -3`。空指针检查留在 guard 外面
  （它本来就不会 panic）。
- 同时把 panic 源头掐掉：库代码里没有 `unwrap` / `expect` / 无检查索引；所有 `output[count]` 写入前
  都有 `count >= output.len()` 判断；`compact_in_place` 的索引上界由 `n` 决定。
- **挡不住的**（写进诚实边界）：栈溢出、分配失败、`Drop` 里二次 panic、以及 `abort` 语义的系统级故障。
  这些仍是进程级终止，`catch_unwind` 从来不管这些。
- 托管侧不需要改：`TryMerge` / `TrySubtract` 对任何负数都返回 false → 退回 C#，功能不丢，只是慢。

### 2.3 托管侧（`Services/Media/NativeRangeMath.cs`）

`foreach (var item in input)` → 下标循环。`IReadOnlyList<T>` 的 `foreach` 走接口 `GetEnumerator()`，
每次调用箱化一个 32 B 的枚举器；换成下标后这 32 B 消失（568 → 536 B/次，见 §4）。

### 2.4 测试工程（`tests/MediaCache.Tests`）

- 新增 `NativeRangeMathBench.cs`：可用性判定、2000 例差分、托管分配口径、两边耗时。
- `MediaCache.Tests.csproj` 补 `AllowUnsafeBlocks`：`61e05c3` 把 `NativeRangeMath.cs`
  link 进这个工程时没加，`LibraryImport` 源生成器吐的 unsafe 代码直接 CS0227 —— 也就是说
  这个工程在那之后其实一直是坏的，只是没人构建它。

## 3. 改后对照（同一台机器、同一个 bench、同一批输入）

| 场景 | 分配次数/次 | 分配字节/次 | ns/次 | 相对基线 |
|---|---:|---:|---:|---:|
| merge / sorted-32 | **0** | **0** | 146.3 | −74% |
| merge / unsorted-32 | **0** | **0** | 573.7 | −36% |
| merge / nested-32 | **0** | **0** | 121.1 | −77% |
| merge / sorted-256 | **0** | **0** | 1424.2 | −31% |
| merge / unsorted-256 | **0** | **0** | 6114.6 | ±0% |
| merge / single | **0** | **0** | 8.8 | −87% |
| merge / empty | 0 | 0 | 6.3 | ±0（噪声） |
| merge / dense-33（输出缓冲只给 1） | 冷 5 / 稳 **0** | 冷 1024 / 稳 **0** | 529.7 | −37% |
| subtract / sorted-32 | **0** | **0** | 151.8 | −75% |
| subtract / unsorted-32 | **0** | **0** | 649.1 | −36% |

读法：
- `unsorted-256` 的时间没改善，因为这条路径的时间几乎全在 `sort_unstable_by_key`（16 次比较/元素级别），
  省掉的是分配，不是比较。要再快得换基数排序/利用区间起点单调性，本轮不做。
- `dense-33` 那一行是线程本地暂存的冷/稳对照：**冷启动仍要分配一次**（扩 `Vec`），稳态才是 0。

**机器静默度**：测量时 `Win32_Processor.LoadPercentage` 读到 **91%–94%**，同时有 10 个
`dotnet`/`MSBuild` 进程在跑（别的波次在构建）。所以：
- **分配次数/字节可引用**（计数是确定性的，与负载无关）；
- **ns/次 不可引用**，只能看相对量级；要正式数字得等机器静默后重跑同一条命令。

## 4. 分配口径（明确回答：还剩几次、多大）

以 C# 侧一次 `MediaByteRanges.Merge(32 段有序区间)` / `Subtract(32 段, 全窗)` 为例，
`GC.GetAllocatedBytesForCurrentThread` 实测（2000 次均值，预热 200 次）：

| 调用 | 改前 | 改后 | 构成 |
|---|---:|---:|---|
| `NativeRangeMath.TryMerge(32 段)` | 568 B/次 | **536 B/次** | 结果数组 `32×16 + 24` = 536 B（唯一一次分配） |
| `NativeRangeMath.TrySubtract(32 段)` | 568 B/次 | **536 B/次** | 结果 32 段（31 个缝 + 尾巴）= 536 B |
| 对照 `MergeManagedOnly` | — | 2800 B/次 | `Where/OrderBy/ToList` 三份中间集合 |
| 对照 `SubtractManagedOnly` | — | 3936 B/次 | 上面 + 又一个 `List` |

逐项拆开：

- **托管分配：1 次/调用**，就是 `NativeRangeMath.Materialize` 里 `new MediaByteRange[written]`，
  大小 `16×N + 24` 字节（`MediaByteRange` 是 16 字节的 `readonly record struct`，数组头 24 字节）。
  `ArrayPool<RangeNative>.Shared` 的两个 `Rent` 在稳态是桶命中（0 分配）；池空或首次会一次性分配。
  `TrySubtract` 在「一条覆盖都没有」的捷径里是 `new[] { window }`，1 次 40 B。
- **原生分配（Rust）：0 次/调用**——有序输入合并、求差都是 0；乱序输入在输出缓冲够用时原地排序，也是 0。
  只有「乱序 + 输出缓冲装不下非空输入」才用线程本地暂存：首次调用 4–5 次、之后 0 次。
- **跨语言所有权**：从来没有转移过——输出始终写在调用方缓冲区，Rust 不持有托管内存，也不返回 `Vec`。

所以准确说法是：**每次合并/求差还剩 1 次托管分配（结果数组，N×16+24 B）与 0 次原生分配**；
不是「零分配」。要把这 1 次也去掉，只能把结果改成调用方传缓冲区的形式（改 ABI），本轮明确不做。

## 5. 运行时自检取证

### 5.1 部署目录的实际状态（判据）

```powershell
# 已注册包的安装目录（loose = src\_build\deploy\Debug）
$deploy = 'src\_build\deploy\Debug'
Get-ChildItem "$deploy\bilicopilot_native.dll" -ErrorAction SilentlyContinue |
    ForEach-Object { "{0} {1} {2}" -f $_.Length, $_.LastWriteTime, (Get-FileHash $_.FullName -Algorithm SHA256).Hash.Substring(0,12) }
Get-ChildItem 'src\_build\x64\Debug\BiliCopilot.UI\bin\bilicopilot_native.dll' |
    ForEach-Object { "{0} {1} {2}" -f $_.Length, $_.LastWriteTime, (Get-FileHash $_.FullName -Algorithm SHA256).Hash.Substring(0,12) }
Get-ChildItem 'src\Native\BiliCopilot.Native\target\release\bilicopilot_native.dll' |
    ForEach-Object { "{0} {1} {2}" -f $_.Length, $_.LastWriteTime, (Get-FileHash $_.FullName -Algorithm SHA256).Hash.Substring(0,12) }
```

2026-12-12 23:2x 实测：

```text
deploy\Debug\bilicopilot_native.dll                121856  12-07 14:02:26  FEFE94B9654C   ← 包实际在用的
bin\bilicopilot_native.dll                          121856  12-07 14:02:26  FEFE94B9654C   ← 同一份
target\release\bilicopilot_native.dll               121856  12-12 23:17:01  EA5B0FB3164D   ← wave2 构建
Get-ChildItem "$deploy\Assets\libmpv\x64\models"    → 不存在（bin 里有 rife.onnx / rife_lite.onnx）
```

两条判读：

1. **原生路径会被走**（DLL 在、ABI=1），但内容停在 12-07 —— 第二波的分配/耗时改动一条都不在包里。
2. **RIFE 模型仍不在包里**（`6b08964` 的 csproj glob 修到了 bin，`deploy` 靠
   `register-app.ps1` 的 `robocopy /MIR` 从 bin 同步，那次同步还没发生）。

要两条都对齐，需重跑一次 `tools/register-app.ps1`（它会 `robocopy /MIR` 覆盖 deploy、停止正在跑的进程、
重新注册包）。这会打断用户正在用的实例，**本轮没做**，等窗口。

### 5.2 应用内自检（本轮没跑成的部分，如实标注）

`App.xaml.cs` 启动时调 `NativeRangeMathSelfTest.RunIfRequested()`，开关是环境变量
`BILICOPILOT_NATIVE_SELFTEST=1`，输出写 `StartupTrace`（首个可写目录是
`<AppContext.BaseDirectory>\startup-trace\startup-yyyyMMdd.log`），行内是
`native-range-selftest … PASS/SKIP cases=2000 mismatches=…`。

本轮**没有**在打包后的应用里跑，原因：dev 包实例正在运行（`BiliCopilot.UI` 2 个进程），
而包是单实例的——再次启动只会 `RedirectActivationToAsync` 到主实例后退出，走不到 `OnLaunched`，
自检不会执行；给已运行进程注入环境变量做不到。要跑得先关掉用户正在用的实例，需要授权与窗口。

等窗口开的时候按这个顺序跑（两条对照）：

```powershell
# 先把最新构建放进 deploy（否则跑的是 12-07 的旧 DLL，自检 PASS 也说明不了 wave2）
Copy-Item 'src\Native\BiliCopilot.Native\target\release\bilicopilot_native.dll' 'src\_build\deploy\Debug\' -Force

# A. DLL 缺失对照（想复现「回退」那一支，先把 deploy 里的 DLL 挪走）
Rename-Item 'src\_build\deploy\Debug\bilicopilot_native.dll' 'bilicopilot_native.dll.off'
$env:BILICOPILOT_NATIVE_SELFTEST = '1'
& 'src\_build\deploy\Debug\BiliCopilot.UI.exe'
Get-Content 'src\_build\deploy\Debug\startup-trace\startup-<日期>.log' | Select-String 'native-range-selftest'
#   期望：SKIP 原生层不可用

# B. DLL 存在（放回去再启动）
Rename-Item 'src\_build\deploy\Debug\bilicopilot_native.dll.off' 'bilicopilot_native.dll'
& 'src\_build\deploy\Debug\BiliCopilot.UI.exe'
#   期望：PASS cases=2000 mismatches=0
```

### 5.3 测试工程里的同源取证（本轮实际跑的两个对照）

`tests/MediaCache.Tests` 把**生产源码本体**link 进来编译（`NativeRangeMath.cs` / `MediaByteRange.cs`），
DLL 用 `src/Native/BiliCopilot.Native/target/release/bilicopilot_native.dll`（真实 release 产物）。

```powershell
cd E:\Documents\deepseek-harness\default-workspace\bili-copilot-v2

# A. DLL 不可见（对照组，等价「包里没这个 DLL」）
D:\dotnet\dotnet.exe run --project tests\MediaCache.Tests -c Release -- 原生区间

# B. DLL 在搜索路径上（真实可用）
$env:PATH = "$PWD\src\Native\BiliCopilot.Native\target\release;$env:PATH"
D:\dotnet\dotnet.exe run --project tests\MediaCache.Tests -c Release -- 原生区间
```

实测输出：

```text
# A（缺 DLL）
  [native] Available = False（DLL + ABI 版本 + 环境开关三项都过才为 true）
  [native] SKIP 原生层不可用 —— 媒体读路径会走 C# 回退（功能不受影响，只是慢）
  PASS  原生区间运算：可用性 / 差分自检 / 分配口径

# B（有 DLL）
  [native] Available = True
  [native] diff cases=2000 mismatches=0
  [native] timing managed=11.01ms native=1.14ms（200 批；机器非静默时只看量级）
  [native]   TryMerge(32 段)      =    536.0 B/次
  [native]   TrySubtract(32 段)  =    536.0 B/次
  [native]   对照 MergeManagedOnly    =   2800.0 B/次
  [native]   对照 SubtractManagedOnly =   3936.0 B/次
  PASS  原生区间运算：可用性 / 差分自检 / 分配口径
```

**这种测法覆盖什么**：生产 `NativeRangeMath` 的 `LibraryImport` 编组、ABI 版本探测、
差分正确性（2000 例随机区间）、托管分配口径、原生分配口径、回退路径。
**不覆盖什么**（别拿它冒充应用内结果）：

1. 包上下文——MSIX/loose 包里的 DLL 搜索路径由包和 `AppContext.BaseDirectory` 决定，
   测试是拿 `PATH` 找 DLL 的，不能证明「装好的包里能找到它」（这一条只能靠 §5.2 的真机自检）；
2. `StartupTrace` 的落盘形态与日志行格式；
3. 真实播放期的调用频率、线程亲和性、`ArrayPool` 在并发下的争用；
4. 应用宿主（`net11.0-windows` + WinUI + runtime-async）与测试宿主（`net11.0` 控制台）的差异。

## 6. 回归风险

| 风险 | 说明 | 缓解 |
|---|---|---|
| 原地排序改变输出顺序语义 | 基线对乱序输入按 `(start, len)` 排序后合并；改后同 key、同序 | 新增 `merge_sorted_fast_path_matches_slow_path` 等用例；差分 2000 例 0 差异 |
| 输出缓冲区被写脏 | 失败（`-2`）时 `output` 前半段已被写入输入副本 | 契约本来就是「负数=失败，输出内容未定义」；C# 只在 `>= 0` 时读 |
| `panic = "unwind"` 改变二进制特性 | 多 unwind 表；cdylib 体积略增 | 热路径无分支变化；分配/耗时对照见 §3 |
| `catch_unwind` 掩盖真 bug | panic 被吞成 `-3`，表面看是「回退到 C#」 | `ERR_PANIC = -3` 与 `-2` 区分；托管侧日志可据此定位（当前只返回 false，不写日志——见「未做」） |
| 线程本地暂存 | 每线程一份 `Vec`，极端输入下峰值 = 非空输入条数 × 16 B | 只在「乱序 + 缓冲区不够」时用到，正常调用走不到 |
| 测试工程 `AllowUnsafeBlocks` | 只影响测试工程 | 生产工程本来就 `AllowUnsafe=true` |
| 部署目录落后（本轮实际状态） | `deploy` 里的原生 DLL 是 12-07 的构建，RIFE 模型也还没同步过去 | 重跑 `tools/register-app.ps1`（内部 `robocopy /MIR`）即对齐；需要先关掉正在运行的实例，等窗口 |

## 7. 未做 / 边界

- 不碰 ABI 版本语义（仍是 1）、不加 `SuppressGCTransition`、不新增导出函数。
- 未在真实打包应用里跑自检（见 §5.2 的原因与操作步骤）。
- 托管侧那 1 次结果数组分配保留（要去掉得改 ABI 成调用方传缓冲区）。
- `ERR_PANIC` 目前只在 Rust 侧返回，托管侧还不区分 `-2` / `-3`（`TryMerge` 一律 false）。
  要看得见的话，下一步在 `NativeRangeMath` 里对 `-3` 打一条日志——属于业务代码改动，本轮没做。
- 没重跑 `register-app.ps1`：所以 `deploy\Debug` 里仍是 12-07 的旧原生 DLL、RIFE 模型也还没同步过去
  （见 §5.1）。这一步要停掉正在运行的实例，等窗口。

## 8. 复现

```powershell
# 1) Rust 单测
cd src\Native\BiliCopilot.Native
$env:RUSTUP_HOME = 'D:\rust\rustup'          # 本机 rustup 在 D 盘（C 盘只剩不到 1 GB）
& "$env:USERPROFILE\.cargo\bin\cargo.exe" test --release

# 2) Rust 分配/耗时（冷 + 稳态 + ns/次）
& "$env:USERPROFILE\.cargo\bin\cargo.exe" run --release --example range_bench

# 3) 托管侧差分 + 分配口径（见 §5.3）

# 4) 整解构建（隔离 worktree，必须整解：单工程会 CS0246 StringNames）
pwsh -NoProfile -File tools\sync-worktree-assets.ps1 -WorktreePath <worktree>
cd <worktree>\src
D:\dotnet\dotnet.exe build Bili.Copilot.sln -c Release -p:Platform=x64 -m:1 -nodeReuse:false
```
