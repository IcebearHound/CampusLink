namespace CampusLink.Core;

public enum PairingTargetKind { Code, UniversalLink, LegacyInvitation }

/// <summary>The invitation's format, never the sender's operating system, selects its protocol.</summary>
public sealed record PairingTarget(PairingTargetKind Kind, string? Code = null, Uri? Link = null, Invitation? Legacy = null)
{
    public static PairingTarget Parse(string input)
    {
        if (input.Length > 46_000) throw new FormatException("内容太长，请只粘贴一条配对链接、配对码或旧版口令。");
        bool modern = WebInvitationLink.MayContainInvite(input);
        bool legacy = input.Contains("campuslink://", StringComparison.OrdinalIgnoreCase) ||
            input.TrimStart().StartsWith("CL1|", StringComparison.Ordinal);
        if (modern && legacy) throw new FormatException("检测到不同邀请，请只粘贴要使用的一条。");
        if (modern) return new(PairingTargetKind.UniversalLink, Link: WebInvitationLink.Parse(input));
        if (legacy) return new(PairingTargetKind.LegacyInvitation, Legacy: InvitationLink.Parse(input));
        if (input.Contains("/pair/#", StringComparison.Ordinal))
            throw new FormatException("这是旧版双扫码页面。请让对方复制配对码或配对链接。");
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
