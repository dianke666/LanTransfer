package com.lantransfer.app

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * RC-4：发出启动请求后、服务进入前台之前不能 stopService。纯 JVM 测试，不经过应用的后台协程
 * （以前的 Robolectric 版本会与应用的设置监听同时启停服务，在 CI 上互相等待而卡住）。
 */
class ForegroundServiceGateTest {
    @Test
    fun stopIsDeferredWhileAStartRequestIsPending() {
        val gate = ForegroundServiceGate()
        assertTrue(gate.canStopNow())

        // 发出启动请求后，服务处理之前不能停止
        gate.startRequested()
        assertFalse(gate.canStopNow())

        // 连续两次启动请求：处理完第一次仍不能停止
        gate.startRequested()
        gate.startHandled()
        assertFalse(gate.canStopNow())
        gate.startHandled()
        assertTrue(gate.canStopNow())

        // 多余的“已处理”不会让计数变为负数
        gate.startHandled()
        gate.startRequested()
        assertFalse(gate.canStopNow())
    }
}
