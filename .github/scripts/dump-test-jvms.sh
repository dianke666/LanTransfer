#!/usr/bin/env bash
# CI 诊断：构建开始 $1 秒后，每 $3 秒对所有 Gradle 工作进程（含测试进程）导出一次线程堆栈到 $2，共 $4 次。
# 测试卡住时由 .github/scripts/annotate-failure.py 从中挑出相关线程写成错误注释。
# 用法：bash dump-test-jvms.sh <延迟秒数> <输出文件> [间隔秒数，默认 90] [次数，默认 3]
delay="$1"; out="$2"; interval="${3:-90}"; rounds="${4:-3}"
bin="${JAVA_HOME:+$JAVA_HOME/bin/}"
sleep "$delay"
for round in $(seq 1 "$rounds"); do
    echo "=== thread dump round $round at $(date -u +%H:%M:%S)" >> "$out"
    "${bin}jps" -l 2>/dev/null | while read -r pid name; do
        case "$name" in
            *GradleWorkerMain*|*worker*|*Test*)
                echo "--- pid $pid $name" >> "$out"
                "${bin}jstack" "$pid" >> "$out" 2>&1 || echo "jstack $pid failed" >> "$out"
                ;;
        esac
    done
    sleep "$interval"
done
