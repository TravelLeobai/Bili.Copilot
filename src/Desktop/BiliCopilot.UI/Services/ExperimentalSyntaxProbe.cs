// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>
/// C# 14 语法试点：field 关键字与 extension(...) 扩展成员.
/// 已在 Http3Experiment / Http3ExperimentCard 等生产链路中直接复用.
/// </summary>
internal static class ExperimentalSyntaxProbe
{
    public static int Counter
    {
        get => field;
        set => field = value < 0 ? 0 : value;
    }

    extension(string? text)
    {
        public bool IsBlank => string.IsNullOrWhiteSpace(text);

        public string OrFallback(string fallback)
            => string.IsNullOrWhiteSpace(text) ? fallback : text;

        public string TrimToMax(int maxLength)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return string.Empty;
            }

            var trimmed = text.Trim();
            return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "…";
        }
    }

    public static string Describe()
    {
        Counter = 1;
        return "field+extension";
    }

    public static string Normalize(string? input)
        => input.OrFallback(string.Empty).Trim();
}
