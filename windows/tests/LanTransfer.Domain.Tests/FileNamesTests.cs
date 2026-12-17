using System.Globalization;
using System.Text;
using LanTransfer.Testing;
using Xunit;

namespace LanTransfer.Domain.Tests;

/// <summary>文件名处理的示例测试与 filename-sanitizer.json 一致性测试（任务 8.3），与 Kotlin 侧 FileNamesTest 对应。</summary>
public sealed class FileNamesTests
{
    private static readonly DateTime Now = new(2025, 1, 1, 9, 30, 5, DateTimeKind.Unspecified);

    private static string A(string s) => FileNameSanitizer.Sanitize(s, FsProfile.Android, Now);

    private static string W(string s) => FileNameSanitizer.Sanitize(s, FsProfile.Windows, Now);

    [Fact]
    public void Boundary_examples()
    {
        Assert.Equal("_con.txt", W("con.txt"));
        Assert.Equal("con.txt", A("con.txt"));
        Assert.Equal("_Nul.tar.gz", W("Nul.tar.gz"));
        Assert.Equal("_COM1", W("COM1"));
        Assert.Equal("_CON .txt", W("CON .txt"));
        Assert.Equal("_Com0.txt", W("Com0.txt"));
        Assert.Equal("_lpt0", W("lpt0"));
        Assert.Equal("_COM\u00B9.txt", W("COM\u00B9.txt"));
        Assert.Equal("_lpt\u00B2 .log", W("lpt\u00B2 .log"));
        Assert.Equal("_LPT\u00B3", W("LPT\u00B3"));
        Assert.Equal("_conin$", W("conin$"));
        Assert.Equal("_CONOUT$.txt", W("CONOUT$.txt"));
        Assert.Equal("COM0", A("COM0"));
        Assert.Equal("COM10.txt", W("COM10.txt"));
        Assert.Equal("COM\u2074", W("COM\u2074"));
        Assert.Equal("CONIN.txt", W("CONIN.txt"));
        Assert.Equal("file_20250101_093005", A(".."));
        Assert.Equal("b", W("a/../b"));
        Assert.Equal("report", W("report."));
        Assert.Equal("report.", A("report."));
        Assert.Equal(new string('中', 85), A(new string('中', 85)));
        var longName = A(new string('中', 86) + ".txt");
        Assert.EndsWith(".txt", longName, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(longName) <= 255);
        Assert.Equal("file_20250101_093005.txt", W("file_20250101_093005.txt"));
        Assert.Equal("a_b_c_d_e_f_g_h.txt", W("a<b>c:d\"e|f?g*h.txt"));
        Assert.Equal("a_b.txt", A("a\uD800b.txt"));
        Assert.Equal("file_20250101_093005", W("..."));
    }

    [Fact]
    public void Collisions_take_the_smallest_index_and_truncate_the_stem()
    {
        var taken = new HashSet<string> { "a.txt", "a (1).txt", "a (2).txt" };
        Assert.Equal("a (3).txt", NameCollisionResolver.Resolve("a.txt", FsProfile.Android, taken.Contains));
        Assert.Equal("b.txt", NameCollisionResolver.Resolve("b.txt", FsProfile.Android, taken.Contains));
        Assert.Equal("a (5).txt", NameCollisionResolver.Resolve("a.txt", FsProfile.Android, taken.Contains, startAt: 5));
        var longName = new string('x', 251) + ".txt";
        var r = NameCollisionResolver.Resolve(longName, FsProfile.Windows, s => s == longName);
        Assert.Equal(new string('x', 247) + " (1).txt", r);
        Assert.Equal(255, r.Length);
    }

    [Fact]
    public void Vectors_match_both_profiles_and_cover_every_step()
    {
        var vectors = TestVectors.Vectors("filename-sanitizer.json");
        var steps = new HashSet<string>();
        foreach (var v in vectors)
        {
            var input = v.Optional("input")?.GetString() ?? string.Concat(v.Str("input_utf16").Chunk(4).Select(c => (char)int.Parse(new string(c), NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
            var now = DateTime.ParseExact(v.Str("now"), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
            Assert.Equal(v.Str("android"), FileNameSanitizer.Sanitize(input, FsProfile.Android, now));
            Assert.Equal(v.Str("windows"), FileNameSanitizer.Sanitize(input, FsProfile.Windows, now));
            foreach (var profile in v.GetProperty("steps").EnumerateObject())
            {
                steps.UnionWith(profile.Value.EnumerateArray().Select(e => e.GetString()!));
            }
        }

        Assert.Subset(steps, new HashSet<string> { "S0", "S1", "S2", "L1", "L2", "L3", "L4" });
        var inputs = vectors.Select(v => v.Optional("input")?.GetString()).OfType<string>().ToHashSet();
        Assert.Subset(inputs, new HashSet<string> { "con.txt", "Nul.tar.gz", "COM1", "CON .txt", "..", "a/../b", "report.", new string('中', 85), "file_20250101_093005.txt" });

        // D1 补充的保留名
        Assert.Subset(inputs, new HashSet<string> { "COM0", "lpt0.log", "COM\u00B9.txt", "com\u00B2.log", "LPT\u00B3", "CONIN$", "conout$.txt" });
    }

    // ---- AU-M3：超长名称成批截短 ----

    /// <summary>原来的 L 循环（逐个删除码点），作为对照；输入不含 S0–S2 会改动的字符。</summary>
    private static string ReferenceLoop(string s2, FsProfile profile)
    {
        var ext0 = s2[NameText.ExtensionStart(s2)..];
        var name = s2;
        while (true)
        {
            var before = name;
            if (profile == FsProfile.Windows)
            {
                name = name.TrimEnd(' ', '.');
            }

            if (name is "" or "." or "..")
            {
                name = FileNameSanitizer.Fallback(Now) + ext0;
            }

            if (profile == FsProfile.Windows && NameText.IsReserved(name))
            {
                name = "_" + name;
            }

            if (!NameText.Fits(name, profile))
            {
                var e = NameText.ExtensionStart(name);
                var stem = name[..e];
                var ext = name[e..];
                name = NameText.CodePoints(stem) > 1 ? NameText.DropLastCodePoint(stem) + ext : stem + NameText.DropLastCodePoint(ext);
            }

            if (name == before)
            {
                return name;
            }
        }
    }

    [Fact]
    public void AU_M3_long_names_give_the_same_result_as_removing_code_points_one_by_one()
    {
        var rnd = new Random(20261217);
        string[] pool = ["a", "Z", " ", ".", "中", "\uD83D\uDE00", "C", "O", "N", "1", "é"];
        string[] heads = ["", "CON", "con ", "LPT1", "COM\u00B9", ".", " "];
        string Piece(int n)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < n; i++)
            {
                sb.Append(pool[rnd.Next(pool.Length)]);
            }

            return sb.ToString();
        }

        static string Run(int n, string c) => string.Concat(Enumerable.Repeat(c, n));

        for (var round = 0; round < 400; round++)
        {
            var stem = heads[rnd.Next(heads.Length)] + rnd.Next(4) switch
            {
                0 => Piece(rnd.Next(400, 1600)),
                1 => Run(rnd.Next(400, 1200), " ") + Piece(rnd.Next(0, 5)),
                2 => Piece(rnd.Next(0, 3)) + Run(rnd.Next(500, 1500), "中"),
                _ => Piece(rnd.Next(0, 300)),
            };
            var ext = rnd.Next(5) switch
            {
                0 => string.Empty,
                1 => ".txt",
                2 => "." + Run(rnd.Next(400, 1200), " ") + Piece(rnd.Next(0, 3)),
                3 => "." + Piece(rnd.Next(200, 1400)).Replace('.', '_'),
                _ => "." + Piece(rnd.Next(0, 20)).Replace('.', '_') + Run(rnd.Next(0, 700), "."),
            };
            var name = stem + ext;
            foreach (var p in new[] { FsProfile.Android, FsProfile.Windows })
            {
                Assert.Equal(ReferenceLoop(name, p), FileNameSanitizer.Sanitize(name, p, Now));
            }
        }
    }

    [Fact]
    public void AU_M3_a_name_with_a_million_characters_is_handled_within_two_seconds_and_fits()
    {
        var huge = new string('中', 1_000_000) + "." + new string('e', 1_000_000);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var a = A(huge);
        var w = W(huge);
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");
        Assert.True(NameText.Fits(a, FsProfile.Android));
        Assert.True(NameText.Fits(w, FsProfile.Windows));
        Assert.Equal(ReferenceLoop("中." + new string('e', 600), FsProfile.Android), a);
    }

    // RV-M1：L1 把成批截短后的名称整个去掉时，L2 换成“回退名 + 原始扩展名”，扩展名可能很长，要再次成批截短
    [Fact]
    public void RV_M1_a_name_that_falls_back_with_a_huge_extension_is_handled_quickly_and_matches_the_reference()
    {
        static string Crafted(int n) => " ." + new string(' ', 300) + new string('b', n);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var w = W(Crafted(200_000));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2_000, $"took {sw.ElapsedMilliseconds} ms");
        Assert.Equal(ReferenceLoop(Crafted(2_000), FsProfile.Windows), w);

        foreach (var n in new[] { 0, 1, 209, 210, 600, 3_000 })
        {
            foreach (var spaces in new[] { 0, 1, 254, 300, 700 })
            {
                var name = " ." + new string(' ', spaces) + new string('b', n);
                Assert.Equal(ReferenceLoop(name, FsProfile.Windows), W(name));
                Assert.Equal(ReferenceLoop(name, FsProfile.Android), A(name));
            }
        }
    }

    [Fact]
    public void AU_L5_bidi_controls_become_underscores_display_matches_and_sanitizing_twice_is_stable()
    {
        char[] bidi = ['\u061C', '\u200E', '\u200F', '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069'];
        foreach (var c in bidi)
        {
            Assert.True(FileNameSanitizer.IsBidiControl(c));
            var raw = $"a{c}b.txt";
            Assert.Equal("a_b.txt", A(raw));
            Assert.Equal("a_b.txt", W(raw));
            Assert.Equal(A(raw), A(A(raw)));
            Assert.Equal(W(raw), W(W(raw)));
            Assert.Equal("a_b.txt", FileNameSanitizer.DisplayName(raw));
        }

        Assert.False(FileNameSanitizer.IsBidiControl('\u200D'));
        Assert.False(FileNameSanitizer.IsBidiControl('\u2065'));
        Assert.False(FileNameSanitizer.IsBidiControl('\u202F'));
        Assert.Equal("报告.pdf", FileNameSanitizer.DisplayName("报告.pdf"));
    }
}
