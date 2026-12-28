package com.osfans.trime.link

import android.system.Os
import android.util.Base64
import com.osfans.trime.TrimeApplication
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec

internal object LinkShortcuts {
    private const val alias = "shuangpin-shortcuts-v1"
    private const val variable = "SHUANGPIN_SHORTCUTS"
    private const val preference = "localShortcuts"
    private const val limit = 24576
    private val linePattern = Regex("([a-z]{2,12})[ \\t]+([^\\x00]+)")
    private var attachedRecord: String? = null
    private fun settings() = LinkSettings(TrimeApplication.getInstance())

    private fun load(): String {
        val settings = settings()
        check(settings.unlocked)
        return decrypt(settings.prefs.getString(preference, null))
    }

    private fun decrypt(encoded: String?): String {
        if (encoded == null) return ""
        val data = Base64.decode(encoded, Base64.NO_WRAP)
        require(data.size in 28..24604)
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, localAesKey(alias), GCMParameterSpec(128, data, 0, 12))
        val plain = cipher.doFinal(data, 12, data.size - 12)
        return try { plain.decodeToString() } finally { plain.fill(0) }
    }

    private fun decode(payload: String): String = payload.lineSequence().filter(String::isNotEmpty).joinToString("\n") { row ->
        val (code, hex) = row.split('\t', limit = 2)
        require(code.matches(Regex("[a-z]{2,12}")) && hex.length in 2..4096 && hex.length % 2 == 0)
        "$code " + hex.chunked(2).map { it.toInt(16).toByte() }.toByteArray()
            .decodeToString(throwOnInvalidSequence = true)
    }

    fun text(): String = decode(load())

    private fun encode(text: String): ByteArray {
        val payload = StringBuilder()
        for (line in text.lineSequence().filterNot(String::isBlank)) {
            val match = linePattern.matchEntire(line)
            require(match != null && match.groupValues[2].isNotBlank()) {
                "缩写须为 2～12 个小写英文字母，后面用空格分隔短语。"
            }
            val (code, value) = match.destructured
            val data = value.encodeToByteArray()
            try {
                require(data.size <= 2048) { "单条短语不能超过 2048 字节。" }
                payload.append(code).append('\t')
                for (byte in data) {
                    val unsigned = byte.toInt() and 255
                    payload.append("0123456789abcdef"[unsigned shr 4])
                    payload.append("0123456789abcdef"[unsigned and 15])
                }
                payload.append('\n')
                require(payload.length <= limit) { "短语总量已达到上限。" }
            } finally { data.fill(0) }
        }
        return payload.toString().encodeToByteArray()
    }

    fun save(text: String) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, localAesKey(alias))
        val plain = encode(text)
        val data = try { cipher.iv + cipher.doFinal(plain) } finally { plain.fill(0) }
        check(settings().prefs.edit().putString(preference, Base64.encodeToString(data, Base64.NO_WRAP)).commit())
    }

    suspend fun send(device: LinkDevice, text: String) {
        val data = encode(text)
        try {
            val envelope = Sealing.seal(device.key, "shortcuts", data)
            LinkHttp(device.server, device.token).putShortcuts(envelope)
        } finally { data.fill(0) }
    }

    suspend fun receive(device: LinkDevice): String? {
        val response = LinkHttp(device.server, device.token).call("GET", "shortcuts", responseLimit = 36_000, apiVersion = 2)
            ?: return null
        val data = Sealing.open(device.key, "shortcuts", response.getString("envelope"), limit)
        return try { decode(data.decodeToString(throwOnInvalidSequence = true)) } finally { data.fill(0) }
    }

    // Called on the serialized Rime dispatcher.
    fun attach(initialized: Boolean, notify: () -> Unit) {
        val settings = settings()
        if (!settings.unlocked) return
        val record = settings.prefs.getString(preference, null)
        if (initialized && record == attachedRecord) return
        val decrypted = runCatching { decrypt(record) }
        val payload = decrypted.getOrDefault("")
        Os.setenv(variable, payload, true)
        try { notify() } finally { Os.unsetenv(variable) }
        if (decrypted.isSuccess) attachedRecord = record
    }
}
