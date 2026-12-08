using System.Text.Json;

namespace CampusLink.Core;

/// <summary>Optional, connection-scoped clipboard stream. File frames never exceed Chunk bytes.</summary>
public sealed class BrowserClipboard(Guid session, Guid peer, Action<object> control, Action<byte[]> data)
{
    public const int FrameSize = BrowserTransfers.Chunk + 1;
    private const int Batch = 8 * BrowserTransfers.Chunk;
    private const byte Marker = 0xc1;
    private readonly object gate = new();
    private readonly bool localWinsTies = string.CompareOrdinal(session.ToString("D"), peer.ToString("D")) > 0;
    private string? local, remote;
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

    public bool Enabled { get { lock (gate) return local is not null; } }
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
            if (closed || value == (local is not null)) return;
            local = value ? Guid.NewGuid().ToString("D") : null;
            ResetStream();
            control(new { type = "clip-bind", token = local });
            Changed?.Invoke();
        }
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
                if (token is not null && (!Guid.TryParseExact(token,"D",out var id) || id == Guid.Empty)) return;
                if (remote == token) return;
                remote = token;
                ResetStream();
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
    private static bool Valid(string kind,int length) => kind is "text" or "image" && length > 0 && length <= BrowserTransfers.Limit(kind);
    private static int Number(JsonElement obj,string key) => obj.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : -1;
    private static string? String(JsonElement obj,string key) => obj.TryGetProperty(key,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
