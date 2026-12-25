using System.Buffers.Binary;
using System.Text;

namespace Haa.Engine.Ipc;

/// <summary>
/// 4-byte little-endian length-prefixed UTF-8 JSON framing over Named Pipes.
/// Supports large payloads up to 4 MiB (no 64 KiB truncation limit).
/// </summary>
public static class PipeFraming
{
    public const int MaxFrameBytes = 4 * 1024 * 1024; // 4 MiB
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task WriteFrameAsync(
        Stream stream,
        string payload,
        CancellationToken cancellationToken = default)
    {
        var body = Utf8NoBom.GetBytes(payload);
        if (body.Length > MaxFrameBytes)
        {
            throw new InvalidOperationException(
                $"IPC frame size {body.Length} bytes exceeds maximum {MaxFrameBytes} bytes.");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (body.Length > 0)
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string?> ReadFrameAsync(
        Stream stream,
        CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        var headerRead = await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0)
            return null;
        if (headerRead < 4)
            throw new EndOfStreamException("Unexpected EOF while reading 4-byte IPC frame header.");

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length > MaxFrameBytes)
        {
            throw new InvalidDataException(
                $"Incoming IPC frame length {length} exceeds maximum {MaxFrameBytes} bytes.");
        }

        if (length == 0)
            return "";

        var body = new byte[length];
        var bodyRead = await ReadExactAsync(stream, body, cancellationToken).ConfigureAwait(false);
        if (bodyRead < body.Length)
            throw new EndOfStreamException($"Unexpected EOF while reading IPC frame body ({bodyRead}/{body.Length} bytes).");

        return Utf8NoBom.GetString(body);
    }

    private static async Task<int> ReadExactAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(
                buffer.AsMemory(total, buffer.Length - total),
                cancellationToken).ConfigureAwait(false);
            if (n == 0)
                return total;
            total += n;
        }
        return total;
    }
}
