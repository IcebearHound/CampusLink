using System.Text;

namespace CampusLink.Core;

/// <summary>Committed text from the controller's local IME, separate from remote keyboard shortcuts.</summary>
public static class DesktopText
{
    public const int MaxCharacters = 512;
    private static readonly UTF8Encoding Utf8 = new(false,true);
    private static bool Valid(string text) => text.Length is > 0 and <= MaxCharacters && !text.Any(char.IsControl);

    public static byte[]? Encode(string text)
    {
        if (!Valid(text)) return null;
        try { return Utf8.GetBytes(text); }
        catch (EncoderFallbackException) { return null; }
    }

    public static string? Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length>MaxCharacters*4) return null;
        try
        {
            string text=Utf8.GetString(bytes);
            return Valid(text) ? text : null;
        }
        catch (DecoderFallbackException) { return null; }
    }
}
