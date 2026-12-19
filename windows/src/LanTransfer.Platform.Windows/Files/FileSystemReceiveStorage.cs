using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Protocol;

namespace LanTransfer.Platform.Windows.Files;

/// <summary>
/// Windows 接收文件存储（设计 C5.2、C7.1、C7.5、M4）：
/// 默认目录为当前用户“下载”已知文件夹下的 LanTransfer；临时文件放在隐藏子目录 .lantransfer-tmp\；
/// 提交前写入 NTFS Zone.Identifier（ZoneId=3），并使用不覆盖的 MoveFileEx + NameCollisionResolver（不区分大小写）。
/// </summary>
public sealed partial class FileSystemReceiveStorage : IReceiveStorage
{
    public const string TempFolderName = ".lantransfer-tmp";

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    private readonly Func<IReadOnlyList<DirRef>> _knownDirs;
    private readonly Lock _commitGate = new();

    public FileSystemReceiveStorage(Func<IReadOnlyList<DirRef>>? knownDirs = null)
    {
        _knownDirs = knownDirs ?? (() => [DirRef.Default.Instance]);
    }

    public static string GetDefaultReceiveDirectory()
    {
        if (SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out var ptr) == 0 && ptr != IntPtr.Zero)
        {
            try
            {
                var downloads = Marshal.PtrToStringUni(ptr);
                if (!string.IsNullOrWhiteSpace(downloads))
                {
                    return Path.Combine(downloads, "LanTransfer");
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(profile, "Downloads", "LanTransfer");
    }

    public string ResolvePath(DirRef dir) => dir switch
    {
        DirRef.Default => GetDefaultReceiveDirectory(),
        DirRef.Path p => p.Value,
        DirRef.Tree t => t.Uri,
        _ => GetDefaultReceiveDirectory(),
    };

    public DirStatus Probe(DirRef dir)
    {
        var path = ResolvePath(dir);
        try
        {
            if (Directory.Exists(path))
            {
                return CanWriteInto(path) ? DirStatus.Usable : DirStatus.NotWritable;
            }

            // 不存在时查找最近的已存在上级目录是否可写
            var cur = path;
            while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
            {
                var parent = Path.GetDirectoryName(cur);
                if (string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase))
                {
                    return DirStatus.CannotCreate;
                }

                cur = parent;
            }

            if (string.IsNullOrEmpty(cur) || !Directory.Exists(cur))
            {
                return DirStatus.CannotCreate;
            }

            return CanWriteInto(cur) ? DirStatus.Usable : DirStatus.CannotCreate;
        }
        catch
        {
            return DirStatus.CannotCreate;
        }
    }

    public bool EnsureDirectory(DirRef dir)
    {
        var path = ResolvePath(dir);
        try
        {
            Directory.CreateDirectory(path);
            return CanWriteInto(path);
        }
        catch
        {
            return false;
        }
    }

    public bool IsWritable(DirRef dir)
    {
        var path = ResolvePath(dir);
        return Directory.Exists(path) && CanWriteInto(path);
    }

    public long? FreeSpace(DirRef dir)
    {
        var path = ResolvePath(dir);
        var cur = path;
        while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
        {
            cur = Path.GetDirectoryName(cur);
        }

        if (string.IsNullOrEmpty(cur))
        {
            return null;
        }

        return GetDiskFreeSpaceExW(cur, out var free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
    }

    public bool Exists(DirRef dir, string name)
    {
        var path = ResolvePath(dir);
        var full = Path.Combine(path, name);
        return File.Exists(full) || Directory.Exists(full);
    }

    public TempRef CreateTemp(DirRef dir, TransferId task, int index)
    {
        var baseDir = ResolvePath(dir);
        var tmpDir = Path.Combine(baseDir, TempFolderName);
        var full = Path.Combine(tmpDir, $"{task.Value.ToHex()}-{index}.part");
        return new TempRef(full);
    }

    public WriteResult<ITempWriter> OpenAppend(TempRef temp, long offset)
    {
        try
        {
            var tmpDir = Path.GetDirectoryName(temp.Value);
            if (!string.IsNullOrEmpty(tmpDir))
            {
                Directory.CreateDirectory(tmpDir);
                TryHideDirectory(tmpDir);
            }

            if (IsRedirectedTemp(temp.Value))
            {
                return new WriteResult<ITempWriter>.Failed("临时目录或临时文件是链接");
            }

            var fs = new FileStream(temp.Value, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
            try
            {
                // 临时文件比 offset 短（被外部截短或删除）时返回失败，不能静默改为从 0 写（AU-L3）：
                // 引擎按 offset 继续计数并沿用前缀哈希，从 0 写会得到缺头的文件却通过校验。与 Android 一致
                if (offset < 0 || offset > fs.Length)
                {
                    fs.Dispose();
                    return new WriteResult<ITempWriter>.Failed("临时文件比续传位置短");
                }

                fs.SetLength(offset);
                fs.Seek(offset, SeekOrigin.Begin);
                return new WriteResult<ITempWriter>.Ok(new FileTempWriter(fs));
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            return new WriteResult<ITempWriter>.Failed(ex.Message);
        }
    }

    public ReadResult<IChunkReader> OpenRead(TempRef temp)
    {
        try
        {
            if (IsRedirectedTemp(temp.Value))
            {
                return new ReadResult<IChunkReader>.Failed("临时目录或临时文件是链接");
            }

            var fs = new FileStream(temp.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);
            return new ReadResult<IChunkReader>.Ok(new StreamChunkReader(fs));
        }
        catch (Exception ex)
        {
            return new ReadResult<IChunkReader>.Failed(ex.Message);
        }
    }

    public long? Length(TempRef temp)
    {
        try
        {
            var fi = new FileInfo(temp.Value);
            return fi.Exists ? fi.Length : null;
        }
        catch
        {
            return null;
        }
    }

    public CommitResult Commit(TempRef temp, string sanitizedName)
    {
        if (!File.Exists(temp.Value))
        {
            return new CommitResult.Failed("临时文件不存在");
        }

        if (IsRedirectedTemp(temp.Value))
        {
            return new CommitResult.Failed("临时目录或临时文件是链接");
        }

        var tmpDir = Path.GetDirectoryName(temp.Value);
        var targetDir = string.IsNullOrEmpty(tmpDir) ? GetDefaultReceiveDirectory() : Path.GetDirectoryName(tmpDir) ?? tmpDir;
        var dirRef = new DirRef.Path(targetDir);

        // RC-3：完整路径超过 259 个字符的文件，外壳和多数程序都打不开（实测 8.3 短路径同样被拒绝），保存时截短名称、保留扩展名
        var maxName = NameBudget(targetDir);
        var name = maxName is { } m ? NameCollisionResolver.Fit(sanitizedName, FsProfile.Windows, m) : sanitizedName;

        lock (_commitGate)
        {
            try
            {
                Directory.CreateDirectory(targetDir);
                WriteMarkOfTheWeb(temp.Value);

                var startAt = 1;
                for (var attempt = 0; attempt < 256; attempt++)
                {
                    var candidate = attempt == 0 && !Exists(dirRef, name)
                        ? name
                        : NameCollisionResolver.Resolve(name, FsProfile.Windows, n => Exists(dirRef, n), startAt, maxName ?? NameText255);

                    var destPath = Path.Combine(targetDir, candidate);
                    if (MoveFileExW(ExtendedPath(temp.Value), ExtendedPath(destPath), 0))
                    {
                        return new CommitResult.Ok(candidate, destPath, new StoredFileRef(destPath));
                    }

                    var err = Marshal.GetLastWin32Error();
                    // ERROR_ALREADY_EXISTS (183) / ERROR_FILE_EXISTS (80): 重试下一个序号
                    if (err is 183 or 80)
                    {
                        startAt++;
                        continue;
                    }

                    return new CommitResult.Failed($"重命名失败（错误码 {err}）");
                }

                return new CommitResult.Failed("重名冲突次数过多");
            }
            catch (Exception ex)
            {
                return new CommitResult.Failed(ex.Message);
            }
        }
    }

    /// <summary>完整路径（不含结尾空字符）的上限：MAX_PATH 260 减 1。</summary>
    internal const int MaxFullPath = 259;

    /// <summary>接收目录本身已经很长、留给名称的不到这么多字符时不截短，按原名保存（只能“在文件夹中显示”）。</summary>
    internal const int MinNameBudget = 32;

    private const int NameText255 = 255;

    /// <summary>
    /// 在 <paramref name="dir"/> 中保存时名称最多可用的字符数，使完整路径不超过 <see cref="MaxFullPath"/>（RC-3）；
    /// 不需要截短（不少于 255）或目录太长（少于 <see cref="MinNameBudget"/>）时为 null。
    /// </summary>
    internal static int? NameBudget(string dir)
    {
        var budget = MaxFullPath - Path.TrimEndingDirectorySeparator(dir).Length - 1;
        return budget >= NameText255 || budget < MinNameBudget ? null : budget;
    }

    /// <summary>按 <paramref name="finalName"/> 不覆盖地提交（AU-D17）：与 <see cref="Commit"/> 相同，只是名称已被占用时返回 NameTaken。</summary>
    public CommitResult CommitAs(TempRef temp, string finalName)
    {
        if (!File.Exists(temp.Value))
        {
            return new CommitResult.Failed("临时文件不存在");
        }

        if (IsRedirectedTemp(temp.Value))
        {
            return new CommitResult.Failed("临时目录或临时文件是链接");
        }

        var tmpDir = Path.GetDirectoryName(temp.Value);
        var targetDir = string.IsNullOrEmpty(tmpDir) ? GetDefaultReceiveDirectory() : Path.GetDirectoryName(tmpDir) ?? tmpDir;
        lock (_commitGate)
        {
            try
            {
                Directory.CreateDirectory(targetDir);
                if (Exists(new DirRef.Path(targetDir), finalName))
                {
                    return new CommitResult.NameTaken();
                }

                WriteMarkOfTheWeb(temp.Value);
                var destPath = Path.Combine(targetDir, finalName);
                if (MoveFileExW(ExtendedPath(temp.Value), ExtendedPath(destPath), 0))
                {
                    return new CommitResult.Ok(finalName, destPath, new StoredFileRef(destPath));
                }

                var err = Marshal.GetLastWin32Error();
                // ERROR_ALREADY_EXISTS (183) / ERROR_FILE_EXISTS (80)：检查之后才被占用
                return err is 183 or 80 ? new CommitResult.NameTaken() : new CommitResult.Failed($"重命名失败（错误码 {err}）");
            }
            catch (Exception ex)
            {
                return new CommitResult.Failed(ex.Message);
            }
        }
    }

    public CommittedFile? FindCommitted(DirRef dir, string finalName)
    {
        try
        {
            var full = Path.Combine(ResolvePath(dir), finalName);
            var fi = new FileInfo(full);
            if (!fi.Exists || IsReparsePoint(fi.FullName))
            {
                return null;
            }

            return new CommittedFile(new CommitResult.Ok(fi.Name, fi.FullName, new StoredFileRef(fi.FullName)), fi.Length);
        }
        catch
        {
            return null;
        }
    }

    public bool Delete(TempRef temp)
    {
        try
        {
            if (!File.Exists(temp.Value) || IsRedirectedTemp(temp.Value))
            {
                return false;
            }

            File.Delete(temp.Value);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<TempInfo> ListTemps()
    {
        var result = new List<TempInfo>();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _knownDirs())
        {
            dirs.Add(ResolvePath(d));
        }

        foreach (var dir in dirs)
        {
            var tmpDir = Path.Combine(dir, TempFolderName);
            if (!Directory.Exists(tmpDir) || IsReparsePoint(tmpDir))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(tmpDir, "*.part"))
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        if (IsReparsePoint(fi.FullName))
                        {
                            continue;
                        }

                        var m = TempFilePattern().Match(fi.Name);
                        TransferId? tid = m.Success ? new TransferId(Bytes16.OfHex(m.Groups[1].Value)) : null;
                        var lwa = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                        result.Add(new TempInfo(new TempRef(file), tid, lwa));
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        return result;
    }

    private static bool CanWriteInto(string dir)
    {
        var probe = Path.Combine(dir, $".lt-probe-{Guid.NewGuid():N}");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch
            {
            }

            return false;
        }
    }

    /// <summary>
    /// 直接调用 Win32 时使用的扩展长度路径（AU-D6）：完整路径超过 260 个字符时，不带 \\?\ 前缀的 MoveFileExW 会失败，
    /// 除非系统开启了 LongPathsEnabled（默认关闭；应用清单中的 longPathAware 只在开启后生效）。.NET 自身的文件 API 不需要。
    /// </summary>
    internal static string ExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        var full = Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>
    /// 临时目录 .lantransfer-tmp 或临时文件是重解析点（符号链接、目录联接等）时返回 true（AU-L7）。
    /// 接收目录对其他本地用户可写时，对方可以把临时目录换成指向别处的联接，让临时文件写到接收目录外，
    /// 或让清理删除别处的 *.part。接收目录本身是联接属于用户自己的选择，不检查。
    /// </summary>
    internal static bool IsRedirectedTemp(string tempPath)
    {
        var dir = Path.GetDirectoryName(tempPath);
        return (!string.IsNullOrEmpty(dir) && IsReparsePoint(dir)) || IsReparsePoint(tempPath);
    }

    /// <summary>
    /// 路径是把访问转到别处的重解析点（目录联接、符号链接等“名称代理”类型）时返回 true。路径不存在时返回 false；
    /// 读不到属性或重解析标记时按重解析点处理，宁可不写不删。
    /// RV-D11：OneDrive 等云文件占位符同样带重解析点属性，但不是链接；以前一律拒绝，接收目录在同步文件夹中时无法接收。
    /// </summary>
    private static bool IsReparsePoint(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                return false;
            }

            return ReparseTagOf(path) is not { } tag || IsNameSurrogate(tag);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void TryHideDirectory(string dir)
    {
        try
        {
            var attr = File.GetAttributes(dir);
            if ((attr & FileAttributes.Hidden) == 0)
            {
                File.SetAttributes(dir, attr | FileAttributes.Hidden);
            }
        }
        catch
        {
        }
    }

    /// <summary>写入 NTFS Mark-of-the-Web 备用数据流（C7.5）；非 NTFS 卷自动跳过。</summary>
    private static void WriteMarkOfTheWeb(string path)
    {
        try
        {
            var ads = path + ":Zone.Identifier";
            File.WriteAllText(ads, "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch
        {
        }
    }

    [GeneratedRegex("^([0-9a-f]{32})-(\\d+)\\.part$", RegexOptions.IgnoreCase)]
    private static partial Regex TempFilePattern();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string lpExistingFileName, string lpNewFileName, uint dwFlags);

    /// <summary>重解析标记是否带“名称代理”位（0x20000000，即 IsReparseTagNameSurrogate）：目录联接、符号链接等把访问转到别处的类型（RV-D11）。</summary>
    internal static bool IsNameSurrogate(uint reparseTag) => (reparseTag & 0x20000000) != 0;

    /// <summary>路径的重解析标记（FindFirstFile 的 dwReserved0）；读不到时为 null。</summary>
    internal static uint? ReparseTagOf(string path)
    {
        var h = FindFirstFileW(ExtendedPath(Path.TrimEndingDirectorySeparator(path)), out var data);
        if (h == new IntPtr(-1))
        {
            return null;
        }

        FindClose(h);
        return data.Reserved0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindData
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)]
        public string AlternateFileName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string lpFileName, out Win32FindData lpFindFileData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr hFindFile);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string lpDirectoryName, out ulong lpFreeBytesAvailableToCaller, out ulong lpTotalNumberOfBytes, out ulong lpTotalNumberOfFreeBytes);

    private sealed class FileTempWriter(FileStream stream) : ITempWriter
    {
        public IoResult Write(ReadOnlySpan<byte> data)
        {
            try
            {
                stream.Write(data);
                return IoResult.Success;
            }
            catch (Exception ex)
            {
                return new IoResult.Failed(ex.Message);
            }
        }

        public IoResult FlushSync()
        {
            try
            {
                stream.Flush(flushToDisk: true);
                return IoResult.Success;
            }
            catch (Exception ex)
            {
                return new IoResult.Failed(ex.Message);
            }
        }

        public void Close() => stream.Dispose();
    }
}

internal sealed class StreamChunkReader(FileStream stream) : IChunkReader
{
    public ReadResult<int> Read(Span<byte> buffer)
    {
        try
        {
            var n = stream.Read(buffer);
            return new ReadResult<int>.Ok(n == 0 ? -1 : n);
        }
        catch (Exception ex)
        {
            return new ReadResult<int>.Failed(ex.Message);
        }
    }

    public void Close() => stream.Dispose();
}
