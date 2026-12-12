using System.Text;

namespace Espmon.Service;

/// <summary>
/// Framing for the Espmon.Service pipe, shared by the service and the client:
/// a 10 byte <see cref="FrameHeader"/> followed by a protocol struct.
/// </summary>
public static class ServiceFrame
{
    public const string PipeName = "Espmon.Service";
    public const int ProtocolVersion = 4; // SERVICE_PROTOCOL_VERSION in service_protocol.h
    /// <summary>Upper bound on a payload; larger frames are treated as corruption.</summary>
    public const int MaxPayload = 1024 * 1024;

    /// <summary>Serializes a header plus payload into one buffer, ready to write.</summary>
    public static byte[] Encode<T>(ServiceCommand command, uint requestId, bool more, in T message)
        where T : struct, IServiceMessage<T>
    {
        var size = message.SizeOfStruct;
        var buffer = new byte[FrameHeader.StructMaxSize + size];
        var header = new FrameHeader
        {
            Command = command,
            Flags = more ? (byte)FrameFlags.FrameFlagMore : (byte)FrameFlags.FrameFlagNone,
            RequestID = requestId,
            Length = (uint)size
        };
        if (!header.TryWrite(buffer, out var headerLength) || headerLength != FrameHeader.StructMaxSize
            || !message.TryWrite(buffer.AsSpan(headerLength), out var written) || written != size)
        {
            throw new InvalidOperationException($"Could not serialize {typeof(T).Name}");
        }
        return buffer;
    }

    /// <summary>Reads one frame. Throws <see cref="EndOfStreamException"/> when the pipe closes.</summary>
    public static async Task<(FrameHeader Header, byte[] Payload)> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var headerBytes = new byte[FrameHeader.StructMaxSize];
        await stream.ReadExactlyAsync(headerBytes, cancellationToken);
        if (!FrameHeader.TryRead(headerBytes, out var header, out _) || header.Length > MaxPayload)
        {
            throw new InvalidDataException("Invalid frame header");
        }
        var payload = new byte[header.Length];
        if (payload.Length > 0) await stream.ReadExactlyAsync(payload, cancellationToken);
        return (header, payload);
    }

    /// <summary>Parses a payload, throwing if it is malformed.</summary>
    public static T Decode<T>(ReadOnlySpan<byte> payload) where T : struct, IServiceMessage<T>
    {
        if (!T.TryRead(payload, out var result, out _)) throw new InvalidDataException($"Malformed {typeof(T).Name}");
        return result;
    }

    /// <summary>Every response starts with a <see cref="Status"/>, whatever its type.</summary>
    public static Status DecodeStatus(ReadOnlySpan<byte> payload)
    {
        if (!Status.TryRead(payload, out var status, out _)) throw new InvalidDataException("Malformed response status");
        return status;
    }

    public static Status Ok => new() { Result = ServiceResult.ResultOK, Message = string.Empty };

    public static Status Fail(ServiceResult result, string message) => new() { Result = result, Message = Truncate(message, 255) };

    /// <summary>True if <paramref name="value"/> fits a char[capacity] field (UTF-8, NUL excluded).</summary>
    public static bool Fits(string? value, int capacity) => value == null || Encoding.UTF8.GetByteCount(value) < capacity;

    static string Truncate(string value, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) <= maxBytes) return value;
        var chars = value.AsSpan();
        while (Encoding.UTF8.GetByteCount(chars) > maxBytes - 3) chars = chars[..^1];
        return string.Concat(chars, "...");
    }
}
