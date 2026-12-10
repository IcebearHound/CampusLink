using System.Text.Json;

namespace CampusLink.Core;

/// <summary>Optional, connection-scoped clipboard stream. File frames never exceed Chunk bytes.</summary>
public sealed class BrowserClipboard(Guid session, Guid peer, Action<object> control, Action<byte[]> data,
    bool manual = true, bool desktop = false, bool files = false)
{
    public const int FrameSize = BrowserTransfers.Chunk + 1;
    private const int Batch = 8 * BrowserTransfers.Chunk;
    private const byte Marker = 0xc1;
    private readonly object gate = new();
    private readonly bool localWinsTies = string.CompareOrdinal(session.ToString("D"), peer.ToString("D")) > 0;
    private string? local, remote, localManual, remoteManual;
    private Guid? desktopSession, peerDesktopSession, stoppedDesktop, peerStoppedDesktop;
    private bool declined, desktopPaused, peerDesktopPaused;
    private int clock, latest, consentVersion;
    private bool fromPeer, closed;
    private Entry? sending, queued, receiving;
    public event Action? Changed;
    public event Action<int, string, byte[]>? Received;

    private sealed class Entry(int revision, string kind, byte[] bytes)
    {
        public readonly int Revision = revision;
        public readonly string Kind = kind;
        public readonly byte[] Bytes = bytes;
        public int Offset;
    }

    public bool ManualAvailable => manual;
    public bool SupportsDesktop => desktop;
    public bool SupportsFiles => files;
    private bool DesktopOffered => desktopSession is { } id && stoppedDesktop != id && peerStoppedDesktop != id &&
        !desktopPaused && !(peerDesktopSession==id && peerDesktopPaused);
    public bool Automatic { get { lock (gate) return Active && localManual != local; } }
    public bool StartingWithDesktop { get { lock (gate) return !closed && DesktopOffered && !Active; } }
    public bool Enabled { get { lock (gate) return !closed && (localManual is not null || DesktopOffered); } }
    public bool Declined { get { lock (gate) return declined; } }
    public string? IncomingRequest { get { lock (gate) return !closed && localManual is null && !DesktopOffered ? remoteManual : null; } }
    public bool Active { get { lock (gate) return !closed && local is not null && remote is not null; } }
    public int? CaptureConsent() { lock (gate) return Active ? consentVersion : null; }
    internal string? TransferToken(int consent) { lock (gate) return Active && consent == consentVersion ? local : null; }
    internal bool AuthorizesTransfer(string? token,bool outbound)
    {
        lock (gate) return Active && token == (outbound ? local : remote);
    }
    public bool CanApply(int revision) { lock (gate) return Active && fromPeer && latest == revision; }

    public void Enable(bool value)
    {
        lock (gate)
        {
            if (closed) return;
            if (value)
            {
                if (!manual || localManual is not null || DesktopOffered) return;
                Bind(remoteManual, true);
                return;
            }
            if (!Enabled) return;
            string? reply = remoteManual;
            bool hadManual = localManual is not null || reply is not null;
            localManual = remoteManual = null;
            declined = false;
            Guid? stop = DesktopOffered ? desktopSession : null;
            if (stop is not null) stoppedDesktop = stop;
            UpdateStream();
            if (stop is { } id) SendDesktop(id, false);
            if (hadManual) SendManual(null, reply);
            Changed?.Invoke();
        }
    }

    public void Respond(string request, bool allow)
    {
        lock (gate)
        {
            if (IncomingRequest != request) return;
            Bind(request, allow);
        }
    }

    private void Bind(string? reply, bool allow)
    {
        declined = false;
        localManual = allow ? Guid.NewGuid().ToString("D") : null;
        if (!allow) remoteManual = null;
        UpdateStream();
        SendManual(localManual, reply);
        Changed?.Invoke();
    }

    private void SendManual(string? token, string? reply)
    {
        if (reply is null) control(new { type = "clip-bind", token });
        else control(new { type = "clip-bind", token, reply });
    }

    // Only an approved desktop session on this device can authorize the peer's announcement.
    public void SetDesktopSession(Guid? id)
    {
        lock (gate)
        {
            if (closed || !desktop || desktopSession == id || id == Guid.Empty) return;
            var previous = desktopSession;
            desktopSession = id;
            desktopPaused = false;
            UpdateStream();
            if (previous is { } ended) SendDesktop(ended, false);
            if (DesktopOffered && id is { } started) SendDesktop(started, true);
            Changed?.Invoke();
        }
    }

    public void PauseDesktopSession(Guid id,bool paused)
    {
        lock (gate)
        {
            if (closed || desktopSession != id || desktopPaused == paused ||
                stoppedDesktop == id || peerStoppedDesktop == id) return;
            desktopPaused=paused;
            UpdateStream();
            control(new { type = "clip-desktop-pause", session = id, paused });
            Changed?.Invoke();
        }
    }

    public void DeclineDesktopSession(Guid id)
    {
        lock (gate)
            if (!closed && desktop && id != Guid.Empty) SendDesktop(id, false);
    }

    private void SendDesktop(Guid id, bool enabled) => control(new { type = "clip-desktop", session = id, enabled });

    private void UpdateStream()
    {
        string? nextLocal = null, nextRemote = null;
        if (localManual is not null && remoteManual is not null)
            (nextLocal, nextRemote) = (localManual, remoteManual);
        else if (DesktopOffered && desktopSession == peerDesktopSession)
            nextLocal = nextRemote = desktopSession!.Value.ToString("D");
        if ((local, remote) == (nextLocal, nextRemote)) return;
        (local, remote) = (nextLocal, nextRemote);
        ResetStream();
    }

    public bool Publish(string kind, byte[] bytes, int? consent = null)
    {
        lock (gate)
        {
            if (!Active || consent is { } version && version != consentVersion ||
                !Valid(kind, bytes.Length) || clock >= int.MaxValue - 1) return false;
            latest = ++clock;
            fromPeer = false;
            queued = new(latest, kind, bytes);
            Pump();
            return true;
        }
    }

    internal void Read(string? type, JsonElement obj)
    {
        lock (gate)
        {
            if (closed) return;
            string? token = String(obj, "token");
            if (type == "clip-bind")
            {
                if (!manual || !obj.TryGetProperty("token", out var value) ||
                    (value.ValueKind != JsonValueKind.Null && !ValidId(token, out _))) return;
                bool isReply = obj.TryGetProperty("reply", out _);
                if (isReply && (localManual is null || String(obj, "reply") != localManual)) return;
                if (token is null)
                {
                    if (remoteManual is null && !isReply) return;
                    declined = localManual is not null && remoteManual is null;
                    localManual = remoteManual = null;
                }
                else
                {
                    if (remoteManual == token) return;
                    declined = false;
                    remoteManual = token;
                }
                UpdateStream();
                Changed?.Invoke();
                return;
            }
            if (type == "clip-desktop")
            {
                if (!desktop || !ValidId(String(obj, "session"), out var id) ||
                    !obj.TryGetProperty("enabled", out var enabled)) return;
                if (enabled.ValueKind == JsonValueKind.True)
                {
                    if (peerDesktopSession != id) peerDesktopPaused=false;
                    peerDesktopSession = id;
                }
                else if (enabled.ValueKind == JsonValueKind.False)
                {
                    if (peerDesktopSession == id) peerDesktopSession = null;
                    peerStoppedDesktop = id;
                }
                else return;
                UpdateStream();
                Changed?.Invoke();
                return;
            }
            if (type == "clip-desktop-pause")
            {
                if (!desktop || !ValidId(String(obj, "session"), out var id) || peerDesktopSession != id ||
                    !obj.TryGetProperty("paused", out var paused) || paused.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return;
                peerDesktopPaused=paused.GetBoolean();
                UpdateStream();
                Changed?.Invoke();
                return;
            }
            if (!Active || token != local) return;
            int revision = Number(obj, "rev");
            if (revision <= 0 || revision >= int.MaxValue) return;
            if (type == "clip-start" && receiving is null)
            {
                string? kind = String(obj, "kind");
                int length = Number(obj, "size");
                if (String(obj, "sender") != remote || kind is null || !Valid(kind, length)) return;
                clock = Math.Max(clock,revision);
                receiving = new(revision, kind, new byte[length]);
            }
            else if (type == "clip-credit" && sending is { } current && current.Revision == revision && Number(obj,"count") == current.Offset)
            {
                if (current.Offset == current.Bytes.Length)
                {
                    sending = null;
                    Pump();
                }
                else SendBatch(current);
            }
        }
    }

    internal void Read(byte[] frame)
    {
        lock (gate)
        {
            if (!Active || receiving is not { } current || frame.Length != FrameSize || frame[0] != Marker) return;
            int count = Math.Min(BrowserTransfers.Chunk,current.Bytes.Length-current.Offset);
            frame.AsSpan(1,count).CopyTo(current.Bytes.AsSpan(current.Offset));
            current.Offset += count;
            if (current.Offset == current.Bytes.Length)
            {
                receiving = null;
                // Lamport order plus the session ID tie-break makes concurrent copies converge.
                if (current.Revision > latest || current.Revision == latest && !fromPeer && !localWinsTies)
                {
                    latest = current.Revision;
                    fromPeer = true;
                    if (queued is { } pending && pending.Revision <= latest) queued = null;
                    Received?.Invoke(latest,current.Kind,current.Bytes);
                }
            }
            if (receiving is null || current.Offset % Batch == 0)
                control(new { type = "clip-credit", token = remote, rev = current.Revision, count = current.Offset });
        }
    }

    private void Pump()
    {
        if (sending is not null || queued is not { } next) return;
        sending = next;
        queued = null;
        control(new { type = "clip-start", token = remote, sender = local, rev = next.Revision, kind = next.Kind, size = next.Bytes.Length });
        SendBatch(next);
    }

    private void SendBatch(Entry entry)
    {
        int end = Math.Min(entry.Offset + Batch,entry.Bytes.Length);
        while (entry.Offset < end)
        {
            int count = Math.Min(BrowserTransfers.Chunk,end-entry.Offset);
            var frame = new byte[FrameSize];
            frame[0] = Marker;
            entry.Bytes.AsSpan(entry.Offset,count).CopyTo(frame.AsSpan(1));
            data(frame);
            entry.Offset += count;
        }
    }

    private void ResetStream()
    {
        consentVersion++;
        receiving = sending = queued = null;
        latest = 0;
        fromPeer = false;
    }

    internal void Close() { lock (gate) { closed = true; ResetStream(); Changed?.Invoke(); } }
    private static bool ValidId(string? token, out Guid id) => Guid.TryParseExact(token, "D", out id) && id != Guid.Empty;
    private static bool Valid(string kind,int length) => kind is "text" or "image" && length > 0 && length <= BrowserTransfers.Limit(kind);
    private static int Number(JsonElement obj,string key) => obj.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : -1;
    private static string? String(JsonElement obj,string key) => obj.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
