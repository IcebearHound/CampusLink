using System.Buffers.Text;
using System.IO.Compression;
using System.Text;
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
    if (args.Contains("--nearby-smoke"))
    {
        await NearbySmoke.RunAsync(sandbox,ct);
        return;
    }
    if (args.Contains("--offline-answer-smoke"))
    {
        await OfflineAnswerSmoke.RunAsync(ct);
        return;
    }
    if (args.Contains("--mesh-probe"))
    {
        await MeshSmoke.RunProbeAsync(sandbox,ct);
        return;
    }
    if (args.Contains("--browser-probe"))
    {
        await BrowserSmoke.RunProbeAsync(sandbox,args.Contains("--cloud"),args.Contains("--join"),ct);
        return;
    }
    KnownDeviceSmoke.Crypto();
    await KnownDeviceDialSmoke.RunAsync(ct);
    if (args is ["--wake-flow"]) return;
    if (args is ["--known-relay",var origin])
    {
        await KnownDeviceSmoke.RelayAsync(new Uri(origin),sandbox,ct);
        return;
    }
    DesktopSmoke.ValidateProtocol();
    await DesktopSmoke.CongestionAsync(ct);
    BrowserSmoke.ValidateClipboardBinding();
    if (args.Contains("--desktop-smoke"))
    {
        await DesktopSmoke.NativeAsync(sandbox,ct);
        await DesktopSmoke.RecoveryAsync(sandbox,ct);
        return;
    }
    await TestWorkspaceBrowsing(sandbox);
    await TestUpdatesAsync(sandbox, ct);
    await TestWorkspaceEntriesAsync(sandbox, ct);
    await BrowserSmoke.TestCodeRoutingAsync(ct);
    await BrowserSmoke.TestServiceHealthAsync(ct);
    await NearbySmoke.RunAsync(sandbox,ct);
    NetworkSmoke.Run();
    await NetworkSmoke.TestRepairAsync();
    if (OperatingSystem.IsWindows())
    {
        await KnownDeviceSmoke.LateCandidatesAsync(sandbox,ct);
        await BrowserSmoke.RunNativeAsync(sandbox,ct);
        await DesktopSmoke.NativeAsync(sandbox,ct);
        await DesktopSmoke.RecoveryAsync(sandbox,ct);
        if (System.Net.Sockets.Socket.OSSupportsIPv6) await OfflineAnswerSmoke.RunAsync(ct);
    }
    TestPairingInputs();
}
finally { Directory.Delete(sandbox, true); }

static async Task TestWorkspaceBrowsing(string sandbox)
{
    var workspace = new WorkspaceFiles(Path.Combine(sandbox, "browse"));
    Check(workspace.Browse("").Count == 0, "unpaired workspace opens to an empty directory");
    var part = workspace.NewPart();
    File.WriteAllText(part, "abc");
    var saved = workspace.Publish(part, "材料/初稿/说明.txt");
    File.WriteAllText(Path.Combine(workspace.Root, "记录.txt"), "ok");
    File.WriteAllText(workspace.NewPart(), "still receiving");
    Check(workspace.Browse("").SequenceEqual(new WorkspaceEntry[]
    {
        new("材料", "材料", null), new("记录.txt", "记录.txt", 2)
    }) && workspace.Browse("材料").Single() == new WorkspaceEntry("初稿", "材料/初稿", null),
        "browser lists immediate children, folders first, without incomplete payloads");
    Check(workspace.Browse("材料/初稿").Single() == new WorkspaceEntry("说明.txt", "材料/初稿/说明.txt", 3) &&
        workspace.BrowseFile("材料/初稿/说明.txt") == new Source(saved, "材料/初稿/说明.txt"),
        "browser actions retain the saved path and the relative directory");
    File.Move(saved, Path.Combine(Path.GetDirectoryName(saved)!, "终稿.txt"));
    await Fail<FileNotFoundException>(() => Task.FromResult(workspace.BrowseFile("材料/初稿/说明.txt")));
    Check(workspace.Browse("材料/初稿").Single().Name == "终稿.txt", "a fresh browse sees Explorer renames");
    await Fail<IOException>(() => Task.FromResult(workspace.Browse("../")));
    await Fail<IOException>(() => Task.FromResult(workspace.BrowseFile("../received.txt")));
}

static async Task TestWorkspaceEntriesAsync(string sandbox, CancellationToken ct)
{
    var workspace = new WorkspaceFiles(Path.Combine(sandbox, "shared-widget"));
    workspace.Open();
    var external = Path.Combine(sandbox, "本机添加.txt");
    await File.WriteAllTextAsync(external, "local", ct);
    await workspace.ImportAsync([external]);
    var part = workspace.NewPart();
    await File.WriteAllTextAsync(part, "in progress", ct);
    Check(workspace.Browse("").Single() is { Name: "本机添加.txt", Size: 5 } &&
        File.Exists(external), "widget lists local copies without moving originals or showing incomplete transfers");

    workspace.Publish(part, "对端文档/收到.txt");
    var entries = workspace.Browse("");
    Check(entries.Count == 2 && entries.Any(x => x is { Name: "对端文档", Size: null }) &&
        File.Exists(Path.Combine(workspace.Root, "对端文档", "收到.txt")), "widget lists a received folder without flattening its files");
    var selected=entries.Single(e=>e.Size is not null);
    await Fail<IOException>(()=>Task.FromResult(workspace.MoveToRemoved(selected with { Size=40 })));
    await Fail<IOException>(()=>Task.FromResult(workspace.MoveToRemoved(selected with { Relative="对端文档" })));
    Check(workspace.Browse("").Count==2,"a stale selection cannot remove a directory or a differently sized replacement");
    var removedFile = workspace.MoveToRemoved(selected);
    var removedFolder = workspace.MoveToRemoved(entries.Single(e=>e.Size is null));
    Check(workspace.Browse("").Count == 0 && File.ReadAllText(removedFile) == "local" &&
        await File.ReadAllTextAsync(Path.Combine(removedFolder, "收到.txt"), ct) == "in progress" &&
        File.ReadAllText(external) == "local", "removing shared items preserves recoverable files, folders and originals");
    await workspace.ImportAsync([external]);
    var second = workspace.MoveToRemoved("本机添加.txt");
    Check(removedFile != second && File.Exists(removedFile) && File.Exists(second),
        "removing a same-named item again preserves both recoverable copies");
    await Fail<IOException>(() => Task.FromResult(workspace.MoveToRemoved("../" + Path.GetFileName(external))));
}

static void TestPairingInputs()
{
    var url=WebInvitationLink.Workspace+"#code=0123ABCD";
    var offer=new BrowserInvitation(1,"offer",Guid.NewGuid(),"测试设备",
        DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),"v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n");
    var reply=(offer with { Type="answer" }).Link();
    Check(PairingTarget.Parse(" o123-abcd ") is { Kind:PairingTargetKind.Code, Code:"0123ABCD" } &&
        PairingTarget.Parse($"发给你：[配对]({url})") is { Link.Fragment:"#code=0123ABCD" } &&
        PairingTarget.Parse(WebInvitationLink.Workspace+"#room=0123ABCD") is { Link.Fragment:"#room=0123ABCD" } &&
        BrowserInvitation.Parse(PairingTarget.Parse(reply).Link!)==(offer with { Type="answer" }),
        "one WebRTC pairing field accepts short codes, chat links and offline replies");
    var compatible=offer.Link(compatible:true);
    Check(offer.Link().Contains("#invite=z1.",StringComparison.Ordinal) && offer.Link().Length < compatible.Length &&
        BrowserInvitation.Parse(PairingTarget.Parse(compatible).Link!)==offer &&
        BrowserInvitation.Parse(PairingTarget.Parse($"邀请：[{offer.Link()}]。").Link!)==offer,
        "compact invitations are shorter and legacy-style invitations are still readable");
    foreach(string input in new[] {
        "CL1|fixture", "campuslink://pair/fixture", "https://example.test/pair/#fixture",
        "https://icebearhound.github.io.evil.example/CampusLink/#code=0123ABCD",
        url+" "+reply, url+"&next=1", new string(' ',46000)+url })
    {
        try { _=PairingTarget.Parse(input); throw new InvalidOperationException("Invalid pairing input accepted."); }
        catch(FormatException) { }
    }
    Console.WriteLine("PASS retired formats, other origins, and ambiguous pairing input rejected");
    var expired=(offer with { Expires=DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds() }).Link();
    try { _=BrowserInvitation.Parse(PairingTarget.Parse(expired).Link!); throw new InvalidOperationException("Expired invite accepted."); }
    catch(FormatException) { }
    Console.WriteLine("PASS expired offline invitation rejected before connection");
    var json=Uri.UnescapeDataString(new Uri(compatible).Fragment[8..]);
    using var oversize=new MemoryStream();
    using(var zip=new ZLibStream(oversize,CompressionLevel.Fastest,true))
        zip.Write(Encoding.UTF8.GetBytes(new string(' ',48000) + json));
    var expanded=new Uri(WebInvitationLink.Workspace+"#invite=z1."+Base64Url.EncodeToString(oversize.ToArray()));
    try { _=BrowserInvitation.Parse(expanded); throw new InvalidOperationException("Oversize invitation accepted."); }
    catch(FormatException) { }
    Console.WriteLine("PASS compact invitation decompression is bounded");
}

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
