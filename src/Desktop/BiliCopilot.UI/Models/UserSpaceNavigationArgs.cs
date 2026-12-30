// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Models.User;

namespace BiliCopilot.UI.Models;

/// <summary>
/// 打开用户空间时的可选目标分区.
/// </summary>
/// <param name="Profile">用户资料.</param>
/// <param name="OpenSeason">是否直接切到「订阅合集」分区.</param>
public sealed record UserSpaceNavigationArgs(UserProfile Profile, bool OpenSeason = false);
