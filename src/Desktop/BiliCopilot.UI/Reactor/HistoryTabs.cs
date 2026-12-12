// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Models.Constants;
using BiliCopilot.UI.Toolkits;
using BiliCopilot.UI.ViewModels.View;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Richasy.BiliKernel.Models;
using static Microsoft.UI.Reactor.Factories;

namespace BiliCopilot.UI.Reactor;

/// <summary>
/// 历史页分区栏（Reactor 版）.
/// <para>
/// 与搜索页 <c>SearchShell.BuildSectionTabs</c> 是同一套受控写法：选中项由
/// <c>SelectedSection</c> 反算后传 <see cref="Optional{T}"/>.Of，回调里先按引用来比对再发命令。
/// 之前这套逻辑在 <c>HistoryHeader</c> 的 code-behind 里手写 Clear/Add + 自己同步选中，
/// 于是「指示器」和「视图模型的分区」是两套状态：页面重挂、程序化切换、快速连点时容易错位。
/// </para>
/// <para>
/// 用静态构建函数而不是 Component：调用方 <see cref="HistoryShell"/> 已经用
/// <c>UseObservableTree</c> 订阅了 <c>Sections</c>／<c>SelectedSection</c>／<c>IsSearchMode</c>，
/// 这层再包一个组件不会多拿到任何状态，反而要自己再订一遍。
/// </para>
/// </summary>
internal static class HistoryTabs
{
    /// <summary>
    /// 分区栏的固定 key：Reactor 重渲染时不重建整条 SelectorBar，只在同一实例上改选中项.
    /// </summary>
    internal const string TabsKey = "history-tabs";

    /// <summary>
    /// 按当前分区集合与选中项构建分区栏.
    /// </summary>
    /// <param name="viewModel">历史页视图模型.</param>
    internal static Element Build(HistoryPageViewModel viewModel)
    {
        var sections = viewModel.Sections;
        if (sections is null || sections.Count == 0)
        {
            return TextBlock(string.Empty);
        }

        var items = sections
            .Select(section => new SelectorBarItemData(GetSectionName(section.Type)))
            .ToArray();

        // 受控：每次 Render 都用 SelectedSection 反算选中索引，重建／重挂之后指示器仍对着当前分区，
        // 不依赖控件自己的选择状态（那正是之前「重挂后下划线和内容对不上」的来源）。
        var selectedIndex = viewModel.SelectedSection is null
            ? 0
            : sections.IndexOf(viewModel.SelectedSection);
        if (selectedIndex < 0)
        {
            // 回退到 0 是**防御**不是兜底逻辑：只有「SelectedSection 指向一个新集合里还没有的实例」
            // （例如刚追加/替换分区、VM 语义上的空分区）才会走到这里；把它当成第一项渲染，
            // 总比把 -1 传给 Optional<int> 让控件的选择项落到空处（下划线消失）要好。
            selectedIndex = 0;
        }

        return SelectorBar(
                items,
                Optional<int>.Of(selectedIndex),
                index =>
                {
                    if (index < 0 || index >= sections.Count)
                    {
                        return;
                    }

                    // 幂等：已经是当前分区就直接返回，避免「选中 → 命令 → 再渲染 → 又选中」的回环，
                    // 也避免重复发一次拉取（连点同一项不该重新请求）。
                    if (ReferenceEquals(viewModel.SelectedSection, sections[index]))
                    {
                        return;
                    }

                    viewModel.SelectSectionCommand.Execute(sections[index]);
                })
            .HAlign(HorizontalAlignment.Center)
            .VAlign(VerticalAlignment.Center)
            .WithKey(TabsKey);
    }

    private static string GetSectionName(ViewHistoryTabType type)
    {
        return type switch
        {
            ViewHistoryTabType.Video => ResourceToolkit.GetLocalizedString(StringNames.Video),
            ViewHistoryTabType.Article => ResourceToolkit.GetLocalizedString(StringNames.Article),
            ViewHistoryTabType.Live => ResourceToolkit.GetLocalizedString(StringNames.Live),
            _ => string.Empty,
        };
    }
}
