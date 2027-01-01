// Copyright (c) Bili Copilot. All rights reserved.

namespace BiliCopilot.UI.Services;

/// <summary>
/// C# 14 语法试点：field 关键字与 extension(...) 扩展成员.
/// 仅用于确认 .NET 11 SDK + LangVersion=preview 下两种语法可编译并可用于后续改造.
/// </summary>
internal static class ExperimentalSyntaxProbe
{
    public static int Counter
    {
        get => field;
        set => field = value;
    }

    extension(string text)
    {
        public bool IsBlank => string.IsNullOrWhiteSpace(text);
    }

    public static string Describe()
    {
        Counter = 1;
        return "field+extension";
    }

    public static string Normalize(string? input)
        => input is null ? string.Empty : input.IsBlank ? string.Empty : input.Trim();
}
