using System.Security.Cryptography;
using System.Text.Json;

namespace CampusLink.App;

internal sealed record DesktopGrant(string Key,string Name,string Display,bool Control,bool Clipboard=true,bool Workspace=false,bool WakeLogin=false);
// Null means clipboard sharing has not been confirmed for this trusted device.
internal sealed record StreamGrant(string Key,string Name,bool? Clipboard=null);

internal sealed class DesktopTrustedDevices(string root)
{
    private sealed record Stored(byte[] Key,List<DesktopGrant> Grants,List<StreamGrant>? Streaming=null);
    private readonly string path=Path.Combine(root,"remote-identity.dat");
    private static readonly byte[] Entropy="CampusLink.Windows.DesktopIdentity.v1"u8.ToArray();
    private Stored? state;
    private bool loaded;

    private Stored? Read()
    {
        if (loaded) return state;
        try
        {
            if (File.Exists(path))
            {
                byte[] plain=ProtectedData.Unprotect(File.ReadAllBytes(path),Entropy,DataProtectionScope.CurrentUser);
                try { state=JsonSerializer.Deserialize<Stored>(plain) ?? throw new IOException("远程设备信任记录为空。"); }
                finally { CryptographicOperations.ZeroMemory(plain); }
                if (state.Key is not { Length: > 0 and <= 512 } || state.Grants is not { Count: <= 32 } || state.Streaming?.Count>32)
                    throw new IOException("远程设备信任记录无效。");
            }
            loaded=true;
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { throw new IOException("无法读取本机的远程信任设备设置。",ex); }
    }
    public IReadOnlyList<DesktopGrant> Grants => Read()?.Grants ?? (IReadOnlyList<DesktopGrant>)Array.Empty<DesktopGrant>();
    internal IReadOnlyList<StreamGrant> StreamGrants => Read()?.Streaming ?? (IReadOnlyList<StreamGrant>)[];

    internal byte[]? Proof(DesktopTransport wire,Guid request,bool streaming=false,bool app=false)
    {
        if (!wire.SupportsTrust || app && !wire.SupportsRemoteAppTrust) return null;
        using var key=OpenSigningKey();
        return wire.CreateTrustProof(request,key,streaming,app);
    }

    internal ECDsa OpenSigningKey()
    {
        var stored=Ensure();
        var key=ECDsa.Create();
        try { key.ImportPkcs8PrivateKey(stored.Key,out _); return key; }
        catch { key.Dispose(); throw; }
    }

    internal DesktopGrant? Find(string? key) => key is null ? null : Grants.FirstOrDefault(g=>g.Key==key);
    internal StreamGrant? FindStream(string? key) => key is null ? null : StreamGrants.FirstOrDefault(g=>g.Key==key);

    internal void Trust(DesktopGrant grant)
    {
        var stored=Ensure();
        var list=stored.Grants.Where(x=>x.Key!=grant.Key).ToList();
        if (list.Count>=32) throw new IOException("最多信任 32 台设备，请先移除不再使用的设备。");
        list.Add(grant);
        Save(stored with { Grants=list });
    }

    internal void Revoke(string key)
    {
        if (Read() is { } stored && stored.Grants.Any(g=>g.Key==key))
            Save(stored with { Grants=stored.Grants.Where(g=>g.Key!=key).ToList() });
    }

    internal void TrustStream(StreamGrant grant)
    {
        var stored=Ensure();
        var list=StreamGrants.Where(x=>x.Key!=grant.Key).ToList();
        if (list.Count>=32) throw new IOException("远程桌面最多信任 32 台设备。");
        list.Add(grant);
        Save(stored with { Streaming=list });
    }

    internal void RevokeStream(string key)
    {
        if (Read() is { } stored && StreamGrants.Any(g=>g.Key==key))
            Save(stored with { Streaming=StreamGrants.Where(g=>g.Key!=key).ToList() });
    }

    private Stored Ensure()
    {
        if (Read() is { } stored) return stored;
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var created=new Stored(key.ExportPkcs8PrivateKey(),[]);
        Save(created);
        return created;
    }

    private void Save(Stored next)
    {
        byte[] plain=JsonSerializer.SerializeToUtf8Bytes(next);
        try
        {
            byte[] protectedData=ProtectedData.Protect(plain,Entropy,DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(root);
            string stage=path+".tmp";
            File.WriteAllBytes(stage,protectedData);
            File.Move(stage,path,true);
            state=next;
            loaded=true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        { throw new IOException("无法保存本机的信任设备设置。",ex); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
