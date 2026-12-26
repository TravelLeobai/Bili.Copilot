// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.DirectWrite;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// Win2D 的 CanvasTextFormat 对应原生 <c>IDWriteTextFormat1</c>（Win2D 内部经
/// <c>ICanvasResourceWrapperNative.GetNativeResource</c> 暴露），所以能拿到底层对象并 QI 成
/// <c>IDWriteTextFormat3</c>，再用 <c>SetFontAxisValues</c> 按当前字号写入 opsz 轴 —
/// 不限于 Segoe UI Variable 的三个命名实例，任何装了 opsz 可变字体的字族都能吃到合适的 opsz.
/// 字体没有 opsz 轴 / 取不到底层对象 / 写入失败时返回 false，由调用方回退到原字体，不影响其它字体.
/// </summary>
internal static class DirectWriteOpsz
{
    private const uint OpticalSizeTag = (uint)DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_OPTICAL_SIZE;

    private const uint WeightAxisTag = (uint)DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WEIGHT;

    private const uint WidthAxisTag = (uint)DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WIDTH;

    private static readonly Lazy<IDWriteFactory?> Factory = new(CreateFactory);

    private static readonly ConcurrentDictionary<(string Family, uint Tag), OpticalAxisRange?> AxisRangeCache = new();

    private static readonly ConcurrentDictionary<(string Family, int Weight), int> WeightCache = new();

    /// <summary>字族 opsz 轴的实测范围（min/default/max，来自 IDWriteFontResource），单位按 OpenType 为 pt.</summary>
    public readonly record struct OpticalAxisRange(float Min, float Default, float Max);

    /// <summary>
    /// 用 DirectWrite 查字族的 opsz 轴范围（不存在返回 null）；枚举系统字体集按族名匹配，结果缓存.
    /// 不写死字族名单：任何装了带 opsz 轴可变字体的字体都能自适应（中文/拉丁一样）.
    /// </summary>
    public static OpticalAxisRange? GetOpticalAxisRange(string? family)
        => GetAxisRange(family, OpticalSizeTag);

    /// <summary>查字族某个轴（如 wght / opsz）的 min/default/max；没有这个轴或轴不可变返回 null.</summary>
    public static OpticalAxisRange? GetAxisRange(string? family, uint axisTag)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return null;
        }

        return AxisRangeCache.GetOrAdd((family.Trim(), axisTag), static key => QueryAxisRange(key.Family, key.Tag));
    }

    /// <summary>字族是否带可变的 wght 轴（可变字体）.</summary>
    public static bool HasWeightAxis(string? family)
        => GetAxisRange(OpticalSizeFont.ResolveBaseFamily(family), WeightAxisTag).HasValue;

    private static readonly ConcurrentDictionary<string, int[]> AvailableWeightCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>字族实际安装的静态字重（升序去重）；查不到返回空数组.</summary>
    public static int[] GetAvailableWeights(string? family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return [];
        }

        return AvailableWeightCache.GetOrAdd(family.Trim(), static name => QueryAvailableWeights(name));
    }

    private static int[] QueryAvailableWeights(string family)
    {
        try
        {
            var factory = Factory.Value;
            if (factory is null)
            {
                return [];
            }

            factory.GetSystemFontCollection(out var collection, false);
            var familyCount = collection.GetFontFamilyCount();
            for (uint i = 0; i < familyCount; i++)
            {
                collection.GetFontFamily(i, out var fontFamily);
                fontFamily.GetFamilyNames(out var names);
                if (!MatchesFamily(names, family))
                {
                    continue;
                }

                var set = new SortedSet<int>();
                var count = fontFamily.GetFontCount();
                for (uint j = 0; j < count; j++)
                {
                    fontFamily.GetFont(j, out var font);
                    set.Add((int)font.GetWeight());
                }

                return [.. set];
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "字重：枚举字族可用静态字重失败（{Family}）", family);
        }

        return [];
    }

    private static readonly Lazy<string[]> OpticalFamilyCache = new(QueryOpticalFamilies);

    /// <summary>系统里所有带可变 opsz 轴的字族名（含各本地化名，缓存；用于识别“同族任意一档光学实例”）.</summary>
    public static string[] GetOpticalFamilies() => OpticalFamilyCache.Value;

    private static unsafe string[] QueryOpticalFamilies()
    {
        var list = new List<string>();
        try
        {
            var factory = Factory.Value;
            if (factory is null)
            {
                return [];
            }

            factory.GetSystemFontCollection(out var collection, false);
            var count = collection.GetFontFamilyCount();
            var values = stackalloc DWRITE_FONT_AXIS_VALUE[32];
            var ranges = stackalloc DWRITE_FONT_AXIS_RANGE[32];
            var buffer = stackalloc char[256];
            for (uint i = 0; i < count; i++)
            {
                collection.GetFontFamily(i, out var fontFamily);
                fontFamily.GetFont(0, out var font);
                font.CreateFontFace(out var face);
                if (face is not IDWriteFontFace5 face5)
                {
                    continue;
                }

                var axisCount = face5.GetFontAxisValueCount();
                if (axisCount == 0 || axisCount > 32)
                {
                    continue;
                }

                face5.GetFontAxisValues(values, axisCount);
                var opszIndex = uint.MaxValue;
                for (uint a = 0; a < axisCount; a++)
                {
                    if ((uint)values[a].axisTag == OpticalSizeTag)
                    {
                        opszIndex = a;
                        break;
                    }
                }

                if (opszIndex == uint.MaxValue)
                {
                    continue;
                }

                face5.GetFontResource(out var resource);
                resource.GetFontAxisRanges(ranges, axisCount);
                if (ranges[opszIndex].maxValue <= ranges[opszIndex].minValue)
                {
                    continue;
                }

                fontFamily.GetFamilyNames(out var names);
                var nameCount = names.GetCount();
                for (uint n = 0; n < nameCount; n++)
                {
                    names.GetStringLength(n, out var length);
                    if (length == 0 || length > 255)
                    {
                        continue;
                    }

                    names.GetString(n, new PWSTR(buffer), length + 1);
                    var name = new string(buffer, 0, (int)length);
                    if (!string.IsNullOrWhiteSpace(name) && !list.Contains(name, StringComparer.OrdinalIgnoreCase))
                    {
                        list.Add(name);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "opsz：枚举系统可变 opsz 字族失败");
        }

        return [.. list];
    }

    /// <summary>wght 轴范围；没有返回 null.</summary>
    public static OpticalAxisRange? GetWeightAxisRange(string? family)
        => GetAxisRange(OpticalSizeFont.ResolveBaseFamily(family), WeightAxisTag);

    /// <summary>wdth 轴范围；没有返回 null.</summary>
    public static OpticalAxisRange? GetWidthAxisRange(string? family)
        => GetAxisRange(OpticalSizeFont.ResolveBaseFamily(family), WidthAxisTag);

    private static readonly ConcurrentDictionary<string, bool> SystemFamilyExistsCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>DirectWrite 系统字体集合中是否存在指定字族名（缓存）.</summary>
    public static bool HasSystemFamily(string? family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return false;
        }

        return SystemFamilyExistsCache.GetOrAdd(family.Trim(), static name =>
        {
            try
            {
                var factory = Factory.Value;
                if (factory is null)
                {
                    return false;
                }

                factory.GetSystemFontCollection(out var collection, false);
                var familyCount = collection.GetFontFamilyCount();
                for (uint i = 0; i < familyCount; i++)
                {
                    collection.GetFontFamily(i, out var fontFamily);
                    fontFamily.GetFamilyNames(out var names);
                    if (MatchesFamily(names, name))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "opsz：检查系统字族是否存在失败（{Family}）", name);
            }

            return false;
        });
    }

    private static unsafe OpticalAxisRange? QueryAxisRange(string family, uint axisTag)
    {
        try
        {
            var factory = Factory.Value;
            if (factory is null)
            {
                return null;
            }

            factory.GetSystemFontCollection(out var collection, false);
            var familyCount = collection.GetFontFamilyCount();
            for (uint i = 0; i < familyCount; i++)
            {
                collection.GetFontFamily(i, out var fontFamily);
                fontFamily.GetFamilyNames(out var names);
                if (!MatchesFamily(names, family))
                {
                    continue;
                }

                fontFamily.GetFont(0, out var font);
                font.CreateFontFace(out var face);
                if (face is not IDWriteFontFace5 face5)
                {
                    return null;
                }

                var count = face5.GetFontAxisValueCount();
                if (count == 0 || count > 32)
                {
                    return null;
                }

                face5.GetFontResource(out var resource);
                var ranges = stackalloc DWRITE_FONT_AXIS_RANGE[(int)count];
                resource.GetFontAxisRanges(ranges, count);
                var defaults = stackalloc DWRITE_FONT_AXIS_VALUE[(int)count];
                resource.GetDefaultFontAxisValues(defaults, count);
                for (uint a = 0; a < count; a++)
                {
                    if ((uint)defaults[a].axisTag == axisTag)
                    {
                        var min = ranges[a].minValue;
                        var max = ranges[a].maxValue;
                        if (max <= min)
                        {
                            // 有 opsz 标签但轴不可变（静态字体）：按没有作.
                            return null;
                        }

                        return new OpticalAxisRange(min, defaults[a].value, max);
                    }
                }

                return null;
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "opsz：查询字族轴范围失败（{Family}）", family);
        }

        return null;
    }

    /// <summary>
    /// 直接给 Win2D 文本格式写入精确的可变字体轴值（wght / wdth / opsz），不依赖系统字体集查询，
    /// 适用于打包在 <c>ms-appx:///</c> 下的可变字体（如 Bricolage Grotesque）.
    /// </summary>
    public static unsafe bool TrySetExactFontAxes(CanvasTextFormat format, float weight, float widthValue, float opszValue)
    {
        try
        {
            if (!TryGetTextFormat3(format, out var textFormat3))
            {
                return false;
            }

            var values = stackalloc DWRITE_FONT_AXIS_VALUE[3];
            values[0] = new DWRITE_FONT_AXIS_VALUE
            {
                axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WEIGHT,
                value = weight,
            };
            values[1] = new DWRITE_FONT_AXIS_VALUE
            {
                axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WIDTH,
                value = widthValue,
            };
            values[2] = new DWRITE_FONT_AXIS_VALUE
            {
                axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_OPTICAL_SIZE,
                value = opszValue,
            };
            textFormat3!.SetFontAxisValues(values, 3);
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "精确字体轴写入失败");
            return false;
        }
    }

    /// <summary>
    /// 给 Win2D 文本格式写 opsz：字号按 DIP→pt（×0.75）换成 opsz，clamp 到该字族 DirectWrite 报的轴范围；
    /// 没有 opsz 轴的字体直接返回 false.
    /// </summary>
    public static bool TrySetOpticalSize(CanvasTextFormat format, string family, float fontSizeDip)
    {
        try
        {
            var opsz = OpticalSizeFont.ResolveOpsz(family, fontSizeDip);
            if (!opsz.HasValue)
            {
                return false;
            }

            if (!TryGetTextFormat3(format, out var textFormat3))
            {
                return false;
            }

            var value = new DWRITE_FONT_AXIS_VALUE
            {
                axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_OPTICAL_SIZE,
                value = (float)opsz.Value,
            };

            unsafe
            {
                textFormat3!.SetFontAxisValues(&value, 1);
            }

            Serilog.Log.Debug("opsz：{Family} 字号={Size} → opsz={Opsz}", family, fontSizeDip, opsz.Value);
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "opsz 写入失败（{Family}），回退原字体", family);
            return false;
        }
    }

    /// <summary>
    /// 给 Win2D 文本格式同时写 wght 与 opsz 轴（可变字体优先走 wght 轴而不是只靠 FontWeight 挑静态名）：
    /// wght 取当前字重值 clamp 到该字族 wght 轴范围；opsz 按字号换算 clamp 到 opsz 轴范围.
    /// 两个轴都没有 / 取不到底层对象 / 写入失败时返回 false，调用方回退到固定字重与命名实例.
    /// </summary>
    public static unsafe bool TryApplyFontAxes(CanvasTextFormat format, string family, float fontSizeDip, float weight, float widthValue = 0f, double? opszOverride = null)
    {
        try
        {
            var baseFamily = OpticalSizeFont.ResolveBaseFamily(family);
            var values = stackalloc DWRITE_FONT_AXIS_VALUE[3];
            var count = 0u;

            var wghtRange = GetAxisRange(baseFamily, WeightAxisTag);
            if (wghtRange.HasValue)
            {
                var wght = Math.Clamp((float)weight, wghtRange.Value.Min, wghtRange.Value.Max);
                values[count++] = new DWRITE_FONT_AXIS_VALUE
                {
                    axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WEIGHT,
                    value = wght,
                };
            }

            var wdthRange = widthValue > 0f ? GetAxisRange(baseFamily, WidthAxisTag) : null;
            if (wdthRange.HasValue)
            {
                values[count++] = new DWRITE_FONT_AXIS_VALUE
                {
                    axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_WIDTH,
                    value = Math.Clamp(widthValue, wdthRange.Value.Min, wdthRange.Value.Max),
                };
            }

            double? opsz = null;
            if (opszOverride.HasValue)
            {
                var opticalRange = GetAxisRange(baseFamily, OpticalSizeTag);
                if (opticalRange.HasValue)
                {
                    opsz = Math.Clamp(opszOverride.Value, opticalRange.Value.Min, opticalRange.Value.Max);
                }
            }
            else
            {
                opsz = OpticalSizeFont.ResolveOpsz(family, fontSizeDip);
            }

            if (opsz.HasValue)
            {
                values[count++] = new DWRITE_FONT_AXIS_VALUE
                {
                    axisTag = DWRITE_FONT_AXIS_TAG.DWRITE_FONT_AXIS_TAG_OPTICAL_SIZE,
                    value = (float)opsz.Value,
                };
            }

            if (count == 0)
            {
                return false;
            }

            if (!TryGetTextFormat3(format, out var textFormat3))
            {
                return false;
            }

            textFormat3!.SetFontAxisValues(values, count);
            Serilog.Log.Debug(
                "字体轴：{Family} 字号={Size} 字重={Weight}（{Axes}）",
                family,
                fontSizeDip,
                weight,
                wghtRange.HasValue ? "wght" + (opsz.HasValue ? "+opsz" : string.Empty) : "opsz");
            return true;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "字体轴写入失败（{Family}），回退固定字重", family);
            return false;
        }
    }

    /// <summary>
    /// 在指定字族实际安装的字重里，挑出「不小于 desiredWeight 的最轻一档」；
    /// 字族没有更重的就用它最重的；查不到就原样返回.
    /// </summary>
    public static int ResolveAvailableWeight(string? family, int desiredWeight)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return desiredWeight;
        }

        return WeightCache.GetOrAdd((family.Trim(), desiredWeight), static key => QueryAvailableWeight(key.Family, key.Weight));
    }

    private static int QueryAvailableWeight(string family, int desiredWeight)
    {
        try
        {
            // 可变字体有 wght 轴时任意字重都能插值出来：直接 clamp 到轴范围，不要被枚举出的静态字重限制.
            var wghtRange = GetAxisRange(OpticalSizeFont.ResolveBaseFamily(family), WeightAxisTag);
            if (wghtRange.HasValue)
            {
                return (int)MathF.Round(Math.Clamp((float)desiredWeight, wghtRange.Value.Min, wghtRange.Value.Max));
            }

            var factory = Factory.Value;
            if (factory is null)
            {
                return desiredWeight;
            }

            factory.GetSystemFontCollection(out var collection, false);
            var familyCount = collection.GetFontFamilyCount();
            for (uint i = 0; i < familyCount; i++)
            {
                collection.GetFontFamily(i, out var fontFamily);
                fontFamily.GetFamilyNames(out var names);
                if (!MatchesFamily(names, family))
                {
                    continue;
                }

                var count = fontFamily.GetFontCount();
                var best = -1;
                var max = 0;
                for (uint j = 0; j < count; j++)
                {
                    fontFamily.GetFont(j, out var font);
                    var weight = (int)font.GetWeight();
                    if (weight > max)
                    {
                        max = weight;
                    }

                    if (weight >= desiredWeight && (best < 0 || weight < best))
                    {
                        best = weight;
                    }
                }

                return best >= 0 ? best : (max > 0 ? max : desiredWeight);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "字重：查询字族可用字重失败（{Family}）", family);
        }

        return desiredWeight;
    }

    private static unsafe bool MatchesFamily(IDWriteLocalizedStrings names, string family)
    {
        var count = names.GetCount();
        var buffer = stackalloc char[256];
        for (uint i = 0; i < count; i++)
        {
            names.GetStringLength(i, out var length);
            if (length == 0 || length > 255)
            {
                continue;
            }

            names.GetString(i, new PWSTR(buffer), length + 1);
            if (string.Equals(new string(buffer, 0, (int)length), family, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IDWriteFactory? CreateFactory()
    {
        try
        {
            var iid = typeof(IDWriteFactory).GUID;
            var hr = PInvoke.DWriteCreateFactory(
                DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_SHARED,
                in iid,
                out var factory);
            return hr.Succeeded ? (IDWriteFactory)factory : null;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "opsz：DWrite 工厂创建失败");
            return null;
        }
    }

    /// <summary>
    /// Win2D CanvasTextFormat → ICanvasResourceWrapperNative.GetNativeResource(IDWriteTextFormat3).
    /// </summary>
    private static unsafe bool TryGetTextFormat3(CanvasTextFormat format, out IDWriteTextFormat3? result)
    {
        result = null;
        try
        {
            if (format is not WinRT.IWinRTObject winrtObject)
            {
                return false;
            }

            var unknown = winrtObject.NativeObject.ThisPtr;
            if (unknown == IntPtr.Zero)
            {
                return false;
            }

            var wrapperIid = typeof(ICanvasResourceWrapperNative).GUID;
            if (Marshal.QueryInterface(unknown, in wrapperIid, out var wrapperPtr) != 0 || wrapperPtr == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var wrapper = (ICanvasResourceWrapperNative)Marshal.GetObjectForIUnknown(wrapperPtr);
                var tfIid = typeof(IDWriteTextFormat3).GUID;
                var hr = wrapper.GetNativeResource(IntPtr.Zero, 0f, ref tfIid, out var tfPtr);
                if (hr != 0 || tfPtr == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    result = (IDWriteTextFormat3)Marshal.GetObjectForIUnknown(tfPtr);
                    return result is not null;
                }
                finally
                {
                    Marshal.Release(tfPtr);
                }
            }
            finally
            {
                Marshal.Release(wrapperPtr);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "opsz：取 CanvasTextFormat 的底层 DWrite 文本格式失败");
            return false;
        }
    }
}

/// <summary>Win2D 对象的原生互通接口（Microsoft.Graphics.Canvas.native.h / ICanvasResourceWrapperNative）.</summary>
[ComImport]
[Guid("5F10688D-EA55-4D55-A3B0-4DDB55C0C20A")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICanvasResourceWrapperNative
{
    [PreserveSig]
    int GetNativeResource(IntPtr canvasDevice, float dpi, ref Guid iid, out IntPtr resource);
}
