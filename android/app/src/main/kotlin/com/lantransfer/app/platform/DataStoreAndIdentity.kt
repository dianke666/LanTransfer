package com.lantransfer.app.platform

import android.content.Context
import android.os.Build
import android.provider.Settings as AndroidSettings
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyPermanentlyInvalidatedException
import android.security.keystore.KeyProperties
import androidx.datastore.core.DataStore
import androidx.datastore.preferences.core.Preferences
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.lantransfer.domain.DeviceIdentity
import com.lantransfer.domain.DirRef
import com.lantransfer.domain.DisplayNameRules
import com.lantransfer.domain.Rng
import com.lantransfer.domain.Settings
import com.lantransfer.engine.ports.IdentityLoad
import com.lantransfer.engine.ports.IdentityStore
import com.lantransfer.engine.ports.SettingsStore
import com.lantransfer.engine.ports.StoreResult
import com.lantransfer.protocol.Bytes
import com.lantransfer.protocol.Bytes16
import com.lantransfer.protocol.DeviceId
import com.lantransfer.protocol.DeviceType
import com.lantransfer.protocol.X25519KeyPair
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import java.io.File
import java.io.IOException
import java.nio.ByteBuffer
import java.security.KeyStore
import javax.crypto.BadPaddingException
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

enum class ThemeMode(val wire: String) {
    SYSTEM("system"),
    LIGHT("light"),
    DARK("dark"),
    ;

    companion object {
        fun parse(s: String?): ThemeMode = entries.firstOrNull { it.wire == s } ?: SYSTEM
    }
}

private val Context.lanTransferDataStore: DataStore<Preferences> by preferencesDataStore(name = "lantransfer_settings")

/**
 * Android Preferences DataStore 设置存储（设计 M5）：
 * 持久化接收目录、自动复制、后台接收、设备显示名称、外观主题与后台运行引导状态。
 */
class DataStoreSettingsStore(
    private val context: Context,
    private val scope: CoroutineScope,
) : SettingsStore {
    private val dataStore = context.applicationContext.lanTransferDataStore
    private val settingsFlow = MutableStateFlow(Settings())
    private val themeFlow = MutableStateFlow(ThemeMode.SYSTEM)
    private val displayNameFlow = MutableStateFlow<String?>(null)
    private val bgGuideShownFlow = MutableStateFlow(false)

    override val changes: Flow<Settings> = settingsFlow.asStateFlow()
    val theme: StateFlow<ThemeMode> = themeFlow.asStateFlow()
    val backgroundGuideShown: StateFlow<Boolean> = bgGuideShownFlow.asStateFlow()

    init {
        val prefs = runBlocking { runCatching { dataStore.data.first() }.getOrNull() }
        if (prefs != null) {
            applyPrefs(prefs)
        }
        scope.launch {
            dataStore.data.collect { applyPrefs(it) }
        }
    }

    override fun current(): Settings = settingsFlow.value

    override fun update(transform: (Settings) -> Settings): StoreResult {
        val next = transform(settingsFlow.value)
        return runCatching {
            runBlocking {
                dataStore.edit { p ->
                    p[KEY_RECEIVE_DIR] = next.receiveDirectory.serialize()
                    p[KEY_AUTO_COPY] = next.autoCopy
                    p[KEY_BG_RECEIVE] = next.backgroundReceive
                }
            }
            settingsFlow.value = next
            StoreResult.Ok
        }.getOrElse { StoreResult.Failed(it.message ?: "保存设置失败") }
    }

    fun getDisplayName(): String? = displayNameFlow.value

    fun setDisplayName(name: String): StoreResult = runCatching {
        runBlocking {
            dataStore.edit { p -> p[KEY_DISPLAY_NAME] = name }
        }
        displayNameFlow.value = name
        StoreResult.Ok
    }.getOrElse { StoreResult.Failed(it.message ?: "保存设备名称失败") }

    fun setTheme(mode: ThemeMode): StoreResult = runCatching {
        runBlocking {
            dataStore.edit { p -> p[KEY_THEME_MODE] = mode.wire }
        }
        themeFlow.value = mode
        StoreResult.Ok
    }.getOrElse { StoreResult.Failed(it.message ?: "保存主题失败") }

    fun markBackgroundGuideShown() {
        bgGuideShownFlow.value = true
        scope.launch {
            runCatching { dataStore.edit { p -> p[KEY_BG_GUIDE_SHOWN] = true } }
        }
    }

    private fun applyPrefs(p: Preferences) {
        val dir = p[KEY_RECEIVE_DIR]?.let { DirRef.parse(it) } ?: DirRef.Default
        settingsFlow.value = Settings(
            receiveDirectory = dir,
            autoCopy = p[KEY_AUTO_COPY] ?: false,
            backgroundReceive = p[KEY_BG_RECEIVE] ?: false,
        )
        themeFlow.value = ThemeMode.parse(p[KEY_THEME_MODE])
        displayNameFlow.value = p[KEY_DISPLAY_NAME]
        bgGuideShownFlow.value = p[KEY_BG_GUIDE_SHOWN] ?: false
    }

    private companion object {
        val KEY_RECEIVE_DIR = stringPreferencesKey("receive_directory")
        val KEY_AUTO_COPY = booleanPreferencesKey("auto_copy")
        val KEY_BG_RECEIVE = booleanPreferencesKey("background_receive")
        val KEY_DISPLAY_NAME = stringPreferencesKey("display_name")
        val KEY_THEME_MODE = stringPreferencesKey("theme_mode")
        val KEY_BG_GUIDE_SHOWN = booleanPreferencesKey("background_guide_shown")
    }
}

/**
 * Android Keystore 保护的本机身份存储（设计 M4、需求 4.1–4.7、Q14）：
 * 使用 AndroidKeyStore AES-256-GCM 密钥加密 device_id(16) || private_key(32) || public_key(32)，
 * 原子写入 noBackupFilesDir/identity.bin；损坏时重置并报告 ResetCorrupted。
 */
class KeystoreIdentityStore(
    private val context: Context,
    private val settings: DataStoreSettingsStore,
    private val rng: Rng,
) : IdentityStore {
    private val identityFile = File(context.applicationContext.noBackupFilesDir, "identity.bin")
    private var cached: DeviceIdentity? = null

    @Synchronized
    override fun loadOrCreate(): IdentityLoad {
        cached?.let { return IdentityLoad.Loaded(it) }
        val existed = identityFile.exists()
        if (existed) {
            // Keystore 或文件偶发不可用时先短暂重试（在后台线程调用），尽量保住原身份与已有配对
            var r = tryLoad()
            var retries = 0
            while (r is LoadAttempt.Unavailable && retries < LOAD_RETRIES) {
                Thread.sleep(LOAD_RETRY_DELAY_MS)
                r = tryLoad()
                retries++
            }
            if (r is LoadAttempt.Ok) {
                cached = r.identity
                return IdentityLoad.Loaded(r.identity)
            }
            // 已损坏或重试后仍不可用：重建身份保证应用可用（需要重新配对），不让用户卡在无法联网的状态
        }

        val id = DeviceId(Bytes16.of(rng.nextBytes(16)))
        val kp = X25519KeyPair.fromPrivateKey(rng.nextBytes(32))
        val fresh = DeviceIdentity(id, kp, displayName())

        return when (val err = trySave(fresh)) {
            null -> {
                cached = fresh
                if (existed) IdentityLoad.ResetCorrupted(fresh) else IdentityLoad.Created(fresh)
            }
            else -> IdentityLoad.SaveFailed(err, corrupted = existed)
        }
    }

    override fun displayName(): String {
        settings.getDisplayName()?.takeIf { it.isNotBlank() }?.let { return it }
        val systemCandidate = runCatching {
            AndroidSettings.Global.getString(context.contentResolver, AndroidSettings.Global.DEVICE_NAME)
        }.getOrNull() ?: Build.MODEL
        return DisplayNameRules.defaultName(systemCandidate, DeviceType.ANDROID)
    }

    override fun setDisplayName(name: String): StoreResult {
        val r = settings.setDisplayName(name)
        if (r is StoreResult.Ok) {
            cached?.let { cached = DeviceIdentity(it.deviceId, it.keyPair, name) }
        }
        return r
    }

    /** 读取 identity.bin 的结果：区分“数据损坏（需重置）”与“Keystore/文件暂时不可用（不能覆盖）”。 */
    private sealed interface LoadAttempt {
        class Ok(val identity: DeviceIdentity) : LoadAttempt

        data object Corrupted : LoadAttempt

        class Unavailable(val detail: String) : LoadAttempt
    }

    private fun tryLoad(): LoadAttempt {
        val raw = try {
            identityFile.readBytes()
        } catch (e: IOException) {
            return LoadAttempt.Unavailable(e.message ?: "无法读取身份文件")
        }
        if (raw.isEmpty()) return LoadAttempt.Corrupted
        val plain = when (raw[0].toInt()) {
            FORMAT_KEYSTORE_GCM -> {
                if (raw.size < 1 + 12 + 80) return LoadAttempt.Corrupted
                val iv = raw.copyOfRange(1, 13)
                val ct = raw.copyOfRange(13, raw.size)
                try {
                    // 别名不存在说明包装密钥已丢失（如清除凭据），密文永远无法解开，按损坏处理
                    val key = loadKeystoreKey() ?: return LoadAttempt.Corrupted
                    val cipher = Cipher.getInstance("AES/GCM/NoPadding")
                    cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, iv))
                    cipher.doFinal(ct)
                } catch (_: BadPaddingException) {
                    // 含 AEADBadTagException：认证标签不符或密文格式无效，数据已损坏
                    return LoadAttempt.Corrupted
                } catch (_: KeyPermanentlyInvalidatedException) {
                    return LoadAttempt.Corrupted
                } catch (e: Exception) {
                    // 其余异常（Keystore 服务不可用、ProviderException 等）视为暂时故障
                    return LoadAttempt.Unavailable(e.message ?: "Keystore 不可用")
                }
            }
            // 旧版本在 Keystore 不可用时写入的明文格式，保持可读
            FORMAT_FALLBACK_PLAIN -> raw.copyOfRange(1, raw.size)
            else -> return LoadAttempt.Corrupted
        }
        if (plain.size != 80) return LoadAttempt.Corrupted
        return runCatching {
            val id = DeviceId(Bytes16.of(plain.copyOfRange(0, 16)))
            val privBytes = plain.copyOfRange(16, 48)
            val pub = Bytes.of(plain.copyOfRange(48, 80))
            val kp = X25519KeyPair.fromPrivateKey(privBytes)
            if (kp.publicKey != pub) return@runCatching null
            DeviceIdentity(id, kp, displayName())
        }.getOrNull()?.let { LoadAttempt.Ok(it) } ?: LoadAttempt.Corrupted
    }

    private fun trySave(identity: DeviceIdentity): String? = try {
        val plain = ByteBuffer.allocate(80)
            .put(identity.deviceId.value.toByteArray())
            .put(identity.keyPair.privateKeyBytes())
            .put(identity.keyPair.publicKey.toByteArray())
            .array()

        // 优先用 Keystore 加密保存；Keystore 不可用时退回明文格式（文件位于应用私有目录），保证身份总能保存、应用照常联网
        val encoded = encryptWithKeystore(plain) ?: ByteBuffer.allocate(1 + plain.size)
            .put(FORMAT_FALLBACK_PLAIN.toByte())
            .put(plain)
            .array()

        identityFile.parentFile?.mkdirs()
        val tmp = File(identityFile.parentFile, "${identityFile.name}.tmp")
        tmp.writeBytes(encoded)
        if (!tmp.renameTo(identityFile)) {
            identityFile.writeBytes(encoded)
            tmp.delete()
        }
        null
    } catch (e: Throwable) {
        e.message ?: "无法写入身份文件"
    }

    /** 用 Keystore 包装密钥加密；Keystore 不可用或加密失败时返回 null。 */
    private fun encryptWithKeystore(plain: ByteArray): ByteArray? = runCatching {
        val key = loadKeystoreKey() ?: createKeystoreKey()
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key)
        val iv = cipher.iv
        val ct = cipher.doFinal(plain)
        ByteBuffer.allocate(1 + iv.size + ct.size)
            .put(FORMAT_KEYSTORE_GCM.toByte())
            .put(iv)
            .put(ct)
            .array()
    }.getOrNull()

    /** 读取已有的包装密钥；别名不存在时返回 null，Keystore 不可用时抛出异常。 */
    private fun loadKeystoreKey(): SecretKey? {
        val ks = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        return ks.getKey(KEY_ALIAS, null) as? SecretKey
    }

    /** 生成新的包装密钥；Keystore 不可用时抛出异常。 */
    private fun createKeystoreKey(): SecretKey {
        val gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        gen.init(
            KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return gen.generateKey()
    }

    private companion object {
        const val ANDROID_KEYSTORE = "AndroidKeyStore"
        const val KEY_ALIAS = "lantransfer_identity_v1"
        const val FORMAT_KEYSTORE_GCM = 1
        const val FORMAT_FALLBACK_PLAIN = 2

        /** 读取身份时 Keystore / 文件暂时不可用的重试次数与间隔。 */
        const val LOAD_RETRIES = 3
        const val LOAD_RETRY_DELAY_MS = 200L
    }
}
