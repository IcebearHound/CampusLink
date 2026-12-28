using System.Text;

namespace CampusLink.Core;

/// <summary>One confirmed transfer of ordinary files. Paths never leave the sending device.</summary>
internal static class ClipboardFileBatch
{
    private const int Header = 0x31464c43; // CLF1
    private const int MaxFiles = 100, MaxNameBytes = 960;
    private static readonly UTF8Encoding Utf8 = new(false,true);

    private static string ValidateFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length:3 })
            throw new IOException("只支持复制本地磁盘上的文件。");
        ReceivePaths.CheckChain(path);
        if (Directory.Exists(path)) throw new IOException("请通过文件传输发送文件夹。");
        string name=Path.GetFileName(path);
        CheckName(name);
        return name;
    }

    internal static long Measure(string[] paths)
    {
        if (paths.Length is 0 or > MaxFiles) throw new IOException("剪贴板一次最多发送 100 个文件。");
        return 8+paths.Sum(path=>10L+Utf8.GetByteCount(ValidateFile(path))+new FileInfo(path).Length);
    }

    internal static void Pack(string destination,string[] paths,CancellationToken token,IProgress<long>? progress=null)
    {
        if (paths.Length is 0 or > MaxFiles) throw new IOException("剪贴板一次最多发送 100 个文件。");
        using var output = File.Open(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        using var writer = new BinaryWriter(output);
        writer.Write(Header);
        writer.Write(paths.Length);
        var buffer = new byte[64 * 1024];
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            string name=ValidateFile(path);
            byte[] encoded = Utf8.GetBytes(name);
            using var input = File.OpenRead(path);
            long length = input.Length;
            writer.Write((ushort)encoded.Length);
            writer.Write(encoded);
            writer.Write(length);
            Copy(input,output,length,buffer,token,progress);
        }
    }

    internal static string[] Unpack(string source,string root)
    {
        using var input = File.OpenRead(source);
        using var reader = new BinaryReader(input);
        if (reader.ReadInt32() != Header)
            throw new IOException("剪贴板文件格式不正确。");
        int count = reader.ReadInt32();
        if (count is <= 0 or > MaxFiles) throw new IOException("剪贴板文件数量无效。");
        var created = new List<string>(count);
        var buffer = new byte[64 * 1024];
        try
        {
            for (int i=0; i<count; i++)
            {
                int nameBytes = reader.ReadUInt16();
                if (nameBytes is <= 0 or > MaxNameBytes) throw new IOException("剪贴板文件名长度无效。");
                string name;
                try { name = Utf8.GetString(reader.ReadBytes(nameBytes)); }
                catch (DecoderFallbackException ex) { throw new IOException("剪贴板文件名编码无效。",ex); }
                CheckName(name);
                long length = reader.ReadInt64();
                if (length < 0 || length > input.Length-input.Position) throw new IOException("剪贴板文件大小无效。");
                var path = TransferCache.NewPayload(root,name);
                ReceivePaths.CheckChain(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var output = File.Open(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                created.Add(path);
                Copy(input,output,length,buffer,CancellationToken.None);
            }
            if (input.Position != input.Length) throw new IOException("剪贴板文件含有多余数据。");
            return [.. created];
        }
        catch
        {
            foreach (var path in created)
                try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    private static void CheckName(string name)
    {
        ReceivePaths.Validate(name);
        if (name.Contains('/')) throw new IOException("剪贴板文件只能使用文件名。");
    }

    private static void Copy(Stream input,Stream output,long remaining,byte[] buffer,CancellationToken token,IProgress<long>? progress=null)
    {
        long last=Environment.TickCount64;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int bytes = (int)Math.Min(remaining,buffer.Length);
            input.ReadExactly(buffer.AsSpan(0,bytes));
            output.Write(buffer,0,bytes);
            if (progress is not null && Environment.TickCount64-last>=100)
            {
                progress.Report(output.Position);
                last=Environment.TickCount64;
            }
            remaining -= bytes;
        }
    }
}
