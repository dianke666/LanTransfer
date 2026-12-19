// Android 应用：平台适配、前台服务、Compose 界面。
// 清单权限、R8、签名与 localeFilters 在任务 25.1 中配置。
import java.util.Properties

plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.android)
    alias(libs.plugins.kotlin.compose)
    alias(libs.plugins.ksp)
    alias(libs.plugins.room)
}

// release 签名（D14、C6.5、RC-2）：先读环境变量，再读 android/keystore.properties（不入仓库）。
// 四项齐全时用 v2 + v3 签名；缺任何一项时只产出未签名的 release 构建，正式包在维护者本机签名。
val keystoreProps = Properties().apply {
    val f = rootProject.file("keystore.properties")
    if (f.isFile) f.inputStream().use { load(it) }
}

fun signingValue(env: String, key: String): String? =
    providers.environmentVariable(env).orNull?.takeIf { it.isNotBlank() }
        ?: keystoreProps.getProperty(key)?.takeIf { it.isNotBlank() }

val releaseStoreFile = signingValue("LT_KEYSTORE_FILE", "storeFile")
val releaseStorePassword = signingValue("LT_KEYSTORE_PASSWORD", "storePassword")
val releaseKeyAlias = signingValue("LT_KEY_ALIAS", "keyAlias")
val releaseKeyPassword = signingValue("LT_KEY_PASSWORD", "keyPassword")
val hasReleaseSigning = listOf(releaseStoreFile, releaseStorePassword, releaseKeyAlias, releaseKeyPassword).all { it != null }

android {
    namespace = "com.lantransfer.app"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.lantransfer.app"
        minSdk = 26
        targetSdk = 36
        versionCode = 1
        versionName = "1.0.0"
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    androidResources {
        localeFilters += listOf("zh-rCN")
    }

    // 界面固定为简体中文（LocaleHelper）：打包成 AAB 时不按语言拆分，否则系统语言列表中没有中文的设备拿不到库自带的中文文案
    bundle {
        language {
            enableSplit = false
        }
    }

    // RC-16：协程调试探针与 BouncyCastle 证书路径检查的提示文案在运行时用不到
    packaging {
        resources {
            excludes += listOf("DebugProbesKt.bin", "org/bouncycastle/x509/CertPathReviewerMessages*.properties")
        }
    }

    signingConfigs {
        if (hasReleaseSigning) {
            create("release") {
                // 相对路径相对 android/ 目录
                storeFile = rootProject.file(releaseStoreFile!!)
                storePassword = releaseStorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
                enableV1Signing = false
                enableV2Signing = true
                enableV3Signing = true
            }
        }
    }

    buildTypes {
        release {
            if (hasReleaseSigning) {
                signingConfig = signingConfigs.getByName("release")
            }
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    buildFeatures {
        compose = true
    }

    testOptions {
        unitTests.isIncludeAndroidResources = true
    }
}

kotlin {
    jvmToolchain(17)
    compilerOptions {
        allWarningsAsErrors.set(true)
    }
}

// Robolectric 的 Android 运行时（约 150 MB）由 Gradle 下载，测试以离线模式使用这份文件。
// Robolectric 自己下载时没有超时和重试，CI 上从 Maven Central 下载会卡住或失败；交给 Gradle 后有超时、重试，
// 并随 Gradle 缓存在 CI 运行之间复用。
val robolectricRuntime: Configuration by configurations.creating {
    isCanBeConsumed = false
    isTransitive = false
}
val robolectricRuntimeDir = layout.buildDirectory.dir("robolectric-runtime")
val syncRobolectricRuntime = tasks.register<Sync>("syncRobolectricRuntime") {
    from(robolectricRuntime)
    into(robolectricRuntimeDir)
}
tasks.withType<Test>().configureEach {
    dependsOn(syncRobolectricRuntime)
    systemProperty("robolectric.offline", "true")
    systemProperty("robolectric.dependency.dir", robolectricRuntimeDir.get().asFile.absolutePath)
}

// Room 导出的表结构 JSON 提交到仓库，供迁移测试和两端表结构比对（任务 21.3）使用
room {
    schemaDirectory("$projectDir/schemas")
}

ksp {
    arg("room.generateKotlin", "true")
}

dependencies {
    implementation(project(":core:engine"))

    implementation(libs.kotlinx.coroutines.android)
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.lifecycle.runtime.compose)
    implementation(libs.androidx.lifecycle.viewmodel.compose)
    implementation(libs.androidx.lifecycle.process)
    implementation(libs.androidx.lifecycle.service)
    implementation(libs.androidx.navigation.compose)
    implementation(platform(libs.compose.bom))
    implementation(libs.compose.ui)
    implementation(libs.compose.ui.tooling.preview)
    implementation(libs.compose.material3)
    debugImplementation(libs.compose.ui.tooling)

    implementation(libs.room.runtime)
    implementation(libs.room.ktx)
    ksp(libs.room.compiler)
    implementation(libs.datastore.preferences)

    implementation(libs.camerax.core)
    implementation(libs.camerax.camera2)
    implementation(libs.camerax.lifecycle)
    implementation(libs.camerax.view)
    implementation(libs.zxing.core)

    // JVM 单元测试（Robolectric 基于 JUnit 4）
    testImplementation(testFixtures(project(":core:engine")))
    testImplementation(libs.junit4)
    testImplementation(libs.robolectric)
    robolectricRuntime(libs.robolectric.android.all)
    testImplementation(libs.androidx.test.core)
    testImplementation(libs.kotlinx.coroutines.test)
    testImplementation(libs.turbine)
    testImplementation(libs.mockk)
    testImplementation(libs.kotest.assertions.core)
    testImplementation(libs.kotest.property)
    testImplementation(libs.room.testing)

    // 仪器测试（模拟器矩阵）
    androidTestImplementation(platform(libs.compose.bom))
    androidTestImplementation(libs.androidx.test.runner)
    androidTestImplementation(libs.androidx.test.ext.junit)
    androidTestImplementation(libs.androidx.test.espresso.core)
    androidTestImplementation(libs.compose.ui.test.junit4)
    androidTestImplementation(libs.room.testing)
    debugImplementation(libs.compose.ui.test.manifest)
}
