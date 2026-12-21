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

    private static readonly Lazy<IDWriteFactory?> Factory = new(CreateFactory);

    private static readonly ConcurrentDictionary<string, bool> AxisPresenceCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 给 Win2D 文本格式写 opsz：字号按 DIP→pt（×0.75）换成 opsz，clamp 到该字族的轴范围；
    /// 已知字体用实测范围（Segoe UI Variable 8–36、vivo Sans SC VF 10–22），其它字体先问 DirectWrite 有没有 opsz 轴.
    /// </summary>
    public static bool TrySetOpticalSize(CanvasTextFormat format, string family, float fontSizeDip)
    {
        try
        {
            var opsz = OpticalSizeFont.ResolveOpsz(family, fontSizeDip);
            if (!opsz.HasValue)
            {
                if (!HasOpticalAxis(family))
                {
                    return false;
                }

                opsz = Math.Clamp(
                    fontSizeDip * 0.75d,
                    OpticalSizeFont.GenericMinOpsz,
                    OpticalSizeFont.GenericMaxOpsz);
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
    /// 用 DirectWrite 查字体族是否带 opsz 轴（枚举系统字体集，按字族名匹配，结果缓存）.
    /// 用来把 opsz 泛化到任意装了可变字体的字族，而不是只认写死的几个名字.
    /// </summary>
    public static bool HasOpticalAxis(string family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return false;
        }

        var name = family.Trim();
        return AxisPresenceCache.GetOrAdd(name, QueryHasOpticalAxis);
    }

    private static bool QueryHasOpticalAxis(string family)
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
                if (!MatchesFamily(names, family))
                {
                    continue;
                }

                fontFamily.GetFont(0, out var font);
                font.CreateFontFace(out var face);
                return FaceHasOpticalAxis(face);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "opsz：查询字体轴失败（{Family}）", family);
        }

        return false;
    }

    private static unsafe bool FaceHasOpticalAxis(IDWriteFontFace face)
    {
        if (face is not IDWriteFontFace5 face5)
        {
            return false;
        }

        var count = face5.GetFontAxisValueCount();
        if (count == 0 || count > 32)
        {
            return false;
        }

        var values = stackalloc DWRITE_FONT_AXIS_VALUE[(int)count];
        face5.GetFontAxisValues(values, count);
        for (uint i = 0; i < count; i++)
        {
            if ((uint)values[i].axisTag == OpticalSizeTag)
            {
                return true;
            }
        }

        return false;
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
