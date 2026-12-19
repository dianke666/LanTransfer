using System.Globalization;
using System.Text;

namespace LanTransfer.Domain;

/// <summary>接收端文件系统的命名约束（设计 C3.1）：长度上限 Android / iOS 为 255 个 UTF‑8 字节，Windows 为 255 个 UTF‑16 码元。</summary>
public enum FsProfile
{
    Android,
    Windows,
    Ios,
}

internal static class NameText
{
    public const int MaxLength = 255;

    private static readonly string[] ReservedDigits = ["0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "\u00B9", "\u00B2", "\u00B3"];

    /// <summary>Windows 保留设备名（D1）：COM0–COM9、LPT0–LPT9 与上标数字 ¹ ² ³（U+00B9、U+00B2、U+00B3）、CONIN$、CONOUT$。</summary>
    private static readonly HashSet<string> Reserved =
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", .. ReservedDigits.Select(d => "COM" + d), .. ReservedDigits.Select(d => "LPT" + d)];

    /// <summary>按 profile 计量的长度（前提：不含 Unpaired_Surrogate）。</summary>
    public static int Length(string s, FsProfile profile) => profile == FsProfile.Windows ? s.Length : Encoding.UTF8.GetByteCount(s);

    public static bool Fits(string s, FsProfile profile, int maxLength = MaxLength) => Length(s, profile) <= maxLength;

    /// <summary>扩展名 = 最后一个 "." 及其后的部分；"." 为首字符或不存在时为空。</summary>
    public static int ExtensionStart(string s)
    {
        var i = s.LastIndexOf('.');
        return i <= 0 ? s.Length : i;
    }

    public static string DropLastCodePoint(string s)
    {
        if (s.Length == 0)
        {
            return s;
        }

        var n = s.Length >= 2 && char.IsLowSurrogate(s[^1]) && char.IsHighSurrogate(s[^2]) ? 2 : 1;
        return s[..^n];
    }

    public static int CodePoints(string s)
    {
        var n = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                i++;
            }

            n++;
        }

        return n;
    }

    /// <summary>前 <paramref name="n"/> 个码点（不足 <paramref name="n"/> 个时原样返回）。</summary>
    public static string TakeCodePoints(string s, int n)
    {
        var count = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (count == n)
            {
                return s[..i];
            }

            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                i++;
            }

            count++;
        }

        return s;
    }

    /// <summary>第一个 "." 之前的部分去除末尾空格后，不区分大小写地等于 Windows 保留名。</summary>
    public static bool IsReserved(string s)
    {
        var dot = s.IndexOf('.', StringComparison.Ordinal);
        var head = (dot < 0 ? s : s[..dot]).TrimEnd(' ');
        // 只做 ASCII 大小写折叠（上标数字没有大小写），保证各端结果一致
        return Reserved.Contains(AsciiUpper(head));
    }

    private static string AsciiUpper(string s) => string.Create(s.Length, s, static (dst, src) =>
    {
        for (var i = 0; i < src.Length; i++)
        {
            var c = src[i];
            dst[i] = c is >= 'a' and <= 'z' ? (char)(c - ('a' - 'A')) : c;
        }
    });
}

/// <summary>文件名处理（需求 16.4–16.10，设计 C3.1 的 S0–S2 与 L1–L4），与 Kotlin 侧 <c>FileNameSanitizer</c> 对应。</summary>
public static class FileNameSanitizer
{
    private const string Illegal = "\\/:*?\"<>|";

    /// <summary><paramref name="now"/> = 接收方开始接收该文件时的本地时间，只在需要回退名时使用（16.9）。</summary>
    public static string Sanitize(string raw, FsProfile profile, DateTime now)
    {
        // S0：每个 Unpaired_Surrogate 替换为 "_"
        var s0 = ReplaceUnpaired(raw);

        // S1：只保留最后一个 "/" 或 "\" 之后的部分；"." 或 ".." 视为空
        var cut = Math.Max(s0.LastIndexOf('/'), s0.LastIndexOf('\\'));
        var s1 = s0[(cut + 1)..];
        if (s1 is "." or "..")
        {
            s1 = string.Empty;
        }

        // S2：非法字符、控制字符与双向控制字符替换为 "_"；记下扩展名 ext₀
        var sb = new StringBuilder(s1.Length);
        foreach (var c in s1)
        {
            sb.Append(Illegal.Contains(c, StringComparison.Ordinal) || c <= 0x1F || c == 0x7F || IsBidiControl(c) ? '_' : c);
        }

        var s2 = sb.ToString();
        var ext0 = s2[NameText.ExtensionStart(s2)..];

        // L：循环执行 L1–L4 直到一整轮没有变化。每轮开始时，超长的名称先成批截短（AU-M3）。
        // L2 换成“回退名 + ext₀”后名称可能再次超长（ext₀ 未经截短），下一轮开始时同样截短（RV-M1）
        var name = s2;
        while (true)
        {
            var before = name;
            name = PreShorten(name, profile);
            if (profile == FsProfile.Windows)
            {
                name = name.TrimEnd(' ', '.'); // L1
            }

            if (name is "" or "." or "..")
            {
                name = Fallback(now) + ext0; // L2
            }

            if (profile == FsProfile.Windows && NameText.IsReserved(name))
            {
                name = "_" + name; // L3
            }

            if (!NameText.Fits(name, profile))
            {
                name = ShortenOnce(name); // L4
            }

            if (name == before)
            {
                return name;
            }
        }
    }

    /// <summary>成批截短的门槛与保留长度：上限 255 的 2 倍，留出足够余量（AU-M3）。</summary>
    internal const int PreshortenCodePoints = 2 * NameText.MaxLength;

    /// <summary>
    /// 每轮 L 循环开始时把超长名称成批截短（AU-M3、RV-M1），结果与直接运行 L 循环相同，论证见 Kotlin 侧 <c>FileNameSanitizer.preShorten</c>。
    /// L 循环每轮的代价与名称长度成正比、每轮只删 1 个码点，对方发来上百万个字符的名称时要运行数小时。
    /// </summary>
    private static string PreShorten(string s, FsProfile profile)
    {
        if (NameText.CodePoints(s) <= PreshortenCodePoints)
        {
            return s;
        }

        var name = profile == FsProfile.Windows ? s.TrimEnd(' ', '.') : s; // L1：第一轮的第一步
        var e = NameText.ExtensionStart(name);
        var stem = NameText.TakeCodePoints(name[..e], PreshortenCodePoints);
        var ext = name[e..];
        if (NameText.CodePoints(ext) > PreshortenCodePoints)
        {
            // 补一个字母作为结尾，避免截短后的扩展名以空格结尾、被 L1 提前去掉
            ext = NameText.TakeCodePoints(ext, PreshortenCodePoints) + "x";
        }

        return stem + ext;
    }

    /// <summary>
    /// 会改变文字显示方向的控制字符：U+061C、U+200E、U+200F、U+202A–U+202E、U+2066–U+2069（16.5，AU-L5）。
    /// 文件名中含有它们时，“invoice\u202Efdp.exe” 会显示成 “invoiceexe.pdf”。
    /// </summary>
    public static bool IsBidiControl(char c) =>
        c is '\u061C' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    /// <summary>显示对端提供的文件名时使用：双向控制字符替换为 "_"，与保存时的处理一致（AU-L5）。</summary>
    public static string DisplayName(string name)
    {
        if (!name.Any(IsBidiControl))
        {
            return name;
        }

        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(IsBidiControl(c) ? '_' : c);
        }

        return sb.ToString();
    }

    /// <summary>回退名 file_YYYYMMDD_HHMMSS。</summary>
    public static string Fallback(DateTime now) => "file_" + now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

    /// <summary>L4：删除主干末尾 1 个码点；主干只剩 1 个码点时，改为删除扩展名末尾 1 个码点。</summary>
    private static string ShortenOnce(string name)
    {
        var e = NameText.ExtensionStart(name);
        var stem = name[..e];
        var ext = name[e..];
        return NameText.CodePoints(stem) > 1 ? NameText.DropLastCodePoint(stem) + ext : stem + NameText.DropLastCodePoint(ext);
    }

    private static string ReplaceUnpaired(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                sb.Append(c).Append(s[i + 1]);
                i++;
                continue;
            }

            sb.Append(char.IsSurrogate(c) ? '_' : c);
        }

        return sb.ToString();
    }
}

/// <summary>重名处理（需求 16.11），与 Kotlin 侧 <c>NameCollisionResolver</c> 对应。</summary>
public static class NameCollisionResolver
{
    /// <summary>
    /// 返回 name 本身，或追加最小 " (n)" 后的名称；<paramref name="exists"/> 由 ReceiveStorage 提供（Windows 下不区分大小写）。
    /// <paramref name="maxLength"/> 小于 255 时候选名称按它截短（RC-3：Windows 上完整路径不超过 259 个字符）。
    /// </summary>
    public static string Resolve(string name, FsProfile profile, Func<string, bool> exists, int startAt = 1, int maxLength = NameText.MaxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(startAt, 1);
        if (!exists(name))
        {
            return name;
        }

        var e = NameText.ExtensionStart(name);
        var stem = name[..e];
        var ext = name[e..];
        for (var n = startAt; ; n++)
        {
            var candidate = Candidate(stem, ext, n, profile, maxLength);
            if (!exists(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>主干′ + " (n)" + 扩展名：主干′ 是满足长度上限的最长主干前缀（至少 1 个码点），仍超限时按 16.8 截断扩展名。</summary>
    internal static string Candidate(string stem, string ext, int n, FsProfile profile, int maxLength = NameText.MaxLength) =>
        FitParts(stem, string.Create(CultureInfo.InvariantCulture, $" ({n})"), ext, profile, maxLength);

    /// <summary>
    /// 把已清理的名称截短到 <paramref name="maxLength"/> 以内（RC-3）：先截主干（至少保留 1 个码点），仍超限时再截扩展名。
    /// 截短后成为 Windows 保留名时在前面加 “_” 再截一次。名称本来就不超限时原样返回。
    /// </summary>
    public static string Fit(string name, FsProfile profile, int maxLength)
    {
        if (NameText.Fits(name, profile, maxLength))
        {
            return name;
        }

        var e = NameText.ExtensionStart(name);
        var r = FitParts(name[..e], string.Empty, name[e..], profile, maxLength);
        if (profile == FsProfile.Windows && NameText.IsReserved(r))
        {
            r = FitParts("_" + name[..e], string.Empty, name[e..], profile, maxLength);
        }

        return r;
    }

    private static string FitParts(string stem, string suffix, string ext, FsProfile profile, int maxLength)
    {
        var s = stem;
        while (NameText.CodePoints(s) > 1 && !NameText.Fits(s + suffix + ext, profile, maxLength))
        {
            s = NameText.DropLastCodePoint(s);
        }

        var x = ext;
        while (x.Length > 0 && !NameText.Fits(s + suffix + x, profile, maxLength))
        {
            x = NameText.DropLastCodePoint(x);
        }

        return s + suffix + x;
    }
}
