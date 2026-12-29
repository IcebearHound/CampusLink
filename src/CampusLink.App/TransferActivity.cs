using System.Windows.Automation;
using System.Windows.Threading;
using CampusLink.UI;

namespace CampusLink.App;

/// <summary>One local session feed. A completed item keeps its actions, but only the displayed page owns WPF rows.</summary>
internal sealed class TransferActivity : Border
{
    private const int PageSize=24;
    private readonly List<Item> items=[];
    internal readonly HashSet<Item> Live=[];
    private readonly List<Item> visible=[];
    private readonly StackPanel list=new();
    private readonly TextBlock summary=Text("","Soft");
    private readonly SearchField search=new("搜索传输","搜索文件或设备 · Ctrl+F");
    private readonly ComboBox state=Picker("传输状态","全部状态","待确认","进行中","需处理","已完成","取消或拒绝");
    private readonly ComboBox direction=Picker("传输方向","全部方向","发送","接收");
    private readonly Button clear,waiting,more;
    private readonly DockPanel filters=new() { Margin=new(0,6,0,6) };
    private readonly Border empty=new() { Margin=new(0,10,0,0) };
    private readonly TextBlock emptyTitle=Text("","Ink",true);
    private readonly TextBlock emptyHint=Text("","Soft");
    private readonly Button reset;
    private readonly int[] counts=new int[6];
    private int limit=PageSize;
    private bool scheduled;
    internal event Action<int,int,int>? ActiveChanged;
    internal event Action<IReadOnlySet<Item>>? RecordsCleared;

    internal TransferActivity()
    {
        SetResourceReference(StyleProperty,"Card");
        var content=new StackPanel();
        Child=content;
        var heading=new DockPanel();
        content.Children.Add(heading);
        var actions=new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(actions,Dock.Right);
        heading.Children.Add(actions);
        heading.Children.Add(MainWindow.CardHeading("传输活动","history"));
        waiting=Button("查看待确认","bell",ShowWaiting);
        waiting.SetResourceReference(StyleProperty,"Primary");
        actions.Children.Add(waiting);
        clear=Button("清除已完成","trash",ClearFinished);
        clear.SetResourceReference(StyleProperty,"Quiet");
        clear.ToolTip="仅移除本次运行中已完成的传输记录，不删除文件。";
        actions.Children.Add(clear);
        summary.Margin=new(0,2,0,6);
        AutomationProperties.SetLiveSetting(summary,AutomationLiveSetting.Polite);
        content.Children.Add(summary);

        DockPanel.SetDock(state,Dock.Right);
        DockPanel.SetDock(direction,Dock.Right);
        filters.Children.Add(state);
        filters.Children.Add(direction);
        filters.Children.Add(search);
        content.Children.Add(filters);
        state.SelectionChanged+=(_,_)=>FilterChanged();
        direction.SelectionChanged+=(_,_)=>FilterChanged();
        search.Changed+=FilterChanged;

        empty.SetResourceReference(StyleProperty,"WorkspaceState");
        var placeholder=new DockPanel { Margin=new(5) };
        empty.Child=placeholder;
        reset=Button("重置筛选","rollback",()=>{ search.Clear(); state.SelectedIndex=direction.SelectedIndex=0; });
        DockPanel.SetDock(reset,Dock.Right);
        placeholder.Children.Add(reset);
        var icon=new Glyph { Kind="transfer",Width=21,Height=21,Margin=new(0,0,12,0) };
        icon.SetResourceReference(Control.ForegroundProperty,"Accent");
        placeholder.Children.Add(icon);
        emptyHint.Margin=new(0,4,0,0);
        placeholder.Children.Add(new StackPanel { Children={emptyTitle,emptyHint} });
        content.Children.Add(empty);
        content.Children.Add(list);
        more=Button("显示更多传输","chevron",()=>{ limit+=PageSize; Render(); });
        more.HorizontalAlignment=HorizontalAlignment.Center;
        more.Margin=new(0,8,0,0);
        content.Children.Add(more);
        IsVisibleChanged+=(_,_)=>Render();
    }

    internal void FocusSearch()
    {
        if (filters.IsVisible) search.FocusSearch();
        else empty.BringIntoView();
    }

    internal Item Add(string name,string device,bool sending)
    {
        var item=new Item(this,name,device,sending);
        items.Add(item);
        return item;
    }

    internal void Remove(Item item)
    {
        if (!items.Remove(item)) return;
        Live.Remove(item);
        counts[item.Bucket]--;
        Schedule();
    }

    private void DeleteRecord(Item item)
    {
        var stage=item.Stage;
        if (!item.Deletable || !PopupWindow.Confirm(Window.GetWindow(this),"删除这条传输记录？",
            $"删除「{item.Name}」的记录，不删除文件。删除后不能从这条记录重试。"+item.ForgetNote,"删除记录","trash")) return;
        if (item.Stage!=stage || !item.Deletable || !items.Contains(item)) return;
        item.Forget?.Invoke();
        Remove(item);
        RecordsCleared?.Invoke(new HashSet<Item>{item});
    }

    private void ClearFinished()
    {
        var finished=items.Where(i=>i.Bucket==4).ToArray();
        if (finished.Length==0 || !PopupWindow.Confirm(Window.GetWindow(this),"清除已完成记录？",
            $"清除本次运行中全部 {finished.Length} 条已完成记录，包括筛选外的记录。文件和未完成的传输会保留。","清除记录","trash")) return;
        var selected=finished.Where(i=>i.Bucket==4).ToHashSet();
        counts[4]-=items.RemoveAll(selected.Contains);
        RecordsCleared?.Invoke(selected);
        Schedule();
    }

    internal void ShowWaiting()
    {
        search.Clear();
        direction.SelectedIndex=0;
        state.SelectedIndex=1;
        BringIntoView();
    }

    internal void FocusCurrent()
    {
        search.Clear();
        direction.SelectedIndex=0;
        state.SelectedIndex=counts[1]>0 ? 1 : counts[2]>0 ? 2 : counts[3]>0 ? 3 : 0;
    }

    private void FilterChanged()
    {
        limit=PageSize;
        Render();
    }

    private void Schedule()
    {
        if (scheduled) return;
        scheduled=true;
        _=Dispatcher.BeginInvoke(DispatcherPriority.Background,()=>
        {
            scheduled=false;
            ActiveChanged?.Invoke(counts[1],counts[2],counts[3]);
            if (IsVisible) Render();
        });
    }

    private void Render()
    {
        if (!IsVisible)
        {
            foreach (var old in visible) old.View=null;
            visible.Clear();
            list.Children.Clear();
            return;
        }

        bool any=items.Count>0;
        if (!any && (state.SelectedIndex!=0 || direction.SelectedIndex!=0 || search.Query.Length!=0))
        {
            state.SelectedIndex=direction.SelectedIndex=0;
            search.Clear();
        }
        filters.Visibility=summary.Visibility=any ? Visibility.Visible : Visibility.Collapsed;
        clear.Visibility=counts[4]>0 ? Visibility.Visible : Visibility.Collapsed;
        waiting.Visibility=counts[1]>0 ? Visibility.Visible : Visibility.Collapsed;
        waiting.Content=$"{counts[1]} 项待确认";
        string query=search.Query;
        var matches=items.AsEnumerable().Reverse()
            .Where(i=>(state.SelectedIndex==0 || state.SelectedIndex==i.Bucket) &&
                (direction.SelectedIndex==0 || direction.SelectedIndex==(i.Sending ? 1 : 2)) &&
                (query.Length==0 || i.Name.Contains(query,StringComparison.CurrentCultureIgnoreCase)
                || i.Device.Contains(query,StringComparison.CurrentCultureIgnoreCase)
                || i.Note.Contains(query,StringComparison.CurrentCultureIgnoreCase)))
            // A paused/canceled head must stay reachable even with thousands of
            // pending files whose start depends on it.
            .OrderBy(i=>i.Stage=="queued" ? 3.5 : i.Forget is not null ? 3 : i.Bucket).ToArray();
        string result=matches.Length==items.Count ? $"共 {items.Count} 项" : $"匹配 {matches.Length} / {items.Count} 项";
        var parts=new List<string>{result};
        if (counts[2]>0) parts.Add($"{counts[2]} 项进行中");
        if (counts[3]>0) parts.Add($"{counts[3]} 项需处理");
        if (counts[4]>0) parts.Add($"{counts[4]} 项已完成");
        summary.Text=string.Join("   ·   ",parts);
        empty.Visibility=matches.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        reset.Visibility=any ? Visibility.Visible : Visibility.Collapsed;
        emptyTitle.Text=any ? "没有匹配的传输" : "还没有传输";
        emptyHint.Text=any ? "换个关键词或清除筛选条件。" : "连接设备后，发送和接收的进度、结果会显示在这里。";
        more.Visibility=matches.Length>limit ? Visibility.Visible : Visibility.Collapsed;
        more.Content=$"显示更多 · 还有 {Math.Max(0,matches.Length-limit)} 项";

        // Keep surviving controls (and keyboard focus) when another transfer changes state.
        var page=matches.Take(limit).ToArray();
        if (visible.SequenceEqual(page)) return;
        var keep=page.ToHashSet();
        for (int i=visible.Count-1;i>=0;i--)
        {
            if (keep.Contains(visible[i])) continue;
            visible[i].View=null;
            visible.RemoveAt(i);
            list.Children.RemoveAt(i);
        }
        for (int i=0;i<page.Length;i++)
        {
            var item=page[i];
            if (i<visible.Count && visible[i]==item) continue;
            if (visible.Remove(item)) list.Children.Remove(item.View!);
            item.View??=new Row(item);
            visible.Insert(i,item);
            list.Children.Insert(i,item.View);
        }
    }

    private static ComboBox Picker(string name,params string[] labels)
    {
        var picker=new ComboBox { ItemsSource=labels,SelectedIndex=0,Width=110,Margin=new(8,0,0,0) };
        AutomationProperties.SetName(picker,name);
        return picker;
    }

    private static Button Button(string title,string icon,Action click)
    {
        var button=new Button { Content=title,Padding=new(9,6,9,6),Margin=new(5,0,0,0) };
        Glyph.SetIcon(button,icon);
        AutomationProperties.SetName(button,title);
        button.Click+=(_,_)=>click();
        return button;
    }

    private static TextBlock Text(string text,string color,bool bold=false)
    {
        var label=new TextBlock { Text=text,FontSize=13,TextWrapping=TextWrapping.Wrap,FontWeight=bold ? FontWeights.SemiBold : FontWeights.Normal };
        label.SetResourceReference(TextBlock.ForegroundProperty,color);
        return label;
    }

    internal sealed class Item(TransferActivity owner,string name,string device,bool sending)
    {
        internal readonly string Name=name, Device=device;
        internal readonly bool Sending=sending;
        internal readonly DateTime At=DateTime.Now;
        internal string Stage="",Note="";
        internal int Bucket,Queued;
        internal long? Size,Bytes;
        internal Guid Peer;
        internal Action? Cancel,Forget;
        internal string ForgetNote="";
        internal bool Deletable => Bucket is 4 or 5 || Stage=="failed";
        internal void Delete() => owner.DeleteRecord(this);
        internal event Action? ProgressChanged;
        private long lastPaint,start,initial;
        internal string Rate
        {
            get
            {
                long elapsed=Environment.TickCount64-start;
                if (Stage is not ("sending" or "receiving") || elapsed<400 || Bytes is not long count || count<=initial) return "";
                double speed=(count-initial)*1000d/elapsed;
                var remaining=elapsed>=1500 && Size is long total && total>count
                    ? "  ·  还需约 "+Duration((total-count)/speed) : "";
                return "  ·  "+FileSize.Format(speed)+"/s"+remaining;
            }
        }
        internal static string Duration(double seconds) => Math.Ceiling(seconds) switch
        {
            < 60 => $"{Math.Ceiling(seconds):0} 秒",
            < 3600 => $"{Math.Ceiling(seconds/60):0} 分钟",
            < 86400 => $"{seconds/3600:0.#} 小时",
            _ => $"{seconds/86400:0.#} 天"
        };
        internal string Percent => Bytes is long count && Size is >0 ? $" {Math.Floor(100d*count/Size.Value):0}%" : "";
        internal string Amount => Size is long total ?
            (Bytes is long count ? FileSize.Format(count)+" / " : "")+FileSize.Format(total) : "";
        internal Row? View;
        internal Action<Panel>? BuildActions;
        private object? actionState;

        internal void Update(string stage,string note="",long? size=null,long? bytes=null,int queued=0)
        {
            int next=stage switch
            {
                "waiting"=>1,
                "queued" or "packing" or "preparing" or "sending" or "receiving" or "checking" or "offered"=>2,
                "paused" or "interrupted" or "failed"=>3,
                "done"=>4,
                _=>5
            };
            bool changed=Stage!=stage || Note!=note;
            if (Stage!=stage)
            {
                start=Environment.TickCount64;
                initial=bytes ?? 0;
                if (next==2 && stage!="queued") owner.Live.Add(this);
                else owner.Live.Remove(this);
                if (next!=2) Cancel=null;
                if (stage!="canceled") { Forget=null; ForgetNote=""; }
            }
            if (next!=Bucket)
            {
                if (Bucket>0) owner.counts[Bucket]--;
                owner.counts[next]++;
                Bucket=next;
            }
            Stage=stage;
            Note=note;
            Queued=queued;
            Size=size ?? Size;
            Bytes=bytes;
            if (changed) owner.Schedule();
            if (changed && Deletable) View?.RenderActions(this);
            if (changed || bytes==size || Environment.TickCount64-lastPaint>=80)
            {
                lastPaint=Environment.TickCount64;
                View?.Refresh(this);
                ProgressChanged?.Invoke();
            }
        }

        internal void Controls(object? key,Action<Panel>? build=null)
        {
            if (Equals(key,actionState)) return;
            actionState=key;
            BuildActions=build;
            View?.RenderActions(this);
        }
    }

    internal sealed class Row : Border
    {
        private readonly TextBlock status=Text("","Accent",true), detail=Text("","Soft"), note=Text("","Soft");
        private readonly ProgressBar meter=new() { Margin=new(0,7,0,1) };
        private readonly WrapPanel actions=new() { Margin=new(0,8,0,0) };

        internal Row(Item item)
        {
            SetResourceReference(StyleProperty,"WorkspaceState");
            Margin=new(0,7,0,0);
            var top=new DockPanel();
            var icon=new Glyph { Kind=item.Sending ? "upload" : "download",Width=17,Height=17,Margin=new(0,0,8,0) };
            icon.SetResourceReference(Control.ForegroundProperty,"Accent");
            top.Children.Add(icon);
            status.Margin=new(12,0,0,0);
            DockPanel.SetDock(status,Dock.Right);
            top.Children.Add(status);
            var title=Text(item.Name,"Ink",true);
            title.FontSize=14;
            title.ToolTip=item.Name;
            title.TextWrapping=TextWrapping.NoWrap;
            title.TextTrimming=TextTrimming.CharacterEllipsis;
            top.Children.Add(title);
            detail.Margin=new(0,5,0,0);
            note.Margin=new(0,5,0,0);
            AutomationProperties.SetName(meter,item.Sending ? "发送进度" : "接收进度");
            Child=new StackPanel { Children={top,detail,note,meter,actions} };
            Refresh(item);
            RenderActions(item);
        }

        internal void Refresh(Item item)
        {
            status.Text=item.Stage switch
            {
                "queued"=>"排队中","packing"=>"打包中","waiting"=>"等待接收","preparing"=>"准备上传","offered"=>"等待对方接收",
                "receiving"=>"下载中","sending"=>"上传中","checking"=>item.Sending ? "等待对方校验" : "正在校验",
                "done"=>item.Sending ? "已发送" : "已接收","paused"=>"已暂停","interrupted"=>"已中断",
                "canceled"=>"已取消","skipped"=>"已拒绝","abandoned"=>"已放弃",_=>"失败"
            };
            status.SetResourceReference(TextBlock.ForegroundProperty,item.Bucket switch
                { 3=>"Warn",4=>"Success",5=>"Soft",_=>"Accent" });
            bool progress=(item.Stage is "receiving" or "sending" or "paused" or "interrupted" or "packing" or "preparing" or "checking") && item.Bytes is not null;
            if (progress) status.Text+=item.Percent;
            string size=item.Size is not long total ? "" : "  ·  "+(progress ? item.Amount+item.Rate : FileSize.Format(total));
            string queue=item.Queued>0 ? $"  ·  {item.Queued} 个排队中" : "";
            string who=(item.Sending ? "发往 " : "来自 ")+(string.IsNullOrWhiteSpace(item.Device) ? "对方设备" : item.Device);
            detail.Text=$"{who}{size}{queue}  ·  {item.At:HH:mm:ss}";
            note.Text=item.Note;
            note.Visibility=item.Note.Length==0 ? Visibility.Collapsed : Visibility.Visible;
            meter.IsIndeterminate=!progress && item.Stage is "checking" or "preparing";
            meter.Visibility=meter.IsIndeterminate || progress ? Visibility.Visible : Visibility.Collapsed;
            meter.Maximum=Math.Max(1,item.Size ?? 1);
            meter.Value=item.Bytes ?? 0;
        }

        internal void RenderActions(Item item)
        {
            actions.Children.Clear();
            item.BuildActions?.Invoke(actions);
            if (item.Deletable)
            {
                var delete=Button("删除记录","trash",item.Delete);
                delete.SetResourceReference(StyleProperty,"Quiet");
                actions.Children.Add(delete);
            }
            actions.Visibility=actions.Children.Count>0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // The workbench and floating file window share the same live items as the
    // history page. No second transfer queue, and no dependency on its filters.
    internal sealed class Strip : StackPanel
    {
        private readonly Dictionary<Item,(FrameworkElement View,Action Update)> rows=[];

        internal void ShowActive(TransferActivity feed,Guid? peer=null)
        {
            foreach (var (item,row) in rows.ToArray())
            {
                if (feed.Live.Contains(item) && (peer is null || peer==item.Peer)) continue;
                item.ProgressChanged-=row.Update;
                Children.Remove(row.View);
                rows.Remove(item);
            }
            foreach (var item in feed.Live)
            {
                if (rows.ContainsKey(item) || peer is not null && item.Peer!=peer) continue;
                var view=new Border { Margin=new(0,0,0,8),Padding=new(10,8,10,8) };
                view.SetResourceReference(StyleProperty,"WorkspaceState");
                var heading=new DockPanel();
                string direction=item.Sending ? "上传" : "下载";
                var cancel=Button("取消","close",()=>item.Cancel?.Invoke());
                AutomationProperties.SetName(cancel,"取消"+direction+" "+item.Name);
                cancel.SetResourceReference(StyleProperty,"Quiet");
                DockPanel.SetDock(cancel,Dock.Right);
                heading.Children.Add(cancel);
                var status=Text("","Accent",true);
                status.Margin=new(0,0,9,0);
                status.VerticalAlignment=VerticalAlignment.Center;
                heading.Children.Add(status);
                var title=Text(item.Name,"Ink",true);
                title.TextWrapping=TextWrapping.NoWrap;
                title.TextTrimming=TextTrimming.CharacterEllipsis;
                title.VerticalAlignment=VerticalAlignment.Center;
                title.ToolTip=item.Name;
                heading.Children.Add(title);
                var info=Text("","Soft");
                info.TextTrimming=TextTrimming.CharacterEllipsis;
                info.TextWrapping=TextWrapping.NoWrap;
                var meter=new ProgressBar { Margin=new(0,6,0,0) };
                AutomationProperties.SetName(meter,direction+"进度 "+item.Name);
                view.Child=new StackPanel { Children={heading,info,meter} };
                rows[item]=(view,Update);
                item.ProgressChanged+=Update;
                Children.Add(view);
                Update();

                void Update()
                {
                    status.Text=(item.Stage switch {
                        "packing"=>"打包中","preparing"=>"准备上传","checking"=>item.Sending ? "等待校验" : "正在校验",
                        "offered"=>"等待接收",_=>direction })+item.Percent;
                    info.Text=(item.Size is null ? "" : item.Amount+item.Rate+"  ·  ")+item.Device;
                    info.ToolTip=info.Text;
                    cancel.Visibility=item.Cancel is not null && item.Stage!="checking" ? Visibility.Visible : Visibility.Collapsed;
                    meter.Visibility=item.Stage=="offered" ? Visibility.Collapsed : Visibility.Visible;
                    meter.IsIndeterminate=item.Bytes is null;
                    meter.Maximum=Math.Max(1,item.Size ?? 1);
                    meter.Value=item.Bytes ?? 0;
                }
            }
        }

        internal void ClearRows()
        {
            foreach (var (item,row) in rows) item.ProgressChanged-=row.Update;
            rows.Clear();
            Children.Clear();
        }
    }
}
