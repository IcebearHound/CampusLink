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
    TestPairingInputs();
}
finally { Directory.Delete(sandbox, true); }

static void TestPairingInputs()
{
    var url=WebInvitationLink.Workspace+"#code=0123ABCD";
    var offer=new BrowserInvitation(1,"offer",Guid.NewGuid(),"测试设备",
        DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),"v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\n");
    var reply=(offer with { Type="answer" }).Link();
    Check(PairingTarget.Parse(" o123-abcd ") is { Kind:PairingTargetKind.Code, Code:"0123ABCD" } &&
        PairingTarget.Parse($"发给你：[配对]({url})") is { Link.Fragment:"#code=0123ABCD" } &&
        BrowserInvitation.Parse(PairingTarget.Parse(reply).Link!)==(offer with { Type="answer" }),
        "one WebRTC pairing field accepts short codes, chat links and offline replies");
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
