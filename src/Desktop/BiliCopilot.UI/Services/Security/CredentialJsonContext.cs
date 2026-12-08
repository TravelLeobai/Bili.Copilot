// Copyright (c) Bili Copilot. All rights reserved.

using System.Text.Json.Serialization;
using Richasy.BiliKernel.Models.Authorization;

namespace BiliCopilot.UI.Services.Security;

/// <summary>
/// 凭据落盘用的 JSON 上下文（全部走源生成，避免反射序列化在裁剪后失效）。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(BiliToken))]
internal sealed partial class CredentialJsonContext : JsonSerializerContext
{
}