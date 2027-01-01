// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Danmaku
{
    /// <summary>
    /// 弹幕解析单测只需要解析行为；账号屏蔽规则由独立功能负责，这里用空规则桩保持测试无 UI 依赖.
    /// </summary>
    internal static class DanmakuAccountFilterService
    {
        public static bool HasActiveRules => false;

        public static bool ShouldBlock(string content) => false;
    }
}

namespace BiliCopilot.UI.Services
{
    internal static class UiFontService
    {
        public const string CurrentFamilyString = "Segoe UI Variable, Microsoft YaHei UI";
    }
}
