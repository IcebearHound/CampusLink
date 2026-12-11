using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CampusLink.App;

internal sealed partial class BrowserWorkspace
{
    private const int DefaultDirectPort=45827;
    private KnownDirectSignal? directSignal;
    private bool reconnectLoopStarted;
    private readonly Dictionary<string,LocalDial> localDials=[];
    private readonly Dictionary<Guid,long> routedPackets=[];
    private readonly Dictionary<string,long> nextLocalDial=[];
    private sealed class LocalDial(Room group,KnownSignal offer,bool incoming,CancellationTokenSource stop)
    {
        public Room Group { get; }=group;
        public KnownSignal Offer { get; }=offer;
        public bool Incoming { get; }=incoming;
        public CancellationTokenSource Stop { get; }=stop;
        public TaskCompletionSource Finished { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reached { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(knownLifetime.Token))
            {
                var items=known.Devices;
                if (items.Count==0) continue;
                var now=Environment.TickCount64;
                foreach (var item in items)
                {
                    if (localDials.Count>=3) break;
                    var mailbox=item.Device.Mailbox;
                    var scope=GroupFor(mailbox,g=>GroupAllows(g,item));
                    // Work independently from online invitations and existing file/desktop sessions.
                    if (scope is null || LiveSaved(mailbox) is not null || localDials.ContainsKey(mailbox) ||
                        attempt?.SavedDevice?.Mailbox==mailbox || now<nextLocalDial.GetValueOrDefault(mailbox)) continue;
                    if (RouteFor(item.Device) is null && !BridgePeers(scope,null).Any()) continue;
                    nextLocalDial[mailbox]=now+25_000+Random.Shared.Next(0,5000);
                    _=DialLocal(scope,item,automatic:true);
                }
            }
        }
        catch (OperationCanceledException) when (knownLifetime.IsCancellationRequested) { }
        catch (IOException ex) { if (!closed) main.ToastMessage(ex.Message); }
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

    private void ForwardLocal(Room scope,KnownRoutePacket packet,RoomPeer? except)
    {
        foreach (var row in BridgePeers(scope,except))
            if (row.Engine.Connection is { } connection) row.Engine.SendKnownRoute(connection,packet);
    }

    private async Task SendLocal(Room scope,KnownDevice peer,KnownSignal msg,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var packet=new KnownRoutePacket(Guid.NewGuid(),peer.Mailbox,new(known.Mailbox,known.Seal(peer,msg)));
        TakePacket(packet.PacketId);
        ForwardLocal(scope,packet,null);
        if (RouteFor(peer) is { } route) await KnownDirectSignal.SendAsync(route,packet,token);
    }

    private static KnownDirectRoute? RouteFor(KnownDevice device) => device.Direct ??
        (device.Networks.Length>0 ? new(device.Networks.Select(n=>n.Address).Distinct().ToArray(),DefaultDirectPort) : null);

    private async Task SendLocalReply(Room group,KnownDevice peer,KnownSignal signal,CancellationToken token)
    {
        try { await SendLocal(group,peer,signal,token); }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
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
            var mailbox=saved.Device.Mailbox;
            var scope=source is { Group:var via } && via.Pairings.Any(row=>row.Mailbox==mailbox) ? via :
                GroupFor(mailbox,g=>GroupAllows(g,saved)) ?? GroupFor(mailbox);
            if (msg.Kind=="offer" && (scope is null || LiveSaved(mailbox) is not null)) return;
            if (msg.Kind=="offer" && msg.Automatic && !GroupAllows(scope!,saved))
            {
                // Do not let an unauthorized crossed offer cancel a valid outgoing one.
                using var deny=new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await SendLocal(scope!,saved.Device,msg with {Kind="deny",Sdp=null},deny.Token);
                return;
            }
            if (localDials.TryGetValue(mailbox,out var pending))
            {
                if (pending.Offer.Id==msg.Id && pending.Offer.Expires==msg.Expires)
                {
                    if (pending.Incoming && msg.Kind=="cancel") pending.Stop.Cancel();
                    else if (!pending.Incoming && msg.Kind is "received" or "answer" or "deny" or "busy")
                    {
                        if (msg.Kind!="received") pending.Reply.TrySetResult(msg);
                        pending.Reached.TrySetResult();
                    }
                    return;
                }
                if (pending.Incoming || msg.Kind!="offer" || string.CompareOrdinal(known.Mailbox,mailbox)<0) return;
                pending.Stop.Cancel();
                localDials.Remove(mailbox);
            }
            if (msg.Kind!="offer" || scope is null) return;
            if (!TakePacket(msg.Id)) return; // Replayed offers cannot open a second request.
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token,scope.Lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(msg.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),0,90_000)));
            if (localDials.Count>=3 || attempt?.SavedDevice?.Mailbox==mailbox)
            {
                await SendLocal(scope,saved.Device,msg with {Kind="busy",Sdp=null},timeout.Token);
                return;
            }
            var dial=new LocalDial(scope,msg,true,timeout);
            localDials[mailbox]=dial;
            try
            {
                if (!GroupAllows(scope,saved))
                {
                    _=SendLocalReply(scope,saved.Device,msg with {Kind="received",Sdp=null},timeout.Token);
                    if (!await AskConnection(saved.Device.Name,timeout.Token))
                    { await SendLocal(scope,saved.Device,msg with {Kind="deny",Sdp=null},timeout.Token); return; }
                }
                var rtc=GroupRtc(false);
                bool attached=false;
                try
                {
                    rtc.RemoteDescription(msg.Sdp!,true);
                    var answer=await rtc.LocalDescriptionAsync(false,timeout.Token);
                    if (known.Find(mailbox) is not { } active || msg.Automatic && !GroupAllows(scope,active)) return;
                    _=SendLocalReply(scope,saved.Device,msg with { Kind="answer",Sdp=answer },timeout.Token);
                    // Ownership is transferred only after a successful, workspace-level attach.
                    await AttachSavedPeer(scope,saved.Device,rtc,timeout.Token);
                    attached=true;
                }
                finally { if (!attached) rtc.Dispose(); }
            }
            finally { EndLocalDial(mailbox,dial); }
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }

    private async Task<DialResult> DialLocal(Room scope,RememberedDevice saved,bool automatic,CancellationToken parent=default)
    {
        string mailbox=saved.Device.Mailbox;
        if (LiveSaved(mailbox) is not null) return DialResult.Connected;
        if (localDials.ContainsKey(mailbox) || localDials.Count>=3) return DialResult.Canceled;
        if (RouteFor(saved.Device) is null && !BridgePeers(scope,null).Any()) return DialResult.Unavailable;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token,scope.Lifetime.Token,parent);
        stop.CancelAfter(TimeSpan.FromSeconds(automatic ? 26 : 55));
        var offer=new KnownSignal(Guid.NewGuid(),"offer",DateTimeOffset.UtcNow.AddSeconds(automatic ? 26 : 55).ToUnixTimeMilliseconds(),
            Automatic:automatic);
        var dial=new LocalDial(scope,offer,false,stop);
        localDials[mailbox]=dial;
        bool offered=false, connected=false;
        BrowserRtc? rtc=null;
        try
        {
            if (!automatic) KnownStatus($"正在通过本地地址或设备组联系「{saved.Device.Name}」…");
            rtc=GroupRtc(true);
            var sdp=await rtc.LocalDescriptionAsync(true,stop.Token);
            _=SendLocalReply(scope,saved.Device,offer with {Sdp=sdp},stop.Token);
            offered=true;
            RefreshKnownControls();
            await dial.Reached.Task.WaitAsync(TimeSpan.FromSeconds(automatic ? 8 : 10),stop.Token);
            var reply=await dial.Reply.Task.WaitAsync(stop.Token);
            if (reply.Kind=="deny") return DialResult.Declined;
            if (reply.Kind!="answer" || reply.Sdp is null) return DialResult.Unavailable;
            rtc.RemoteDescription(reply.Sdp,false);
            await AttachSavedPeer(scope,saved.Device,rtc,stop.Token);
            connected=true;
            return DialResult.Connected;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return DialResult.Canceled; }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException or CryptographicException)
        { return DialResult.Unavailable; }
        finally
        {
            if (!connected) rtc?.Dispose();
            EndLocalDial(mailbox,dial);
            if (offered && !connected && !closed && rooms.Contains(scope))
                _=CancelLocalOffer(scope,saved.Device,offer);
        }
    }

    private async Task CancelLocalOffer(Room scope,KnownDevice saved,KnownSignal offer)
    {
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await SendLocal(scope,saved,offer with { Kind="cancel" },stop.Token); }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }

    private void EndLocalDial(string mailbox,LocalDial dial)
    {
        if (localDials.GetValueOrDefault(mailbox)==dial) localDials.Remove(mailbox);
        dial.Finished.TrySetResult();
        if (!closed) RefreshKnownControls();
    }

    private static BrowserRtc GroupRtc(bool host) => new(host,desktopEnabled:true,desktopVideo:DesktopVideoCodec.ReceiveFormats,
        desktopScroll:true,desktopStreaming:BundledStreaming.Present);

    private async Task AttachSavedPeer(Room group,KnownDevice saved,BrowserRtc rtc,CancellationToken token)
    {
        if (!rooms.Contains(group) || LiveSaved(saved.Mailbox) is not null)
            throw new OperationCanceledException();
        var peer=MakeRoomPeer(group,new(Guid.NewGuid().ToString("N"),saved.Name),cloud:false);
        try
        {
            await peer.Engine.AttachAsync(rtc,token,TimeSpan.FromSeconds(15));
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
