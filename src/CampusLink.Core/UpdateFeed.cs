using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;

namespace CampusLink.Core;

public sealed record UpdateOffer(Version Version, string Notes, Uri Asset, long Size, string Sha256)
{
    public Uri ReleasePage => new($"https://github.com/IcebearHound/CampusLink/releases/tag/v{Version}");
}

public static class UpdateFeed
{
    private const string Root = "https://github.com/IcebearHound/CampusLink/releases/download/";
    private const long MaxBytes = 256L * 1024 * 1024;
    private static readonly HttpClient Http = Client(machineTrust: false);
    private static readonly HttpClient MachineHttp = Client(machineTrust: true);

    private sealed record Release([property: JsonPropertyName("tag_name")] string Tag, bool Draft, string? Body, Asset[]? Assets);
    private sealed record Asset(string Name, string State, long Size, string? Digest,
        [property: JsonPropertyName("browser_download_url")] string Url);

    private static HttpClient Client(bool machineTrust)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        if (machineTrust)
            handler.ServerCertificateCustomValidationCallback = (_, certificate, supplied, errors) =>
            {
                if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != SslPolicyErrors.None)
                    return false;
                // The protected updater must not inherit roots added to the
                // invoking Windows user's private certificate store.
                using var chain = new X509Chain(useMachineContext: true);
                chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                if (supplied is not null)
                    foreach (X509ChainElement element in supplied.ChainElements)
                        chain.ChainPolicy.ExtraStore.Add(element.Certificate);
                return chain.Build(certificate);
            };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("CampusLink-Update/1.0");
        return http;
    }

    private static bool IsSha256Hex(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    public static async Task<UpdateOffer?> CheckAsync(Version current, CancellationToken ct)
    {
        var list = await Http.GetFromJsonAsync<Release[]>(
            "https://api.github.com/repos/IcebearHound/CampusLink/releases?per_page=20", ct) ?? [];
        UpdateOffer? best = null;
        foreach (var release in list)
        {
            if (release.Draft || release.Tag is not { Length: >= 6 and <= 21 } tag || tag[0] != 'v' ||
                !Version.TryParse(tag[1..], out var version) || tag != $"v{version}" ||
                version.Build < 0 || version.Revision >= 0 || version <= current || (best is not null && best.Version >= version)) continue;
            best = Offer(release, version) ?? best;
        }
        return best;
    }

    // The privileged worker independently resolves the exact approved version;
    // the desktop never supplies a download URL, digest or staging directory.
    public static async Task<UpdateOffer> FindForMachineAsync(Version version, CancellationToken ct)
    {
        var release = await MachineHttp.GetFromJsonAsync<Release>(
            $"https://api.github.com/repos/IcebearHound/CampusLink/releases/tags/v{version}", ct);
        return release is { Draft: false } && release.Tag == $"v{version}" && Offer(release, version) is { } offer
            ? offer : throw new InvalidDataException("GitHub 上没有这个可验证的 Windows 更新包。");
    }

    private static UpdateOffer? Offer(Release release, Version version)
    {
        string name = $"CampusLink-{version}-win-x64.zip";
        string expected = Root + $"v{version}/{name}";
        var asset = release.Assets?.FirstOrDefault(a => a.Name == name && a.Url == expected && a.State == "uploaded" && a.Size is > 0 and <= MaxBytes);
        if (asset?.Digest is not { Length: 71 } digest || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
            !IsSha256Hex(digest[7..])) return null;
        string summary = release.Body ?? "";
        if (summary.Length > 9000) summary = summary[..9000] + "…";
        return new(version, summary, new(expected), asset.Size, digest[7..]);
    }

    public static async Task DownloadAsync(UpdateOffer offer, string path, IProgress<double>? progress, CancellationToken ct,
        bool machineTrust = false)
    {
        if (offer.Asset.AbsoluteUri != $"{Root}v{offer.Version}/CampusLink-{offer.Version}-win-x64.zip" ||
            !IsSha256Hex(offer.Sha256) || offer.Size is < 1 or > MaxBytes)
            throw new InvalidDataException("更新源或发行版签入信息无效。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        var token = deadline.Token;
        using var response = await OpenAssetAsync(machineTrust ? MachineHttp : Http, offer.Asset, token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } n && n != offer.Size)
            throw new InvalidDataException("GitHub 返回的更新包大小不符。");
        await using var remote = await response.Content.ReadAsStreamAsync(token);
        await using var local = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, true);
        using var integrity = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long total = 0, last = 0;
        for (int read; (read = await remote.ReadAsync(buffer, token)) > 0;)
        {
            total += read;
            if (total > offer.Size) throw new InvalidDataException("更新包大于发行版声明的大小。");
            integrity.AppendData(buffer, 0, read);
            await local.WriteAsync(buffer.AsMemory(0, read), token);
            if (total - last >= 1024 * 1024) { last = total; progress?.Report(total * 100.0 / offer.Size); }
        }
        if (total != offer.Size || !CryptographicOperations.FixedTimeEquals(integrity.GetHashAndReset(), Convert.FromHexString(offer.Sha256)))
            throw new InvalidDataException("更新包的 SHA-256 与 GitHub 发行版不符。");
        progress?.Report(100);
    }

    private static async Task<HttpResponseMessage> OpenAssetAsync(HttpClient http, Uri url, CancellationToken ct)
    {
        for (int i = 0; i < 4; i++)
        {
            var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is not (HttpStatusCode.Redirect or HttpStatusCode.Moved or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)) return response;
            var next = response.Headers.Location;
            response.Dispose();
            if (next is null || !Uri.TryCreate(url, next, out var destination) || destination.Scheme != "https" ||
                destination.UserInfo.Length != 0 || !destination.IsDefaultPort || destination.Host is not
                    ("release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("GitHub 更新地址重定向到未知服务。");
            url = destination;
        }
        throw new IOException("更新包重定向次数过多。");
    }
}
