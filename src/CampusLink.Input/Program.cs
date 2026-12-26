using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;
using static CampusLink.App.TrustedInputProtocol;

namespace CampusLink.App;

// An on-demand, interactive-user task, never a service or a network listener.
// The caller can cancel or remove rights. Adding a key needs a local elevated
// confirmation; using a pinned key requires fresh signatures from its owner.
internal static class Program
{
    [STAThread]
    private static int Main()
    {
        try
        {
            if (DesktopInjector.CanControl || !string.Equals(Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\'),
                Folder,StringComparison.OrdinalIgnoreCase) || !File.Exists(Devices)) return 1;
            using var current=Process.GetCurrentProcess();
            using var pipe=new NamedPipeClientStream(".",Pipe(current.SessionId),PipeDirection.InOut,
                PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
            pipe.Connect(4000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out var pid) ||
                pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || owner.Value!=Sid) return 1;
            using var host=Process.GetProcessById(pid);
            if (host.SessionId!=current.SessionId || !host.ProcessName.Equals("CampusLink",StringComparison.OrdinalIgnoreCase)) return 1;
            byte mode=Read(pipe,1)[0];
            if (mode==3) { pipe.WriteByte(1); return 0; } // post-install readiness, no input
            string key=Convert.ToBase64String(Read(pipe,KeySize));
            using var verifier=OpenVerifier(key);
            if (mode==1 || mode==2) return ChangePermission(pipe,key,mode==1);
            if (mode!=0 || !File.ReadAllLines(Devices).Contains(key) || !DesktopInjector.IsInteractiveDesktop()) return 1;
            Guid session=new(Read(pipe,16)), grant=Guid.NewGuid();
            var screen=Screen.PrimaryScreen.Bounds;
            var target=new DesktopInjector(screen);
            byte[] ready=grant.ToByteArray();
            pipe.Write(ready,0,ready.Length);
            try
            {
                for (long sequence=1;!host.HasExited;sequence++)
                {
                    var packet=Read(pipe,PacketSize);
                    if (host.HasExited || !Verify(verifier,session,grant,sequence,packet,out var input) ||
                        Screen.PrimaryScreen.Bounds!=screen || DesktopInjector.IsSessionLocked()) return 1;
                    if (!DesktopInjector.IsInteractiveDesktop()) { target.Release(); continue; }
                    if (input.HasValue) target.ApplyDesktop(input.Value);
                }
            }
            finally { target.Release(); }
            return 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or AggregateException or UnauthorizedAccessException or
            SecurityException or ArgumentException or InvalidOperationException or CryptographicException or System.ComponentModel.Win32Exception)
        { return 1; }
    }

    private static int ChangePermission(NamedPipeClientStream pipe,string key,bool add)
    {
        var keys=File.ReadAllLines(Devices).ToList();
        if (add)
        {
            string name=Encoding.UTF8.GetString(Read(pipe,Read(pipe,1)[0]));
            name=new string(name.Where(c=>!char.IsControl(c) && char.GetUnicodeCategory(c)!=
                System.Globalization.UnicodeCategory.Format).Take(48).ToArray());
            if (keys.Count>=32 || !DesktopInjector.IsInteractiveDesktop()) return 1;
            if (!ConfirmDevice(name,key)) { pipe.WriteByte(0); return 0; }
            // Never commit a stale prompt after the requesting app has gone away.
            pipe.WriteByte(1);
            if (Read(pipe,1)[0]!=1) return 1;
            if (!keys.Contains(key)) keys.Add(key);
        }
        else keys.RemoveAll(k=>k==key);
        string stage=Devices+".new";
        File.WriteAllLines(stage,keys);
        ProtectOwner(stage);
        File.Replace(stage,Devices,null);
        pipe.WriteByte(1);
        return 0;
    }

    private static bool ConfirmDevice(string name,string key)
    {
        Application.EnableVisualStyles();
        using var dialog=new Form { Text="CampusLink · 信任新设备",StartPosition=FormStartPosition.CenterScreen,
            AutoScaleMode=AutoScaleMode.Dpi,FormBorderStyle=FormBorderStyle.FixedDialog,
            ClientSize=new System.Drawing.Size(460,196),MaximizeBox=false,MinimizeBox=false,TopMost=true };
        var cancel=new Button { Text="仅普通控制",DialogResult=DialogResult.Cancel };
        var allow=new Button { Text="允许管理员控制",DialogResult=DialogResult.Yes };
        var detail=new Label { Text=$"允许「{name}」以后通过远程桌面操作管理员应用、修改系统设置？\n\n设备公钥末尾：{key.Substring(key.Length-13)}",
            UseMnemonic=false };
        detail.SetBounds(20,20,420,118);
        cancel.SetBounds(206,144,104,32);
        allow.SetBounds(318,144,122,32);
        dialog.Controls.AddRange(new Control[]{cancel,allow,detail});
        dialog.AcceptButton=dialog.CancelButton=cancel;
        using var timeout=new Timer { Interval=50000 };
        timeout.Tick+=(_,_)=>dialog.Close();
        timeout.Start();
        return dialog.ShowDialog()==DialogResult.Yes && DesktopInjector.IsInteractiveDesktop();
    }

    private static byte[] Read(Stream stream,int size)
    {
        var result=new byte[size];
        int offset=0;
        while (offset<size)
        {
            var read=stream.ReadAsync(result,offset,size-offset);
            if (!read.Wait(5000) || read.Result==0) throw new IOException();
            offset+=read.Result;
        }
        return result;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out int pid);
}
