using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CampusLink.App;

internal readonly partial record struct StreamSourceSize(int Width,int Height)
{
    private const int MaxDimension=16_384;

    internal byte[] Encode()
    {
        var bytes=new byte[4];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes,(ushort)Width);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2),(ushort)Height);
        return bytes;
    }

    internal static StreamSourceSize? Decode(ReadOnlySpan<byte> bytes) => bytes.Length==4
        ? Validate(BinaryPrimitives.ReadUInt16LittleEndian(bytes),BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]))
        : null;

    internal static StreamSourceSize? FromProbeLine(string line)
    {
        var match=CapturedSize().Match(line);
        return match.Success
            ? Validate(int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture),
                int.Parse(match.Groups[2].Value,CultureInfo.InvariantCulture))
            : null;
    }

    private static StreamSourceSize? Validate(int width,int height) =>
        width is >=2 and <=MaxDimension && height is >=2 and <=MaxDimension ? new(width,height) : null;

    [GeneratedRegex(@"^\[[^\]]+\]: Info: Desktop resolution \[([0-9]{1,5})x([0-9]{1,5})\]")]
    private static partial Regex CapturedSize();
}
