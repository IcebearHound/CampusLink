using System.Runtime.InteropServices;

namespace CampusLink.App;

// 0.7.0 used a session-local DOS alias. Remove only an exact alias to this profile's workspace.
internal static class RetiredWorkspaceDrive
{
    public static void Remove(string root)
    {
        const uint removeExactRawTarget = 1 | 2 | 4;
        var target = @"\??\" + root;
        var buffer = new char[32768];
        for (char c = 'D'; c <= 'Z'; c++)
        {
            var name = c + ":";
            if (QueryDosDevice(name,buffer,(uint)buffer.Length) == 0) continue;
            int end = Array.IndexOf(buffer,'\0');
            if (end > 0 && buffer.AsSpan(0,end).Equals(target,StringComparison.OrdinalIgnoreCase) &&
                DefineDosDevice(removeExactRawTarget,name,target))
                SHChangeNotify(0x80,0x0005,name + "\\",0); // SHCNE_DRIVEREMOVED, SHCNF_PATHW
        }
    }

    [DllImport("kernel32.dll",CharSet = CharSet.Unicode,SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DefineDosDevice(uint flags, string name, string target);

    [DllImport("kernel32.dll",CharSet = CharSet.Unicode,SetLastError = true)]
    private static extern uint QueryDosDevice(string name, [Out] char[] target, uint length);

    [DllImport("shell32.dll",CharSet = CharSet.Unicode,ExactSpelling = true)]
    private static extern void SHChangeNotify(int change, uint flags, string path, nint unused);
}
