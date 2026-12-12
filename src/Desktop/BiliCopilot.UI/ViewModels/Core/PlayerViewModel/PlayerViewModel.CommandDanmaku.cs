// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Danmaku;
using BiliCopilot.UI.ViewModels.Core;
using Richasy.BiliKernel.Bili.Authorization;

namespace BiliCopilot.UI.ViewModels.Core;

/// <summary>
/// 播放器的互动弹幕（commandDanmaku）取数.
/// <para>
/// 只读：拿当前分 P 的 aid / cid 去拉 <c>DmViewReply.commandDms</c>，交给画面内卡片渲染。
/// 没有做任何写操作（投票 / 评分的提交接口在本仓内核包里也不存在，且按指令一律不接）。
/// </para>
/// </summary>
public sealed partial class PlayerViewModel
{
    private CommandDanmakuService? _commandDanmakuService;

    /// <summary>
    /// 当前媒体里互动弹幕的缓存键（aid:cid）；没有视频/分 P 信息时为空串.
    /// </summary>
    public string CommandDanmakuKey
    {
        get
        {
            if (Connector is not VideoConnectorViewModel video)
            {
                return string.Empty;
            }

            var aid = video._view?.Information.Identifier.Id;
            var cid = video._part?.Identifier.Id;
            return string.IsNullOrEmpty(aid) || string.IsNullOrEmpty(cid) ? string.Empty : $"{aid}:{cid}";
        }
    }

    /// <summary>
    /// 取当前分 P 的互动弹幕；失败或没有互动弹幕都返回空列表.
    /// </summary>
    public async Task<IReadOnlyList<CommandDanmakuItem>> GetCommandDanmakusAsync()
    {
        if (Connector is not VideoConnectorViewModel video)
        {
            return [];
        }

        var aid = video._view?.Information.Identifier.Id;
        var cid = video._part?.Identifier.Id;
        if (string.IsNullOrEmpty(aid) || string.IsNullOrEmpty(cid))
        {
            return [];
        }

        _commandDanmakuService ??= new CommandDanmakuService(this.Get<IBiliCookiesResolver>());
        return await _commandDanmakuService.GetAsync(aid, cid);
    }
}
