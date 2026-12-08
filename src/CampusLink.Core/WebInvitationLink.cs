using System.Text.RegularExpressions;

namespace CampusLink.Core;

/// <summary>Recognizes the browser workspace's links without navigating to a pasted origin.</summary>
public static class WebInvitationLink
{
    public const string Workspace = "https://icebearhound.github.io/CampusLink/";
    internal const string PackedPrefix = "#invite=z1.";
    internal const int MaxInviteFragment = 45_000;
    private const int MaxLength = 46_000;
    private static readonly Regex Links = new(
        """(?<![a-z0-9:/%?=+._@-])https://icebearhound\.github\.io/CampusLink/#(?:code|room|invite)=[^\s<>()\[\]{}"'“”‘’〈〉《》，。；！？、]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Code = new("^#(?:code|room)=[0-9A-HJKMNP-TV-Z]{8}$", RegexOptions.CultureInvariant);
    private static readonly Regex Packed = new(@"\A#invite=z1\.[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant);

    internal static bool IsPacked(string fragment) => fragment.Length <= MaxInviteFragment && Packed.IsMatch(fragment);

    public static bool MayContainInvite(string text) =>
        text.Contains(Workspace + "#code=", StringComparison.OrdinalIgnoreCase) ||
        text.Contains(Workspace + "#room=", StringComparison.OrdinalIgnoreCase) ||
        text.Contains(Workspace + "#invite=", StringComparison.OrdinalIgnoreCase);

    public static bool IsWorkspace(Uri uri) => uri.IsAbsoluteUri &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IdnHost == "icebearhound.github.io" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.AbsolutePath == "/CampusLink/";

    public static bool IsDataDescription(string? sdp) => sdp is { Length: > 0 and <= 12000 } &&
        (sdp.StartsWith("v=0\r\n",StringComparison.Ordinal) || sdp.StartsWith("v=0\n",StringComparison.Ordinal)) &&
        sdp.Split('\n').Count(line => line.StartsWith("m=",StringComparison.Ordinal)) == 1 &&
        sdp.Split('\n').Any(line => line.StartsWith("m=application ",StringComparison.Ordinal));

    public static Uri Parse(string text)
    {
        const string invalid = "请粘贴完整的 CampusLink 网页配对链接。";
        if (text.Length > MaxLength) throw new FormatException("链接内容太长，请只复制配对链接。");
        var matches = Links.Matches(text);
        if (matches.Count > 1) throw new FormatException("检测到多条网页配对链接，请单独使用一条。");
        if (matches.Count != 1) throw new FormatException(invalid);
        var match = matches[0].Value.TrimEnd('.', ',', ';');
        if (!Uri.TryCreate(match, UriKind.Absolute, out var uri) || !IsWorkspace(uri) || uri.Query.Length != 0)
            throw new FormatException(invalid);
        var fragment = uri.Fragment;
        if (!Code.IsMatch(fragment) && !IsPacked(fragment) &&
            !(fragment.StartsWith("#invite=%7B", StringComparison.OrdinalIgnoreCase) &&
              fragment.EndsWith("%7D", StringComparison.OrdinalIgnoreCase) && fragment.Length <= MaxInviteFragment &&
              fragment.Count(c => c == '#') == 1))
            throw new FormatException(invalid);
        return new Uri(Workspace + fragment);
    }
}
