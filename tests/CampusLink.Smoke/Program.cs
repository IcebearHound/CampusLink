using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.IO.Compression;
using System.Text.Json;
using CampusLink.Core;

static void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    Console.WriteLine("PASS " + name);
}
static async Task Fail<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name);
}

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
var ct = timeout.Token;
var sandbox = Path.Combine(Path.GetTempPath(), "CampusLink-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(sandbox);
try
{
    if (args.Contains("--browser-probe"))
    {
        await BrowserSmoke.RunProbeAsync(sandbox,args.Contains("--cloud"),args.Contains("--join"),ct);
        return;
    }
    await TestUpdatesAsync(sandbox, ct);
    await BrowserSmoke.TestCodeRoutingAsync(ct);
    if (OperatingSystem.IsWindows()) await BrowserSmoke.RunNativeAsync(sandbox,ct);
    using var generatedA = Peer.NewIdentity();
    using var generatedB = Peer.NewIdentity();
    using var a = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
        generatedA.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), "",
        System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.UserKeySet);
    using var b = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
        generatedB.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), "",
        System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.UserKeySet);
    var tcp = new TcpListener(IPAddress.IPv6Loopback, 0);
    tcp.Server.DualMode = false;
    tcp.Start();
    try
    {
        var clock = new FakeClock();
        var expiring = new PairingGate(clock);
        var expired = expiring.Issue();
        Check(expiring.Remaining == TimeSpan.FromMinutes(2), "fresh invitation countdown");
        clock.Now += TimeSpan.FromMinutes(2);
        Check(expiring.Remaining == TimeSpan.Zero && !expiring.Consume(expired), "expired invitation rejected");
        var rateLimited = expiring.Issue();
        for (int i = 0; i < 5; i++) Check(!expiring.Consume(new string('0', 32)), "invalid invitation attempt");
        await Fail<InvalidOperationException>(() => Task.FromResult(expiring.Issue()));
        Check(!expiring.Consume(rateLimited), "pairing cooldown invalidates the invitation");
        clock.Now += TimeSpan.FromSeconds(30);
        var original = expiring.Issue();
        var replacement = expiring.Issue();
        Check(!expiring.Consume(original) && expiring.Consume(replacement) && expiring.Remaining == TimeSpan.Zero,
            "reissuing an invitation replaces it; consuming clears the countdown");

        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        var deviceA = new Device("Unit A", Peer.Pin(a), "::1", port);
        var deviceB = new Device("Unit B", Peer.Pin(b), "::1", port);
        var gate = new PairingGate();
        bool trusted = false;
        int approvals = 0;
        async Task<Peer> Accept()
        {
            var client = await tcp.AcceptTcpClientAsync(ct);
            return await Peer.AcceptAsync(client, b, "Unit B", pin => trusted && pin == deviceA.Pin ? deviceA : null,
                (gate), (device, _) =>
                {
                    approvals++;
                    return Task.FromResult(device.Pin == deviceA.Pin);
                }, ct);
        }

        var attempt = Accept();
        await Fail<AuthenticationException>(() => Peer.ConnectAsync(deviceB with { Pin = new string('F', 64) }, null, a, "Unit A", ct));
        try { await attempt; }
        catch (Exception e) when (e is AuthenticationException or IOException) { }
        Check(approvals == 0, "TLS pin mismatch refused before pairing");

        var secret = gate.Issue();
        var invite = new Invitation(deviceB.Address, deviceB.Port, deviceB.Pin, secret);
        var link = InvitationLink.Create(invite);
        Check(InvitationLink.Parse(link) == invite && InvitationLink.Parse("  " + invite + "\n") == invite,
            "link and legacy CL1 resolve to the same invitation");
        var imported = InvitationLink.Parse($"发你的链接：“{link}”");
        Check(imported == invite && InvitationLink.Parse($"[配对]({link})") == invite, "recognize a link in chat and Markdown");
        foreach (var invalid in new[] { link + "/extra", link + "?extra=1", link + "#extra", link + "%41",
            link + "\n" + link, "https://example.test/?redirect=" + link, "campuslink://pair/_",
            "campuslink://other/abcd", "campuslink://pair/" + new string('A', 257),
            new string(' ', InvitationLink.MaxPasteLength) + link })
            await Fail<FormatException>(() => Task.FromResult(InvitationLink.Parse(invalid)));
        Check(InvitationLink.MayContainInvite("分享 " + link) && InvitationLink.MayContainInvite(invite.ToString()) &&
            !InvitationLink.MayContainInvite("ordinary text"), "recognize sensitive invite text without blocking ordinary clipboard text");
        var webLink = WebInvitationLink.Workspace + "#code=0123ABCD";
        var reply = WebInvitationLink.Workspace + "#invite=" + Uri.EscapeDataString(
            """{"v":1,"type":"answer","name":"手机","sdp":"v=0\r\n"}""");
        Check(WebInvitationLink.Parse($"给你：[配对]({webLink})").AbsoluteUri == webLink &&
            WebInvitationLink.Parse(reply).AbsoluteUri == reply && InvitationLink.MayContainInvite(webLink) &&
            InvitationLink.MayContainInvite(reply) && !InvitationLink.MayContainInvite(WebInvitationLink.Workspace),
            "import browser links from chat and keep both invitation types out of clipboard sync");
        Check(PairingTarget.Parse(" o123-abcd ") is { Kind:PairingTargetKind.Code, Code:"0123ABCD" } &&
            PairingTarget.Parse(webLink) is { Kind:PairingTargetKind.UniversalLink, Link.Fragment:"#code=0123ABCD" } &&
            PairingTarget.Parse(reply) is { Kind:PairingTargetKind.UniversalLink } &&
            PairingTarget.Parse($"给你：[配对]({link})").Legacy == invite &&
            PairingTarget.Parse(invite.ToString()).Legacy == invite,
            "one pairing field routes bare codes, explicit web links, manual replies and old Windows invitations");
        await Fail<FormatException>(() => Task.FromResult(PairingTarget.Parse($"{webLink} {link}")));
        await Fail<FormatException>(() => Task.FromResult(PairingTarget.Parse("https://other.invalid/CampusLink/#code=0123ABCD")));
        foreach (var invalid in new[] {
            webLink.Replace("https:", "http:"), webLink.Replace("github.io/", "github.io.evil.example/"),
            WebInvitationLink.Workspace + "other/#code=0123ABCD", webLink + "&next=1", webLink + " " + reply,
            WebInvitationLink.Workspace + "#invite=%7Bfake%7D#fragment", WebInvitationLink.Workspace + "#code=0123O0XX"
        })
            await Fail<FormatException>(() => Task.FromResult(WebInvitationLink.Parse(invalid)));
        attempt = Accept();
        await Fail<AuthenticationException>(() => Peer.ConnectAsync(deviceB, new string('0', 32), a, "Unit A", ct));
        await Fail<AuthenticationException>(async () => { await attempt; });
        Check(approvals == 0, "wrong invitation cannot reach approval");

        attempt = Accept();
        var firstA = await Peer.ConnectAsync(new("Unit B", imported.Pin, imported.Address, imported.Port),
            imported.Secret, a, "Unit A", ct);
        var firstB = await attempt;
        trusted = true;
        Check(approvals == 1 && firstA.Device.Pin == deviceB.Pin && firstB.Device.Pin == deviceA.Pin &&
            !gate.Consume(secret), "imported link completes IPv6 mutual TLS and consumes the one-time invitation");
        Check(firstA.Encryption is "Tls13" or "Tls12", "TLS 1.2 or newer");

        var recvA = Path.Combine(sandbox, "A");
        var recvB = Path.Combine(sandbox, "B");
        Directory.CreateDirectory(recvA);
        Directory.CreateDirectory(recvB);
        var outgoing = Path.Combine(sandbox, "source"); Directory.CreateDirectory(outgoing);
        var srcA = Path.Combine(outgoing, "A.txt"); var srcB = Path.Combine(outgoing, "B.txt");
        await File.WriteAllTextAsync(srcA, "你好 🌐", ct);
        await File.WriteAllTextAsync(srcB, "Hello from B", ct);
        var resumed = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notesA = new ConcurrentQueue<Packet>(); var notesB = new ConcurrentQueue<Packet>();
        var partialId = Guid.NewGuid();
        bool breakForResume = false, cancelForTest = false, useSkip = false;
        var canceledAtB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        (Transfer TA, Transfer TB, Task RA, Task RB) Engines(Peer pa, Peer pb)
        {
            var ta = new Transfer(pa, () => recvA, (_, _) => Task.FromResult<Conflict?>(Conflict.Rename), _ => { });
            var tb = new Transfer(pb, () => recvB, (offer, _) =>
                Task.FromResult<Conflict?>(useSkip && offer.Exists ? Conflict.Skip : Conflict.Rename),
                update =>
                {
                    if (cancelForTest && update.Phase == Phase.Canceled) canceledAtB.TrySetResult();
                    if (update.Id != partialId || update.Phase != Phase.Receiving) return;
                    if (breakForResume && update.Bytes >= Wire.Chunk) pb.Close();
                    if (!breakForResume && update.Bytes > 0) resumed.TrySetResult(update.Bytes);
                });
            var la = Task.Run(() => Read(pa, ta, notesA));
            var lb = Task.Run(() => Read(pb, tb, notesB));
            return (ta, tb, la, lb);
        }
        async Task Read(Peer p, Transfer t, ConcurrentQueue<Packet> queue)
        {
            try
            {
                await p.RunAsync(async (packet, bytes) =>
                {
                    if (!await t.HandleAsync(packet, bytes)) queue.Enqueue(packet with { Text = bytes.Length > 0 ? Convert.ToHexString(bytes) : packet.Text });
                });
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
            finally { await t.DisconnectAsync(); }
        }

        var engines = Engines(firstA, firstB);
        await firstA.SendAsync(new("note", Text: "A → B"), ct: ct);
        await firstB.SendAsync(new("note", Text: "B → A"), ct: ct);
        var copies = await Task.WhenAll(
            engines.TA.SendAsync(new(srcA, "nested/A.txt"), Guid.NewGuid(), ct),
            engines.TB.SendAsync(new(srcB, "B.txt"), Guid.NewGuid(), ct));
        Check(copies.All(x => x) && await File.ReadAllTextAsync(Path.Combine(recvB, "nested/A.txt"), ct) == "你好 🌐" &&
            await File.ReadAllTextAsync(Path.Combine(recvA, "B.txt"), ct) == "Hello from B", "simultaneous bidirectional file transfer and atomic verification");
        Check(notesA.TryDequeue(out var fromB) && fromB.Text == "B → A" &&
            notesB.TryDequeue(out var fromA) && fromA.Text == "A → B", "bidirectional text messages");
        bool duplicate = await engines.TA.SendAsync(new(srcA, "nested/A.txt"), Guid.NewGuid(), ct);
        Check(duplicate && File.Exists(Path.Combine(recvB, "nested/A (2).txt")), "no silent overwrite; keep both");
        useSkip = true;
        Check(!await engines.TA.SendAsync(new(srcA, "nested/A.txt"), Guid.NewGuid(), ct), "skip existing file when requested");
        useSkip = false;
        var empty = Path.Combine(outgoing, "empty.txt"); File.WriteAllBytes(empty, []);
        Check(await engines.TA.SendAsync(new(empty, "empty.txt"), Guid.NewGuid(), ct) &&
            new FileInfo(Path.Combine(recvB, "empty.txt")).Length == 0, "zero-byte file");
        foreach (string path in new[] { "../escape.txt", "C:/x", "/absolute", "nested/CON.txt", "x\\y", "file:zone", ".campuslink-parts/x", "nested/../x" })
            await Fail<IOException>(() => Task.FromResult(ReceivePaths.Resolve(recvB, path)));
        Check(!await engines.TA.SendAsync(new(srcA, "../outside.txt"), Guid.NewGuid(), ct), "unsafe path rejected before disk write");

        var big = Path.Combine(outgoing, "big.bin");
        await using (var file = File.Create(big))
        {
            byte[] pattern = RandomNumberGenerator.GetBytes(Wire.Chunk);
            for (int i = 0; i < (args.Contains("--large") ? 1024 : 24); i++) await file.WriteAsync(pattern, ct);
        }
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cancelForTest = true;
            var canceledId = Guid.NewGuid();
            var send = engines.TA.SendAsync(new(big, "canceled.bin"), canceledId, cancel.Token);
            string dir = Path.Combine(recvB, ".campuslink-parts");
            while (!Directory.EnumerateFiles(dir, $"*-{canceledId:N}-*.partial").Any() && !send.IsCompleted)
                await Task.Delay(1, ct);
            cancel.Cancel();
            Check(!await send, "cancel outgoing task");
            await canceledAtB.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Check(!File.Exists(Path.Combine(recvB, "canceled.bin")), "canceled file not committed");
            cancelForTest = false;
        }

        breakForResume = true;
        var stopped = await engines.TA.SendAsync(new(big, "big.bin"), partialId, ct);
        await Task.WhenAll(engines.RA, engines.RB).WaitAsync(ct);
        await firstA.DisposeAsync();
        await firstB.DisposeAsync();
        Check(!stopped && !File.Exists(Path.Combine(recvB, "big.bin")), "interruption leaves only a partial file");

        breakForResume = false;
        attempt = Accept();
        await using var secondA = await Peer.ConnectAsync(deviceB, null, a, "Unit A", ct);
        await using var secondB = await attempt;
        Check(approvals == 1, "trusted reconnect does not require invitation");
        engines = Engines(secondA, secondB);
        Check(await engines.TA.SendAsync(new(big, "big.bin"), partialId, ct), "resume interrupted transfer");
        Check(await resumed.Task.WaitAsync(ct) >= Wire.Chunk, "receiver resumed at a nonzero offset");
        await using var left = File.OpenRead(big);
        await using var right = File.OpenRead(Path.Combine(recvB, "big.bin"));
        byte[] leftHash = await SHA256.HashDataAsync(left, ct), rightHash = await SHA256.HashDataAsync(right, ct);
        Check(leftHash.SequenceEqual(rightHash), "SHA-256 after resume");
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Y9hR0sAAAAASUVORK5CYII=");
        await secondA.SendAsync(new("clip-image", Guid.NewGuid()), png, ct);
        await secondB.SendAsync(new("clip-text", Guid.NewGuid()), "原生剪贴板"u8.ToArray(), ct);
        await secondA.SendAsync(new("note", Text: "flush"), ct: ct);
        await secondB.SendAsync(new("note", Text: "flush"), ct: ct);
        while (notesA.Count < 2 || notesB.Count < 2) await Task.Delay(3, ct);
        Check(notesB.TryDequeue(out var photo) && photo.Type == "clip-image" && photo.Text == Convert.ToHexString(png) &&
            notesA.TryDequeue(out var text) && text.Type == "clip-text" && text.Text == Convert.ToHexString("原生剪贴板"u8),
            "clipboard binary formats carried through TLS");
        secondB.Close();
        await Task.WhenAll(engines.RA, engines.RB).WaitAsync(ct);
    }
    finally { tcp.Stop(); }
}
finally { Directory.Delete(sandbox, true); }

static async Task TestUpdatesAsync(string sandbox, CancellationToken ct)
{
    string install = Path.Combine(sandbox, "Portable");
    static void Fixture(string folder, string version)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, PortableInstall.Executable), version);
        File.WriteAllText(Path.Combine(folder, PortableInstall.ManifestName),
            JsonSerializer.Serialize(new { product = "CampusLink.Windows", version, files = new[] { PortableInstall.Executable } }));
    }
    Fixture(install, "1.0.0");
    var userData = Path.Combine(sandbox, "received.txt");
    await File.WriteAllTextAsync(userData, "retain me", ct);
    var ws = new PortableWorkspace(install);
    ws.EnsureOwned(true);
    using var lease = ws.Lock();
    var revision = Guid.NewGuid();
    Fixture(Path.Combine(ws.Job(revision), "next"), "1.1.0");
    bool completed = await ws.SwitchAsync(revision, false, () => Task.FromResult(PortableInstall.Inspect(install).Version == "1.1.0"));
    Check(completed && ws.AvailableRollback() == new Version(1, 0, 0), "update keeps the immediately previous installation");
    revision = Guid.NewGuid();
    Fixture(Path.Combine(ws.Job(revision), "next"), "1.2.0");
    Check(!await ws.SwitchAsync(revision, false, () => Task.FromResult(false)) &&
        PortableInstall.Inspect(install).Version == "1.1.0" && ws.AvailableRollback() == new Version(1, 0, 0),
        "failed health check restores active install and existing backup");
    var next = Guid.NewGuid();
    Fixture(Path.Combine(ws.Job(next), "next"), "1.2.0");
    Check(await ws.SwitchAsync(next, false, () => Task.FromResult(true)) &&
        ws.AvailableRollback() == new Version(1, 1, 0) && !Directory.Exists(Path.Combine(ws.Job(next), "older")),
        "successful second update prunes older backup");
    var back = Guid.NewGuid();
    Directory.CreateDirectory(ws.Job(back));
    Check(await ws.SwitchAsync(back, true, () => Task.FromResult(true)) &&
        PortableInstall.Inspect(install).Version == "1.1.0" && ws.AvailableRollback() is null,
        "one-version rollback reuses same folder");
    var userFile = Path.Combine(install, "user.txt");
    File.WriteAllText(userFile, "do not touch");
    await Fail<IOException>(() => Task.FromResult(PortableInstall.Inspect(install)));
    Check(File.ReadAllText(userFile) == "do not touch" && File.ReadAllText(userData) == "retain me", "mixed installation refused without touching user files");
    var zip = Path.Combine(sandbox, "verified.zip");
    ZipFile.CreateFromDirectory(ws.Job(revision) + "/next", zip);
    await PortableInstall.ExtractAsync(zip, Path.Combine(sandbox, "extracted"), new Version(1, 2, 0), ct);
    var unsafeZip = Path.Combine(sandbox, "unsafe.zip");
    using (var archive = ZipFile.Open(unsafeZip, ZipArchiveMode.Create)) archive.CreateEntry("../outside.txt");
    await Fail<IOException>(() => PortableInstall.ExtractAsync(unsafeZip, Path.Combine(sandbox, "unsafe"), new Version(1, 2, 0), ct));
    Check(!File.Exists(Path.Combine(sandbox, "outside.txt")), "unsafe archive cannot write outside staging");
}

sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
    public override DateTimeOffset GetUtcNow() => Now;
}
