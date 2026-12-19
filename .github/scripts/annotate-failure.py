#!/usr/bin/env python3
"""把构建或测试日志中的失败信息写成 GitHub Actions 错误注释。

作业日志要登录才能下载，错误注释不登录也能通过 API 读到（检查运行的 annotations）。
用法：python3 annotate-failure.py <标题> <日志文件>...
提取的内容：
- Gradle 的 “What went wrong” 段落；
- Gradle 测试日志中失败的测试及其后的异常行，以及开始后没有结束的测试（卡住的测试）；
- dotnet test 中失败的测试及其后的说明行；
- 以 “release smoke:” 开头的冒烟测试结果及其后的输出。
都找不到时输出每个日志的最后 40 行。
"""
import re
import sys

MAX_ANNOTATIONS = 8
MAX_MESSAGE = 3500


def escape_data(s):
    return s.replace("%", "%25").replace("\r", "").replace("\n", "%0A")


def escape_property(s):
    return escape_data(s).replace(":", "%3A").replace(",", "%2C")


def emit(title, lines):
    text = "\n".join(lines).strip()
    if len(text) > MAX_MESSAGE:
        text = text[:MAX_MESSAGE] + "\n..."
    print(f"::error title={escape_property(title)}::{escape_data(text)}")


def what_went_wrong(lines):
    blocks = []
    for i, line in enumerate(lines):
        if line.startswith("* What went wrong:"):
            block = []
            for nxt in lines[i + 1:i + 40]:
                if nxt.startswith(("* Try:", "* Exception is:", "* Get more help")):
                    break
                block.append(nxt)
            blocks.append(block)
    return blocks


TEST_EVENT = re.compile(r"^(?P<name>\S.* > .+?) (?P<event>STARTED|PASSED|FAILED|SKIPPED)\s*$")


def gradle_tests(lines):
    """失败的测试（含其后缩进的异常行）与开始后没有结束的测试。"""
    failed, started = [], {}
    for i, line in enumerate(lines):
        m = TEST_EVENT.match(line)
        if not m:
            continue
        name, event = m.group("name"), m.group("event")
        if event == "STARTED":
            started[name] = i
            continue
        started.pop(name, None)
        if event == "FAILED":
            block = [line]
            for nxt in lines[i + 1:i + 30]:
                if not nxt.startswith((" ", "\t")):
                    break
                block.append(nxt)
            failed.append(block)
    return failed, sorted(started, key=started.get)


DOTNET_FAILED = re.compile(r"^failed \S+")


def dotnet_tests(lines):
    blocks = []
    for i, line in enumerate(lines):
        if DOTNET_FAILED.match(line):
            block = [line]
            for nxt in lines[i + 1:i + 25]:
                if not nxt.startswith((" ", "\t")):
                    break
                block.append(nxt)
            blocks.append(block)
    return blocks


def smoke(lines):
    for i, line in enumerate(lines):
        if line.startswith("release smoke:") and "passed" not in line:
            return [lines[i:i + 60]]
    return []


def main():
    if len(sys.argv) < 3:
        print("usage: annotate-failure.py <title> <log>...", file=sys.stderr)
        return 2
    title = sys.argv[1]
    found = []
    tails = []
    for path in sys.argv[2:]:
        try:
            with open(path, encoding="utf-8", errors="replace") as f:
                lines = f.read().splitlines()
        except OSError:
            # 前面的步骤失败时，后面步骤的日志不存在
            continue
        failed, unfinished = gradle_tests(lines)
        found += [(f"{title}: failed test", b) for b in failed]
        if unfinished:
            found.append((f"{title}: tests started but never finished", unfinished[-20:]))
        found += [(f"{title}: failed test", b) for b in dotnet_tests(lines)]
        found += [(f"{title}: release smoke", b) for b in smoke(lines)]
        found += [(f"{title}: what went wrong", b) for b in what_went_wrong(lines)]
        tails.append((f"{title}: last lines of {path}", lines[-40:]))
    for t, block in (found or tails)[:MAX_ANNOTATIONS]:
        emit(t, block)
    if found:
        # 有具体结果时另外附上最后几行，便于看到失败前的上下文
        for t, block in tails[:1]:
            emit(t, block[-15:])
    return 0


if __name__ == "__main__":
    sys.exit(main())
