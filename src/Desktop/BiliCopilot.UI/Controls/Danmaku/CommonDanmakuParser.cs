// Copyright (c) Bili Copilot. All rights reserved.

using Richasy.BiliKernel.Models.Danmaku;
using Richasy.Danmaku.Enums;
using Richasy.Danmaku.Models;
using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Windows.UI;

namespace BiliCopilot.UI.Controls.Danmaku;

/// <summary>
/// BiliBili 弹幕解析器.
/// </summary>
public static class BilibiliDanmakuParser
{
    private sealed class DuplicateCountHolder
    {
        public uint Value;
    }

    /// <summary>
    /// 重复合并的原始条数（DanmakuItem 本身没有这个字段，用弱表挂在对象上；
    /// 合并后的文本不再把「×N」直接写进 Text，由渲染层按计数统一加角标并缩放字号/字重）.
    /// </summary>
    private static readonly ConditionalWeakTable<DanmakuItem, DuplicateCountHolder> DuplicateCounts = new();

    /// <summary>取重复合并条数（未合并 = 1）.</summary>
    public static uint GetDuplicateCount(DanmakuItem item)
        => DuplicateCounts.TryGetValue(item, out var holder) ? Math.Max(1u, holder.Value) : 1u;

    private static void SetDuplicateCount(DanmakuItem item, uint count)
    {
        if (count <= 1)
        {
            return;
        }

        DuplicateCounts.GetValue(item, static _ => new DuplicateCountHolder()).Value = count;
    }

    /// <summary>
    /// 给旧渲染器（DanmakuMaster / Win2D 旧渲染器）用的文本角标：它们不认侧表计数，
    /// 仍把「×N」拼进 Text；原生画布路径不加，改由画布按 MergeTotalCount 动态画角标.
    /// </summary>
    public static void AppendDuplicateBadges(IReadOnlyList<DanmakuItem>? items)
    {
        if (items is null)
        {
            return;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var count = GetDuplicateCount(item);
            if (count > 1
                && (item.Mode == DanmakuMode.Rolling || item.Mode == DanmakuMode.Top || item.Mode == DanmakuMode.Bottom))
            {
                item.Text = $"{item.Text}\u00D7{count}";
            }
        }
    }

    /// <summary>
    /// 从 protobuf 弹幕列表中获取弹幕.
    /// </summary>
    /// <returns>弹幕条目列表.</returns>
    public static List<DanmakuItem> GetDanmakuList(IEnumerable<DanmakuInformation> danmakuElems, bool mergeDuplicate)
    {
        var elems = danmakuElems as IReadOnlyList<DanmakuInformation> ?? danmakuElems.ToList();
        if (elems.Count == 0)
        {
            return [];
        }

        if (BiliCopilot.UI.Services.Danmaku.DanmakuAccountFilterService.HasActiveRules)
        {
            var filtered = new List<DanmakuInformation>(elems.Count);
            for (var i = 0; i < elems.Count; i++)
            {
                var elem = elems[i];
                if (!BiliCopilot.UI.Services.Danmaku.DanmakuAccountFilterService.ShouldBlock(elem.Content))
                {
                    filtered.Add(elem);
                }
            }

            elems = filtered;
            if (elems.Count == 0)
            {
                return [];
            }
        }

        if (NativeDanmakuEngine.Available && TryGetDanmakuListNative(elems, mergeDuplicate, out var nativeList))
        {
            return nativeList;
        }

        return GetDanmakuListManagedOnly(elems, mergeDuplicate);
    }

    /// <summary>
    /// 使用 Rust 原生引擎完成批量 O(n log n) 排序与 20,000ms 滑动窗口去重，仅对保留条目构造托管对象.
    /// </summary>
    private static bool TryGetDanmakuListNative(
        IReadOnlyList<DanmakuInformation> elems,
        bool mergeDuplicate,
        out List<DanmakuItem> list)
    {
        list = [];
        var count = elems.Count;
        var inputPool = ArrayPool<DanmakuNativeInput>.Shared;
        var resultPool = ArrayPool<DanmakuBatchResult>.Shared;
        var inputs = inputPool.Rent(count);
        var results = resultPool.Rent(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var elem = elems[i];
                var startPos = elem.StartPosition;
                var startMs = startPos < 0 ? 0u : (uint)(startPos * 1000d);
                inputs[i] = new DanmakuNativeInput
                {
                    Id = ParseIdFast(elem.Id),
                    TextHash = NativeDanmakuEngine.ComputeTextHash(elem.Content),
                    SourceIndex = (uint)i,
                    StartMs = startMs,
                    DurationMs = 0,
                    Color = elem.Color & 0xFFFFFFu,
                    FontSize = elem.FontSize,
                    MeasuredWidth = 0f,
                    MeasuredHeight = 0f,
                    Mode = NativeDanmakuEngine.MapProtocolMode(elem.Mode),
                    Flags = startPos < 0 ? NativeDanmakuEngine.InputFlagNoMerge : (byte)0,
                };
            }

            if (!NativeDanmakuEngine.TryMergeAndSort(
                    inputs.AsSpan(0, count),
                    mergeDuplicate,
                    results.AsSpan(0, count),
                    out var written))
            {
                return false;
            }

            list = new List<DanmakuItem>(written);
            for (var i = 0; i < written; i++)
            {
                ref readonly var r = ref results[i];
                var item = ParseDanmakuItem(elems[(int)r.SourceIndex]);
                if (item is null)
                {
                    Debug.WriteLine($"Failed to create danmaku: {elems[(int)r.SourceIndex].Content}");
                    continue;
                }

                if (r.DuplicateCount > 1
                    && (item.Mode == DanmakuMode.Rolling || item.Mode == DanmakuMode.Top || item.Mode == DanmakuMode.Bottom))
                {
                    SetDuplicateCount(item, r.DuplicateCount);
                }

                list.Add(item);
            }

            return true;
        }
        finally
        {
            inputPool.Return(inputs);
            resultPool.Return(results);
        }
    }

    /// <summary>
    /// 托管回退路径：用 ArrayPool 索引排序 + 单趟滑动窗口去重，消除递归归并的数组分配与二次全表扫描.
    /// </summary>
    internal static List<DanmakuItem> GetDanmakuListManagedOnly(
        IReadOnlyList<DanmakuInformation> elems,
        bool mergeDuplicate)
    {
        var count = elems.Count;
        if (count == 0)
        {
            return [];
        }

        var entryPool = ArrayPool<ManagedSortEntry>.Shared;
        var dupPool = ArrayPool<uint>.Shared;
        var entries = entryPool.Rent(count);
        var dupCounts = dupPool.Rent(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                var elem = elems[i];
                var startMs = elem.StartPosition < 0 ? 0u : (uint)(elem.StartPosition * 1000d);
                entries[i] = new ManagedSortEntry(startMs, ParseIdFast(elem.Id), i);
            }

            Array.Sort(entries, 0, count);

            var list = new List<DanmakuItem>(count);
            var lastRep = mergeDuplicate
                ? new Dictionary<string, (int ListIndex, uint StartMs)>(Math.Min(count, 4096), StringComparer.Ordinal)
                : null;

            for (var i = 0; i < count; i++)
            {
                var entry = entries[i];
                var elem = elems[entry.SourceIndex];

                if (mergeDuplicate && lastRep is not null && elem.StartPosition >= 0)
                {
                    var mode = (DanmakuMode)elem.Mode;
                    if (mode == DanmakuMode.Rolling || mode == DanmakuMode.Top || mode == DanmakuMode.Bottom)
                    {
                        var key = elem.Content ?? string.Empty;
                        if (lastRep.TryGetValue(key, out var rep)
                            && entry.StartMs - rep.StartMs <= NativeDanmakuEngine.DuplicateMergeWindowMs)
                        {
                            dupCounts[rep.ListIndex]++;
                            continue;
                        }

                        var parsed = ParseDanmakuItem(elem);
                        if (parsed is null)
                        {
                            Debug.WriteLine($"Failed to create danmaku: {elem.Content}");
                            continue;
                        }

                        var listIdx = list.Count;
                        dupCounts[listIdx] = 1;
                        list.Add(parsed);
                        lastRep[key] = (listIdx, entry.StartMs);
                        continue;
                    }
                }

                var item = ParseDanmakuItem(elem);
                if (item is not null)
                {
                    dupCounts[list.Count] = 1;
                    list.Add(item);
                }
                else
                {
                    Debug.WriteLine($"Failed to create danmaku: {elem.Content}");
                }
            }

            if (mergeDuplicate)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (dupCounts[i] > 1)
                    {
                        SetDuplicateCount(list[i], dupCounts[i]);
                    }
                }
            }

            return list;
        }
        finally
        {
            entryPool.Return(entries);
            dupPool.Return(dupCounts);
        }
    }

    private static ulong ParseIdFast(string? id)
        => ulong.TryParse(id, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0UL;

    /// <summary>
    /// Return null if danmaku can't be parsed.
    /// </summary>
    private static DanmakuItem ParseDanmakuItem(DanmakuInformation danmakuElem)
    {
        try
        {
            var danmakuItem = new DanmakuItem()
            {
                Id = danmakuElem.Id,
                HasBorder = false,
                Text = danmakuElem.Content,
                TextColor = ParseColor(danmakuElem.Color),
            };

            var startMs = danmakuElem.StartPosition * 1000;
            if (startMs < 0)
            {
                startMs = 0;
            }

            danmakuItem.StartMs = (uint)startMs;

            var mode = danmakuElem.Mode;
            danmakuItem.Mode = danmakuElem.Mode switch
            {
                1 => DanmakuMode.Rolling,
                4 => DanmakuMode.Bottom,
                5 => DanmakuMode.Top,
                6 => DanmakuMode.ReverseRolling,
                7 => DanmakuMode.Advanced,
                _ => DanmakuMode.Unknown,
            };

            var fontSize = danmakuElem.FontSize;
            switch (danmakuItem.Mode)
            {
                case DanmakuMode.Rolling:
                case DanmakuMode.Bottom:
                case DanmakuMode.Top:
                case DanmakuMode.ReverseRolling:
                    {
                        fontSize -= fontSize % 2 == 1 ? 3 : 2;
                        break;
                    }

                case DanmakuMode.Advanced:
                    {
                        fontSize += 4; // Experimental adjustment
                        break;
                    }
            }

            if (fontSize < 2)
            {
                fontSize = 2;
            }

            danmakuItem.BaseFontSize = fontSize;

            if (danmakuItem.Mode == DanmakuMode.Advanced)
            {
                var content = danmakuElem.Content;
                if (!content.StartsWith("[") || !content.EndsWith("]"))
                {
                    return null;
                }

                danmakuItem.AllowDensityControl = false;

                string[] valueArray;
                try
                {
                    using var document = JsonDocument.Parse(content);

                    // 单趟枚举：原来先 Count() 再在循环里 ElementAt(i)，
                    // EnumerateArray 的 ElementAt 每次都从头重扫 —— O(n²)，
                    // 高级弹幕的数组长度约 5~11，实测量级不大但纯属浪费，且每条弹幕都要付一次。
                    var builder = new List<string?>(8);
                    foreach (var element in document.RootElement.EnumerateArray())
                    {
                        builder.Add(element.GetString());
                    }

                    valueArray = builder.ToArray();

                    if (valueArray.Length < 5)
                    {
                        return null;
                    }

                    danmakuItem.Text = WebUtility.HtmlDecode(valueArray[4]).Replace("/n", "\n").Replace("\\n", "\n");
                    if (string.IsNullOrWhiteSpace(danmakuItem.Text))
                    {
                        return null;
                    }

                    danmakuItem.StartX = string.IsNullOrWhiteSpace(valueArray[0]) ? 0f : ParseFloat(valueArray[0]);
                    danmakuItem.StartY = string.IsNullOrWhiteSpace(valueArray[1]) ? 0f : ParseFloat(valueArray[1]);
                    danmakuItem.EndX = danmakuItem.StartX;
                    danmakuItem.EndY = danmakuItem.StartY;

                    var opacitySplit = valueArray[2].Split('-');
                    danmakuItem.StartAlpha = (byte)(Math.Max(ParseFloat(opacitySplit[0]), 0) * byte.MaxValue);
                    danmakuItem.EndAlpha = opacitySplit.Length > 1 ? (byte)(Math.Max(ParseFloat(opacitySplit[1]), 0) * byte.MaxValue) : danmakuItem.StartAlpha;

                    danmakuItem.DurationMs = (ulong)(ParseFloat(valueArray[3]) * 1000);
                    danmakuItem.TranslationDurationMs = danmakuItem.DurationMs;
                    danmakuItem.TranslationDelayMs = 0;
                    danmakuItem.AlphaDurationMs = danmakuItem.DurationMs;
                    danmakuItem.AlphaDelayMs = 0;

                    if (valueArray.Length >= 7)
                    {
                        danmakuItem.RotateZ = string.IsNullOrWhiteSpace(valueArray[5]) ? 0f : ParseFloat(valueArray[5]);
                        danmakuItem.RotateY = string.IsNullOrWhiteSpace(valueArray[6]) ? 0f : ParseFloat(valueArray[6]);
                    }
                    else
                    {
                        danmakuItem.RotateZ = 0f;
                        danmakuItem.RotateY = 0f;
                    }

                    if (valueArray.Length >= 11)
                    {
                        danmakuItem.EndX = string.IsNullOrWhiteSpace(valueArray[7]) ? 0f : ParseFloat(valueArray[7]);
                        danmakuItem.EndY = string.IsNullOrWhiteSpace(valueArray[8]) ? 0f : ParseFloat(valueArray[8]);
                        if (!string.IsNullOrWhiteSpace(valueArray[9]))
                        {
                            danmakuItem.TranslationDurationMs = (ulong)ParseFloat(valueArray[9]);
                        }

                        if (!string.IsNullOrWhiteSpace(valueArray[10]))
                        {
                            var translationDelayValue = valueArray[10];
                            danmakuItem.TranslationDelayMs = translationDelayValue == "０"
                                ? 0 : (ulong)ParseFloat(translationDelayValue);
                        }
                    }

                    danmakuItem.HasOutline = false;
                    danmakuItem.FontFamilyName = BiliCopilot.UI.Services.UiFontService.CurrentFamilyString;
                    danmakuItem.KeepDefinedFontSize = true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to parse advanced mode danmaku: {content} Exception: {ex.Message}");
                    return null;
                }
            }

            return danmakuItem;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to parse danmaku: {danmakuElem.Id} Exception: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 高级弹幕的数值字段一律按不变文化解析.
    /// <para>
    /// 高级弹幕参数是 <c>0.5</c> / <c>1.0</c> 这种点号小数：在 <c>de-DE</c>、<c>fr-FR</c> 这类
    /// 以逗号为小数分隔符的区域设置下，<c>float.Parse(s)</c> 用当前文化会直接抛
    /// <see cref="FormatException"/>，而外层 catch 会把整条弹幕丢掉 —— 表现为「换个系统语言，高级弹幕消失」。
    /// 用不变文化即与协议约定一致。
    /// </para>
    /// </summary>
    /// <param name="value">待解析字符串.</param>
    /// <returns>解析结果.</returns>
    private static float ParseFloat(string value)
        => float.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static Color ParseColor(uint colorValue)
    {
        colorValue = colorValue & 0xFFFFFF; // Ingore alpha
        var b = 0xFF & colorValue;
        var g = (0xFF00 & colorValue) >> 8;
        var r = (0xFF0000 & colorValue) >> 16;
        return Color.FromArgb(byte.MaxValue, (byte)r, (byte)g, (byte)b);
    }

    private readonly struct ManagedSortEntry(uint startMs, ulong id, int sourceIndex) : IComparable<ManagedSortEntry>
    {
        public readonly uint StartMs = startMs;
        public readonly ulong Id = id;
        public readonly int SourceIndex = sourceIndex;

        public int CompareTo(ManagedSortEntry other)
        {
            var cmp = StartMs.CompareTo(other.StartMs);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = Id.CompareTo(other.Id);
            return cmp != 0 ? cmp : SourceIndex.CompareTo(other.SourceIndex);
        }
    }
}
