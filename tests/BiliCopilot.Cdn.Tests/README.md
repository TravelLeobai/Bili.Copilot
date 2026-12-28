# 播放选路和画质回归测试

在仓库根目录用 .NET 11 运行。测试直接编译客户端的选路、DASH 解析和偏好代码。模拟响应不访问解析服务器，不读取登录态，也不消耗解锁额度。

~~~powershell
dotnet run --project tests/BiliCopilot.Cdn.Tests
~~~

默认会探测应用目录中的原生库。要在 Windows x64 上验证与已构建客户端相同的 Rust 解析器，可以在运行过上面的命令后执行以下命令。

~~~powershell
$testBin = "tests/BiliCopilot.Cdn.Tests/bin/Debug/net11.0"
Copy-Item -LiteralPath "src/_build/x64/Debug/BiliCopilot.UI/bin/bilicopilot_native.dll" -Destination $testBin
& "$testBin/BiliCopilot.Cdn.Tests.exe" --require-native
~~~

在单独的 PowerShell 进程中将环境变量 `BILICOPILOT_DISABLE_NATIVE_ACCELERATION` 设为 1 再运行普通测试，可强制验证托管解析。

## 覆盖范围

- 普通视频、番剧的自动最高档位请求顺序，1080P 60 帧优先选择 116、缺失时退至 112，以及二次请求失败或超时后保留可用响应。
- 画质编号、地址、码率和编码来自同一视频轨。音频覆盖普通 AAC、杜比和无损轨道及缺轨回退。
- 自动优选、手动节点、替换模式、端口过滤、节点签名、代理地址、解锁优先和换线时的档位保持。
- 逐档验证同一视频的备用音轨。常规 DASH 不可达时验证官方完整 MP4 回退、实际画质、禁止试看和多段截断，保护解锁地址。
- `LocalCdnProbe` 将所有连接定向到本机临时端口，用四个 HTTP 206 响应验证 Range、样本长度、请求头、独立选路和候补顺序。终端打印的速度仅用于本机验证。

## 客户端验收

1. 在“设置 → CDN 加速”中选定手动节点，重启后核对域名。切回“自动优选”再次重启，核对仍为自动模式。
2. 在“播放代理与解锁”中检查音质偏好紧跟画质偏好。修改音质并重启，确认选择保留。
3. 设置页的延迟测试只提供 TCP 连接排名。播放页状态中心的“CDN / PCDN”分类记录本次取源的视频轨和音频轨、首字节耗时、样本速率或跳过原因。网页播放内核不经过这条选路链路。
4. 解锁源应保留原始地址，显示跳过 CDN 的原因。常规源只有命中替换规则才测速。实测结束后恢复原设置。
