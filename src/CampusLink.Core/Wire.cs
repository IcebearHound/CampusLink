using System.Buffers.Binary;
using System.Text.Json;

namespace CampusLink.Core;

public sealed record Packet(string Type, Guid Id = default, long Offset = 0, long Size = 0,
    string? Text = null, string? Path = null, string? Hash = null, int Length = 0, int V = 1);

public static class Wire
{
    public const int Chunk = 1024 * 1024;
    public const int ClipboardBytes = 12 * Chunk;
    private const int HeaderLimit = 16 * 1024;

    public static async Task WriteAsync(Stream stream, Packet packet, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        packet = packet with { Length = data.Length };
        Validate(packet);
        var header = JsonSerializer.SerializeToUtf8Bytes(packet);
        if (header.Length > HeaderLimit) throw new InvalidDataException("消息头过大。");
        var prefix = new byte[4 + header.Length];
        BinaryPrimitives.WriteInt32BigEndian(prefix, header.Length);
        header.CopyTo(prefix.AsSpan(4));
        await stream.WriteAsync(prefix, ct);
        if (!data.IsEmpty) await stream.WriteAsync(data, ct);
    }

    public static async Task<(Packet Packet, byte[] Bytes)> ReadAsync(Stream stream, CancellationToken ct)
    {
        var prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, ct);
        int length = BinaryPrimitives.ReadInt32BigEndian(prefix);
        if (length is <= 0 or > HeaderLimit) throw new InvalidDataException("无效消息头长度。");
        var header = new byte[length];
        await stream.ReadExactlyAsync(header, ct);
        var packet = JsonSerializer.Deserialize<Packet>(header) ?? throw new InvalidDataException("缺少消息头。");
        Validate(packet);
        var data = new byte[packet.Length];
        if (data.Length > 0) await stream.ReadExactlyAsync(data, ct);
        return (packet, data);
    }

    private static void Validate(Packet p)
    {
        if (p.V != 1) throw new InvalidDataException("协议版本不兼容。请让两台设备使用同一版本。");
        int limit = p.Type switch { "chunk" => Chunk, "clip-text" => Chunk, "clip-image" => ClipboardBytes, "clip-files" => 16 * 1024, _ => 0 };
        if (p.Length < 0 || p.Length > limit || p.Type is null || p.Offset < 0 || p.Size < 0)
            throw new InvalidDataException("无效消息长度或偏移。");
    }
}
