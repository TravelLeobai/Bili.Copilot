# vf_rife 命令分配器环形池补丁：实测**否定**

## 假设
`vf_rife.c` 每对源帧两次复用同一个 D3D12 命令分配器（先录 pack 链，再录 unpack 链），
按规范这是非法的，驱动只能隐式等待 → 推断每对约 60ms 的串行开销。

## 做法
8 个分配器/命令列表环形池，复用前查 `ID3D12Fence_GetCompletedValue()`，
真没完成才 `SetEventOnCompletion` + 等；提交后把该槽标记为忙到 fence 值 v。

## 结果：不成立，且更差
同一台机器、同一片源、同一规格（1242x1074，lite，×2，零拷贝全开）：

| 版本 | 推理 | 6 秒对数 | 备注 |
|---|---|---|---|
| 未打补丁（基线） | 48.1ms | 92 | 输出 49.4fps |
| 环形池 v1 | 47.4ms | 91 | 换 scale 时 DXGI_ERROR_DEVICE_RESET |
| 环形池 v2（修槽位有效位） | **128.9ms** | 54 | 更慢，等待落进了计时区 |

## 结论
- 基线里「每对墙钟 - 推理」的差值只有约 4ms，**本来就没有 60ms 的额外开销**。
  之前的 60ms 是 untimed 测量把启动时间也算进帧数除法的产物，属于测量错误。
- 环形池在 v2 让等待真的发生（槽位标记与 fence 值对不齐），反而把推理拖慢到 129ms。
- 设备重置说明这套路径对同步非常敏感，不是可以顺手改的地方。

代码保留在此分支，**不合并、不部署**。设备上的 `libmpv-2.dll` 已回退到打补丁前的版本
（备份：`Assets/libmpv/x64/libmpv-2.dll.bak-prering`）。

真正的墙是模型本身：1080p FP32 推理约 66ms/对，540p 约 15ms/对。要提 1080p 只能从
FP16 或更小的模型入手（`validate_model_tensor` 目前强制 FLOAT，需要先放开）。

---

## 回退说明（移植到 master 时补记，非分支原文）

- 这个补丁**没有被采用**：master 的源码里不含它，不要应用到当前代码上。
- 万一已经应用过：git apply -R tools/patches/vf_rife-cmdring.patch 撤销；工作区有别的改动时先 git stash。
- 设备侧配套资产也已回退：Assets/libmpv/x64/libmpv-2.dll（补丁前备份 libmpv-2.dll.bak-prering）。
  若 RIFE 报失败或出现 DXGI 设备重置，按这份备份把 dll 换回去。
- 动手前先读实测数据：docs/perf-rife-cmdring-experiment.md —— 环形池 v2 把每对推理拖慢到 128.9ms，
  比基线的 48.1ms 更差；这属于「已证伪，别重复试」的路径。