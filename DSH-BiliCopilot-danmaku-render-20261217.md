# DSH 专项报告 · BiliCopilot 弹幕渲染

2026-12-17 | Dev 2.4.2.0 | master a978524 | Windows x64

**先改三处。** 让媒体时钟独自处理播放倍速，让 Rust 只计算一次透明度，让过期重建在写入前退出。并行检查原生引擎读写是否互斥。现有证据不支持直接重写 Rust 排轨或继续扩大图集。

## 1. 部署版原生库对照实验

使用 .NET 11.0.101 重新编译 tests/BiliCopilot.Danmaku.Tests，在独立输出目录用实际部署的 bilicopilot_native.dll 替换测试副本。SHA256 为 0E4007133BAA4B81CC2DABCCCD4613C0C878648224763CE4550F7B02EC0005E4。仓库 target/release、旧测试输出与部署文件三者哈希不同，不能混用。原生模式 5 组测试均通过，含排序、密度、插值、碰撞及跳转。3 万条样本平均可见 115.5 条，1000 次 QueryVisible 共 1.33 ms。该值不含 Win2D 绘制。

另外按产品公式构造单条滚动弹幕，1000×300 视口，文字宽 160、高 28，默认速度设置 1.2，持续时间由引擎计算。每 10 ms 查询，记录首个不可见时间。对照组只改探针参数，保持 DLL 不变。下表实际经过时间由媒体毫秒除以视频倍速计算。

|视频倍速|当前媒体时长|当前实际经过|修正后实际经过|
|---|---:|---:|---:|
|1×|9280 ms|9280 ms|9280 ms|
|1.5×|6190 ms|4127 ms|6187 ms|
|2×|4640 ms|2320 ms|4640 ms|

**倍速重复计算。** src/Desktop/BiliCopilot.UI/Controls/Danmaku/VideoDanmakuPanel.xaml.cs（下称 Panel）560 将媒体进度与 ExtraSpeed 交给 DanmakuPlaybackClock.cs 38–44、100 外推，944 又将 ExtraSpeed 乘进 RollingSpeed。src/Native/BiliCopilot.Native/src/danmaku.rs 443 起据此缩短滚动周期。普通自动时长弹幕在 2× 时速度约为 4×。不能直接外推到自定义时长的高级弹幕。

建议以媒体时间为准，保留时钟倍速，原生 RollingSpeed 改为 Math.Max(0.5, DanmakuSpeed * 5)。倍速变化只更新时钟锚点，用户主动调整弹幕速度时才改轨道速度。旧 DirectX 和 FrostMaster 路径单独验证。用同一媒体时间戳对比各倍率的 X 坐标应一致。

**不透明度重复相乘。** Panel 708–709 与 952 各下发一次设置。Rust 723–800 已将全局不透明度计入 alpha，NativeDanmakuCanvas.cs 933 又乘 opacity。探针设置 0.5，DLL 返回 0.5，按现行绘制公式传入 tint.A 为 0.25，对照为 0.5。0.8 同理成为 0.64。此处验证的是绘制入参，屏幕像素仍需合成测试。

建议保留 Rust 的全局透明度，画布只做 Math.Clamp(command.Alpha, 0f, 1f)。高级弹幕保留动画自身 alpha。核查 959 的 SpriteBatch tint 是否与实际位图的预乘模式一致，用黑白两种底色比较正文、描边和渐隐，不直接假设亮度与 alpha 成正比。

## 2. 为什么首屏慢、切换时可能闪烁

- **已观测到过期批次仍在重建。** Panel 753–767 在两个互斥渲染器任一为空时固定延迟 500 ms，原生模式两个都为空。867 才记录 stale。12/17 10:15:37 的 11985 条样本，visibility 批次过期仍工作 464.8 ms，随后 items 又做 337.5 ms，总等待至有效批次 1321.7 ms。20:48 的 575 条样本也重复，最终耗时 1224.8 ms。两批耗时不能直接相加当作首帧。
- **修复**。以 Loaded、有效视口、资源就绪事件替代固定等待。按 session、CID、generation 合并请求，排队后、测量后、发布前均检查代次。纯隐藏与显示不重建列表。Panel 731、739、965–968 合并重复配置，只有尺寸、字体、区域或速度等影响轨道的变化才重排。颜色和不透明度只更新绘制参数或轻量状态。
- **高优先级并发风险，未实测崩溃**。Panel 558、587、904 的查询持有 _nativeGate，但 533–537 清空、935–969 配置、972–1059 写批次和重排未统一持有同一锁。NativeDanmakuEngine.cs 直接调用 FFI。更换列表时 NativeDanmakuCanvas.SetItems 还可能先于新指令发布，旧 source_index 可与新列表错配。
- **修复**。短期把同一 engine 的读写、清空、重排和释放串行化，先在锁外测量，统一 _nativeGate → 画布 _gate。禁止持锁等待 UI、Mount 或卸载。长期用独立引擎构建下一批，原子发布带代次的 items、commands 和 engine，确保旧读者退出后再释放。Draw 发现代次不一致时拒绝混用。
- **暂停恢复存在两套控制**。Panel 288、613–661 根据显示、暂停、有效批次控制画布与时钟，668 又无条件 SetPaused(false)。NativeDanmakuCanvas.cs 404–433 的暂停会卸载 Reactor 画布。隐藏或零条时恢复视频可绕过原条件。让所有事件统一调用 SyncCanvasRunning，时钟状态独立校准。暂停应保留最后一帧，隐藏或换片才清空。若保留卸载策略，先保存静态帧，恢复时按当前媒体时间预填再显示。
- **高密度整帧丢失风险**。Panel 51、1180–1185 从 256 开始只扩一次，Rust 792 容量不足会报错，托管侧失败计数归零。超过 512 时第一轮重试仍可能提交空帧，超过 4096 可能持续空白。区分容量错误和引擎故障，同帧按需扩容至预算上限，超限时稳定选取子集并记录 dropped，禁止用错误结果覆盖上一有效帧。

## 3. 字被裁、行重叠与画布验证

当前 abe0318 已给位图增加 LayoutBounds 与 DrawBounds 并集及留边，不能重复把这一修改当成新修复。Panel 1100–1145 的排轨度量仍按取整字号及 LayoutBounds + 4/2，画布 989 起另算小数字号、KeepDefinedFontSize、单条粗体与描边。两边尺寸可能不一致。建议共用同一文字度量结果，缓存键包括字体、字重、实际字号、描边、DPI，区分排版前进宽度和墨迹外接框。调整字号、字体、缩放后重新测量并失效旧缓存。此项需截图验证。

建议 DSH 加本地渲染测试页，禁用网络和真实账户，合成时间轴直接喂 Panel。保持同一 DLL、DPI、随机种子，默认 Reactor 与 BILICOPILOT_DANMAKU_REACTOR_CANVAS=0 分进程对照。这个开关只切画布宿主，不能视作禁用 Rust。采集每次批次 ID、query 返回码、可见数、提交数、实际 draw 数、图集回收、首帧时间和帧间隔。分辨逻辑无数据、引擎无轨道、画布未提交和最终合成不可见。

|场景|建议通过条件|
|---|---|
|1/1.5/2×，透明度 0/0.5/0.8/1，普通及高级|同一媒体时间位置一致，普通 alpha 等于设置，高级只乘一次全局值|
|暂停→隐藏→恢复→显示，空→非空，反复切 P、跳转 30 秒再回到 1 秒|无旧批次串入，无隐藏时空转，恢复第一帧与当前时间一致|
|强制同时可见 255/256/257/513/1025/4097 条|无容量错误导致的空帧，超限有明确计数。按同时可见数造样，不能仅增加总条数|
|100/150/200% DPI，中文、标点、emoji、粗体、描边及混排|无裁边、串字、叠轨。记录字形框与轨道框差值|
|同帧 visibility + items，1.2 万条|只发布一次有效批次，过期批次不做写入，分开记录测量与实际首帧|

## 4. 数据侧对照

本轮上一条视频 CID 44530666057 的两份匿名公开 XML 均为零条普通弹幕，与日志 events=0 一致。互动投票另走一条链，不能据此证明画布故障。因此前发现画质服务转发登录凭证，没有再次在线打开客户端，也未取得可证明裁字、闪烁的实时截图。

另一个历史样本 aid 114777061858486 的公开分 P 数据为 10 P 合计 34016 秒。P1 和 P5 各 3438、3245 秒，各需 10 段。ViewModels/Core/PlayerViewModel/PlayerViewModel.Danmaku.cs 约 60 行按整稿计算出 95 段，15:27:35 和 15:28:07 均报 89 次失败、0 段跳过。失败次数包含重试。预算在获取信号量前检查，排队任务仍可继续请求。建议按当前 CID 时长取段，先提交当前时间附近分片，取得并发许可后复查预算。此问题会推迟渲染输入，独立于绘制错误。

## 附录 · 可复现探针

在隔离的 BiliCopilot.Danmaku.Tests 项目中替换 Program.cs，使用部署版 DLL。下方为现状，对照组将 6*rate 改为 6，将 b[0].Alpha*.5f 改为 b[0].Alpha。没有修改正式源码或部署。

```csharp
using BiliCopilot.UI.Controls.Danmaku;
foreach(var rate in new[]{1f,1.5f,2f}){
 using var engine=NativeDanmakuEngine.Create();
 var c=DanmakuEngineConfig.CreateDefault();
 c.ViewportWidth=1000;c.ViewportHeight=300;c.RollingSpeed=6*rate;c.TextOpacity=.5f;c.RollingDurationMs=8000;
 engine.SetConfig(c);
 engine.LoadBatch(new[]{new DanmakuNativeInput{Id=1,TextHash=1,StartMs=0,DurationMs=0,FontSize=25,MeasuredWidth=160,MeasuredHeight=28,Mode=NativeDanmakuEngine.ModeRolling,Color=0xFFFFFF}},false);
 var b=new DanmakuRenderCommand[8];
 for(uint t=0;t<=10000;t+=10){
 if(!engine.TryQueryVisible(t,b,out var n)||n==0){Console.WriteLine($"rate={rate},exit_media_ms={t},wall_ms={t/rate}");break;}
 if(t==0)Console.WriteLine($"alpha={b[0].Alpha}, tintA={b[0].Alpha*.5f}");
 }
}

```
