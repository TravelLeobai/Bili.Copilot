// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Models;

/// <summary>
/// 属性面板里的一组信息：一个标题 + 若干行。面板按组排成两列，组内行不跨列.
/// </summary>
/// <param name="Title">分组标题.</param>
/// <param name="Items">该组的行.</param>
public sealed record PlayerStatisticSection(string Title, IReadOnlyList<PlayerStatisticItem> Items);
