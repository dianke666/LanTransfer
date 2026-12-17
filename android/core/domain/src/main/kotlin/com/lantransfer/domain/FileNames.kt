package com.lantransfer.domain

import java.time.LocalDateTime
import java.util.Locale

/** 接收端文件系统的命名约束（设计 C3.1）：长度上限 ANDROID / IOS 为 255 个 UTF‑8 字节，WINDOWS 为 255 个 UTF‑16 码元。 */
enum class FsProfile { ANDROID, WINDOWS, IOS }

internal object NameText {
    const val MAX_LENGTH = 255

    /** Windows 保留设备名（D1）：COM0–COM9、LPT0–LPT9 与上标数字 ¹ ² ³（U+00B9、U+00B2、U+00B3）、CONIN$、CONOUT$。 */
    private val reserved: Set<String> = run {
        val digits = ('0'..'9').map { it.toString() } + listOf("\u00B9", "\u00B2", "\u00B3")
        (listOf("CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$") + digits.map { "COM$it" } + digits.map { "LPT$it" }).toSet()
    }

    /** 按 profile 计量的长度（前提：不含 Unpaired_Surrogate）。 */
    fun length(s: String, profile: FsProfile): Int = when (profile) {
        FsProfile.WINDOWS -> s.length
        FsProfile.ANDROID, FsProfile.IOS -> utf8Length(s)
    }

    private fun utf8Length(s: String): Int {
        var n = 0
        var i = 0
        while (i < s.length) {
            val c = s[i]
            n += when {
                c.code < 0x80 -> 1
                c.code < 0x800 -> 2
                c.isHighSurrogate() && i + 1 < s.length && s[i + 1].isLowSurrogate() -> { i++; 4 }
                else -> 3
            }
            i++
        }
        return n
    }

    fun fits(s: String, profile: FsProfile) = length(s, profile) <= MAX_LENGTH

    /** 扩展名 = 最后一个 "." 及其后的部分；"." 为首字符或不存在时为空。 */
    fun extensionStart(s: String): Int {
        val i = s.lastIndexOf('.')
        return if (i <= 0) s.length else i
    }

    fun dropLastCodePoint(s: String): String = if (s.isEmpty()) s else s.substring(0, s.offsetByCodePoints(s.length, -1))

    fun codePoints(s: String): Int = s.codePointCount(0, s.length)

    /** 前 [n] 个码点（不足 [n] 个时原样返回）。 */
    fun takeCodePoints(s: String, n: Int): String =
        if (s.codePointCount(0, s.length) <= n) s else s.substring(0, s.offsetByCodePoints(0, n))

    /** 第一个 "." 之前的部分去除末尾空格后，不区分大小写地等于 Windows 保留名。 */
    fun isReserved(s: String): Boolean {
        val dot = s.indexOf('.')
        val head = (if (dot < 0) s else s.substring(0, dot)).trimEnd(' ')
        // 只做 ASCII 大小写折叠（上标数字没有大小写），保证各端结果一致
        return asciiUpper(head) in reserved
    }

    private fun asciiUpper(s: String): String = buildString(s.length) {
        for (c in s) append(if (c in 'a'..'z') c - ('a' - 'A') else c)
    }
}

/** 文件名处理（需求 16.4–16.10，设计 C3.1 的 S0–S2 与 L1–L4）。纯函数，C# 侧同名镜像。 */
object FileNameSanitizer {
    private const val ILLEGAL = "\\/:*?\"<>|"

    /** now = 接收方开始接收该文件时的本地时间，只在需要回退名时使用（16.9）。 */
    fun sanitize(raw: String, profile: FsProfile, now: LocalDateTime): String = trace(raw, profile, now).result

    /** 处理结果与实际改动了名称的步骤（"S0"–"S2"、"L1"–"L4"），供测试向量标注覆盖情况。 */
    data class Trace(val result: String, val steps: Set<String>)

    fun trace(raw: String, profile: FsProfile, now: LocalDateTime): Trace {
        val steps = LinkedHashSet<String>()
        fun note(step: String, before: String, after: String) = after.also { if (it != before) steps += step }
        // S0：每个 Unpaired_Surrogate 替换为 "_"
        val s0 = note("S0", raw, replaceUnpaired(raw))
        // S1：只保留最后一个 "/" 或 "\" 之后的部分；"." 或 ".." 视为空
        val cut = maxOf(s0.lastIndexOf('/'), s0.lastIndexOf('\\'))
        val s1 = note("S1", s0, s0.substring(cut + 1).let { if (it == "." || it == "..") "" else it })
        // S2：非法字符、控制字符与双向控制字符替换为 "_"；记下扩展名 ext₀
        val s2 = note("S2", s1, buildString(s1.length) {
            for (c in s1) append(if (c in ILLEGAL || c.code <= 0x1F || c.code == 0x7F || isBidiControl(c)) '_' else c)
        })
        val ext0 = s2.substring(NameText.extensionStart(s2))
        // L：循环执行 L1–L4 直到一整轮没有变化。每轮开始时，超长的名称先成批截短（AU-M3）。
        // L2 换成“回退名 + ext₀”后名称可能再次超长（ext₀ 未经截短），下一轮开始时同样截短（RV-M1）
        var name = s2
        while (true) {
            val before = name
            name = preShorten(name, profile, ::note)
            if (profile == FsProfile.WINDOWS) name = note("L1", name, name.trimEnd(' ', '.'))
            if (name.isEmpty() || name == "." || name == "..") name = note("L2", name, fallback(now) + ext0)
            if (profile == FsProfile.WINDOWS && NameText.isReserved(name)) name = note("L3", name, "_$name")
            if (!NameText.fits(name, profile)) name = note("L4", name, shortenOnce(name))
            if (name == before) return Trace(name, steps)
        }
    }

    /**
     * 每轮 L 循环开始时把超长名称成批截短（AU-M3）。L 循环每轮的代价与名称长度成正比、每轮只删 1 个码点，
     * 对方发来上百万个字符的名称时要运行数小时。
     * 第一轮之后也要检查（RV-M1）：L1 把截短后的名称整个去掉时，L2 换成“回退名 + ext₀”，ext₀ 是未经截短的原扩展名。
     * L2 之后名称以回退名开头，不会再变成空，此后的处理只取决于当前名称，下面的论证同样成立。
     * 结果与直接运行 L 循环相同：
     * - 名称超过 [PRESHORTEN_CODE_POINTS] 个码点时一定超出上限。L 循环先逐个删除主干末尾的码点，主干剩 1 个码点后再删扩展名末尾；
     *   其间 L1 只去掉末尾的空格和“.”，L3 只看第一个“.”之前的部分，所以从末尾成批删除不改变结果。
     * - Windows 先做一次 L1：它就是第一轮的第一步。扩展名整个被去掉时，主干和扩展名的分界会前移，必须在截短前确定。
     * - 扩展名过长时只保留前 [PRESHORTEN_CODE_POINTS] 个码点，再补一个字母作为结尾。
     *   原扩展名（L1 之后）不以空格或“.”结尾，补字母后同样不会被 L1 提前去掉，主干的删除过程不变。
     *   最终结果只取决于名称前 255 个以内的码点，截掉的部分本来也会被删除。
     * 与原算法的逐个比对见 FileNameSanitizerTest。
     */
    private fun preShorten(s: String, profile: FsProfile, note: (String, String, String) -> String): String {
        if (NameText.codePoints(s) <= PRESHORTEN_CODE_POINTS) return s
        var name = if (profile == FsProfile.WINDOWS) note("L1", s, s.trimEnd(' ', '.')) else s
        val e = NameText.extensionStart(name)
        val stem = NameText.takeCodePoints(name.substring(0, e), PRESHORTEN_CODE_POINTS)
        val fullExt = name.substring(e)
        val ext = if (NameText.codePoints(fullExt) > PRESHORTEN_CODE_POINTS) NameText.takeCodePoints(fullExt, PRESHORTEN_CODE_POINTS) + "x" else fullExt
        name = note("L4", name, stem + ext)
        return name
    }

    /** L4：删除主干末尾 1 个码点；主干只剩 1 个码点时，改为删除扩展名末尾 1 个码点。 */
    private fun shortenOnce(name: String): String {
        val e = NameText.extensionStart(name)
        val stem = name.substring(0, e)
        val ext = name.substring(e)
        return if (NameText.codePoints(stem) > 1) NameText.dropLastCodePoint(stem) + ext else stem + NameText.dropLastCodePoint(ext)
    }

    /** 成批截短的门槛与保留长度：上限 255 的 2 倍，留出足够余量（AU-M3）。 */
    internal const val PRESHORTEN_CODE_POINTS = 2 * NameText.MAX_LENGTH

    /**
     * 会改变文字显示方向的控制字符：U+061C、U+200E、U+200F、U+202A–U+202E、U+2066–U+2069（16.5，AU-L5）。
     * 文件名中含有它们时，“invoice\u202Efdp.exe” 会显示成 “invoiceexe.pdf”。
     */
    fun isBidiControl(c: Char): Boolean =
        c == '\u061C' || c == '\u200E' || c == '\u200F' || c in '\u202A'..'\u202E' || c in '\u2066'..'\u2069'

    /** 显示对端提供的文件名时使用：双向控制字符替换为 "_"，与保存时的处理一致（AU-L5）。 */
    fun displayName(name: String): String =
        if (name.none(::isBidiControl)) name else buildString(name.length) { for (c in name) append(if (isBidiControl(c)) '_' else c) }

    /** 回退名 file_YYYYMMDD_HHMMSS。 */
    fun fallback(now: LocalDateTime): String = String.format(
        Locale.ROOT, "file_%04d%02d%02d_%02d%02d%02d", now.year, now.monthValue, now.dayOfMonth, now.hour, now.minute, now.second,
    )

    private fun replaceUnpaired(s: String): String = buildString(s.length) {
        var i = 0
        while (i < s.length) {
            val c = s[i]
            if (c.isHighSurrogate() && i + 1 < s.length && s[i + 1].isLowSurrogate()) {
                append(c).append(s[i + 1])
                i += 2
                continue
            }
            append(if (c.isSurrogate()) '_' else c)
            i++
        }
    }
}

/** 重名处理（需求 16.11）：返回 name 本身，或追加最小 " (n)" 后的名称。 */
object NameCollisionResolver {
    /** [exists] 由 ReceiveStorage 提供（WINDOWS 下不区分大小写）。 */
    fun resolve(name: String, profile: FsProfile, exists: (String) -> Boolean, startAt: Int = 1): String {
        require(startAt >= 1) { "startAt must be >= 1" }
        if (!exists(name)) return name
        val e = NameText.extensionStart(name)
        val stem = name.substring(0, e)
        val ext = name.substring(e)
        var n = startAt
        while (true) {
            val candidate = candidate(stem, ext, n, profile)
            if (!exists(candidate)) return candidate
            n++
        }
    }

    /** 主干′ + " (n)" + 扩展名：主干′ 是满足长度上限的最长主干前缀（至少 1 个码点），仍超限时按 16.8 截断扩展名。 */
    internal fun candidate(stem: String, ext: String, n: Int, profile: FsProfile): String {
        val suffix = " ($n)"
        var s = stem
        while (NameText.codePoints(s) > 1 && !NameText.fits(s + suffix + ext, profile)) s = NameText.dropLastCodePoint(s)
        var x = ext
        while (x.isNotEmpty() && !NameText.fits(s + suffix + x, profile)) x = NameText.dropLastCodePoint(x)
        return s + suffix + x
    }
}
