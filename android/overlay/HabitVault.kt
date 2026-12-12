package com.osfans.trime.link

import android.system.Os
import android.util.AtomicFile
import com.osfans.trime.TrimeApplication
import java.io.File
import java.security.SecureRandom
import javax.crypto.Cipher
import javax.crypto.spec.GCMParameterSpec

internal object HabitVault {
    private const val alias = "shuangpin-habits-v1"
    private const val variable = "SHUANGPIN_HABITS_KEY"

    private fun unlock(directory: File): ByteArray {
        val app = TrimeApplication.getInstance()
        val file = AtomicFile(File(app.noBackupFilesDir, "habits-key.bin"))
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        val bytes = try { file.readFully() } catch (_: java.io.FileNotFoundException) { null }
        if (bytes != null) {
            require(bytes.size == 60)
            cipher.init(Cipher.DECRYPT_MODE, localAesKey(alias), GCMParameterSpec(128, bytes, 0, 12))
            return cipher.doFinal(bytes, 12, bytes.size - 12)
        }
        check(!File(directory, "sealed-v1.userdb").exists())
        val key = ByteArray(32).also { SecureRandom().nextBytes(it) }
        cipher.init(Cipher.ENCRYPT_MODE, localAesKey(alias))
        val wrapped = cipher.iv + cipher.doFinal(key)
        val stream = file.startWrite()
        try {
            stream.write(wrapped)
            file.finishWrite(stream)
            check(file.readFully().contentEquals(wrapped))
        } catch (error: Exception) {
            file.failWrite(stream)
            throw error
        }
        return key
    }

    // Called on the serialized Rime dispatcher. The native option notifier runs inline.
    @Synchronized
    fun attach(user: File, notify: () -> Boolean) {
        val directory = File(user, "link_habits")
        runCatching {
            val bytes = unlock(directory)
            val ready = try {
                Os.setenv(variable, bytes.joinToString("") { "%02x".format(it) }, true)
                notify()
            } finally {
                bytes.fill(0)
                Os.unsetenv(variable)
            }
            if (ready) {
                val old = File(directory, "choices.userdb")
                if (old.canonicalFile == old.absoluteFile && old.isDirectory) old.deleteRecursively()
            }
        }
    }
}
