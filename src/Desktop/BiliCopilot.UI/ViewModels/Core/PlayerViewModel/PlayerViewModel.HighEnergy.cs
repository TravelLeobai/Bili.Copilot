// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Toolkits;
using Richasy.BiliKernel.Models.Danmaku;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器的高能进度条（弹幕密度曲线）数据。
/// <para>
/// 数据源就是弹幕初始化时已经拿到的弹幕列表，不额外请求：整段只在弹幕初始化里采样一次，
/// 之后进度条只做绘制。曲线本身是只读快照
/// （每次采样换一个新实例），所以控件可以直接按引用比较决定要不要重建几何。
/// </para>
/// </summary>
public sealed partial class PlayerViewModel
{
    private IReadOnlyList<DanmakuDensityCurveToolkit.Point> _danmakuDensityCurve = [];

    /// <summary>
    /// Gets 弹幕密度曲线：X 是视频内的秒数，Y 是 0..1 的相对密度（已做 sqrt 压缩）.
    /// </summary>
    internal IReadOnlyList<DanmakuDensityCurveToolkit.Point> DanmakuDensityCurve => _danmakuDensityCurve;

    /// <summary>
    /// 用刚拉到的弹幕列表刷新密度曲线。样本不足时按「没有曲线」处理，配方与阈值见
    /// <see cref="DanmakuDensityCurveToolkit.Sample"/>。
    /// </summary>
    /// <param name="danmakus">已拉到的弹幕列表。</param>
    internal void UpdateDanmakuDensity(IList<DanmakuInformation>? danmakus)
    {
        var curve = DanmakuDensityCurveToolkit.Sample(danmakus);
        if (curve.Count == 0)
        {
            ClearDanmakuDensity();
            return;
        }

        _danmakuDensityCurve = curve;
        OnPropertyChanged(nameof(DanmakuDensityCurve));
    }

    /// <summary>
    /// 清掉密度曲线（关闭弹幕、拉取失败、换视频时调用），进度条随之下线。
    /// </summary>
    internal void ClearDanmakuDensity()
    {
        if (_danmakuDensityCurve.Count == 0)
        {
            return;
        }

        _danmakuDensityCurve = [];
        OnPropertyChanged(nameof(DanmakuDensityCurve));
    }
}
