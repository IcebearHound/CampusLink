namespace CampusLink.Core;

public enum PairingTargetKind { Code, UniversalLink }

/// <summary>Accepts a WebRTC pairing code or a CampusLink workspace link.</summary>
public sealed record PairingTarget(PairingTargetKind Kind, string? Code = null, Uri? Link = null)
{
    public static PairingTarget Parse(string input)
    {
        if (input.Length > 46_000) throw new FormatException("内容太长，请只粘贴一条配对链接或配对码。");
        if (WebInvitationLink.MayContainInvite(input)) return new(PairingTargetKind.UniversalLink, Link: WebInvitationLink.Parse(input));
        return new(PairingTargetKind.Code, Code: NormalizeCode(input));
    }

    public static string NormalizeCode(string input)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var code = new string(input.ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray())
            .Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return code.Length == 8 && code.All(alphabet.Contains)
            ? code : throw new FormatException("请输入 8 位配对码，或粘贴完整的 CampusLink 配对链接。");
    }
}
