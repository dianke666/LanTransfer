using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using LanTransfer.Domain;
using LanTransfer.Engine.Ports;
using LanTransfer.Platform.Windows.Files;

namespace LanTransfer.Platform.Windows.SystemServices;

/// <summary>
/// Windows 文件定位与打开（设计 C5.4、需求 19.1、19.4–19.7、19.11）：
/// 使用 AssocQueryString 检查扩展名关联后通过 ShellExecute 打开文件，用 SHOpenFolderAndSelectItems 在资源管理器中选中文件。
/// </summary>
public sealed class ShellFileLocator(FileSystemReceiveStorage storage) : IFileLocator
{
    /// <summary>
    /// 打开即会执行代码的扩展名（另加 PATHEXT 中的扩展名）。局域网内是可信设备，这类文件正常可以直接打开；
    /// 只有文件名中含双向控制字符（如 “invoice” + U+202E + “fdp.exe” 会显示成 “invoiceexe.pdf”）时才视为伪装，
    /// 不直接打开，按“没有可打开的应用”处理，由界面提供“在文件夹中显示”。
    /// </summary>
    private static readonly HashSet<string> HighRiskExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".pif", ".bat", ".cmd", ".scr", ".cpl", ".msi", ".msp", ".mst",
        ".lnk", ".url", ".scf", ".hta", ".js", ".jse", ".vbs", ".vbe", ".wsf", ".wsh",
        ".ps1", ".psm1", ".jar", ".appref-ms", ".settingcontent-ms", ".library-ms", ".search-ms",
        ".application", ".reg", ".inf", ".chm",
        ".msc", ".vb", ".ws", ".wsc", ".sct", ".psd1", ".ps1xml", ".gadget", ".diagcab",
    };

    public LocateResult OpenFile(StoredFileRef f, string mime)
    {
        var path = f.Value;
        if (!File.Exists(path))
        {
            return LocateResult.NotFound;
        }

        // Windows 打开文件时忽略名称末尾的点和空格
        var ext = Path.GetExtension(path.TrimEnd('.', ' '));
        if (string.IsNullOrEmpty(ext) || IsDisguisedExecutable(Path.GetFileName(path), ext) || !HasAssociatedApp(ext))
        {
            return LocateResult.NoHandler;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            return LocateResult.Ok;
        }
        catch
        {
            return LocateResult.NoHandler;
        }
    }

    public LocateResult RevealInFolder(StoredFileRef f)
    {
        var path = f.Value;
        if (!File.Exists(path))
        {
            return LocateResult.NotFound;
        }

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

    /// <summary>U+061C、U+200E、U+200F、U+202A–U+202E、U+2066–U+2069：会改变文字显示方向的控制字符。</summary>
    internal static bool IsBidiControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    public static bool HasAssociatedApp(string extension)
    {
        uint len = 0;
        var hr = AssocQueryStringW(0x00000040 /* ASSOCF_NOTRUNCATE */, 2 /* ASSOCSTR_EXECUTABLE */, extension, null, null, ref len);
        if (hr != 1 /* S_FALSE */ && hr != 0)
        {
            return false;
        }

        if (len <= 1)
        {
            return false;
        }

        var sb = new StringBuilder((int)len);
        hr = AssocQueryStringW(0x00000040, 2, extension, null, sb, ref len);
        return hr == 0 && sb.Length > 0;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindingContext, out IntPtr pidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(uint flags, uint str, string pszAssoc, string? pszExtra, StringBuilder? pszOut, ref uint pcchOut);
}
