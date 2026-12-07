// Copyright (c) Bili Copilot. All rights reserved.

using BiliCopilot.UI.Services.Security;

namespace CredentialStore.Tests;

/// <summary>
/// 凭据存储层自检入口：打印一行 PASS / FAIL，并以退出码反映结果。
/// </summary>
internal static class Program
{
    private static int Main()
    {
        var line = CredentialStoreSelfTest.Run();
        Console.WriteLine(line);
        return line.StartsWith("PASS", StringComparison.Ordinal) ? 0 : 1;
    }
}