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
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import java.io.File
import java.nio.ByteBuffer
import java.security.KeyStore
import java.security.KeyStoreException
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
 * 首次读取在后台进行（A16）：读完之前 current() 返回默认值，启动网络前须先 [awaitLoaded]；
 * 写入方法会阻塞调用线程直到落盘，调用方须在 IO 线程调用。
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
    private val loadedFlow = MutableStateFlow(false)

    override val changes: Flow<Settings> = settingsFlow.asStateFlow()
    val theme: StateFlow<ThemeMode> = themeFlow.asStateFlow()
    val backgroundGuideShown: StateFlow<Boolean> = bgGuideShownFlow.asStateFlow()

    /** 是否已从磁盘读出设置（读取失败时也置为 true，使用默认值）。 */
    val loaded: StateFlow<Boolean> = loadedFlow.asStateFlow()

    init {
        scope.launch {
            try {
                dataStore.data.collect { p ->
                    applyPrefs(p)
                    loadedFlow.value = true
                }
            } catch (e: CancellationException) {
                throw e
            } catch (_: Exception) {
                // 设置文件无法读取时使用默认设置
            } finally {
                loadedFlow.value = true
            }
        }
    }

    /** 等待首次读取完成。 */
    suspend fun awaitLoaded() {
        loadedFlow.first { it }
    }

    override fun current(): Settings = settingsFlow.value

    override fun update(transform: (Settings) -> Settings): StoreResult = runCatching {
        runBlocking {
            awaitLoaded()
            var next = settingsFlow.value
            // 在 edit 事务内基于已保存的值计算新值，并发的两次修改不会互相覆盖
            dataStore.edit { p ->
                next = transform(settingsOf(p))
                p[KEY_RECEIVE_DIR] = next.receiveDirectory.serialize()
                p[KEY_AUTO_COPY] = next.autoCopy
                p[KEY_BG_RECEIVE] = next.backgroundReceive
            }
            settingsFlow.value = next
        }
        StoreResult.Ok
    }.getOrElse { StoreResult.Failed(it.message ?: "保存设置失败") }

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

    private fun settingsOf(p: Preferences): Settings = Settings(
        receiveDirectory = p[KEY_RECEIVE_DIR]?.let { DirRef.parse(it) } ?: DirRef.Default,
        autoCopy = p[KEY_AUTO_COPY] ?: false,
        backgroundReceive = p[KEY_BG_RECEIVE] ?: false,
    )

    private fun applyPrefs(p: Preferences) {
        settingsFlow.value = settingsOf(p)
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

/** 身份文件的加密密钥来源，默认是 AndroidKeyStore；测试可换成软件密钥。 */
interface IdentityKeySource {
    /** 只读取已有密钥：不存在时返回 null；密钥库暂时不可用时抛出异常。 */
    fun find(): SecretKey?

    /** 读取或创建密钥；不可用时返回 null。 */
    fun getOrCreate(): SecretKey?
}

/**
 * Android Keystore 保护的本机身份存储（设计 M4、需求 4.1–4.7、Q14）：
 * 使用 AndroidKeyStore AES-256-GCM 密钥加密 device_id(16) || private_key(32) || public_key(32)，
 * 原子写入 noBackupFilesDir/identity.bin。
 * 只有文件格式/长度错误、GCM 认证失败、公钥不匹配或密钥已不存在时才视为损坏：先备份为 identity.bin.bak，
 * 再生成新身份并报告 ResetCorrupted；文件读取失败、Keystore 暂时不可用等临时错误先短暂重试，仍不可用时返回
 * SaveFailed(corrupted = false)，不生成新身份，界面显示错误和“重试”（D4）。须在后台线程调用（重试会阻塞调用线程）。
 */
class KeystoreIdentityStore(
    private val context: Context,
    private val settings: DataStoreSettingsStore,
    private val rng: Rng,
    private val keys: IdentityKeySource = AndroidKeystoreKeys(),
) : IdentityStore {
    private val identityFile = File(context.applicationContext.noBackupFilesDir, "identity.bin")
    private val backupFile = File(identityFile.parentFile, "${identityFile.name}.bak")
    private var cached: DeviceIdentity? = null

    private sealed interface LoadOutcome {
        /** [fromPlain]：读自 Keystore 不可用时写入的明文格式。 */
        data class Ok(val identity: DeviceIdentity, val fromPlain: Boolean) : LoadOutcome

        /** 数据本身无效，无法再读出原身份。 */
        data object Corrupt : LoadOutcome

        /** 临时错误，稍后重试可能成功。 */
        data class Unavailable(val detail: String) : LoadOutcome
    }

    private sealed interface KeyLookup {
        data class Found(val key: SecretKey) : KeyLookup

        data object Missing : KeyLookup

        data class Unavailable(val detail: String) : KeyLookup
    }

    @Synchronized
    override fun loadOrCreate(): IdentityLoad {
        cached?.let { return IdentityLoad.Loaded(it) }
        val existed = identityFile.exists()
        if (existed) {
            // Keystore 或文件偶发不可用时先短暂重试，尽量保住原身份与已有配对
            var r = tryLoad()
            var retries = 0
            while (r is LoadOutcome.Unavailable && retries < LOAD_RETRIES) {
                Thread.sleep(LOAD_RETRY_DELAY_MS)
                r = tryLoad()
                retries++
            }
            when (r) {
                is LoadOutcome.Ok -> {
                    cached = r.identity
                    if (r.fromPlain) encryptPlainFile(r.identity)
                    return IdentityLoad.Loaded(r.identity)
                }
                is LoadOutcome.Unavailable -> return IdentityLoad.SaveFailed(r.detail, corrupted = false)
                LoadOutcome.Corrupt -> {
                    // 覆盖前保留一份损坏文件的副本（覆盖上一次的备份）
                    val err = runCatching { identityFile.copyTo(backupFile, overwrite = true) }.exceptionOrNull()
                    if (err != null) return IdentityLoad.SaveFailed(err.message ?: "无法备份身份文件", corrupted = true)
                }
            }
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

    private fun tryLoad(): LoadOutcome {
        val raw = try {
            identityFile.readBytes()
        } catch (e: Exception) {
            // 文件被占用、无法访问等
            return LoadOutcome.Unavailable(e.message ?: "无法读取身份文件")
        }
        val format = raw.firstOrNull()?.toInt()
        val plain = when (format) {
            FORMAT_KEYSTORE_GCM -> {
                if (raw.size != GCM_FILE_SIZE) return LoadOutcome.Corrupt
                val key = when (val k = loadKeystoreKey()) {
                    is KeyLookup.Found -> k.key
                    KeyLookup.Missing -> return LoadOutcome.Corrupt
                    is KeyLookup.Unavailable -> return LoadOutcome.Unavailable(k.detail)
                }
                try {
                    decrypt(raw, key)
                } catch (_: BadPaddingException) {
                    // 含 AEADBadTagException：认证标签不符或密文格式无效，数据已损坏
                    return LoadOutcome.Corrupt
                } catch (_: KeyPermanentlyInvalidatedException) {
                    return LoadOutcome.Corrupt
                } catch (e: Exception) {
                    // 其余异常（Keystore 服务不可用、ProviderException 等）视为暂时故障
                    return LoadOutcome.Unavailable(e.message ?: "密钥库暂时不可用")
                }
            }
            // 旧版本在 Keystore 不可用时写入的明文格式，保持可读
            FORMAT_FALLBACK_PLAIN -> {
                if (raw.size != PLAIN_FILE_SIZE) return LoadOutcome.Corrupt
                raw.copyOfRange(1, raw.size)
            }
            else -> return LoadOutcome.Corrupt
        }
        if (plain.size != IDENTITY_SIZE) return LoadOutcome.Corrupt
        val id = DeviceId(Bytes16.of(plain.copyOfRange(0, 16)))
        val kp = runCatching { X25519KeyPair.fromPrivateKey(plain.copyOfRange(16, 48)) }.getOrNull() ?: return LoadOutcome.Corrupt
        if (kp.publicKey != Bytes.of(plain.copyOfRange(48, IDENTITY_SIZE))) return LoadOutcome.Corrupt
        return LoadOutcome.Ok(DeviceIdentity(id, kp, displayName()), fromPlain = format == FORMAT_FALLBACK_PLAIN)
    }

    private fun plainBytes(identity: DeviceIdentity): ByteArray = ByteBuffer.allocate(IDENTITY_SIZE)
        .put(identity.deviceId.value.toByteArray())
        .put(identity.keyPair.privateKeyBytes())
        .put(identity.keyPair.publicKey.toByteArray())
        .array()

    private fun trySave(identity: DeviceIdentity): String? = try {
        val plain = plainBytes(identity)

        // 优先用 Keystore 加密保存；Keystore 不可用或加密失败时退回明文格式（文件位于应用私有目录），保证身份总能保存、应用照常联网
        val encoded = encryptWithKeystore(plain) ?: ByteBuffer.allocate(1 + plain.size)
            .put(FORMAT_FALLBACK_PLAIN.toByte())
            .put(plain)
            .array()

        writeAtomically(encoded)
        null
    } catch (e: Throwable) {
        e.message ?: "无法写入身份文件"
    }

    private fun writeAtomically(encoded: ByteArray) = replaceAtomically(identityFile, encoded)

    /**
     * 明文格式的身份在 Keystore 恢复可用后改为加密保存（AU-L13）。
     * 先确认新文件能解密回原文再替换；任何一步失败都保持明文，下次启动再试，不影响本次使用。
     */
    private fun encryptPlainFile(identity: DeviceIdentity) {
        val plain = plainBytes(identity)
        val encoded = encryptWithKeystore(plain) ?: return
        val key = (loadKeystoreKey() as? KeyLookup.Found)?.key ?: return
        val back = runCatching { decrypt(encoded, key) }.getOrNull() ?: return
        if (!back.contentEquals(plain)) return
        runCatching { writeAtomically(encoded) }
    }

    private fun decrypt(raw: ByteArray, key: SecretKey): ByteArray {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(128, raw.copyOfRange(1, 1 + GCM_IV_SIZE)))
        return cipher.doFinal(raw.copyOfRange(1 + GCM_IV_SIZE, raw.size))
    }

    /** 只读取已有密钥、不创建：读取已加密的身份时密钥不存在，说明原身份已无法解密。 */
    private fun loadKeystoreKey(): KeyLookup = try {
        keys.find()?.let { KeyLookup.Found(it) } ?: KeyLookup.Missing
    } catch (e: Exception) {
        // 包括 UnrecoverableKeyException：非用户认证绑定的密钥读取失败多为密钥库暂时不可用
        KeyLookup.Unavailable(e.message ?: "密钥库暂时不可用")
    }

    /** 用 Keystore 包装密钥加密；Keystore 不可用或加密失败时返回 null。 */
    private fun encryptWithKeystore(plain: ByteArray): ByteArray? = runCatching {
        val key = keys.getOrCreate() ?: return@runCatching null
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

    /** AndroidKeyStore 中的 AES-256-GCM 包装密钥。 */
    private class AndroidKeystoreKeys : IdentityKeySource {
        override fun find(): SecretKey? {
            val ks = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
            val k = ks.getKey(KEY_ALIAS, null)
            if (k == null && ks.containsAlias(KEY_ALIAS)) throw KeyStoreException("密钥库暂时不可用")
            return k as? SecretKey
        }

        override fun getOrCreate(): SecretKey? = runCatching {
            val ks = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
            (ks.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return@runCatching it }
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
            gen.generateKey()
        }.getOrNull()
    }

    private companion object {
        const val ANDROID_KEYSTORE = "AndroidKeyStore"
        const val KEY_ALIAS = "lantransfer_identity_v1"
        const val FORMAT_KEYSTORE_GCM = 1
        const val FORMAT_FALLBACK_PLAIN = 2
        const val IDENTITY_SIZE = 80
        const val GCM_IV_SIZE = 12
        const val GCM_TAG_SIZE = 16

        /** 格式字节 + IV + 密文 + GCM 标签。 */
        const val GCM_FILE_SIZE = 1 + GCM_IV_SIZE + IDENTITY_SIZE + GCM_TAG_SIZE

        /** 格式字节 + 明文（Keystore 不可用时的回退格式）。 */
        const val PLAIN_FILE_SIZE = 1 + IDENTITY_SIZE

        /** 读取身份时 Keystore / 文件暂时不可用的重试次数与间隔。 */
        const val LOAD_RETRIES = 3
        const val LOAD_RETRY_DELAY_MS = 200L
    }
}

/**
 * 先写临时文件并同步到磁盘，再原子地替换 [target]（RV-D13）。替换失败时 [target] 保持原样，临时文件删除，异常交给调用方。
 * 以前改名失败时退回直接覆写 [target]，覆写到一半进程被结束会留下残缺的文件，下次启动被判为损坏并重置身份。
 * [move] 只供测试替换（模拟改名失败）。
 */
internal fun replaceAtomically(
    target: File,
    content: ByteArray,
    move: (File, File) -> Unit = { from, to ->
        java.nio.file.Files.move(
            from.toPath(), to.toPath(),
            java.nio.file.StandardCopyOption.ATOMIC_MOVE, java.nio.file.StandardCopyOption.REPLACE_EXISTING,
        )
    },
) {
    target.parentFile?.mkdirs()
    val tmp = File(target.parentFile, "${target.name}.tmp")
    try {
        java.io.FileOutputStream(tmp).use { out ->
            out.write(content)
            out.fd.sync()
        }
        move(tmp, target)
    } finally {
        tmp.delete()
    }
}
