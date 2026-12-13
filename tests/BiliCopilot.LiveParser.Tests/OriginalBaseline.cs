// Copyright (c) Bili Copilot. All rights reserved.

using System.IO.Compression;
using System.Text.Json;
using BiliCopilot.UI.Services.Live;

namespace BiliCopilot.LiveParser.Tests;

/// <summary>
/// 原始 C# 基线（改造前的 MemoryStream + ZLibStream/BrotliStream + 递归 + JsonDocument + LiveMessageParser.Parse），
/// 仅用于测试对拍与性能/分配对比基准。
/// </summary>
internal static class OriginalBaseline
{
    private const int HeaderLength = 16;
    private const int OperationMessage = 5;
    private const int OperationAuthReply = 8;

    public static void ParsePacketsOriginal(
        ReadOnlyMemory<byte> data,
        List<LiveInteractionItem> sink,
        ref bool sawAuthReply)
    {
        var offset = 0;
        while (offset + HeaderLength <= data.Length)
        {
            var packetLength = ReadInt32(data, offset);
            var headerLength = ReadUInt16(data, offset + 4);
            var protoVersion = ReadUInt16(data, offset + 6);
            var operation = ReadInt32(data, offset + 8);
            if (packetLength <= 0 || offset + packetLength > data.Length)
            {
                break;
            }

            var bodyLength = packetLength - headerLength;
            if (bodyLength < 0)
            {
                break;
            }

            var body = data.Slice(offset + headerLength, bodyLength);
            offset += packetLength;

            if (operation == OperationAuthReply)
            {
                sawAuthReply = true;
                continue;
            }

            if (operation != OperationMessage)
            {
                continue;
            }

            if (protoVersion is 2 or 3)
            {
                var decompressed = DecompressOriginal(body, protoVersion == 3);
                if (decompressed is not null)
                {
                    var (payload, length) = decompressed.Value;
                    ParsePacketsOriginal(payload.AsMemory(0, length), sink, ref sawAuthReply);
                }

                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(body);
                var root = document.RootElement;
                if (!root.TryGetProperty("cmd", out var cmdNode))
                {
                    continue;
                }

                var command = cmdNode.GetString() ?? string.Empty;
                var item = LiveMessageParser.Parse(command, root);
                if (item is not null)
                {
                    sink.Add(item);
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    private static (byte[] Buffer, int Length)? DecompressOriginal(ReadOnlyMemory<byte> body, bool isBrotli)
    {
        using var input = new ReadOnlyMemoryStream(body);
        using var output = new MemoryStream();
        using (Stream decompressor = isBrotli
            ? new BrotliStream(input, CompressionMode.Decompress)
            : new ZLibStream(input, CompressionMode.Decompress))
        {
            decompressor.CopyTo(output);
        }

        return output.Length == 0 ? null : (output.GetBuffer(), (int)output.Length);
    }

    private static int ReadInt32(ReadOnlyMemory<byte> data, int offset)
    {
        var span = data.Span;
        return (span[offset] << 24) | (span[offset + 1] << 16) | (span[offset + 2] << 8) | span[offset + 3];
    }

    private static int ReadUInt16(ReadOnlyMemory<byte> data, int offset)
    {
        var span = data.Span;
        return (span[offset] << 8) | span[offset + 1];
    }

    private sealed class ReadOnlyMemoryStream(ReadOnlyMemory<byte> buffer) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => buffer.Length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] dst, int offset, int count)
        {
            var remaining = buffer.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(count, remaining);
            buffer.Slice(_position, toCopy).Span.CopyTo(dst.AsSpan(offset, toCopy));
            _position += toCopy;
            return toCopy;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] dst, int offset, int count) => throw new NotSupportedException();
    }
}
