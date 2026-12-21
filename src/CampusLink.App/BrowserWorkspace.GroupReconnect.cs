using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private const int DefaultDirectPort=45827;
    private KnownDirectSignal? directSignal;
    private bool reconnectLoopStarted;
    private readonly Dictionary<string,GroupDial> groupDials=[];
    private readonly Dictionary<Guid,long> routedPackets=[];
    private readonly Dictionary<string,(long Due,int Delay)> groupRetries=[];
    private readonly Queue<long> automaticPosts=[];
    private sealed class GroupDial(Room group,KnownSignal offer,bool incoming,CancellationTokenSource stop)
    {
        public Room Group { get; }=group;
        public KnownSignal Offer { get; }=offer;
        public bool Incoming { get; }=incoming;
        public bool Relayed { get; set; }
        public bool Matches(KnownSignal signal) => Offer.Id==signal.Id && Offer.Expires==signal.Expires;
        public CancellationTokenSource Stop { get; }=stop;
        public TaskCompletionSource Finished { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Reached { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<KnownSignal> Reply { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private enum DialResult { Connected, Unavailable, Declined, Canceled }

    private void StartGroupReconnect()
    {
        if (closed || reconnectLoopStarted) return;
        reconnectLoopStarted=true;
        _=ReconnectGroupsAsync();
    }

    private KnownDirectRoute? AdvertiseDirect()
    {
        if (directSignal is null)
        {
            try
            {
                try { directSignal=new(known.DirectPort is >0 and <=65535 ? known.DirectPort : DefaultDirectPort); }
                catch (SocketException) { directSignal=new(0); }
                known.SaveDirectPort(directSignal.Port);
                _=directSignal.ListenAsync(packet=>_ = main.Dispatcher.InvokeAsync(()=>ReceiveLocalRoute(null,null,packet)),
                    knownLifetime.Token);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            { directSignal?.Dispose(); directSignal=null; return null; }
        }
        try
        {
            var addresses=NetworkInterface.GetAllNetworkInterfaces()
                .Where(n=>n.OperationalStatus==OperationalStatus.Up).SelectMany(n=>n.GetIPProperties().UnicastAddresses)
                .Select(u=>u.Address).Where(KnownDirectRoute.Usable).Distinct()
                .OrderByDescending(ip=>ip.AddressFamily==AddressFamily.InterNetworkV6)
                .Take(8).Select(ip=>ip.ToString()).ToArray();
            return addresses.Length==0 ? null : new(addresses,directSignal.Port);
        }
        catch (NetworkInformationException) { return null; }
    }

    private bool GroupAllows(Room group,RememberedDevice item) => rooms.Contains(group) &&
        group.Pairings.Any(row=>row.Mailbox==item.Device.Mailbox && !row.Paused) &&
        (group.Trusted || item.AutoConnect);

    private IEnumerable<GroupPairing> SavedOffline(Room group) => group.Pairings.Where(row=>row.Mailbox is not null &&
        !group.Members.Any(peer=>!peer.Ended && (peer.Pairing?.Mailbox==row.Mailbox ||
            peer.Pairing is null && peer.Name==row.Name)));

    private RoomPeer? LiveSaved(string mailbox) =>
        AllRoomPeers.FirstOrDefault(p=>Ready(p) && (p.Pairing?.Mailbox==mailbox || p.Desktop?.ShortcutMailbox==mailbox));

    private async Task ReconnectGroupsAsync()
    {
        // Let the window finish constructing, without waiting for the first polling interval.
        await Task.Yield();
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                if (closed) return;
                var now=Environment.TickCount64;
                foreach (var item in known.Devices.OrderBy(d=>groupRetries.GetValueOrDefault(d.Device.Mailbox).Due))
                {
                    if (groupDials.Count>=3) break;
                    var mailbox=item.Device.Mailbox;
                    var scope=GroupFor(mailbox,g=>GroupAllows(g,item));
                    // Work independently from online invitations and existing file/desktop sessions.
                    var retry=groupRetries.GetValueOrDefault(mailbox);
                    if (scope is null || now<retry.Due || recoveryMailbox==mailbox || LiveSaved(mailbox) is not null ||
                        groupDials.ContainsKey(mailbox) || attempt?.SavedDevice?.Mailbox==mailbox) continue;
                    if (knownRelay?.IsReady!=true && RouteFor(item.Device) is null && !BridgePeers(scope,null).Any()) continue;
                    _=RestoreGroupPeer(scope,item,retry.Delay);
                }
            } while (await timer.WaitForNextTickAsync(knownLifetime.Token));
        }
        catch (OperationCanceledException) when (knownLifetime.IsCancellationRequested) { }
        catch (IOException ex) { if (!closed) main.ToastMessage(ex.Message); }
    }

    private async Task RestoreGroupPeer(Room scope,RememberedDevice item,int previousDelay)
    {
        string mailbox=item.Device.Mailbox;
        // On the first pass, LAN and IPv6 peers can use host candidates immediately.
        // After any miss, collect the full STUN description for NAT traversal.
        var result=await DialGroup(scope,item,automatic:true,fastLocal:previousDelay==0 && HasDirectCandidate(item.Device));
        if (closed || result is DialResult.Connected or DialResult.Canceled ||
            !GroupAllows(scope,item) || LiveSaved(mailbox) is not null) return;
        // A refusal isn't a transient network failure. Never hammer a peer that declined.
        int delay=result==DialResult.Declined ? 30 : Math.Clamp(previousDelay*2,2,30);
        groupRetries[mailbox]=(Environment.TickCount64+delay*1000,delay);
    }

    private IEnumerable<RoomPeer> BridgePeers(Room scope, RoomPeer? except) =>
        scope.Members.Where(row=>row!=except && Ready(row) && row.Pairing?.Mailbox is { } mailbox &&
            known.Find(mailbox) is { } item && GroupAllows(scope,item));

    private void WatchGroupBridge(RoomPeer peer)
    {
        var link=peer.Engine.Connection;
        if (link is null) return;
        void Receive(object source,KnownRoutePacket packet)
        {
            if (!ReferenceEquals(link,source)) return;
            _=main.Dispatcher.InvokeAsync(()=>ReceiveLocalRoute(peer,source,packet));
        }
        peer.Engine.KnownRouteReceived+=Receive;
        // The primary transfer engine is reused by unrelated peers.
        peer.Engine.LinkEnded+=Unwatch;
        void Unwatch(object source,bool _)
        {
            if (!ReferenceEquals(source,link)) return;
            peer.Engine.KnownRouteReceived-=Receive;
            peer.Engine.LinkEnded-=Unwatch;
        }
    }

    private bool TakePacket(Guid id)
    {
        var now=Environment.TickCount64;
        foreach (var expired in routedPackets.Where(p=>p.Value<=now).Select(p=>p.Key).ToArray()) routedPackets.Remove(expired);
        return routedPackets.Count<512 && routedPackets.TryAdd(id,now+120_000);
    }

    private bool ForwardLocal(Room scope,KnownRoutePacket packet,RoomPeer? except)
    {
        bool sent=false;
        foreach (var row in BridgePeers(scope,except))
            if (row.Engine.Connection is { } connection) sent|=row.Engine.SendKnownRoute(connection,packet);
        return sent;
    }

    private async Task<bool> SendLocal(Room scope,KnownDevice peer,KnownSignal msg,CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var packet=new KnownRoutePacket(Guid.NewGuid(),peer.Mailbox,new(known.Mailbox,known.Seal(peer,msg)));
            TakePacket(packet.PacketId);
            bool forwarded=ForwardLocal(scope,packet,null);
            bool sent=RouteFor(peer) is { } route && await KnownDirectSignal.SendAsync(route,packet,token);
            return sent || forwarded;
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException or SocketException) { return false; }
    }

    private static KnownDirectRoute? RouteFor(KnownDevice device) => device.Direct ??
        (device.Networks.Length>0 ? new(device.Networks.Select(n=>n.Address).Distinct().ToArray(),DefaultDirectPort) : null);

    private static bool HasDirectCandidate(KnownDevice device)
    {
        if (RouteFor(device) is not { } route) return false;
        var addresses=route.Addresses.Select(System.Net.IPAddress.Parse).ToArray();
        try
        {
            foreach (var local in NetworkInterface.GetAllNetworkInterfaces().Where(n=>n.OperationalStatus==OperationalStatus.Up)
                .SelectMany(n=>n.GetIPProperties().UnicastAddresses))
            {
                if (!KnownDirectRoute.Usable(local.Address)) continue;
                if (local.Address.AddressFamily==AddressFamily.InterNetworkV6)
                {
                    if (addresses.Any(ip=>ip.AddressFamily==AddressFamily.InterNetworkV6 &&
                        ip.IsIPv6UniqueLocal==local.Address.IsIPv6UniqueLocal)) return true;
                }
                else if (local.PrefixLength>0 && addresses.Any(ip=>ip.AddressFamily==AddressFamily.InterNetwork &&
                    LocalWake.Broadcast(ip,local.IPv4Mask).Equals(LocalWake.Broadcast(local.Address,local.IPv4Mask)))) return true;
            }
        }
        catch (NetworkInformationException) { }
        return false;
    }

    private async Task<bool> SendRelayOffer(GroupDial dial,KnownDevice peer,KnownSignal offer,CancellationToken token)
    {
        if (knownRelay is not { } relay) return false;
        try
        {
            // The health light isn't a mailbox subscription. Give a cold socket a brief head start.
            using var ready=CancellationTokenSource.CreateLinkedTokenSource(token);
            ready.CancelAfter(TimeSpan.FromSeconds(2));
            await relay.WaitAsync(ready.Token);
            token.ThrowIfCancellationRequested();
            // The Worker allows 45 requests/minute per IP. Leave capacity for replies and manual connections.
            long now=Environment.TickCount64;
            while (automaticPosts.TryPeek(out long first) && now-first>=60_000) automaticPosts.Dequeue();
            if (automaticPosts.Count>=24) return false;
            automaticPosts.Enqueue(now);
            await SendKnown(peer,offer,token);
            dial.Relayed=true;
            return true;
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException or TimeoutException) { return false; }
    }

    private async Task SendGroupOffer(GroupDial dial,KnownDevice peer,KnownSignal offer,CancellationToken token)
    {
        // Both routes carry the same authenticated request and RTC description, not competing sessions.
        var local=SendLocal(dial.Group,peer,offer,token);
        var relay=offer.Automatic || offer.GroupRoute ? SendRelayOffer(dial,peer,offer,token) : Task.FromResult(false);
        if (!await local && !await relay) dial.Reached.TrySetResult(false);
    }

    private async Task ReceiveLocalRoute(RoomPeer? source,object? link,KnownRoutePacket packet)
    {
        if (closed) return;
        try
        {
            if (source is not null && (!Ready(source) || !ReferenceEquals(link,source.Engine.Connection) ||
                source.Pairing?.Mailbox is not { } origin || known.Find(origin) is not { } adjacent ||
                !GroupAllows(source.Group,adjacent))) return;
            if (packet.To!=known.Mailbox)
            {
                if (source is not null && packet.Hops>0 && TakePacket(packet.PacketId))
                    ForwardLocal(source.Group,packet with { Hops=packet.Hops-1 },source);
                return;
            }
            if (known.Find(packet.Envelope.From) is not { } saved || known.Open(saved.Device,packet.Envelope) is not { } msg ||
                !TakePacket(packet.PacketId)) return;
            await ReceiveGroupSignal(saved,msg,source,viaRelay:false);
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }

    private async Task ReceiveGroupSignal(RememberedDevice saved,KnownSignal msg,RoomPeer? source,bool viaRelay)
    {
        var mailbox=saved.Device.Mailbox;
        var pending=groupDials.GetValueOrDefault(mailbox);
        if (msg.Kind!="offer")
        {
            if (pending is null || !pending.Matches(msg)) return;
            if (pending.Incoming && msg.Kind=="cancel") pending.Stop.Cancel();
            else if (!pending.Incoming && msg.Kind is "received" or "answer" or "deny" or "busy")
            {
                // Older releases can answer one copy and report the other route as busy.
                if (pending.Offer.Automatic && msg.Kind=="busy") return;
                if (msg.Kind!="received") pending.Reply.TrySetResult(msg);
                pending.Reached.TrySetResult(true);
            }
            return;
        }
        var scope=source is { Group:var via } && via.Pairings.Any(row=>row.Mailbox==mailbox) ? via :
            GroupFor(mailbox,g=>GroupAllows(g,saved)) ?? GroupFor(mailbox);
        // Deduplicate before the crossed-offer tie-breaker: a delayed copy must not cancel a newer dial.
        if (scope is null || LiveSaved(mailbox) is not null || !TakePacket(msg.Id)) return;
        if (msg.Automatic && !GroupAllows(scope,saved))
        {
            // Do not let an unauthorized crossed offer cancel a valid outgoing one.
            await Respond("deny");
            return;
        }
        if (pending is not null)
        {
            // An explicit request wins over a background dial. For equal priority, keep the lower mailbox.
            if (pending.Incoming || pending.Matches(msg) || (!pending.Offer.Automatic && msg.Automatic)) return;
            if (pending.Offer.Automatic==msg.Automatic && string.CompareOrdinal(known.Mailbox,mailbox)<0) return;
            pending.Stop.Cancel();
            groupDials.Remove(mailbox);
        }
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token,scope.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(msg.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),0,90_000)));
        if (groupDials.Count>=3 || attempt?.SavedDevice?.Mailbox==mailbox)
        {
            await Respond("busy");
            return;
        }
        var dial=new GroupDial(scope,msg,true,timeout);
        groupDials[mailbox]=dial;
        try
        {
            bool needsConsent=!GroupAllows(scope,saved);
            if (needsConsent)
            {
                _=Respond("received");
                if (!await AskConnection(saved.Device.Name,timeout.Token))
                { await Respond("deny"); return; }
            }
            var rtc=GroupRtc(false,msg.Automatic && msg.FastLocal);
            bool attached=false;
            try
            {
                rtc.RemoteDescription(msg.Sdp!,true);
                var answer=await rtc.LocalDescriptionAsync(false,timeout.Token);
                if (known.Find(mailbox) is not { } active || !needsConsent && !GroupAllows(scope,active)) return;
                var reply=msg with { Kind="answer",Sdp=answer };
                _=SendLocal(scope,saved.Device,reply,timeout.Token);
                if (msg.Automatic || msg.GroupRoute) _=TrySendKnown(saved.Device,reply,timeout.Token);
                // Ownership is transferred only after a successful, workspace-level attach.
                await AttachSavedPeer(scope,saved.Device,rtc,timeout.Token,msg.Automatic && msg.FastLocal);
                attached=true;
            }
            finally
            {
                if (!attached)
                {
                    rtc.Dispose();
                    if (msg.Automatic && msg.FastLocal && !closed && groupDials.GetValueOrDefault(mailbox)==dial)
                        groupRetries[mailbox]=(Environment.TickCount64+2000,2);
                }
            }
        }
        finally { EndGroupDial(mailbox,dial); }

        async Task Respond(string kind)
        {
            var reply=msg with {Kind=kind,Sdp=null};
            if (msg.GroupRoute)
                await Task.WhenAll(TrySendKnown(saved.Device,reply),SendLocal(scope,saved.Device,reply,knownLifetime.Token));
            else if (viaRelay) await TrySendKnown(saved.Device,reply);
            else await SendLocal(scope,saved.Device,reply,knownLifetime.Token);
        }
    }

    private async Task<DialResult> DialGroup(Room scope,RememberedDevice saved,bool automatic,CancellationToken parent=default,
        bool fastLocal=false)
    {
        string mailbox=saved.Device.Mailbox;
        if (LiveSaved(mailbox) is not null) return DialResult.Connected;
        if (groupDials.ContainsKey(mailbox) || groupDials.Count>=3) return DialResult.Canceled;
        if (!automatic && RouteFor(saved.Device) is null && !BridgePeers(scope,null).Any()) return DialResult.Unavailable;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token,scope.Lifetime.Token,parent);
        stop.CancelAfter(TimeSpan.FromSeconds(automatic ? 26 : 55));
        var offer=new KnownSignal(Guid.NewGuid(),"offer",DateTimeOffset.UtcNow.AddSeconds(automatic ? 26 : 55).ToUnixTimeMilliseconds(),
            Automatic:automatic,GroupRoute:!automatic && saved.Device.ParallelReconnect,FastLocal:fastLocal);
        var dial=new GroupDial(scope,offer,false,stop);
        groupDials[mailbox]=dial;
        bool offered=false, connected=false;
        BrowserRtc? rtc=null;
        try
        {
            if (!automatic) KnownStatus($"正在联系「{saved.Device.Name}」…");
            rtc=GroupRtc(true,fastLocal);
            var sdp=await rtc.LocalDescriptionAsync(true,stop.Token);
            _=SendGroupOffer(dial,saved.Device,offer with {Sdp=sdp},stop.Token);
            offered=true;
            RefreshKnownControls();
            int receiptSeconds=fastLocal && saved.Device.ParallelReconnect ? 3 : automatic ? 8 : 10;
            offered=await dial.Reached.Task.WaitAsync(TimeSpan.FromSeconds(receiptSeconds),stop.Token);
            if (!offered) return DialResult.Unavailable;
            var reply=await dial.Reply.Task.WaitAsync(stop.Token);
            if (reply.Kind=="deny") return DialResult.Declined;
            if (reply.Kind!="answer" || reply.Sdp is null) return DialResult.Unavailable;
            rtc.RemoteDescription(reply.Sdp,false);
            await AttachSavedPeer(scope,saved.Device,rtc,stop.Token,fastLocal);
            connected=true;
            return DialResult.Connected;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return DialResult.Canceled; }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException or CryptographicException)
        { return DialResult.Unavailable; }
        finally
        {
            if (!connected) rtc?.Dispose();
            EndGroupDial(mailbox,dial);
            if (offered && !connected && !closed && rooms.Contains(scope))
            {
                var cancel=offer with { Kind="cancel" };
                _=SendLocal(scope,saved.Device,cancel,knownLifetime.Token);
                if (dial.Relayed) _=TrySendKnown(saved.Device,cancel);
            }
        }
    }

    private void EndGroupDial(string mailbox,GroupDial dial)
    {
        dial.Stop.Cancel();
        if (groupDials.GetValueOrDefault(mailbox)==dial) groupDials.Remove(mailbox);
        dial.Finished.TrySetResult();
        if (!closed) RefreshKnownControls();
    }

    private static BrowserRtc GroupRtc(bool host,bool fastLocal) => new(host,useStun:!fastLocal,desktopEnabled:true,desktopVideo:DesktopVideoCodec.ReceiveFormats,
        desktopScroll:true,desktopStreaming:BundledStreaming.Present);

    private async Task AttachSavedPeer(Room group,KnownDevice saved,BrowserRtc rtc,CancellationToken token,bool fastLocal=false)
    {
        if (!rooms.Contains(group) || LiveSaved(saved.Mailbox) is not null)
            throw new OperationCanceledException();
        var peer=MakeRoomPeer(group,new(Guid.NewGuid().ToString("N"),saved.Name),cloud:false);
        try
        {
            await peer.Engine.AttachAsync(rtc,token,TimeSpan.FromSeconds(fastLocal ? 3 : 15));
            token.ThrowIfCancellationRequested();
            if (!rooms.Contains(group) || LiveSaved(saved.Mailbox) is not null)
                throw new OperationCanceledException();
            peer.Rtc=rtc;
            peer.Authenticated=saved;
            peer.State=rtc.AddressFamilyLabel() is { } family ? family+" 直连" : "已直连";
            foreach (var old in group.Members.Where(p=>p.Ended && p.Pairing?.Mailbox==saved.Mailbox).ToArray())
                group.Members.Remove(old);
            AddMember(group,peer);
            RecordPairing(peer,saved.Mailbox);
            TrackGroupPeer(peer);
            _=LearnDeviceAsync(peer,saved);
            Refresh();
        }
        catch { FinishPeer(peer,"连接未建立"); throw; }
    }
}
