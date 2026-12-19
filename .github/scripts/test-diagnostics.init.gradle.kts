// CI 专用的 Gradle 初始化脚本：打印每个测试的开始与结束，并给单个测试任务设定时限。
// 测试任务超时后，正在运行的测试记为 SKIPPED：超时之前最后一个 STARTED 的测试就是卡住的那个。
// .github/scripts/annotate-failure.py 把超时前的最后几条测试事件写成错误注释。
// 用法：./gradlew --init-script ../.github/scripts/test-diagnostics.init.gradle.kts build
allprojects {
    tasks.withType<Test>().configureEach {
        timeout.set(java.time.Duration.ofMinutes(12))
        testLogging {
            events("started", "passed", "skipped", "failed")
            exceptionFormat = org.gradle.api.tasks.testing.logging.TestExceptionFormat.FULL
            showStandardStreams = false
        }
    }
}
