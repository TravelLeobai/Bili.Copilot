// Copyright (c) Bili Copilot. All rights reserved.

using System.Collections.Concurrent;

namespace BiliCopilot.UI.Toolkits;

/// <summary>
/// 光学尺寸（opsz）选面.
/// <para>
/// Segoe UI Variable（opsz 8–36pt）在 Windows 上暴露为三个命名实例：Small / Text / Display，
/// 按字号挑最合适的那个即可（小字用 Small、大字用 Display）.
/// </para>
/// <para>
/// 其它带 opsz 轴的字体不写死名单：每次经 DirectWrite 查字族的 opsz 轴范围（IDWriteFontFace5 → IDWriteFontResource），
/// 按字号换算成轴值交给 DirectWriteOpsz 写入；没有 opsz 轴的字体原样返回，不依赖轴值也不会失败.
/// </para>
/// </summary>
internal static class OpticalSizeFont
{
    /// <summary>默认拉丁字族.</summary>
    public const string DefaultLatinFamily = "Segoe UI Variable";

    /// <summary>小字光学面（micro）.</summary>
    public const string SmallFamily = "Segoe UI Variable Small";

    /// <summary>小字光学面对应的 opsz 轴值（Segoe UI Variable Small 命名实例为 8）.</summary>
    public const double SmallOpsz = 8d;

    /// <summary>正文光学面.</summary>
    public const string TextFamily = "Segoe UI Variable Text";

    /// <summary>大字光学面（display）.</summary>
    public const string DisplayFamily = "Segoe UI Variable Display";

    /// <summary>低于此字号（DIP）用 Small（micro）面.</summary>
    public const double SmallMaxSize = 13d;

    /// <summary>高于此字号（DIP）用 Display 面.</summary>
    public const double DisplayMinSize = 28d;

    /// <summary>是否属于默认拉丁字族（空 / Segoe UI / Segoe UI Variable）.</summary>
    public static bool IsDefaultLatin(string? family)
        => string.IsNullOrWhiteSpace(family)
            || family.Equals("Segoe UI", StringComparison.OrdinalIgnoreCase)
            || family.Equals("Segoe UI Variable", StringComparison.OrdinalIgnoreCase)
            || family.Equals(DefaultLatinFamily, StringComparison.OrdinalIgnoreCase);

    /// <summary>字族是否带可变 opsz 轴（每次都用 DirectWrite 实测，不写死名单）. </summary>
    public static bool HasOpticalAxis(string? family)
        => DirectWriteOpsz.GetOpticalAxisRange(ResolveBaseFamily(family)).HasValue;

    /// <summary>
    /// 取字族的小字光学档（Micro/Small）对应的 opsz 轴值：默认拉丁族用 Small 命名实例的 8；
    /// 其它第三方字体若有 opsz 轴，取该轴最小档（通常即 Micro/Small）；没有 opsz 轴返回 null.
    /// </summary>
    public static double? ResolveSmallOpsz(string? family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return null;
        }

        var baseFamily = ResolveBaseFamily(family);
        if (string.Equals(baseFamily, DefaultLatinFamily, StringComparison.OrdinalIgnoreCase))
        {
            return SmallOpsz;
        }

        var range = DirectWriteOpsz.GetOpticalAxisRange(baseFamily);
        return range.HasValue ? range.Value.Min : null;
    }

    /// <summary>
    /// 取字族的小字光学命名实例族名（优先 Micro → Small → 基族）：
    /// 默认 Segoe UI Variable 返回 Small（对应 opsz 8）；第三方可变字体若已安装 "{base} Micro" 或 "{base} Small"
    /// 命名实例则返回对应实例族名，让 XAML 文本直接吃到 micro opsz；否则返回基族.
    /// </summary>
    public static string ResolveSmallInstanceFamily(string? baseFamily)
    {
        var normalized = ResolveBaseFamily(baseFamily);
        if (string.Equals(normalized, DefaultLatinFamily, StringComparison.OrdinalIgnoreCase))
        {
            return SmallFamily;
        }

        var micro = normalized + " Micro";
        if (DirectWriteOpsz.HasSystemFamily(micro) || HasPerUserFontFamily(micro))
        {
            return micro;
        }

        var small = normalized + " Small";
        if (DirectWriteOpsz.HasSystemFamily(small) || HasPerUserFontFamily(small))
        {
            return small;
        }

        return normalized;
    }

    private static readonly ConcurrentDictionary<string, bool> PerUserFamilyExistsCache = new(StringComparer.OrdinalIgnoreCase);

    private static bool HasPerUserFontFamily(string family)
        => PerUserFamilyExistsCache.GetOrAdd(family, static name =>
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows NT\CurrentVersion\Fonts",
                    false);
                if (key is null)
                {
                    return false;
                }

                foreach (var valueName in key.GetValueNames())
                {
                    var suffixIndex = valueName.LastIndexOf(" (", StringComparison.Ordinal);
                    var installedName = (suffixIndex > 0 ? valueName[..suffixIndex] : valueName).Trim();
                    if (string.Equals(installedName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "opsz：检查每用户命名实例失败（{Family}）", name);
            }

            return false;
        });

    /// <summary>
    /// 按字号算应该给 opsz 轴的值：字号 DIP→pt（×0.75），再 clamp 到该字族 DirectWrite 报的 opsz 轴范围；
    /// 没有 opsz 轴的字体返回 null（调用方应原样用族名）.
    /// </summary>
    public static double? ResolveOpsz(string? family, double fontSize)
    {
        if (!double.IsFinite(fontSize) || fontSize <= 0)
        {
            return null;
        }

        var range = DirectWriteOpsz.GetOpticalAxisRange(ResolveBaseFamily(family));
        if (!range.HasValue)
        {
            return null;
        }

        return Math.Clamp(fontSize * 0.75d, range.Value.Min, range.Value.Max);
    }

    /// <summary>
    /// 按字号选面：默认拉丁族给 Segoe UI Variable 的光学尺寸命名实例；
    /// 其它字体（含带 opsz 轴的中文字族与没有 opsz 轴的字体）原样返回，靠系统/字体自身的回退.
    /// </summary>
    public static string ResolveFamily(string? family, double fontSize)
    {
        var baseFamily = ResolveBaseFamily(family);
        if (!string.Equals(baseFamily, DefaultLatinFamily, StringComparison.OrdinalIgnoreCase))
        {
            // 其它字族（含带 opsz 轴的中文字族）返回基名：由 DirectWrite 轴写入或系统自动光学尺寸按字号适配，
            // 不再把用户选中的某一档光学命名实例（Text/Display/Micro/Small）在所有字号上锁死.
            return baseFamily;
        }

        if (!double.IsFinite(fontSize) || fontSize <= 0)
        {
            return DefaultLatinFamily;
        }

        return fontSize <= SmallMaxSize ? SmallFamily
            : fontSize >= DisplayMinSize ? DisplayFamily
            : TextFamily;
    }

    private static readonly ConcurrentDictionary<string, string> OpticalBaseCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>光学标注后缀（字族名末尾的命名实例档位词）.</summary>
    private static readonly string[] OpticalInstanceSuffixes = ["Display", "Text", "Micro", "Small"];

    /// <summary>
    /// 把默认拉丁字族/空值归一成可以带 opsz 轴的基名（"Segoe UI Variable"）；
    /// 如果用户选的是某字族的一档光学命名实例（如 "Segoe UI Variable Display"、"xxx Text"、
    /// "xxx Micro"、"xxx Small"），且去掉后缀后的基础字族实测带 opsz 轴，则返回基础字族，
    /// 让各场景按字号重新适配光学尺寸；其余字族原样返回.
    /// </summary>
    public static string ResolveBaseFamily(string? family)
    {
        if (IsDefaultLatin(family))
        {
            return DefaultLatinFamily;
        }

        var name = family!.Trim();
        return OpticalBaseCache.GetOrAdd(name, ResolveOpticalBaseUncached);
    }

    /// <summary>
    /// 识别“同一字族里任意一款（任意光学档位 / 命名实例）”：先看自身是否带 opsz 轴；
    /// 再看是否「基础可变字族名 + 任意后缀」（不限于固定档位词，如 Sitka Banner / Segoe UI Variable Display 等）；
    /// 最后退回旧的档位词后缀识别。命中则归一到基础字族，让各场景按字号重新匹配 opsz.
    /// </summary>
    private static string ResolveOpticalBaseUncached(string name)
    {
        // 先拆「基础字族 + 光学档位后缀」：DirectWrite 的命名实例族也会报出完整可变
        // opsz 轴范围（Helvetica Now Var Text 查到的仍是 4–30 整条轴），若先查自身
        // 就会把用户选中的 Text/Display 档位当成基础字族锁死在那个 opsz 上；先拆后缀
        // 才能归一到基础字族，让 XAML 的自动光学尺寸落到 Text 略靠下、而不是直接跳
        // Small/Micro 档位.
        foreach (var suffix in OpticalInstanceSuffixes)
        {
            if (name.Length <= suffix.Length + 1 || !name.EndsWith(" " + suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = name[..^(suffix.Length + 1)].Trim();
            if (candidate.Length > 0
                && (DirectWriteOpsz.GetOpticalAxisRange(candidate).HasValue || IsPerUserOpticalFamily(candidate)))
            {
                return candidate;
            }
        }

        if (DirectWriteOpsz.GetOpticalAxisRange(name).HasValue || IsPerUserOpticalFamily(name))
        {
            return name;
        }

        // 运行时枚举所有带可变 opsz 轴的字族：只要选中名以某个这样的字族名开头（空格分隔），就归一到它.
        var opticalFamilies = DirectWriteOpsz.GetOpticalFamilies();
        var best = string.Empty;
        foreach (var baseName in opticalFamilies)
        {
            if (baseName.Length <= best.Length || name.Length <= baseName.Length + 1)
            {
                continue;
            }

            if (name.StartsWith(baseName + " ", StringComparison.OrdinalIgnoreCase))
            {
                best = baseName;
            }
        }

        return best.Length > 0 ? best : name;
    }

    private static readonly ConcurrentDictionary<string, bool> PerUserOpticalCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 每用户安装的字体（%LOCALAPPDATA%\Microsoft\Windows\Fonts）不在 DirectWrite 的
    /// 系统字体集合里（GetSystemFontCollection 看不到），这里补一条从 HKCU 字体注册表到
    /// 字体文件 fvar 的兜底：基础字族文件带 opsz 轴才算光学字族，避免把普通的
    /// 「xxx Text」静态字体误拆成基础字族.
    /// </summary>
    private static bool IsPerUserOpticalFamily(string family)
        => PerUserOpticalCache.GetOrAdd(family, static name =>
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows NT\CurrentVersion\Fonts",
                    false);
                if (key is null)
                {
                    return false;
                }

                foreach (var valueName in key.GetValueNames())
                {
                    var suffixIndex = valueName.LastIndexOf(" (", StringComparison.Ordinal);
                    var installedName = (suffixIndex > 0 ? valueName[..suffixIndex] : valueName).Trim();
                    if (!string.Equals(installedName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (key.GetValue(valueName) is string path && HasOpticalAxisInFontFile(path))
                    {
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "opsz：检查每用户字族失败（{Family}）", name);
            }

            return false;
        });

    private static bool HasOpticalAxisInFontFile(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            using var stream = File.OpenRead(path);
            if (stream.Length < 12)
            {
                return false;
            }

            // OpenType 表头与表目录都是大端；BinaryReader 是小端，不能直接用.
            stream.Position = 0;
            var signature = ReadUInt32BigEndian(stream);
            // 0x00010000 为 TrueType，OTTO 为 OpenType/CFF；ttcf 是集合文件，不在这里展开.
            if (signature is not 0x00010000 and not 0x4F54544F)
            {
                return false;
            }

            stream.Position = 4;
            var numTables = ReadUInt16BigEndian(stream);
            stream.Position = 12;
            long fvarOffset = -1;
            for (var i = 0; i < numTables; i++)
            {
                var tag = ReadUInt32BigEndian(stream);
                _ = ReadUInt32BigEndian(stream); // checksum
                var offset = ReadUInt32BigEndian(stream);
                _ = ReadUInt32BigEndian(stream); // length
                if (tag == 0x66766172) // 'fvar'
                {
                    fvarOffset = offset;
                    break;
                }
            }

            if (fvarOffset < 0 || fvarOffset + 16 > stream.Length)
            {
                return false;
            }

            stream.Position = fvarOffset + 4;
            var axesArrayOffset = ReadUInt16BigEndian(stream);
            _ = ReadUInt16BigEndian(stream); // reserved
            var axisCount = ReadUInt16BigEndian(stream);
            var axisSize = ReadUInt16BigEndian(stream);
            if (axisSize < 4 || axesArrayOffset + (axisCount * axisSize) > stream.Length - fvarOffset)
            {
                return false;
            }

            for (var a = 0; a < axisCount; a++)
            {
                stream.Position = fvarOffset + axesArrayOffset + (a * axisSize);
                if (ReadUInt32BigEndian(stream) == 0x6F70737A) // 'opsz'
                {
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "opsz：读取字族 fvar 失败（{Path}）", path);
        }

        return false;
    }

    private static ushort ReadUInt16BigEndian(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[2];
        stream.ReadExactly(buffer);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buffer);
    }

    private static uint ReadUInt32BigEndian(Stream stream)
    {
        Span<byte> buffer = stackalloc byte[4];
        stream.ReadExactly(buffer);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buffer);
    }

    /// <summary>字体链（"Segoe UI Variable, Microsoft YaHei UI"）逐段把光学命名实例归一成基础字族，空段丢弃.</summary>
    public static string ResolveBaseFamilyChain(string? familyList)
    {
        if (string.IsNullOrWhiteSpace(familyList))
        {
            return ResolveBaseFamily(familyList);
        }

        var parts = familyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return ResolveBaseFamily(familyList);
        }

        return string.Join(", ", parts.Select(ResolveBaseFamily));
    }

    /// <summary>字体链（如 "Segoe UI Variable, vivo Sans SC VF"）逐段按字号选面，空段丢弃.</summary>
    public static string ResolveFamilyChain(string? familyList, double fontSize)
    {
        if (string.IsNullOrWhiteSpace(familyList))
        {
            return ResolveFamily(familyList, fontSize);
        }

        var parts = familyList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return ResolveFamily(familyList, fontSize);
        }

        if (parts.Length == 1)
        {
            return ResolveFamily(parts[0], fontSize);
        }

        return string.Join(", ", parts.Select(part => ResolveFamily(part, fontSize)));
    }
}
