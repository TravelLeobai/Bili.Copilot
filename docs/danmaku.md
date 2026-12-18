# 弹幕渲染：旧引擎对照与现行实现（Rust 引擎 + Win2D 图集）

旧引擎是 `Richasy.Danmaku.Legacy` 的 `DanmakuFrostMaster` / `DanmakuRender`（Win2D SDF 路径，默认档）与
`Richasy.Danmaku.Core` 的 `DanmakuRenderer`（DirectX 路径），两者共用同一套速度/时长/描边公式。
现行实现把「时间索引 / 轨道 / 碰撞 / 每条弹幕的生命周期」搬进 Rust（`src/Native/BiliCopilot.Native/src/danmaku.rs`），
C# 只做文字测量与 Win2D 图集绘制（`NativeDanmakuCanvas.cs`）。

## 逐项对照

| 项目 | 旧引擎（DanmakuFrostMaster / DanmakuRenderer） | 现行（调整前） | 本轮处理 |
|---|---|---|---|
| 滚动速度 | `speed = value * 0.02 * scale` px/ms（`value` = `DanmakuSpeed * 5`）；`scale` 是 DPI 缩放，坐标是物理像素 | `duration = (8000 / (speed/6)) * (W+w)/W`，默认 8s 过 1920 宽的视口，约旧引擎 2 倍速 | 改回旧公式：`speed(DIP/ms) = rolling_speed * 0.02`，`duration = (W+w) / speed` |
| 宽度修正 | `AdjustRollingSpeedByWidth`：`speed * (1 + min(w*0.0015, 0.2))`，长弹幕略快，过屏时间大致一致 | 无；所有弹幕同速 | 补上：`duration = (W+w) / (speed * (1 + min(w*0.0015, 0.2)))` |
| 静止弹幕时长 | `DefaultBottomAndTopDurationMs = 3000`（`DurationMs` 非 0 时用弹幕自带） | 4000 | 改回 3000（Rust 默认、C# `CreateDefault`、面板 config 三处一致） |
| 同屏条数上限 | `SetRollingDensity(-1)`：不限条数，只由轨道容量（槽位）决定；没有槽位就丢这一条 | 另加了 `RollingDensity = 120` 的滑动窗口上限（`IsDanmakuLimit` 永远为 true） | 改回 -1，只保留轨道容量这一个约束 |
| 轨道分配 | 按像素行的 Y 槽：第一条空位放；释放条件 `X < CanvasWidth - Width - 48`（物理像素） | 固定 `lane_height` 行轨；释放需要「前一条尾已进屏（间距 16 DIP）且当前条不追尾」两个条件 | 间距 16 → 32 DIP（150% 缩放下 48 物理像素 ≈ 32 DIP）。「不追尾」条件保留：旧引擎删了它，但宽度修正后不同宽度弹幕速度不同，不加会撞 |
| 顶部/底部轨道区 | 顶部 = 视口高 × min(area, 0.75)；底部 = 视口高 × 0.5 | 顶部/底部都与滚动同一 area（100% 时铺满全屏） | 改回旧引擎的分区比例 |
| 字号缩放 | 基准字号 ×`DanmakuFontSize`；画布宽 <800 时再 ×`W/800`，字号 ≥30 时 ×0.75 | 只有 ×`DanmakuFontSize` | 未改（窗口通常 ≥800，旧引擎那两个特判是给小窗兜底的） |
| 描边 | `CanvasGeometry.CreateText(layout)` + `DrawGeometry(..., outlineSize)`：沿字形轮廓一圈的描边，再 `DrawTextLayout` 填正文 | 上下左右各偏移 `outline` 画一遍文字（四向偏移）：斜角处呈菱形、笔画偏粗 | 改回轮廓几何描边 |
| 文字格式 | `Options = EnableColorFont`（彩色 emoji 字体），滚动 `WordWrapping = Wrap`，对齐 Center | `NoPixelSnap`，`NoWrap`，左对齐 | 未改（NoPixelSnap 更清晰；`NoWrap` + 实测宽度是纹理尺寸的前提） |
| 时间来源 | mpv 时间事件做 `UpdateTime`；位置用每帧 `ElapsedTime` 推进（按真实时间，非媒体时间） | 位置由「播放位置锚点 + 单调时钟 × 倍速」外推，直接按媒体时间算 `x` | 未改（等价且不会因事件整秒截断而顿） |
| 透明度 | 建纹理时把 `opacity` 乘进文字 alpha（改了只影响新弹幕） | Rust 在 `query_visible` 里把 `text_opacity` 乘进 `alpha`，绘制时只 tint alpha | 未改（对现有一条也立即生效） |
| 渲染方式 | 每条弹幕一张 `CanvasRenderTarget`，SpriteBatch 提交；`GC.TryStartNoGCRegion` 包住绘制 | 图集页（2048 DIP 一页，最多 12 页）+ 小位图栅格缓存 + SpriteBatch | 未改（图集远省显存，且批量条数多的场景更稳） |
| 去重 / 合并 | 解析阶段按文本 hash + 20s 窗口合并，文本加 `×N` | 同（`BilibiliDanmakuParser`，Rust 做 O(n log n) 排序 + 去重） | 未改 |
| 暂停 | `Paused` → Update 里不移动 | 时钟停、按上一帧指令重画（最后一帧留屏）；隐藏才卸画布 | 未改 |

## 图集源矩形（2026-12-18）

`CanvasSpriteBatch.DrawFromSpriteSheet` 的 `sourceRect` 是 **DIP**（Win2D 取 device context 的 UnitMode，
默认 DIPS，按 bitmap.Dpi 做 DipsToPixels —— 见 Win2D 源码 `CanvasSpriteBatch.cpp: MakeSourceRect`；
本机探针：144 dpi 的 CanvasRenderTarget，源矩形 `(0,0,100,100)` 取到的正是 DIP 0..100 的区域）。
图集页是 2048 DIP 的 CanvasRenderTarget，`slotX/slotY/raster.Width/raster.Height` 本来就是 DIP。
之前 `Source` 又乘了 `_atlasScale`（dpi/96=1.5）→ 源区起点 ×2.25 px、尺寸 ×1.5：150% 缩放下字形只有 2/3、
还取到邻块内容。已改回 DIP。运行时日志 `DANMAKU | draw-session units=… dpi=… atlas-scale=…` 留证（第一帧一条）。

## 待观察

- 顶部/底部改成 0.75 / 0.5 后，弹幕密集的直播画面顶部能放的条数会少一些（和旧引擎一致）。
- 去掉 120 条上限、速度回到旧引擎的量级（过屏更慢）后，同一时刻的可见条数变多：`EngineSession` 基准 avgVis 115.5 → 198.6（30000 条随机数据），渲染压力相应上升，需要在真机上看帧耗时。
