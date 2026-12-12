package com.osfans.trime.link

import android.app.KeyguardManager
import android.content.BroadcastReceiver
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.database.ContentObserver
import android.os.Handler
import android.os.Looper
import android.inputmethodservice.InputMethodService
import android.os.PowerManager
import android.provider.Settings
import android.text.InputType
import android.view.inputmethod.EditorInfo
import com.osfans.trime.core.data.UserDataManager
import com.osfans.trime.daemon.RimeSession
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.File
import java.security.MessageDigest

internal fun sensitiveEditor(info: EditorInfo?): Boolean {
    val input = info ?: return false
    if (input.imeOptions and EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING != 0) return true
    return when (input.inputType and InputType.TYPE_MASK_CLASS) {
        InputType.TYPE_CLASS_TEXT -> (input.inputType and InputType.TYPE_MASK_VARIATION) in setOf(
            InputType.TYPE_TEXT_VARIATION_PASSWORD, InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD,
            InputType.TYPE_TEXT_VARIATION_WEB_PASSWORD,
        )
        InputType.TYPE_CLASS_NUMBER -> input.inputType and InputType.TYPE_MASK_VARIATION == InputType.TYPE_NUMBER_VARIATION_PASSWORD
        else -> false
    }
}

internal class ClipboardLink(private val ime: InputMethodService, private val scope: CoroutineScope, private val rime: RimeSession) {
    private val settings = LinkSettings(ime)
    private val dictionaryLock = Mutex()
    private var dictionaryJob: Job? = null
    private var registered = false
    private var waitingForUnlock = false
    private var sensitive = false
    private var inputViewActive = false
    private val power = ime.getSystemService(PowerManager::class.java)
    private val keyguard = ime.getSystemService(KeyguardManager::class.java)
    private val canObserve = {
        power?.isInteractive == true && keyguard?.isDeviceLocked == false &&
            Settings.Secure.getString(ime.contentResolver, Settings.Secure.DEFAULT_INPUT_METHOD)
                ?.let(ComponentName::unflattenFromString)?.packageName == ime.packageName
    }
    private val safeFocus = {
        val editor = ime.currentInputEditorInfo
        inputViewActive && ime.isInputViewShown && ime.currentInputConnection != null &&
            editor != null && editor.inputType != InputType.TYPE_NULL && !sensitiveEditor(editor) &&
            power?.isInteractive == true && keyguard?.isDeviceLocked == false
    }
    private val canReceive = { canObserve() && (!inputViewActive || safeFocus()) }
    val history = LinkHistory(ime, settings, scope, canObserve)
    val images = LinkImages(ime, settings, scope, canObserve, canReceive, safeFocus)
    private val clipboard = LinkClipboard(ime, settings, scope, history, images, canObserve, safeFocus, canReceive)
    private var resumeJob: Job? = null
    private val methodObserver = object : ContentObserver(Handler(Looper.getMainLooper())) {
        override fun onChange(selfChange: Boolean) {
            if (!registered) return
            settings.prefs.edit().putLong("syncAfter", System.currentTimeMillis()).apply()
            clipboard.stop()
            resumeWhenReady()
        }
    }

    private fun resumeWhenReady() {
        resumeJob?.cancel()
        resumeJob = scope.launch {
            // Device unlock and the IME setting can lag the screen broadcast.
            for (ms in longArrayOf(0, 80, 240, 700, 2000)) {
                delay(ms)
                if (registered && canObserve()) {
                    windowShown()
                    return@launch
                }
            }
        }
    }

    private val screenLock = object : BroadcastReceiver() {
        override fun onReceive(context: Context?, intent: Intent?) {
            when (intent?.action) {
                Intent.ACTION_SCREEN_OFF -> {
                    resumeJob?.cancel()
                    protectHistory("historyLock", true)
                    clipboard.stop()
                }
                Intent.ACTION_USER_UNLOCKED -> {
                    if (waitingForUnlock) {
                        ime.unregisterReceiver(this)
                        waitingForUnlock = false
                        start()
                    }
                }
                Intent.ACTION_SCREEN_ON, Intent.ACTION_USER_PRESENT -> resumeWhenReady()
            }
        }
    }
    private val preferenceListener = SharedPreferences.OnSharedPreferenceChangeListener { _, key ->
        if (key == "device" || key == "paused" || key == "history" || key == "images" || key == "imageMetadata") {
            clipboard.stop()
            clipboard.start()
        }
        if (key == "device" || key == "images" && !settings.prefs.getBoolean("images", false)) {
            scope.launch(Dispatchers.IO) { LinkImageProvider.prune(ime, all = true) }
        }
        if (key == "device" || key == "share") refreshDictionarySync()
        if (key == "syncNow") scope.launch { syncDictionarySafely() }
    }

    fun start() {
        if (registered || waitingForUnlock) return
        if (!settings.unlocked) {
            waitingForUnlock = true
            ime.registerReceiver(screenLock, IntentFilter(Intent.ACTION_USER_UNLOCKED))
            if (!settings.unlocked) return
            ime.unregisterReceiver(screenLock)
            waitingForUnlock = false
        }
        registered = true
        ime.registerReceiver(screenLock, IntentFilter(Intent.ACTION_SCREEN_OFF).apply {
            addAction(Intent.ACTION_SCREEN_ON)
            addAction(Intent.ACTION_USER_PRESENT)
        })
        ime.contentResolver.registerContentObserver(
            Settings.Secure.getUriFor(Settings.Secure.DEFAULT_INPUT_METHOD), false, methodObserver)
        if (keyguard?.isDeviceLocked != false || power?.isInteractive != true) protectHistory("historyLock", true)
        settings.prefs.registerOnSharedPreferenceChangeListener(preferenceListener)
        refreshDictionarySync()
        windowShown()
    }

    fun editor(info: EditorInfo?) {
        suspendClipboard()
        updateEditorPrivacy(info)
        clipboard.start()
    }

    private fun updateEditorPrivacy(info: EditorInfo?) {
        val wasSensitive = sensitive
        sensitive = sensitiveEditor(info)
        if (!registered) start()
        else if (wasSensitive != sensitive) refreshDictionarySync()
    }

    fun resume(info: EditorInfo?) {
        updateEditorPrivacy(info)
        inputViewActive = true
        windowShown()
    }

    private fun protectHistory(key: String, protected: Boolean) {
        if (!settings.unlocked || settings.prefs.getBoolean(key, false) == protected) return
        // Do not import clipboard items copied while the display was locked.
        val now = System.currentTimeMillis()
        settings.prefs.edit().putBoolean(key, protected).putLong("historyAfter", now)
            .putLong("syncAfter", now).apply()
    }

    fun windowShown() {
        if (!settings.unlocked) return
        if (keyguard?.isDeviceLocked == false && power?.isInteractive == true) protectHistory("historyLock", false)
        clipboard.start()
    }

    fun suspendClipboard() {
        inputViewActive = false
        clipboard.resumeReception()
        history.hide()
    }

    fun close() {
        suspendClipboard()
        clipboard.stop()
        dictionaryJob?.cancel()
        if (waitingForUnlock) {
            ime.unregisterReceiver(screenLock)
            waitingForUnlock = false
        }
        if (registered) {
            resumeJob?.cancel()
            ime.contentResolver.unregisterContentObserver(methodObserver)
            ime.unregisterReceiver(screenLock)
            settings.prefs.unregisterOnSharedPreferenceChangeListener(preferenceListener)
            registered = false
        }
    }

    private fun refreshDictionarySync() {
        dictionaryJob?.cancel()
        if (sensitive || !settings.prefs.getBoolean("share", true) || settings.device() == null) return
        dictionaryJob = scope.launch {
            delay(10_000)
            while (isActive) {
                syncDictionarySafely()
                delay(10 * 60 * 1000L)
            }
        }
    }

    private suspend fun syncDictionarySafely() {
        try { syncDictionaryOnce() }
        catch (cancel: CancellationException) { throw cancel }
        catch (_: Exception) { }
    }

    private suspend fun syncDictionaryOnce(): Unit = dictionaryLock.withLock {
        if (sensitive || !settings.prefs.getBoolean("share", true)) return@withLock
        val device = settings.device() ?: return@withLock
        val client = LinkHttp(device.server, device.token)
        val local = UserDataManager.userDataDir
        if (!rime.runOnReady { syncUserData() }) return@withLock
        val fileName = "rime_ice.userdb.txt"
        val snapshot = withContext(Dispatchers.IO) {
            val line = File(local, "installation.yaml").useLines { lines ->
                lines.firstOrNull { it.startsWith("installation_id:") }
            }
            val id = line?.substringAfter(':')?.trim()?.trim('"', '\'') ?: return@withContext null
            if (!id.matches(Regex("[a-zA-Z0-9_-]+"))) return@withContext null
            val file = File(local, "sync/$id/$fileName")
            if (file.isFile && file.length() in 1..DICT_LIMIT.toLong()) file.readBytes() else null
        }
        if (snapshot != null) {
            val hash = encode(MessageDigest.getInstance("SHA-256").digest(snapshot))
            if (hash != settings.prefs.getString("dictionarySent", null)) {
                val envelope = Sealing.seal(device.key, "dictionary", snapshot)
                client.call("PUT", "dictionary", JSONObject().put("version", System.currentTimeMillis()).put("envelope", envelope))
                settings.prefs.edit().putString("dictionarySent", hash).apply()
            }
        }
        val after = settings.prefs.getLong("dictionaryReceived", 0)
        val remote = client.call("GET", "dictionary?after=$after") ?: return@withLock
        val bytes = Sealing.open(device.key, "dictionary", remote.getString("envelope"), DICT_LIMIT)
        val destination = File(local, "sync/shuangpin-link-peer/$fileName")
        withContext(Dispatchers.IO) {
            destination.parentFile?.mkdirs()
            val temp = File(destination.parentFile, "$fileName.tmp")
            temp.writeBytes(bytes)
            check(temp.renameTo(destination))
        }
        if (rime.runOnReady { syncUserData() }) {
            withContext(Dispatchers.IO) { destination.delete() }
            settings.prefs.edit().putLong("dictionaryReceived", remote.getLong("version")).apply()
        }
    }
}
