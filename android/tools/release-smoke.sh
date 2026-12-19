#!/usr/bin/env bash
# release 包冒烟测试（RC-16）：在模拟器上安装经 R8 混淆的 release APK，启动主界面，确认进程仍在运行且没有崩溃记录。
# R8 删掉或改名了靠反射使用的类（Room、ViewModel、CameraX、启动初始化器等）时，应用一启动就会崩溃。
# 用法：bash tools/release-smoke.sh [apk 路径] [日志文件]（在 android/ 目录下运行，需要已连接的设备或模拟器）
# 全部输出同时写入日志文件，失败时由 .github/scripts/annotate-failure.py 写成错误注释。
set -euo pipefail

apk="${1:-app/build/outputs/apk/release/app-release.apk}"
log="${2:-release-smoke.log}"
pkg="com.lantransfer.app"

exec > >(tee -a "$log") 2>&1
trap 'echo "release smoke: command failed (exit $?) at line $LINENO: $BASH_COMMAND"' ERR

adb wait-for-device
echo "device API level: $(adb shell getprop ro.build.version.sdk | tr -d '\r')"
adb uninstall "$pkg" >/dev/null 2>&1 || true
adb install -g "$apk"
adb logcat -c || echo "logcat -c failed; continuing"
adb shell am start -W -n "$pkg/.MainActivity"
sleep 15

crash="$(adb logcat -d -b crash 2>/dev/null || true)"
if grep -q "$pkg" <<<"$crash"; then
    echo "release smoke: crash detected"
    printf '%s\n' "$crash"
    exit 1
fi

if [ -z "$(adb shell pidof "$pkg" 2>/dev/null | tr -d '\r')" ]; then
    echo "release smoke: process is not running"
    adb logcat -d | grep -E "AndroidRuntime|$pkg|ActivityManager" | tail -n 120 || true
    exit 1
fi

echo "release smoke: passed"
