using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace CampusLink.App;

internal sealed record RememberedDevice(KnownDevice Device,DateTimeOffset LastSeen,bool AutoConnect=false,bool AutoDesktop=false,bool WakeLogin=false);

internal sealed class KnownDevicesStore(string root)
{
    private sealed record Record(byte[] Key,byte[] Secret,List<RememberedDevice> Devices,int DirectPort=0);
    private readonly string file=Path.Combine(root,"paired-devices.dat");
    private static readonly byte[] Entropy="CampusLink.Windows.KnownDevices.v1"u8.ToArray();
    private Record? value;
    private bool loaded;

    private Record? Read()
    {
        if (loaded) return value;
        try
        {
            if (File.Exists(file))
            {
                if (new FileInfo(file).Length>300_000) throw new IOException("历史设备记录过大。");
                byte[] raw=ProtectedData.Unprotect(File.ReadAllBytes(file),Entropy,DataProtectionScope.CurrentUser);
                try { value=JsonSerializer.Deserialize<Record>(raw) ?? throw new IOException("历史设备记录无效。"); }
                finally { CryptographicOperations.ZeroMemory(raw); }
                if (value is not {Key.Length:>0 and <=512,Secret.Length:32,Devices.Count:<=48} ||
                    value.Devices.Any(row=>row?.Device?.IsValid()!=true))
                    throw new IOException("历史设备记录无效。");
            }
            loaded=true;
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        { throw new IOException("无法读取本机的历史设备记录，原文件未改动。",ex); }
    }

    internal IReadOnlyList<RememberedDevice> Devices => Read()?.Devices ?? (IReadOnlyList<RememberedDevice>)Array.Empty<RememberedDevice>();
    internal RememberedDevice? Find(string mailbox) => Devices.FirstOrDefault(d=>d.Device.Mailbox==mailbox);
    internal string Mailbox => KnownDeviceCrypto.Mailbox(Ensure().Secret);
    internal string Secret => Convert.ToHexStringLower(Ensure().Secret);

    internal int DirectPort => Read()?.DirectPort ?? 0;

    internal void SaveDirectPort(int port)
    {
        var record=Ensure();
        if (record.DirectPort!=port) Save(record with { DirectPort=port });
    }

    private KnownDevice Identity(string name)
    {
        using var key=Key();
        return new(BrowserInvitation.NameFor(name),KnownDevice.NormalizeComputer(Environment.MachineName),Mailbox,
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),0,[],ReconnectReceipt:true,
            ParallelReconnect:true,TrickleReconnect:true);
    }

    internal KnownDevice Advertise(string name,KnownDirectRoute? direct=null) =>
        Identity(name) with { RdpPort=RdpPort(),Networks=ReadNetworks(),Direct=direct };

    internal Task<KnownDevice> AdvertiseAsync(string name,int? port,CancellationToken token)
    {
        // Snapshot the public identity on the owner thread. Optional adapter, wake
        // and login metadata must not hold up rendering an already usable link.
        var identity=Identity(name);
        return Task.Run(()=>identity with { RdpPort=RdpPort(),Networks=ReadNetworks(),Direct=ReadDirect(port) },token);
    }

    private static KnownDirectRoute? ReadDirect(int? port)
    {
        if (port is null) return null;
        try
        {
            var addresses=NetworkInterface.GetAllNetworkInterfaces()
                .Where(n=>n.OperationalStatus==OperationalStatus.Up).SelectMany(n=>n.GetIPProperties().UnicastAddresses)
                .Select(u=>u.Address).Where(KnownDirectRoute.Usable).Distinct()
                .OrderByDescending(ip=>ip.AddressFamily==AddressFamily.InterNetworkV6)
                .Take(8).Select(ip=>ip.ToString()).ToArray();
            return addresses.Length==0 ? null : new(addresses,port.Value);
        }
        catch (NetworkInformationException) { return null; }
    }

    private static DeviceNetwork[] ReadNetworks()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n=>n.OperationalStatus==OperationalStatus.Up &&
                    n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .OrderBy(n=>n.NetworkInterfaceType==NetworkInterfaceType.Ethernet ? 0 : 1)
                .SelectMany(n=>
                {
                    string mac=n.GetPhysicalAddress().ToString();
                    return !LocalWake.TryMac(mac,out _) ? [] : n.GetIPProperties().UnicastAddresses
                        .Where(a=>a.Address.AddressFamily==AddressFamily.InterNetwork && a.PrefixLength is >0 and <31 &&
                            !IPAddress.IsLoopback(a.Address) && !a.Address.Equals(IPAddress.Any))
                        .Select(a=>new DeviceNetwork(a.Address.ToString(),mac));
                }).Distinct().Take(6).ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    internal void Remember(KnownDevice peer)
    {
        if (!peer.IsValid() || peer.Mailbox==Mailbox) return;
        var record=Ensure();
        var prior=record.Devices.FirstOrDefault(row=>row.Device.Mailbox==peer.Mailbox);
        if (prior is not null && prior.Device.PublicKey!=peer.PublicKey)
            throw new IOException("历史设备身份已改变。请先忘记旧设备，再重新配对。");
        var entry=prior is null ? new RememberedDevice(peer,DateTimeOffset.Now)
            : prior with { Device=peer,LastSeen=DateTimeOffset.Now };
        Save(record with { Devices=[entry,..record.Devices.Where(row=>row.Device.Mailbox!=peer.Mailbox).Take(47)] });
    }

    internal void Forget(string mailbox)
    {
        if (Read() is { } record)
            Save(record with { Devices=record.Devices.Where(d=>d.Device.Mailbox!=mailbox).ToList() });
    }

    internal void AllowAutomatic(string mailbox,bool allow)
    {
        if (Read() is { } record)
            Save(record with { Devices=record.Devices.Select(d=>d.Device.Mailbox==mailbox
                ? d with {AutoConnect=allow,AutoDesktop=allow && d.AutoDesktop} : d).ToList() });
    }

    internal void SetWakeLogin(string mailbox,bool allow)
    {
        if (Read() is { } record && Find(mailbox) is { } peer && peer.WakeLogin!=allow)
            Save(record with { Devices=record.Devices.Select(d=>d.Device.Mailbox==mailbox ? d with {WakeLogin=allow} : d).ToList() });
    }

    internal void AllowAutomaticDesktop(string mailbox,bool allow)
    {
        if (Read() is { } record)
            Save(record with { Devices=record.Devices.Select(d=>d.Device.Mailbox==mailbox && d.AutoConnect
                ? d with {AutoDesktop=allow} : d).ToList() });
    }

    internal bool AllowsTrustedApps(KnownDevice peer) =>
        Find(peer.Mailbox) is {AutoConnect:true} entry && entry.Device.PublicKey==peer.PublicKey;

    internal bool AllowsAutomaticDesktop(KnownDevice peer) =>
        Find(peer.Mailbox) is {AutoConnect:true,AutoDesktop:true} entry && entry.Device.PublicKey==peer.PublicKey;

    internal string Seal(KnownDevice peer,KnownSignal signal)
    {
        using var own=Key();
        return KnownDeviceCrypto.Seal(own,peer,Mailbox,signal);
    }

    internal KnownSignal? Open(KnownDevice peer,KnownEnvelope envelope)
    {
        using var own=Key();
        return KnownDeviceCrypto.Open(own,peer,Mailbox,envelope,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private ECDiffieHellman Key()
    {
        var key=ECDiffieHellman.Create();
        try { key.ImportPkcs8PrivateKey(Ensure().Key,out _); return key; }
        catch { key.Dispose(); throw; }
    }

    private Record Ensure()
    {
        if (Read() is { } record) return record;
        using var key=ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var created=new Record(key.ExportPkcs8PrivateKey(),RandomNumberGenerator.GetBytes(32),[]);
        Save(created);
        return created;
    }

    private void Save(Record next)
    {
        byte[] raw=JsonSerializer.SerializeToUtf8Bytes(next);
        try
        {
            Directory.CreateDirectory(root);
            string stage=file+".tmp";
            File.WriteAllBytes(stage,ProtectedData.Protect(raw,Entropy,DataProtectionScope.CurrentUser));
            File.Move(stage,file,true);
            value=next;
            loaded=true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        { throw new IOException("无法保存本机的历史设备记录。",ex); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    internal static int RdpPort()
    {
        try
        {
            var policy=Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services","fDenyTSConnections",null);
            var allowed=policy ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server","fDenyTSConnections",1);
            return allowed is 0 &&
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp","PortNumber",3389)
                    is int port and >0 and <=65535 ? port : 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return 0; }
    }
}
