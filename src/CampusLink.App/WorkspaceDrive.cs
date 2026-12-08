using System.Runtime.InteropServices;

namespace CampusLink.App;

/// <summary>A session-local Windows drive alias; never formats or changes a physical disk.</summary>
internal sealed class WorkspaceDrive(string root) : IDisposable
{
    private const uint Raw = 1, Remove = 2, Exact = 4;
    private string Target => @"\??\" + root;
    public string? Letter { get; private set; }
    public string PathForExplorer => Letter is { } letter ? letter + "\\" : root;

    public void Mount()
    {
        if (Letter is not null) return;
        // Prefer W (workspace). Recover our exact alias after an unclean shutdown.
        var order = "WZYXVUTSRQPONMLKJIHGFED";
        var mounted = GetLogicalDrives();
        string? free = null;
        foreach (var c in order)
        {
            var name = c + ":";
            var buffer = new char[32768];
            if (QueryDosDevice(name, buffer, (uint)buffer.Length) != 0)
            {
                int end = Array.IndexOf(buffer, '\0');
                if (end > 0 && string.Equals(new string(buffer, 0, end), Target, StringComparison.OrdinalIgnoreCase))
                { Letter = name; break; }
            }
            else if (free is null && Marshal.GetLastWin32Error() == 2 && (mounted & (1u << (c - 'A'))) == 0)
                free = name;
        }
        if (Letter is null && free is not null && DefineDosDevice(Raw, free, Target)) Letter = free;
        if (Letter is { } drive) Notify(0x100, drive + "\\"); // SHCNE_DRIVEADD
    }

    public string Translate(string path) => Letter is { } name &&
        path.StartsWith(name + "\\", StringComparison.OrdinalIgnoreCase) ? Path.Combine(root, path[3..]) : path;

    public void Dispose()
    {
        if (Letter is not { } letter) return;
        if (DefineDosDevice(Raw | Remove | Exact, letter, Target)) Notify(0x80, letter + "\\"); // SHCNE_DRIVEREMOVED
        Letter = null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DefineDosDevice(uint flags, string name, string target);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDevice(string name, [Out] char[] target, uint length);

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHChangeNotify")]
    private static extern void Notify(int change, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string path, nint unused);

    private static void Notify(int change, string path) => Notify(change, 0x0005, path, 0); // SHCNF_PATHW
}
