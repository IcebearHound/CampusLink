namespace CampusLink.App;

internal sealed record FileSearchArea(string Name, WorkspaceFiles Files, WorkspaceBrowser View);

internal partial class QuickFinder
{
    private readonly FileSearchArea[]? areas;
    private CancellationTokenSource? lookup;

    private async void SearchFiles(string[] words)
    {
        lookup?.Cancel();
        if (words.Length==0)
        {
            EmptyTitle.Text="查找工作区中的文件";
            EmptyDetail.Text="只在本机搜索，包括各设备组的子文件夹。";
            KeyHints.Text="↑ ↓ 选择     Enter 定位     Esc 关闭";
            ShowResults([],$"{areas!.Length} 个工作区");
            return;
        }
        using var current=new CancellationTokenSource();
        lookup=current;
        EmptyTitle.Text="正在搜索…";
        EmptyDetail.Text="可继续输入以缩小范围";
        ShowResults([],"搜索中");
        try
        {
            await Task.Delay(160,current.Token);
            var result=await Task.Run(()=>Search(areas!,words,current.Token),current.Token);
            if (current.IsCancellationRequested) return;
            EmptyTitle.Text="没有找到匹配项";
            EmptyDetail.Text="试试文件名的一部分、扩展名或设备组名。";
            ShowResults(result.Matches,result.Status);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        finally { if (lookup==current) lookup=null; }
    }

    // Read names and sizes only. Interleave folders across workspaces and stop
    // at the display limit instead of indexing the entire filesystem on launch.
    internal static (Destination[] Matches,string Status) Search(FileSearchArea[] roots,string[] words,CancellationToken token)
    {
        const int limit=200;
        var query=words.Select(word=>word.Replace('\\','/')).ToArray();
        var folders=new Queue<(FileSearchArea Area,string Path)>(roots.Select(root=>(root,"")));
        var hits=new List<(Destination Item,int Rank)>();
        bool partial=false;
        while (folders.TryDequeue(out var next))
        {
            var (area,folder)=next;
            try
            {
                foreach (var entry in area.Files.EnumerateFolder(folder,token))
                {
                    if (entry.Size is not long size)
                    {
                        folders.Enqueue((area,entry.Relative));
                        continue;
                    }
                    if (!query.All(word=>entry.Relative.Contains(word,StringComparison.OrdinalIgnoreCase) ||
                        area.Name.Contains(word,StringComparison.OrdinalIgnoreCase))) continue;
                    if (hits.Count==limit) return Results($"仅显示前 {limit} 项，请缩小范围");
                    var path=folder.Length==0 ? area.Name : area.Name+"  /  "+folder.Replace("/"," / ");
                    var item=new Destination(entry.Name,path+"  ·  "+FileSize.Format(size),FileGlyph.For(entry.Name),
                        ()=>area.View.ShowFile(entry), Keywords:entry.Relative);
                    hits.Add((item,item.Rank(query)));
                }
            }
            catch (DirectoryNotFoundException) { } // New or removed workspace.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { partial=true; }
        }
        return Results($"{hits.Count} 项");

        (Destination[],string) Results(string count) =>
            (hits.OrderByDescending(hit=>hit.Rank).Select(hit=>hit.Item).ToArray(),
                partial ? count+" · 部分目录不可读" : count);
    }
}
