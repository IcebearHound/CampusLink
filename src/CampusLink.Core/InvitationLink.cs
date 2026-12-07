using System.Text;
using System.Text.RegularExpressions;

namespace CampusLink.Core;

/// <summary>A local transport format for the same one-time invitation accepted by CL1.</summary>
public static class InvitationLink
{
    public const int MaxPasteLength = 8192;
    private const string Scheme = "campuslink://";
    private const string Prefix = Scheme + "pair/";
    private const string Invalid = "请粘贴完整的 CampusLink 配对链接或旧版 CL1 口令。";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // Read the entire token, including any unexpected URL suffix. Punctuation around a
    // chat link is allowed; query strings, fragments, percent escapes and other paths are not.
    private static readonly Regex Links = new(
        """(?<![a-z0-9:/%?=+._-])campuslink://[^\s<>()\[\]{}"'“”‘’〈〉《》，。；！？、]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Create(Invitation invitation) => Prefix + Encode(Utf8.GetBytes(invitation.ToString()));

    public static Invitation Parse(string pasted)
    {
        if (pasted.Length > MaxPasteLength) throw new FormatException("粘贴的内容太长，请只复制配对链接或口令。");
        var text = pasted.Trim();
        if (text.StartsWith("CL1|", StringComparison.Ordinal)) return Invitation.Parse(text);

        var matches = Links.Matches(text);
        if (matches.Count > 1) throw new FormatException("检测到多条配对链接，请单独粘贴要使用的一条。");
        if (matches.Count != 1) throw new FormatException(Invalid);
        var link = matches[0].Value.TrimEnd('.', ',', ';');
        if (!link.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) throw new FormatException(Invalid);
        var encoded = link[Prefix.Length..];
        if (encoded.Length is 0 or > 256 || encoded.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
            throw new FormatException(Invalid);
        try
        {
            string base64 = encoded.Replace('-', '+').Replace('_', '/');
            var bytes = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
            if (!string.Equals(Encode(bytes), encoded, StringComparison.Ordinal)) throw new FormatException(Invalid);
            return Invitation.Parse(Utf8.GetString(bytes));
        }
        catch (FormatException) { throw new FormatException(Invalid); }
        catch (DecoderFallbackException) { throw new FormatException(Invalid); }
    }

    public static bool MayContainInvite(string text) =>
        text.Contains(Scheme, StringComparison.OrdinalIgnoreCase) || text.Contains("CL1|", StringComparison.Ordinal) ||
        text.Contains("/pair/#", StringComparison.Ordinal) || WebInvitationLink.MayContainInvite(text);

    private static string Encode(byte[] bytes) => Convert.ToBase64String(bytes)
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
