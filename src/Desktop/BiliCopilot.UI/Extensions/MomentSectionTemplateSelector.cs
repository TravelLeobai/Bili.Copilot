// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.ViewModels.Components;
using BiliCopilot.UI.ViewModels.Items;

namespace BiliCopilot.UI.Extensions;

internal sealed partial class MomentSectionTemplateSelector : DataTemplateSelector
{
    public DataTemplate VideoTemplate { get; set; }

    public DataTemplate ComprehensiveTemplate { get; set; }

    public DataTemplate SeasonTemplate { get; set; }

    protected override DataTemplate SelectTemplateCore(object item, DependencyObject container)
    {
        if (item is UserMomentDetailViewModel momentDetailVM)
        {
            return momentDetailVM.IsSeason()
                ? SeasonTemplate
                : momentDetailVM.IsVideo() ? VideoTemplate : ComprehensiveTemplate;
        }

        if (item is not IMomentSectionDetailViewModel)
        {
            return default;
        }

        var vm = (IMomentSectionDetailViewModel)item;
        return vm.SectionType is Models.Constants.MomentSectionType.Video or Models.Constants.MomentSectionType.SubscribedSeason
            ? VideoTemplate
            : ComprehensiveTemplate;
    }
}
