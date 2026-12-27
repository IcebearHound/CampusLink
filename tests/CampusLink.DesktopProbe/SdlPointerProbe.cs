using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using CampusLink.App;

// Exercise V+'s actual SDL2 -> SDL3 path, not just the managed guard's geometry.
// The CI step validates the pinned client archive before this process runs.
internal static class SdlPointerProbe
{
    private const string Center="SDL_MOUSE_RELATIVE_MODE_CENTER";

    internal static int Run()
    {
        if (Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")
            throw new InvalidOperationException("The native capture probe requires a disposable Windows runner.");
        var command=MoonlightStream.ManagedCommand("Moonlight.exe","[::1]",new(new(1920,1080),60),60,12000);
        Environment.SetEnvironmentVariable(Center,command.Environment[Center]);
        using var zip=ZipFile.OpenRead(Path.Combine("artifacts","stream-components",BundledStreaming.Client.Archive));
        foreach (string library in new[] { "SDL3.dll","SDL2.dll" })
        {
            var path=Path.Combine(AppContext.BaseDirectory,library);
            zip.GetEntry(library)!.ExtractToFile(path,overwrite:true);
            NativeLibrary.Load(path);
        }
        var desktop=SystemInformation.VirtualScreen;
        var cursor=Cursor.Position;
        SDL_SetMainReady();
        if (SDL_Init(0x20)!=0) throw new IOException("SDL video init failed.");
        var window=SDL_CreateWindow("CampusLink SDL pointer probe",80,80,480,320,4);
        try
        {
            if (window==0) throw new IOException("SDL window creation failed.");
            SDL_RaiseWindow(window);
            Wait(()=>SDL_GetKeyboardFocus()==window,"SDL did not receive focus");
            SetRelative(true);
            Wait(()=>Cursor.Clip.Width>3 && Cursor.Clip.Height>1 && Cursor.Clip!=desktop,
                "Managed relative input should confine to the window, not its center");
            var managed=Cursor.Clip;
            SetRelative(false);
            Wait(()=>Cursor.Clip==desktop,"Returning to desktop left the cursor confined");

            // Positive control: the default SDL setting must produce a center lock.
            if (SDL_SetHintWithPriority(Center,"1",2)==0) throw new IOException("Cannot restore SDL default.");
            SetRelative(true);
            Wait(()=>Cursor.Clip.Width<=3 && Cursor.Clip.Height==1,"Expected the native center lock");
            var pinned=Cursor.Clip;
            SDL_MinimizeWindow(window);
            Wait(()=>SDL_GetKeyboardFocus()!=window && Cursor.Clip==desktop,"Minimize left a native grab");
            Console.WriteLine($"PASS bundled SDL relative input: default {pinned}, managed {managed}; desktop and minimize free");
            return 0;
        }
        finally
        {
            if (window!=0) SDL_DestroyWindow(window);
            SDL_Quit();
            Cursor.Clip=System.Drawing.Rectangle.Empty;
            Cursor.Position=cursor;
        }
    }

    private static void SetRelative(bool active)
    {
        if (SDL_SetRelativeMouseMode(active ? 1 : 0)!=0 || (SDL_GetRelativeMouseMode()!=0)!=active)
            throw new IOException($"SDL did not confirm relative mode {active}.");
    }

    private static void Wait(Func<bool> ready,string message)
    {
        var timer=Stopwatch.StartNew();
        do
        {
            SDL_PumpEvents();
            if (ready()) return;
            Thread.Sleep(15);
        } while (timer.Elapsed<TimeSpan.FromSeconds(2));
        throw new IOException($"{message}: {Cursor.Clip}");
    }

    [DllImport("SDL2.dll")] private static extern void SDL_SetMainReady();
    [DllImport("SDL2.dll")] private static extern int SDL_Init(uint flags);
    [DllImport("SDL2.dll")] private static extern nint SDL_CreateWindow(string title,int x,int y,int w,int h,uint flags);
    [DllImport("SDL2.dll")] private static extern void SDL_RaiseWindow(nint window);
    [DllImport("SDL2.dll")] private static extern void SDL_MinimizeWindow(nint window);
    [DllImport("SDL2.dll")] private static extern nint SDL_GetKeyboardFocus();
    [DllImport("SDL2.dll")] private static extern void SDL_PumpEvents();
    [DllImport("SDL2.dll")] private static extern int SDL_SetRelativeMouseMode(int enabled);
    [DllImport("SDL2.dll")] private static extern int SDL_GetRelativeMouseMode();
    [DllImport("SDL2.dll")] private static extern int SDL_SetHintWithPriority(string name,string value,int priority);
    [DllImport("SDL2.dll")] private static extern void SDL_DestroyWindow(nint window);
    [DllImport("SDL2.dll")] private static extern void SDL_Quit();
}
