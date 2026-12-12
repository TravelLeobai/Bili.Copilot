// Copyright (c) Bili Copilot. All rights reserved.

using CommunityToolkit.Mvvm.Input;
using System.ComponentModel;

namespace BiliCopilot.UI.ViewModels.Items;

/// <summary>
/// 收藏分区详情视图模型接口.
/// </summary>
public interface IFavoriteSectionDetailViewModel : INotifyPropertyChanged
{
    /// <summary>
    /// 分区的稳定标识（业务身份，不是集合索引）.
    /// <para>
    /// Reactor 侧拿它做 <c>WithKey</c>：分类刷新是「Sections.Clear() + 重建」，重建出来是全新的
    /// 视图模型实例，只有业务 Id 能让同一个收藏夹在前后两次渲染里被认成同一行。
    /// 用索引的话，「多一个收藏夹 / 少一个」会把后面所有行的 key 都换掉，整列表重挂。
    /// </para>
    /// <para>
    /// 【契约】key 必须<b>全局唯一</b>，且前缀与分区类型一一对应：
    /// <c>video:</c> 视频收藏夹、<c>pgc:</c> 追番/追剧、<c>ugc:</c> UGC 合集、<c>sub:</c> 订阅合集。
    /// 前缀是「不同类型的同一串 Id 不会撞车」的唯一保障，改前缀等于改 Reactor 侧的行身份。
    /// </para>
    /// </summary>
    string SectionKey { get; }

    /// <summary>
    /// 分区标题（侧栏那一行显示的文字）.
    /// </summary>
    string SectionTitle { get; }

    /// <summary>
    /// 首次加载数据.
    /// </summary>
    IAsyncRelayCommand TryFirstLoadCommand { get; }

    /// <summary>
    /// 刷新命令.
    /// </summary>
    IAsyncRelayCommand RefreshCommand { get; }
}
