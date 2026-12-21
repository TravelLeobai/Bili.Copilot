// Copyright (c) Bili Copilot. All rights reserved.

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

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_ping")]
    private static partial int PingNative();

    [LibraryImport(Dll, EntryPoint = "bilicopilot_kernel_hot_search")]
    private static partial IntPtr HotSearchNative(IntPtr cookieUtf8, int limit);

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
            foreach (var el in data.EnumerateArray())
            {
                var keyword = el.TryGetProperty("keyword", out var k) ? k.GetString() ?? string.Empty : string.Empty;
                var showName = el.TryGetProperty("show_name", out var s) ? s.GetString() ?? string.Empty : string.Empty;
                if (keyword.Length == 0)
                {
                    continue;
                }

                items.Add(new HotSearchItem(keyword, items.Count + 1, keyword, showName.Length > 0 ? showName : keyword));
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
