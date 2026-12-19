#!/usr/bin/env bash
# release 包冒烟测试（RC-16）：在模拟器上安装经 R8 混淆的 release APK，启动主界面，确认进程仍在运行且没有崩溃记录。
# R8 删掉或改名了靠反射使用的类（Room、ViewModel、CameraX、启动初始化器等）时，应用一启动就会崩溃。
# 用法：bash tools/release-smoke.sh [apk 路径]（在 android/ 目录下运行，需要已连接的设备或模拟器）
set -euo pipefail

apk="${1:-app/build/outputs/apk/release/app-release.apk}"
pkg="com.lantransfer.app"

adb wait-for-device
adb uninstall "$pkg" >/dev/null 2>&1 || true
adb install -g "$apk"
adb logcat -c
adb shell am start -W -n "$pkg/.MainActivity"
sleep 15

if adb logcat -d -b crash | grep -q "$pkg"; then
    echo "release smoke: crash detected"
    adb logcat -d -b crash
    exit 1
fi

if ! adb shell pidof "$pkg" >/dev/null; then
    echo "release smoke: process is not running"
    adb logcat -d | tail -n 200
    exit 1
fi

echo "release smoke: passed"
