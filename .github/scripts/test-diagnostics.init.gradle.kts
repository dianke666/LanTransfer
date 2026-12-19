// CI 专用的 Gradle 初始化脚本：打印每个测试的开始与结束，并给单个测试任务设定时限。
// 测试卡住时，日志里最后一个只有 STARTED、没有 PASSED / FAILED 的测试就是卡住的那个，
// 由 .github/scripts/annotate-failure.py 写成错误注释。
// 用法：./gradlew --init-script ../.github/scripts/test-diagnostics.init.gradle.kts build
allprojects {
    tasks.withType<Test>().configureEach {
        timeout.set(java.time.Duration.ofMinutes(20))
        testLogging {
            events("started", "passed", "skipped", "failed")
            exceptionFormat = org.gradle.api.tasks.testing.logging.TestExceptionFormat.FULL
            showStandardStreams = false
        }
    }
}
