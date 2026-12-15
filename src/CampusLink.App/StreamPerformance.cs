using System.Buffers.Binary;
using System.Text.Json;

namespace CampusLink.App;

// Sunshine reports a rolling UDP payload rate and actual completed picture samples.
// Send only these numbers over the existing authenticated session; do not forward the host's API response.
internal readonly record struct StreamPerformance(int Kbps, double? Fps, int Width, int Height)
{
    private const int MaxKbps = 10_000_000, MaxDimension = 16_384, MaxFps = 1000;
    private const int Size = sizeof(int) + 3 * sizeof(ushort);

    // An unreadable snapshot or an active stream without counters isn't a disconnect.
    internal static bool NoVideoSession(JsonElement response)
    {
        if (Property(response,"sessions") is not { ValueKind:JsonValueKind.Array } sessions) return false;
        foreach (var session in sessions.EnumerateArray())
        {
            var active=Property(session,"active").ValueKind;
            if (active==JsonValueKind.False) continue;
            if (active!=JsonValueKind.True || Property(session,"control_only").ValueKind!=JsonValueKind.True)
                return false;
        }
        return true;
    }

    internal static StreamPerformance? FromSunshine(JsonElement response)
    {
        if (Property(response, "sessions") is not { ValueKind: JsonValueKind.Array } sessions) return null;
        StreamPerformance? result = null;
        foreach (var session in sessions.EnumerateArray())
        {
            if (Property(session, "active").ValueKind != JsonValueKind.True ||
                Property(session, "control_only").ValueKind != JsonValueKind.False) continue;
            // The managed host is reserved for one client. Do not combine separate streams.
            if (result is not null) return null;
            var latency = Property(session, "host_latency");
            var fps = Number(latency, "frames_total") is > 0 ? Number(latency, "recent_fps") : null;
            if (Integer(session, "measured_bitrate_kbps") is not (>= 0 and <= MaxKbps and var kbps) ||
                Integer(session, "width") is not (>= 1 and <= MaxDimension and var width) ||
                Integer(session, "height") is not (>= 1 and <= MaxDimension and var height)) return null;
            result = new(kbps, fps is >= 0 and <= MaxFps ? fps : null, width, height);
        }
        return result;
    }

    internal byte[] Encode()
    {
        var bytes = new byte[Size];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, Kbps);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), Fps is { } rate ? (ushort)Math.Round(rate * 10) : ushort.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), (ushort)Width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), (ushort)Height);
        return bytes;
    }

    internal static StreamPerformance? Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Size) return null;
        int kbps = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        int fps = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]);
        int width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]);
        return kbps is >= 0 and <= MaxKbps && (fps == ushort.MaxValue || fps <= MaxFps * 10) &&
            width is > 0 and <= MaxDimension && height is > 0 and <= MaxDimension
            ? new(kbps, fps == ushort.MaxValue ? null : fps / 10d, width, height) : null;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    private static double? Number(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetDouble(out double number) &&
            double.IsFinite(number) ? number : null;

    private static int? Integer(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out int number) ? number : null;
}
