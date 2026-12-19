using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.PeerCli;

// 文件端口的简单文件系统实现（设计 C5.2）：接收目录下的子目录 .lantransfer-tmp\ 存放临时文件 <transferId>-<index>.part，
// 提交时不覆盖地改名（File.Move(overwrite: false)）。与 JVM peer-cli 的 FilePorts.kt 约定一致，便于场景脚本检查残留。
// 不写 Mark-of-the-Web，不检查重解析点（正式实现见 LanTransfer.Platform.Windows.Files.FileSystemReceiveStorage）。

internal sealed partial class DirectoryReceiveStorage(string defaultDir, FsProfile profile) : IReceiveStorage
{
    public const string TempDirName = ".lantransfer-tmp";
    private const int MaxAttempts = 256;
    private readonly Lock _commitGate = new();

    private string Resolve(DirRef dir) => dir is DirRef.Path p ? p.Value : defaultDir;

    public DirStatus Probe(DirRef dir)
    {
        var path = Resolve(dir);
        if (Directory.Exists(path))
        {
            return CanWriteInto(path) ? DirStatus.Usable : DirStatus.NotWritable;
        }

        var cur = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
        {
            cur = Path.GetDirectoryName(cur);
        }

        return !string.IsNullOrEmpty(cur) && CanWriteInto(cur) ? DirStatus.Usable : DirStatus.CannotCreate;
    }

    public bool EnsureDirectory(DirRef dir)
    {
        try
        {
            var path = Resolve(dir);
            Directory.CreateDirectory(path);
            return CanWriteInto(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool IsWritable(DirRef dir)
    {
        var path = Resolve(dir);
        return Directory.Exists(path) && CanWriteInto(path);
    }

    public long? FreeSpace(DirRef dir)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(Resolve(dir)));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool Exists(DirRef dir, string name)
    {
        var full = Path.Combine(Resolve(dir), name);
        return File.Exists(full) || Directory.Exists(full);
    }

    public TempRef CreateTemp(DirRef dir, TransferId task, int index) =>
        new(Path.GetFullPath(Path.Combine(Resolve(dir), TempDirName, $"{task.Value.ToHex()}-{index}.part")));

    public WriteResult<ITempWriter> OpenAppend(TempRef temp, long offset)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(temp.Value)!);
            var fs = new FileStream(temp.Value, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 64 * 1024);
            // 临时文件比 offset 短时失败，不能改为从 0 写（与两端的正式实现一致）
            if (offset < 0 || offset > fs.Length)
            {
                fs.Dispose();
                return new WriteResult<ITempWriter>.Failed("临时文件比续传位置短");
            }

            fs.SetLength(offset);
            fs.Seek(offset, SeekOrigin.Begin);
            return new WriteResult<ITempWriter>.Ok(new FileTempWriter(fs));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new WriteResult<ITempWriter>.Failed(e.Message);
        }
    }

    public ReadResult<IChunkReader> OpenRead(TempRef temp) => StreamChunkReader.Open(temp.Value, 0);

    public long? Length(TempRef temp)
    {
        var fi = new FileInfo(temp.Value);
        return fi.Exists ? fi.Length : null;
    }

    public CommitResult Commit(TempRef temp, string sanitizedName)
    {
        if (!File.Exists(temp.Value))
        {
            return new CommitResult.Failed("临时文件不存在");
        }

        var dir = TargetDir(temp);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_commitGate)
        {
            for (var i = 0; i < MaxAttempts; i++)
            {
                var name = NameCollisionResolver.Resolve(sanitizedName, profile, n => taken.Contains(n) || Exists(new DirRef.Path(dir), n));
                var r = Move(temp.Value, dir, name);
                if (r is not CommitResult.NameTaken)
                {
                    return r;
                }

                taken.Add(name);
            }
        }

        return new CommitResult.Failed("重名冲突次数过多");
    }

    public CommitResult CommitAs(TempRef temp, string finalName)
    {
        if (!File.Exists(temp.Value))
        {
            return new CommitResult.Failed("临时文件不存在");
        }

        lock (_commitGate)
        {
            return Move(temp.Value, TargetDir(temp), finalName);
        }
    }

    public CommittedFile? FindCommitted(DirRef dir, string finalName)
    {
        var fi = new FileInfo(Path.Combine(Resolve(dir), finalName));
        return fi.Exists ? new CommittedFile(new CommitResult.Ok(fi.Name, fi.FullName, new StoredFileRef(fi.FullName)), fi.Length) : null;
    }

    public bool Delete(TempRef temp)
    {
        try
        {
            if (!File.Exists(temp.Value))
            {
                return false;
            }

            File.Delete(temp.Value);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public IReadOnlyList<TempInfo> ListTemps()
    {
        var tmp = Path.Combine(defaultDir, TempDirName);
        if (!Directory.Exists(tmp))
        {
            return [];
        }

        var result = new List<TempInfo>();
        foreach (var file in Directory.EnumerateFiles(tmp, "*.part"))
        {
            var fi = new FileInfo(file);
            var m = TempFilePattern().Match(fi.Name);
            TransferId? id = m.Success ? new TransferId(Bytes16.OfHex(m.Groups[1].Value)) : null;
            result.Add(new TempInfo(new TempRef(fi.FullName), id, new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
        }

        return result;
    }

    /// <summary>临时文件所在目录的上一级，即该任务的接收目录。</summary>
    private static string TargetDir(TempRef temp) => Path.GetDirectoryName(Path.GetDirectoryName(temp.Value)!)!;

    private static CommitResult Move(string src, string dir, string name)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var dest = Path.Combine(dir, name);
            if (File.Exists(dest) || Directory.Exists(dest))
            {
                return new CommitResult.NameTaken();
            }

            File.Move(src, dest, overwrite: false);
            var full = Path.GetFullPath(dest);
            return new CommitResult.Ok(name, full, new StoredFileRef(full));
        }
        catch (IOException) when (File.Exists(Path.Combine(dir, name)))
        {
            return new CommitResult.NameTaken();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new CommitResult.Failed(e.Message);
        }
    }

    private static bool CanWriteInto(string dir)
    {
        try
        {
            using (File.Create(Path.Combine(dir, $".lt-probe-{Guid.NewGuid():N}"), 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [GeneratedRegex("^([0-9a-f]{32})-(\\d+)\\.part$", RegexOptions.IgnoreCase)]
    private static partial Regex TempFilePattern();

    private sealed class FileTempWriter(FileStream stream) : ITempWriter
    {
        public IoResult Write(ReadOnlySpan<byte> data)
        {
            try
            {
                stream.Write(data);
                return IoResult.Success;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                return new IoResult.Failed(e.Message);
            }
        }

        public IoResult FlushSync()
        {
            try
            {
                stream.Flush(flushToDisk: true);
                return IoResult.Success;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                return new IoResult.Failed(e.Message);
            }
        }

        public void Close() => stream.Dispose();
    }
}

internal sealed class StreamChunkReader(FileStream stream) : IChunkReader
{
    public static ReadResult<IChunkReader> Open(string path, long offset)
    {
        try
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            if (offset > 0)
            {
                fs.Seek(offset, SeekOrigin.Begin);
            }

            return new ReadResult<IChunkReader>.Ok(new StreamChunkReader(fs));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new ReadResult<IChunkReader>.Failed(e.Message);
        }
    }

    public ReadResult<int> Read(Span<byte> buffer)
    {
        try
        {
            var n = stream.Read(buffer);
            return new ReadResult<int>.Ok(n == 0 ? -1 : n);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            return new ReadResult<int>.Failed(e.Message);
        }
    }

    public void Close() => stream.Dispose();
}

/// <summary>
/// 源文件：SourceRef 为完整路径。<see cref="AdvertisedNames"/> 可为某个路径指定 FILE_OFFER 中的文件名，
/// 用于检查接收方的文件名处理（与 JVM peer-cli 相同）。
/// </summary>
internal sealed class PathSourceFiles : ISourceFiles
{
    public ConcurrentDictionary<string, string> AdvertisedNames { get; } = new(StringComparer.Ordinal);

    public SourceMeta? Describe(SourceRef @ref)
    {
        var path = @ref.Value;
        if (Directory.Exists(path))
        {
            return new SourceMeta(AdvertisedNames.GetValueOrDefault(path) ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), 0, null, SourceMeta.OctetStream, IsDirectory: true);
        }

        var fi = new FileInfo(path);
        if (!fi.Exists)
        {
            return null;
        }

        var name = AdvertisedNames.GetValueOrDefault(path) ?? fi.Name;
        var mime = name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ? "text/plain" : SourceMeta.OctetStream;
        return new SourceMeta(name, fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds(), mime, IsDirectory: false);
    }

    public SourceStat? Stat(SourceRef @ref)
    {
        var fi = new FileInfo(@ref.Value);
        return fi.Exists ? new SourceStat(fi.Length, new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds()) : null;
    }

    public ReadResult<IChunkReader> Open(SourceRef @ref, long offset) => StreamChunkReader.Open(@ref.Value, offset);
}

/// <summary>“以 .txt 文件发送”的缓存目录。</summary>
internal sealed class DirectoryTextCache(string root) : IOutgoingTextCache
{
    private readonly string _root = Path.GetFullPath(root);

    public WriteResult<SourceRef> Write(string dirName, string fileName, ReadOnlySpan<byte> content)
    {
        try
        {
            var dir = Path.Combine(_root, dirName);
            Directory.CreateDirectory(dir);
            var full = Path.Combine(dir, fileName);
            File.WriteAllBytes(full, content.ToArray());
            return new WriteResult<SourceRef>.Ok(new SourceRef(full));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new WriteResult<SourceRef>.Failed(e.Message);
        }
    }

    public IReadOnlyList<SourceRef> List() =>
        Directory.Exists(_root) ? [.. Directory.EnumerateDirectories(_root).SelectMany(Directory.EnumerateFiles).Select(f => new SourceRef(f))] : [];

    public bool Owns(SourceRef @ref) => Path.GetFullPath(@ref.Value).StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public bool Delete(SourceRef @ref)
    {
        if (!Owns(@ref))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(@ref.Value));
        if (dir is null || !Directory.Exists(dir))
        {
            return false;
        }

        try
        {
            Directory.Delete(dir, recursive: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
