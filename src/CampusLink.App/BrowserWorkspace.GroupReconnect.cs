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
    private readonly Dictionary<string,(long Due,int Delay,bool Declined)> groupRetries=[];
    // A live peer may authorize us to call it back after loss. This grants neither
    // inbound trust nor permission to wake the device, and is never persisted.
    private readonly Dictionary<string,Room> recoveries=[];
    private readonly SemaphoreSlim recheck=new(0,1);
    private const int BackgroundLimit=3;
    private static readonly Lazy<Task<DesktopVideoFormats>> GroupVideo=new(()=>Task.Run(()=>DesktopVideoCodec.ReceiveFormats));
    private readonly Queue<long> automaticPosts=[];
    private sealed class GroupDial(Room group,KnownSignal offer,bool incoming,CancellationTokenSource stop)
    {
        public Room Group { get; }=group;
        public KnownSignal Offer { get; }=offer;
        public bool Incoming { get; }=incoming;
        public bool Relayed { get; set; }
        public string Stage { get; set; }="正在联系";
        public bool Matches(KnownSignal signal) => Offer.Id==signal.Id && Offer.Expires==signal.Expires;
        public CancellationTokenSource Stop { get; }=stop;
        public TaskCompletionSource Finished { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Reached { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasReply => Reached.Task.IsCompletedSuccessfully && Reached.Task.Result;
        public TaskCompletionSource<KnownSignal> Reply { get; }=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private BrowserRtc? negotiated;
        private string[]? extra;

        // Direct and relay messages may arrive in either order. Accept one batch per
        // request and only apply it after the corresponding offer/answer is installed.
        public void SetRemote(BrowserRtc rtc,string sdp)
        {
            rtc.RemoteDescription(sdp,Incoming);
            negotiated=rtc;
            if (extra is not null) rtc.AddRemoteCandidates(extra);
        }

        public void Supplement(string[] candidates)
        {
            if (extra is not null || !Offer.Trickle || Stop.IsCancellationRequested) return;
            extra=candidates;
            negotiated?.AddRemoteCandidates(candidates);
        }
    }
    private enum DialResult { Connected, Unavailable, Declined, Busy, DirectFailed, Canceled }

    private void StartGroupReconnect()
    {
        if (closed || reconnectLoopStarted) return;
        reconnectLoopStarted=true;
        // Overlap the one-time Windows decoder check with the rest of window startup.
        if (known.Devices.Any(item=>rooms.Any(group=>GroupAllows(group,item)))) _=GroupVideo.Value;
        _=ReconnectGroupsAsync();
    }

    private void CheckGroupsSoon()
    {
        // Called on the dispatcher. Coalesce bursts of adapter and bridge changes.
        if (!closed && recheck.CurrentCount==0) recheck.Release();
    }

    private void RouteAvailable(Room? bridge=null)
    {
        if (closed) return;
        foreach (var (mailbox,retry) in groupRetries.ToArray())
            if (!retry.Declined && (bridge is null || bridge.Pairings.Any(p=>p.Mailbox==mailbox)))
                groupRetries.Remove(mailbox);
        CheckGroupsSoon();
    }

    private int? StartDirectListener()
    {
        if (directSignal is null)
        {
            try
            {
                try { directSignal=new(known.DirectPort is >0 and <=65535 ? known.DirectPort : DefaultDirectPort); }
                catch (SocketException) { directSignal=new(0); }
                known.SaveDirectPort(directSignal.Port);
                _=directSignal.ListenAsync((packet,path)=>main.Dispatcher.InvokeAsync(
                    ()=>ReceiveLocalRoute(null,null,packet,path)).Task.Unwrap(),knownLifetime.Token);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            { directSignal?.Dispose(); directSignal=null; return null; }
        }
        return directSignal.Port;
    }

    private bool GroupAllows(Room group,RememberedDevice item) => rooms.Contains(group) &&
        group.Pairings.Any(row=>row.Mailbox==item.Device.Mailbox && !row.Paused) &&
        (group.Trusted || item.AutoConnect);

    private readonly record struct SavedRow(GroupPairing Device,string? Progress,bool CanReconnect);

    private IEnumerable<SavedRow> SavedOffline(Room group) => group.Pairings.Where(row=>row.Mailbox is not null &&
        !group.Members.Any(peer=>!peer.Ended && (peer.Pairing?.Mailbox==row.Mailbox ||
            peer.Pairing is null && peer.Name==row.Name)))
        .Select(row=>new SavedRow(row,ReconnectStage(row.Mailbox!),CanReconnect(row.Mailbox!)));

    internal bool ReconnectingDevice => groupDials.Count!=0 || attempt?.SavedDevice is not null;

    private string? ReconnectStage(string id)
    {
        if (groupDials.TryGetValue(id,out var dial)) return dial.Stage;
        if (attempt?.SavedDevice?.Mailbox==id) return "连接中";
        return recoveries.ContainsKey(id) ? "等待重试" : null;
    }

    private void RefreshReconnectState()
    {
        if (closed) return;
        RefreshKnownControls();
        RefreshGroups();
        main.RefreshDeviceViews();
    }

    private RoomPeer? LiveSaved(string mailbox) =>
        AllRoomPeers.FirstOrDefault(p=>Ready(p) && (p.Pairing?.Mailbox==mailbox || p.Desktop?.ShortcutMailbox==mailbox));

    private async Task ReconnectGroupsAsync()
    {
        // Let the window finish constructing, without waiting for the first polling interval.
        await Task.Yield();
        try
        {
            do
            {
                if (closed) return;
                var now=Environment.TickCount64;
                foreach (var item in known.Devices.OrderByDescending(d=>recoveries.ContainsKey(d.Device.Mailbox))
                    .ThenBy(d=>groupRetries.GetValueOrDefault(d.Device.Mailbox).Due))
                {
                    if (groupDials.Count>=BackgroundLimit) break;
                    var mailbox=item.Device.Mailbox;
                    var scope=recoveries.GetValueOrDefault(mailbox);
                    if (scope is not null && (!rooms.Contains(scope) || !scope.Pairings.Any(row=>row.Mailbox==mailbox && !row.Paused)))
                    {
                        recoveries.Remove(mailbox);
                        scope=null;
                    }
                    scope ??= GroupFor(mailbox,g=>GroupAllows(g,item));
                    // Work independently from online invitations and existing file/desktop sessions.
                    var retry=groupRetries.GetValueOrDefault(mailbox);
                    if (scope is null || now<retry.Due || LiveSaved(mailbox) is not null ||
                        groupDials.ContainsKey(mailbox) || attempt?.SavedDevice?.Mailbox==mailbox) continue;
                    if (knownRelay?.IsReady!=true && RouteFor(item.Device) is null && !BridgePeers(scope,null).Any()) continue;
                    _=RestoreGroupPeer(scope,item,retry.Delay);
                }
                await recheck.WaitAsync(TimeSpan.FromSeconds(1),knownLifetime.Token);
            } while (!closed);
        }
        catch (OperationCanceledException) when (knownLifetime.IsCancellationRequested) { }
        catch (IOException ex) { if (!closed) main.ToastMessage(ex.Message); }
    }

    private async Task RestoreGroupPeer(Room scope,RememberedDevice item,int previousDelay)
    {
        string mailbox=item.Device.Mailbox;
        var result=await DialGroup(scope,item,automatic:true,first:previousDelay==0);
        if (closed || result is DialResult.Connected or DialResult.Canceled || LiveSaved(mailbox) is not null) return;
        if (result==DialResult.Declined && recoveries.Remove(mailbox)) RefreshReconnectState();
        if (!GroupAllows(scope,item) && !recoveries.ContainsKey(mailbox)) return;
        // A refusal isn't a transient network failure. Never hammer a peer that declined.
        int delay=result==DialResult.Declined ? 30 : Math.Clamp(previousDelay*2,2,30);
        groupRetries[mailbox]=(Environment.TickCount64+delay*1000,delay,result==DialResult.Declined);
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

    private async Task<bool> SendLocal(Room scope,KnownDevice peer,KnownSignal msg,CancellationToken token,
        KnownDirectSignal.ReplyPath? path=null)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var packet=new KnownRoutePacket(Guid.NewGuid(),peer.Mailbox,new(known.Mailbox,known.Seal(peer,msg)));
            TakePacket(packet.PacketId);
            if (path is not null && await path.SendAsync(packet,token)) return true;
            bool forwarded=ForwardLocal(scope,packet,null);
            bool sent=RouteFor(peer) is { } route && await KnownDirectSignal.SendAsync(route,packet,
                msg.Kind=="offer" && msg.ReplyOnSocket ? ReceiveReply : null,token);
            return sent || forwarded;

            void ReceiveReply(KnownRoutePacket reply) => _=main.Dispatcher.InvokeAsync(
                ()=>ReceiveLocalRoute(null,null,reply,answerTo:msg));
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
            if (offer.Automatic)
            {
                long now=Environment.TickCount64;
                while (automaticPosts.TryPeek(out long first) && now-first>=60_000) automaticPosts.Dequeue();
                if (automaticPosts.Count>=24) return false;
                automaticPosts.Enqueue(now);
            }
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

    private async Task SendExtraCandidates(GroupDial dial,KnownDevice peer,BrowserRtc rtc,string initial,
        KnownDirectSignal.ReplyPath? path=null)
    {
        var token=dial.Stop.Token;
        try
        {
            var extra=await rtc.AdditionalCandidatesAsync(initial,token);
            if (extra.Length==0 || token.IsCancellationRequested) return;
            var msg=dial.Offer with { Kind="ice",Sdp=null,Candidates=extra };
            _=SendLocal(dial.Group,peer,msg,token,path);
            if (msg.Automatic || msg.GroupRoute) await TrySendKnown(peer,msg,token);
        }
        catch (Exception ex) when (Expected(ex)) { } // A late route must never tear down a working one.
    }

    private async Task ReceiveLocalRoute(RoomPeer? source,object? link,KnownRoutePacket packet,
        KnownDirectSignal.ReplyPath? path=null,KnownSignal? answerTo=null)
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
            if (known.Find(packet.Envelope.From) is not { } saved || known.Open(saved.Device,packet.Envelope) is not { } msg) return;
            if (answerTo is not null && (msg.Id!=answerTo.Id || msg.Expires!=answerTo.Expires ||
                msg.Kind is "offer" or "cancel")) return;
            if (!TakePacket(packet.PacketId)) return;
            await ReceiveGroupSignal(saved,msg,source,viaRelay:false,msg.ReplyOnSocket ? path : null);
        }
        catch (Exception ex) when (Expected(ex) || ex is CryptographicException) { }
    }

    private async Task ReceiveGroupSignal(RememberedDevice saved,KnownSignal msg,RoomPeer? source,bool viaRelay,
        KnownDirectSignal.ReplyPath? path=null)
    {
        var mailbox=saved.Device.Mailbox;
        var pending=groupDials.GetValueOrDefault(mailbox);
        if (msg.Kind!="offer")
        {
            if (pending is null || !pending.Matches(msg)) return;
            if (msg is { Kind:"ice",Candidates:{ } extra }) pending.Supplement(extra);
            else if (pending.Incoming && msg.Kind=="cancel") pending.Stop.Cancel();
            else if (!pending.Incoming && msg.Kind is "received" or "answer" or "deny" or "busy")
            {
                // Older releases can answer one copy and report the other route as busy.
                if (pending.Offer.Automatic && msg.Kind=="busy") return;
                if (msg.Kind!="received") pending.Reply.TrySetResult(msg);
                pending.Reached.TrySetResult(true);
                if (msg.Kind=="received" && !pending.Reply.Task.IsCompleted && pending.Stage=="正在联系")
                {
                    pending.Stage=pending.Offer.Automatic ? "正在直连" : "等待对方确认";
                    if (!pending.Offer.Automatic) KnownStatus($"等待「{saved.Device.Name}」确认连接…");
                    else RefreshReconnectState();
                }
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
            // Never tear down an acknowledged handshake for a late crossed request.
            if (pending.Incoming || pending.Matches(msg) || pending.HasReply ||
                (!pending.Offer.Automatic && msg.Automatic)) return;
            if (pending.Offer.Automatic==msg.Automatic && string.CompareOrdinal(known.Mailbox,mailbox)<0)
            {
                // Prefer the lower mailbox on symmetric links. If only the opposite TCP
                // route works, its authenticated caller is still waiting on this socket.
                if (path is null) return;
                try { if (await pending.Reached.Task.WaitAsync(TimeSpan.FromMilliseconds(500),knownLifetime.Token)) return; }
                catch (TimeoutException) { }
                if (closed || pending.HasReply || !path.Open || LiveSaved(mailbox) is not null || !rooms.Contains(scope) ||
                    known.Find(mailbox) is not { } current || current.Device.PublicKey!=saved.Device.PublicKey ||
                    msg.Automatic && !GroupAllows(scope,current) || msg.Expires<=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) return;
                saved=current;
            }
            if (groupDials.TryGetValue(mailbox,out var activeDial))
            {
                if (activeDial!=pending) return;
                pending.Stop.Cancel();
                groupDials.Remove(mailbox);
            }
        }
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token,scope.Lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(msg.Expires-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),0,90_000)));
        if (groupDials.Count>=BackgroundLimit+1 || attempt?.SavedDevice?.Mailbox==mailbox)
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
                dial.Stage="等待本机确认";
                RefreshReconnectState();
                _=Respond("received");
                if (!await AskConnection(saved.Device.Name,timeout.Token))
                { await Respond("deny"); return; }
            }
            else if (path is not null && msg.Automatic)
                _=SendLocal(scope,saved.Device,msg with { Kind="received",Sdp=null },timeout.Token,path);
            dial.Stage="正在直连";
            RefreshReconnectState();
            bool localOnly=msg.Automatic && msg.FastLocal;
            var rtc=await GroupRtcAsync(false,localOnly,timeout.Token);
            bool attached=false;
            try
            {
                timeout.Token.ThrowIfCancellationRequested();
                dial.SetRemote(rtc,msg.Sdp!);
                var answer=await rtc.LocalDescriptionAsync(false,timeout.Token,early:msg.Trickle);
                if (known.Find(mailbox) is not { } active || !needsConsent && !GroupAllows(scope,active)) return;
                var reply=msg with { Kind="answer",Sdp=answer };
                _=SendLocal(scope,saved.Device,reply,timeout.Token,path);
                if (msg.Automatic || msg.GroupRoute) _=TrySendKnown(saved.Device,reply,timeout.Token);
                if (msg.Trickle) _=SendExtraCandidates(dial,saved.Device,rtc,answer,path);
                // Ownership is transferred only after a successful, workspace-level attach.
                await AttachSavedPeer(scope,saved.Device,rtc,timeout.Token,localOnly);
                attached=true;
            }
            finally
            {
                if (!attached)
                {
                    rtc.Dispose();
                    if (msg.Automatic && msg.FastLocal && !closed && groupDials.GetValueOrDefault(mailbox)==dial)
                        groupRetries[mailbox]=(Environment.TickCount64+2000,2,false);
                }
            }
        }
        finally { EndGroupDial(mailbox,dial); }

        async Task Respond(string kind)
        {
            var reply=msg with {Kind=kind,Sdp=null};
            if (path is not null)
            {
                if (!await SendLocal(scope,saved.Device,reply,knownLifetime.Token,path) && (msg.GroupRoute || msg.Automatic))
                    await TrySendKnown(saved.Device,reply);
            }
            else if (msg.GroupRoute)
                await Task.WhenAll(TrySendKnown(saved.Device,reply),SendLocal(scope,saved.Device,reply,knownLifetime.Token));
            else if (viaRelay) await TrySendKnown(saved.Device,reply);
            else await SendLocal(scope,saved.Device,reply,knownLifetime.Token);
        }
    }

    private async Task<DialResult> DialGroup(Room scope,RememberedDevice saved,bool automatic,bool first=false)
    {
        string mailbox=saved.Device.Mailbox;
        if (LiveSaved(mailbox) is not null) return DialResult.Connected;
        if (groupDials.ContainsKey(mailbox)) return DialResult.Canceled;
        if (groupDials.Count>=(automatic ? BackgroundLimit : BackgroundLimit+1)) return DialResult.Busy;
        if (!automatic && !saved.Device.ParallelReconnect && RouteFor(saved.Device) is null && !BridgePeers(scope,null).Any())
            return DialResult.Unavailable;
        // Older peers need a separate host-only pass. Updated peers can try all routes
        // on one connection, without waiting for a STUN timeout or repeating consent.
        bool fastLocal=automatic && first && !saved.Device.TrickleReconnect && HasDirectCandidate(saved.Device);
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(knownLifetime.Token,scope.Lifetime.Token);
        stop.CancelAfter(TimeSpan.FromSeconds(automatic ? 26 : 55));
        var offer=new KnownSignal(Guid.NewGuid(),"offer",DateTimeOffset.UtcNow.AddSeconds(automatic ? 26 : 55).ToUnixTimeMilliseconds(),
            Automatic:automatic,GroupRoute:!automatic && saved.Device.ParallelReconnect,FastLocal:fastLocal,
            ReplyOnSocket:true,Trickle:!fastLocal);
        var dial=new GroupDial(scope,offer,false,stop);
        groupDials[mailbox]=dial;
        bool offered=false, connected=false;
        BrowserRtc? rtc=null;
        try
        {
            if (!automatic) KnownStatus($"正在联系「{saved.Device.Name}」…");
            else RefreshReconnectState();
            rtc=await GroupRtcAsync(true,fastLocal,stop.Token);
            var sdp=await rtc.LocalDescriptionAsync(true,stop.Token,early:saved.Device.TrickleReconnect);
            _=SendGroupOffer(dial,saved.Device,offer with {Sdp=sdp},stop.Token);
            offered=true;
            // A slow mailbox subscription or delivery must not cut short a viable WAN route.
            bool quickProbe=knownRelay?.IsReady!=true && (fastLocal && saved.Device.ParallelReconnect || saved.Device.TrickleReconnect);
            int receiptSeconds=!automatic ? 10 : quickProbe ? 3 : 8;
            offered=await dial.Reached.Task.WaitAsync(TimeSpan.FromSeconds(receiptSeconds),stop.Token);
            if (!offered) return DialResult.Unavailable;
            var reply=await dial.Reply.Task.WaitAsync(stop.Token);
            if (reply.Kind=="deny") return DialResult.Declined;
            if (reply.Kind=="busy") return DialResult.Busy;
            if (reply.Kind!="answer" || reply.Sdp is null) return DialResult.Unavailable;
            dial.Stage="正在直连";
            if (!automatic) KnownStatus($"正在与「{saved.Device.Name}」建立加密直连…");
            else RefreshReconnectState();
            dial.SetRemote(rtc,reply.Sdp);
            if (reply.Trickle && saved.Device.TrickleReconnect) _=SendExtraCandidates(dial,saved.Device,rtc,sdp);
            await AttachSavedPeer(scope,saved.Device,rtc,stop.Token,fastLocal);
            connected=true;
            return DialResult.Connected;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return DialResult.Canceled; }
        catch (Exception ex) when (Expected(ex) || ex is TimeoutException or CryptographicException)
        { return dial.HasReply ? DialResult.DirectFailed : DialResult.Unavailable; }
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
        dial.Reached.TrySetResult(false);
        dial.Finished.TrySetResult();
        RefreshReconnectState();
    }

    // The first Media Foundation decoder probe can be slow. Keep the dispatcher free
    // to process the other peer's offers, receipts and cancellation during cold start.
    private static async Task<BrowserRtc> GroupRtcAsync(bool host,bool fastLocal,CancellationToken token)
    {
        var formats=await GroupVideo.Value.WaitAsync(token).ConfigureAwait(false);
        return await Task.Run(()=>new BrowserRtc(host,useStun:!fastLocal,desktopEnabled:true,desktopVideo:formats,
            desktopScroll:true,desktopStreaming:BundledStreaming.Present),token).ConfigureAwait(false);
    }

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
            groupRetries.Remove(saved.Mailbox);
            recoveries.Remove(saved.Mailbox);
            RecordPairing(peer,saved.Mailbox);
            TrackGroupPeer(peer);
            _=LearnDeviceAsync(peer,saved);
            Refresh();
        }
        catch { FinishPeer(peer,"连接未建立"); throw; }
    }
}
