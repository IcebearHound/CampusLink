using System;
#if !NETFRAMEWORK
using System.Buffers.Binary;
#endif

namespace CampusLink.Core;

public enum DesktopInputKind : byte { Move, MouseDown, MouseUp, Wheel, KeyDown, KeyUp, ReleaseAll }

#if NETFRAMEWORK
internal readonly struct DesktopInput(DesktopInputKind kind, ushort x, ushort y, int detail)
{
    internal readonly DesktopInputKind Kind=kind;
    internal readonly ushort X=x, Y=y;
    internal readonly int Detail=detail;

    internal static bool TryRead(byte[] bytes,out DesktopInput input)
    {
        input=default;
        return bytes.Length==9 && Decode((DesktopInputKind)bytes[0],BitConverter.ToUInt16(bytes,1),
            BitConverter.ToUInt16(bytes,3),BitConverter.ToInt32(bytes,5),out input);
    }
#else
public readonly record struct DesktopInput(DesktopInputKind Kind, ushort X = 0, ushort Y = 0, int Detail = 0)
{
    public byte[] Encode()
    {
        var bytes = new byte[9];
        bytes[0] = (byte)Kind;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(1), X);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(3), Y);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), Detail);
        return bytes;
    }

    public static bool TryRead(ReadOnlySpan<byte> bytes, out DesktopInput input)
    {
        input = default;
        if (bytes.Length != 9) return false;
        var kind = (DesktopInputKind)bytes[0];
        int detail = BinaryPrimitives.ReadInt32LittleEndian(bytes[5..]);
        return Decode(kind, BinaryPrimitives.ReadUInt16LittleEndian(bytes[1..]), BinaryPrimitives.ReadUInt16LittleEndian(bytes[3..]), detail,out input);
    }
#endif

    private static bool Decode(DesktopInputKind kind,ushort x,ushort y,int detail,out DesktopInput input)
    {
        input=default;
        if (!(kind switch
        {
            DesktopInputKind.Move or DesktopInputKind.ReleaseAll => detail == 0,
            DesktopInputKind.MouseDown or DesktopInputKind.MouseUp => detail is >= 1 and <= 5,
            DesktopInputKind.Wheel => detail is >= -1200 and <= 1200 and not 0,
            DesktopInputKind.KeyDown or DesktopInputKind.KeyUp => detail is > 0 and <= 254,
            _ => false
        })) return false;
        input = new(kind,x,y,detail);
        return true;
    }
}
