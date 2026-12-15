using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.CSharp.RuntimeBinder;

namespace CampusLink.App;

// Windows NET_FW_PROFILE2 flags. Domain networks remain under administrator policy.
[Flags]
internal enum StreamProfiles : byte { None=0, Private=2, Public=4, Both=Private|Public }

internal readonly record struct StreamFirewallState(StreamProfiles Tcp, StreamProfiles Udp, StreamProfiles Restricted)
{
    internal StreamProfiles Missing => Tcp|Udp|Restricted;
    internal bool CanRepair => (Tcp|Udp)!=0;
    internal static string Label(StreamProfiles profiles) => profiles switch
    {
        StreamProfiles.Private=>"专用网络", StreamProfiles.Public=>"公用网络", _=>"公用和专用网络"
    };
    internal string Summary => Missing==0 ? "公用和专用网络均已配置串流规则。" :
        CanRepair ? Label(Tcp|Udp)+"缺少串流规则。" : Label(Restricted)+"存在阻止或范围限制，请联系管理员检查。";
}

internal static class StreamFirewall
{
    internal const string RepairSwitch="--repair-stream-firewall";
    internal const string TcpPorts="47984,47989,48010", UdpPorts="47998,47999,48000";
    private const int Tcp=6, Udp=17, Inbound=1, Allow=1;
    private static readonly SemaphoreSlim gate=new(1);
    private static readonly string Host=new BundledStreaming(Profile.DefaultRoot).HostPath;
    private static string? CurrentSid() { using var user=WindowsIdentity.GetCurrent(); return user.User?.Value; }

    internal readonly record struct Rule(int Protocol,int Profiles,string Ports,bool Allowed,bool Scoped);

    internal static StreamFirewallState Evaluate(IEnumerable<Rule> rules)
    {
        var tcp=StreamProfiles.None;
        var udp=StreamProfiles.None;
        var restricted=StreamProfiles.None;
        var allowed=new List<Rule>();
        foreach (var rule in rules)
        {
            var profiles=(StreamProfiles)(rule.Profiles & (int)StreamProfiles.Both);
            if (profiles==0 || rule.Protocol is not (Tcp or Udp or 256)) continue;
            // Never work around an explicit block or broaden an administrator's narrow exception.
            if (!rule.Allowed || rule.Scoped) { restricted|=profiles; continue; }
            allowed.Add(rule);
        }
        foreach (var profile in new[] {StreamProfiles.Private,StreamProfiles.Public})
        {
            if ((restricted & profile)!=0) continue;
            bool Missing(int protocol,string required) => required.Split(',').Any(port=>
                !allowed.Any(rule=>(rule.Profiles & (int)profile)!=0 && (rule.Protocol==protocol || rule.Protocol==256) &&
                    Covers(rule.Ports,int.Parse(port,System.Globalization.CultureInfo.InvariantCulture))));
            if (Missing(Tcp,TcpPorts)) tcp|=profile;
            if (Missing(Udp,UdpPorts)) udp|=profile;
        }
        return new(tcp,udp,restricted);
    }

    private static bool Covers(string ports,int port)
    {
        if (ports=="*") return true;
        foreach (var range in ports.Split(','))
        {
            var ends=range.Split('-');
            if (ends.Length<=2 && int.TryParse(ends[0],out int first) && int.TryParse(ends[^1],out int last) &&
                port>=first && port<=last) return true;
        }
        return false;
    }

    private static object Com(string name) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(name,throwOnError:true)!)!;

    private static IEnumerable<Rule> Read(IEnumerable rules,string program)
    {
        foreach (dynamic rule in rules)
        {
            if (rule.ApplicationName is not string path ||
                !string.Equals(Environment.ExpandEnvironmentVariables(path),program,StringComparison.OrdinalIgnoreCase) ||
                !rule.Enabled || rule.Direction!=Inbound) continue;
            int protocol=rule.Protocol;
            if (protocol is not (Tcp or Udp or 256)) continue;
            bool scoped=rule.RemoteAddresses!="*" || rule.LocalAddresses!="*" || rule.InterfaceTypes!="All" ||
                rule.Interfaces is not null || !string.IsNullOrEmpty((string?)rule.ServiceName) ||
                (protocol!=256 && rule.RemotePorts!="*");
            yield return new(protocol,rule.Profiles,protocol==256 ? "*" : rule.LocalPorts ?? "",rule.Action==Allow,scoped);
        }
    }

    private static bool Unavailable(Exception ex) => ex is COMException or UnauthorizedAccessException or
        InvalidCastException or RuntimeBinderException or TypeLoadException or System.Security.SecurityException;

    internal static Task<StreamFirewallState?> InspectAsync(string root) => Task.Run<StreamFirewallState?>(()=>
    {
        try
        {
            dynamic policy=Com("HNetCfg.FwPolicy2");
            return Evaluate(Read((IEnumerable)policy.Rules,new BundledStreaming(root).HostPath));
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    });

    // The helper accepts no executable, port, network or firewall command from the caller.
    internal static int RepairElevated(string sid)
    {
        try
        {
            if (!string.Equals(sid,CurrentSid(),StringComparison.Ordinal) || !File.Exists(Host)) return 2;
            using var identity=WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
            dynamic policy=Com("HNetCfg.FwPolicy2");
            if (policy.LocalPolicyModifyState!=0) return 3;
            var state=Evaluate(Read((IEnumerable)policy.Rules,Host));
            Add(Tcp,state.Tcp,TcpPorts);
            Add(Udp,state.Udp,UdpPorts);
            return Evaluate(Read((IEnumerable)policy.Rules,Host)).Missing==0 ? 0 : 3;

            void Add(int protocol,StreamProfiles profiles,string ports)
            {
                if (profiles==0) return;
                dynamic rule=Com("HNetCfg.FWRule");
                // An exception for another user or an older component can have the same display name.
                rule.Name="CampusLink Sunshine · "+(protocol==Tcp ? "TCP" : "UDP")+" · "+StreamFirewallState.Label(profiles)
                    +" · "+Guid.NewGuid().ToString("N")[..8];
                rule.ApplicationName=Host;
                rule.Direction=Inbound;
                rule.Protocol=protocol;
                rule.LocalPorts=ports;
                rule.Profiles=(int)profiles;
                rule.Action=Allow;
                rule.Enabled=true;
                policy.Rules.Add(rule);
            }
        }
        catch (Exception ex) when (Unavailable(ex) || ex is ArgumentException or IOException) { return 1; }
    }

    internal static async Task<string> RepairAsync(string root)
    {
        if (!await gate.WaitAsync(0)) return "另一项防火墙修复正在进行。";
        try
        {
            if (!string.Equals(root,Profile.DefaultRoot,StringComparison.OrdinalIgnoreCase) || CurrentSid() is not { } sid)
                return "请从默认用户配置启动 CampusLink 后修复。";
            if (await InspectAsync(root) is not { } state) return "无法读取 Windows 防火墙，请联系管理员检查。";
            if (!state.CanRepair) return state.Summary;
            await new BundledStreaming(root).PrepareAsync(BundledStreaming.Host,CancellationToken.None);
            using var helper=Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory,"CampusLink.exe"))
            {
                UseShellExecute=true, Verb="runas", WindowStyle=ProcessWindowStyle.Hidden,
                WorkingDirectory=Environment.SystemDirectory, ArgumentList={RepairSwitch,sid}
            });
            if (helper is null) return "未能启动防火墙修复。";
            await helper.WaitForExitAsync();
            if (helper.ExitCode==2) return "请使用当前 Windows 账户的管理员权限修复。";
            var result=await InspectAsync(root);
            return result is { Missing:StreamProfiles.None } ? "公用和专用网络均已配置。请重新连接远程桌面。" :
                "规则未完全生效，请检查 Windows 防火墙或联系管理员。";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode==1223) { return "已取消管理员授权，未修改防火墙。"; }
        catch (Exception ex) when (Unavailable(ex) || ex is Win32Exception or IOException or InvalidDataException or InvalidOperationException)
        { return "无法完成修复。请检查内置 Sunshine 是否完整，以及是否允许修改防火墙。"; }
        finally { gate.Release(); }
    }
}
