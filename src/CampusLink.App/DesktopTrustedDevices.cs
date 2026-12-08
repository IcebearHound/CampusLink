using System.Security.Cryptography;
using System.Text.Json;

namespace CampusLink.App;

internal sealed record DesktopGrant(string Key,string Name,string Display,bool Control,bool Clipboard=false,bool Workspace=false,bool WakeLogin=false);

internal sealed class DesktopTrustedDevices(string root)
{
    private sealed record Stored(byte[] Key,List<DesktopGrant> Grants);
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
                if (state.Key is not { Length: > 0 and <= 512 } || state.Grants is not { Count: <= 32 })
                    throw new IOException("远程设备信任记录无效。");
            }
            loaded=true;
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { throw new IOException("无法读取本机的远程信任设备设置。",ex); }
    }
    public IReadOnlyList<DesktopGrant> Grants => Read()?.Grants ?? (IReadOnlyList<DesktopGrant>)Array.Empty<DesktopGrant>();

    internal byte[]? Proof(DesktopTransport wire,Guid request)
    {
        if (!wire.SupportsTrust) return null;
        var stored=Ensure();
        using var key=ECDsa.Create();
        key.ImportPkcs8PrivateKey(stored.Key,out _);
        return wire.CreateTrustProof(request,key);
    }

    internal DesktopGrant? Find(string? key) => key is null ? null : Grants.FirstOrDefault(g=>g.Key==key);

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
