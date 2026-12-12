package com.osfans.trime.link

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.os.PersistableBundle
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.util.UUID
import javax.crypto.SecretKey

internal class LinkClipboard(
    context: Context,
    private val settings: LinkSettings,
    private val scope: CoroutineScope,
    private val history: LinkHistory,
    private val images: LinkImages,
    private val canObserve: () -> Boolean,
    private val hasInputFocus: () -> Boolean,
    private val canReceive: () -> Boolean,
) {
    private val clipboard = requireNotNull(context.getSystemService(ClipboardManager::class.java))
    private var retryRead: Job? = null
    private val changeListener = ClipboardManager.OnPrimaryClipChangedListener {
        lastCallback = android.os.SystemClock.elapsedRealtime()
        retryRead?.cancel()
        val before = capturedAt
        capture()
        if (observing && capturedAt == before) {
            retryRead = scope.launch {
                for (wait in longArrayOf(40, 120, 350)) {
                    delay(wait)
                    capture()
                    if (capturedAt != before) break
                }
            }
        }
    }
    private var session: Session? = null
    private var sentAt = 0L
    private var observing = false
    private var expiryJob: Job? = null
    private var lastCallback = 0L
    private var capturedAt: Long? = null

    private class Session(val pairing: ClipboardPairing, baseline: Long) {
        val client = LinkHttp(pairing.device.server, pairing.device.token)
        val outbound: SecretKey = ClipboardCodec.deriveKey(pairing.device.key, ClipboardCodec.PEER)
        val inbound: SecretKey = ClipboardCodec.deriveKey(pairing.device.key, ClipboardCodec.OWNER)
        val changes = Channel<Unit>(Channel.CONFLATED)
        val wake = Channel<Unit>(Channel.CONFLATED)
        val applying = Mutex()
        var revision = 0L
        var lastRequest = 0L
        var refreshJob: Job? = null
        var localChange = 0L
        var lastClipTimestamp = baseline
        var pendingTimestamp = 0L
        var pending: ClipboardCodec.Packet? = null
        var sendJob: Job? = null
        var receiveJob: Job? = null
    }

    private var reconnectAfter = 0L

    fun start() {
        if (!settings.unlocked || !canObserve()) {
            stop()
            return
        }
        if (!observing) {
            observing = true
            clipboard.addPrimaryClipChangedListener(changeListener)
            expiryJob = scope.launch {
                while (isActive) {
                    delay(if (hasInputFocus() || android.os.SystemClock.elapsedRealtime() - lastCallback < 5000) 1000L else 2500L)
                    if (!canObserve()) {
                        stop()
                        return@launch
                    }
                    if (session == null && android.os.SystemClock.elapsedRealtime() >= reconnectAfter &&
                        settings.prefs.contains("device") && !settings.prefs.getBoolean("paused", false)) {
                        openSession()
                    }
                    // A change callback can arrive before Android exposes its payload.
                    capture()
                    if (history.enabled && hasInputFocus()) history.refreshIfExpired()
                }
            }
        }
        if (session?.let(::isAuthorized) != true) {
            stopSession()
            reconnectAfter = 0L
            openSession()
        } else {
            resumeReception()
            capture()
        }
        if (history.enabled && hasInputFocus()) {
            capture(currentOnly = true)
            history.refreshOnOpen()
        }
    }

    private fun openSession() {
        reconnectAfter = android.os.SystemClock.elapsedRealtime() + 10000
        if (settings.prefs.getBoolean("paused", false)) return
        val pairing = settings.clipboardPairing() ?: return
        if (!settings.allowsClipboard(pairing.record)) return
        val prefs = settings.prefs
        val now = System.currentTimeMillis()
        // Only resume within the current pairing and unlocked, unpaused interval.
        if (!prefs.contains("syncAfter")) prefs.edit().putLong("syncAfter", now).apply()
        val baseline = maxOf(prefs.getLong("syncAfter", now), prefs.getLong("syncSentTime", 0),
            prefs.getLong("historyReceiptTime", 0), now - ClipboardCodec.MAX_AGE_MS)
        val active = runCatching { Session(pairing, baseline) }.getOrNull() ?: return
        sentAt = maxOf(sentAt, prefs.getLong("syncSentStamp", 0))
        capturedAt = null
        session = active
        images.start(pairing)
        active.sendJob = scope.launch { upload(active) }
        // Recover a copy that arrived before the listener or while the session was restarting.
        capture()
        active.receiveJob = scope.launch { receive(active) }
    }

    fun stop() {
        retryRead?.cancel()
        history.hide()
        expiryJob?.cancel()
        expiryJob = null
        if (observing) clipboard.removePrimaryClipChangedListener(changeListener)
        observing = false
        capturedAt = null
        stopSession()
    }

    private fun stopSession() {
        images.stop()
        val previous = session ?: return
        session = null
        previous.pending = null
        previous.sendJob?.cancel()
        previous.receiveJob?.cancel()
        previous.refreshJob?.cancel()
        previous.wake.close()
        previous.changes.close()
    }

    private fun isAuthorized(active: Session): Boolean =
        session === active && canObserve() && settings.allowsClipboard(active.pairing.record)

    private fun capture(currentOnly: Boolean = false) {
        if (!observing || !canObserve()) return
        val active = session?.takeIf { !currentOnly && isAuthorized(it) }
        if (active == null && !history.enabled) return
        val description = runCatching { clipboard.primaryClipDescription }.getOrNull()
        if (description == null) return
        if (active != null && description.hasMimeType("image/*")) images.changed(description)
        if (description.timestamp == capturedAt && !currentOnly) return
        if (active != null && !description.hasMimeType("image/*")) images.changed(description)
        // Authenticated incoming items are recorded by receivePacket, never by an OS label.
        if (settings.isClipboardReceipt(description)) {
            capturedAt = description.timestamp
            if (currentOnly && !description.hasMimeType("image/*")) history.showRecordedPreview(description.timestamp)
            return
        }
        val canSend = active != null && description != null && description.timestamp > active.lastClipTimestamp
        val clip = if (history.enabled || canSend) {
            runCatching { clipboard.primaryClip }.getOrNull() ?: return
        } else null
        if (clip != null && clip.description.timestamp != description.timestamp) return
        if (clip == null) {
            if (!currentOnly) capturedAt = description.timestamp
            return
        }
        if (currentOnly && !history.canImport(description.timestamp)) return
        val parts = StringBuilder()
        for (index in 0 until clip.itemCount) {
            val item = clip.getItemAt(index)
            val value = item.text?.takeIf { it.isNotEmpty() }
                ?: item.uri?.takeIf { it.scheme == "https" || it.scheme == "http" }?.toString()
                ?: item.htmlText?.takeIf { it.length <= CLIP_LIMIT }?.let {
                    runCatching { android.text.Html.fromHtml(it, android.text.Html.FROM_HTML_MODE_COMPACT).trimEnd() }.getOrNull()
                }
            if (value.isNullOrEmpty()) continue
            if (parts.isNotEmpty()) parts.append('\n')
            if (value.length > CLIP_LIMIT - parts.length) {
                if (!currentOnly) capturedAt = description.timestamp
                return
            }
            parts.append(value)
        }
        if (parts.isEmpty()) {
            if (!currentOnly && description.hasMimeType("image/*")) {
                capturedAt = description.timestamp
                history.clearPreviewForNewClip(description.timestamp)
                if (active != null && canSend) {
                    active.localChange++
                    active.pending = null
                    active.lastClipTimestamp = description.timestamp
                }
            }
            return
        }
        // Windows CF_UNICODETEXT reserves NUL for termination.
        val text = parts.toString().replace("\u0000", "")
        if (text.isEmpty()) return
        val bytes = text.toByteArray(Charsets.UTF_8)
        if (bytes.size > CLIP_LIMIT) {
            bytes.fill(0)
            if (!currentOnly) capturedAt = description.timestamp
            return
        }
        if (!currentOnly) capturedAt = description.timestamp
        history.clearPreviewForNewClip(description.timestamp)
        history.accept(text, description.timestamp, fresh = !currentOnly && canSend)
        if (active == null || !canSend) {
            bytes.fill(0)
            return
        }
        active.lastClipTimestamp = description.timestamp
        active.localChange++
        active.pending = null
        sentAt = maxOf(System.currentTimeMillis(), sentAt + 1, settings.prefs.getLong("clipboardReceivedAtV2", 0) + 1)
        if (!ClipboardCodec.isFresh(sentAt)) {
            bytes.fill(0)
            return
        }
        val id = UUID.randomUUID().toString().replace("-", "")
        val stamp = sentAt
        val generation = active.localChange
        scope.launch {
            val encrypted = withContext(Dispatchers.Default) {
                try { runCatching { ClipboardCodec.seal(active.outbound, ClipboardCodec.PEER, id, stamp, bytes) }.getOrNull() }
                finally { bytes.fill(0) }
            }
            if (generation != active.localChange || !isAuthorized(active) ||
                stamp <= settings.prefs.getLong("clipboardReceivedAtV2", 0)) return@launch
            if (encrypted == null) {
                capturedAt = null
                active.lastClipTimestamp = description.timestamp - 1
                return@launch
            }
            active.pendingTimestamp = description.timestamp
            active.pending = encrypted
            active.changes.trySend(Unit)
        }
    }

    private suspend fun upload(active: Session) {
        var backoff = 250L
        while (currentCoroutineContext().isActive && isAuthorized(active)) {
            val packet = active.pending
            if (packet == null) {
                if (active.changes.receiveCatching().isClosed) return
                continue
            }
            if (!ClipboardCodec.isFresh(packet.sentAt)) {
                active.pending = null
                continue
            }
            try {
                val timestamp = active.pendingTimestamp
                active.client.putClipboard(packet, RESPONSE_LIMIT)
                if (!isAuthorized(active)) return
                settings.prefs.edit().putLong("syncSentTime", timestamp)
                    .putLong("syncSentStamp", packet.sentAt).apply()
                backoff = 250L
                if (active.pending == packet) active.pending = null
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: Exception) {
                if (credentialsRejected(active, error)) return
                if (error is LinkHttpError && error.code == 400 && active.pending == packet) active.pending = null
                if (active.pending == packet) {
                    active.changes.tryReceive()
                    withTimeoutOrNull(backoff) { active.changes.receiveCatching() }
                    backoff = minOf(4000L, backoff * 2)
                }
            }
        }
        if (session === active) stopSession()
    }

    fun resumeReception() {
        val active = session ?: return
        if (!isAuthorized(active) || !canReceive()) return
        active.wake.trySend(Unit)
        // A suspended network connection may still look alive after returning to the editor.
        if (!hasInputFocus() || active.refreshJob?.isActive == true ||
            android.os.SystemClock.elapsedRealtime() - active.lastRequest < 3000) return
        active.refreshJob = scope.launch {
            try {
                poll(active, 0)
            } catch (cancel: CancellationException) { throw cancel }
            catch (error: Exception) { credentialsRejected(active, error) }
        }
    }

    private suspend fun poll(active: Session, wait: Int) {
        active.lastRequest = android.os.SystemClock.elapsedRealtime()
        val data = active.client.call("GET", "clip?after=${active.revision}&wait=$wait",
            responseLimit = RESPONSE_LIMIT, apiVersion = 2) ?: return
        val next = data.integer("revision") ?: throw java.io.IOException("Invalid revision")
        active.applying.withLock {
            if (!isAuthorized(active) || !canReceive() || next <= active.revision) return
            receivePacket(active, data)
            active.revision = next
        }
    }

    private suspend fun receive(active: Session) {
        var backoff = 150L
        while (currentCoroutineContext().isActive && isAuthorized(active)) {
            if (!canReceive()) {
                withTimeoutOrNull(1000L) { active.wake.receiveCatching() }
                continue
            }
            try {
                val start = android.os.SystemClock.elapsedRealtime()
                val previous = active.revision
                poll(active, 20)
                // Re-arm immediately on normal long-poll expiry. Guard empty fast responses.
                if (active.revision == previous && android.os.SystemClock.elapsedRealtime() - start < 100)
                    delay(150)
                backoff = 150L
            } catch (cancel: CancellationException) {
                throw cancel
            } catch (error: Exception) {
                if (credentialsRejected(active, error)) return
                val wait = if (error is LinkHttpError && error.code in 400..499) 3500L else backoff
                withTimeoutOrNull(wait) { active.wake.receiveCatching() }
                backoff = minOf(backoff * 2, 3000L)
            }
        }
        if (session === active) stopSession()
    }

    private suspend fun awaitReceiver(active: Session, generation: Long, at: Long): Boolean {
        var wait = 32L
        while (generation == active.localChange && isAuthorized(active) && ClipboardCodec.isFresh(at)) {
            if (canReceive()) return true
            withTimeoutOrNull(wait) { active.wake.receiveCatching() }
            wait = minOf(1000L, wait * 2)
        }
        return false
    }

    private suspend fun receivePacket(active: Session, data: JSONObject) {
        if (data.opt("sender") != ClipboardCodec.OWNER) return
        val at = data.integer("sentAt") ?: return
        if (!ClipboardCodec.isFresh(at)) return
        val id = data.opt("id") as? String ?: return
        val envelope = data.opt("envelope") as? String ?: return
        val packet = ClipboardCodec.Packet(id, at, envelope)
        val generation = active.localChange
        val text = withContext(Dispatchers.Default) {
            runCatching { ClipboardCodec.open(active.inbound, ClipboardCodec.OWNER, packet) }.getOrNull()
        } ?: return
        if (at <= sentAt || !awaitReceiver(active, generation, at)) return
        if (text.isEmpty() || !isAuthorized(active) || !ClipboardCodec.isFresh(at) || !images.acceptsText(at)) return
        // Persist the authenticated high-water mark before exposing the data to the OS.
        if (!settings.recordClipboardReceipt(active.pairing.record, at)) return
        if (!awaitReceiver(active, generation, at)) return
        active.pending = null
        images.textReceived(at)
        val clip = ClipData.newPlainText(REMOTE_LABEL, text)
        clip.description.extras = PersistableBundle().apply {
            putString(CLIPBOARD_RECEIPT, id)
        }
        val stored = settings.placeClip(clipboard, clip, id, at) {
            generation == active.localChange && canReceive() && isAuthorized(active) && images.acceptsText(at)
        } ?: return
        val marked = stored.takeIf { it.label?.toString() == REMOTE_LABEL && it.extras?.getString(CLIPBOARD_RECEIPT) == id }
        if (marked != null) {
            settings.prefs.edit().putString(CLIPBOARD_RECEIPT, id).putLong("historyReceiptTime", marked.timestamp).apply()
        }
        history.accept(text, marked?.timestamp ?: System.currentTimeMillis())
    }

    private fun credentialsRejected(active: Session, error: Exception): Boolean {
        if (error !is LinkHttpError || error.code != 401) return false
        reconnectAfter = android.os.SystemClock.elapsedRealtime() + 60000
        if (session === active) stopSession()
        return true
    }

    private fun JSONObject.integer(property: String): Long? {
        val raw = opt(property)
        return (raw as? Long) ?: (raw as? Int)?.toLong()
    }

    companion object {
        private const val RESPONSE_LIMIT = (CLIP_LIMIT + 128) * 4 / 3 + 256
        private const val LEGACY_DB = "clipboard.db"

        fun hasLegacyHistory(context: Context): Boolean = storageContexts(context).any { storage ->
            val db = storage.getDatabasePath(LEGACY_DB)
            listOf("", "-journal", "-shm", "-wal").any { suffix -> db.resolveSibling(db.name + suffix).exists() }
        }

        fun clearLegacyHistory(context: Context): Boolean {
            storageContexts(context).forEach { it.deleteDatabase(LEGACY_DB) }
            return !hasLegacyHistory(context)
        }

        private fun storageContexts(context: Context) = listOf(context, context.createDeviceProtectedStorageContext())
    }
}
