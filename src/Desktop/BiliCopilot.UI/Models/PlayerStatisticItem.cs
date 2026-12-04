// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models;

/// <summary>
/// 统计信息浮层里的一行：左边标签，右边数值，外加所属分组.
/// </summary>
/// <param name="Label">字段名.</param>
/// <param name="Value">字段值.</param>
/// <param name="Section">分组标题（播放 / 视频 / 补帧 / 显卡 / 网络与缓存 / 诊断）.</param>
public sealed record PlayerStatisticItem(string Label, string Value, string Section = "");
