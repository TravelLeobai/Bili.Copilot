// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using Richasy.BiliKernel.Models.Search;

namespace BiliCopilot.UI.Services.Kernel;

/// <summary>
/// Rust BiliKernel（bili-kernel-rs fork）的托管侧桥：阶段 A 低风险业务（热搜等）.
/// <para>
/// 统一三层路由里的第二层：业务优先走这里；返回 false 表示 Rust 内核不可用或失败，
/// 调用方再按只读回退规则退回原版 BiliKernel（不重复发送有副作用的请求）.
/// </para>
/// </summary>
internal static partial class RustKernelBridge
{
    private const string Dll = "bilicopilot_native";
    private const uint ExpectedKernelAbiVersion = 2;
    private static readonly ConcurrentDictionary<long, string> CachedBvidByAid = new();
    private static long _nextCancelRequestId;
    private static readonly bool CancelSupported = ProbeCancelSupport();

    /// <summary>
    /// 从已取回的 video_detail 里缓存 aid→bvid，供画质解锁少打一次 view 请求.
    /// </summary>
    internal static bool TryGetCachedBvid(long aid, out string bvid)
    {
        if (CachedBvidByAid.TryGetValue(aid, out var cached) && !string.IsNullOrEmpty(cached))
        {
            bvid = cached;
            return true;
        }

        bvid = string.Empty;
        return false;
    }

    private static void RememberBvid(long aid, string? bvid)
    {
        if (aid > 0 && !string.IsNullOrEmpty(bvid))
        {
            if (CachedBvidByAid.Count > 4096)
            {
                CachedBvidByAid.Clear();
            }

            CachedBvidByAid[aid] = bvid;
        }
    }

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_ping")]
    private static partial int PingNative();

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_abi_version")]
    private static partial uint KernelAbiVersionNative();

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_cancel")]
    private static partial int CancelNative(ulong reqId);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_hot_search")]
    private static partial IntPtr HotSearchNative(IntPtr cookieUtf8, int limit);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_search_video")]
    private static partial IntPtr SearchVideoNative(IntPtr cookieUtf8, IntPtr keywordUtf8, int page, int sort);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_search_video_cancellable")]
    private static partial IntPtr SearchVideoCancellableNative(IntPtr cookieUtf8, IntPtr keywordUtf8, int page, int sort, ulong reqId);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_my_profile")]
    private static partial IntPtr MyProfileNative(IntPtr cookieUtf8);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_search_suggest")]
    private static partial IntPtr SearchSuggestNative(IntPtr cookieUtf8, IntPtr termUtf8);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_search_suggest_cancellable")]
    private static partial IntPtr SearchSuggestCancellableNative(IntPtr cookieUtf8, IntPtr termUtf8, ulong reqId);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_video_tags")]
    private static partial IntPtr VideoTagsNative(IntPtr cookieUtf8, IntPtr bvidUtf8);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_video_relation")]
    private static partial IntPtr VideoRelationNative(IntPtr cookieUtf8, IntPtr bvidUtf8, long aid, long ownerMid);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_video_related")]
    private static partial IntPtr VideoRelatedNative(IntPtr cookieUtf8, IntPtr bvidUtf8);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_user_card")]
    private static partial IntPtr UserCardNative(IntPtr cookieUtf8, long mid);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_video_detail_composite")]
    private static partial IntPtr VideoDetailCompositeNative(IntPtr cookieUtf8, long aid);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_video_detail_composite_cancellable")]
    private static partial IntPtr VideoDetailCompositeCancellableNative(IntPtr cookieUtf8, long aid, ulong reqId);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_video_operation")]
    private static partial IntPtr VideoOperationNative(IntPtr cookieUtf8, long aid);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_video_progress")]
    private static partial IntPtr VideoProgressNative(IntPtr cookieUtf8, long aid, long cid);

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_free")]
    private static partial void FreeNative(IntPtr ptr);

    /// <summary>内核桥是否已链接可用.</summary>
    public static bool IsAvailable
    {
        get
        {
            try
            {
                return PingNative() == 1;
            }
            catch
            {
                return false;
            }
        }
    }

    private static bool ProbeCancelSupport()
    {
        try
        {
            return KernelAbiVersionNative() >= ExpectedKernelAbiVersion;
        }
        catch
        {
            return false;
        }
    }

    private static (ulong ReqId, CancellationTokenRegistration Reg) BeginNativeCancelScope(CancellationToken cancellationToken)
    {
        if (!CancelSupported || !cancellationToken.CanBeCanceled)
        {
            return (0, default);
        }

        var reqId = (ulong)Interlocked.Increment(ref _nextCancelRequestId);
        var reg = cancellationToken.Register(
            static state =>
            {
                try
                {
                    CancelNative((ulong)state!);
                }
                catch
                {
                }
            },
            reqId);
        return (reqId, reg);
    }

    /// <summary>视频分 P 列表（预取路径轻量版：只调 view/detail，不查进度/操作）；失败返回 false.</summary>
    public static bool TryGetVideoParts(
        string cookie,
        long aid,
        out List<Richasy.BiliKernel.Models.Media.VideoPart> parts,
        out string error,
        CancellationToken cancellationToken = default)
    {
        var list = new List<Richasy.BiliKernel.Models.Media.VideoPart>();
        error = string.Empty;
        if (cancellationToken.IsCancellationRequested)
        {
            parts = list;
            error = "cancelled";
            return false;
        }

        var (reqId, cancelReg) = BeginNativeCancelScope(cancellationToken);
        using var cancelScope = cancelReg;
        var ok = TryCallJson(
            cookie,
            string.Empty,
            aid,
            0,
            (c, t, a1, a2) => reqId != 0
                ? VideoDetailCompositeCancellableNative(c, a1, reqId)
                : VideoDetailCompositeNative(c, a1),
            doc =>
            {
                var data = doc.RootElement.GetProperty("data");
                if (data.TryGetProperty("view", out var viewEl))
                {
                    var mapped = BiliCopilot.UI.Services.Kernel.VideoDetailMapper.MapParts(viewEl);
                    if (mapped is not null)
                    {
                        list.AddRange(mapped);
                    }
                }

                return true;
            },
            out error);
        parts = list;
        return ok;
    }

    /// <summary>
    /// 视频详情（view/detail + archive/relation + player/wbi/v2），映射成与原版等价的 <c>VideoPlayerView</c>.
    /// detail 失败返回 false，调用方回退原版；operation / progress 失败时按原版行为保持 null.
    /// </summary>
    public static bool TryGetVideoDetail(
        string cookie,
        long aid,
        out Richasy.BiliKernel.Models.Media.VideoPlayerView? view,
        out string error,
        CancellationToken cancellationToken = default)
    {
        view = null;
        error = string.Empty;
        if (cancellationToken.IsCancellationRequested)
        {
            error = "cancelled";
            return false;
        }

        string? compositeJson = null;
        var (reqId, cancelReg) = BeginNativeCancelScope(cancellationToken);
        using var cancelScope = cancelReg;
        if (!TryCallJson(
            cookie,
            string.Empty,
            aid,
            0,
            (c, t, a1, a2) => reqId != 0
                ? VideoDetailCompositeCancellableNative(c, a1, reqId)
                : VideoDetailCompositeNative(c, a1),
            doc =>
            {
                compositeJson = doc.RootElement.GetProperty("data").GetRawText();
                return true;
            },
            out error) || compositeJson is null)
        {
            return false;
        }

        try
        {
            using var compositeDoc = JsonDocument.Parse(compositeJson);
            if (compositeDoc.RootElement.TryGetProperty("view", out var viewEl)
                && viewEl.ValueKind == JsonValueKind.Object
                && viewEl.TryGetProperty("bvid", out var bvidEl)
                && bvidEl.GetString() is { Length: > 0 } detailBvid)
            {
                var detailAid = viewEl.TryGetProperty("aid", out var aidEl) && aidEl.TryGetInt64(out var aidValue)
                    ? aidValue
                    : aid;
                RememberBvid(detailAid, detailBvid);
            }

            long cid = compositeDoc.RootElement.TryGetProperty("cid", out var cidEl) && cidEl.ValueKind == JsonValueKind.Number
                ? cidEl.GetInt64()
                : 0;

            string? operationJson = null;
            if (TryCallJson(
                cookie,
                string.Empty,
                aid,
                0,
                (c, t, a1, a2) => VideoOperationNative(c, a1),
                doc =>
                {
                    operationJson = doc.RootElement.GetProperty("data").GetRawText();
                    return true;
                },
                out _))
            {
                // ok
            }

            string? progressJson = null;
            if (cid > 0 && TryCallJson(
                cookie,
                string.Empty,
                aid,
                cid,
                (c, t, a1, a2) => VideoProgressNative(c, a1, a2),
                doc =>
                {
                    progressJson = doc.RootElement.GetProperty("data").GetRawText();
                    return true;
                },
                out _))
            {
                // ok
            }

            using var operationDoc = operationJson is null ? null : JsonDocument.Parse(operationJson);
            using var progressDoc = progressJson is null ? null : JsonDocument.Parse(progressJson);
            view = BiliCopilot.UI.Services.Kernel.VideoDetailMapper.Map(
                compositeDoc.RootElement,
                progressDoc?.RootElement,
                operationDoc?.RootElement);
            return view is not null;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            view = null;
            return false;
        }
    }

    /// <summary>相关推荐视频（Rust 内核）；失败返回 false，调用方回退原版.</summary>
    public static bool TryGetVideoRelated(
        string cookie,
        string bvid,
        out List<Richasy.BiliKernel.Models.Media.VideoInformation> videos,
        out string error)
    {
        var list = new List<Richasy.BiliKernel.Models.Media.VideoInformation>();
        error = string.Empty;
        var ok = TryCallJson(cookie, bvid, 0, 0, (c, t, a1, a2) => VideoRelatedNative(c, t), doc =>
        {
            foreach (var el in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                list.Add(ConvertVideoInfoItem(el));
            }

            return true;
        }, out error);
        videos = list;
        return ok;
    }

    /// <summary>UP 主卡片（Rust 内核，fans/attention）；失败返回 false，调用方回退原版.</summary>
    public static bool TryGetUserCard(
        string cookie,
        long mid,
        out (long Mid, string Name, string Face, long Fans, long Attention) card,
        out string error)
    {
        (long, string, string, long, long) result = default;
        error = string.Empty;
        var ok = TryCallJson(cookie, string.Empty, mid, 0, (c, t, a1, a2) => UserCardNative(c, a1), doc =>
        {
            var data = doc.RootElement.GetProperty("data");
            result = (
                data.TryGetProperty("mid", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt64() : 0,
                GetStr(data, "name"),
                GetStr(data, "face"),
                data.TryGetProperty("fans", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : 0,
                data.TryGetProperty("attention", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetInt64() : 0);
            return true;
        }, out error);
        card = result;
        return ok;
    }

    private static Richasy.BiliKernel.Models.Media.VideoInformation ConvertVideoInfoItem(JsonElement el)
    {
        var aid = el.TryGetProperty("aid", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number ? aidEl.GetInt64().ToString() : string.Empty;
        var bvid = GetStr(el, "bvid");
        var title = GetStr(el, "title");
        var cover = GetStr(el, "cover");
        Richasy.BiliKernel.Models.Appearance.BiliImage? image = null;
        if (cover.Length > 0)
        {
            if (cover.StartsWith("//", StringComparison.Ordinal))
            {
                cover = "https:" + cover;
            }

            if (Uri.TryCreate(cover, UriKind.Absolute, out var coverUri))
            {
                image = new Richasy.BiliKernel.Models.Appearance.BiliImage(coverUri);
            }
        }

        var mid = el.TryGetProperty("publisher_mid", out var midEl) && midEl.ValueKind == JsonValueKind.Number ? midEl.GetInt64().ToString() : string.Empty;
        var publisher = new Richasy.BiliKernel.Models.User.PublisherProfile
        {
            User = new Richasy.BiliKernel.Models.User.UserProfile(mid, GetStr(el, "publisher_name"), null),
            Role = "Publisher",
        };
        double? play = null, like = null, danmaku = null, favorite = null, coin = null, reply = null, share = null;
        if (el.TryGetProperty("community", out var comm) && comm.ValueKind == JsonValueKind.Object)
        {
            play = GetNum(comm, "play");
            like = GetNum(comm, "like");
            danmaku = GetNum(comm, "danmaku");
            favorite = GetNum(comm, "favorite");
            coin = GetNum(comm, "coin");
            reply = GetNum(comm, "reply");
            share = GetNum(comm, "share");
        }

        long? duration = el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : null;
        DateTimeOffset? publishTime = el.TryGetProperty("publish_time", out var pt) && pt.ValueKind == JsonValueKind.Number && pt.GetInt64() > 0
            ? DateTimeOffset.FromUnixTimeSeconds(pt.GetInt64())
            : null;
        var community = new Richasy.BiliKernel.Models.Media.VideoCommunityInformation(aid, play, danmaku, like, favorite, coin, reply, share, null);
        return new Richasy.BiliKernel.Models.Media.VideoInformation(
            new Richasy.BiliKernel.Models.Media.MediaIdentifier(aid, title, image),
            publisher,
            duration,
            bvid,
            publishTime,
            null,
            community);
    }

    /// <summary>视频标签（Rust 内核，只读公开接口）；失败返回 false，调用方回退原版.</summary>
    public static bool TryGetVideoTags(string cookie, string bvid, out List<string> tags, out string error)
    {
        var list = new List<string>();
        error = string.Empty;
        var ok = TryCallJson(cookie, bvid, 0, 0, (c, t, a1, a2) => VideoTagsNative(c, t), doc =>
        {
            foreach (var el in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                {
                    var tag = el.GetString();
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        list.Add(tag);
                    }
                }
            }

            return true;
        }, out error);
        tags = list;
        return ok;
    }

    /// <summary>当前用户对视频的点赞/投币/收藏/关注状态（Rust 内核）；未登录/失败返回 false，调用方回退原版.</summary>
    public static bool TryGetVideoRelation(
        string cookie,
        string bvid,
        long aid,
        long ownerMid,
        out (bool Liked, bool Coined, bool Favorited, bool Followed) relation,
        out string error)
    {
        relation = default;
        error = string.Empty;
        (bool, bool, bool, bool) result = default;
        var ok = TryCallJson(cookie, bvid, aid, ownerMid, VideoRelationNative, doc =>
        {
            var data = doc.RootElement.GetProperty("data");
            result = (
                data.TryGetProperty("liked", out var l) && l.GetBoolean(),
                data.TryGetProperty("coined", out var c) && c.GetBoolean(),
                data.TryGetProperty("favorited", out var f) && f.GetBoolean(),
                data.TryGetProperty("followed", out var fo) && fo.GetBoolean());
            return true;
        }, out error);
        relation = result;
        return ok;
    }

    private static bool TryCallJson(
        string cookie,
        string text,
        long arg1,
        long arg2,
        Func<IntPtr, IntPtr, long, long, IntPtr> call,
        Func<JsonDocument, bool> consume,
        out string error)
    {
        error = string.Empty;
        IntPtr result = IntPtr.Zero;
        IntPtr cookiePtr = IntPtr.Zero;
        IntPtr textPtr = IntPtr.Zero;
        try
        {
            cookiePtr = Marshal.StringToCoTaskMemUTF8(cookie ?? string.Empty);
            textPtr = Marshal.StringToCoTaskMemUTF8(text ?? string.Empty);
            result = call(cookiePtr, textPtr, arg1, arg2);
            if (result == IntPtr.Zero)
            {
                error = "rust returned null";
                return false;
            }

            var json = Marshal.PtrToStringUTF8(result) ?? string.Empty;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "rust kernel error" : "rust kernel error";
                return false;
            }

            return consume(doc);
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (result != IntPtr.Zero)
            {
                FreeNative(result);
            }

            if (textPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(textPtr);
            }

            if (cookiePtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(cookiePtr);
            }
        }
    }

    /// <summary>搜索联想词（Rust 内核）；失败返回 false，调用方回退原版.</summary>
    public static bool TryGetSearchSuggest(
        string cookie,
        string term,
        out List<Richasy.BiliKernel.Models.Search.SearchSuggestItem> items,
        out string error,
        CancellationToken cancellationToken = default)
    {
        items = [];
        error = string.Empty;
        if (cancellationToken.IsCancellationRequested)
        {
            error = "cancelled";
            return false;
        }

        IntPtr result = IntPtr.Zero;
        IntPtr cookiePtr = IntPtr.Zero;
        IntPtr termPtr = IntPtr.Zero;
        var (reqId, cancelReg) = BeginNativeCancelScope(cancellationToken);
        using var cancelScope = cancelReg;
        try
        {
            cookiePtr = Marshal.StringToCoTaskMemUTF8(cookie ?? string.Empty);
            termPtr = Marshal.StringToCoTaskMemUTF8(term ?? string.Empty);
            result = reqId != 0
                ? SearchSuggestCancellableNative(cookiePtr, termPtr, reqId)
                : SearchSuggestNative(cookiePtr, termPtr);
            if (result == IntPtr.Zero)
            {
                error = "rust returned null";
                return false;
            }

            var json = Marshal.PtrToStringUTF8(result) ?? string.Empty;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "rust kernel error" : "rust kernel error";
                return false;
            }

            foreach (var el in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                var text = GetStr(el, "text");
                var keyword = GetStr(el, "keyword");
                if (keyword.Length == 0)
                {
                    continue;
                }

                items.Add(new Richasy.BiliKernel.Models.Search.SearchSuggestItem(text.Length > 0 ? text : keyword, keyword));
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (result != IntPtr.Zero)
            {
                FreeNative(result);
            }

            if (termPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(termPtr);
            }

            if (cookiePtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(cookiePtr);
            }
        }
    }

    /// <summary>当前登录用户资料（Rust 内核，myinfo）；未登录/失败返回 false，调用方回退原版.</summary>
    public static bool TryGetMyProfile(
        string cookie,
        out Richasy.BiliKernel.Models.User.UserDetailProfile? profile,
        out string error)
    {
        profile = null;
        error = string.Empty;
        IntPtr result = IntPtr.Zero;
        IntPtr cookiePtr = IntPtr.Zero;
        try
        {
            cookiePtr = Marshal.StringToCoTaskMemUTF8(cookie ?? string.Empty);
            result = MyProfileNative(cookiePtr);
            if (result == IntPtr.Zero)
            {
                error = "rust returned null";
                return false;
            }

            var json = Marshal.PtrToStringUTF8(result) ?? string.Empty;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "rust kernel error" : "rust kernel error";
                return false;
            }

            var data = doc.RootElement.GetProperty("data");
            var mid = data.TryGetProperty("mid", out var m) && m.ValueKind == JsonValueKind.Number ? m.GetInt64().ToString() : string.Empty;
            var name = data.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
            if (mid.Length == 0 || name.Length == 0)
            {
                error = "empty profile";
                return false;
            }

            Richasy.BiliKernel.Models.Appearance.BiliImage? avatar = null;
            var face = data.TryGetProperty("face", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() ?? string.Empty : string.Empty;
            if (face.Length > 0)
            {
                if (face.StartsWith("//", StringComparison.Ordinal))
                {
                    face = "https:" + face;
                }
                else if (face.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                {
                    face = "https://" + face[7..];
                }

                if (Uri.TryCreate(face, UriKind.Absolute, out var faceUri))
                {
                    avatar = new Richasy.BiliKernel.Models.Appearance.BiliImage(faceUri);
                }
            }

            var sign = data.TryGetProperty("sign", out var sg) && sg.ValueKind == JsonValueKind.String ? sg.GetString() : null;
            int? level = data.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.Number ? lv.GetInt32() : null;
            bool? isVip = data.TryGetProperty("vip_status", out var vp) && vp.ValueKind == JsonValueKind.Number ? vp.GetInt64() == 1 : null;
            bool? isHardcore = data.TryGetProperty("is_hardcore", out var hc) && (hc.ValueKind == JsonValueKind.True || hc.ValueKind == JsonValueKind.False) ? hc.GetBoolean() : null;

            var user = new Richasy.BiliKernel.Models.User.UserProfile(mid, name, avatar);
            profile = new Richasy.BiliKernel.Models.User.UserDetailProfile(user, sign, level, isVip, isHardcore);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (result != IntPtr.Zero)
            {
                FreeNative(result);
            }

            if (cookiePtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(cookiePtr);
            }
        }
    }

    /// <summary>
    /// 视频综合搜索（Rust 内核，WBI 签名）；失败返回 false 并给出 error.
    /// sort：0=综合 1=播放 2=弹幕 3=最新（与 Rust FFI 约定的顺序一致，不是 C# 枚举顺序）.
    /// </summary>
    public static bool TrySearchVideo(
        string cookie,
        string keyword,
        int page,
        int sort,
        out List<Richasy.BiliKernel.Models.Media.VideoInformation> videos,
        out int? nextPage,
        out string error,
        CancellationToken cancellationToken = default)
    {
        videos = [];
        nextPage = null;
        error = string.Empty;
        if (cancellationToken.IsCancellationRequested)
        {
            error = "cancelled";
            return false;
        }

        IntPtr result = IntPtr.Zero;
        IntPtr cookiePtr = IntPtr.Zero;
        IntPtr keywordPtr = IntPtr.Zero;
        var (reqId, cancelReg) = BeginNativeCancelScope(cancellationToken);
        using var cancelScope = cancelReg;
        try
        {
            cookiePtr = Marshal.StringToCoTaskMemUTF8(cookie ?? string.Empty);
            keywordPtr = Marshal.StringToCoTaskMemUTF8(keyword ?? string.Empty);
            result = reqId != 0
                ? SearchVideoCancellableNative(cookiePtr, keywordPtr, page, sort, reqId)
                : SearchVideoNative(cookiePtr, keywordPtr, page, sort);
            if (result == IntPtr.Zero)
            {
                error = "rust returned null";
                return false;
            }

            var json = Marshal.PtrToStringUTF8(result) ?? string.Empty;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "rust kernel error" : "rust kernel error";
                return false;
            }

            var data = doc.RootElement.GetProperty("data");
            if (data.TryGetProperty("next_page", out var np) && np.ValueKind == JsonValueKind.Number)
            {
                nextPage = np.GetInt32();
            }

            foreach (var el in data.GetProperty("items").EnumerateArray())
            {
                videos.Add(ConvertSearchItem(el));
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (result != IntPtr.Zero)
            {
                FreeNative(result);
            }

            if (keywordPtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(keywordPtr);
            }

            if (cookiePtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(cookiePtr);
            }
        }
    }

    private static Richasy.BiliKernel.Models.Media.VideoInformation ConvertSearchItem(JsonElement el)
    {
        var aid = el.TryGetProperty("aid", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number ? aidEl.GetInt64().ToString() : string.Empty;
        var bvid = GetStr(el, "bvid");
        if (aid.Length == 0)
        {
            aid = bvid;
        }

        var title = StripHighlight(GetStr(el, "title"));
        var pic = GetStr(el, "pic");
        Richasy.BiliKernel.Models.Appearance.BiliImage? cover = null;
        if (pic.Length > 0)
        {
            if (pic.StartsWith("//", StringComparison.Ordinal))
            {
                pic = "https:" + pic;
            }

            if (Uri.TryCreate(pic, UriKind.Absolute, out var picUri))
            {
                cover = new Richasy.BiliKernel.Models.Appearance.BiliImage(picUri);
            }
        }

        var author = GetStr(el, "author");
        var mid = el.TryGetProperty("mid", out var midEl) && midEl.ValueKind == JsonValueKind.Number ? midEl.GetInt64().ToString() : string.Empty;
        Richasy.BiliKernel.Models.Appearance.BiliImage? avatar = null;
        var upic = GetStr(el, "upic");
        if (upic.Length > 0)
        {
            if (upic.StartsWith("//", StringComparison.Ordinal))
            {
                upic = "https:" + upic;
            }

            if (Uri.TryCreate(upic, UriKind.Absolute, out var upicUri))
            {
                avatar = new Richasy.BiliKernel.Models.Appearance.BiliImage(upicUri);
            }
        }

        var publisher = new Richasy.BiliKernel.Models.User.PublisherProfile
        {
            User = new Richasy.BiliKernel.Models.User.UserProfile(mid, author, avatar),
            Role = "Publisher",
        };

        long? duration = ParseDuration(GetStr(el, "duration"));
        DateTimeOffset? publishTime = el.TryGetProperty("pubdate", out var pd) && pd.ValueKind == JsonValueKind.Number && pd.GetInt64() > 0
            ? DateTimeOffset.FromUnixTimeSeconds(pd.GetInt64())
            : null;

        var community = new Richasy.BiliKernel.Models.Media.VideoCommunityInformation(
            aid,
            GetNum(el, "play"),
            GetNum(el, "danmaku"),
            GetNum(el, "like"),
            GetNum(el, "favorites"),
            null,
            GetNum(el, "review"),
            null,
            null);

        var info = new Richasy.BiliKernel.Models.Media.VideoInformation(
            new Richasy.BiliKernel.Models.Media.MediaIdentifier(aid, title, cover),
            publisher,
            duration,
            bvid,
            publishTime,
            null,
            community);
        // 对齐原版 SearchClient.ToVideoInformation：补齐 MediaType / Description / TagName / TagId 扩展数据.
        info.AddExtensionIfNotNull("MediaType", Richasy.BiliKernel.Models.MediaType.Video);
        info.AddExtensionIfNotNull(Richasy.BiliKernel.Models.Media.VideoExtensionDataId.Description, GetStr(el, "description"));
        info.AddExtensionIfNotNull(Richasy.BiliKernel.Models.Media.VideoExtensionDataId.TagName, GetStr(el, "typename"));
        info.AddExtensionIfNotNull("SearchTags", StripHighlight(GetStr(el, "tag")));
        info.AddExtensionIfNotNull(Richasy.BiliKernel.Models.Media.VideoExtensionDataId.TagId, GetStr(el, "typeid"));
        return info;
    }

    private static string GetStr(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

    private static double? GetNum(JsonElement el, string name)
        => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static string StripHighlight(string title)
        => System.Text.RegularExpressions.Regex.Replace(title ?? string.Empty, "<[^<>]+>", string.Empty);

    private static long? ParseDuration(string duration)
    {
        if (string.IsNullOrWhiteSpace(duration))
        {
            return null;
        }

        long total = 0;
        foreach (var part in duration.Split(':'))
        {
            if (!long.TryParse(part, out var n))
            {
                return null;
            }

            total = (total * 60) + n;
        }

        return total;
    }

    /// <summary>热搜榜（Rust 内核）；失败返回 false 并给出 error.</summary>
    public static bool TryGetHotSearch(string cookie, int limit, out List<HotSearchItem> items, out string error)
    {
        items = [];
        error = string.Empty;
        IntPtr result = IntPtr.Zero;
        IntPtr cookiePtr = IntPtr.Zero;
        try
        {
            cookiePtr = Marshal.StringToCoTaskMemUTF8(cookie ?? string.Empty);
            result = HotSearchNative(cookiePtr, limit);
            if (result == IntPtr.Zero)
            {
                error = "rust returned null";
                return false;
            }

            var json = Marshal.PtrToStringUTF8(result) ?? string.Empty;
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
            {
                error = doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() ?? "rust kernel error" : "rust kernel error";
                return false;
            }

            var data = doc.RootElement.GetProperty("data");
            var fallbackIndex = 0;
            foreach (var el in data.EnumerateArray())
            {
                var keyword = GetStr(el, "keyword");
                var showName = GetStr(el, "show_name");
                if (keyword.Length == 0)
                {
                    continue;
                }

                fallbackIndex++;
                var position = el.TryGetProperty("position", out var posEl) && posEl.ValueKind == JsonValueKind.Number && posEl.GetInt32() > 0
                    ? posEl.GetInt32()
                    : fallbackIndex;
                var id = el.TryGetProperty("hot_id", out var hidEl) && hidEl.ValueKind == JsonValueKind.Number
                    ? hidEl.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : keyword;
                bool? isLive = el.TryGetProperty("show_live_icon", out var liveEl) && (liveEl.ValueKind == JsonValueKind.True || liveEl.ValueKind == JsonValueKind.False)
                    ? liveEl.GetBoolean()
                    : null;
                string? liveRoomId = el.TryGetProperty("resource_id", out var ridEl) && ridEl.ValueKind == JsonValueKind.Number
                    ? ridEl.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null;
                Richasy.BiliKernel.Models.Appearance.BiliImage? icon = null;
                var iconUrl = GetStr(el, "icon");
                if (iconUrl.Length > 0)
                {
                    if (iconUrl.StartsWith("//", StringComparison.Ordinal))
                    {
                        iconUrl = "https:" + iconUrl;
                    }

                    if (Uri.TryCreate(iconUrl, UriKind.Absolute, out var iconUri))
                    {
                        icon = new Richasy.BiliKernel.Models.Appearance.BiliImage(iconUri);
                    }
                }

                items.Add(new HotSearchItem(id, position, keyword, showName.Length > 0 ? showName : keyword, isLive, liveRoomId, icon));
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
        finally
        {
            if (result != IntPtr.Zero)
            {
                FreeNative(result);
            }

            if (cookiePtr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(cookiePtr);
            }
        }
    }
}
