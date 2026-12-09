using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Automation;
using Microsoft.Win32;

namespace CampusLink.App;

internal sealed record MoonlightPreferences(string Address="",string? ClientPath=null,
    MoonlightQuality Quality=MoonlightQuality.Stable,bool Statistics=true);

internal sealed class MoonlightWindow
{
    internal PopupWindow Window { get; }
    private readonly string preferencesFile;
    private readonly CancellationTokenSource lifetime=new();
    private readonly StackPanel form=new();
    private readonly TextBox address=new() { MaxLength=261 };
    private readonly ComboBox quality=new()
    {
        SelectedIndex=0,
        ItemsSource=new[] { "稳连 · 1080p / 60 FPS / 15 Mbps","清晰 · 1440p / 60 FPS / 30 Mbps",
            "高刷 · 1440p / 120 FPS / 50 Mbps","自定义 · 使用 Moonlight 的画质设置" }
    };
    private readonly CheckBox statistics=new() { Content="显示串流统计",Margin=new(0,9,0,0) };
    private readonly TextBlock client,feedback;
    private string? clientPath;
    private bool canSave=true;

    internal MoonlightWindow(Window? owner,string profileRoot)
    {
        preferencesFile=Path.Combine(profileRoot,"moonlight.json");
        var body=new StackPanel { Margin=new(22,8,22,20) };
        Window=new PopupWindow("IPv6 串流 · Moonlight",525,owner)
        {
            MaxHeight=Math.Max(410,SystemParameters.WorkArea.Height-35),
            Content=new ScrollViewer { Content=body,VerticalScrollBarVisibility=ScrollBarVisibility.Auto }
        };
        body.Children.Add(Label("用 Moonlight 操作 Sunshine 主机的桌面。首次使用须在主机上确认 PIN，与 CampusLink 配对无关。",true));
        form.Margin=new(0,6,0,0);
        body.Children.Add(form);
        Field("Sunshine 主机",address);
        var example=Label("IPv6 地址或有 AAAA 记录的域名",true);
        example.Margin=new(0,4,0,6);
        form.Children.Add(example);
        Field("串流画质",quality);
        form.Children.Add(statistics);

        var setup=new WrapPanel { Margin=new(0,15,0,0) };
        form.Children.Add(setup);
        client=Label("",true);
        client.VerticalAlignment=VerticalAlignment.Center;
        client.Margin=new(0,0,7,4);
        setup.Children.Add(client);
        Add(setup,"选择程序…",()=>ChooseClient(), "Quiet");
        Add(setup,"安装与配对指南",OpenGuide,"Quiet");

        feedback=Label("",true);
        feedback.Margin=new(0,7,0,0);
        AutomationProperties.SetLiveSetting(feedback,AutomationLiveSetting.Polite);
        body.Children.Add(feedback);
        var actions=new WrapPanel { Margin=new(0,11,0,0) };
        form.Children.Add(actions);
        var start=Add(actions,"开始串流",async ()=>await LaunchAsync(false),"Primary");
        Add(actions,"首次配对",async ()=>await LaunchAsync(true));
        start.IsDefault=true;

        var settings=LoadPreferences();
        address.Text=settings.Address;
        clientPath=settings.ClientPath;
        quality.SelectedIndex=Enum.IsDefined(settings.Quality) ? (int)settings.Quality : 0;
        statistics.IsChecked=settings.Statistics;
        UpdateClient();
        address.TextChanged+=(_,_)=>feedback.Text="";
        Window.Loaded+=(_,_)=> { if (address.Text.Length==0) address.Focus(); else start.Focus(); };
        Window.Closed+=(_,_)=> { lifetime.Cancel(); lifetime.Dispose(); };
    }

    private MoonlightPreferences LoadPreferences()
    {
        try
        {
            return File.Exists(preferencesFile)
                ? JsonSerializer.Deserialize<MoonlightPreferences>(File.ReadAllBytes(preferencesFile)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            canSave=false;
            feedback.Text="无法读取上次的串流设置。本次可继续使用，原设置不会被覆盖。";
            return new();
        }
    }

    private bool SavePreferences(string input,MoonlightQuality preset,bool overlay)
    {
        if (!canSave) return false;
        try
        {
            string stage=preferencesFile+".tmp";
            File.WriteAllBytes(stage,JsonSerializer.SerializeToUtf8Bytes(new MoonlightPreferences(input,clientPath,preset,overlay)));
            File.Move(stage,preferencesFile,true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return false; }
    }

    private string? ClientPath() => clientPath is null ? MoonlightStream.FindInstalled() :
        Path.IsPathFullyQualified(clientPath) &&
        string.Equals(Path.GetFileName(clientPath),"Moonlight.exe",StringComparison.OrdinalIgnoreCase) &&
        File.Exists(clientPath) ? clientPath : null;

    private void UpdateClient() => client.Text=ClientPath() is null ? "未找到 Moonlight" : "已找到 Moonlight";

    private void ChooseClient()
    {
        var picker=new OpenFileDialog { Title="选择 Moonlight 6.2 或更新版",Filter="Moonlight (Moonlight.exe)|Moonlight.exe" };
        if (picker.ShowDialog(Window)!=true) return;
        clientPath=picker.FileName;
        UpdateClient();
        feedback.Text="";
    }

    private async Task LaunchAsync(bool pair)
    {
        string input=address.Text.Trim();
        if (!SunshineTarget.TryParse(input,out var target))
        {
            feedback.Text="请输入可路由的 IPv6 地址或有 AAAA 记录的域名。指定端口时，IPv6 地址要加方括号。";
            address.Focus();
            return;
        }
        string? path=ClientPath();
        if (path is null)
        {
            UpdateClient();
            feedback.Text="请安装 Moonlight PC 6.2 或更新版，或选择便携版的 Moonlight.exe。";
            return;
        }
        var preset=(MoonlightQuality)quality.SelectedIndex;
        bool overlay=statistics.IsChecked==true;
        var closing=lifetime.Token;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(closing);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        form.IsEnabled=false;
        feedback.Text="正在检查 Sunshine 的 IPv6 控制端口…";
        try
        {
            IPAddress? ip=await target.ResolveAsync(timeout.Token);
            if (ip is null)
            {
                feedback.Text="域名没有可用的 AAAA 记录。请检查 DDNS，或直接填写主机的 IPv6 地址。";
                return;
            }
            await target.CheckControlPortAsync(ip,timeout.Token);
            if (closing.IsCancellationRequested) return;
            using var launched=Process.Start(MoonlightStream.Command(path,target.MoonlightAddress(ip),pair,preset,overlay));
            string result=pair ? "请在 Sunshine 管理页输入 Moonlight 显示的 PIN；成功后回来开始串流。" :
                "已打开 Moonlight。连接进度、画质统计和错误将显示在 Moonlight 中。";
            feedback.Text=SavePreferences(input,preset,overlay) ? result : result+" 本次设置未保存。";
        }
        catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            feedback.Text=$"无法通过 IPv6 连到 Sunshine（TCP {target.Port}）。请检查主机是否在线、IPv6 是否更新，以及主机和路由器的入站规则。";
        }
        catch (Win32Exception)
        { feedback.Text="无法启动 Moonlight。请确认程序可运行，或重新选择 Moonlight.exe。"; }
        finally { if (!closing.IsCancellationRequested) form.IsEnabled=true; }
    }

    private void OpenGuide()
    {
        try
        {
            using var browser=Process.Start(new ProcessStartInfo(
                "https://github.com/moonlight-stream/moonlight-docs/wiki/Setup-Guide") { UseShellExecute=true });
        }
        catch (Win32Exception) { feedback.Text="无法打开默认浏览器。请在浏览器中搜索 Moonlight Setup Guide。"; }
    }

    private void Field(string title,Control control)
    {
        form.Children.Add(Label(title));
        AutomationProperties.SetName(control,title);
        control.Margin=new(0,4,0,0);
        form.Children.Add(control);
    }

    private static TextBlock Label(string text,bool secondary=false)
    {
        var label=new TextBlock { Text=text,TextWrapping=TextWrapping.Wrap };
        if (secondary) label.SetResourceReference(FrameworkElement.StyleProperty,"Low");
        return label;
    }

    private static Button Add(Panel panel,string text,Action run,string? style=null)
    {
        var button=new Button { Content=text,Margin=new(0,0,6,4) };
        if (style is not null) button.SetResourceReference(FrameworkElement.StyleProperty,style);
        button.Click+=(_,_)=>run();
        panel.Children.Add(button);
        return button;
    }
}
