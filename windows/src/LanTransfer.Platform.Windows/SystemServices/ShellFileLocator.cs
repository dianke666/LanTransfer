using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Platform.Windows.Files;

namespace LanTransfer.Platform.Windows.SystemServices;

/// <summary>
/// Windows 文件定位与打开（设计 C5.4、需求 19.1、19.4–19.7、19.11）：
/// 直接用 ShellExecuteEx（默认动词、不显示系统错误界面）打开文件，由返回的错误码判断“没有可打开此文件的应用”，
/// 因此默认程序为应用商店应用（没有可执行文件路径）时也能正常打开；用 SHOpenFolderAndSelectItems 在资源管理器中选中文件。
/// </summary>
public sealed class ShellFileLocator(FileSystemReceiveStorage storage) : IFileLocator
{
    /// <summary>
    /// 打开可执行类文件之前由界面询问用户（参数为文件完整路径）。未设置时不打开，按用户取消处理。
    /// 只在界面线程调用 <see cref="OpenFile"/>，回调可以直接弹出模态对话框。
    /// </summary>
    public Func<string, ExecutableOpenChoice>? ConfirmExecutable { get; set; }

    /// <summary>测试用：设置后代替 ShellExecuteEx 打开交给外壳的路径，测试中不实际打开文件。</summary>
    internal Func<string, LocateResult>? ShellOpenOverride { get; set; }

    /// <summary>
    /// 打开即会执行代码的扩展名（另加 PATHEXT 中的扩展名）。这类文件打开前先经 <see cref="ConfirmExecutable"/> 确认；
    /// 文件名中含双向控制字符（如 “invoice” + U+202E + “fdp.exe” 会显示成 “invoiceexe.pdf”）时视为伪装，
    /// 不询问也不打开，按“没有可打开的应用”处理，由界面提供“在文件夹中显示”。
    /// </summary>
    private static readonly HashSet<string> HighRiskExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".pif", ".bat", ".cmd", ".scr", ".cpl", ".msi", ".msp", ".mst",
        ".lnk", ".url", ".scf", ".hta", ".js", ".jse", ".vbs", ".vbe", ".wsf", ".wsh",
        ".ps1", ".psm1", ".jar", ".appref-ms", ".settingcontent-ms", ".library-ms", ".search-ms",
        ".application", ".reg", ".inf", ".chm",
        ".msc", ".vb", ".ws", ".wsc", ".sct", ".psd1", ".ps1xml", ".gadget", ".diagcab",

        // AU-L4：打开即安装或应用设置、连接远程主机或加载代码的类型
        ".theme", ".themepack", ".deskthemepack", ".appinstaller", ".msix", ".msixbundle", ".appx", ".appxbundle",
        ".msu", ".ppkg", ".rdp", ".searchconnector-ms", ".website", ".wsb", ".xll", ".xlam", ".ppam", ".xla",
        ".py", ".pyw", ".pyz", ".pyc", ".pl", ".rb", ".diagpkg", ".cer", ".crt",

        // RV-L2：双击即挂载的镜像（其中的文件历史上不带 MOTW）、导入证书、加载代码或安装组件的类型。
        // 参照 Outlook 一级阻止附件列表补齐；该列表中只会用编辑器或浏览器打开的类型（.tmp、.pst、.cab、.asp、.aspx）不列入
        ".iso", ".img", ".vhd", ".vhdx", ".der", ".p7b", ".pfx", ".p12", ".sst", ".jnlp", ".mdb", ".mde", ".accde",
        ".ade", ".adp", ".mad", ".maf", ".mag", ".mam", ".maq", ".mar", ".mas", ".mat", ".mau", ".mav", ".maw",
        ".mda", ".mdt", ".mdw", ".mdz", ".psc1", ".psc2", ".ps2", ".ps2xml", ".psdm1", ".msh", ".msh1", ".msh2",
        ".mshxml", ".msh1xml", ".msh2xml", ".appcontent-ms", ".xbap", ".pyo", ".pyzw", ".vsto", ".vsix", ".bas",
        ".hlp", ".hpj", ".cnt", ".grp", ".ins", ".isp", ".its", ".mcf", ".ops", ".prf", ".shb", ".shs", ".vbp",
        ".vsmacros", ".vsw", ".webpnp", ".printerexport", ".xnk", ".htc", ".plg", ".osd", ".bgi", ".app",
    };

    public LocateResult OpenFile(StoredFileRef f, string mime)
    {
        var path = f.Value;
        if (!File.Exists(path))
        {
            return LocateResult.NotFound;
        }

        // 用双向控制字符伪装扩展名的可执行类文件不直接打开，按“没有可打开的应用”处理；Windows 打开文件时忽略名称末尾的点和空格
        var ext = Path.GetExtension(path.TrimEnd('.', ' '));
        if (!string.IsNullOrEmpty(ext) && IsDisguisedExecutable(Path.GetFileName(path), ext))
        {
            return LocateResult.NoHandler;
        }

        // 打开即运行其中的程序：先让用户确认；取消按 Ok 返回（与 SmartScreen / UAC 中取消一致，不再提示）
        if (!string.IsNullOrEmpty(ext) && IsHighRiskExtension(ext))
        {
            switch (ConfirmExecutable?.Invoke(path) ?? ExecutableOpenChoice.Cancel)
            {
                case ExecutableOpenChoice.Open:
                    break;
                case ExecutableOpenChoice.RevealInFolder:
                    return RevealInFolder(f);
                default:
                    return LocateResult.Ok;
            }
        }

        // RV-D12：外壳 API 不接受超过 MAX_PATH 的路径，改用 8.3 短路径；卷上没有短名称时无法打开，提示改用“在文件夹中显示”。
        // RC-3 之后新收到的文件不会超长，只有接收目录本身很长或更早收到的文件才走到这里。
        if (ShellPath(path) is not { } shellPath)
        {
            return LocateResult.NoHandler;
        }

        // RC-3：短名称的扩展名只保留前 3 个字符（.batx → .BAT），外壳按短扩展名选择程序，绕过上面的确认。
        // 扩展名不同时不打开；同时实测外壳拒绝打开这类文件，返回“没有可打开的应用”，界面提供“在文件夹中显示”
        if (!ReferenceEquals(shellPath, path) && !string.Equals(Path.GetExtension(shellPath), ext, StringComparison.OrdinalIgnoreCase))
        {
            return LocateResult.NoHandler;
        }

        if (ShellOpenOverride is { } open)
        {
            return open(shellPath);
        }

        var info = new ShellExecuteInfo
        {
            Size = Marshal.SizeOf<ShellExecuteInfo>(),
            Mask = SeeMaskNoAsync | SeeMaskFlagNoUi,
            FilePath = shellPath,
            Show = SwShowNormal,
        };

        try
        {
            if (ShellExecuteExW(ref info))
            {
                return LocateResult.Ok;
            }

            // 用短路径打开失败（本机实测为拒绝访问）不代表接收目录无法访问：按“没有可打开的应用”提示改用“在文件夹中显示”
            return ReferenceEquals(shellPath, path)
                ? MapShellExecuteError(Marshal.GetLastPInvokeError(), info.InstApp.ToInt64())
                : LocateResult.NoHandler;
        }
        catch
        {
            return LocateResult.NoHandler;
        }
    }

    /// <summary>
    /// ShellExecuteEx 失败时的错误映射：没有关联程序（ERROR_NO_ASSOCIATION 1155 / SE_ERR_NOASSOC 31）为 NoHandler，
    /// 文件或路径不存在为 NotFound，拒绝访问为 NoAccess，用户取消（例如 SmartScreen 或 UAC）为 Ok（不再提示），其他按 NoHandler 处理。
    /// </summary>
    internal static LocateResult MapShellExecuteError(int win32Error, long instApp)
    {
        switch (win32Error)
        {
            case ErrorNoAssociation:
                return LocateResult.NoHandler;
            case ErrorFileNotFound:
            case ErrorPathNotFound:
                return LocateResult.NotFound;
            case ErrorAccessDenied:
                return LocateResult.NoAccess;
            case ErrorCancelled:
                return LocateResult.Ok;
        }

        return instApp switch
        {
            SeErrNoAssoc or SeErrAssocIncomplete => LocateResult.NoHandler,
            SeErrFileNotFound or SeErrPathNotFound => LocateResult.NotFound,
            SeErrAccessDenied => LocateResult.NoAccess,
            _ => LocateResult.NoHandler,
        };
    }

    public LocateResult RevealInFolder(StoredFileRef f)
    {
        var path = f.Value;
        if (!File.Exists(path))
        {
            return LocateResult.NotFound;
        }

        // RV-D12：外壳 API 不接受超过 MAX_PATH 的路径。拿不到短路径时选中文件做不到，退而打开所在文件夹
        if (ShellPath(path) is not { } shellPath)
        {
            return OpenFolderOf(path);
        }

        path = shellPath;
        try
        {
            var hr = SHParseDisplayName(path, IntPtr.Zero, out var pidl, 0, out _);
            if (hr == 0 && pidl != IntPtr.Zero)
            {
                try
                {
                    var res = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
                    if (res == 0)
                    {
                        return LocateResult.Ok;
                    }
                }
                finally
                {
                    ILFree(pidl);
                }
            }

            // 回退 explorer /select
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            return LocateResult.Ok;
        }
        catch
        {
            return LocateResult.NoAccess;
        }
    }

    /// <summary>外壳 API 能接受的路径上限（MAX_PATH，含结尾的空字符）。</summary>
    internal const int ShellMaxPath = 260;

    /// <summary>
    /// 交给外壳 API 的路径（RV-D12）：不超过 MAX_PATH 时原样返回；更长时返回 8.3 短路径，卷上没有短名称或短路径仍然超长时为 null。
    /// AU-D6 之后能收下完整路径超过 260 个字符的文件，但 ShellExecuteEx、SHParseDisplayName 和 explorer /select 不接受这样的路径。
    /// </summary>
    internal static string? ShellPath(string path)
    {
        if (path.Length < ShellMaxPath)
        {
            return path;
        }

        var extended = FileSystemReceiveStorage.ExtendedPath(path);
        var size = GetShortPathNameW(extended, null, 0);
        if (size == 0)
        {
            return null;
        }

        var buf = new StringBuilder((int)size);
        var n = GetShortPathNameW(extended, buf, size);
        if (n == 0 || n >= size)
        {
            return null;
        }

        var shortPath = buf.ToString();
        if (shortPath.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
        {
            shortPath = @"\\" + shortPath[8..];
        }
        else if (shortPath.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            shortPath = shortPath[4..];
        }

        return shortPath.Length < ShellMaxPath ? shortPath : null;
    }

    /// <summary>打开 <paramref name="path"/> 所在的文件夹（不选中文件）；文件夹路径同样经 <see cref="ShellPath"/>。</summary>
    private static LocateResult OpenFolderOf(string path)
    {
        var folder = Path.GetDirectoryName(path);
        if (folder is null || ShellPath(folder) is not { } shellFolder)
        {
            return LocateResult.NoAccess;
        }

        try
        {
            Process.Start(new ProcessStartInfo(shellFolder) { UseShellExecute = true });
            return LocateResult.Ok;
        }
        catch
        {
            return LocateResult.NoAccess;
        }
    }

    public LocateResult OpenDirectory(DirRef dir)
    {
        var path = storage.ResolvePath(dir);
        if (!Directory.Exists(path))
        {
            return LocateResult.NoAccess;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return LocateResult.Ok;
        }
        catch
        {
            return LocateResult.NoAccess;
        }
    }

    /// <summary><paramref name="extension"/>（含点）是否属于打开即执行的类型：固定列表或当前 PATHEXT 中的扩展名。</summary>
    internal static bool IsHighRiskExtension(string extension)
    {
        if (HighRiskExtensions.Contains(extension))
        {
            return true;
        }

        var pathExt = Environment.GetEnvironmentVariable("PATHEXT");
        return !string.IsNullOrEmpty(pathExt)
            && pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>可执行类文件且文件名含双向控制字符（显示顺序与真实扩展名不一致）。</summary>
    internal static bool IsDisguisedExecutable(string fileName, string extension) =>
        IsHighRiskExtension(extension) && fileName.Any(IsBidiControl);

    /// <summary>会改变文字显示方向的控制字符。AU-L5 之后新收到的文件名中不再含有，旧文件仍可能有。</summary>
    internal static bool IsBidiControl(char c) => FileNameSanitizer.IsBidiControl(c);

    /// <summary>
    /// 扩展名是否有关联的可执行文件。只用于提示，不作为能否打开的依据：默认程序为应用商店应用时这里返回 false，
    /// 但 <see cref="OpenFile"/> 仍可打开。
    /// </summary>
    public static bool HasAssociatedApp(string extension)
    {
        uint len = 0;
        var hr = AssocQueryStringW(AssocfNoTruncate, 2 /* ASSOCSTR_EXECUTABLE */, extension, null, null, ref len);
        if (hr != 1 /* S_FALSE */ && hr != 0)
        {
            return false;
        }

        if (len <= 1)
        {
            return false;
        }

        var sb = new StringBuilder((int)len);
        hr = AssocQueryStringW(AssocfNoTruncate, 2, extension, null, sb, ref len);
        return hr == 0 && sb.Length > 0;
    }

    private const uint AssocfNoTruncate = 0x00000020;
    private const uint SeeMaskNoAsync = 0x00000100;
    private const uint SeeMaskFlagNoUi = 0x00000400;
    private const int SwShowNormal = 1;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorCancelled = 1223;
    private const int ErrorNoAssociation = 1155;
    private const long SeErrFileNotFound = 2;
    private const long SeErrPathNotFound = 3;
    private const long SeErrAccessDenied = 5;
    private const long SeErrAssocIncomplete = 27;
    private const long SeErrNoAssoc = 31;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size;
        public uint Mask;
        public IntPtr Hwnd;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Verb;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? FilePath;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Parameters;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? WorkingDirectory;
        public int Show;
        public IntPtr InstApp;
        public IntPtr IdList;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? ClassName;
        public IntPtr KeyClass;
        public uint HotKey;
        public IntPtr IconOrMonitor;
        public IntPtr ProcessHandle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindingContext, out IntPtr pidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, StringBuilder? lpszShortPath, uint cchBuffer);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(uint flags, uint str, string pszAssoc, string? pszExtra, StringBuilder? pszOut, ref uint pcchOut);
}

/// <summary>用户对“打开可执行类文件”确认框的选择。</summary>
public enum ExecutableOpenChoice
{
    Cancel,
    Open,
    RevealInFolder,
}
