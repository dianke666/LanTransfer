package com.lantransfer.domain

import com.lantransfer.testing.TestVectors
import com.lantransfer.testing.string
import io.kotest.core.spec.style.FunSpec
import io.kotest.matchers.collections.shouldContainAll
import io.kotest.matchers.shouldBe
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import java.time.LocalDateTime

/** 文件名处理的示例测试与 filename-sanitizer.json 一致性测试（任务 8.3）。 */
class FileNamesTest : FunSpec({
    val now = LocalDateTime.of(2025, 1, 1, 9, 30, 5)
    fun a(s: String) = FileNameSanitizer.sanitize(s, FsProfile.ANDROID, now)
    fun w(s: String) = FileNameSanitizer.sanitize(s, FsProfile.WINDOWS, now)

    test("边界示例") {
        w("con.txt") shouldBe "_con.txt"
        a("con.txt") shouldBe "con.txt"
        w("Nul.tar.gz") shouldBe "_Nul.tar.gz"
        w("COM1") shouldBe "_COM1"
        w("CON .txt") shouldBe "_CON .txt"
        w("Com0.txt") shouldBe "_Com0.txt"
        w("lpt0") shouldBe "_lpt0"
        w("COM\u00B9.txt") shouldBe "_COM\u00B9.txt"
        w("lpt\u00B2 .log") shouldBe "_lpt\u00B2 .log"
        w("LPT\u00B3") shouldBe "_LPT\u00B3"
        w("conin$") shouldBe "_conin$"
        w("CONOUT$.txt") shouldBe "_CONOUT$.txt"
        a("COM0") shouldBe "COM0"
        w("COM10.txt") shouldBe "COM10.txt"
        w("COM\u2074") shouldBe "COM\u2074"
        w("CONIN.txt") shouldBe "CONIN.txt"
        a("..") shouldBe "file_20250101_093005"
        w("a/../b") shouldBe "b"
        w("report.") shouldBe "report"
        a("report.") shouldBe "report."
        a("中".repeat(85)) shouldBe "中".repeat(85)
        a("中".repeat(86) + ".txt").let { it.endsWith(".txt") && it.encodeToByteArray().size <= 255 } shouldBe true
        w("file_20250101_093005.txt") shouldBe "file_20250101_093005.txt"
        w("a<b>c:d\"e|f?g*h.txt") shouldBe "a_b_c_d_e_f_g_h.txt"
        a("a\uD800b.txt") shouldBe "a_b.txt"
        w("...") shouldBe "file_20250101_093005"
    }

    test("重名取最小序号，超长时截断主干") {
        val taken = setOf("a.txt", "a (1).txt", "a (2).txt")
        NameCollisionResolver.resolve("a.txt", FsProfile.ANDROID, { it in taken }) shouldBe "a (3).txt"
        NameCollisionResolver.resolve("b.txt", FsProfile.ANDROID, { it in taken }) shouldBe "b.txt"
        NameCollisionResolver.resolve("a.txt", FsProfile.ANDROID, { it in taken }, startAt = 5) shouldBe "a (5).txt"
        val long = "x".repeat(251) + ".txt"
        val r = NameCollisionResolver.resolve(long, FsProfile.WINDOWS, { it == long })
        r shouldBe "x".repeat(247) + " (1).txt"
        r.length shouldBe 255
    }

    test("filename-sanitizer.json：两套期望输出逐条一致，并覆盖每个处理步骤与边界示例") {
        val vectors = TestVectors.vectors("filename-sanitizer.json")
        val steps = HashSet<String>()
        vectors.forEach { v ->
            val input = v["input"]?.jsonPrimitive?.content ?: v.string("input_utf16").chunked(4).map { it.toInt(16).toChar() }.joinToString("")
            val t = LocalDateTime.parse(v.string("now"))
            FileNameSanitizer.sanitize(input, FsProfile.ANDROID, t) shouldBe v.string("android")
            FileNameSanitizer.sanitize(input, FsProfile.WINDOWS, t) shouldBe v.string("windows")
            v.getValue("steps").jsonObject.values.forEach { arr -> arr.jsonArray.forEach { steps += it.jsonPrimitive.content } }
        }
        steps shouldContainAll listOf("S0", "S1", "S2", "L1", "L2", "L3", "L4")
        vectors.mapNotNull { it["input"]?.jsonPrimitive?.content } shouldContainAll listOf(
            "con.txt", "Nul.tar.gz", "COM1", "CON .txt", "..", "a/../b", "report.", "中".repeat(85), "file_20250101_093005.txt",
            // D1 补充的保留名
            "COM0", "lpt0.log", "COM\u00B9.txt", "com\u00B2.log", "LPT\u00B3", "CONIN$", "conout$.txt",
        )
    }

    // ---- AU-M3：超长名称成批截短 ----

    /** 原来的 L 循环（逐个删除码点），作为对照；输入不含 S0–S2 会改动的字符。 */
    fun referenceLoop(s2: String, profile: FsProfile): String {
        val ext0 = s2.substring(NameText.extensionStart(s2))
        var name = s2
        while (true) {
            val before = name
            if (profile == FsProfile.WINDOWS) name = name.trimEnd(' ', '.')
            if (name.isEmpty() || name == "." || name == "..") name = FileNameSanitizer.fallback(now) + ext0
            if (profile == FsProfile.WINDOWS && NameText.isReserved(name)) name = "_$name"
            if (!NameText.fits(name, profile)) {
                val e = NameText.extensionStart(name)
                val stem = name.substring(0, e)
                val ext = name.substring(e)
                name = if (NameText.codePoints(stem) > 1) NameText.dropLastCodePoint(stem) + ext else stem + NameText.dropLastCodePoint(ext)
            }
            if (name == before) return name
        }
    }

    test("AU-M3：超长名称的处理结果与逐个删除码点的原算法相同") {
        val rnd = kotlin.random.Random(20261217)
        val pool = listOf("a", "Z", " ", ".", "中", "\uD83D\uDE00", "C", "O", "N", "1", "é")
        val heads = listOf("", "CON", "con ", "LPT1", "COM\u00B9", ".", " ")
        repeat(400) {
            fun piece(n: Int) = buildString { repeat(n) { append(pool[rnd.nextInt(pool.size)]) } }
            fun run(n: Int, c: String) = c.repeat(n)
            val stem = heads[rnd.nextInt(heads.size)] + when (rnd.nextInt(4)) {
                0 -> piece(rnd.nextInt(400, 1600))
                1 -> run(rnd.nextInt(400, 1200), " ") + piece(rnd.nextInt(0, 5))
                2 -> piece(rnd.nextInt(0, 3)) + run(rnd.nextInt(500, 1500), "中")
                else -> piece(rnd.nextInt(0, 300))
            }
            val ext = when (rnd.nextInt(5)) {
                0 -> ""
                1 -> ".txt"
                2 -> "." + run(rnd.nextInt(400, 1200), " ") + piece(rnd.nextInt(0, 3))
                3 -> "." + piece(rnd.nextInt(200, 1400)).replace(".", "_")
                else -> "." + piece(rnd.nextInt(0, 20)).replace(".", "_") + run(rnd.nextInt(0, 700), ".")
            }
            val name = stem + ext
            for (p in listOf(FsProfile.ANDROID, FsProfile.WINDOWS)) {
                FileNameSanitizer.sanitize(name, p, now) shouldBe referenceLoop(name, p)
            }
        }
    }

    test("AU-M3：上百万个字符的名称在 2 秒内处理完，结果不超过上限") {
        val huge = "中".repeat(1_000_000) + "." + "e".repeat(1_000_000)
        val started = System.nanoTime()
        val a = FileNameSanitizer.sanitize(huge, FsProfile.ANDROID, now)
        val w = FileNameSanitizer.sanitize(huge, FsProfile.WINDOWS, now)
        val ms = (System.nanoTime() - started) / 1_000_000
        (ms < 2_000) shouldBe true
        NameText.fits(a, FsProfile.ANDROID) shouldBe true
        NameText.fits(w, FsProfile.WINDOWS) shouldBe true
        a shouldBe referenceLoop("中" + "." + "e".repeat(600), FsProfile.ANDROID)
    }

    // RV-M1：L1 把成批截短后的名称整个去掉时，L2 换成“回退名 + 原始扩展名”，扩展名可能很长，要再次成批截短
    test("RV-M1：回退名带超长扩展名时同样很快处理完，结果与原算法相同") {
        fun crafted(n: Int) = " ." + " ".repeat(300) + "b".repeat(n)
        val started = System.nanoTime()
        val w = FileNameSanitizer.sanitize(crafted(200_000), FsProfile.WINDOWS, now)
        val ms = (System.nanoTime() - started) / 1_000_000
        (ms < 2_000) shouldBe true
        w shouldBe referenceLoop(crafted(2_000), FsProfile.WINDOWS)
        for (n in listOf(0, 1, 209, 210, 600, 3_000)) {
            for (spaces in listOf(0, 1, 254, 300, 700)) {
                val name = " ." + " ".repeat(spaces) + "b".repeat(n)
                FileNameSanitizer.sanitize(name, FsProfile.WINDOWS, now) shouldBe referenceLoop(name, FsProfile.WINDOWS)
                FileNameSanitizer.sanitize(name, FsProfile.ANDROID, now) shouldBe referenceLoop(name, FsProfile.ANDROID)
            }
        }
    }

    test("AU-L5：双向控制字符保存时替换为下划线，显示名称与保存结果一致，处理两次结果不变") {
        val bidi = listOf('\u061C', '\u200E', '\u200F', '\u202A', '\u202B', '\u202C', '\u202D', '\u202E', '\u2066', '\u2067', '\u2068', '\u2069')
        for (c in bidi) {
            FileNameSanitizer.isBidiControl(c) shouldBe true
            val raw = "a${c}b.txt"
            for (p in FsProfile.entries) {
                val once = FileNameSanitizer.sanitize(raw, p, now)
                once shouldBe "a_b.txt"
                FileNameSanitizer.sanitize(once, p, now) shouldBe once
            }
            FileNameSanitizer.displayName(raw) shouldBe "a_b.txt"
        }
        // 相邻的码点不在其中：U+200D（ZWJ，表情组合要用）、U+2065、U+202F
        FileNameSanitizer.isBidiControl('\u200D') shouldBe false
        FileNameSanitizer.isBidiControl('\u2065') shouldBe false
        FileNameSanitizer.isBidiControl('\u202F') shouldBe false
        FileNameSanitizer.displayName("报告.pdf") shouldBe "报告.pdf"
    }
})
