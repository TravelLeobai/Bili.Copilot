// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services.Notifications;

/// <summary>
/// 跨进程共享的命名对象名（命名 Mutex）.
/// <para>
/// 名字必须带**包身份**：Dev 版与商店版可以并存于同一台机器，
/// 如果两边都用同一个固定名字，一边开着的后台任务会把另一边的通知当成「前台在跑」跳过，
/// 表现为「换了包之后通知再也不来」。这里取包族名，取不到时退回固定字符串.
/// </para>
/// </summary>
internal static class NotificationIdentity
{
    private const string FallbackChannel = "Richasy.BiliCopilot";

    private static readonly Lazy<string> ChannelKey = new(ResolveChannelKey);

    /// <summary>
    /// 「一次通知检查」的互斥名：前台轮询与后台任务同时进来时，只有一个能查/能发.
    /// </summary>
    public static string NotifyMutexName => $"Local\\BiliCopilot.VideoMomentNotify.{ChannelKey.Value}";

    /// <summary>
    /// 「主界面进程存活」的标记名：主界面启动时持有，后台任务据此判断要不要跳过.
    /// </summary>
    public static string PrimaryUiMutexName => $"Local\\BiliCopilot.PrimaryUi.{ChannelKey.Value}";

    private static string ResolveChannelKey()
    {
        try
        {
            var family = Windows.ApplicationModel.Package.Current.Id.FamilyName;
            if (!string.IsNullOrWhiteSpace(family))
            {
                // 命名 Mutex 不允许反斜杠；包族名本身只有字母数字点下划线连字符，仍然过一遍过滤.
                return family.Replace('\\', '_').Replace('/', '_');
            }
        }
        catch
        {
            // 没有包身份（例如单元测试/裸 exe）就走固定名字.
        }

        return FallbackChannel;
    }
}